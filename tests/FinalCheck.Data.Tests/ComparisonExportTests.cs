using System.Security.Cryptography;
using System.Text;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using FinalCheck.Core.Comparisons;
using FinalCheck.Core.Storage;
using FinalCheck.Desktop;
using FinalCheck.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace FinalCheck.Data.Tests;

public sealed class ComparisonExportTests
{
    private static ComparisonExportRequest Request(string directory)
    {
        ComparisonFile Source(string name) => new(Path.Combine(directory, name), name, 1, DateTimeOffset.UnixEpoch, "hash");
        var record = new ComparisonRecord(2, Guid.NewGuid(), Source("原合同.docx"), Source("合同.docx"),
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UnixEpoch, new Dictionary<string, ComparisonReviewState>());
        return new(new(record, ComparisonExportScope.All, "无", "无", 0, [], [], ""), ComparisonExportFormat.Excel,
            Path.Combine(directory, ComparisonExportNames.FileName(record.CurrentFile.Name, ComparisonExportFormat.Excel)));
    }

    [Fact]
    public async Task DesktopSavesAllFormatsWithCorrectNamesAndEncoding()
    {
        using var fixture = new StorageFixture();
        var root = (await fixture.Resolver.ResolveAsync()).Provider;
        await fixture.CreateDatabaseAsync(root.DatabasePath);
        var services = new ServiceCollection();
        services.AddScoped(_ => fixture.OpenDatabase(root.DatabasePath));
        await using var provider = services.BuildServiceProvider();
        var service = new ComparisonExportService(provider.GetRequiredService<IServiceScopeFactory>(), new(root, fixture.Paths));
        var request = Request(fixture.DirectoryPath);
        var current = request.Data.Record.CurrentFile;
        Assert.Equal(fixture.DirectoryPath, service.SuggestDirectory(current));
        Assert.Null(service.SuggestDirectory(current with { Path = Path.Combine(fixture.DirectoryPath, "missing", current.Name) }));
        foreach (var (format, name) in new[] { (ComparisonExportFormat.Excel, "合同-修改清单.xlsx"),
            (ComparisonExportFormat.Markdown, "合同-修改说明.md"), (ComparisonExportFormat.Text, "合同-修改说明.txt") })
        {
            Assert.Equal(name, ComparisonExportNames.FileName(current.Name, format));
            var path = Path.Combine(fixture.DirectoryPath, name);
            var result = await service.ExportAsync(request with { Destination = path, Format = format });
            Assert.Equal(ComparisonExportStatus.Completed, result.Status);
            if (format == ComparisonExportFormat.Excel)
            {
                using var book = SpreadsheetDocument.Open(path, false);
                Assert.Empty(new OpenXmlValidator().Validate(book));
            }
            else
            {
                var content = new UTF8Encoding(false, true).GetString(await File.ReadAllBytesAsync(path));
                Assert.Equal(service.Describe(request.Data, format == ComparisonExportFormat.Markdown), content);
                Assert.Contains("合同.docx", content);
            }
        }
        Assert.Empty(Directory.GetFiles(fixture.DirectoryPath, ".finalcheck-*.tmp"));
    }

