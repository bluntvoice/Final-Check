using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using FinalCheck.Comparison;
using FinalCheck.Core.Comparisons;
using FinalCheck.Core.Management;
using FinalCheck.Core.Storage;
using FinalCheck.Documents;
using FinalCheck.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace FinalCheck.Data.Tests;

public sealed class BusinessBackupRestoreTests
{
    private static BusinessBackupService Service(StorageMaintenanceCoordinator coordinator, StorageFixture fixture) =>
        new(coordinator, new ComparisonExportPublisher(coordinator, fixture.Paths),
            new JsonDocumentSnapshotSerializer(), new JsonComparisonResultSerializer());

    private static async Task<StorageMaintenanceCoordinator> EmptyAsync(StorageFixture fixture)
    {
        var root = (await fixture.Resolver.ResolveAsync()).Provider;
        await using var db = fixture.OpenDatabase(root.DatabasePath);
        await db.Database.MigrateAsync();
        await fixture.Resolver.MarkDatabaseInitializedAsync();
        return new(root, fixture.Paths, fixture.Bootstrap, fixture.Resolver);
    }

    private static async Task<string> ExportAsync(MigrationEnvironment env)
    {
        var path = Path.Combine(env.Fixture.DirectoryPath, BackupExportRequest.SuggestedName);
        var result = await Service(env.Coordinator, env.Fixture).ExportAsync(new(path, 2));
        Assert.True(result.Status == ComparisonExportStatus.Completed, result.Message);
        return path;
    }

    private static async Task<BackupPreview> InspectAsync(BusinessBackupService service, string path)
    {
        var result = await service.InspectAsync(path);
        Assert.Null(result.Failure);
        return Assert.IsType<BackupPreview>(result.Preview);
    }

    private static ComparisonRecordStore Reviews(FinalCheckDbContext db) =>
        new(db, new JsonDocumentSnapshotSerializer(), new JsonComparisonResultSerializer());

