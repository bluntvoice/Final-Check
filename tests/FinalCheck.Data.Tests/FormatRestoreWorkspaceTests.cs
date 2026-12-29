using System.Security.Cryptography;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using FinalCheck.Comparison;
using FinalCheck.Core.Abstractions;
using FinalCheck.Core.Comparisons;
using FinalCheck.Core.Formatting;
using FinalCheck.Desktop;
using FinalCheck.Documents;
using FinalCheck.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FinalCheck.Data.Tests;

public sealed class FormatRestoreWorkspaceTests
{
    [Fact] public async Task AnalyzeResolvesVersionIgnoresDisplayPolicyAndDoesNotWriteOrRequireBaselineFile()
    {
        await using var env = await Environment.CreateAsync();
        int snapshotCount;
        await using (var before = env.Provider.CreateAsyncScope()) snapshotCount = await before.ServiceProvider.GetRequiredService<FinalCheckDbContext>().DocumentSnapshots.CountAsync();
        var bytes = File.ReadAllBytes(env.Current); File.Delete(env.Baseline);
        var first = await env.Analysis.AnalyzeAsync(env.Outcome.Record.RecordId);
        var second = await env.Analysis.AnalyzeAsync(env.Outcome.Record.RecordId);
        Assert.Equal(FormatRestoreAnalysisStatus.Ready, first.Status); Assert.Equal(env.Version, first.ContractVersionId);
        Assert.NotEmpty(first.Plan!.RestoreItems); Assert.Equal(first.Plan.PlanId, second.Plan!.PlanId);
        Assert.Equal(bytes, File.ReadAllBytes(env.Current)); Assert.False(Directory.Exists(Path.Combine(env.Root, "WorkingCopies")));
        await using var scope = env.Provider.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<FinalCheckDbContext>();
        Assert.Empty(await db.FormatRestoreOperations.ToArrayAsync()); Assert.Empty(await db.RestoredWorkingCopies.ToArrayAsync());
        Assert.Equal(snapshotCount, await db.DocumentSnapshots.CountAsync()); Assert.Single(await db.ComparisonRecords.ToArrayAsync());
        Assert.True(first.Comparison!.Record.IgnoreRules.AllFormatting);
    }
    [Fact] public async Task RelinkedSourceIsResolvedFromVersionWithoutMutatingFrozenRecord()
    {
        await using var env = await Environment.CreateAsync(); var moved = Path.Combine(env.Fixture.DirectoryPath, "中文 moved.docx");
        File.Move(env.Current, moved);
        await using (var scope = env.Provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<FinalCheckDbContext>().ContractVersions.Where(x => x.Id == env.Version)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.FilePath, moved));
        var analysis = await env.Analysis.AnalyzeAsync(env.Outcome.Record.RecordId);
        Assert.Equal(FormatRestoreAnalysisStatus.Ready, analysis.Status); Assert.Equal(moved, analysis.SourcePath);
        Assert.Equal(env.Current, analysis.Comparison!.Record.CurrentFile.Path);
    }
    [Fact] public async Task OriginalChangeBlocksPlanAndDoesNotMakeWorkingDirectory()
    {
        await using var env = await Environment.CreateAsync(); StoragePathAdoptionTests.WriteDocument(env.Current, true);
        var analysis = await env.Analysis.AnalyzeAsync(env.Outcome.Record.RecordId);
        Assert.Equal(FormatRestoreAnalysisStatus.SourceChanged, analysis.Status); Assert.Null(analysis.Plan);
        Assert.False(Directory.Exists(Path.Combine(env.Root, "WorkingCopies")));
    }
    [Fact] public async Task ExistingWorkingCopyGetsFreshMappingAndExternalEditBlocksWithoutOverwrite()
    {
        await using var env = await Environment.CreateAsync();
        var initial = await env.Analysis.AnalyzeAsync(env.Outcome.Record.RecordId);
        FormatRestoreResult restored;
        await using (var scope = env.Provider.CreateAsyncScope())
            restored = await scope.ServiceProvider.GetRequiredService<IFormatRestoreWorkingCopyService>().ExecuteAsync(env.Version, env.Current, initial.Plan!);
        Assert.Equal(FormatRestoreResultStatus.Completed, restored.Status);
        var analysis = await env.Analysis.AnalyzeAsync(env.Outcome.Record.RecordId);
        Assert.Equal(FormatRestoreAnalysisStatus.Ready, analysis.Status); Assert.Empty(analysis.Plan!.RestoreItems);
        Assert.Equal(restored.WorkingCopy!.Sha256, analysis.Plan.SourceSha256);
        using (var document = WordprocessingDocument.Open(restored.WorkingCopy.WorkingPath, true))
        { var main = document.MainDocumentPart!; main.Document!.Descendants<Text>().First().Text = "外部新增文字"; main.Document.Save(); }
        var bytes = File.ReadAllBytes(restored.WorkingCopy.WorkingPath);
        var blocked = await env.Analysis.AnalyzeAsync(env.Outcome.Record.RecordId);
        Assert.Equal(FormatRestoreAnalysisStatus.WorkingCopyChanged, blocked.Status); Assert.Null(blocked.Plan);
        Assert.Equal(bytes, File.ReadAllBytes(restored.WorkingCopy.WorkingPath));
    }
    [Fact] public async Task PendingJournalRequiresRecoveryWithoutWritingRecoveryDuringAnalysis()
    {
        await using var env = await Environment.CreateAsync(); var first = await env.Analysis.AnalyzeAsync(env.Outcome.Record.RecordId);
        await using (var scope = env.Provider.CreateAsyncScope())
        {
            var restored = await scope.ServiceProvider.GetRequiredService<IFormatRestoreWorkingCopyService>().ExecuteAsync(env.Version, env.Current, first.Plan!);
            await scope.ServiceProvider.GetRequiredService<IFormatRestoreStore>().SavePreparedAsync(restored.Operation! with
            { OperationId = Guid.NewGuid(), Status = FormatRestoreOperationStatus.Prepared });
        }
        var blocked = await env.Analysis.AnalyzeAsync(env.Outcome.Record.RecordId);
        Assert.Equal(FormatRestoreAnalysisStatus.RecoveryRequired, blocked.Status); Assert.Null(blocked.Plan);
        await using var check = env.Provider.CreateAsyncScope();
        Assert.Single(await check.ServiceProvider.GetRequiredService<IFormatRestoreStore>().LoadPendingAsync(env.Version));
    }
    private static FormatRestoreExecutionRequest Confirm(FormatRestoreAnalysis analysis) =>
        new(analysis.ContractVersionId!.Value, analysis.Plan!.PlanId, analysis.Plan.SourceSha256, analysis.DataRootId,
            analysis.StorageGeneration, new(FormatRestoreScopeKind.SelectedItems, SelectedItemIds: analysis.Plan.RestoreItems
                .Where(i => i.Eligibility == FormatRestoreEligibility.Eligible).Select(i => i.RestoreItemId).ToArray()));

    private sealed class Stages : IProgress<FormatRestoreProgress>
    {
        public List<FormatRestoreStage> Values { get; } = [];
        public void Report(FormatRestoreProgress value) => Values.Add(value.Stage);
    }

    [Fact] public async Task ConfirmedRestoreCommitsOnceRefreshesImmediatelyAndPreservesFrozenFacts()
    {
        await using var env = await Environment.CreateAsync();
        var id = env.Outcome.Record.RecordId;
        var original = SHA256.HashData(File.ReadAllBytes(env.Current));
        var baseline = SHA256.HashData(File.ReadAllBytes(env.Baseline));
        async Task<(byte[] Record, byte[] Result)> Facts()
        {
            await using var scope = env.Provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<FinalCheckDbContext>();
            return ((await db.ComparisonRecords.SingleAsync()).Payload, (await db.ComparisonResults.SingleAsync()).Payload);
        }
        var before = await Facts();
        var request = Confirm(await env.Analysis.AnalyzeAsync(id));
        var stages = new Stages();
        var outcome = await env.Analysis.ExecuteAsync(id, request, stages);
        Assert.Equal(FormatRestoreResultStatus.Completed, outcome.Result.Status);
        Assert.Equal(FormatRestoreOperationStatus.Completed, outcome.Result.Operation!.Status);
        Assert.Equal(FormatRestoreStage.Completed, stages.Values[^1]);
        Assert.Single(stages.Values, stage => stage == FormatRestoreStage.Completed);
        Assert.Contains(FormatRestoreStage.CandidateValidated, stages.Values);
        Assert.Equal(FormatRestoreStage.Committing, stages.Values[^2]);
        var refreshed = outcome.Analysis!;
        Assert.Equal(FormatRestoreAnalysisStatus.Ready, refreshed.Status);
        Assert.Equal(outcome.Result.WorkingCopy!.Sha256, refreshed.Plan!.SourceSha256);
        Assert.Empty(refreshed.Plan.RestoreItems);
        Assert.Equal(request.Scope.SelectedItemIds, refreshed.LastRestoredItems.Select(i => i.RestoreItemId));
        Assert.Equal(refreshed.SourcePath, refreshed.WorkingCopy!.WorkingPath);
        Assert.Equal(SHA256.HashData(File.ReadAllBytes(refreshed.SourcePath)), Convert.FromHexString(refreshed.Plan.SourceSha256));
        var replay = await env.Analysis.ExecuteAsync(id, request);
        Assert.Equal(FormatRestoreResultStatus.Failed, replay.Result.Status);
        Assert.Equal("RestoreConfirmationExpired", Assert.Single(replay.Result.Diagnostics).Code);
        Assert.Equal(original, SHA256.HashData(File.ReadAllBytes(env.Current)));
        Assert.Equal(baseline, SHA256.HashData(File.ReadAllBytes(env.Baseline)));
        var after = await Facts();
        Assert.Equal(before.Record, after.Record); Assert.Equal(before.Result, after.Result);
        await using var check = env.Provider.CreateAsyncScope();
        Assert.Equal("Completed", (await check.ServiceProvider.GetRequiredService<FinalCheckDbContext>().FormatRestoreOperations.SingleAsync()).Status);
    }

    [Fact] public async Task InvalidOrCancelledConfirmationCreatesNeitherJournalNorWorkingCopy()
    {
        await using var env = await Environment.CreateAsync();
        var id = env.Outcome.Record.RecordId;
        var request = Confirm(await env.Analysis.AnalyzeAsync(id));
        var selected = request.Scope.SelectedItemIds![0];
        foreach (var invalid in new[] { request with { PlanId = "expired" }, request with { StorageGeneration = request.StorageGeneration + 1 },
            request with { DataRootId = Guid.NewGuid() }, request with { SourceSha256 = "changed" },
            request with { Scope = request.Scope with { SelectedItemIds = [] } },
            request with { Scope = request.Scope with { SelectedItemIds = [selected, "unknown"] } },
            request with { Scope = request.Scope with { SelectedItemIds = [selected, selected] } } })
        {
            var rejected = await env.Analysis.ExecuteAsync(id, invalid);
            Assert.Equal(FormatRestoreResultStatus.Failed, rejected.Result.Status);
            Assert.Null(rejected.Result.Operation);
        }
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        var result = await env.Analysis.ExecuteAsync(id, request, cancellationToken: cancelled.Token);
        Assert.Equal(FormatRestoreResultStatus.Cancelled, result.Result.Status);
        Assert.False(Directory.Exists(Path.Combine(env.Root, "WorkingCopies")));
        await using var scope = env.Provider.CreateAsyncScope();
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<FinalCheckDbContext>().FormatRestoreOperations.ToArrayAsync());
    }

    [Fact] public async Task ExplicitLowConfidenceIdCannotBypassServerSelectionCheck()
    {
        await using var env = await Environment.CreateAsync();
        var id = env.Outcome.Record.RecordId;
        await using (var scope = env.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FinalCheckDbContext>();
            var result = env.Outcome.Result;
            var row = await db.ComparisonResults.SingleAsync();
            row.Payload = new JsonComparisonResultSerializer().Serialize(result with
            {
                NodeMappings = result.NodeMappings.Select(m => m with { Confidence = ComparisonConfidenceLevel.Low, Score = 0.4 }).ToArray()
            });
            await db.SaveChangesAsync();
        }
        var analysis = await env.Analysis.AnalyzeAsync(id);
        var item = Assert.Single(analysis.Plan!.RestoreItems);
        Assert.Equal(FormatRestoreEligibility.NeedsReview, item.Eligibility);
        var rejected = await env.Analysis.ExecuteAsync(id, Confirm(analysis) with
        {
            Scope = new(FormatRestoreScopeKind.SelectedItems, SelectedItemIds: [item.RestoreItemId])
        });
        Assert.Equal(FormatRestoreResultStatus.Failed, rejected.Result.Status);
        Assert.Equal("InvalidRestoreSelection", Assert.Single(rejected.Result.Diagnostics).Code);
        Assert.False(Directory.Exists(Path.Combine(env.Root, "WorkingCopies")));
    }

    [Fact] public async Task StartupUnknownHashReportsReasonAndBlocksReanalysisAndExecution()
    {
        await using var env = await Environment.CreateAsync();
        var id = env.Outcome.Record.RecordId;
        var request = Confirm(await env.Analysis.AnalyzeAsync(id));
        var outcome = await env.Analysis.ExecuteAsync(id, request);
        var operation = outcome.Result.Operation!;
        await using (var scope = env.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FinalCheckDbContext>();
            var row = await db.FormatRestoreOperations.SingleAsync();
            row.Status = "Prepared";
            row.Payload = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(operation with { Status = FormatRestoreOperationStatus.Prepared, CompletedAt = null });
            await db.SaveChangesAsync();
        }
        StoragePathAdoptionTests.WriteDocument(operation.WorkingCopy.WorkingPath, false);
        var bytes = File.ReadAllBytes(operation.WorkingCopy.WorkingPath);
        var reported = new List<(Guid, FormatRestoreResultStatus, string)>();
        await env.Analysis.RecoverPendingAsync((version, status, code) => reported.Add((version, status, code)));
        Assert.Equal((env.Version, FormatRestoreResultStatus.RecoveryNeedsReview, "ExternalModificationDuringRecovery"), Assert.Single(reported));
        var blocked = await env.Analysis.AnalyzeAsync(id);
        Assert.Equal(FormatRestoreAnalysisStatus.RecoveryRequired, blocked.Status);
        Assert.Null(blocked.Plan); Assert.Contains("哈希", blocked.Message);
        var rejected = await env.Analysis.ExecuteAsync(id, request);
        Assert.Equal(FormatRestoreResultStatus.RecoveryNeedsReview, rejected.Result.Status);
        Assert.Contains("人工核验", rejected.Message);
        Assert.Equal(bytes, File.ReadAllBytes(operation.WorkingCopy.WorkingPath));
        await using var check = env.Provider.CreateAsyncScope();
        Assert.Single(await check.ServiceProvider.GetRequiredService<IFormatRestoreStore>().LoadPendingAsync(env.Version));
    }

    [Fact] public async Task LegacyUnlinkedHistoryCannotGuessAWorkingCopyIdentity()
    {
        await using var env = await Environment.CreateAsync();
        await using (var scope = env.Provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<FinalCheckDbContext>().ProjectComparisons.ExecuteDeleteAsync();
        var blocked = await env.Analysis.AnalyzeAsync(env.Outcome.Record.RecordId);
        Assert.Equal(FormatRestoreAnalysisStatus.Unavailable, blocked.Status); Assert.Null(blocked.ContractVersionId);
    }
    [Fact] public async Task PartialSnapshotAndMissingRecordDoNotProducePlan()
    {
        await using var env = await Environment.CreateAsync();
        await using (var scope = env.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FinalCheckDbContext>();
            var row = await db.DocumentSnapshots.SingleAsync(x => x.Id == env.Outcome.Record.CurrentSnapshotId);
            row.Payload = new JsonDocumentSnapshotSerializer().Serialize(env.Outcome.Current with { ParseStatus = Core.Documents.DocumentParseStatus.Partial });
            await db.SaveChangesAsync();
        }
        var partial = await env.Analysis.AnalyzeAsync(env.Outcome.Record.RecordId);
        var missing = await env.Analysis.AnalyzeAsync(Guid.NewGuid());
        Assert.Equal(FormatRestoreAnalysisStatus.Unavailable, partial.Status); Assert.Null(partial.Plan);
        Assert.Equal(FormatRestoreAnalysisStatus.Unavailable, missing.Status); Assert.Null(missing.Plan);
    }

    private static async Task<FormatRestoreAnalysis> RestoreAsync(Environment env)
    {
        var id = env.Outcome.Record.RecordId;
        var first = await env.Analysis.AnalyzeAsync(id);
        Assert.False(first.CanUndo); Assert.Null(first.Confirmation);
        var result = await env.Analysis.ExecuteAsync(id, Confirm(first));
        Assert.Equal(FormatRestoreResultStatus.Completed, result.Result.Status);
        Assert.True(result.Analysis!.CanUndo);
        return result.Analysis;
    }

    private static void Edit(string path, string text)
    {
        using var doc = WordprocessingDocument.Open(path, true);
        var main = doc.MainDocumentPart!;
        main.Document!.Descendants<Text>().First().Text = text;
        main.Document.Save();
    }

    private static async Task<(byte[] Record, byte[] Result, int Snapshots, int Results)> HistoryAsync(Environment env)
    {
        await using var scope = env.Provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<FinalCheckDbContext>();
        var record = await db.ComparisonRecords.AsNoTracking().SingleAsync();
        var result = await db.ComparisonResults.AsNoTracking().SingleAsync(x => x.Id == record.ResultId);
        return (record.Payload, result.Payload, await db.DocumentSnapshots.CountAsync(), await db.ComparisonResults.CountAsync());
    }

    [Fact] public async Task OnlyConfirmedLatestRestoreCanBeUndoneAndReopened()
    {
        await using var env = await Environment.CreateAsync();
        var id = env.Outcome.Record.RecordId;
        var original = File.ReadAllBytes(env.Current);
        var history = await HistoryAsync(env);
        var ready = await RestoreAsync(env);
        var expected = ready.Confirmation!;
        var before = File.ReadAllBytes(ready.SourcePath);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(before)), expected.ObservedSha256);
        foreach (var stale in new[] { expected with { ContractVersionId = Guid.NewGuid() }, expected with { DataRootId = Guid.NewGuid() },
            expected with { StorageGeneration = expected.StorageGeneration + 1 }, expected with { LastOperationId = Guid.NewGuid() },
            expected with { ObservedSha256 = "wrong" } })
        {
            var rejected = await env.Analysis.ApplyWorkingCopyAsync(id, stale, FormatRestoreOperationKind.Undo);
            Assert.Equal(FormatRestoreResultStatus.Failed, rejected.Result.Status);
        }
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        Assert.Equal(FormatRestoreResultStatus.Cancelled,
            (await env.Analysis.ApplyWorkingCopyAsync(id, expected, FormatRestoreOperationKind.Undo, cancelled.Token)).Result.Status);
        using (File.Open(Path.Combine(Path.GetDirectoryName(ready.SourcePath)!, "operation.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(FormatRestoreResultStatus.Failed, (await env.Analysis.ApplyWorkingCopyAsync(id, expected, FormatRestoreOperationKind.Undo)).Result.Status);
        Assert.Equal(before, File.ReadAllBytes(ready.SourcePath));
        var undone = await env.Analysis.ApplyWorkingCopyAsync(id, expected, FormatRestoreOperationKind.Undo);
        Assert.Equal(FormatRestoreResultStatus.Completed, undone.Result.Status);
        Assert.Equal(expected.LastOperationId, undone.Result.Operation!.UndoesOperationId);
        Assert.False(undone.Analysis!.CanUndo); Assert.Empty(undone.Analysis.LastRestoredItems);
        Assert.NotEmpty(undone.Analysis.Plan!.RestoreItems);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(ready.SourcePath))), undone.Analysis.Plan.SourceSha256);
        Assert.Equal(env.Outcome.Current.Paragraphs[0].Runs[0].EffectiveFormatting.Bold,
            undone.Analysis.Comparison!.Current.Paragraphs[0].Runs[0].EffectiveFormatting.Bold);
        var reopened = new FormatRestoreWorkspaceService(env.Provider.GetRequiredService<IServiceScopeFactory>(),
            new SnapshotFormatRestorePlanner(), env.Provider.GetRequiredService<IWorkingCopyComparisonService>());
        await reopened.RecoverPendingAsync((_, _, _) => Assert.Fail("Unexpected pending operation"));
        var current = await reopened.AnalyzeAsync(id);
        Assert.False(current.CanUndo); Assert.Equal(undone.Analysis.Confirmation, current.Confirmation);
        Assert.Equal(FormatRestoreResultStatus.Failed,
            (await reopened.ApplyWorkingCopyAsync(id, current.Confirmation!, FormatRestoreOperationKind.Undo)).Result.Status);
        var after = await HistoryAsync(env);
        Assert.Equal(history.Record, after.Record); Assert.Equal(history.Result, after.Result);
        Assert.Equal(original, File.ReadAllBytes(env.Current));
        await using var scope = env.Provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<FinalCheckDbContext>();
        Assert.Equal(2, await db.FormatRestoreOperations.CountAsync());
        Assert.Equal("Undone", (await db.FormatRestoreOperations.SingleAsync(x => x.Id == expected.LastOperationId)).Status);
    }

    [Theory]
    [InlineData(FormatRestoreOperationKind.PreserveExternalChanges)]
    [InlineData(FormatRestoreOperationKind.Regenerate)]
    public async Task ExternalBytesRequireFreshChoiceAndKeepFrozenComparison(FormatRestoreOperationKind action)
    {
        await using var env = await Environment.CreateAsync();
        var id = env.Outcome.Record.RecordId;
        var original = File.ReadAllBytes(env.Current);
        var history = await HistoryAsync(env);
        var ready = await RestoreAsync(env);
        Edit(ready.SourcePath, "第一次外部修改");
        var blocked = await env.Analysis.ApplyWorkingCopyAsync(id, ready.Confirmation!, FormatRestoreOperationKind.Undo);
        Assert.Equal(FormatRestoreResultStatus.WorkingCopyExternallyModified, blocked.Result.Status);
        Assert.False(blocked.Analysis!.CanUndo); Assert.Null(blocked.Analysis.Plan);
        Assert.Equal(DocxExportStatus.SourceChanged, (await env.Analysis.ExportAsync(id, new(ready.Confirmation!, ready.SuggestedExportPath))).Status);
        Edit(ready.SourcePath, "第二次外部修改");
        var external = File.ReadAllBytes(ready.SourcePath);
        var expired = await env.Analysis.ApplyWorkingCopyAsync(id, blocked.Analysis.Confirmation!, action);
        Assert.Equal(FormatRestoreResultStatus.Failed, expired.Result.Status);
        Assert.Equal(external, File.ReadAllBytes(ready.SourcePath));
        var result = await env.Analysis.ApplyWorkingCopyAsync(id, expired.Analysis!.Confirmation!, action);
        Assert.Equal(FormatRestoreResultStatus.Completed, result.Result.Status);
        Assert.Equal(FormatRestoreAnalysisStatus.Ready, result.Analysis!.Status); Assert.False(result.Analysis.CanUndo);
        Assert.Equal(action, result.Result.Operation!.Kind);
        var preserved = action == FormatRestoreOperationKind.PreserveExternalChanges;
        if (preserved)
        {
            Assert.Equal("第二次外部修改", result.Analysis.Comparison!.Current.Paragraphs[0].DisplayText);
            Assert.NotNull(result.Result.Operation.RebuiltComparison);
        }
        else
        {
            Assert.Equal(external, File.ReadAllBytes(result.Result.Operation.BackupPath));
            Assert.NotEmpty(result.Analysis.Plan!.RestoreItems);
        }
        var expected = preserved ? external : original;
        Assert.Equal(expected, File.ReadAllBytes(ready.SourcePath));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(expected)), result.Analysis.Plan!.SourceSha256);
        var export = await env.Analysis.ExportAsync(id, new(result.Analysis.Confirmation!, result.Analysis.SuggestedExportPath));
        Assert.Equal(DocxExportStatus.Completed, export.Status); Assert.Equal(expected, File.ReadAllBytes(export.Path!));
        var after = await HistoryAsync(env);
        Assert.Equal(history.Record, after.Record); Assert.Equal(history.Result, after.Result);
        Assert.Equal(history.Results + (preserved ? 1 : 0), after.Results);
        Assert.Equal(history.Snapshots + (preserved ? 1 : 0), after.Snapshots);
        Assert.Equal(original, File.ReadAllBytes(env.Current));
    }

    [Fact] public async Task RegenerationRejectsChangedOriginalAndPendingJournalBlocksEveryChoice()
    {
        await using var env = await Environment.CreateAsync();
        var id = env.Outcome.Record.RecordId;
        var ready = await RestoreAsync(env);
        Edit(ready.SourcePath, "保留这个外部版本");
        var external = File.ReadAllBytes(ready.SourcePath);
        var changed = await env.Analysis.AnalyzeAsync(id);
        Edit(env.Current, "原件已经被替换");
        var replaced = File.ReadAllBytes(env.Current);
        var rejected = await env.Analysis.ApplyWorkingCopyAsync(id, changed.Confirmation!, FormatRestoreOperationKind.Regenerate);
        Assert.Equal(FormatRestoreResultStatus.Failed, rejected.Result.Status);
        Assert.Contains("哈希", rejected.Message);
        await using var scope = env.Provider.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IFormatRestoreStore>();
        var last = await store.LoadLastOperationAsync(env.Version);
        await store.SavePreparedAsync(last! with { OperationId = Guid.NewGuid(), Status = FormatRestoreOperationStatus.Prepared });
        foreach (var action in new[] { FormatRestoreOperationKind.Undo, FormatRestoreOperationKind.PreserveExternalChanges, FormatRestoreOperationKind.Regenerate })
            Assert.Equal(FormatRestoreResultStatus.RecoveryNeedsReview,
                (await env.Analysis.ApplyWorkingCopyAsync(id, changed.Confirmation!, action)).Result.Status);
        Assert.Equal(DocxExportStatus.SourceChanged, (await env.Analysis.ExportAsync(id, new(ready.Confirmation!, ready.SuggestedExportPath))).Status);
        Assert.Single(await store.LoadPendingAsync(env.Version));
        Assert.Equal(external, File.ReadAllBytes(ready.SourcePath)); Assert.Equal(replaced, File.ReadAllBytes(env.Current));
    }

    [Fact] public async Task VersionLockRechecksOperationAndObservedExternalBytesWithoutJournalReplay()
    {
        await using var env = await Environment.CreateAsync();
        var ready = await RestoreAsync(env);
        var expected = ready.Confirmation!;
        await using var scope = env.Provider.CreateAsyncScope();
        var engine = scope.ServiceProvider.GetRequiredService<IFormatRestoreWorkingCopyService>();
        var store = scope.ServiceProvider.GetRequiredService<IFormatRestoreStore>();
        var wrong = expected with { LastOperationId = Guid.NewGuid() };
        Assert.Equal(FormatRestoreResultStatus.Failed, (await engine.UndoLastAsync(env.Version, wrong)).Status);
        Edit(ready.SourcePath, "不应被旧确认覆盖");
        var external = File.ReadAllBytes(ready.SourcePath);
        Assert.Equal(FormatRestoreResultStatus.WorkingCopyExternallyModified, (await engine.RegenerateAsync(env.Version, expected)).Status);
        Assert.Equal(FormatRestoreResultStatus.WorkingCopyExternallyModified,
            (await engine.PreserveExternalChangesAsync(env.Version, env.Outcome.Baseline, expected)).Status);
        var last = await store.LoadLastOperationAsync(env.Version);
        await store.SavePreparedAsync(last! with { OperationId = Guid.NewGuid(), Status = FormatRestoreOperationStatus.Prepared });
        var observed = expected with { ObservedSha256 = Convert.ToHexStringLower(SHA256.HashData(external)) };
        Assert.Equal(FormatRestoreResultStatus.RecoveryNeedsReview, (await engine.RegenerateAsync(env.Version, observed)).Status);
        Assert.Equal(FormatRestoreResultStatus.RecoveryNeedsReview, (await engine.UndoLastAsync(env.Version, expected)).Status);
        Assert.Equal(DocxExportStatus.SourceChanged, (await engine.ExportAsync(new(expected, ready.SuggestedExportPath), [])).Status);
        Assert.Single(await store.LoadPendingAsync(env.Version));
        Assert.Equal(external, File.ReadAllBytes(ready.SourcePath));
        Assert.False(File.Exists(ready.SuggestedExportPath));
    }

    [Fact] public async Task ExportDefaultsToSiblingAndRequiresFreshConsentForOverwrite()
    {
        await using var env = await Environment.CreateAsync();
        var ready = await RestoreAsync(env);
        var id = env.Outcome.Record.RecordId;
        var path = Path.Combine(env.Fixture.DirectoryPath, "plan-current-格式恢复版.docx");
        Assert.Equal(path, ready.SuggestedExportPath);
        var request = new DocxExportRequest(ready.Confirmation!, path);
        var exported = await env.Analysis.ExportAsync(id, request);
        Assert.Equal(DocxExportStatus.Completed, exported.Status); Assert.Equal(path, exported.Path);
        var bytes = File.ReadAllBytes(ready.SourcePath);
        Assert.Equal(SHA256.HashData(bytes), SHA256.HashData(File.ReadAllBytes(path)));
        File.WriteAllBytes(path, [1, 2]);
        var conflict = await env.Analysis.ExportAsync(id, request);
        Assert.Equal(DocxExportStatus.Conflict, conflict.Status);
        Assert.Equal(DocxExportStatus.Cancelled, (await env.Analysis.ExportAsync(id, request with { Choice = DocxConflictChoice.Cancel })).Status);
        var renamed = await env.Analysis.ExportAsync(id, request with { Choice = DocxConflictChoice.Rename });
        Assert.Equal(Path.Combine(env.Fixture.DirectoryPath, "plan-current-格式恢复版 (1).docx"), renamed.Path);
        Assert.Equal(bytes, File.ReadAllBytes(renamed.Path!)); Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(path));
        File.WriteAllBytes(path, [3]);
        var overwrite = request with { Choice = DocxConflictChoice.Overwrite, ConflictSha256 = conflict.ConflictSha256 };
        var stale = await env.Analysis.ExportAsync(id, overwrite);
        Assert.Equal(DocxExportStatus.Conflict, stale.Status); Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(path));
        overwrite = overwrite with { ConflictSha256 = stale.ConflictSha256 };
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(DocxExportStatus.Failed, (await env.Analysis.ExportAsync(id, overwrite)).Status);
        Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(path));
        if (OperatingSystem.IsWindows())
        {
            // Reading is allowed but replacing isn't. Exercise failure after staging and validation.
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.Equal(DocxExportStatus.Failed, (await env.Analysis.ExportAsync(id, overwrite)).Status);
            Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(path));
            var attributes = File.GetAttributes(path);
            try
            {
                File.SetAttributes(path, attributes | FileAttributes.ReadOnly);
                Assert.Equal(DocxExportStatus.Failed, (await env.Analysis.ExportAsync(id, overwrite)).Status);
                Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(path));
            }
            finally { File.SetAttributes(path, attributes); }
        }
        Assert.Empty(Directory.GetFiles(env.Fixture.DirectoryPath, ".finalcheck-*.tmp"));
        var replaced = await env.Analysis.ExportAsync(id, overwrite);
        Assert.Equal(DocxExportStatus.Completed, replaced.Status);
        Assert.Equal(bytes, File.ReadAllBytes(path)); Assert.Equal(bytes, File.ReadAllBytes(ready.SourcePath));
        Assert.Equal(ready.Confirmation, (await env.Analysis.AnalyzeAsync(id)).Confirmation);
    }

    [Fact] public async Task ExportRejectsProtectedInvalidAndLinkedDestinations()
    {
        await using var env = await Environment.CreateAsync();
        var ready = await RestoreAsync(env);
        var id = env.Outcome.Record.RecordId;
        var working = File.ReadAllBytes(ready.SourcePath);
        var original = File.ReadAllBytes(env.Current);
        var baseline = File.ReadAllBytes(env.Baseline);
        var directory = env.Fixture.DirectoryPath;
        var real = Directory.CreateDirectory(Path.Combine(directory, "real")).FullName;
        var link = Path.Combine(directory, "alias");
        if (OperatingSystem.IsWindows())
        {
            using var junction = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                Path.Combine(System.Environment.SystemDirectory, "cmd.exe"), "/d /c mklink /J alias real")
                { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true })!;
            await junction.WaitForExitAsync();
            Assert.Equal(0, junction.ExitCode);
        }
        else Directory.CreateSymbolicLink(link, real);
        try
        {
            foreach (var path in new[] { env.Current, env.Baseline, ready.SourcePath, Path.Combine(env.Root, "WorkingCopies", "new.docx"),
                Path.Combine(link, "bad.docx"), Path.Combine(directory, "missing", "out.docx"), "relative.docx", env.Current + ".txt" })
            {
                var request = new DocxExportRequest(ready.Confirmation!, path);
                Assert.Equal(DocxExportStatus.Failed, (await env.Analysis.ExportAsync(id, request)).Status);
                if (File.Exists(path))
                    Assert.Equal(DocxExportStatus.Failed, (await env.Analysis.ExportAsync(id, request with
                    { Choice = DocxConflictChoice.Overwrite, ConflictSha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))) })).Status);
            }
        }
        finally { Directory.Delete(link, recursive: false); }
        Assert.Empty(Directory.GetFiles(real));
        Assert.Equal(working, File.ReadAllBytes(ready.SourcePath));
        Assert.Equal(original, File.ReadAllBytes(env.Current)); Assert.Equal(baseline, File.ReadAllBytes(env.Baseline));
        var requestCancelled = new DocxExportRequest(ready.Confirmation!, ready.SuggestedExportPath);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        Assert.Equal(DocxExportStatus.Cancelled, (await env.Analysis.ExportAsync(id, requestCancelled, cancelled.Token)).Status);
        Assert.False(File.Exists(ready.SuggestedExportPath));
    }

    private sealed class Environment : IAsyncDisposable
    {
        public StorageFixture Fixture { get; } = new();
        public ServiceProvider Provider { get; private set; } = null!;
        public FormatRestoreWorkspaceService Analysis { get; private set; } = null!;
        public ComparisonWorkflowResult Outcome { get; private set; } = null!;
        public Guid Version { get; private set; }
        public string Root { get; private set; } = "";
        public string Baseline => Path.Combine(Fixture.DirectoryPath, "plan-baseline.docx");
        public string Current => Path.Combine(Fixture.DirectoryPath, "plan-current.docx");
        public static async Task<Environment> CreateAsync()
        {
            var env = new Environment(); var resolved = await env.Fixture.Resolver.ResolveAsync(); env.Root = resolved.Provider.CurrentDataRoot;
            await env.Fixture.CreateDatabaseAsync(resolved.Provider.DatabasePath);
            await env.Fixture.Resolver.MarkDatabaseInitializedAsync();
            StoragePathAdoptionTests.WriteDocument(env.Baseline, true); StoragePathAdoptionTests.WriteDocument(env.Current, false);
            var coordinator = new StorageMaintenanceCoordinator(resolved.Provider, env.Fixture.Paths, env.Fixture.Bootstrap, env.Fixture.Resolver);
            var services = new ServiceCollection(); var factory = new DataRootDbContextFactory(coordinator, coordinator);
            services.AddSingleton(factory); services.AddScoped(p => p.GetRequiredService<DataRootDbContextFactory>().CreateDbContext());
            services.AddScoped<IAppDataPathProvider>(p => new PlatformAppDataPathProvider(p.GetRequiredService<FinalCheckDbContext>().ManagedPaths));
            services.AddSingleton<IDocumentParser, OpenXmlDocumentParser>();
            services.AddSingleton<IDocumentSnapshotSerializer, JsonDocumentSnapshotSerializer>();
            services.AddSingleton<IComparisonResultSerializer, JsonComparisonResultSerializer>();
            services.AddSingleton<IFormatRestoreRenderer, OpenXmlFormatRestoreRenderer>();
            services.AddSingleton<IWorkingCopyComparisonService>(new WorkingCopyComparisonService(StoragePathAdoptionTests.CreateEngine()));
            services.AddScoped<IComparisonRecordStore, ComparisonRecordStore>(); services.AddScoped<IFormatRestoreStore, FormatRestoreStore>();
            services.AddScoped<IFormatRestoreWorkingCopyService, FormatRestoreWorkingCopyService>();
            env.Provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
            env.Analysis = new(env.Provider.GetRequiredService<IServiceScopeFactory>(), new SnapshotFormatRestorePlanner(), env.Provider.GetRequiredService<IWorkingCopyComparisonService>());
            var workflow = new ComparisonWorkflowService(new ComparisonFileInspector(), new OpenXmlDocumentParser(), StoragePathAdoptionTests.CreateEngine(), env.Provider.GetRequiredService<IServiceScopeFactory>());
            var inspector = new ComparisonFileInspector();
            env.Outcome = await workflow.ExecuteAsync(await workflow.ValidateAsync(await inspector.InspectAsync(env.Baseline), await inspector.InspectAsync(env.Current)), ignoreRules: new(AllFormatting: true));
            await using var scope = env.Provider.CreateAsyncScope();
            env.Version = (await scope.ServiceProvider.GetRequiredService<FinalCheckDbContext>().ProjectComparisons.SingleAsync()).CurrentVersionId;
            return env;
        }
        public async ValueTask DisposeAsync() { await Provider.DisposeAsync(); Fixture.Dispose(); }
    }
}