    [Fact]
    public async Task ConflictChecksHashBothBeforeAndAfterRenderingAndCleansTemporary()
    {
        using var fixture = new StorageFixture();
        var publisher = new ComparisonExportPublisher((await fixture.Resolver.ResolveAsync()).Provider, fixture.Paths);
        var request = Request(fixture.DirectoryPath);
        var path = request.Destination;
        File.WriteAllBytes(path, [1]);
        var conflict = await publisher.PublishAsync(request, [], () => throw new InvalidOperationException());
        Assert.Equal(ComparisonExportStatus.Conflict, conflict.Status);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(new byte[] { 1 })), conflict.ConflictSha256);
        Assert.Equal(ComparisonExportStatus.Cancelled, (await publisher.PublishAsync(request with
            { Choice = ExportConflictChoice.Cancel }, [], () => [2])).Status);
        var renamed = await publisher.PublishAsync(request with { Choice = ExportConflictChoice.Rename }, [], () => [2]);
        Assert.Equal(Path.Combine(fixture.DirectoryPath, "合同-修改清单 (1).xlsx"), renamed.Path);
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(renamed.Path!));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(path));

        var overwrite = request with { Choice = ExportConflictChoice.Overwrite, ConflictSha256 = conflict.ConflictSha256 };
        File.WriteAllBytes(path, [3]);
        var changed = await publisher.PublishAsync(overwrite, [], () => throw new InvalidOperationException());
        Assert.Equal(ComparisonExportStatus.Conflict, changed.Status);
        Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(path));
        var raced = await publisher.PublishAsync(overwrite with { ConflictSha256 = changed.ConflictSha256 }, [], () =>
        {
            File.WriteAllBytes(path, [4]);
            return [5];
        });
        Assert.Equal(ComparisonExportStatus.Conflict, raced.Status);
        Assert.Equal(new byte[] { 4 }, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(fixture.DirectoryPath, ".finalcheck-*.tmp"));
        var confirmed = overwrite with { ConflictSha256 = raced.ConflictSha256 };
        Assert.Equal(ComparisonExportStatus.Completed, (await publisher.PublishAsync(confirmed, [], () => [6])).Status);
        Assert.Equal(new byte[] { 6 }, File.ReadAllBytes(path));
        File.Delete(path);
        Assert.Equal(ComparisonExportStatus.Failed, (await publisher.PublishAsync(confirmed, [], () => [7])).Status);
        Assert.False(File.Exists(path));
        var collision = await publisher.PublishAsync(request, [], () => { File.WriteAllBytes(path, [8]); return [9]; });
        Assert.Equal(ComparisonExportStatus.Failed, collision.Status);
        Assert.Equal(new byte[] { 8 }, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(fixture.DirectoryPath, ".finalcheck-*.tmp"));
    }

    [Fact]
    public async Task RejectsInternalLinkedIllegalAndProtectedPathsEvenWithMatchingHash()
    {
        using var fixture = new StorageFixture();
        var directory = fixture.DirectoryPath;
        var root = Directory.CreateDirectory(Path.Combine(directory, "managed")).FullName;
        var publisher = new ComparisonExportPublisher(new DataRootPaths(fixture.Descriptor(root)), fixture.Paths);
        var request = Request(directory);
        var current = request.Data.Record.CurrentFile;
        var template = Path.Combine(directory, "模板.xlsx");
        var alias = Path.Combine(directory, "alias");
        var real = Directory.CreateDirectory(Path.Combine(directory, "real")).FullName;
        Directory.CreateDirectory(fixture.Paths.ConfigurationDirectory);
        if (OperatingSystem.IsWindows())
        {
            using var junction = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c mklink /J alias real")
                { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true })!;
            await junction.WaitForExitAsync();
            Assert.Equal(0, junction.ExitCode);
        }
        else Directory.CreateSymbolicLink(alias, real);
        try
        {
            Assert.Null(publisher.SuggestDirectory(current with { Path = Path.Combine(alias, current.Name) }));
            foreach (var name in new[] { "NUL.xlsx", "COM¹.xlsx", "LPT1 .xlsx", "bad\u202e.xlsx", "bad\t.xlsx",
                "bad.xlsx.", "bad.xlsx ", "bad:stream.xlsx", "wrong.txt", "missing/out.xlsx", "alias/linked.xlsx",
                "managed/data.xlsx", "config/test.xlsx", "合同.docx", "原合同.docx" })
            {
                var target = Path.Combine(directory, name);
                Assert.Equal(ComparisonExportStatus.Failed, (await publisher.PublishAsync(request with { Destination = target }, [], () => [1])).Status);
            }
            foreach (var path in new[] { @"\\server\share\bad.xlsx", @"\\?\C:\bad.xlsx", @"\\.\NUL.xlsx", "relative.xlsx" })
                Assert.Equal(ComparisonExportStatus.Failed, (await publisher.PublishAsync(request with { Destination = path }, [], () => [1])).Status);
            File.WriteAllBytes(template, [1]);
            File.WriteAllBytes(request.Destination, [1]);
            foreach (var path in new[] { template, request.Destination })
            {
                var protectedRecord = request.Data.Record with { CurrentFile = current with { Path = request.Destination } };
                var overwrite = request with { Data = request.Data with { Record = protectedRecord }, Destination = path,
                    Choice = ExportConflictChoice.Overwrite, ConflictSha256 = Convert.ToHexStringLower(SHA256.HashData(new byte[] { 1 })) };
                Assert.Equal(ComparisonExportStatus.Failed, (await publisher.PublishAsync(overwrite, [template], () => [2])).Status);
                Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(path));
            }
            Assert.Empty(Directory.GetFiles(real));
            Assert.Empty(Directory.GetFiles(root));
            Assert.Empty(Directory.GetFiles(fixture.Paths.ConfigurationDirectory));
        }
        finally { Directory.Delete(alias, false); }
    }
}
