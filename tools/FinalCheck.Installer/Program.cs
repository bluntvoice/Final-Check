using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace FinalCheck.Installer
{
    internal sealed class Payload
    {
        public string PackageId { get; set; }
        public string Version { get; set; }
        public string Channel { get; set; }
        public string EmbeddedSetupSha256 { get; set; }
        public long SetupBytes { get; set; }
        public long PublishBytes { get; set; }
        public long PackageBytes { get; set; }
        public string PackageSha256 { get; set; }

        internal static Payload Load()
        {
            using (var input = Assembly.GetExecutingAssembly().GetManifestResourceStream("Installer.json"))
            using (var reader = new StreamReader(input))
                return new JavaScriptSerializer().Deserialize<Payload>(reader.ReadToEnd());
        }

        internal static Stream Open()
        {
            return Assembly.GetExecutingAssembly().GetManifestResourceStream("Setup.exe");
        }

        internal static string Hash(Stream stream)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
        }

        internal void Verify()
        {
            var info = FileVersionInfo.GetVersionInfo(Assembly.GetExecutingAssembly().Location);
            if (PackageId != Installation.PackageId || string.IsNullOrEmpty(Version) ||
                info.ProductVersion != Version || info.FileVersion != Version ||
                !(new[] { "test", "beta", "win" }).Contains(Channel) ||
                SetupBytes <= PackageBytes || PackageBytes <= 0 || PublishBytes <= 0)
                throw new InvalidDataException("安装包版本、通道或应用标识异常。");
            using (var stream = Open())
            {
                if (stream.Length != SetupBytes || Hash(stream) != EmbeddedSetupSha256)
                    throw new InvalidDataException("内嵌安装程序 SHA-256 校验失败。");
                // vpk 1.2.0 appends the same full update archive to the unsigned Setup.
                stream.Position = stream.Length - PackageBytes;
                if (Hash(stream) != PackageSha256)
                    throw new InvalidDataException("原生安装程序中的更新包与完整发布包不一致。");
            }
        }
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length != 0)
            {
                if (args.Length != 1 || args[0] != "--verify-only") return 2;
                try
                {
                    var payload = Payload.Load();
                    payload.Verify();
                    Console.WriteLine(new JavaScriptSerializer().Serialize(payload));
                    return 0;
                }
                catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            try
            {
                using (var wizard = new Wizard(Installer.ForCurrentUser(Payload.Load())))
                    Application.Run(wizard);
                return 0;
            }
            catch (Exception error)
            {
                MessageBox.Show("无法启动安装向导。\n" + error.Message, "Final Check", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }
    }

    internal sealed class Installer
    {
        private readonly string config;
        private readonly string defaultInstall;
        private readonly PathPolicy policy;
        private readonly Func<IEnumerable<string>> registrations;
        private readonly DataLocation storage;
        private readonly Payload payload;
        private readonly string existingInstall;
        private readonly string existingData;
        internal string InstallPath { get; private set; }
        internal string DataPath { get; private set; }
        internal bool Maintenance { get { return existingInstall.Length != 0; } }
        internal bool Preserve { get { return existingData.Length != 0; } }
        internal string Version { get { return payload.Version; } }

        internal static Installer ForCurrentUser(Payload payload)
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local)) throw new IOException("无法定位本地应用数据目录。");
            var excluded = new[] { Path.GetTempPath(), Path.Combine(Environment.SystemDirectory, @"..\Temp"),
                Environment.GetEnvironmentVariable("OneDrive"), Environment.GetEnvironmentVariable("OneDriveConsumer"),
                Environment.GetEnvironmentVariable("OneDriveCommercial") };
            var policy = new PathPolicy(excluded, p => new DriveInfo(p).DriveType,
                p => new DriveInfo(p).AvailableFreeSpace, SafeFiles.Attributes);
            return new Installer(payload, local, policy, Registrations);
        }

        internal Installer(Payload payload, string local, PathPolicy policy, Func<IEnumerable<string>> registrations)
        {
            this.payload = payload;
            this.policy = policy;
            this.registrations = registrations;
            config = policy.Validate(Path.Combine(local, "FinalCheck"));
            defaultInstall = Path.Combine(local, Installation.PackageId);
            storage = new DataLocation(config, policy.Validate);
            existingInstall = Installation.Detect(defaultInstall, registrations(), policy.Validate);
            existingData = storage.Detect();
            InstallPath = Maintenance ? existingInstall : defaultInstall;
            DataPath = Preserve ? existingData : Path.Combine(config, "Data");
        }

        private static IEnumerable<string> Registrations()
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            using (var user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view))
            using (var key = user.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + Installation.PackageId, false))
            {
                if (key == null) continue;
                var path = key.GetValue("InstallLocation") as string;
                if (string.IsNullOrWhiteSpace(path)) throw new IOException("卸载注册信息缺少安装位置。");
                var uninstall = key.GetValue("UninstallString") as string;
                if (uninstall != null && !string.Equals(uninstall, "\"" + Path.Combine(path, "Update.exe") +
                    "\" --uninstall", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("卸载命令与注册的安装位置不一致。");
                yield return path;
            }
        }

        private void Recheck()
        {
            if (Installation.Detect(defaultInstall, registrations(), policy.Validate) != existingInstall ||
                storage.Detect() != existingData)
                throw new IOException("现有安装或数据位置已变化，请关闭并重新打开向导。");
            policy.Validate(InstallPath);
            policy.Validate(DataPath);
            if (!Maintenance) SafeFiles.RequireEmpty(InstallPath);
            if (!Preserve) SafeFiles.RequireEmpty(DataPath);
        }

        internal void Install(string program, string data, Action<string> progress)
        {
            using (var mutex = new Mutex(false, @"Local\FinalCheck.Installer.Mutex"))
            {
                try
                {
                    if (!mutex.WaitOne(0)) throw new IOException("另一个安装向导正在执行安装。");
                }
                catch (AbandonedMutexException) { /* Owned now. Recheck all disk state below. */ }
                try { Execute(program, data, progress); }
                finally { mutex.ReleaseMutex(); }
            }
        }

        private void Execute(string program, string data, Action<string> progress)
        {
            progress("校验安装包");
            payload.Verify();
            progress("检查路径、权限和磁盘空间");
            InstallPath = policy.Validate(program);
            DataPath = policy.Validate(data);
            if (!Preserve && string.Equals(DataPath, config, StringComparison.OrdinalIgnoreCase))
                throw new IOException("新数据目录不能占用启动配置目录。");
            if ((Maintenance && existingInstall != InstallPath) || (Preserve && existingData != DataPath))
                throw new IOException("不能更改现有安装或数据位置。");
            var temp = Path.GetTempPath();
            policy.CheckPair(InstallPath, DataPath, config, temp, payload.SetupBytes, payload.PublishBytes);
            Recheck();
            SafeFiles.Probe(InstallPath);
            SafeFiles.Probe(DataPath);
            if (!Preserve) SafeFiles.Probe(config);

            progress("准备原生安装程序");
            var folder = Path.Combine(temp, "FinalCheck-" + Guid.NewGuid().ToString("N"));
            var setup = Path.Combine(folder, "Setup.exe");
            Directory.CreateDirectory(folder);
            bool created = false;
            try
            {
                using (var output = new FileStream(setup, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var input = Payload.Open())
                {
                    created = true;
                    input.CopyTo(output);
                    output.Flush(true);
                }
                using (var pinned = new FileStream(setup, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (Payload.Hash(pinned) != payload.EmbeddedSetupSha256)
                        throw new IOException("临时安装程序校验失败。");
                    Recheck();
                    progress("安装程序文件");
                    // Framework has no ArgumentList. Policy rejects quotes and strips trailing slashes.
                    var start = new ProcessStartInfo(setup, "--installto \"" + InstallPath + "\" --silent")
                    {
                        UseShellExecute = false, WorkingDirectory = folder
                    };
                    using (var process = Process.Start(start))
                    {
                        process.WaitForExit();
                        if (process.ExitCode != 0)
                            throw new IOException("原生安装程序返回错误码 " + process.ExitCode + "。");
                    }
                }
                progress("核验安装位置与版本");
                Installation.Verify(InstallPath, payload.Version, payload.Channel);
                var locations = registrations().Select(policy.Validate).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (locations.Length != 1 || !string.Equals(locations[0], InstallPath, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("未能确认安装后的卸载注册位置。");
                progress("确认数据存储位置");
                if (Preserve)
                {
                    if (existingData != storage.Detect()) throw new IOException("原数据位置已变化，请检查启动配置。");
                }
                else storage.Initialize(DataPath);
            }
            finally
            {
                if (created) File.Delete(setup);
                Directory.Delete(folder, false);
            }
        }

        internal void Launch()
        {
            var current = Path.Combine(InstallPath, "current");
            using (Process.Start(new ProcessStartInfo(Path.Combine(current, Installation.Desktop))
                { WorkingDirectory = current, UseShellExecute = false })) { }
        }
    }
}
