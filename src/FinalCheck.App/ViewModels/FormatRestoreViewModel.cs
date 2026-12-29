using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FinalCheck.Core.Formatting;

namespace FinalCheck.App.ViewModels;

public sealed record RestorePropertyPreview(string Name, string Current, string Target, string CurrentLabel = "当前格式");

public sealed partial class RestoreItemViewModel : ViewModelBase
{
    private readonly Action changed;
    public RestoreItemViewModel(FormatRestoreItem item, IReadOnlyDictionary<string, string> locations, Action changed, bool restored = false)
    {
        Item = item; this.changed = changed; IsRestored = restored;
        Location = locations.GetValueOrDefault(item.CurrentNodeId, "位置暂无法定位") +
            (item.NodeType == Core.Documents.DocumentNodeKind.Run ? " / 文字片段" : "");
        using var current = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(item.CurrentFormatting));
        using var target = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(item.TargetFormatting));
        Properties = item.Difference.Select(path => new RestorePropertyPreview(PropertyLabel(path),
            PropertyValue(current.RootElement, path), PropertyValue(target.RootElement, path), restored ? "恢复前格式" : "当前格式")).ToArray();
    }
    public FormatRestoreItem Item { get; }
    public bool IsRestored { get; }
    [ObservableProperty] private bool interactionEnabled = true;
    partial void OnInteractionEnabledChanged(bool value) => OnPropertyChanged(nameof(CanSelect));
    public bool CanSelect => !IsRestored && InteractionEnabled && Item.Eligibility == FormatRestoreEligibility.Eligible;
    private bool selected;
    public bool Selected
    {
        get => selected;
        set { if (!InteractionEnabled || IsRestored) return; if (SetProperty(ref selected, value && CanSelect)) changed(); }
    }
    public string Location { get; }
    public string CategoryLabel => CategoryName(Item.Category);
    public string EligibilityLabel => IsRestored ? "已恢复（原始比对事实保留）" : Item.Eligibility switch { FormatRestoreEligibility.Eligible => "可恢复", FormatRestoreEligibility.NeedsReview => "需审阅，自动恢复跳过", _ => "暂不支持" };
    public string ConfidenceLabel => $"映射可信度 {Item.Confidence.ToString("P0", CultureInfo.CurrentCulture)}";
    public IReadOnlyList<RestorePropertyPreview> Properties { get; }
    public string Diagnostics => string.Join("；", Item.Diagnostics.Select(DiagnosticText)) +
        (Item.FallbackSource is null ? "" : "；使用映射或邻近格式作为目标，请核对位置。");
    public static string CategoryName(FormatRestoreCategory category) => category switch
    { FormatRestoreCategory.Character => "字符", FormatRestoreCategory.Paragraph => "段落", FormatRestoreCategory.Table => "表格", _ => "单元格" };
    internal static string DiagnosticText(FormatRestoreDiagnostic diagnostic) => diagnostic.Code switch
    {
        "LowConfidenceMapping" => "映射证据不足，保留当前格式", "UnmappedNode" => "没有可靠对应位置，保留当前格式",
        "UnsupportedTableStyle" => "表格样式/条件格式暂不支持完整恢复", "MergeStructurePreserved" => "保留当前合并结构",
        "StyleReferencePreserved" => "目标样式不兼容，保留现有样式引用", "AddedParagraphFallbackUsed" => "新增段落使用两侧一致的邻近格式",
        "AddedTextFallbackUsed" => "新增文字使用可靠邻近目标格式", "ExistingFormatRevisionPreserved" => "保留原有格式修订",
        "MixedRunFormattingNeedsReview" => "文字片段对应多个目标格式，保留当前格式待审阅", "TableStructureChanged" => "表格结构有变化，仅处理可靠对应单元格",
        "RestoreConfirmationExpired" => "确认已过期，请重新核对计划", "InvalidRestoreSelection" => "所选项目已失效或不安全，请重新选择",
        "ExternalModificationDetected" => "已保留外部修改，原比对记录保持不变",
        "OriginalIdentityMismatch" => "请检查原件路径和内容", "IncompleteDocument" => "外部文件未能完整解析，保留原状",
        "NoUndoableRestore" => "没有可撤销的恢复，请重新分析", "UndoHashMismatch" => "外部修改阻止了撤销",
        "WorkingCopyExternallyModified" => "工作文件被外部修改，停止覆盖", "WorkingCopyWriteFailed" => "工作文件写入未确认完成，请检查占用、权限及恢复状态",
        "OperationPersistenceUncertain" => "工作文件与历史提交状态待核验，保留文件和备份并重启", "RollbackNeedsReview" => "失败回滚需要核验，保留恢复材料并重启",
        _ => "恢复提示（" + diagnostic.Code + "）",
    };
    private static string PropertyLabel(string path)
    {
        var property = path.Contains('.') ? path[(path.IndexOf('.') + 1)..] : path;
        property = property.Replace("Fonts.", "Font.", StringComparison.Ordinal);
        return property switch
        {
            "ParagraphStyleId" => "段落样式", "RowHeightTwips" => "行高（twip）", "RowHeightRule" => "行高规则", "WidthType" => "宽度单位",
            _ when property.StartsWith("Borders.", StringComparison.Ordinal) => "边框（" + property[8..] + "）",
            _ => ChangeItemViewModel.PropertyName(property),
        };
    }
    private static string PropertyValue(JsonElement root, string path)
    {
        var value = root;
        foreach (var segment in path.Split('.'))
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(segment, out value)) return "未指定";
        if (value.ValueKind == JsonValueKind.Null) return "未指定";
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
        return ChangeItemViewModel.FormatValue(path[(path.LastIndexOf('.') + 1)..], text);
    }
}

