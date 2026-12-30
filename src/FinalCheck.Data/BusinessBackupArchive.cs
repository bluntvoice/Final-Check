using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using FinalCheck.Core.Storage;
using FinalCheck.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace FinalCheck.Data;

internal sealed record BackupSettings(int ThemeIndex);

internal sealed class BusinessBackupArchive(CancellationToken token)
{
    private const int MiB = 1024 * 1024;
    private const int MaxBlock = 128 * MiB;
    private const int MaxTotal = 256 * MiB;
    private const string ManifestName = "manifest.json";
    private static readonly JsonSerializerOptions Strict = new()
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers = { info =>
            {
                foreach (var property in info.Properties) property.IsRequired = true;
            } }
        }
    };

    public string Stage { get; set; } = "打开备份";
    public string Block { get; set; } = "ZIP";
    public BackupSet<StoredDocumentSnapshot> Snapshots { get; } = new("DocumentSnapshots", x => x.Id);
    public BackupSet<StoredTemplate> Templates { get; } = new("Templates", x => x.Id);
    public BackupSet<StoredTemplateVersion> TemplateVersions { get; } = new("TemplateVersions", x => x.Id);
    public BackupSet<StoredProjectFolder> Folders { get; } = new("ProjectFolders", x => x.Id);
    public BackupSet<StoredProject> Projects { get; } = new("Projects", x => x.Id);
    public BackupSet<StoredNegotiationRound> Rounds { get; } = new("NegotiationRounds", x => x.Id);
    public BackupSet<StoredContractVersion> Versions { get; } = new("ContractVersions", x => x.Id);
    public BackupSet<StoredComparisonResult> Results { get; } = new("ComparisonResults", x => x.Id);
    public BackupSet<StoredComparisonRecord> Records { get; } = new("ComparisonRecords", x => x.Id);
    public BackupSet<StoredProjectComparison> Links { get; } = new("ProjectComparisons", x => x.RecordId);
    public BackupSet<StoredFormatRestoreOperation> Operations { get; } = new("FormatRestoreOperations", x => x.Id);
    public IEnumerable<IBackupSet> Sets => [Snapshots, Templates, TemplateVersions, Folders, Projects, Rounds,
        Versions, Results, Records, Links, Operations];

    public byte[] Write(int theme)
    {
        Stage = "生成备份";
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            var blocks = new Dictionary<string, BackupBlock>();
            int total = 0;
            void WriteEntry(string name, byte[] data, int? count)
            {
                token.ThrowIfCancellationRequested();
                if (data.Length > MaxBlock || (total += data.Length) > MaxTotal)
                    throw new InvalidDataException("备份超过单块 128 MiB 或总计 256 MiB 的解压上限。");
                if (count.HasValue) blocks.Add(name, new(count.Value, Digest(data)));
                using var entry = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
                entry.Write(data);
            }

            foreach (var set in Sets)
            {
                Block = set.Name;
                WriteEntry(Block, set.Serialize(), set.Rows.Count);
            }
            WriteEntry("Settings.json", JsonSerializer.SerializeToUtf8Bytes(new BackupSettings(theme)), 1);
            var version = typeof(BusinessBackupArchive).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
            WriteEntry(ManifestName, JsonSerializer.SerializeToUtf8Bytes(new BackupManifest(1,
                FinalCheckDbContext.DatabaseSchemaVersion, DateTimeOffset.UtcNow, version, blocks)), null);
        }
        buffer.Position = 0;
        Read(buffer, false);
        return buffer.ToArray();
    }

    public (BackupManifest Manifest, string Digest, int Theme) Read(Stream stream, bool load = true)
    {
        Stage = "检查归档";
        Block = "ZIP";
        if (stream.Length > MaxTotal) throw new InvalidDataException("备份压缩文件超过 256 MiB。");
        var names = Sets.Select(s => s.Name).Append("Settings.json").Append(ManifestName).ToHashSet(StringComparer.Ordinal);
        // Schema 1 writes an ordinary, comment-free ZIP. Bound the directory before ZipArchive materializes its entries.
        Span<byte> end = stackalloc byte[22];
        if (stream.Length < end.Length) throw new InvalidDataException("备份归档不完整。");
        stream.Seek(-end.Length, SeekOrigin.End);
        stream.ReadExactly(end);
        var directorySize = BinaryPrimitives.ReadUInt32LittleEndian(end[12..]);
        var directoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(end[16..]);
        if (!end[..4].SequenceEqual("PK\u0005\u0006"u8) || BinaryPrimitives.ReadUInt16LittleEndian(end[20..]) != 0 ||
            BinaryPrimitives.ReadUInt16LittleEndian(end[10..]) != names.Count || directorySize > 64 * 1024 ||
            (long)directoryOffset + directorySize != stream.Length - end.Length)
            throw new InvalidDataException("归档目录损坏或条目数异常，请使用原始备份。");
        stream.Position = 0;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, true);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            Block = "ZIP";
            if (!names.Remove(entry.FullName)) throw new InvalidDataException("归档包含未知、重复或越界路径。");
            Block = entry.FullName;
            var limit = Block is ManifestName or "Settings.json" ? 64 * 1024 : MaxBlock;
            if (entry.Length < 1 || entry.Length > limit || (total += entry.Length) > MaxTotal)
                throw new InvalidDataException("数据块长度无效或解压大小超过限制。");
        }
        if (names.Count != 0) { Block = names.First(); throw new InvalidDataException("缺少必需的数据块。"); }

        byte[] ReadEntry(string name)
        {
            Block = name;
            var entry = zip.GetEntry(name)!;
            using var input = entry.Open();
            var bytes = new byte[(int)entry.Length];
            for (var offset = 0; offset < bytes.Length;)
            {
                token.ThrowIfCancellationRequested();
                var length = Math.Min(81920, bytes.Length - offset);
                input.ReadExactly(bytes, offset, length);
                offset += length;
            }
            if (input.ReadByte() != -1) throw new InvalidDataException("实际解压大小与声明不符。");
            return bytes;
        }

        Stage = "校验清单";
        var header = ReadEntry(ManifestName);
        var manifest = JsonSerializer.Deserialize<BackupManifest>(header, Strict) ?? throw new InvalidDataException("备份清单为空。");
        if (manifest.BackupSchemaVersion != 1 || manifest.DatabaseSchemaVersion != FinalCheckDbContext.DatabaseSchemaVersion)
            throw new NotSupportedException("不支持此备份或数据库架构版本。");
        if (manifest.CreatedAt == default || string.IsNullOrWhiteSpace(manifest.ApplicationVersion) ||
            manifest.Blocks.Count != zip.Entries.Count - 1)
            throw new InvalidDataException("备份清单不完整。");

        Stage = "校验数据块";
        byte[] Verify(string name, out int count)
        {
            var bytes = ReadEntry(name);
            if (!manifest.Blocks.TryGetValue(name, out var item) || item is null || item.Count < 0 ||
                !Digest(bytes).Equals(item.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("数据块清单缺失或 SHA-256 校验失败。");
            count = item.Count;
            return bytes;
        }
        foreach (var set in Sets)
        {
            var bytes = Verify(set.Name, out var count);
            if (load) set.Load(bytes, Strict, token);
            if (set.Rows.Count != count) throw new InvalidDataException("数据条目数与清单不一致。");
        }
        var settings = JsonSerializer.Deserialize<BackupSettings>(Verify("Settings.json", out var n), Strict);
        if (settings is not { ThemeIndex: >= 0 and <= 2 } || n != 1) throw new InvalidDataException("主题设置无效。");
        return (manifest, Digest(header), settings.ThemeIndex);
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}

internal interface IBackupSet
{
    string Name { get; }
    IReadOnlyCollection<object> Rows { get; }
    Task ReadAsync(FinalCheckDbContext db, CancellationToken token);
    Task<Dictionary<Guid, object>> ReadLocalAsync(FinalCheckDbContext db, CancellationToken token);
    void Load(byte[] bytes, JsonSerializerOptions options, CancellationToken token);
    byte[] Serialize();
    Guid Key(object row);
}

internal sealed class BackupSet<T>(string name, Func<T, Guid> key) : IBackupSet where T : class
{
    public string Name { get; } = name + ".json";
    public Dictionary<Guid, T> Items { get; private set; } = [];
    public IReadOnlyCollection<object> Rows => Items.Values;
    public Guid Key(object row) => key((T)row);
    public async Task ReadAsync(FinalCheckDbContext db, CancellationToken token) =>
        Items = await db.Set<T>().AsNoTracking().ToDictionaryAsync(key, token);
    public async Task<Dictionary<Guid, object>> ReadLocalAsync(FinalCheckDbContext db, CancellationToken token)
    {
        // Payload tables have no alternate keys. Avoid materializing unrelated local document history.
        var query = db.Set<T>().AsNoTracking();
        if (typeof(T) == typeof(StoredDocumentSnapshot) || typeof(T) == typeof(StoredComparisonResult) ||
            typeof(T) == typeof(StoredComparisonRecord) || typeof(T) == typeof(StoredFormatRestoreOperation))
        {
            var found = new Dictionary<Guid, object>();
            foreach (var ids in Items.Keys.Chunk(500))
                await foreach (var row in query.Where(x => ids.Contains(EF.Property<Guid>(x, "Id"))).AsAsyncEnumerable().WithCancellation(token))
                    found.Add(key(row), row);
            return found;
        }
        return await query.ToDictionaryAsync(key, row => (object)row, token);
    }

    public byte[] Serialize() => JsonSerializer.SerializeToUtf8Bytes(Items.Values);
    public void Load(byte[] bytes, JsonSerializerOptions options, CancellationToken token)
    {
        var reader = new Utf8JsonReader(bytes);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) throw new InvalidDataException("数据块必须是数组。");
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            token.ThrowIfCancellationRequested();
            var row = JsonSerializer.Deserialize<T>(ref reader, options);
            if (row is null || key(row) == Guid.Empty || !Items.TryAdd(key(row), row))
                throw new InvalidDataException("记录 ID 为空或重复。");
        }
        if (reader.TokenType != JsonTokenType.EndArray || reader.Read()) throw new InvalidDataException("数据块结构无效。");
    }
}
