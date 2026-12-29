using FinalCheck.App.ViewModels;
using FinalCheck.Core.Documents;
using FinalCheck.Core.Formatting;

namespace FinalCheck.App.Tests;

public sealed class FormatRestorePreviewTests
{
    internal static FormatRestoreAnalysis Ready()
    {
        var comparison = ComparisonResultsTests.Result(ComparisonResultsTests.Change());
        FormatRestoreItem Item(string id, FormatRestoreCategory category, bool eligible = true) => new(id, "p0", "p0", DocumentNodeKind.Paragraph,
            new("p0", null, DocumentNodeKind.Paragraph, "body/p[0]", "word/document.xml", 0),
            new(Character: CharacterFormatSnapshot.Empty with { FontSizeHalfPoints = 20 }),
            new(Character: CharacterFormatSnapshot.Empty with { FontSizeHalfPoints = 24 }),
            ["Character.FontSizeHalfPoints"], category, eligible ? FormatRestoreEligibility.Eligible : FormatRestoreEligibility.NeedsReview,
            null, eligible ? 1 : 0.5, null, eligible ? [] : [new("LowConfidenceMapping", "p0", "technical")]);
        var items = new[] { Item("char", FormatRestoreCategory.Character), Item("table", FormatRestoreCategory.Table),
            Item("cell", FormatRestoreCategory.Cell), Item("low", FormatRestoreCategory.Paragraph, false) };
        var plan = new FormatRestorePlan(1, "plan", "source", "baseline", "current", "sha", "mapping", DateTimeOffset.UnixEpoch,
            new(), items, [new("UnsupportedTableStyle", "table", "technical")], FormatRestorePlanStatus.NeedsReview);
        return new(FormatRestoreAnalysisStatus.Ready, Guid.NewGuid(), comparison, plan, null, "已生成") { SourcePath = "current.docx" };
    }
    internal static FormatRestoreAnalysis WithCopy(bool external = false)
    {
        var initial = Ready();
        var version = initial.ContractVersionId!.Value;
        var copy = new RestoredWorkingCopy(version, initial.SourcePath, "original", "restored.docx", "sha",
            initial.Comparison!.Current, DateTimeOffset.UnixEpoch, Guid.NewGuid());
        return initial with
        {
            Status = external ? FormatRestoreAnalysisStatus.WorkingCopyChanged : FormatRestoreAnalysisStatus.Ready,
            WorkingCopy = copy, SourcePath = copy.WorkingPath, CanUndo = !external, Plan = external ? null : initial.Plan,
            Message = external ? "外部修改" : "已生成", SuggestedExportPath = "合同-格式恢复版.docx",
            Confirmation = new(version, initial.DataRootId, initial.StorageGeneration, copy.LastOperationId,
                external ? "external" : copy.Sha256, copy.OriginalPath, copy.OriginalSha256),
        };
    }
    internal sealed class Service : IFormatRestoreWorkspaceService
    {
        public FormatRestoreAnalysis Result { get; set; } = Ready();
        public bool Fail { get; set; }
        public List<FormatRestoreExecutionRequest> Requests { get; } = [];
        public Func<IProgress<FormatRestoreProgress>?, CancellationToken, Task<FormatRestoreExecutionOutcome>>? Execute { get; set; }
        public Task<FormatRestoreExecutionOutcome> ExecuteAsync(Guid id, FormatRestoreExecutionRequest request,
            IProgress<FormatRestoreProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Assert.Equal(RequestedId, id);
            Requests.Add(request);
            return Execute?.Invoke(progress, cancellationToken) ?? throw new IOException("secret-path");
        }
        public Func<WorkingCopyConfirmation, FormatRestoreOperationKind, CancellationToken, Task<FormatRestoreExecutionOutcome>>? Apply { get; set; }
        public Func<DocxExportRequest, CancellationToken, Task<DocxExportResult>>? Export { get; set; }
        public Task<FormatRestoreExecutionOutcome> ApplyWorkingCopyAsync(Guid id, WorkingCopyConfirmation confirmation,
            FormatRestoreOperationKind action, CancellationToken cancellationToken = default)
        {
            Assert.Equal(RequestedId, id);
            return Apply!(confirmation, action, cancellationToken);
        }
        public Task<DocxExportResult> ExportAsync(Guid id, DocxExportRequest request, CancellationToken cancellationToken = default)
        {
            Assert.Equal(RequestedId, id);
            return Export!(request, cancellationToken);
        }
        public Guid RequestedId { get; private set; }
        public Task<FormatRestoreAnalysis> AnalyzeAsync(Guid id, CancellationToken cancellationToken = default)
        { RequestedId = id; return Fail ? Task.FromException<FormatRestoreAnalysis>(new IOException("secret-path")) : Task.FromResult(Result); }
    }
    [Fact] public async Task WorkingCopyActionsAreExclusiveAndRequireFreshConfirmation()
    {
        var service = new Service();
        var actions = new List<FormatRestoreOperationKind>();
        service.Apply = (confirmation, action, _) =>
        {
            Assert.Equal(service.Result.Confirmation, confirmation);
            actions.Add(action);
            return Task.FromResult(new FormatRestoreExecutionOutcome(new(FormatRestoreResultStatus.Cancelled, null, null, []), service.Result, "已取消"));
        };
        var vm = new FormatRestoreViewModel(service, Guid.NewGuid());
        await vm.AnalyzeCommand.ExecuteAsync(null);
        Assert.False(vm.CanUndo); Assert.False(vm.CanExport);
        vm.ReviewUndoCommand.Execute(null); await vm.ConfirmActionCommand.ExecuteAsync(null); Assert.Empty(actions);
        service.Result = WithCopy();
        await vm.AnalyzeCommand.ExecuteAsync(null);
        Assert.True(vm.CanUndo); Assert.True(vm.CanExport);
        vm.ReviewUndoCommand.Execute(null); Assert.False(vm.CanSelect); Assert.Empty(actions);
        await vm.AnalyzeCommand.ExecuteAsync(null); await vm.ConfirmActionCommand.ExecuteAsync(null); Assert.Empty(actions);
        vm.ReviewUndoCommand.Execute(null); await vm.ConfirmActionCommand.ExecuteAsync(null);
        Assert.Equal(FormatRestoreOperationKind.Undo, Assert.Single(actions));
        service.Result = WithCopy(external: true);
        await vm.AnalyzeCommand.ExecuteAsync(null);
        Assert.False(vm.CanUndo); Assert.False(vm.CanExport); Assert.True(vm.HasExternalChanges);
        vm.ReviewRegenerateCommand.Execute(null); Assert.Contains("丢弃", vm.ActionWarning);
        await vm.PreserveExternalCommand.ExecuteAsync(null);
        vm.DismissConfirmationCommand.Execute(null); await vm.ConfirmActionCommand.ExecuteAsync(null);
        Assert.Single(actions);
        await vm.PreserveExternalCommand.ExecuteAsync(null);
        vm.ReviewRegenerateCommand.Execute(null); await vm.ConfirmActionCommand.ExecuteAsync(null);
        Assert.Equal([FormatRestoreOperationKind.Undo, FormatRestoreOperationKind.PreserveExternalChanges, FormatRestoreOperationKind.Regenerate], actions);
        Assert.False(vm.IsExecuting); Assert.False(vm.HasPendingAction);
    }