public sealed partial class FormatRestoreViewModel(IFormatRestoreWorkspaceService? service, Guid recordId) : ViewModelBase
{
    public FormatRestoreAnalysis? Analysis { get; private set; }
    private bool changingSelection;
    private FormatRestoreOperationKind? pendingAction;
    private string? conflictHash;
    [ObservableProperty] private string exportPath = "";
    [ObservableProperty] private bool isChoosingExport;
    public bool HasConflict => conflictHash is not null;
    public bool HasPendingAction => pendingAction is not null;
    public bool ShowActions => !IsConfirming && !HasPendingAction && !IsChoosingExport && !IsExecuting;
    public bool HasExternalChanges => Analysis is { Status: FormatRestoreAnalysisStatus.WorkingCopyChanged, Confirmation: not null };
    public bool CanExport => CanAnalyze && ShowActions && Analysis is { Status: FormatRestoreAnalysisStatus.Ready, Confirmation: not null };
    public bool CanUndo => CanExport && Analysis!.CanUndo;
    public string UndoHint => CanUndo ? "" : HasExternalChanges ? "检测到外部修改，已阻止撤销和导出。" : "没有可撤销的最近一次格式恢复。";
    public string ActionWarning => pendingAction == FormatRestoreOperationKind.Undo
        ? "将撤销此版本最近一次恢复的格式，保留文字、修订和批注。请先关闭 Word/WPS。"
        : "将丢弃当前工作文件中的外部修改和已有恢复，从原始修订版重新生成。旧文件仅作内部备份，请先关闭 Word/WPS。";
    public string ActionCaption => pendingAction == FormatRestoreOperationKind.Undo ? "确认撤销" : "确认丢弃并重新生成";
    partial void OnIsChoosingExportChanged(bool value) => NotifyAvailability();
    partial void OnExportPathChanged(string value)
    {
        if (!IsChoosingExport) return;
        SetConflict(null);
        ResultMessage = "";
    }
    private void SetConflict(string? hash)
    {
        conflictHash = hash;
        OnPropertyChanged(nameof(HasConflict));
    }
    private FormatRestoreExecutionRequest? confirmation;
    private CancellationTokenSource? executionCancellation;
    private long executionRevision;
    private RestoreItemViewModel[] confirmationItems = [];
    public ObservableCollection<RestoreItemViewModel> Items { get; } = [];
    [ObservableProperty] private bool isAnalyzing;
    [ObservableProperty] private bool isExecuting;
    [ObservableProperty] private bool isConfirming;
    [ObservableProperty] private bool recoveryRequired;
    [ObservableProperty] private string message = "点击分析，预览当前版本的格式恢复项目。";
    [ObservableProperty] private string resultMessage = "";
    [ObservableProperty] private string progressText = "";
    [ObservableProperty] private string category = "全部";
    public IReadOnlyList<string> Categories { get; } = ["全部", "字符", "段落", "表格", "单元格"];
    public bool HasMessage => Message.Length > 0;
    partial void OnMessageChanged(string value) => OnPropertyChanged(nameof(HasMessage));
    public bool HasResult => ResultMessage.Length > 0;
    partial void OnResultMessageChanged(string value) => OnPropertyChanged(nameof(HasResult));
    public bool HasPlan => Analysis?.Plan is not null;
    public string SourceLabel => Analysis?.WorkingCopy is null ? "恢复来源：原始修订版" : "恢复来源：当前格式恢复版";
    public string SourcePath => Analysis?.SourcePath ?? "";
    public bool IsBusy => IsAnalyzing || IsExecuting;
    public bool CanAnalyze => !IsBusy && !RecoveryRequired;
    public string Summary =>
        $"待恢复 {Items.Count(item => !item.IsRestored)} 项 · 可恢复 {Items.Count(item => !item.IsRestored && item.Item.Eligibility == FormatRestoreEligibility.Eligible)} · 需审阅/不支持 {Items.Count(item => !item.IsRestored && item.Item.Eligibility != FormatRestoreEligibility.Eligible)} · 已选 {Items.Count(item => item.Selected)} · 最近已恢复 {Items.Count(item => item.IsRestored)}";
    private IReadOnlyList<FormatRestoreDiagnostic> executionDiagnostics = [];
    public string Diagnostics => string.Join("\n", (Analysis?.Plan?.Diagnostics ?? []).Concat(executionDiagnostics).Select(RestoreItemViewModel.DiagnosticText).Distinct(StringComparer.Ordinal));
    public bool CanSelect => HasPlan && !IsBusy && !RecoveryRequired && !HasPendingAction && !IsChoosingExport;
    public bool CanReview => CanSelect && !IsConfirming && Items.Any(item => item.Selected);
    public bool CanConfirm => IsConfirming && confirmation is not null && !IsBusy && !RecoveryRequired;
    public IReadOnlyList<RestoreItemViewModel> DisplayItems => IsConfirming ? confirmationItems : Items;
    public string ConfirmationSummary => $"本次拟恢复 {confirmationItems.Length} 项；请核对下方位置和当前/目标格式，关闭 Word/WPS 后确认。仅更新格式恢复版。";
    public string SelectionSummary => string.Join("\n", Items.Where(item => item.Selected).Select(item => $"{item.CategoryLabel} · {item.Location}"));
    public FormatRestoreScope Selection => new(FormatRestoreScopeKind.SelectedItems, SelectedItemIds: Items.Where(item => item.Selected).Select(item => item.Item.RestoreItemId).ToArray());
    partial void OnIsAnalyzingChanged(bool value) => NotifyAvailability();
    partial void OnIsExecutingChanged(bool value) => NotifyAvailability();
    partial void OnRecoveryRequiredChanged(bool value) => NotifyAvailability();
    partial void OnIsConfirmingChanged(bool value) { OnPropertyChanged(nameof(DisplayItems)); NotifyAvailability(); }
    [RelayCommand(CanExecute = nameof(CanAnalyze))] private async Task AnalyzeAsync()
    {
        if (!CanAnalyze) return;
        DismissConfirmation();
        Analysis = null; Items.Clear(); ResultMessage = ""; executionDiagnostics = []; NotifyPlan();
        if (service is null) { Message = "恢复分析服务不可用。"; return; }
        IsAnalyzing = true; Message = "正在核验当前文件与历史映射…";
        try
        {
            var analysis = await service.AnalyzeAsync(recordId);
            ApplyAnalysis(analysis);
            Message = analysis.Message;
            if (HasPlan && Items.Count == 0) Message += " 没有可列出的格式差异；请同时核对解析与恢复提示。";
        }
        catch (Exception) { Analysis = null; Message = "恢复计划加载失败，请重试或检查文件与存储状态。"; }
        finally { IsAnalyzing = false; NotifyPlan(); }
    }
    private void ApplyAnalysis(FormatRestoreAnalysis analysis)
    {
        Analysis = analysis; Items.Clear();
        RecoveryRequired |= analysis.Status == FormatRestoreAnalysisStatus.RecoveryRequired;
        if (analysis.Comparison is { } comparison)
        {
            var locations = ChangeItemViewModel.Locations(comparison.Current);
            foreach (var item in analysis.Plan?.RestoreItems ?? []) Items.Add(new(item, locations, SelectionChanged));
            foreach (var item in analysis.LastRestoredItems) Items.Add(new(item, locations, SelectionChanged, true));
        }
        NotifyPlan();
    }
    [RelayCommand(CanExecute = nameof(CanReview))] private void ReviewSelection()
    {
        if (!CanReview || Analysis?.Plan is not { } plan || Analysis.ContractVersionId is not { } version) return;
        ResultMessage = "";
        confirmationItems = Items.Where(item => item.Selected && item.CanSelect).ToArray();
        confirmation = new(version, plan.PlanId, plan.SourceSha256, Analysis.DataRootId, Analysis.StorageGeneration, Selection);
        OnPropertyChanged(nameof(ConfirmationSummary)); IsConfirming = true;
    }
    [RelayCommand] private void DismissConfirmation()
    {
        if (IsExecuting) return;
        confirmation = null; confirmationItems = []; IsConfirming = false;
        pendingAction = null; IsChoosingExport = false; SetConflict(null); NotifyAvailability();
    }
    [RelayCommand] private void CancelExecution()
    {
        if (!IsExecuting) return;
        executionCancellation?.Cancel(); ProgressText = "已请求取消，等待安全处理；提交阶段会先完成一致性写入。";
    }
    [RelayCommand(CanExecute = nameof(CanConfirm))] private async Task ConfirmRestoreAsync()
    {
        if (!CanConfirm || service is null || confirmation is not { } request) return;
        await RunOperationAsync(request.ContractVersionId, FormatRestoreOperationKind.Restore,
            (progress, token) => service.ExecuteAsync(recordId, request, progress, token));
    }
    [RelayCommand(CanExecute = nameof(CanUndo))] private void ReviewUndo()
    {
        if (CanUndo) ReviewAction(FormatRestoreOperationKind.Undo);
    }
    [RelayCommand] private void ReviewRegenerate()
    {
        if (CanAnalyze && ShowActions && HasExternalChanges) ReviewAction(FormatRestoreOperationKind.Regenerate);
    }
    private void ReviewAction(FormatRestoreOperationKind action)
    {
        ResultMessage = ""; pendingAction = action;
        OnPropertyChanged(nameof(ActionCaption)); OnPropertyChanged(nameof(ActionWarning)); NotifyAvailability();
    }
    [RelayCommand] private Task PreserveExternalAsync() =>
        CanAnalyze && ShowActions && HasExternalChanges ? ApplyAsync(FormatRestoreOperationKind.PreserveExternalChanges) : Task.CompletedTask;
    [RelayCommand] private Task ConfirmActionAsync() =>
        CanAnalyze && pendingAction is { } action ? ApplyAsync(action) : Task.CompletedTask;
    private Task ApplyAsync(FormatRestoreOperationKind action)
    {
        if (service is null || Analysis?.Confirmation is not { } expected) return Task.CompletedTask;
        return RunOperationAsync(expected.ContractVersionId, action,
            (_, token) => service.ApplyWorkingCopyAsync(recordId, expected, action, token));
    }

