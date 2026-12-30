using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FinalCheck.App.ViewModels;
using FinalCheck.App.Views;
using FinalCheck.Core.Comparisons;
using FinalCheck.Core.Management;
using FinalCheck.Core.Storage;

namespace FinalCheck.App.Tests;

[Collection("AvaloniaHeadless")]
public sealed class BusinessBackupTests
{
    private static readonly string[] BlockNames = ["Projects", "Templates", "TemplateVersions", "ContractVersions",
        "DocumentSnapshots", "ComparisonResults", "ComparisonRecords", "FormatRestoreOperations"];
    private static readonly string[] ActionIds = ["BackupExport", "BackupInspect", "BackupRestore", "BackupCancelRestore"];
    private static readonly int[] Themes = [1, 2];
    private static readonly bool[] Operations = [true, false];

    private sealed class Backup : IBusinessBackupService
    {
        public StorageSettingsTests.FakeStorage Storage { get; } = new();
        public StorageSettingsViewModel Model() => new(Storage, Storage, Storage, Storage, Storage, this);
        public List<BackupExportRequest> Requests { get; } = [];
        public int Restores { get; private set; }
        public bool Fail { get; set; }
        public TaskCompletionSource? Pause { get; set; }
        public async Task<ComparisonExportResult> ExportAsync(BackupExportRequest request, CancellationToken token = default)
        {
            Requests.Add(request);
            if (Pause is not null) await Pause.Task;
            return request.Choice == ExportConflictChoice.Ask
                ? new(ComparisonExportStatus.Conflict, "同名文件", request.Destination, "digest")
                : new(ComparisonExportStatus.Completed, "已导出");
        }

        private BackupResult Result(BackupPreview preview) => Fail
            ? new(new(Failed: 1), Failure: new("校验", "Projects.json", "摘要不一致", "无", "全部", true))
            : new(new(8, 3, 1, 2, 1), preview, ConflictDetails: ["ProjectFolders.json · 同名"]);
        public Task<BackupResult> InspectAsync(string path, CancellationToken token = default)
        {
            var blocks = BlockNames
                .ToDictionary(name => name + ".json", _ => new BackupBlock(3, "hash"));
            return Task.FromResult(Result(new(path, "sha", Storage.Root, new(1, 10, DateTimeOffset.UtcNow, "test", blocks), 2)));
        }
        public async Task<BackupResult> RestoreAsync(BackupPreview preview, CancellationToken token = default)
        {
            Restores++;
            if (Pause is not null) await Pause.Task;
            return Result(preview);
        }
    }

    [Fact]
    public async Task ExportConflictRequiresAnExplicitChoiceAndBindsOverwriteToObservedFile()
    {
        var service = new Backup();
        var vm = service.Model();
        await vm.ExportBackupAsync("test");
        Assert.True(vm.HasBackupConflict);
        vm.CancelBackupCommand.Execute(null);
        Assert.False(vm.HasBackupConflict);
        Assert.Single(service.Requests);
        await vm.ExportBackupAsync("test");
        await vm.RenameBackupCommand.ExecuteAsync(null);
        Assert.Equal(ExportConflictChoice.Rename, service.Requests[^1].Choice);
        await vm.ExportBackupAsync("test");
        await vm.OverwriteBackupCommand.ExecuteAsync(null);
        Assert.Equal(ExportConflictChoice.Overwrite, service.Requests[^1].Choice);
        Assert.Equal("digest", service.Requests[^1].ConflictSha256);
        Assert.False(vm.HasBackupConflict);
        Assert.Contains("已导出", vm.BackupMessage);
    }

