using System.Security.Cryptography;
using FinalCheck.Core.Abstractions;
using FinalCheck.Core.Comparisons;
using FinalCheck.Core.Documents;
using FinalCheck.Core.Formatting;
using FinalCheck.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FinalCheck.Desktop;

public sealed class FormatRestoreWorkspaceService(IServiceScopeFactory scopes, IFormatRestorePlanner planner,
    IWorkingCopyComparisonService comparisons) : IFormatRestoreWorkspaceService
{
    // Populated before the UI starts. Only surface a diagnostic while its own journal is still pending.
    private readonly Dictionary<Guid, string> startupIssues = [];

    public async Task RecoverPendingAsync(Action<Guid, FormatRestoreResultStatus, string> reportIssue, CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<FinalCheckDbContext>();
        var pending = await db.FormatRestoreOperations.AsNoTracking().Where(x => x.Status == "Prepared")
            .Select(x => new { x.Id, x.ContractVersionId }).ToArrayAsync(cancellationToken);
        foreach (var group in pending.GroupBy(x => x.ContractVersionId))
        {
            // The managed session and version lock cover recovery. Uncertain journals remain Prepared;
            // opening that version blocks further writes rather than guessing or discarding evidence.
            var result = await scope.ServiceProvider.GetRequiredService<IFormatRestoreWorkingCopyService>().RecoverAsync(group.Key, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Status is FormatRestoreResultStatus.Completed or FormatRestoreResultStatus.NoChanges) continue;
            var code = result.Diagnostics.Count > 0 ? result.Diagnostics[0].Code : "RecoveryIncomplete";
            foreach (var journal in group) startupIssues[journal.Id] = code;
            reportIssue(group.Key, result.Status, code);
        }
    }
    public Task<FormatRestoreAnalysis> AnalyzeAsync(Guid comparisonRecordId, CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            await using var scope = scopes.CreateAsyncScope();
            return await AnalyzeCoreAsync(scope.ServiceProvider, comparisonRecordId, cancellationToken);
        }, cancellationToken);

    private async Task<FormatRestoreAnalysis> AnalyzeCoreAsync(IServiceProvider services, Guid comparisonRecordId, CancellationToken cancellationToken)
    {
            var outcome = await services.GetRequiredService<IComparisonRecordStore>().LoadAsync(comparisonRecordId, cancellationToken);
            if (outcome is null || outcome.IsPartial)
                return Block(FormatRestoreAnalysisStatus.Unavailable, "比对不存在或文档解析不完整，不能生成可靠恢复计划。");
            var db = services.GetRequiredService<FinalCheckDbContext>();
            var link = await db.ProjectComparisons.AsNoTracking().SingleOrDefaultAsync(x => x.RecordId == comparisonRecordId, cancellationToken);
            if (link is null)
                return Block(FormatRestoreAnalysisStatus.Unavailable, "此历史记录缺少合同版本关联，请从项目版本重新比对。");
            var version = await db.ContractVersions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == link.CurrentVersionId, cancellationToken);
            if (version is null || version.SnapshotId != link.CurrentSourceSnapshotId || version.Sha256 != outcome.Current.Metadata.Sha256)
                return Block(FormatRestoreAnalysisStatus.Unavailable, "合同版本与历史快照不一致，请重新打开项目检查。");
            var store = services.GetRequiredService<IFormatRestoreStore>();
            var pending = await db.FormatRestoreOperations.AsNoTracking()
                .Where(x => x.ContractVersionId == link.CurrentVersionId && x.Status == "Prepared")
                .Select(x => x.Id).ToArrayAsync(cancellationToken);
            if (pending.Length > 0)
            {
                var code = pending.Select(id => startupIssues.GetValueOrDefault(id)).FirstOrDefault(value => value is not null);
                var reason = code switch
                {
                    "MultiplePendingOperations" => "同一版本存在多条未完成的恢复记录。",
                    "InvalidJournalPaths" => "恢复记录中的文件路径与版本不符。",
                    "RecoveryValidationFailed" => "工作文件重解析结果与保存的快照不符。",
                    "ExternalModificationDuringRecovery" => "工作文件与提交前、后的哈希均不符。",
                    null => "存在未完成恢复操作，请正常关闭并重启核验。",
                    _ => "启动时无法核实文件或恢复记录，请检查文件占用、权限和存储状态。",
                };
                return Block(FormatRestoreAnalysisStatus.RecoveryRequired, reason +
                    " 已阻止写入，请保留工作文件、备份和历史以供人工核验。", link.CurrentVersionId);
            }
            var copy = await store.LoadWorkingCopyAsync(link.CurrentVersionId, cancellationToken);
            if (copy is not null)
            {
                var expected = Path.Combine(services.GetRequiredService<IAppDataPathProvider>().GetAppDataDirectory(),
                    "WorkingCopies", link.CurrentVersionId.ToString("N"), "restored.docx");
                if (!Path.GetFullPath(copy.WorkingPath).Equals(Path.GetFullPath(expected), PathComparison))
                    return Block(FormatRestoreAnalysisStatus.RecoveryRequired, "工作文件位置与版本身份不一致，请核验存储状态。", link.CurrentVersionId);
                if (copy.Snapshot.ParseStatus != DocumentParseStatus.Complete)
                    return Block(FormatRestoreAnalysisStatus.Unavailable, "工作文件解析不完整，不能生成可靠恢复计划。", link.CurrentVersionId);
            }
            var source = copy?.WorkingPath ?? version.FilePath;
            var expectedHash = copy?.Sha256 ?? outcome.Current.Metadata.Sha256;
            var observed = await ReadHashAsync(source, cancellationToken);
            if (copy is null && observed != expectedHash)
                return Block(FormatRestoreAnalysisStatus.SourceChanged, "原始修订文件缺失或已变化，请重新比对当前文件。", version.Id);
            if (observed is null || copy is not null && copy.OriginalSha256 != version.Sha256)
                return Block(FormatRestoreAnalysisStatus.Unavailable, "工作文件缺失、路径不安全或原件身份不符，请检查文件和存储位置。", version.Id, copy);
            var root = db.ManagedPaths.Descriptor;
            var confirmation = copy is null ? null : new WorkingCopyConfirmation(version.Id, root.RootId, root.Generation,
                copy.LastOperationId, observed, version.FilePath, version.Sha256);
            if (observed != expectedHash)
                return new(FormatRestoreAnalysisStatus.WorkingCopyChanged, version.Id, outcome, null, copy,
                    "格式恢复版的 SHA-256 已变化，可能在 Word/WPS 中编辑过。请关闭编辑器后选择保留或重新生成，旧撤销将失效。")
                {
                    SourcePath = source, DataRootId = root.RootId, StorageGeneration = root.Generation, Confirmation = confirmation,
                };
            // Keep the saved comparison unchanged. A working copy needs fresh mappings against the same historical baseline.
            var current = copy?.Snapshot ?? outcome.Current;
            var comparison = copy is null ? outcome.Result : comparisons.Compare(outcome.Baseline, current, cancellationToken);
            var plan = planner.Generate(outcome.Baseline, current, comparison, cancellationToken: cancellationToken);
            var last = copy is null ? null : await store.LoadLastOperationAsync(link.CurrentVersionId, cancellationToken);
            var canUndo = copy is not null && last?.CanUndoFor(copy) == true;
            var restored = canUndo && last?.Plan is not null && last.Plan.BaselineSnapshotIdentity == plan.BaselineSnapshotIdentity
                ? last.Plan.RestoreItems.Where(item => item.Eligibility == FormatRestoreEligibility.Eligible &&
                    (last.Scope.Kind != FormatRestoreScopeKind.SelectedItems || last.Scope.SelectedItemIds?.Contains(item.RestoreItemId) == true) &&
                    last.Mutations.Any(mutation => mutation.NodeId == item.CurrentNodeId &&
                    mutation.PropertyKind == PropertyKind(item))).ToArray() : [];
            return new FormatRestoreAnalysis(FormatRestoreAnalysisStatus.Ready, link.CurrentVersionId,
                outcome with { Current = current, Result = comparison }, plan, copy, "计划已生成；分析没有写入 DOCX 或恢复历史。")
            {
                SourcePath = source, DataRootId = root.RootId,
                StorageGeneration = root.Generation, LastRestoredItems = restored, Confirmation = confirmation, CanUndo = canUndo,
                SuggestedExportPath = copy is null ? "" : SuggestedExportPath(version.FilePath),
            };
    }

    public Task<FormatRestoreExecutionOutcome> ExecuteAsync(Guid comparisonRecordId, FormatRestoreExecutionRequest request,
        IProgress<FormatRestoreProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Scope);
        // Freeze mutable collection input before background execution. No caller-supplied Plan is trusted.
        var requestedScope = request.Scope with { SelectedItemIds = request.Scope.SelectedItemIds?.ToArray() };
        return Task.Run(async () =>
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            FormatRestoreAnalysis fresh;
            try { fresh = await AnalyzeCoreAsync(services, comparisonRecordId, cancellationToken); }
            catch (OperationCanceledException)
            { return new(new(FormatRestoreResultStatus.Cancelled, null, null, []), null, "已取消，尚未开始恢复写入。"); }
            if (fresh.Status != FormatRestoreAnalysisStatus.Ready || fresh.Plan is null)
            {
                var status = fresh.Status switch
                {
                    FormatRestoreAnalysisStatus.RecoveryRequired => FormatRestoreResultStatus.RecoveryNeedsReview,
                    FormatRestoreAnalysisStatus.WorkingCopyChanged => FormatRestoreResultStatus.WorkingCopyExternallyModified,
                    _ => FormatRestoreResultStatus.Failed,
                };
                return new(new(status, fresh.WorkingCopy, null, []), fresh, fresh.Message);
            }
            if (fresh.ContractVersionId != request.ContractVersionId || fresh.Plan.PlanId != request.PlanId ||
                fresh.Plan.SourceSha256 != request.SourceSha256 || fresh.DataRootId != request.DataRootId ||
                fresh.StorageGeneration != request.StorageGeneration)
                return Rejected(fresh, "RestoreConfirmationExpired", "恢复计划或数据位置已变化，请重新核对清单并确认。");
            var selected = SelectItems(fresh.Plan, requestedScope);
            if (selected is null || selected.Length == 0)
                return Rejected(fresh, "InvalidRestoreSelection", "选择包含未知/不安全项目或没有可恢复项目，请重新选择。");
            // One managed storage session remains alive across all checks, rendering, publication and refresh.
            // The engine's version operation.lock rechecks working metadata/hash under its cross-process lock.
            var db = services.GetRequiredService<FinalCheckDbContext>();
            string originalPath;
            try { originalPath = (await db.ContractVersions.AsNoTracking().SingleAsync(x => x.Id == request.ContractVersionId, cancellationToken)).FilePath; }
            catch (OperationCanceledException)
            { return new(new(FormatRestoreResultStatus.Cancelled, fresh.WorkingCopy, null, []), fresh, "已取消，尚未开始恢复写入。"); }
            var result = await services.GetRequiredService<IFormatRestoreWorkingCopyService>().ExecuteAsync(request.ContractVersionId,
                originalPath, fresh.Plan, new(FormatRestoreScopeKind.SelectedItems, SelectedItemIds: selected), progress, cancellationToken);
            var message = result.Status switch
            {
                FormatRestoreResultStatus.Completed => $"格式恢复版已更新，实际写入 {result.Operation?.Mutations.Count ?? 0} 处；原始文件与比对历史保留。",
                FormatRestoreResultStatus.NoChanges => "本次没有实际写入；未处理或跳过项目仍保留，请核对恢复提示。",
                FormatRestoreResultStatus.Cancelled => "已取消，未完成的恢复不标记成功。请核对当前格式恢复版。",
                FormatRestoreResultStatus.WorkingCopyExternallyModified => "格式恢复版被外部修改，已停止覆盖。请先核对外部变化。",
                FormatRestoreResultStatus.RecoveryNeedsReview => "恢复结果需要核验，请正常关闭重启；工作文件、备份与历史仍保留。",
                _ => "格式恢复未确认成功，请检查恢复提示与当前文件后重试。",
            };
            return await RefreshAsync(services, comparisonRecordId, result, message);
        });
    }

    private async Task<FormatRestoreExecutionOutcome> RefreshAsync(IServiceProvider services, Guid recordId,
        FormatRestoreResult result, string message)
    {
        FormatRestoreAnalysis? after = null;
        try { after = await AnalyzeCoreAsync(services, recordId, CancellationToken.None); }
        catch (Exception) { /* A committed result remains committed when a read-only refresh fails. */ }
        if (after is null) message += " 预览刷新失败，请重新分析核验。";
        else if (after.Status != FormatRestoreAnalysisStatus.Ready) message += " " + after.Message;
        return new(result, after, message);
    }

    public Task<FormatRestoreExecutionOutcome> ApplyWorkingCopyAsync(Guid comparisonRecordId, WorkingCopyConfirmation confirmation,
        FormatRestoreOperationKind action, CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        ArgumentNullException.ThrowIfNull(confirmation);
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        FormatRestoreAnalysis fresh;
        try { fresh = await AnalyzeCoreAsync(services, comparisonRecordId, cancellationToken); }
        catch (OperationCanceledException)
        { return new(new(FormatRestoreResultStatus.Cancelled, null, null, []), null, "已取消，请重新分析。"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return new(new(FormatRestoreResultStatus.Failed, null, null, []), null, "无法读取工作文件，请检查占用和权限后重新分析。"); }
        if (fresh.Status == FormatRestoreAnalysisStatus.RecoveryRequired)
            return new(new(FormatRestoreResultStatus.RecoveryNeedsReview, null, null, []), fresh, fresh.Message);
        if (fresh.Status == FormatRestoreAnalysisStatus.WorkingCopyChanged && action == FormatRestoreOperationKind.Undo)
            return new(new(FormatRestoreResultStatus.WorkingCopyExternallyModified, fresh.WorkingCopy, null, []), fresh,
                "已阻止撤销。" + fresh.Message);
        if (fresh.Confirmation != confirmation)
            return Rejected(fresh, "RestoreConfirmationExpired", "工作文件、操作记录或数据位置已变化，请重新确认。" + fresh.Message);

        var engine = services.GetRequiredService<IFormatRestoreWorkingCopyService>();
        var id = confirmation.ContractVersionId;
        FormatRestoreResult result;
        string success;
        switch (action)
        {
            case FormatRestoreOperationKind.Undo when fresh.CanUndo:
                result = await engine.UndoLastAsync(id, confirmation, cancellationToken);
                success = "已撤销最近一次格式恢复，保留文字、修订、批注和原始比对。";
                break;
            case FormatRestoreOperationKind.PreserveExternalChanges when fresh.Status == FormatRestoreAnalysisStatus.WorkingCopyChanged:
                result = await engine.PreserveExternalChangesAsync(id, fresh.Comparison!.Baseline, confirmation, cancellationToken);
                success = "已保留外部修改，并追加新的快照和比对结果。";
                break;
            case FormatRestoreOperationKind.Regenerate when fresh.Status == FormatRestoreAnalysisStatus.WorkingCopyChanged:
                result = await engine.RegenerateAsync(id, confirmation, cancellationToken);
                success = "已从原始修订版重新生成，旧工作文件已内部备份。";
                break;
            default:
                return Rejected(fresh, "InvalidWorkingCopyAction", "没有可撤销的恢复或待处理的外部修改，请重新分析。");
        }
        var message = result.Status switch
        {
            FormatRestoreResultStatus.Completed => success,
            FormatRestoreResultStatus.Cancelled => "操作已取消。",
            FormatRestoreResultStatus.WorkingCopyExternallyModified => "文件再次变化，已停止操作。请重新核对。",
            FormatRestoreResultStatus.RecoveryNeedsReview => "存在待核验记录，请重启核验。",
            _ when result.Diagnostics.Any(d => d.Code == "OriginalIdentityMismatch") => "原始修订版哈希或解析状态不符，请找回原件后再试。",
            _ when action == FormatRestoreOperationKind.Regenerate => "无法重新生成，请检查原件、文件占用和写入权限。",
            _ => "操作未完成，请关闭编辑器，检查 DOCX 完整性、权限和恢复记录后重新分析。",
        };
        return await RefreshAsync(services, comparisonRecordId, result, message);
    });

    public Task<DocxExportResult> ExportAsync(Guid comparisonRecordId, DocxExportRequest request,
        CancellationToken cancellationToken = default) => Task.Run<DocxExportResult>(async () =>
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Choice == DocxConflictChoice.Cancel) return new(DocxExportStatus.Cancelled, "已取消导出。");
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var fresh = await AnalyzeCoreAsync(services, comparisonRecordId, cancellationToken);
            if (fresh.Status != FormatRestoreAnalysisStatus.Ready || fresh.Confirmation is null || fresh.Confirmation != request.Confirmation)
                return new(DocxExportStatus.SourceChanged, "导出已停止，请重新分析。" + fresh.Message);
            var db = services.GetRequiredService<FinalCheckDbContext>();
            var originals = await db.ContractVersions.Select(x => x.FilePath).Union(db.TemplateVersions.Select(x => x.FilePath))
                .ToListAsync(cancellationToken);
            originals.Add(fresh.Comparison!.Record.CurrentFile.Path);
            originals.Add(fresh.Comparison.Record.BaselineFile.Path);
            return await services.GetRequiredService<IFormatRestoreWorkingCopyService>().ExportAsync(request, originals, cancellationToken);
        }
        catch (OperationCanceledException) { return new(DocxExportStatus.Cancelled, "已取消导出。"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { return new(DocxExportStatus.Failed, "导出未完成，请检查文件占用、权限和存储状态。"); }
    });

    private static FormatRestoreExecutionOutcome Rejected(FormatRestoreAnalysis analysis, string code, string message) =>
        new(new(FormatRestoreResultStatus.Failed, analysis.WorkingCopy, null, [new(code, null, message)]), analysis, message);

    private static string[]? SelectItems(FormatRestorePlan plan, FormatRestoreScope scope)
    {
        IEnumerable<FormatRestoreItem> selected;
        switch (scope.Kind)
        {
            case FormatRestoreScopeKind.All when scope.Category is null && scope.SelectedItemIds is null:
                selected = plan.RestoreItems.Where(item => item.Eligibility == FormatRestoreEligibility.Eligible); break;
            case FormatRestoreScopeKind.Category when scope.Category is { } category && Enum.IsDefined(category) && scope.SelectedItemIds is null:
                selected = plan.RestoreItems.Where(item => item.Eligibility == FormatRestoreEligibility.Eligible &&
                    (item.Category == category || category == FormatRestoreCategory.Table && item.Category == FormatRestoreCategory.Cell)); break;
            case FormatRestoreScopeKind.SelectedItems when scope.Category is null && scope.SelectedItemIds is { Count: > 0 } ids:
                var known = plan.RestoreItems.ToDictionary(item => item.RestoreItemId, StringComparer.Ordinal);
                if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Count ||
                    ids.Any(id => !known.TryGetValue(id, out var item) || item.Eligibility != FormatRestoreEligibility.Eligible)) return null;
                selected = ids.Select(id => known[id]); break;
            default: return null;
        }
        return selected.Select(item => item.RestoreItemId).ToArray();
    }

    private static string PropertyKind(FormatRestoreItem item) => item.Category switch
    {
        FormatRestoreCategory.Character => "rPr", FormatRestoreCategory.Paragraph => "pPr",
        FormatRestoreCategory.Cell => "tcPr", _ => item.NodeType == DocumentNodeKind.Row ? "trPr" : "tblPr",
    };

    private static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static FormatRestoreAnalysis Block(FormatRestoreAnalysisStatus status, string message, Guid? version = null, RestoredWorkingCopy? copy = null) =>
        new(status, version, null, null, copy, message);
    private static string SuggestedExportPath(string original)
    {
        var stem = Path.GetFileNameWithoutExtension(original);
        if (string.IsNullOrWhiteSpace(stem) || stem.Any(char.IsControl) ||
            System.Text.Encoding.UTF8.GetByteCount(stem) > 220) stem = "合同";
        return Path.Combine(Path.GetDirectoryName(original)!, stem + "-格式恢复版.docx");
    }

    private static async Task<string?> ReadHashAsync(string path, CancellationToken token)
    {
        if (!File.Exists(path)) return null;
        // No write handles, directory creation, recovery or source reparsing during analysis.
        for (var cursor = Path.GetFullPath(path); cursor is not null; cursor = Path.GetDirectoryName(cursor))
            if ((File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0) return null;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token));
    }
}