    private async Task RunOperationAsync(Guid version, FormatRestoreOperationKind action,
        Func<IProgress<FormatRestoreProgress>, CancellationToken, Task<FormatRestoreExecutionOutcome>> execute)
    {
        IsExecuting = true; ResultMessage = ""; executionDiagnostics = [];
        Message = "";
        ProgressText = action switch
        {
            FormatRestoreOperationKind.Undo => "正在核验最近一次操作并撤销格式…",
            FormatRestoreOperationKind.PreserveExternalChanges => "正在解析外部修改并重新比对…",
            FormatRestoreOperationKind.Regenerate => "正在核验原始修订版并重新生成…",
            _ => "正在重新核验恢复计划…",
        };
        var revision = ++executionRevision;
        using var cancellation = new CancellationTokenSource(); executionCancellation = cancellation;
        try
        {
            var progress = new Progress<FormatRestoreProgress>(value =>
            {
                if (IsExecuting && executionRevision == revision && !cancellation.IsCancellationRequested)
                    ProgressText = StageName(value.Stage) + (value.TotalItems is > 0 ? $" · 已处理 {value.ProcessedItems} 处 / 计划 {value.TotalItems} 项" : "");
            });
            var outcome = await execute(progress, cancellation.Token);
            executionDiagnostics = outcome.Result.Diagnostics;
            RecoveryRequired = outcome.Result.Status == FormatRestoreResultStatus.RecoveryNeedsReview;
            if (outcome.Result.Status == FormatRestoreResultStatus.Completed &&
                (outcome.Result.Operation is not { Status: FormatRestoreOperationStatus.Completed } operation ||
                    outcome.Result.WorkingCopy is not { } copy || copy.Sha256 != operation.AfterSha256 ||
                    copy.LastOperationId != operation.OperationId || copy.ContractVersionId != version ||
                    operation.ContractVersionId != version || operation.Kind != action ||
                    action == FormatRestoreOperationKind.Undo && operation.UndoesOperationId != Analysis?.Confirmation?.LastOperationId))
                RecoveryRequired = true;
            if (outcome.Analysis is { } refreshed) ApplyAnalysis(refreshed);
            else { Analysis = null; Items.Clear(); }
            ResultMessage = RecoveryRequired && outcome.Result.Status == FormatRestoreResultStatus.Completed
                ? "提交结果与当前工作文件无法一致核验，请保留恢复材料并重启检查。" : outcome.Message;
            Message = "";
        }
        catch (Exception)
        {
            Analysis = null; Items.Clear(); RecoveryRequired = true;
            Message = "";
            ResultMessage = "无法核实恢复提交状态，请正常关闭并重启核验。文件与恢复材料保留，不能直接重试覆盖。";
        }
        finally
        {
            executionCancellation = null; IsExecuting = false;
            ProgressText = ""; DismissConfirmation(); NotifyPlan();
        }
    }
    [RelayCommand(CanExecute = nameof(CanExport))] private void ChooseExport()
    {
        if (!CanExport) return;
        ResultMessage = ""; ExportPath = Analysis!.SuggestedExportPath; IsChoosingExport = true;
    }
    [RelayCommand] private void CancelExport()
    {
        if (!IsChoosingExport || IsExecuting) return;
        DismissConfirmation(); ResultMessage = "已取消导出。";
    }
    [RelayCommand] private Task ExportAsync() => SaveAsync(DocxConflictChoice.Ask);
    [RelayCommand] private Task OverwriteAsync() => SaveAsync(DocxConflictChoice.Overwrite);
    [RelayCommand] private Task RenameAsync() => SaveAsync(DocxConflictChoice.Rename);
    private async Task SaveAsync(DocxConflictChoice choice)
    {
        if (!IsChoosingExport || !CanAnalyze || service is null || Analysis?.Confirmation is not { } expected ||
            HasConflict != (choice != DocxConflictChoice.Ask)) return;
        var request = new DocxExportRequest(expected, ExportPath, choice, conflictHash);
        IsExecuting = true; ResultMessage = ""; ProgressText = "正在核验并导出独立 DOCX…";
        using var cancellation = new CancellationTokenSource(); executionCancellation = cancellation;
        try
        {
            var result = await service.ExportAsync(recordId, request, cancellation.Token);
            SetConflict(result.Status == DocxExportStatus.Conflict ? result.ConflictSha256 : null);
            ResultMessage = result.Message;
            if (result.Status == DocxExportStatus.Completed && result.Path is { } path)
            {
                IsChoosingExport = false;
                ResultMessage += " " + DisplayPath(path);
            }
            if (result.Status == DocxExportStatus.SourceChanged)
            {
                IsChoosingExport = false;
                Analysis = null; Items.Clear(); Message = ""; NotifyPlan();
                ApplyAnalysis(await service.AnalyzeAsync(recordId));
            }
        }
        catch (OperationCanceledException) { ResultMessage = "已取消导出。"; }
        catch (Exception) { ResultMessage = "导出或刷新未完成，请检查目标文件和权限后重新分析。"; }
        finally
        {
            executionCancellation = null; IsExecuting = false; ProgressText = "";
        }
    }

