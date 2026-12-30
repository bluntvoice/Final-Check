using FinalCheck.Core.Abstractions;

namespace FinalCheck.Infrastructure;

public sealed class DeferredUpdateService : IUpdateService
{
    public Task<UpdateCheckResult> CheckForUpdatesAsync(UpdateCheckOptions options, CancellationToken cancellationToken = default) =>
        Task.FromResult(cancellationToken.IsCancellationRequested
            ? new UpdateCheckResult(UpdateStatus.Cancelled, "已取消检查。")
            : new UpdateCheckResult(UpdateStatus.Failed, "当前未配置更新服务。"));

    public Task<UpdateApplyResult> DownloadAndApplyUpdateAsync(UpdateCheckResult update,
        IProgress<UpdateProgress>? progress, CancellationToken cancellationToken = default) =>
        Task.FromResult(new UpdateApplyResult("当前未配置更新服务。"));
}