    [Fact] public async Task VerifiedUndoRefreshesPlanAndExternalChangeDuringExportOffersBothChoices()
    {
        var ready = WithCopy();
        var before = ready.WorkingCopy!;
        var copy = before with { LastOperationId = Guid.NewGuid(), Sha256 = "undo" };
        var after = ready with { WorkingCopy = copy, CanUndo = false,
            Plan = ready.Plan! with { SourceSha256 = copy.Sha256 },
            Confirmation = ready.Confirmation! with { LastOperationId = copy.LastOperationId, ObservedSha256 = copy.Sha256 } };
        var undo = new FormatRestoreOperation(1, copy.LastOperationId, copy.ContractVersionId, FormatRestoreOperationKind.Undo,
            FormatRestoreOperationStatus.Completed, ready.Plan, new(), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch,
            before.Sha256, copy.Sha256, [], [], copy, "", "", before.LastOperationId);
        var service = new Service { Result = ready, Apply = (_, _, _) => Task.FromResult(new FormatRestoreExecutionOutcome(
            new(FormatRestoreResultStatus.Completed, copy, undo, []), after, "已撤销")) };
        var vm = new FormatRestoreViewModel(service, Guid.NewGuid());
        await vm.AnalyzeCommand.ExecuteAsync(null);
        Assert.True(vm.ReviewUndoCommand.CanExecute(null));
        vm.ReviewUndoCommand.Execute(null); await vm.ConfirmActionCommand.ExecuteAsync(null);
        Assert.Same(after, vm.Analysis); Assert.Equal("已撤销", vm.ResultMessage);
        Assert.False(vm.ReviewUndoCommand.CanExecute(null)); Assert.True(vm.CanExport); Assert.False(vm.RecoveryRequired);
        vm.ChooseExportCommand.Execute(null);
        service.Result = WithCopy(external: true);
        service.Export = (_, _) => Task.FromResult(new DocxExportResult(DocxExportStatus.SourceChanged, "文件已变化"));
        await vm.ExportCommand.ExecuteAsync(null);
        Assert.False(vm.CanExport); Assert.True(vm.HasExternalChanges); Assert.True(vm.ShowActions); Assert.Empty(vm.Items);
    }

