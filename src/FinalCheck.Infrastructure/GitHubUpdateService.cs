using System.Text.Json;
using FinalCheck.Core;
using FinalCheck.Core.Abstractions;

namespace FinalCheck.Infrastructure;

public interface IUpdateInstaller
{
    bool IsInstalled { get; }
    Task<UpdateApplyResult> InstallAsync(UpdateCheckResult update, IProgress<UpdateProgress>? progress, CancellationToken cancellationToken);
}

public sealed class GitHubUpdateService(HttpClient client, string currentVersion, IUpdateInstaller installer) : IUpdateService
{
    private const string Releases = "https://api.github.com/repos/bluntvoice/Final-Check/releases?per_page=20";
    private const string Manual = "当前为非安装运行模式，请打开 GitHub Release 页面手动下载安装包。";
    private UpdateCheckResult? available;

    public static HttpClient CreateClient() => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseDefaultCredentials = false,
    })
    {
        Timeout = TimeSpan.FromSeconds(15),
        MaxResponseContentBufferSize = 8 * 1024 * 1024,
    };

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(UpdateCheckOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        available = null;
        if (!ReleaseVersion.TryParse(currentVersion, out var local))
            return new(UpdateStatus.Failed, "无法识别当前版本，请在 GitHub 仓库核对版本。");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Get, Releases);
            request.Headers.UserAgent.ParseAdd("FinalCheck-Desktop");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return Failed($"GitHub 请求失败（HTTP {(int)response.StatusCode}），请稍后重试。");
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
            var release = GitHubRelease.SelectLatest(json.RootElement, options.IncludePrerelease);
            cancellationToken.ThrowIfCancellationRequested();
            if (release is null) return new(UpdateStatus.UpToDate, "最近 20 条发布记录中暂无符合所选通道的版本。");
            var newer = release.Version.ComparePrecedence(local) > 0;
            var canApply = newer && installer.IsInstalled;
            var result = new UpdateCheckResult(newer ? UpdateStatus.UpdateAvailable : UpdateStatus.UpToDate,
                !newer ? "当前已是最新版本。" : canApply ? "发现可用更新，安装后将重启 Final Check。" : Manual,
                release.Version.Value, release.Channel, release.Notes, release.Page, canApply);
            if (canApply) available = result;
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(UpdateStatus.Cancelled, "已取消检查。");
        }
        catch (OperationCanceledException) { return Failed("连接 GitHub 超时，请稍后重试。"); }
        catch (HttpRequestException) { return Failed("无法连接 GitHub，请检查网络后重试。"); }
        catch (JsonException) { return Failed("发布信息格式异常或链接不可信，请稍后重试。"); }
        catch (InvalidOperationException) { return Failed("无法读取发布信息或确定安装状态，请稍后重试。"); }
    }

    public async Task<UpdateApplyResult> DownloadAndApplyUpdateAsync(UpdateCheckResult update,
        IProgress<UpdateProgress>? progress, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (!update.CanApplyInApp || !ReferenceEquals(update, available))
            return new("未确认有效的安装目标，请重新检查更新。");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!installer.IsInstalled) return new(Manual);
            return await installer.InstallAsync(update, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new("已取消下载，当前版本可继续使用。", Cancelled: true);
        }
        catch (InvalidDataException) { return new("更新包与发布信息不符，已停止安装。", CanRetry: true); }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            return new("下载失败或超时，请检查网络后重试。", CanRetry: true);
        }
        catch (Exception)
        {
            return new("下载或启动安装失败，请检查磁盘空间和权限后重试。当前版本可继续使用。", CanRetry: true);
        }
    }

    private static UpdateCheckResult Failed(string message) => new(UpdateStatus.Failed, message, CanRetry: true);
}
