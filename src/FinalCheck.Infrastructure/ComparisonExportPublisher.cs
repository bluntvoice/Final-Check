using System.Security.Cryptography;
using FinalCheck.Core.Comparisons;
using FinalCheck.Core.Storage;

namespace FinalCheck.Infrastructure;

public sealed class ComparisonExportPublisher(IDataRootProvider roots, IPlatformStoragePaths platform) : IBusinessBackupPublisher
{
    private bool Internal(string path)
    {
        var full = Path.GetFullPath(path).Normalize();
        bool Within(string root)
        {
            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).Normalize();
            return full.Equals(folder, StringComparison.OrdinalIgnoreCase) ||
                full.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        return Within(roots.CurrentDataRoot) || Within(platform.ConfigurationDirectory) ||
            Within(platform.DefaultDataRoot) || Within(platform.LegacyDataRoot);
    }

    public string? SuggestDirectory(ComparisonFile current)
    {
        ArgumentNullException.ThrowIfNull(current);
        try
        {
            if (!ValidPath(current.Path)) return null;
            var directory = Path.GetDirectoryName(current.Path);
            if (!Directory.Exists(directory) || Internal(directory)) return null;
            ExportPathSafety.RejectLinks(directory);
            return directory;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        { return null; }
    }

    public Task<ComparisonExportResult> PublishAsync(ComparisonExportRequest request, IEnumerable<string> originals,
        Func<byte[]> render, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var record = request.Data.Record;
        return PublishFileAsync(request.Destination, request.Choice, request.ConflictSha256,
            ComparisonExportNames.Extension(request.Format), originals.Append(record.BaselineFile.Path).Append(record.CurrentFile.Path), render, token);
    }

    public Task<ComparisonExportResult> PublishAsync(BackupExportRequest request, IEnumerable<string> originals,
        Func<byte[]> render, CancellationToken token) =>
        PublishFileAsync(request.Destination, request.Choice, request.ConflictSha256, BackupExportRequest.Extension, originals, render, token);

    private async Task<ComparisonExportResult> PublishFileAsync(string path, ExportConflictChoice choice, string? conflictSha256, string extension,
        IEnumerable<string> originals, Func<byte[]> render, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(originals);
        ArgumentNullException.ThrowIfNull(render);
        if (choice == ExportConflictChoice.Cancel) return Cancelled;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!Enum.IsDefined(choice) || !ValidPath(path) ||
                !path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                return Failed("请填写与导出格式一致的完整本地文件路径。");

            var target = Path.GetFullPath(path);
            var parent = Path.GetDirectoryName(target)!;
            var sources = originals
                .Select(p => Path.GetFullPath(p).Normalize()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (Internal(target) || sources.Contains(target.Normalize()))
                return Failed("不能覆盖合同、模板或写入内部数据目录。");
            ExportPathSafety.RejectLinks(target);
            if (!Directory.Exists(parent) || Directory.Exists(target))
                return Failed("目录不存在或目标为文件夹，请重新选择。");

            var overwrite = choice == ExportConflictChoice.Overwrite;
            if (choice == ExportConflictChoice.Rename)
            {
                var stem = Path.GetFileName(target)[..^extension.Length];
                for (var n = 1; ; n++)
                {
                    token.ThrowIfCancellationRequested();
                    target = Path.Combine(parent, $"{stem} ({n}){extension}");
                    if (!sources.Contains(target.Normalize()) && !Path.Exists(target)) break;
                }
                ExportPathSafety.RejectLinks(target);
            }
            else if (File.Exists(target))
            {
                var hash = await HashAsync(target, token);
                if (!overwrite || conflictSha256 != hash)
                    return Conflict(target, hash, overwrite);
            }
            else if (overwrite) return Failed("待覆盖文件已移走，请重新导出。");

            var bytes = render();
            token.ThrowIfCancellationRequested();
            ExportPathSafety.RejectLinks(target);
            var temporary = Path.Combine(parent, $".finalcheck-{Guid.NewGuid():N}.tmp");
            var owned = false;
            try
            {
                await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                {
                    owned = true;
                    await output.WriteAsync(bytes, token);
                    output.Flush(true);
                }
                ExportPathSafety.RejectLinks(temporary);
                if (await HashAsync(temporary, token) != Convert.ToHexStringLower(SHA256.HashData(bytes)))
                    return Failed("临时文件校验失败，已停止导出。");
                ExportPathSafety.RejectLinks(target);
                if (overwrite)
                {
                    var hash = await HashAsync(target, token);
                    if (hash != conflictSha256) return Conflict(target, hash, true);
                }
                token.ThrowIfCancellationRequested();
                File.Move(temporary, target, overwrite);
                owned = false;
                return new(ComparisonExportStatus.Completed, "已导出到 " + target, target);
            }
            finally
            {
                if (owned) File.Delete(temporary);
            }
        }
        catch (OperationCanceledException) { return Cancelled; }
        catch (UnauthorizedAccessException) { return Failed("没有写入权限，请选择可写的本地目录。"); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or NotSupportedException)
        { return Failed("导出失败，请检查路径、文件占用和磁盘空间，避免符号链接或目录联接。"); }
    }

    private static readonly System.Buffers.SearchValues<char> InvalidCharacters = System.Buffers.SearchValues.Create("<>:\"|?*");

    private static bool ValidPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith("//", StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(path)) ||
            path.Any(c => char.IsControl(c) || c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069')) return false;
        if (OperatingSystem.IsWindows() && (!char.IsAsciiLetter(path[0]) || path[1] != ':')) return false;
        foreach (var part in path[Path.GetPathRoot(path)!.Length..].Split('/','\\'))
        {
            if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') || part.AsSpan().ContainsAny(InvalidCharacters)) return false;
            var name = part.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                name.Length == 4 && name[..3] is "COM" or "LPT" && "0123456789¹²³".Contains(name[3])) return false;
        }
        return true;
    }

    private static async Task<string> HashAsync(string path, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token));
    }

    private static readonly ComparisonExportResult Cancelled = new(ComparisonExportStatus.Cancelled, "已取消导出。");
    private static ComparisonExportResult Failed(string message) => new(ComparisonExportStatus.Failed, message);
    private static ComparisonExportResult Conflict(string path, string hash, bool changed) =>
        new(ComparisonExportStatus.Conflict, changed ? "目标已变化，请重新确认覆盖。" : "同名文件已存在，请选择处理方式。", path, hash);
}