    [Fact] public async Task ExportConflictIsBoundToPathAndOnlyActualOutputIsReported()
    {
        var service = new Service { Result = WithCopy() };
        var calls = new List<DocxExportRequest>();
        service.Export = (request, _) =>
        {
            calls.Add(request);
            Assert.Equal(service.Result.Confirmation, request.Confirmation);
            return Task.FromResult(request.Choice == DocxConflictChoice.Ask
                ? new DocxExportResult(DocxExportStatus.Conflict, "同名", request.Destination, "conflict")
                : new DocxExportResult(DocxExportStatus.Completed, "已导出", "实际路径 (1).docx"));
        };
        var vm = new FormatRestoreViewModel(service, Guid.NewGuid());
        await vm.AnalyzeCommand.ExecuteAsync(null); vm.ChooseExportCommand.Execute(null);
        Assert.Equal(service.Result.SuggestedExportPath, vm.ExportPath);
        await vm.OverwriteCommand.ExecuteAsync(null); Assert.Empty(calls);
        await vm.ExportCommand.ExecuteAsync(null); Assert.True(vm.HasConflict);
        vm.ExportPath = "另一个.docx"; Assert.False(vm.HasConflict);
        await vm.OverwriteCommand.ExecuteAsync(null); Assert.Single(calls);
        await vm.ExportCommand.ExecuteAsync(null); vm.CancelExportCommand.Execute(null);
        Assert.False(vm.IsChoosingExport); Assert.False(vm.HasConflict); Assert.Equal(2, calls.Count);
        vm.ChooseExportCommand.Execute(null); await vm.ExportCommand.ExecuteAsync(null);
        await vm.RenameCommand.ExecuteAsync(null); Assert.Equal(DocxConflictChoice.Rename, calls[^1].Choice);
        Assert.Contains("实际路径 (1).docx", vm.ResultMessage); Assert.False(vm.IsChoosingExport);
        vm.ChooseExportCommand.Execute(null); await vm.ExportCommand.ExecuteAsync(null);
        await vm.OverwriteCommand.ExecuteAsync(null);
        Assert.Equal(DocxConflictChoice.Overwrite, calls[^1].Choice); Assert.Equal("conflict", calls[^1].ConflictSha256);
        service.Export = (_, _) => throw new IOException("secret-path");
        vm.ChooseExportCommand.Execute(null); await vm.ExportCommand.ExecuteAsync(null);
        Assert.DoesNotContain("secret", vm.ResultMessage); Assert.True(vm.IsChoosingExport); Assert.False(vm.IsExecuting);
    }

