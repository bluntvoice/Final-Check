using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FinalCheck.App.ViewModels;
using FinalCheck.App.Views;
using FinalCheck.Core;
using FinalCheck.Core.Abstractions;

namespace FinalCheck.App.Tests;

[Collection("AvaloniaHeadless")]
public sealed class AboutViewTests
{
    private static HeadlessUnitTestSession Session => HeadlessUnitTestSession.GetOrStartForAssembly(typeof(AboutViewTests).Assembly);
    private static readonly Uri Release = new(GitHubRelease.Repository + "/releases/tag/v0.1.0");
    private static readonly UpdateCheckResult Available = new(UpdateStatus.UpdateAvailable,
        "当前为非安装运行模式，请打开 GitHub Release 页面手动下载安装包。", "0.1.0", UpdateChannel.Stable,
        "第一行\n\n第二行\n第三行", Release);
    private static readonly int[] Themes = [1, 2];
    private static readonly string[] Dependencies =
    [
        ".NET 10", "Avalonia UI 12.1.2", "CommunityToolkit.Mvvm 8.4.2", "Open XML SDK 3.5.1",
        "Entity Framework Core SQLite 10.0.12", "Velopack 1.2.0",
    ];

    [Fact]
    public async Task MinimumWindowShowsLicenseDependenciesAndReachableManualUpdateInBothThemes()
    {
        await Session.Dispatch(async () =>
        {
            var service = new FakeUpdates { Next = Available };
            var about = new AboutViewModel(service, service);
            var main = new MainViewModel(new(), about: about);
            var window = new MainWindow { Width = 840, Height = 520, DataContext = main };
            try
            {
                window.Show();
                main.NavigateCommand.Execute("about");
                Layout(window);
                var view = Assert.Single(window.GetVisualDescendants().OfType<AboutView>());
                var viewport = view.FindControl<ScrollViewer>("AboutViewport")!;
                Assert.True(view.IsEffectivelyVisible);
                Assert.Same(about, view.DataContext);
                Assert.Equal(0, service.Checks);
                Assert.False(about.IncludePrerelease);
                Assert.Equal(main.AppVersionLabel, about.VersionLabel);
                var license = Assert.Single(view.GetVisualDescendants().OfType<Expander>());
                license.IsExpanded = true;
                await about.CheckCommand.ExecuteAsync(null);
                Color? previous = null;
                foreach (var theme in Themes)
                {
                    main.ThemeIndex = theme;
                    Layout(window);
                    Assert.Equal(theme == 1 ? ThemeVariant.Light : ThemeVariant.Dark, view.ActualThemeVariant);
                    Assert.True(viewport.Extent.Height > viewport.Viewport.Height);
                    Assert.InRange(viewport.Extent.Width, 1, viewport.Viewport.Width + 1);
                    var texts = view.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).ToArray();
                    Assert.Contains(texts, t => t.Text == about.VersionLabel && t.Classes.Contains("tabular"));
                    Assert.Contains(texts, t => t.Text?.Contains("Copyright (c) 2026 bluntvoice", StringComparison.Ordinal) == true);
                    Assert.Contains(texts, t => t.Text?.Contains("当前为非安装运行模式", StringComparison.Ordinal) == true);
                    Assert.Contains(texts, t => t.Text == "Stable · v0.1.0");
                    Assert.Contains(texts, t => t.Text?.Contains("合同和备份不会上传", StringComparison.Ordinal) == true);
                    foreach (var name in Dependencies)
                        Assert.Contains(texts, t => t.Text == name + " · MIT");
                    Assert.Equal(Available.ReleaseNotes, view.FindControl<SelectableTextBlock>("ReleaseNotes")!.Text);
                    var check = ButtonFor(view, "检查更新");
                    var color = Assert.IsAssignableFrom<ISolidColorBrush>(check.Background).Color;
                    Assert.NotEqual(previous, color);
                    previous = color;
                    foreach (var button in new[] { check, ButtonFor(view, "GitHub 仓库"), ButtonFor(view, "打开下载页面") })
                    {
                        Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled);
                        button.BringIntoView();
                        Layout(window);
                        var origin = button.TranslatePoint(default, viewport)!.Value;
                        Assert.InRange(origin.X, 0, viewport.Viewport.Width - button.Bounds.Width + 1);
                        Assert.InRange(origin.Y, 0, viewport.Viewport.Height - button.Bounds.Height + 1);
                    }
                    Assert.False(ButtonFor(view, "下载并安装更新").IsEffectivelyVisible);
                }
                about.OpenRepositoryCommand.Execute(null);
                Assert.Equal(GitHubRelease.Repository, service.Opened!.AbsoluteUri);
                Assert.Contains("已请求", about.LinkMessage);
                about.OpenReleaseCommand.Execute(null);
                Assert.Equal(Release, service.Opened);
                Assert.Contains("无法打开", about.LinkMessage);
            }
            finally { main.ThemeIndex = 0; window.Close(); }
        }, CancellationToken.None);
    }

    [Fact]
    public async Task RetryChannelChangeCancellationAndLatestClearObsoleteTargets()
    {
        await Session.Dispatch(async () =>
        {
            var service = new FakeUpdates { Next = new(UpdateStatus.Failed, "连接失败", CanRetry: true) };
            var vm = new AboutViewModel(service);
            await vm.CheckCommand.ExecuteAsync(null);
            Assert.True(vm.CanRetry);
            Assert.Equal("连接失败", vm.Message);
            service.Next = Available;
            await vm.RetryCommand.ExecuteAsync(null);
            Assert.Equal(2, service.Checks);
            Assert.True(vm.ManualDownload);
            vm.IncludePrerelease = true;
            Assert.Null(vm.Result);
            Assert.False(vm.ManualDownload);
            service.Next = new(UpdateStatus.UpToDate, "已是最新版本");
            await vm.CheckCommand.ExecuteAsync(null);
            Assert.True(service.Preview);
            Assert.Equal(UpdateStatus.UpToDate, vm.Result!.Status);
            Assert.False(vm.CanRetry);
            Assert.False(vm.HasNotes);
            service.Pause = true;
            var pending = vm.CheckCommand.ExecuteAsync(null);
            Assert.True(vm.IsBusy);
            vm.CancelCommand.Execute(null);
            await pending;
            Assert.Equal(UpdateStatus.Cancelled, vm.Result!.Status);
            Assert.False(vm.IsBusy);
            Assert.False(vm.CanInstall);
        }, CancellationToken.None);
    }

    [Fact]
    public async Task InstalledFlowRequiresConfirmationOnRetryAndSupportsProgressAndCancellation()
    {
        await Session.Dispatch(async () =>
        {
            var service = new FakeUpdates { Next = Available with { CanApplyInApp = true, Message = "发现更新" } };
            var vm = new AboutViewModel(service);
            var main = new MainViewModel(new(), about: vm) { SelectedPage = "about" };
            var window = new MainWindow { Width = 840, Height = 520, DataContext = main };
            try
            {
                window.Show();
                await vm.CheckCommand.ExecuteAsync(null);
                Layout(window);
                var view = Assert.Single(window.GetVisualDescendants().OfType<AboutView>());
                Assert.True(ButtonFor(view, "下载并安装更新").IsEffectivelyVisible);
                Assert.False(vm.ManualDownload);
                await vm.ConfirmInstallCommand.ExecuteAsync(null);
                Assert.Equal(0, service.Installs);
                vm.RequestInstallCommand.Execute(null);
                Layout(window);
                Assert.True(ButtonFor(view, "确认下载并重启").IsEffectivelyVisible);
                await vm.ConfirmInstallCommand.ExecuteAsync(null);
                Assert.True(vm.CanRetry);
                Assert.Contains("失败", vm.Message);
                await vm.RetryCommand.ExecuteAsync(null);
                Assert.True(vm.Confirming);
                Assert.Equal(1, service.Installs);
                service.Pause = true;
                var pending = vm.ConfirmInstallCommand.ExecuteAsync(null);
                Layout(window);
                Assert.Equal(42, vm.Percent);
                Assert.Equal(42, Assert.Single(view.GetVisualDescendants().OfType<ProgressBar>()).Value);
                Assert.True(ButtonFor(view, "取消下载").IsEffectivelyVisible);
                main.NavigateCommand.Execute("home");
                window.Close();
                Assert.True(main.IsOther && window.IsVisible);
                vm.CancelCommand.Execute(null);
                await pending;
                Assert.False(vm.IsBusy);
                Assert.Contains("取消", vm.Message);
                Assert.True(vm.CanInstall);
            }
            finally { vm.CancelCommand.Execute(null); window.Close(); }
        }, CancellationToken.None);
    }

    private static void Layout(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static Button ButtonFor(AboutView view, string name) =>
        view.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, name));

    private sealed class FakeUpdates : IUpdateService, IExternalLinkOpener
    {
        public required UpdateCheckResult Next { get; set; }
        public bool Pause { get; set; }
        public bool Preview { get; private set; }
        public int Checks { get; private set; }
        public int Installs { get; private set; }
        public Uri? Opened { get; private set; }

        public bool TryOpen(Uri link)
        {
            Opened = link;
            return link != Release;
        }

        public async Task<UpdateCheckResult> CheckForUpdatesAsync(UpdateCheckOptions options, CancellationToken cancellationToken)
        {
            Checks++;
            Preview = options.IncludePrerelease;
            if (Pause) await Task.Delay(Timeout.Infinite, cancellationToken);
            return Next;
        }

        public async Task<UpdateApplyResult> DownloadAndApplyUpdateAsync(UpdateCheckResult update,
            IProgress<UpdateProgress>? progress, CancellationToken cancellationToken)
        {
            Installs++;
            progress?.Report(new(42));
            if (Pause) await Task.Delay(Timeout.Infinite, cancellationToken);
            return new("启动安装失败", CanRetry: true);
        }
    }
}
