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
