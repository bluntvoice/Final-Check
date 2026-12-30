using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace FinalCheck.Installer
{
    internal static class Installation
    {
        internal const string PackageId = "FinalCheck.App";
        internal const string Desktop = "FinalCheck.Desktop.exe";
        private static readonly char[] ArchiveSeparator = { '/' };

        internal static string Detect(string defaultPath, IEnumerable<string> registrations, Func<string, string> validate)
        {
            var locations = registrations.Select(validate).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (locations.Length > 1) throw new IOException("发现多个安装位置，请先核对卸载注册信息。");
            if (locations.Length == 0 || !string.Equals(defaultPath, locations[0], StringComparison.OrdinalIgnoreCase))
            {
                SafeFiles.CheckParents(defaultPath, SafeFiles.Attributes);
                if (SafeFiles.Exists(Path.Combine(defaultPath, "Update.exe")) ||
                    SafeFiles.Exists(Path.Combine(defaultPath, "current")))
                    throw new IOException("默认目录存在未匹配的安装记录，请先检查：" + defaultPath);
            }
            if (locations.Length == 0) return string.Empty;
            Verify(locations[0], "", "");
            return locations[0];
        }

        private static string Manifest(Stream input, string version, string channel)
        {
            using (var reader = XmlReader.Create(input, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4194304
            }))
            {
                var metadata = XDocument.Load(reader).Descendants().Single(e => e.Name.LocalName == "metadata");
                Func<string, string> field = name => metadata.Elements(metadata.Name.Namespace + name)
                    .Select(e => e.Value).SingleOrDefault() ?? string.Empty;
                var actual = field("version");
                if (field("id") != PackageId ||
                    (version.Length != 0 && actual != version) ||
                    (channel.Length != 0 && field("channel") != channel))
                    throw new InvalidDataException("安装清单中的应用标识、版本或通道不匹配。");
                return actual;
            }
        }

        internal static void Verify(string path, string version, string channel)
        {
            var current = Path.Combine(path, "current");
            var packages = Path.Combine(path, "packages");
            SafeFiles.CheckParents(current, SafeFiles.Attributes);
            SafeFiles.CheckParents(packages, SafeFiles.Attributes);
            var manifest = Path.Combine(current, "sq.version");
            foreach (var file in new[] { manifest, Path.Combine(path, "Update.exe") })
                if (!SafeFiles.Exists(file) || !File.Exists(file))
                    throw new IOException("注册位置缺少必要的安装文件：" + file);
            string installed;
            using (var stream = File.OpenRead(manifest)) installed = Manifest(stream, version, channel);

            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "current", "packages", "Update.exe", "Final Check.exe", Desktop
            };
            foreach (var entry in Directory.EnumerateFileSystemEntries(path))
            {
                SafeFiles.Exists(entry);
                var name = Path.GetFileName(entry);
                if (!allowed.Contains(name) || (Directory.Exists(entry) && entry != packages && entry != current))
                    throw Conflict(entry);
            }
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "sq.version", Desktop };
            if (Directory.Exists(packages))
            {
                foreach (var file in Directory.EnumerateFileSystemEntries(packages))
                {
                    SafeFiles.Exists(file);
                    var name = Path.GetFileName(file);
                    if (name == ".velopack_lock" && File.Exists(file)) continue;
                    if (!name.StartsWith(PackageId + "-", StringComparison.OrdinalIgnoreCase) ||
                        !name.EndsWith("-full.nupkg", StringComparison.OrdinalIgnoreCase) || !File.Exists(file))
                        throw Conflict(file);
                    using (var stream = File.OpenRead(file))
                    using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
                    {
                        var spec = zip.Entries.Single(e => e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase));
                        using (var input = spec.Open())
                            if (Manifest(input, "", "") != installed) continue;
                        foreach (var item in zip.Entries)
                        {
                            var parts = item.FullName.Split(ArchiveSeparator, 3);
                            if (parts.Length == 3 && parts[0] == "lib")
                                files.Add(Uri.UnescapeDataString(parts[2]).Replace('/', Path.DirectorySeparatorChar));
                        }
                    }
                }
            }
            CheckContents(current, current, files);
            if (version.Length != 0 && !File.Exists(Path.Combine(current, Desktop)))
                throw new IOException("安装后缺少主程序：" + Desktop);
        }

        private static void CheckContents(string root, string directory, HashSet<string> files)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                SafeFiles.Exists(entry);
                var relative = entry.Substring(root.Length + 1);
                if (Directory.Exists(entry))
                {
                    if (!files.Any(p => p.StartsWith(relative + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                        throw Conflict(entry);
                    CheckContents(root, entry, files);
                }
                else if (!files.Contains(relative)) throw Conflict(entry);
            }
        }

        private static IOException Conflict(string file)
        {
            return new IOException("安装目录中有无法识别的文件或目录，已停止以保护现有文件：" + file);
        }
    }
}