    [Fact] public async Task AllAndTableSelectionsExcludeLowConfidenceAndIncludeCells()
    {
        var vm = new FormatRestoreViewModel(new Service(), Guid.NewGuid()); await vm.AnalyzeCommand.ExecuteAsync(null);
        Assert.Empty(vm.Selection.SelectedItemIds!); // Analyzing does not imply consent to restoration.
        vm.SelectAllCommand.Execute(null); Assert.Equal(3, vm.Selection.SelectedItemIds!.Count);
        vm.Items[3].Selected = true; Assert.False(vm.Items[3].Selected);
        vm.Category = "表格"; vm.SelectCategoryCommand.Execute(null);
        Assert.Collection(vm.Selection.SelectedItemIds!, id => Assert.Equal("table", id), id => Assert.Equal("cell", id));
        vm.Items[1].Selected = false; Assert.Equal("cell", Assert.Single(vm.Selection.SelectedItemIds!));
        vm.ClearSelectionCommand.Execute(null); Assert.Empty(vm.Selection.SelectedItemIds!);
    }
    [Fact] public async Task OnlyExplicitConfirmationExecutesAndChangingSelectionInvalidatesConsent()
    {
        var service = new Service();
        var vm = new FormatRestoreViewModel(service, Guid.NewGuid());
        await vm.AnalyzeCommand.ExecuteAsync(null);
        vm.Items[3].Selected = true;
        vm.ReviewSelectionCommand.Execute(null); Assert.False(vm.CanConfirm);
        vm.SelectAllCommand.Execute(null); await vm.ConfirmRestoreCommand.ExecuteAsync(null);
        vm.ReviewSelectionCommand.Execute(null); Assert.Equal(3, vm.DisplayItems.Count);
        vm.Items[1].Selected = false; Assert.False(vm.CanConfirm);
        await vm.ConfirmRestoreCommand.ExecuteAsync(null); Assert.Empty(service.Requests);
        vm.ReviewSelectionCommand.Execute(null); Assert.True(vm.CanConfirm); Assert.Equal(2, vm.DisplayItems.Count);
        await vm.ConfirmRestoreCommand.ExecuteAsync(null);
        Assert.Equal(["char", "cell"], Assert.Single(service.Requests).Scope.SelectedItemIds);
        Assert.True(vm.RecoveryRequired); Assert.False(vm.CanAnalyze); Assert.False(vm.CanConfirm);
        Assert.Empty(vm.Items); Assert.Contains("无法核实", vm.ResultMessage); Assert.DoesNotContain("secret", vm.ResultMessage);
    }

    [Theory]
    [InlineData(FormatRestoreResultStatus.Completed)]
    [InlineData(FormatRestoreResultStatus.RecoveryNeedsReview)]
    public async Task UnverifiedResultsBlockFurtherWritesAndNavigation(FormatRestoreResultStatus status)
    {
        var service = new Service { Execute = (_, _) => Task.FromResult(new FormatRestoreExecutionOutcome(
            new(status, null, null, []), null, status == FormatRestoreResultStatus.Completed ? "已成功" : "恢复需要核验")) };
        var model = new ComparisonResultsViewModel(ComparisonResultsTests.Result(), restore: service);
        var main = new MainViewModel { Results = model, SelectedPage = "results" };
        await model.OpenFormatRestoreCommand.ExecuteAsync(null);
        var vm = model.Restore;
        vm.SelectAllCommand.Execute(null); vm.ReviewSelectionCommand.Execute(null);
        await vm.ConfirmRestoreCommand.ExecuteAsync(null);
        Assert.True(vm.RecoveryRequired); Assert.False(vm.CanReview); Assert.False(vm.CanAnalyze);
        Assert.DoesNotContain("已成功", vm.ResultMessage); Assert.Contains("核验", vm.ResultMessage);
        model.CloseFormatRestoreCommand.Execute(null); main.NavigateCommand.Execute("home");
        Assert.True(main.IsResults); Assert.True(model.FormatRestoreMode);
    }

