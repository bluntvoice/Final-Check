using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace FinalCheck.Installer
{
    internal static class SafeFiles
    {
        // Exists() hides access failures. Only a missing component counts as absent.
        internal static FileAttributes? Attributes(string path)
        {
            try { return File.GetAttributes(path); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        internal static bool Exists(string path)
        {
            var attributes = Attributes(path);
            if ((attributes & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint)
                throw new IOException("不能使用符号链接或目录联接：" + path);
            return attributes.HasValue;
        }

        internal static void CheckParents(string path, Func<string, FileAttributes?> inspect)
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root)) throw new IOException("路径缺少磁盘根目录。");
            var current = root;
            foreach (var part in path.Substring(root.Length).Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, part);
                var attributes = inspect(current);
                if (!attributes.HasValue) break;
                if ((attributes.Value & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("不能使用符号链接或目录联接：" + current);
                if ((attributes.Value & FileAttributes.Directory) == 0)
                    throw new IOException("路径被文件占用：" + current);
            }
        }

        internal static void RequireEmpty(string path)
        {
            if (Exists(path) && Directory.EnumerateFileSystemEntries(path).Any())
                throw new IOException("请选择空目录，已有文件不会被覆盖：" + path);
        }

        internal static void Probe(string path)
        {
            // Probe the closest existing parent without creating the selected data root early.
            while (!Exists(path))
            {
                var parent = Directory.GetParent(path);
                if (parent == null) throw new IOException("无法访问磁盘：" + path);
                path = parent.FullName;
            }
            var file = Path.Combine(path, ".finalcheck-probe-" + Guid.NewGuid().ToString("N"));
            var renamed = file + ".renamed";
            var stream = new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            try
            {
                using (stream)
                {
                    stream.WriteByte(70);
                    stream.Flush(true);
                    stream.Position = 0;
                    if (stream.ReadByte() != 70) throw new IOException("目录写入验证失败：" + path);
                }
                File.Move(file, renamed);
                file = renamed;
            }
            finally { File.Delete(file); }
        }
    }

    internal sealed class PathPolicy
    {
        internal const long Margin = 64L * 1024 * 1024;
        private readonly string[] excluded;
        private readonly Func<string, DriveType> driveType;
        private readonly Func<string, long> freeBytes;
        private readonly Func<string, FileAttributes?> inspect;
        private static readonly Regex Reserved = new Regex(
            @"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³]) *(?:\.|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal PathPolicy(IEnumerable<string> excluded, Func<string, DriveType> driveType,
            Func<string, long> freeBytes, Func<string, FileAttributes?> inspect)
        {
            this.excluded = excluded.Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => Path.GetFullPath(p).TrimEnd('\\')).ToArray();
            this.driveType = driveType;
            this.freeBytes = freeBytes;
            this.inspect = inspect;
        }

        internal static bool Overlaps(string a, string b)
        {
            return (a + "\\").StartsWith(b + "\\", StringComparison.OrdinalIgnoreCase) ||
                   (b + "\\").StartsWith(a + "\\", StringComparison.OrdinalIgnoreCase);
        }

        internal string Validate(string input)
        {
            if (string.IsNullOrWhiteSpace(input) || !Regex.IsMatch(input, @"^[a-zA-Z]:[\\/]"))
                throw new IOException("请填写本机固定磁盘的绝对路径，不能使用网络或相对路径。");
            var path = input.Replace('/', '\\').TrimEnd('\\');
            if (path.Length <= 3) throw new IOException("不能选择盘符根目录。");
            foreach (var part in path.Substring(3).Split('\\'))
            {
                if (part.Length == 0 || part[part.Length - 1] == '.' ||
                    part[part.Length - 1] == ' ' || Reserved.IsMatch(part) ||
                    part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    throw new IOException("路径含有非法名称、尾随点或空格：" + part);
            }
            if (driveType(path.Substring(0, 3)) != DriveType.Fixed)
                throw new IOException("只支持本机固定磁盘：" + path);
            // Inspect before normalizing so a short-name alias cannot bypass a link check.
            SafeFiles.CheckParents(path, inspect);
            path = Path.GetFullPath(path);
            if (excluded.Any(p => Overlaps(path, p)))
                throw new IOException("目录不能与临时目录或已知同步目录重叠：" + path);
            return path;
        }

        internal void CheckPair(string install, string data, string config, string temp, long setupBytes, long publishBytes)
        {
            if (Overlaps(install, data) || Overlaps(install, config))
                throw new IOException("程序目录不能与数据目录或启动配置目录相同或互相包含。");
            if ((config + "\\").StartsWith(data + "\\", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(data, config, StringComparison.OrdinalIgnoreCase))
                throw new IOException("数据目录不能占用启动配置目录。");

            var budgets = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            Reserve(budgets, install, checked(setupBytes + publishBytes + Margin));
            Reserve(budgets, data, Margin);
            Reserve(budgets, temp, setupBytes);
            foreach (var pair in budgets)
                if (freeBytes(pair.Key) < pair.Value)
                    throw new IOException("磁盘空间不足：" + pair.Key + " 需要至少 " + (pair.Value / 1048576 + 1) + " MiB。");
        }

        private static void Reserve(Dictionary<string, long> budgets, string path, long bytes)
        {
            var drive = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(drive)) throw new IOException("无法确认磁盘空间：" + path);
            long current;
            budgets.TryGetValue(drive, out current);
            budgets[drive] = checked(current + bytes);
        }
    }
}
