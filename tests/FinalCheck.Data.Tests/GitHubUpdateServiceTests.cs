using System.Net;
using FinalCheck.Core.Abstractions;
using FinalCheck.Infrastructure;

namespace FinalCheck.Data.Tests;

public sealed class GitHubUpdateServiceTests
{
    private const string Stable = """
        [{"tag_name":"v0.1.0","draft":false,"prerelease":false,"html_url":"https://github.com/bluntvoice/Final-Check/releases/tag/v0.1.0","body":"first\n\nsecond\r\n"}]
        """;

    [Theory]
    [InlineData("0.1.0-alpha.0")]
    [InlineData("0.1.0-dev.17.1")]
    [InlineData("0.1.0-beta.1")]
    public async Task ManualModeChecksOnlyOnDemandAndCannotInstall(string current)
    {
        using var handler = new Feed();
        using var client = new HttpClient(handler);
        var installer = new Installer();
        var service = new GitHubUpdateService(client, current, installer);
        Assert.Equal(0, handler.Calls);
        var update = await service.CheckForUpdatesAsync(new());
        Assert.Equal(1, handler.Calls);
        Assert.Equal(UpdateStatus.UpdateAvailable, update.Status);
        Assert.Equal("0.1.0", update.Version);
        Assert.Equal(UpdateChannel.Stable, update.Channel);
        Assert.Equal("first\n\nsecond\r\n", update.ReleaseNotes);
        Assert.Contains("当前为非安装运行模式", update.Message);
        Assert.False(update.CanApplyInApp);
        await service.DownloadAndApplyUpdateAsync(update, null);
        Assert.Equal(0, installer.Calls);
    }

    [Fact]
    public async Task NetworkAndInvalidResponseAreRetryableAndCancellationIsDistinct()
    {
        using var handler = new Feed { Failure = new HttpRequestException("private diagnostic") };
        using var client = new HttpClient(handler);
        var service = new GitHubUpdateService(client, "0.1.0", new Installer());
        var failed = await service.CheckForUpdatesAsync(new());
        Assert.Equal(UpdateStatus.Failed, failed.Status);
        Assert.True(failed.CanRetry);
        Assert.DoesNotContain("private", failed.Message);
        handler.Failure = new TaskCanceledException();
        Assert.Contains("超时", (await service.CheckForUpdatesAsync(new())).Message);
        handler.Failure = null;
        handler.Status = HttpStatusCode.TooManyRequests;
        Assert.Contains("429", (await service.CheckForUpdatesAsync(new())).Message);
        handler.Status = HttpStatusCode.OK;
        handler.Json = "{}";
        Assert.True((await service.CheckForUpdatesAsync(new())).CanRetry);
        handler.Json = Stable;
        Assert.Equal(UpdateStatus.UpToDate, (await service.CheckForUpdatesAsync(new())).Status);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        Assert.Equal(UpdateStatus.Cancelled, (await service.CheckForUpdatesAsync(new(), cancellation.Token)).Status);
        Assert.Equal(5, handler.Calls);
    }

    [Fact]
    public async Task InstalledModeRejectsChangedOrStaleTargetsAndAllowsRetryAfterFailure()
    {
        using var handler = new Feed();
        using var client = new HttpClient(handler);
        var installer = new Installer { IsInstalled = true };
        var service = new GitHubUpdateService(client, "0.1.0-beta.1", installer);
        var available = await service.CheckForUpdatesAsync(new());
        Assert.True(available.CanApplyInApp);
        await service.DownloadAndApplyUpdateAsync(available with { Version = "1.0.0" }, null);
        Assert.Equal(0, installer.Calls);
        Assert.True((await service.DownloadAndApplyUpdateAsync(available, null)).CanRetry);
        Assert.True((await service.DownloadAndApplyUpdateAsync(available, null)).CanRetry);
        Assert.Equal(2, installer.Calls);
        handler.Json = "[]";
        Assert.Equal(UpdateStatus.UpToDate, (await service.CheckForUpdatesAsync(new())).Status);
        await service.DownloadAndApplyUpdateAsync(available, null);
        Assert.Equal(2, installer.Calls);
    }

    private sealed class Feed : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public Exception? Failure { get; set; }
        public string Json { get; set; } = Stable;
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://api.github.com/repos/bluntvoice/Final-Check/releases?per_page=20", request.RequestUri!.AbsoluteUri);
            Assert.NotEmpty(request.Headers.UserAgent);
            Assert.Null(request.Headers.Authorization);
            Assert.True(cancellationToken.CanBeCanceled);
            if (Failure is not null) throw Failure;
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Json) });
        }
    }

    private sealed class Installer : IUpdateInstaller
    {
        public bool IsInstalled { get; init; }
        public int Calls { get; private set; }
        public Task<UpdateApplyResult> InstallAsync(UpdateCheckResult update, IProgress<UpdateProgress>? progress, CancellationToken cancellationToken)
        {
            Calls++;
            throw Calls == 1 ? new InvalidDataException() : new IOException();
        }
    }
}
