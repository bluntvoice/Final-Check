using System.Text.Json;
using FinalCheck.Core.Abstractions;
using FinalCheck.Core.Documents;
using FinalCheck.Core.Formatting;
using FinalCheck.Core.Management;
using FinalCheck.Data.Entities;

namespace FinalCheck.Data;

internal sealed class BusinessBackupValidation(BusinessBackupArchive data, IDocumentSnapshotSerializer snapshots,
    IComparisonResultSerializer comparisons, CancellationToken token)
{
    public Dictionary<object, List<object>> Dependents { get; } = [];
    public HashSet<string> Originals { get; } = new(StringComparer.OrdinalIgnoreCase);

    private IEnumerable<T> Rows<T>(BackupSet<T> set) where T : class
    {
        data.Block = set.Name;
        foreach (var row in set.Items.Values)
        {
            token.ThrowIfCancellationRequested();
            yield return row;
        }
    }

    private T Require<T>(object child, BackupSet<T> set, Guid? id) where T : class
    {
        if (!id.HasValue || !set.Items.TryGetValue(id.Value, out var parent))
            throw new InvalidDataException($"缺少关联记录 {set.Name} / {id}。");
        if (!Dependents.TryGetValue(parent, out var children)) Dependents[parent] = children = [];
        children.Add(child);
        return parent;
    }

    public void Validate()
    {
        data.Stage = "校验记录与引用";
        var hashes = new Dictionary<Guid, string>();
        foreach (var row in Rows(data.Snapshots))
        {
            var snapshot = snapshots.Deserialize(row.Payload);
            using var payload = JsonDocument.Parse(row.Payload);
            if (row.SnapshotSchemaVersion != payload.RootElement.GetProperty("snapshotSchemaVersion").GetInt32() ||
                snapshot.Metadata is null || snapshot.Paragraphs is null || snapshot.Tables is null ||
                snapshot.Revisions is null || snapshot.Comments is null || snapshot.Sections is null ||
                snapshot.Styles is null || snapshot.Numbering is null || snapshot.Defaults is null ||
                snapshot.Hyperlinks is null || snapshot.Protection is null || snapshot.HeaderFooters is null ||
                snapshot.ParseDiagnostics is null)
                throw new InvalidDataException("快照结构或版本不一致。");
            hashes.Add(row.Id, snapshot.Metadata.Sha256);
        }

        foreach (var row in Rows(data.TemplateVersions))
        {
            var template = Require(row, data.Templates, row.TemplateId);
            if (row.IsCurrent) Require(template, data.TemplateVersions, row.Id);
            Require(row, data.Snapshots, row.SnapshotId);
            if (hashes[row.SnapshotId] != row.Sha256 || !Path.IsPathFullyQualified(row.FilePath) ||
                !Enum.IsDefined((DocumentParseStatus)row.ParseStatus))
                throw new InvalidDataException("模板版本与源快照不一致。");
            Originals.Add(row.FilePath);
        }
        foreach (var row in Rows(data.Projects))
        {
            _ = ProjectStore.Map(row);
            if (row.FolderId.HasValue) Require(row, data.Folders, row.FolderId);
            if (row.NextVersionNumber < 1 || row.BoundTemplateId.HasValue != row.BoundTemplateVersionId.HasValue ||
                row.BoundTemplateId is { } template &&
                Require(row, data.TemplateVersions, row.BoundTemplateVersionId).TemplateId != template)
                throw new InvalidDataException("项目版本序号或模板绑定无效。");
            if (row.CurrentBaselineVersionId is { } id)
            {
                var baseline = Require(row, data.Versions, id);
                if (baseline.ProjectId != row.Id || baseline.Role != (int)ContractVersionRole.Own)
                    throw new InvalidDataException("项目的我方基准无效。");
            }
        }
        var rounds = new Dictionary<(Guid, int), Guid>();
        foreach (var row in Rows(data.Rounds))
        {
            Require(row, data.Projects, row.ProjectId);
            if (row.Number < 1 || !rounds.TryAdd((row.ProjectId, row.Number), row.Id))
                throw new InvalidDataException("谈判轮次无效或重复。");
        }
        foreach (var row in Rows(data.Versions))
        {
            var version = ContractVersionStore.Map(row);
            Originals.Add(version.Source.Path);
            Originals.Add(version.OriginalSourceMetadata.Path);
            Require(row, data.Rounds, rounds.GetValueOrDefault((row.ProjectId, row.RoundNumber)));
            Require(row, data.Snapshots, row.SnapshotId);
            if (data.Projects.Items[row.ProjectId].NextVersionNumber <= row.VersionNumber || hashes[row.SnapshotId] != row.Sha256)
                throw new InvalidDataException("合同版本序号或快照不一致。");
            if (row.DuplicateReference is { } duplicate)
            {
                var other = Require(row, data.Versions, duplicate);
                if (other.Id == row.Id || other.ProjectId != row.ProjectId || other.Sha256 != row.Sha256)
                    throw new InvalidDataException("重复版本引用不一致。");
            }
        }

        var changes = new Dictionary<Guid, HashSet<string>>();
        foreach (var row in Rows(data.Results))
        {
            var result = comparisons.Deserialize(row.Payload);
            if (result.ComparisonSchemaVersion != row.ComparisonSchemaVersion || result.Metadata.AlgorithmVersion != row.AlgorithmVersion ||
                result.Metadata.BaselineSnapshotId != row.BaselineSnapshotId || result.Metadata.CurrentSnapshotId != row.CurrentSnapshotId)
                throw new InvalidDataException("比对结果元数据不一致。");
            changes.Add(row.Id, result.Changes.Select(c => c.ChangeId).ToHashSet(StringComparer.Ordinal));
        }
        foreach (var row in Rows(data.Records))
        {
            var record = ComparisonRecordStore.Decode(row.Payload);
            var result = Require(row, data.Results, row.ResultId);
            Require(row, data.Snapshots, row.BaselineSnapshotId);
            Require(row, data.Snapshots, row.CurrentSnapshotId);
            if (record.RecordId != row.Id || record.ResultId != row.ResultId || record.BaselineSnapshotId != row.BaselineSnapshotId ||
                record.CurrentSnapshotId != row.CurrentSnapshotId || !changes[row.ResultId].SetEquals(record.ReviewStates.Keys) ||
                record.BaselineFile.Sha256 != hashes[row.BaselineSnapshotId] || record.CurrentFile.Sha256 != hashes[row.CurrentSnapshotId] ||
                result.BaselineSnapshotId != "sha256:" + record.BaselineFile.Sha256 || result.CurrentSnapshotId != "sha256:" + record.CurrentFile.Sha256)
                throw new InvalidDataException("比对记录、快照、结果或审阅项不一致。");
            Originals.Add(record.BaselineFile.Path);
            Originals.Add(record.CurrentFile.Path);
        }
        foreach (var row in Rows(data.Links))
        {
            var record = Require(row, data.Records, row.RecordId);
            var current = Require(row, data.Versions, row.CurrentVersionId);
            var valid = (ProjectBaselineType)row.BaselineType switch
            {
                ProjectBaselineType.Template => row.OwnBaselineVersionId is null && row.BaselineContractVersionId is null &&
                    Require(row, data.TemplateVersions, row.TemplateBaselineVersionId).SnapshotId == row.BaselineSourceSnapshotId,
                ProjectBaselineType.Own => row.TemplateBaselineVersionId is null && row.BaselineContractVersionId is null &&
                    ValidBaseline(Require(row, data.Versions, row.OwnBaselineVersionId), true),
                ProjectBaselineType.Version => row.TemplateBaselineVersionId is null && row.OwnBaselineVersionId is null &&
                    ValidBaseline(Require(row, data.Versions, row.BaselineContractVersionId), false),
                _ => false
            };
            bool ValidBaseline(StoredContractVersion v, bool own) => v.ProjectId == row.ProjectId &&
                (!own || v.Role == (int)ContractVersionRole.Own) && v.SnapshotId == row.BaselineSourceSnapshotId;
            if (!valid || row.TotalChanges != changes[record.ResultId].Count || current.ProjectId != row.ProjectId || current.SnapshotId != row.CurrentSourceSnapshotId ||
                hashes[row.BaselineSourceSnapshotId] != hashes[record.BaselineSnapshotId] ||
                hashes[row.CurrentSourceSnapshotId] != hashes[record.CurrentSnapshotId])
                throw new InvalidDataException("项目比对上下文与冻结快照不一致。");
        }
        foreach (var row in Rows(data.Operations))
        {
            var op = FormatRestoreStore.Decode(row);
            if (op.Status == FormatRestoreOperationStatus.Prepared)
                throw new InvalidDataException("请先在源设备完成待处理的格式恢复，再重新备份。");
            if (!Enum.IsDefined(op.Status) || !Enum.IsDefined(op.Kind) || op.ContractVersionId == Guid.Empty ||
                !Path.IsPathFullyQualified(op.WorkingCopy.OriginalPath) ||
                op.UndoesOperationId is { } parent && (parent == row.Id || Require(row, data.Operations, parent).ContractVersionId != row.ContractVersionId))
                throw new InvalidDataException("格式恢复历史或撤销引用无效。");
            // Older standalone operations predate project versions and have no version FK.
            if (data.Versions.Items.ContainsKey(row.ContractVersionId)) Require(row, data.Versions, row.ContractVersionId);
            Originals.Add(op.WorkingCopy.OriginalPath);
            MakeHistorical(row, op);
        }
    }

    public static void MakeHistorical(StoredFormatRestoreOperation row, FormatRestoreOperation op) =>
        row.Payload = JsonSerializer.SerializeToUtf8Bytes(op with
        {
            WorkingCopy = op.WorkingCopy with { WorkingPath = "" }, TemporaryPath = "", BackupPath = ""
        });
}