    [Fact]
    public async Task InspectionThenConfirmationRefreshesAllThreeListsTemplatesAndUsage()
    {
        var service = new Backup();
        var vm = service.Model();
        var projects = new ProjectsTests.Service();
        var templates = new TemplateCenterTests.Service();
        var main = new MainViewModel(new(), storage: vm, projects: new(projects), templates: new(templates));
        await vm.InspectBackupAsync("test");
        Assert.True(vm.HasBackupPreview);
        Assert.Contains("预计新增", vm.BackupMessage);
        Assert.Contains("同名", vm.BackupMessage);
        Assert.Equal(0, service.Restores);
        Assert.Empty(projects.Queries);
        Assert.Empty(main.Templates.Templates);
        await projects.SaveAsync(null, new("新增项目", "", "", null, null, "", [], ""));
        await vm.RestoreBackupCommand.ExecuteAsync(null);
        Assert.Equal(1, service.Restores);
        Assert.False(vm.HasBackupPreview);
        Assert.Equal(Enum.GetValues<ProjectStatus>(), projects.Queries.Order());
        Assert.Equal("新增项目", Assert.Single(main.Projects.Projects).Project.ProjectName);
        Assert.Single(main.Templates.Templates);
        Assert.Equal(1, service.Storage.UsageCalls);
        Assert.NotEmpty(vm.PhysicalUsage);
        Assert.Equal(0, main.ThemeIndex);
        foreach (var field in new[] { "恢复完成", "新增项目 3", "合并记录 1", "重复跳过 2", "冲突 1", "失败 0" })
            Assert.Contains(field, vm.BackupMessage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothFailureStagesShowDiagnosticsAndInvalidateConfirmation(bool inspect)
    {
        var service = new Backup { Fail = inspect };
        var vm = service.Model();
        await vm.InspectBackupAsync("test");
        service.Fail = true;
        await vm.RestoreBackupCommand.ExecuteAsync(null);
        Assert.True(vm.BackupError);
        Assert.False(vm.HasBackupPreview);
        Assert.Equal(inspect ? 0 : 1, service.Restores);
        Assert.Equal(0, service.Storage.UsageCalls);
        foreach (var field in new[] { "失败阶段：校验", "失败数据块：Projects.json", "失败原因：摘要不一致", "已恢复内容：无", "未恢复内容：全部", "是否允许重试：是" })
            Assert.Contains(field, vm.BackupMessage);
    }

    [Fact]
    public async Task MinimumWindowHasAccessibleLightAndDarkActionsAndBlocksClosingDuringWork()
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(BusinessBackupTests).Assembly);
        await session.Dispatch(async () =>
        {
            var service = new Backup();
            var vm = service.Model();
            var main = new MainViewModel(new(), storage: vm) { SelectedPage = "storage" };
            var window = new MainWindow { Width = 840, Height = 520, DataContext = main };
            try
            {
                window.Show();
                await vm.InspectBackupAsync("test");
                var viewport = window.GetVisualDescendants().OfType<ScrollViewer>().Single(x => x.Name == "StorageViewport");
                foreach (var theme in Themes)
                {
                    main.ThemeIndex = theme;
                    Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                    Assert.Equal(theme == 1 ? ThemeVariant.Light : ThemeVariant.Dark, window.ActualThemeVariant);
                    foreach (var name in ActionIds)
                    {
                        var button = viewport.GetVisualDescendants().OfType<Button>().Single(x => AutomationProperties.GetAutomationId(x) == name);
                        Assert.False(string.IsNullOrEmpty(AutomationProperties.GetName(button)));
                        Assert.True(button.IsEffectivelyVisible && button.IsEnabled);
                        button.BringIntoView(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                        var point = button.TranslatePoint(default, viewport)!.Value;
                        Assert.InRange(point.X, 0, viewport.Viewport.Width - button.Bounds.Width + 1);
                        Assert.InRange(point.Y, 0, viewport.Viewport.Height - button.Bounds.Height + 1);
                    }
                }
                main.ThemeIndex = 1;
                foreach (var restoring in Operations)
                {
                    service.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    vm.RestoreTheme = true;
                    var operation = restoring ? vm.RestoreBackupCommand.ExecuteAsync(null) : vm.ExportBackupAsync("test");
                    Assert.True(vm.BlocksNavigation);
                    main.NavigateCommand.Execute("home");
                    Assert.True(main.IsStorage);
                    window.Close();
                    Assert.True(window.IsVisible);
                    service.Pause.SetResult();
                    await operation;
                    Assert.Equal(2, main.ThemeIndex);
                    Assert.False(vm.BlocksNavigation);
                }
                Assert.Equal(2, Assert.Single(service.Requests).ThemeIndex);
            }
            finally
            {
                service.Pause?.TrySetResult();
                main.ThemeIndex = 0;
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }, CancellationToken.None);
    }

    [Fact]
    public void ViewsHaveNoHardcodedHexColors()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "FinalCheck.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var views = Path.Combine(root.FullName, "src", "FinalCheck.App", "Views");
        var files = Directory.GetFiles(views, "*.axaml", SearchOption.AllDirectories);
        Assert.NotEmpty(files);
        foreach (var file in files) Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b", File.ReadAllText(file));
    }
}
