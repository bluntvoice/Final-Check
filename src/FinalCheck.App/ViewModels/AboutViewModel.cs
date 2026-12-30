using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FinalCheck.Core;
using FinalCheck.Core.Abstractions;

namespace FinalCheck.App.ViewModels;

public partial class AboutViewModel(IUpdateService? updates = null, IExternalLinkOpener? links = null) : ViewModelBase
{
    private const string InitialMessage = "默认仅检查正式版。检查不会自动下载或安装。";
    private static readonly Uri Repository = new(GitHubRelease.Repository);
    public static string CurrentVersion { get; } = typeof(AboutViewModel).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(AboutViewModel).Assembly.GetName().Version?.ToString(3) ?? "unknown";
    public string VersionLabel { get; } = $"v{CurrentVersion}";
    public string License { get; } = ReadLicense();

    [ObservableProperty] private bool includePrerelease;
    [ObservableProperty] private string message = InitialMessage;
    [ObservableProperty] private string linkMessage = "";
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private bool isDownloading;
    [ObservableProperty] private bool confirming;
    [ObservableProperty] private int percent;
    [ObservableProperty] private bool canRetry;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Target), nameof(HasTarget), nameof(Notes), nameof(HasNotes), nameof(CanInstall), nameof(ManualDownload))]
    private UpdateCheckResult? result;

    public string Target => Result?.Version is { } version ? $"{Result.Channel} · v{version}" : "";
    public bool HasTarget => Result?.Version is not null;
    public string Notes => Result?.ReleaseNotes ?? "";
    public bool HasNotes => Notes.Length > 0;
    public bool CanInstall => Result is { Status: UpdateStatus.UpdateAvailable, CanApplyInApp: true };
    public bool ManualDownload => Result is { Status: UpdateStatus.UpdateAvailable, CanApplyInApp: false, ReleaseUrl: not null };

    partial void OnIncludePrereleaseChanged(bool value)
    {
        Result = null;
        CanRetry = Confirming = false;
        Message = value ? "将同时检查正式版和测试版。测试版可能不稳定。" : InitialMessage;
    }

    [RelayCommand]
    private async Task CheckAsync(CancellationToken token)
    {
        if (IsBusy || Confirming) return;
        IsBusy = true;
        Result = null;
        LinkMessage = "";
        CanRetry = false;
        Message = "正在检查 GitHub Releases…";
        try
        {
            Result = updates is null ? new(UpdateStatus.Failed, "当前未配置更新服务。")
                : await updates.CheckForUpdatesAsync(new(IncludePrerelease), token);
            Message = Result.Message;
            CanRetry = Result.CanRetry;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Result = new(UpdateStatus.Cancelled, "已取消检查。");
            Message = Result.Message;
        }
        finally { IsBusy = false; }
    }

    [RelayCommand]
    private void RequestInstall()
    {
        if (!IsBusy && CanInstall) Confirming = true;
    }

    [RelayCommand]
    private void Dismiss() => Confirming = false;

    [RelayCommand]
    private async Task ConfirmInstallAsync(CancellationToken token)
    {
        if (!Confirming || IsBusy || !CanInstall || updates is null) return;
        Confirming = CanRetry = false;
        IsBusy = IsDownloading = true;
        Percent = 0;
        Message = "正在下载并校验更新包…";
        try
        {
            var progress = new Progress<UpdateProgress>(value =>
            {
                if (IsDownloading && !token.IsCancellationRequested)
                    Percent = Math.Clamp(value.Percent, 0, 100);
            });
            var outcome = await updates.DownloadAndApplyUpdateAsync(Result!, progress, token);
            Message = outcome.Message;
            CanRetry = outcome.CanRetry;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Message = "已取消下载，当前版本可继续使用。";
        }
        finally { IsDownloading = IsBusy = false; }
    }

    [RelayCommand]
    private void Cancel()
    {
        CheckCommand.Cancel();
        ConfirmInstallCommand.Cancel();
    }

    [RelayCommand]
    private async Task RetryAsync()
    {
        if (!CanRetry || IsBusy) return;
        if (CanInstall) RequestInstall();
        else await CheckCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private void OpenRepository() => Open(Repository);

    [RelayCommand]
    private void OpenRelease()
    {
        if (Result?.ReleaseUrl is { } page) Open(page);
    }

    private void Open(Uri page) => LinkMessage = GitHubRelease.IsTrustedLink(page) && links?.TryOpen(page) == true
        ? "已请求浏览器打开 GitHub。" : "无法打开链接，请核对地址或默认浏览器设置。";

    private static string ReadLicense()
    {
        using var reader = new StreamReader(typeof(AboutViewModel).Assembly.GetManifestResourceStream("FinalCheck.LICENSE")!);
        return reader.ReadToEnd();
    }
}
