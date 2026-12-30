using System.IO.Compression;
using System.Runtime.Serialization;
using FinalCheck.Installer;

namespace FinalCheck.Data.Tests;

public sealed class InstallerWizardTests
{
    private static PathPolicy Policy(DriveType drive = DriveType.Fixed, long free = long.MaxValue,
        Func<string, FileAttributes?>? inspect = null) =>
        new([@"D:\Temp", @"E:\用户\OneDrive"], _ => drive, _ => free, inspect ?? (_ => null));

    [Fact]
    public void WindowsPathsAcceptLocalChineseAndSpacesAndRefuseUnsafeSegments()
    {
        if (!OperatingSystem.IsWindows()) return;
        var policy = Policy();
        Assert.Equal(@"D:\应用\Final Check", policy.Validate(@"D:\应用\Final Check\"));
        Assert.Equal(@"E:\合同 数据", policy.Validate(@"E:/合同 数据"));
        foreach (string path in new[] { @"D:\", @"\\server\share", @"\\?\D:\folder", "D:relative", "relative",
            @"D:\Temp", @"d:\temp\app", @"E:\用户", @"E:\用户\OneDrive\业务", @"D:\a.\b",
            @"D:\bad \a", @"D:\path ", @"D:\..\app", @"D:\a:b", @"D:\CON.txt", "D:\\a\"b" })
            Assert.Throws<IOException>(() => policy.Validate(path));
        Assert.Throws<IOException>(() => Policy(DriveType.Network).Validate(@"D:\program"));
        Assert.Throws<IOException>(() => Policy(DriveType.Removable).Validate(@"E:\program"));
        var linked = Policy(inspect: p => p == @"D:\parent\link"
            ? FileAttributes.Directory | FileAttributes.ReparsePoint : FileAttributes.Directory);
        Assert.Throws<IOException>(() => linked.Validate(@"D:\parent\link\child"));
    }

    [Theory]
    [InlineData(@"D:\App", @"d:\app")]
    [InlineData(@"D:\App", @"D:\App\Data")]
    [InlineData(@"D:\App\Sub", @"D:\App")]
    public void InstallAndDataCannotOverlap(string program, string data)
    {
        Assert.True(PathPolicy.Overlaps(program, data));
        Assert.False(PathPolicy.Overlaps(program, @"D:\Application"));
    }

    [Fact]
    public void SharedDiskRequiresEnoughSpaceForAllThreeLocations()
    {
        if (!OperatingSystem.IsWindows()) return;
        var policy = Policy(free: PathPolicy.Margin * 2 + 1024);
        policy.CheckPair(@"D:\App", @"E:\Data", @"C:\Config", @"D:\Temp", 1024, 1024);
        Assert.Throws<IOException>(() =>
            policy.CheckPair(@"D:\App", @"D:\Data", @"C:\Config", @"D:\Temp", 1024, 1024));
        Assert.Throws<IOException>(() =>
            policy.CheckPair(@"C:\Config\App", @"D:\Data", @"C:\Config", @"D:\Temp", 1024, 1024));
    }

    [Fact]
    public void NonEmptyTargetsAreRejectedAndProbesLeaveNothingBehind()
    {
        using var fixture = new StorageFixture();
        var folder = Directory.CreateDirectory(fixture.DirectoryPath).FullName;
        var target = Path.Combine(folder, "not yet created");
        SafeFiles.RequireEmpty(target);
        SafeFiles.Probe(target);
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
        var other = Path.Combine(folder, "other.txt");
        File.WriteAllText(other, "keep");
        Assert.Throws<IOException>(() => SafeFiles.RequireEmpty(folder));
        Assert.Equal("keep", File.ReadAllText(other));
    }

    [Fact]
    public void RegistrationAndDiskMustAgreeAndUnknownItemsBlockMaintenance()
    {
        using var fixture = new StorageFixture();
        var install = fixture.Paths.InstallDirectory;
        var standard = Path.Combine(fixture.DirectoryPath, "default");
        string Detect(params string[] locations) => Installation.Detect(standard, locations, Path.GetFullPath);
        Assert.Empty(Detect());
        Assert.False(Directory.Exists(fixture.DirectoryPath));
        Assert.Throws<IOException>(() => Detect(install));
        Assert.Throws<IOException>(() => Detect(install, standard));
        var current = Directory.CreateDirectory(Path.Combine(install, "current")).FullName;
        var manifest = Path.Combine(current, "sq.version");
        File.WriteAllText(Path.Combine(install, "Update.exe"), "fixture");
        File.WriteAllText(manifest, "<package><metadata><id>Other</id></metadata></package>");
        Assert.Throws<InvalidDataException>(() => Detect(install));
        const string xml = "<package xmlns='urn:test'><metadata><id>FinalCheck.App</id><version>1.0.0</version><channel>test</channel></metadata></package>";
        File.WriteAllText(manifest, xml);
        Assert.Equal(install, Detect(install, install));
        Assert.Throws<IOException>(() => Installation.Detect(install, [], Path.GetFullPath));
        Assert.Throws<IOException>(() => Installation.Verify(install, "1.0.0", "test"));
        File.WriteAllText(Path.Combine(current, Installation.Desktop), "fixture");
        Assert.Throws<InvalidDataException>(() => Installation.Verify(install, "1.0.1", "test"));
        Assert.Throws<InvalidDataException>(() => Installation.Verify(install, "1.0.0", "win"));
        var packages = Directory.CreateDirectory(Path.Combine(install, "packages")).FullName;
        using (var zip = ZipFile.Open(Path.Combine(packages, "FinalCheck.App-1.0.0-test-full.nupkg"), ZipArchiveMode.Create))
        {
            zip.CreateEntry("lib/app/zh-CN/FinalCheck.resources.dll");
            using var writer = new StreamWriter(zip.CreateEntry("FinalCheck.App.nuspec").Open());
            writer.Write(xml);
        }
        var language = Directory.CreateDirectory(Path.Combine(current, "zh-CN")).FullName;
        File.WriteAllText(Path.Combine(language, "FinalCheck.resources.dll"), "fixture");
        Installation.Verify(install, "1.0.0", "test");
        foreach (var path in new[] { install, current, language, packages })
        {
            var unknown = Path.Combine(path, "contract.docx");
            File.WriteAllText(unknown, "keep");
            Assert.Throws<IOException>(() => Detect(install));
            Assert.Equal("keep", File.ReadAllText(unknown));
            File.Delete(unknown);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WizardAndApplicationShareIdentityAndCanInitializeSqlite(bool useDefault)
    {
        using var fixture = new StorageFixture();
        var storage = new DataLocation(fixture.Paths.ConfigurationDirectory, Path.GetFullPath);
        var path = useDefault ? fixture.Paths.DefaultDataRoot : Path.Combine(fixture.DirectoryPath, "合同 data");
        Assert.Empty(storage.Detect());
        Assert.False(Directory.Exists(fixture.DirectoryPath));
        storage.Initialize(path);
        var saved = fixture.Bootstrap.Load()!;
        Assert.Equal(1, saved.SchemaVersion);
        Assert.Equal(saved.Current, saved.LastKnownGood);
        Assert.Equal(1, saved.Current.Generation);
        Assert.Equal(1, saved.Current.LayoutVersion);
        Assert.NotEqual(Guid.Empty, saved.Current.RootId);
        var resolution = await fixture.Resolver.ResolveAsync();
        Assert.Equal("ExistingBootstrap", resolution.RecoveryCode);
        Assert.Equal(path, resolution.Provider.CurrentDataRoot);
        Assert.False(resolution.DatabaseInitialized);
        Assert.False(File.Exists(resolution.Provider.DatabasePath));
        await fixture.CreateDatabaseAsync(resolution.Provider.DatabasePath);
        await fixture.Resolver.MarkDatabaseInitializedAsync();
        Assert.True((await fixture.Resolver.ResolveAsync()).DatabaseInitialized);
        var bytes = File.ReadAllBytes(fixture.Bootstrap.BootstrapPath);
        Assert.Equal(path, storage.Detect());
        Assert.Throws<IOException>(() => storage.Initialize(Path.Combine(fixture.DirectoryPath, "other")));
        Assert.Equal(bytes, File.ReadAllBytes(fixture.Bootstrap.BootstrapPath));
        Assert.Empty(Directory.EnumerateFiles(fixture.DirectoryPath, "*.tmp", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExistingDatabaseIsLockedEvenWithoutLocator(bool legacy)
    {
        using var fixture = new StorageFixture();
        var root = legacy ? fixture.Paths.LegacyDataRoot : fixture.Paths.DefaultDataRoot;
        var database = Path.Combine(Directory.CreateDirectory(root).FullName, "finalcheck.db");
        File.WriteAllText(database, "preserve");
        var storage = new DataLocation(fixture.Paths.ConfigurationDirectory, Path.GetFullPath);
        Assert.Equal(root, storage.Detect());
        Assert.Throws<IOException>(() => storage.Initialize(Path.Combine(fixture.DirectoryPath, "new")));
        Assert.Equal("preserve", File.ReadAllText(database));
        Assert.False(File.Exists(fixture.Bootstrap.BootstrapPath));
    }

    [Fact]
    public void DamagedConfigurationAndConflictingDatabasesAreNeverReplaced()
    {
        using var fixture = new StorageFixture();
        var storage = new DataLocation(fixture.Paths.ConfigurationDirectory, Path.GetFullPath);
        foreach (var root in new[] { fixture.Paths.DefaultDataRoot, fixture.Paths.LegacyDataRoot })
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "finalcheck.db"), "keep");
        }
        Assert.Throws<IOException>(() => storage.Detect());
        File.WriteAllText(fixture.Bootstrap.BootstrapPath, "{");
        Assert.Throws<SerializationException>(() => storage.Detect());
        Assert.Equal("{", File.ReadAllText(fixture.Bootstrap.BootstrapPath));
    }
}