    [Fact]
    public async Task CompleteArchiveRestoresFrozenHistoryAndMergesOnlySupplementalReviews()
    {
        await using var source = await MigrationEnvironment.CreateAsync();
        using var services = ProjectComparisonTests.Services(source);
        var chain = await ProjectComparisonTests.ChainAsync(source, services);
        var comparisons = ProjectComparisonTests.Service(services);
        await comparisons.SetBaselineAsync(chain.Project, chain.Versions[0].ContractVersionId);
        var comparison = await comparisons.CompareAsync(new(chain.Project, chain.Versions[1].ContractVersionId,
            ProjectBaselineType.Own, chain.Versions[0].ContractVersionId));
        var change = comparison.Result.Changes[0].ChangeId;
        var id = comparison.Record.RecordId;
        await using (var db = source.Factory.CreateDbContext())
        {
            await Reviews(db).UpdateReviewAsync(id, [change], ComparisonReviewState.Confirmed);
            await new ProjectStore(db).SaveAsync(chain.Project, new("合同项目", "对方", "代理", chain.Template.Template.TemplateId,
                chain.Template.Current!.TemplateVersionId, "合同夹", [new("重点", "#123456")], "备注"));
            foreach (var status in new[] { ProjectStatus.Archived, ProjectStatus.Recycled })
                db.Projects.Add(new() { Id = Guid.NewGuid(), Status = (int)status, ProjectName = status.ToString() });
            await db.SaveChangesAsync();
        }
        var path = await ExportAsync(source);
        using var target = new StorageFixture();
        using var root = await EmptyAsync(target);
        var service = Service(root, target);
        var preview = await InspectAsync(service, path);
        Assert.Equal(2, preview.ThemeIndex);
        Assert.Equal(1, preview.Manifest.BackupSchemaVersion);
        Assert.Equal(10, preview.Manifest.DatabaseSchemaVersion);
        Assert.NotEmpty(preview.Manifest.ApplicationVersion);
        using (var zip = ZipFile.OpenRead(path))
        {
            Assert.Equal(13, zip.Entries.Count);
            Assert.All(zip.Entries, entry => Assert.EndsWith(".json", entry.FullName));
            foreach (var (name, block) in preview.Manifest.Blocks)
            {
                using var input = zip.GetEntry(name)!.Open();
                using var buffer = new MemoryStream();
                await input.CopyToAsync(buffer);
                Assert.Equal(block.Sha256, Convert.ToHexStringLower(SHA256.HashData(buffer.ToArray())));
                using var json = JsonDocument.Parse(buffer.ToArray());
                Assert.Equal(block.Count, name == "Settings.json" ? 1 : json.RootElement.GetArrayLength());
            }
        }
        var total = preview.Manifest.Blocks.Values.Sum(b => b.Count) - 1;
        await using var local = target.OpenDatabase(root.DatabasePath);
        Assert.Empty(await local.Projects.ToListAsync());
        var restored = await service.RestoreAsync(preview);
        Assert.Null(restored.Failure);
        Assert.Equal(new BackupCounts(total, 3), restored.Counts);
        Assert.Equal(Enum.GetValues<ProjectStatus>(), (await local.Projects.Select(p => (ProjectStatus)p.Status).ToListAsync()).Order());
        var project = await new ProjectStore(local).GetAsync(chain.Project);
        Assert.Equal("备注", project.Notes);
        Assert.Equal("重点", Assert.Single(project.Tags).Name);
        Assert.Equal("合同夹", (await local.ProjectFolders.SingleAsync()).Name);
        Assert.Equal(chain.Template.Current!.TemplateVersionId, (await local.TemplateVersions.SingleAsync()).Id);
        Assert.Single(await local.Templates.ToListAsync());
        Assert.Equal(2, await local.NegotiationRounds.CountAsync());
        Assert.Equal(4, await local.ContractVersions.CountAsync());
        Assert.Equal(preview.Manifest.Blocks["DocumentSnapshots.json"].Count, await local.DocumentSnapshots.CountAsync());
        Assert.Equal(preview.Manifest.Blocks["ComparisonResults.json"].Count, await local.ComparisonResults.CountAsync());
        Assert.Equal(id, (await local.ProjectComparisons.SingleAsync()).RecordId);
        Assert.Equal(2, await local.FormatRestoreOperations.CountAsync());
        Assert.Empty(await local.RestoredWorkingCopies.ToListAsync());
        Assert.False(File.Exists(Path.Combine(root.WorkingCopyPath, source.Version.ToString("N"), "restored.docx")));
        var records = Reviews(local);
        Assert.Equal(ComparisonReviewState.Confirmed, (await records.LoadAsync(id))!.Record.ReviewStates[change]);
        Assert.Empty(await local.Database.SqlQueryRaw<string>("PRAGMA foreign_key_check").ToListAsync());
        Assert.Equal("ok", Assert.Single(await local.Database.SqlQueryRaw<string>("PRAGMA integrity_check").ToListAsync()));
        Assert.Equal(new BackupCounts(Skipped: total), (await service.RestoreAsync(preview)).Counts);

        await records.UpdateReviewAsync(id, [change], ComparisonReviewState.Unresolved);
        Assert.Equal(1, (await service.InspectAsync(path)).Counts.Merged);
        Assert.Equal(new BackupCounts(Merged: 1, Skipped: total - 1), (await service.RestoreAsync(preview)).Counts);
        Assert.Equal(ComparisonReviewState.Confirmed, (await records.LoadAsync(id))!.Record.ReviewStates[change]);
        await records.UpdateReviewAsync(id, [change], ComparisonReviewState.Ignored);
        var conflict = await service.RestoreAsync(preview);
        Assert.Equal(1, conflict.Counts.Conflicts);
        Assert.Equal(ComparisonReviewState.Ignored, (await records.LoadAsync(id))!.Record.ReviewStates[change]);
    }

