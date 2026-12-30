using System.Security.Cryptography;
using FinalCheck.Core;
using FinalCheck.Core.Abstractions;
using FinalCheck.Infrastructure;
using Velopack;
using Velopack.Locators;

namespace FinalCheck.Desktop;

internal sealed class VelopackUpdateInstaller : IUpdateInstaller
{
    private const string PackageId = "FinalCheck.App";

    public bool IsInstalled => OperatingSystem.IsWindows() && VelopackLocator.IsCurrentSet
        && IsEligible(new UpdateManager(GitHubRelease.Repository));

    private static bool IsEligible(UpdateManager manager) =>
        manager.IsInstalled && !manager.IsPortable && manager.AppId == PackageId;

    public async Task<UpdateApplyResult> InstallAsync(UpdateCheckResult update, IProgress<UpdateProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!update.CanApplyInApp || update.ReleaseUrl is not { } page || !GitHubRelease.IsTrustedLink(page))
            throw new InvalidDataException();

        // Resolve only the tag the user reviewed, even if a newer release appeared since the check.
        var channel = update.Channel == UpdateChannel.Stable ? "win" : "beta";
        var source = $"{GitHubRelease.Repository}/releases/download/{page.Segments[^1]}/";
        var manager = new UpdateManager(source, new UpdateOptions { ExplicitChannel = channel, MaximumDeltasBeforeFallback = 0 });
        if (!IsEligible(manager)) throw new InvalidDataException();
        var info = await manager.CheckForUpdatesAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        if (info?.TargetFullRelease is not { } asset || info.IsDowngrade ||
            asset.PackageId != PackageId || asset.Version.ToString() != update.Version ||
            (asset.FileName != $"{PackageId}-{update.Version}-full.nupkg" &&
             asset.FileName != $"{PackageId}-{update.Version}-{channel}-full.nupkg") ||
            asset.SHA256 is not { Length: 64 } || asset.Size <= 0)
            throw new InvalidDataException();

        await manager.DownloadUpdatesAsync(info, value => progress?.Report(new(value)), cancellationToken).ConfigureAwait(false);
        var path = Path.Combine(VelopackLocator.Current.PackagesDir!, asset.FileName);
        await using (var package = File.OpenRead(path))
        {
            var hash = await SHA256.HashDataAsync(package, cancellationToken).ConfigureAwait(false);
            if (package.Length != asset.Size || !Convert.ToHexString(hash).Equals(asset.SHA256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();
        }
        cancellationToken.ThrowIfCancellationRequested();
        manager.ApplyUpdatesAndRestart(asset);
        return new("已请求安装并重启，重启后请核对版本。");
    }
}
