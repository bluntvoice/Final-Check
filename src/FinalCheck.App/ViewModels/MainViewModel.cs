using Avalonia.Styling;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Reflection;
using FinalCheck.Core.Comparisons;
using FinalCheck.Core.Formatting;

namespace FinalCheck.App.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    public MainViewModel() : this(new ComparisonSetupViewModel()) { }
    private readonly IComparisonWorkflowService? workflow;
    private readonly IFormatRestoreWorkspaceService? restore;
    private readonly IComparisonExportService? export;
    public MainViewModel(ComparisonSetupViewModel comparison, IComparisonWorkflowService? workflow = null, TemplateCenterViewModel? templates = null, ProjectsViewModel? projects = null, StorageSettingsViewModel? storage = null, IFormatRestoreWorkspaceService? restore = null, IComparisonExportService? export = null)
    {
        Comparison = comparison; this.workflow = workflow; Templates = templates ?? new(); Projects = projects ?? new(); Storage = storage ?? new();
        Storage.CurrentTheme = () => ThemeIndex;
        Storage.AfterRestoreAsync = async theme =>
        {
            if (theme.HasValue) ThemeIndex = theme.Value;
            await Task.WhenAll(Projects.RefreshAfterRestoreAsync(), Templates.RefreshAfterRestoreAsync());
        };
        this.restore = restore; this.export = export;
        Comparison.Completed += async result => { if (IsSetup) await ShowResultAsync(result); };
        Projects.Versions.Completed += async result => { if (IsProjects) await ShowResultAsync(result); };
    }
    public ComparisonSetupViewModel Comparison { get; }
    public TemplateCenterViewModel Templates { get; }
    public ProjectsViewModel Projects { get; }
    public StorageSettingsViewModel Storage { get; }
    [ObservableProperty] private int themeIndex;

    partial void OnThemeIndexChanged(int value)
    {
        if (Avalonia.Application.Current is { } application)
            application.RequestedThemeVariant = value switch
            {
                1 => ThemeVariant.Light,
                2 => ThemeVariant.Dark,
                _ => ThemeVariant.Default,
            };
    }

    public bool IsActiveProjects => SelectedPage == "projects";
    public bool IsArchive => SelectedPage == "archive";
    public bool IsRecycle => SelectedPage == "recycle";
    public bool IsStorage => SelectedPage == "storage";
    public bool IsProjects => SelectedPage is "projects" or "archive" or "recycle";
    public bool IsTemplates => SelectedPage == "templates";
    [ObservableProperty] private ComparisonResultsViewModel? results;
    public bool HasResults => Results is not null;
    partial void OnResultsChanged(ComparisonResultsViewModel? value) => OnPropertyChanged(nameof(HasResults));
    private string? pendingPage;
    private int navigationRevision;
    [ObservableProperty] private bool leavePrompt;
    public bool IsHome => SelectedPage == "home";
    public bool IsSetup => SelectedPage == "compare";
    public bool IsResults => SelectedPage == "results";
    public bool IsOther => !IsHome && !IsSetup && !IsResults && !IsTemplates && !IsProjects && !IsStorage;
    partial void OnSelectedPageChanged(string value)
    { navigationRevision++; OnPropertyChanged(nameof(IsHome)); OnPropertyChanged(nameof(IsSetup)); OnPropertyChanged(nameof(IsOther)); OnPropertyChanged(nameof(IsResults)); OnPropertyChanged(nameof(IsTemplates)); OnPropertyChanged(nameof(IsProjects)); OnPropertyChanged(nameof(IsStorage)); }
    public string AppVersion { get; } = GetAppVersion();

    public string AppVersionLabel => $"v{AppVersion}";

    [ObservableProperty]
    private string currentPageTitle = "Final Check";

    [ObservableProperty]
    private string currentPageDescription = "选择两份 DOCX，查看文字、格式、修订与批注变化。";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActiveProjects), nameof(IsArchive), nameof(IsRecycle))]
    private string selectedPage = "home";

    [RelayCommand]
    private void Navigate(string? page)
    {
        if (BlockRestoreNavigation()) return;
        if (Storage.RecoveryRequired) { Storage.Message = "迁移结果需要恢复核验，请正常关闭并重启。核验前不能进入其他数据页面。"; return; }
        if (Storage.IsBackingUp) return;
        if (Storage.IsMigrating) { Storage.Message = "数据位置正在更改，请等待完成或请求取消后再离开。"; return; }
        if (Comparison.IsExecuting || Projects.Versions.IsComparing) { pendingPage = page ?? "home"; LeavePrompt = true; return; }
        SelectedPage = page ?? "home";
        (CurrentPageTitle, CurrentPageDescription) = SelectedPage switch
        {
            "compare" => ("新建比对", "基准版本与当前版本 · 独立比对"),
            "results" => ("比对结果", "查看修改事实 · 原始文件保持不变"),
            "about" => ("关于 Final Check", $".NET 10 + Avalonia 12 · {AppVersionLabel}"),
            "templates" => ("模板中心", "维护标准模板及历史版本 · 原始 DOCX 保持不变"),
            "projects" => ("合同项目", "管理项目与模板绑定 · 既有历史保持不变"),
            "archive" => ("归档项目", "数据保留 · 可恢复到活跃项目"),
            "recycle" => ("项目回收站", "可恢复 · 永久删除需要二次确认"),
            "storage" => ("设置 · 存储", "数据位置与占用 · 更改位置后立即生效"),
            _ => ("Final Check", "选择两份 DOCX，查看文字、格式、修订与批注变化。"),
        };
        if (IsTemplates) Templates.RefreshCommand.Execute(null);
        if (IsStorage) Storage.RefreshCommand.Execute(null);
        if (IsProjects) { Projects.StatusFilter = SelectedPage switch { "archive" => "归档", "recycle" => "回收站", _ => "活跃项目" }; Projects.RefreshCommand.Execute(null); }
    }
    private async Task ShowResultAsync(ComparisonWorkflowResult result)
    {
        if (BlockRestoreNavigation()) return;
        var sourceRevision = navigationRevision;
        try
        {
            CurrentPageDescription = "正在准备文档预览…";
            var prepared = await ComparisonResultsViewModel.CreateAsync(result, workflow, restore, export);
            if (navigationRevision != sourceRevision || BlockRestoreNavigation()) return;
            Results = prepared; SelectedPage = "results";
            CurrentPageTitle = "比对结果"; CurrentPageDescription = "查看修改事实 · 原始文件保持不变";
        }
        catch (Exception) { CurrentPageDescription = "预览加载失败，已保存比对仍可从首页重试查看。"; }
    }
    [RelayCommand] private async Task LoadRecentAsync()
    {
        if (BlockRestoreNavigation() || workflow is null || Comparison.IsExecuting || Storage.BlocksNavigation || Storage.RecoveryRequired) return;
        var sourceRevision = navigationRevision;
        try
        {
            CurrentPageDescription = "正在读取最近比对…";
            var records = await workflow.ListAsync();
            var recent = records.Count > 0 ? records[0] : null;
            if (recent is null) { CurrentPageDescription = "暂无比对记录，请新建比对。"; return; }
            var result = await workflow.LoadAsync(recent.RecordId);
            if (result is not null && navigationRevision == sourceRevision) await ShowResultAsync(result);
        }
        catch (Exception) { CurrentPageDescription = "无法读取历史，请重试。原数据未被修改。"; }
    }
    [RelayCommand] private void Stay() { LeavePrompt = false; pendingPage = null; }
    [RelayCommand] private void ConfirmLeave()
    {
        if (BlockRestoreNavigation() || Storage.BlocksNavigation) return;
        Comparison.CancelCommand.Execute(null); Projects.Versions.CancelComparisonCommand.Execute(null); LeavePrompt = false;
        var destination = pendingPage ?? "home"; pendingPage = null;
        SelectedPage = destination;
        (CurrentPageTitle, CurrentPageDescription) = destination switch
        { "about" => ("关于 Final Check", $".NET 10 + Avalonia 12 · {AppVersionLabel}"), "templates" => ("模板中心", "维护标准模板及历史版本 · 原始 DOCX 保持不变"), "projects" => ("合同项目", "管理项目与模板绑定 · 既有历史保持不变"), "storage" => ("设置 · 存储", "数据位置与占用 · 更改位置后立即生效"), _ => ("Final Check", "比对已请求取消。") };
        if (IsTemplates) Templates.RefreshCommand.Execute(null);
        if (IsStorage) Storage.RefreshCommand.Execute(null);
        if (IsProjects) { Projects.StatusFilter = destination switch { "archive" => "归档", "recycle" => "回收站", _ => "活跃项目" }; Projects.RefreshCommand.Execute(null); }
    }

    private bool BlockRestoreNavigation()
    {
        if (Results?.Restore is not { } workspace || !workspace.IsExecuting && !workspace.RecoveryRequired) return false;
        if (!workspace.RecoveryRequired) workspace.Message = "格式恢复正在执行，请等待完成或请求取消后再离开。";
        return true;
    }

    private static string GetAppVersion()
    {
        var assembly = typeof(MainViewModel).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString(3)
            ?? "unknown";
    }
}