    [Fact]
    public async Task UniqueAndIdentityConflictsPreserveLocalRowsAndTransactionRollsBackOnLateFailure()
    {
        await using var source = await MigrationEnvironment.CreateAsync();
        var id = Guid.NewGuid();
        await using (var db = source.Factory.CreateDbContext())
        {
            db.ProjectFolders.Add(new() { Id = Guid.NewGuid(), Name = "同名" });
            db.Projects.Add(new() { Id = id, ProjectName = "备份" });
            await db.SaveChangesAsync();
        }
        var path = await ExportAsync(source);
        using var target = new StorageFixture();
        using var root = await EmptyAsync(target);
        await using var local = target.OpenDatabase(root.DatabasePath);
        var folder = Guid.NewGuid();
        local.ProjectFolders.Add(new() { Id = folder, Name = "同名" });
        local.Projects.Add(new() { Id = id, ProjectName = "本地" });
        await local.SaveChangesAsync();
        var service = Service(root, target);
        var preview = await service.InspectAsync(path);
        Assert.Equal(2, preview.Counts.Conflicts);
        await local.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_insert BEFORE INSERT ON FormatRestoreOperations BEGIN SELECT RAISE(ABORT, 'late failure'); END");
        var failed = await service.RestoreAsync(preview.Preview!);
        Assert.Equal("FormatRestoreOperations.json", failed.Failure!.Block);
        Assert.Empty(await local.DocumentSnapshots.ToListAsync());
        Assert.Empty(await local.ComparisonResults.ToListAsync());
        await local.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_insert");
        var result = await service.RestoreAsync(preview.Preview!);
        Assert.Equal(preview.Counts, result.Counts);
        Assert.Equal(folder, (await local.ProjectFolders.AsNoTracking().SingleAsync()).Id);
        Assert.Equal("本地", (await local.Projects.AsNoTracking().SingleAsync()).ProjectName);
    }

