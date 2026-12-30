using FinalCheck.Core.Comparisons;

namespace FinalCheck.Core.Storage;

public sealed record BackupExportRequest(string Destination, int ThemeIndex,
    ExportConflictChoice Choice = ExportConflictChoice.Ask, string? ConflictSha256 = null)
{
    public const string Extension = ".fcbackup.zip";
    public static string SuggestedName => $"FinalCheck-Backup-{DateTime.Now:yyyyMMdd-HHmmss}{Extension}";
}

public sealed record BackupBlock(int Count, string Sha256);
public sealed record BackupManifest(int BackupSchemaVersion, int DatabaseSchemaVersion, DateTimeOffset CreatedAt,
    string ApplicationVersion, IReadOnlyDictionary<string, BackupBlock> Blocks);
public sealed record BackupPreview(string Path, string ManifestSha256, DataRootDescriptor Root,
    BackupManifest Manifest, int ThemeIndex);
public sealed record BackupCounts(int Added = 0, int AddedProjects = 0, int Merged = 0, int Skipped = 0,
    int Conflicts = 0, int Failed = 0);
public sealed record BackupFailure(string Stage, string Block, string Reason, string Restored, string NotRestored, bool CanRetry);
public sealed record BackupResult(BackupCounts Counts, BackupPreview? Preview = null, BackupFailure? Failure = null,
    IReadOnlyList<string>? ConflictDetails = null);

public interface IBusinessBackupService
{
    Task<ComparisonExportResult> ExportAsync(BackupExportRequest request, CancellationToken token = default);
    Task<BackupResult> InspectAsync(string path, CancellationToken token = default);
    Task<BackupResult> RestoreAsync(BackupPreview preview, CancellationToken token = default);
}

public interface IBusinessBackupPublisher
{
    Task<ComparisonExportResult> PublishAsync(BackupExportRequest request, IEnumerable<string> originals,
        Func<byte[]> render, CancellationToken token);
}
