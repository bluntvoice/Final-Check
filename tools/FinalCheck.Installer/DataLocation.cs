using System;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;

namespace FinalCheck.Installer
{
    // FileStorageBootstrapStore uses Web JSON, the separate identity uses CLR names.
    [DataContract]
    internal sealed class Root
    {
        internal Root(string path)
        {
            Path = path;
            RootId = Guid.NewGuid();
            LayoutVersion = 1;
            Generation = 1;
        }

        [DataMember(Name = "path", IsRequired = true)] internal string Path { get; set; }
        [DataMember(Name = "rootId", IsRequired = true)] internal Guid RootId { get; set; }
        [DataMember(Name = "layoutVersion", IsRequired = true)] internal int LayoutVersion { get; set; }
        [DataMember(Name = "generation", IsRequired = true)] internal long Generation { get; set; }
    }

    [DataContract]
    internal sealed class Identity
    {
        internal Identity(Root root)
        {
            Path = root.Path;
            RootId = root.RootId;
            LayoutVersion = root.LayoutVersion;
            Generation = root.Generation;
        }

        [DataMember(IsRequired = true)] internal string Path { get; set; }
        [DataMember(IsRequired = true)] internal Guid RootId { get; set; }
        [DataMember(IsRequired = true)] internal int LayoutVersion { get; set; }
        [DataMember(IsRequired = true)] internal long Generation { get; set; }
    }

    [DataContract]
    internal sealed class Bootstrap
    {
        internal Bootstrap(Root root)
        {
            SchemaVersion = 1;
            Current = LastKnownGood = root;
            DatabaseInitialized = false;
        }

        [DataMember(Name = "schemaVersion", IsRequired = true)] internal int SchemaVersion { get; set; }
        [DataMember(Name = "current", IsRequired = true)] internal Root Current { get; set; }
        [DataMember(Name = "lastKnownGood", IsRequired = true)] internal Root LastKnownGood { get; set; }
        [DataMember(Name = "databaseInitialized", IsRequired = true)] internal bool DatabaseInitialized { get; set; }
    }

    internal sealed class DataLocation
    {
        private const string Marker = ".finalcheck-root.json";
        private const string Database = "finalcheck.db";
        private readonly string config;
        private readonly string locator;
        private readonly Func<string, string> validate;

        internal DataLocation(string config, Func<string, string> validate)
        {
            this.config = config;
            this.validate = validate;
            locator = Path.Combine(config, "bootstrap.json");
        }

        private static T Read<T>(string path) where T : class
        {
            using (var file = File.OpenRead(path))
            {
                var result = new DataContractJsonSerializer(typeof(T)).ReadObject(file) as T;
                if (result == null) throw new InvalidDataException("启动配置为空：" + path);
                return result;
            }
        }

        internal string Detect()
        {
            SafeFiles.CheckParents(config, SafeFiles.Attributes);
            if (SafeFiles.Exists(locator))
            {
                var value = Read<Bootstrap>(locator);
                if (value.SchemaVersion != 1 || value.Current == null || value.LastKnownGood == null)
                    throw new InvalidDataException("无法识别现有启动配置，请先恢复数据。");
                var root = value.Current;
                var good = value.LastKnownGood;
                var path = validate(root.Path);
                if (root.RootId == Guid.Empty || root.Generation < 1 || root.LayoutVersion != 1 ||
                    root.RootId != good.RootId || root.Generation != good.Generation ||
                    good.LayoutVersion != 1 || !string.Equals(path, validate(good.Path), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("启动配置中的数据身份或路径不一致。");

                var marker = Path.Combine(path, Marker);
                if (!SafeFiles.Exists(marker)) throw new IOException("已有数据位置不可用或身份文件缺失：" + path);
                var identity = Read<Identity>(marker);
                if (root.RootId != identity.RootId || root.Generation != identity.Generation ||
                    root.LayoutVersion != identity.LayoutVersion ||
                    !string.Equals(path, validate(identity.Path), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("数据位置的身份与启动配置不符：" + path);
                if (!SafeFiles.Exists(Path.Combine(path, Database)) && (value.DatabaseInitialized ||
                    Directory.EnumerateFileSystemEntries(path).Any(p => p != marker)))
                    throw new IOException("已有数据目录缺少数据库，请先恢复：" + path);
                return path;
            }

            var standard = Path.Combine(config, "Data");
            SafeFiles.CheckParents(standard, SafeFiles.Attributes);
            var legacy = SafeFiles.Exists(Path.Combine(config, Database));
            var present = SafeFiles.Exists(Path.Combine(standard, Database));
            if (legacy && present) throw new IOException("同时发现两份数据库且缺少启动配置，请先恢复。");
            if (legacy || present) return validate(legacy ? config : standard);
            if (SafeFiles.Exists(config) && Directory.EnumerateFileSystemEntries(config)
                .Select(Path.GetFileName).Any(name => name != "Data" && name != "bootstrap.lock" &&
                    name != "startup-diagnostic.log"))
                throw new IOException("发现旧数据或配置残留，请先检查：" + config);
            SafeFiles.RequireEmpty(standard);
            return string.Empty;
        }

        internal void Initialize(string selected)
        {
            var path = validate(selected);
            if (string.Equals(path, config, StringComparison.OrdinalIgnoreCase))
                throw new IOException("新数据目录不能占用启动配置目录。");
            SafeFiles.CheckParents(config, SafeFiles.Attributes);
            Directory.CreateDirectory(config);
            var gate = Path.Combine(config, "bootstrap.lock");
            SafeFiles.Exists(gate);
            using (new FileStream(gate, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                if (Detect().Length != 0) throw new IOException("数据位置已发生变化，已停止初始化。");
                SafeFiles.RequireEmpty(path);
                Directory.CreateDirectory(path);
                SafeFiles.CheckParents(path, SafeFiles.Attributes);
                SafeFiles.RequireEmpty(path);
                var root = new Root(path);
                Publish(Path.Combine(path, Marker), new Identity(root));
                Publish(locator, new Bootstrap(root));
                if (Detect() != path) throw new IOException("启动配置回读失败，请检查数据位置。");
            }
        }

        private static void Publish<T>(string path, T value) where T : class
        {
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var serializer = new DataContractJsonSerializer(typeof(T));
            byte[] bytes;
            using (var buffer = new MemoryStream())
            {
                serializer.WriteObject(buffer, value);
                bytes = buffer.ToArray();
            }
            var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                using (file)
                {
                    file.Write(bytes, 0, bytes.Length);
                    file.Flush(true);
                }
                if (!File.ReadAllBytes(temp).SequenceEqual(bytes)) throw new IOException("临时文件校验失败：" + temp);
                Read<T>(temp);
                File.Move(temp, path); // Same directory, never replace an existing locator or identity.
            }
            finally { File.Delete(temp); }
            if (!File.ReadAllBytes(path).SequenceEqual(bytes)) throw new IOException("配置发布后校验失败：" + path);
        }
    }
}