    [Fact]
    public async Task AlternateKeysAndDependentRowsDoNotAttachToLocalVersions()
    {
        await using var source = await MigrationEnvironment.CreateAsync();
        using var services = ProjectComparisonTests.Services(source);
        var chain = await ProjectComparisonTests.ChainAsync(source, services);
        await using (var db = source.Factory.CreateDbContext())
        {
            var project = await db.Projects.SingleAsync();
            project.BoundTemplateId = null;
            project.BoundTemplateVersionId = null;
            await db.SaveChangesAsync();
        }
        var path = await ExportAsync(source);
        using var target = new StorageFixture();
        using var root = await EmptyAsync(target);
        var service = Service(root, target);
        var preview = await InspectAsync(service, path);
        Assert.Null((await service.RestoreAsync(preview)).Failure);
        await using var local = target.OpenDatabase(root.DatabasePath);
        var localTemplate = Guid.NewGuid();
        var localVersion = Guid.NewGuid();
        await local.TemplateVersions.ExecuteUpdateAsync(s => s.SetProperty(x => x.Id, localTemplate));
        await local.ContractVersions.Where(x => x.Id == chain.Versions[1].ContractVersionId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Id, localVersion));
        var plan = await service.InspectAsync(path);
        Assert.Equal(2, plan.Counts.Conflicts);
        Assert.Equal(plan.Counts, (await service.RestoreAsync(preview)).Counts);
        Assert.Equal(localTemplate, (await local.TemplateVersions.SingleAsync()).Id);
        Assert.True(await local.ContractVersions.AnyAsync(v => v.Id == localVersion));
        Assert.Equal(4, await local.ContractVersions.CountAsync());
    }

    [Fact]
    public async Task ChangedArchiveRootOrCancellationRequiresReinspectionAndDoesNotWrite()
    {
        await using var source = await MigrationEnvironment.CreateAsync();
        var path = await ExportAsync(source);
        using var target = new StorageFixture();
        using var root = await EmptyAsync(target);
        var service = Service(root, target);
        var preview = await InspectAsync(service, path);
        var switched = await service.RestoreAsync(preview with { Root = preview.Root with { Generation = 9 } });
        Assert.Contains("位置已改变", switched.Failure!.Reason);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Contains("取消", (await service.RestoreAsync(preview, cancelled.Token)).Failure!.Reason);
        var exporter = Service(source.Coordinator, source.Fixture);
        var conflict = await exporter.ExportAsync(new(path, 1));
        var replaced = await exporter.ExportAsync(new(path, 1, ExportConflictChoice.Overwrite, conflict.ConflictSha256));
        Assert.Equal(ComparisonExportStatus.Completed, replaced.Status);
        Assert.Contains("备份已改变", (await service.RestoreAsync(preview)).Failure!.Reason);
        await using var local = target.OpenDatabase(root.DatabasePath);
        Assert.Empty(await local.DocumentSnapshots.ToListAsync());
    }

    [Theory]
    [InlineData("corrupt")]
    [InlineData("digest")]
    [InlineData("schema")]
    [InlineData("traversal")]
    [InlineData("duplicate")]
    [InlineData("reference")]
    [InlineData("oversize")]
    public async Task InvalidFilesNeverWriteAndAlwaysReportSixFields(string fault)
    {
        await using var source = await MigrationEnvironment.CreateAsync();
        var path = await ExportAsync(source);
        var service = Service(source.Coordinator, source.Fixture);
        var preview = await InspectAsync(service, path);
        var before = SHA256.HashData(await File.ReadAllBytesAsync(source.Coordinator.DatabasePath));
        if (fault == "corrupt") await File.WriteAllBytesAsync(path, [1, 2, 3]);
        else
        {
            using var zip = ZipFile.Open(path, ZipArchiveMode.Update);
            void Replace(string name, byte[] bytes)
            {
                zip.GetEntry(name)!.Delete();
                using var output = zip.CreateEntry(name).Open();
                output.Write(bytes);
            }
            JsonNode header;
            using (var input = zip.GetEntry("manifest.json")!.Open()) header = JsonNode.Parse(input)!;
            switch (fault)
            {
                case "traversal": zip.GetEntry("Projects.json")!.Delete(); zip.CreateEntry("../bad.json"); break;
                case "duplicate": zip.GetEntry("Projects.json")!.Delete(); zip.CreateEntry("manifest.json"); break;
                case "digest": Replace("Projects.json", "[ ]"u8.ToArray()); break;
                case "oversize": Replace("Settings.json", new byte[65537]); break;
                case "schema": header["BackupSchemaVersion"] = 99; break;
                case "reference":
                    var data = JsonSerializer.SerializeToUtf8Bytes(new[] { new Entities.StoredNegotiationRound
                        { Id = Guid.NewGuid(), ProjectId = Guid.NewGuid(), Number = 1 } });
                    Replace("NegotiationRounds.json", data);
                    header["Blocks"]!["NegotiationRounds.json"] = JsonSerializer.SerializeToNode(new BackupBlock(1, Convert.ToHexStringLower(SHA256.HashData(data))));
                    break;
            }
            Replace("manifest.json", JsonSerializer.SerializeToUtf8Bytes(header));
        }
        foreach (var result in new[] { await service.InspectAsync(path), await service.RestoreAsync(preview) })
        {
            Assert.Equal(new BackupCounts(Failed: 1), result.Counts);
            var failure = Assert.IsType<BackupFailure>(result.Failure);
            Assert.All(new[] { failure.Stage, failure.Block, failure.Reason, failure.Restored, failure.NotRestored }, Assert.NotEmpty);
            Assert.Equal(fault != "schema", failure.CanRetry);
        }
        Assert.Equal(before, SHA256.HashData(await File.ReadAllBytesAsync(source.Coordinator.DatabasePath)));
    }

    [Fact]
    public async Task ExportProtectsOriginalAndInternalPathsAndRequiresCurrentDestinationHash()
    {
        await using var env = await MigrationEnvironment.CreateAsync();
        var service = Service(env.Coordinator, env.Fixture);
        var path = await ExportAsync(env);
        var original = await File.ReadAllBytesAsync(env.Original);
        Assert.Equal(ComparisonExportStatus.Failed, (await service.ExportAsync(new(env.Original, 1))).Status);
        Assert.Equal(original, await File.ReadAllBytesAsync(env.Original));
        Assert.Equal(ComparisonExportStatus.Failed, (await service.ExportAsync(new(Path.Combine(env.Source, "bad.fcbackup.zip"), 1))).Status);
        var conflict = await service.ExportAsync(new(path, 1));
        Assert.Equal(ComparisonExportStatus.Conflict, conflict.Status);
        var renamed = await service.ExportAsync(new(path, 1, ExportConflictChoice.Rename));
        Assert.EndsWith(" (1).fcbackup.zip", renamed.Path);
        await File.WriteAllBytesAsync(path, [9]);
        var stale = await service.ExportAsync(new(path, 1, ExportConflictChoice.Overwrite, conflict.ConflictSha256));
        Assert.Equal(ComparisonExportStatus.Conflict, stale.Status);
        Assert.Equal(new byte[] { 9 }, await File.ReadAllBytesAsync(path));
        var replaced = await service.ExportAsync(new(path, 1, ExportConflictChoice.Overwrite, stale.ConflictSha256));
        Assert.Equal(ComparisonExportStatus.Completed, replaced.Status);
        Assert.Equal(1, (await InspectAsync(service, path)).ThemeIndex);
        Assert.Empty(Directory.GetFiles(env.Fixture.DirectoryPath, ".finalcheck-*.tmp"));
    }
}
