using FinalCheck.Core.Comparisons;

namespace FinalCheck.Core.Formatting;

public enum FormatRestoreAnalysisStatus { Ready, Unavailable, SourceChanged, WorkingCopyChanged, RecoveryRequired }

public sealed record FormatRestoreAnalysis(
    FormatRestoreAnalysisStatus Status, Guid? ContractVersionId, ComparisonWorkflowResult? Comparison,
    FormatRestorePlan? Plan, RestoredWorkingCopy? WorkingCopy, string Message)
{
    public string SourcePath { get; init; } = "";
    public Guid DataRootId { get; init; }
    public long StorageGeneration { get; init; }
    public WorkingCopyConfirmation? Confirmation { get; init; }
    public bool CanUndo { get; init; }
    public string SuggestedExportPath { get; init; } = "";
    public IReadOnlyList<FormatRestoreItem> LastRestoredItems { get; init; } = [];
}

// ObservedSha256 identifies the bytes the user saw, including unaccepted external edits.
public sealed record WorkingCopyConfirmation(Guid ContractVersionId, Guid DataRootId, long StorageGeneration,
    Guid LastOperationId, string ObservedSha256, string OriginalPath, string OriginalSha256);

public enum DocxConflictChoice { Ask, Overwrite, Rename, Cancel }
public enum DocxExportStatus { Completed, Conflict, Cancelled, Failed, SourceChanged }
public sealed record DocxExportRequest(WorkingCopyConfirmation Confirmation, string Destination,
    DocxConflictChoice Choice = DocxConflictChoice.Ask, string? ConflictSha256 = null);
public sealed record DocxExportResult(DocxExportStatus Status, string Message, string? Path = null, string? ConflictSha256 = null);

public sealed record FormatRestoreExecutionRequest(Guid ContractVersionId, string PlanId, string SourceSha256,
    Guid DataRootId, long StorageGeneration, FormatRestoreScope Scope);

public sealed record FormatRestoreExecutionOutcome(FormatRestoreResult Result, FormatRestoreAnalysis? Analysis, string Message);

/// <summary>Composition of saved identities, read-only analysis and explicitly confirmed execution.</summary>
public interface IFormatRestoreWorkspaceService
{
    Task<FormatRestoreAnalysis> AnalyzeAsync(Guid comparisonRecordId, CancellationToken cancellationToken = default);
    Task<FormatRestoreExecutionOutcome> ExecuteAsync(Guid comparisonRecordId, FormatRestoreExecutionRequest request,
        IProgress<FormatRestoreProgress>? progress = null, CancellationToken cancellationToken = default);
    Task<FormatRestoreExecutionOutcome> ApplyWorkingCopyAsync(Guid comparisonRecordId, WorkingCopyConfirmation confirmation,
        FormatRestoreOperationKind action, CancellationToken cancellationToken = default);
    Task<DocxExportResult> ExportAsync(Guid comparisonRecordId, DocxExportRequest request, CancellationToken cancellationToken = default);
}
