using System.Text.Json;
using FinalCheck.Core.Abstractions;
using FinalCheck.Core.Storage;
using FinalCheck.Core.Comparisons;
using FinalCheck.Core.Formatting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FinalCheck.Data;

public sealed class BusinessBackupService(IStorageMaintenanceCoordinator maintenance, IBusinessBackupPublisher publisher,
    IDocumentSnapshotSerializer snapshots, IComparisonResultSerializer comparisons) : IBusinessBackupService
{
    private FinalCheckDbContext Open(bool write)
    {
        var session = maintenance.OpenSession();
        try
        {
            var connection = new SqliteConnectionStringBuilder
            {
                DataSource = session.DatabasePath, Mode = write ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly,
                Pooling = false, ForeignKeys = true
            };
            return new(new DbContextOptionsBuilder<FinalCheckDbContext>().UseSqlite(connection.ToString()).Options, session);
        }
        catch { session.Dispose(); throw; }
    }

    private static async Task<SqliteTransaction> BeginAsync(FinalCheckDbContext db, bool write, CancellationToken token)
    {
        await db.Database.OpenConnectionAsync(token);
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        var transaction = connection.BeginTransaction(deferred: !write);
        try
        {
            await db.Database.UseTransactionAsync(transaction, token);
            return transaction;
        }
        catch { await transaction.DisposeAsync(); throw; }
    }

    public async Task<ComparisonExportResult> ExportAsync(BackupExportRequest request, CancellationToken token = default)
    {
        if (request.Choice == ExportConflictChoice.Cancel) return new(ComparisonExportStatus.Cancelled, "已取消导出。");
        var data = new BusinessBackupArchive(token) { Stage = "读取业务数据", Block = "SQLite" };
        try
        {
            await using var db = Open(false);
            var validation = new BusinessBackupValidation(data, snapshots, comparisons, token);
            await using (var transaction = await BeginAsync(db, false, token))
            {
                foreach (var set in data.Sets)
                {
                    data.Block = set.Name;
                    await set.ReadAsync(db, token);
                }
                data.Block = "原始文件引用";
                foreach (var deletion in await db.ProjectDeletionOperations.AsNoTracking().ToListAsync(token))
                    validation.Originals.UnionWith(ProjectLifecycleStore.Decode(deletion).OriginalPaths);
                foreach (var payload in await db.RestoredWorkingCopies.Select(x => x.Payload).ToListAsync(token))
                    validation.Originals.Add(JsonSerializer.Deserialize<RestoredWorkingCopy>(payload)!.OriginalPath);
                await transaction.CommitAsync(token);
            }
            validation.Validate();
            return await publisher.PublishAsync(request, validation.Originals, () => data.Write(request.ThemeIndex), token);
        }
        catch (OperationCanceledException) { return new(ComparisonExportStatus.Cancelled, "已取消导出。"); }
        catch (Exception ex) { return new(ComparisonExportStatus.Failed, $"{data.Stage}（{data.Block}）失败，{Reason(ex)}"); }
    }

    public Task<BackupResult> InspectAsync(string path, CancellationToken token = default) => ProcessAsync(path, null, token);
    public Task<BackupResult> RestoreAsync(BackupPreview preview, CancellationToken token = default) => ProcessAsync(preview.Path, preview, token);

    private async Task<BackupResult> ProcessAsync(string path, BackupPreview? confirmed, CancellationToken token)
    {
        var data = new BusinessBackupArchive(token);
        var write = confirmed is not null;
        try
        {
            token.ThrowIfCancellationRequested();
            using var stream = File.OpenRead(path);
            var (manifest, digest, theme) = data.Read(stream);
            if (confirmed is not null && digest != confirmed.ManifestSha256)
            {
                data.Block = "manifest.json";
                throw new InvalidDataException("备份已改变，请重新检查。");
            }
            var validation = new BusinessBackupValidation(data, snapshots, comparisons, token);
            validation.Validate();
            data.Stage = "打开本地数据";
            data.Block = "SQLite";
            await using var db = Open(write);
            var preview = new BackupPreview(path, digest, db.ManagedPaths.Descriptor, manifest, theme);
            if (confirmed is not null && confirmed.Root != preview.Root)
                throw new InvalidDataException("当前数据位置已改变，请重新检查。");

            await using var transaction = await BeginAsync(db, write, token);
            var merge = new BusinessBackupMerge(data, validation.Dependents, token);
            var result = await merge.PlanAsync(db, preview);
            if (write) await merge.ApplyAsync(db);
            data.Stage = "提交事务";
            data.Block = "SQLite";
            token.ThrowIfCancellationRequested();
            await transaction.CommitAsync(CancellationToken.None);
            return result;
        }
        catch (Exception ex)
        {
            return new(new(Failed: 1), Failure: new(data.Stage, data.Block, Reason(ex), "无，原有数据保留",
                "本次备份全部内容", ex is not NotSupportedException));
        }
    }

    private static string Reason(Exception ex) => ex switch
    {
        OperationCanceledException => "已取消操作。",
        JsonException => "JSON 结构、字段或数据类型无效。",
        DbUpdateException { InnerException: SqliteException sql } => "数据库写入失败，" + sql.Message,
        SqliteException => "数据库不可用或事务失败，" + ex.Message,
        UnauthorizedAccessException => "无权读取备份或访问数据目录。",
        InvalidDataException or NotSupportedException or IOException or ArgumentException => ex.Message,
        _ => $"数据结构异常或存储正在维护（{ex.GetType().Name}），请检查备份和存储状态。"
    };
}
