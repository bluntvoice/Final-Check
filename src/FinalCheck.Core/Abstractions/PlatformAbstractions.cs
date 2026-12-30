namespace FinalCheck.Core.Abstractions;

public interface IAppDataPathProvider
{
    string GetAppDataDirectory();

    string GetDatabasePath();
}

public interface IFileHashService
{
    ValueTask<string> ComputeSha256Async(
        Stream stream,
        CancellationToken cancellationToken = default);
}

public interface IUpdateService
{
    Task<UpdateCheckResult> CheckForUpdatesAsync(
        UpdateCheckOptions options, CancellationToken cancellationToken = default);

    // Only after the user confirms the specific release and restart.
    Task<UpdateApplyResult> DownloadAndApplyUpdateAsync(
        UpdateCheckResult update, IProgress<UpdateProgress>? progress, CancellationToken cancellationToken = default);
}

public interface IExternalLinkOpener
{
    bool TryOpen(Uri link);
}

public enum UpdateStatus { UpToDate, UpdateAvailable, Failed, Cancelled }
public enum UpdateChannel { Stable, Prerelease }

public sealed record UpdateCheckOptions(bool IncludePrerelease = false);
public sealed record UpdateCheckResult(
    UpdateStatus Status, string Message, string? Version = null, UpdateChannel? Channel = null,
    string? ReleaseNotes = null, Uri? ReleaseUrl = null, bool CanApplyInApp = false, bool CanRetry = false);

public sealed record UpdateProgress(int Percent);
public sealed record UpdateApplyResult(string Message, bool CanRetry = false, bool Cancelled = false);