    private static string DisplayPath(string path)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return home.Length > 0 && path.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            ? "~" + path[home.Length..] : path;
    }

    private static string StageName(FormatRestoreStage stage) => stage switch
    {
        FormatRestoreStage.PreparingWorkingCopy => "准备工作文件", FormatRestoreStage.ApplyingCharacterFormatting => "处理字符格式",
        FormatRestoreStage.ApplyingParagraphFormatting => "处理段落格式", FormatRestoreStage.ApplyingTableFormatting => "处理表格/单元格格式",
        FormatRestoreStage.Saving => "保存候选文件", FormatRestoreStage.Reparsing => "重新解析候选文件",
        FormatRestoreStage.Validating => "验证内容、修订和批注", FormatRestoreStage.CandidateValidated => "候选文件验证完成，尚未提交",
        FormatRestoreStage.Committing => "正在提交工作文件与恢复历史", FormatRestoreStage.Completed => "一致性写入已完成", _ => "核验恢复计划",
    };
    [RelayCommand] private void SelectAll() => Choose(item => item.CanSelect);
    [RelayCommand] private void SelectCategory()
    {
        Choose(item => item.CanSelect &&
            (Category == "全部" || item.CategoryLabel == Category || Category == "表格" && item.Item.Category == FormatRestoreCategory.Cell));
    }
    [RelayCommand] private void ClearSelection() => Choose(_ => false);
    private void Choose(Func<RestoreItemViewModel, bool> select)
    {
        if (!CanSelect) return;
        changingSelection = true;
        try { foreach (var item in Items) item.Selected = select(item); }
        finally { changingSelection = false; SelectionChanged(); }
    }
    private void SelectionChanged()
    {
        if (changingSelection) return;
        if (IsConfirming) DismissConfirmation();
        OnPropertyChanged(nameof(Summary)); OnPropertyChanged(nameof(SelectionSummary));
        NotifyAvailability();
    }
    private void NotifyPlan()
    {
        OnPropertyChanged(nameof(HasPlan)); OnPropertyChanged(nameof(CanSelect)); OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(SourceLabel)); OnPropertyChanged(nameof(SourcePath)); OnPropertyChanged(nameof(Diagnostics));
        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(DisplayItems)); NotifyAvailability();
    }
    private void NotifyAvailability()
    {
        foreach (var item in Items) item.InteractionEnabled = CanSelect;
        OnPropertyChanged(nameof(CanExport)); OnPropertyChanged(nameof(CanUndo)); OnPropertyChanged(nameof(UndoHint));
        OnPropertyChanged(nameof(HasExternalChanges)); OnPropertyChanged(nameof(HasPendingAction)); OnPropertyChanged(nameof(ShowActions));
        OnPropertyChanged(nameof(IsBusy)); OnPropertyChanged(nameof(CanAnalyze)); OnPropertyChanged(nameof(CanSelect));
        OnPropertyChanged(nameof(CanReview)); OnPropertyChanged(nameof(CanConfirm));
        ReviewUndoCommand.NotifyCanExecuteChanged(); ChooseExportCommand.NotifyCanExecuteChanged();
        AnalyzeCommand.NotifyCanExecuteChanged(); ReviewSelectionCommand.NotifyCanExecuteChanged(); ConfirmRestoreCommand.NotifyCanExecuteChanged();
    }
}
