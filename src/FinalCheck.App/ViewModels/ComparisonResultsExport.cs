using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FinalCheck.Core.Comparisons;

namespace FinalCheck.App.ViewModels;

public sealed partial class ComparisonResultsViewModel
{
    private readonly IComparisonExportService? exportService;
    private ComparisonExportData? report;
    private string? conflictHash;

    public IReadOnlyList<string> ExportScopes { get; } = ["全部修改项", "当前筛选结果"];
    public IReadOnlyList<string> ExportFormats { get; } = ["Excel 修改清单", "Markdown 修改说明", "TXT 修改说明"];
    [ObservableProperty] private int exportScopeIndex;
    [ObservableProperty] private int exportFormatIndex;
    [ObservableProperty] private bool exportOpen;
    [ObservableProperty] private bool exporting;
    [ObservableProperty] private string exportPath = "";
    [ObservableProperty] private string exportMessage = "";
    [ObservableProperty] private string description = "";
    [ObservableProperty] private bool exportConflict;
    [ObservableProperty] private string copyMessage = "";

    private ComparisonExportFormat Format => (ComparisonExportFormat)ExportFormatIndex;
    private string SuggestedPath(string? directory) => Path.Combine(directory ?? "",
        ComparisonExportNames.FileName(Outcome.Record.CurrentFile.Name, Format));

    [RelayCommand]
    private void ToggleExport()
    {
        if (Exporting || !ComparisonMode) return;
        if (pendingSearch is not null) RefreshEntries();
        ExportOpen = !ExportOpen;
    }

    partial void OnExportOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ReadingMode));
        RefreshExport();
    }

    partial void OnExportFormatIndexChanged(int oldValue, int newValue)
    {
        if (newValue < 0 || oldValue < 0) return;
        var directory = Path.GetDirectoryName(ExportPath);
        var oldName = ComparisonExportNames.FileName(Outcome.Record.CurrentFile.Name, (ComparisonExportFormat)oldValue);
        ExportPath = Path.GetFileName(ExportPath) == oldName || string.IsNullOrWhiteSpace(Path.GetFileName(ExportPath))
            ? SuggestedPath(directory) : Path.ChangeExtension(ExportPath, ComparisonExportNames.Extension(Format));
        RefreshExport();
    }

    partial void OnExportScopeIndexChanged(int value) => RefreshExport();
    partial void OnExportPathChanged(string value) => ResetConflict();

    private void ResetConflict()
    {
        conflictHash = null;
        ExportConflict = false;
        ExportMessage = Path.IsPathFullyQualified(ExportPath) ? "" : "请选择本地目录或填写完整保存路径。";
    }

    private void RefreshExport()
    {
        if (!ExportOpen && report is null) return;
        ResetConflict();
        CopyMessage = Description = "";
        report = null;
        if (!ExportOpen || exportService is null) return;
        var filtered = ExportScopeIndex == 1;
        var filters = filtered
            ? $"状态 {(StatusFilter == "全部" ? "全部（隐藏人工忽略）" : StatusFilter)} · 类型 {TypeFilter} · 搜索「{SearchText.Trim()}」"
            : "不应用搜索、类型和状态筛选，包含人工忽略项";
        var rules = Outcome.Record.IgnoreRules;
        var policy = (!filtered || ShowAllDifferences ? "未应用 · " : "按工作台显示 · ") + IgnoreRulesLabel +
            (rules.Characters.Length > 0 ? $" · 字符「{rules.Characters}」" : "");
        var rows = (filtered ? visibleChanges : Changes).Select(vm =>
        {
            var item = filtered ? vm.Item : vm.RawItem;
            return new ComparisonExportRow(item, vm.TypeLabel, vm.Location, string.Join("\n", ChangeItemViewModel.DescribeFormats(item)),
                vm.CommentDetails, vm.RevisionDetails);
        }).ToArray();
        report = new(Outcome.Record, filtered ? ComparisonExportScope.Filtered : ComparisonExportScope.All,
            filters, policy, Changes.Count, Outcome.Result.Groups, rows, (IntegrityNotice + "\n" + DiagnosticDetails).Trim());
        Description = exportService.Describe(report, Format == ComparisonExportFormat.Markdown);
    }

    public async Task CopyDescriptionAsync(Func<string, Task> copy)
    {
        ArgumentNullException.ThrowIfNull(copy);
        if (pendingSearch is not null) RefreshEntries();
        var captured = report;
        if (captured is null) return;
        try
        {
            await copy(Description);
            if (ReferenceEquals(report, captured)) CopyMessage = "修改说明已复制。";
        }
        catch (Exception)
        {
            if (ReferenceEquals(report, captured)) CopyMessage = "剪贴板不可用，请手动选择并复制。";
        }
    }

    [RelayCommand]
    private Task SaveExportAsync() => PublishAsync(ExportConflictChoice.Ask);
    [RelayCommand]
    private Task OverwriteExportAsync() => PublishAsync(ExportConflictChoice.Overwrite);
    [RelayCommand]
    private Task RenameExportAsync() => PublishAsync(ExportConflictChoice.Rename);
    [RelayCommand]
    private void CancelExport()
    {
        ResetConflict();
        ExportMessage = "已取消导出，原文件保持不变。";
    }

    private async Task PublishAsync(ExportConflictChoice choice)
    {
        if (pendingSearch is not null) RefreshEntries();
        if (Exporting || exportService is null || report is null || IsSaving ||
            (choice != ExportConflictChoice.Ask && !ExportConflict)) return;
        var request = new ComparisonExportRequest(report, Format, ExportPath, choice, conflictHash);
        Exporting = true;
        ExportMessage = "正在导出…";
        try
        {
            var result = await exportService.ExportAsync(request);
            ResetConflict();
            if (result.Status == ComparisonExportStatus.Conflict)
            {
                if (!ReferenceEquals(report, request.Data) || request.Destination != ExportPath) return;
                conflictHash = result.ConflictSha256;
                ExportConflict = true;
            }
            ExportMessage = result.Message;
        }
        catch (Exception) { ResetConflict(); ExportMessage = "导出失败，请核对路径和写入权限。"; }
        finally { Exporting = false; }
    }
}