    [Fact] public async Task PreviewShowsActualCurrentAndTargetUnitsAndHonestDiagnostics()
    {
        var vm = new FormatRestoreViewModel(new Service(), Guid.NewGuid()); await vm.AnalyzeCommand.ExecuteAsync(null);
        var property = Assert.Single(vm.Items[0].Properties);
        Assert.Equal("字号", property.Name); Assert.Equal("10 磅", property.Current); Assert.Equal("12 磅", property.Target);
        Assert.Contains("需审阅", vm.Items[3].EligibilityLabel); Assert.Contains("保留当前格式", vm.Items[3].Diagnostics);
        Assert.Contains("暂不支持", vm.Diagnostics); Assert.DoesNotContain("technical", vm.Diagnostics);
    }
    [Fact] public async Task FailedReanalysisClearsOldPlanAndSelectionWithoutLeakingError()
    {
        var service = new Service(); var vm = new FormatRestoreViewModel(service, Guid.NewGuid());
        await vm.AnalyzeCommand.ExecuteAsync(null); vm.SelectAllCommand.Execute(null);
        service.Fail = true; await vm.AnalyzeCommand.ExecuteAsync(null);
        Assert.False(vm.HasPlan); Assert.False(vm.CanSelect); Assert.Empty(vm.Items); Assert.Empty(vm.Selection.SelectedItemIds!);
        Assert.Contains("加载失败", vm.Message); Assert.DoesNotContain("secret", vm.Message); Assert.False(vm.IsAnalyzing);
    }
    [Fact] public async Task WorkspaceUsesSavedRecordAndKeepsComparisonReviewAndFacts()
    {
        var outcome = ComparisonResultsTests.Result(ComparisonResultsTests.Change()); var service = new Service();
        var vm = new ComparisonResultsViewModel(outcome, restore: service);
        await vm.OpenFormatRestoreCommand.ExecuteAsync(null);
        Assert.True(vm.FormatRestoreMode); Assert.Equal(outcome.Record.RecordId, service.RequestedId);
        vm.Restore.SelectAllCommand.Execute(null); vm.CloseFormatRestoreCommand.Execute(null);
        Assert.True(vm.ComparisonMode); Assert.Same(outcome, vm.Outcome);
        Assert.Equal(Core.Comparisons.ComparisonReviewState.Unresolved, vm.Changes[0].ReviewState);
    }
    [Theory] [InlineData(FormatRestoreAnalysisStatus.SourceChanged)] [InlineData(FormatRestoreAnalysisStatus.WorkingCopyChanged)]
    [InlineData(FormatRestoreAnalysisStatus.RecoveryRequired)]
    public async Task BlockedAnalysisHasNoSelectablePlan(FormatRestoreAnalysisStatus status)
    {
        var service = new Service { Result = new(status, null, null, null, null, "请检查当前文件") };
        var vm = new FormatRestoreViewModel(service, Guid.NewGuid()); await vm.AnalyzeCommand.ExecuteAsync(null);
        vm.SelectAllCommand.Execute(null); Assert.False(vm.HasPlan); Assert.False(vm.CanSelect); Assert.Empty(vm.Items);
        Assert.Equal("请检查当前文件", vm.Message);
    }
}
