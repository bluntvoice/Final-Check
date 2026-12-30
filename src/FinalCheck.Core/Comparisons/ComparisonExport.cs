namespace FinalCheck.Core.Comparisons;

public enum ComparisonExportScope { All, Filtered }
public enum ComparisonExportFormat { Excel, Markdown, Text }
public enum ExportConflictChoice { Ask, Overwrite, Rename, Cancel }
public enum ComparisonExportStatus { Completed, Conflict, Cancelled, Failed }

/// <summary>One original change identity, with the workspace's location and evidence labels.</summary>
public sealed record ComparisonExportRow(ComparisonChangeItem Change, string Type, string Location,
    string Formats, string Comments, string Revisions);

public sealed record ComparisonExportData(ComparisonRecord Record, ComparisonExportScope Scope,
    string Filters, string IgnoreRules, int TotalChanges, IReadOnlyList<ComparisonChangeGroup> Groups,
    IReadOnlyList<ComparisonExportRow> Rows, string Diagnostics);

public sealed record ComparisonExportRequest(ComparisonExportData Data, ComparisonExportFormat Format,
    string Destination, ExportConflictChoice Choice = ExportConflictChoice.Ask, string? ConflictSha256 = null);

public sealed record ComparisonExportResult(ComparisonExportStatus Status, string Message,
    string? Path = null, string? ConflictSha256 = null);

public interface IComparisonExportService
{
    string? SuggestDirectory(ComparisonFile current);
    string Describe(ComparisonExportData data, bool markdown);
    Task<ComparisonExportResult> ExportAsync(ComparisonExportRequest request, CancellationToken cancellationToken = default);
}

public static class ComparisonExportNames
{
    public static string Extension(ComparisonExportFormat format) => format switch
    {
        ComparisonExportFormat.Excel => ".xlsx",
        ComparisonExportFormat.Markdown => ".md",
        ComparisonExportFormat.Text => ".txt",
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };

    public static string FileName(string currentName, ComparisonExportFormat format) =>
        Path.GetFileNameWithoutExtension(currentName) +
        (format == ComparisonExportFormat.Excel ? "-修改清单" : "-修改说明") + Extension(format);
}
