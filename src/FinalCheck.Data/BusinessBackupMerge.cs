using System.Text.Json;
using FinalCheck.Core.Comparisons;
using FinalCheck.Core.Storage;
using FinalCheck.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace FinalCheck.Data;

internal sealed class BusinessBackupMerge(BusinessBackupArchive data, Dictionary<object, List<object>> dependents,
    CancellationToken token)
{
    private readonly Dictionary<object, string> conflicts = [];
    private readonly HashSet<object> duplicates = [];
    private readonly Dictionary<StoredComparisonRecord, byte[]> reviews = [];

    public async Task<BackupResult> PlanAsync(FinalCheckDbContext db, BackupPreview preview)
    {
        data.Stage = "核对本地数据";
        foreach (var incoming in data.Sets)
        {
            data.Block = incoming.Name;
            if (incoming.Rows.Count == 0) continue;
            var byId = await incoming.ReadLocalAsync(db, token);
            var unique = new Dictionary<object, Guid>();
            foreach (var (localId, row) in byId)
                foreach (var key in UniqueKeys(row)) unique.Add(key, localId);

            var seen = new HashSet<object>();
            foreach (var row in incoming.Rows)
            {
                token.ThrowIfCancellationRequested();
                var id = incoming.Key(row);
                foreach (var key in UniqueKeys(row))
                {
                    if (!seen.Add(key)) throw new InvalidDataException("备份内存在重复的唯一键。");
                    if (unique.TryGetValue(key, out var other) && other != id)
                        conflicts[row] = "唯一键已被本地记录占用";
                }
                if (!byId.TryGetValue(id, out var old)) continue;
                if (old is StoredFormatRestoreOperation operation)
                    BusinessBackupValidation.MakeHistorical(operation, FormatRestoreStore.Decode(operation));
                if (Same(row, old)) duplicates.Add(row);
                else if (row is StoredComparisonRecord record && TryMerge(record, (StoredComparisonRecord)old)) continue;
                else conflicts[row] = "同一 ID 的内容不同";
            }
        }

        // Propagate through even cyclic relationships (project -> own baseline -> round -> project).
        var blocked = new Queue<object>(conflicts.Keys);
        var visited = conflicts.Keys.ToHashSet();
        while (blocked.TryDequeue(out var row))
        {
            token.ThrowIfCancellationRequested();
            if (!dependents.TryGetValue(row, out var children)) continue;
            foreach (var child in children)
            {
                if (!visited.Add(child)) continue;
                if (!duplicates.Contains(child)) conflicts[child] = "依赖的记录冲突";
                blocked.Enqueue(child);
            }
        }

        int added = 0, projects = 0, merged = 0;
        var details = new List<string>();
        foreach (var set in data.Sets)
        {
            foreach (var row in set.Rows)
            {
                if (conflicts.TryGetValue(row, out var reason)) details.Add($"{set.Name} / {set.Key(row)} · {reason}");
                else if (row is StoredComparisonRecord record && reviews.ContainsKey(record)) merged++;
                else if (!duplicates.Contains(row))
                {
                    added++;
                    if (row is StoredProject) projects++;
                }
            }
        }
        return new(new(added, projects, merged, duplicates.Count, conflicts.Count), preview, ConflictDetails: details);
    }

    private static IEnumerable<object> UniqueKeys(object row)
    {
        switch (row)
        {
            case StoredProjectFolder folder:
                yield return folder.Name;
                break;
            case StoredTemplateVersion template:
                yield return (template.TemplateId, template.Version);
                if (template.IsCurrent) yield return template.TemplateId;
                break;
            case StoredNegotiationRound round:
                yield return (round.ProjectId, round.Number);
                break;
            case StoredContractVersion version:
                yield return (version.ProjectId, version.VersionNumber);
                break;
        }
    }

    private static bool Same(object left, object right) =>
        JsonSerializer.SerializeToUtf8Bytes(left).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(right));

    private bool TryMerge(StoredComparisonRecord incoming, StoredComparisonRecord local)
    {
        var source = ComparisonRecordStore.Decode(incoming.Payload);
        var current = ComparisonRecordStore.Decode(local.Payload);
        if (incoming.CreatedAtUtc != local.CreatedAtUtc || incoming.ResultId != local.ResultId ||
            incoming.BaselineSnapshotId != local.BaselineSnapshotId || incoming.CurrentSnapshotId != local.CurrentSnapshotId ||
            !Same(source with { ReviewStates = current.ReviewStates }, current) ||
            source.ReviewStates.Count != current.ReviewStates.Count) return false;

        var states = new Dictionary<string, ComparisonReviewState>(current.ReviewStates, StringComparer.Ordinal);
        var changed = false;
        foreach (var (id, value) in source.ReviewStates)
        {
            if (!states.TryGetValue(id, out var previous)) return false;
            if (value == ComparisonReviewState.Unresolved || value == previous) continue;
            if (previous != ComparisonReviewState.Unresolved) return false;
            states[id] = value;
            changed = true;
        }
        if (changed) reviews.Add(incoming, JsonSerializer.SerializeToUtf8Bytes(current with { ReviewStates = states }));
        else duplicates.Add(incoming);
        return true;
    }

    public async Task ApplyAsync(FinalCheckDbContext db)
    {
        data.Stage = "写入业务数据";
        foreach (var set in data.Sets)
        {
            data.Block = set.Name;
            foreach (var row in set.Rows)
            {
                token.ThrowIfCancellationRequested();
                if (conflicts.ContainsKey(row) || duplicates.Contains(row)) continue;
                if (row is StoredComparisonRecord record && reviews.TryGetValue(record, out var payload))
                {
                    // The merged bytes may equal the incoming payload, but differ from the row in SQLite.
                    record.Payload = payload;
                    db.Attach(record).Property(x => x.Payload).IsModified = true;
                }
                else
                {
                    if (row is StoredFormatRestoreOperation operation)
                    {
                        var op = FormatRestoreStore.Decode(operation);
                        var path = Path.Combine(db.ManagedPaths.WorkingCopyPath, operation.ContractVersionId.ToString("N"), "restored.docx");
                        operation.Payload = JsonSerializer.SerializeToUtf8Bytes(op with { WorkingCopy = op.WorkingCopy with { WorkingPath = path } });
                    }
                    db.Add(row);
                }
            }
            await db.SaveChangesAsync(token);
            db.ChangeTracker.Clear();
        }
    }
}
