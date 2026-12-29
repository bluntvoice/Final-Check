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
    public IReadOnlyList<FormatRestoreItem> LastRestoredItems { get; init; } = [];
}

public sealed record FormatRestoreExecutionRequest(Guid ContractVersionId, string PlanId, string SourceSha256,
    Guid DataRootId, long StorageGeneration, FormatRestoreScope Scope);

public sealed record FormatRestoreExecutionOutcome(FormatRestoreResult Result, FormatRestoreAnalysis? Analysis, string Message);

/// <summary>Composition of saved identities, read-only analysis and explicitly confirmed execution.</summary>
public interface IFormatRestoreWorkspaceService
{
    Task<FormatRestoreAnalysis> AnalyzeAsync(Guid comparisonRecordId, CancellationToken cancellationToken = default);
    Task<FormatRestoreExecutionOutcome> ExecuteAsync(Guid comparisonRecordId, FormatRestoreExecutionRequest request,
        IProgress<FormatRestoreProgress>? progress = null, CancellationToken cancellationToken = default);
}
