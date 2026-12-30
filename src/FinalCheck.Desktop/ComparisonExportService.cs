using System.Text;
using FinalCheck.Core.Comparisons;
using FinalCheck.Data;
using FinalCheck.Documents;
using FinalCheck.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FinalCheck.Desktop;

public sealed class ComparisonExportService(IServiceScopeFactory scopes, ComparisonExportPublisher publisher) : IComparisonExportService
{
    public string? SuggestDirectory(ComparisonFile current) => publisher.SuggestDirectory(current);
    public string Describe(ComparisonExportData data, bool markdown) => ComparisonReport.Describe(data, markdown);

    public Task<ComparisonExportResult> ExportAsync(ComparisonExportRequest request, CancellationToken cancellationToken = default) =>
        Task.Run<ComparisonExportResult>(async () =>
        {
            ArgumentNullException.ThrowIfNull(request);
            if (request.Choice == ExportConflictChoice.Cancel) return new(ComparisonExportStatus.Cancelled, "已取消导出。");
            try
            {
                // Hold the scoped storage lease until publication so DataRoot cannot switch mid-export.
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<FinalCheckDbContext>();
                var sources = await db.ContractVersions.Select(v => v.FilePath).Union(db.TemplateVersions.Select(v => v.FilePath))
                    .ToListAsync(cancellationToken);
                return await publisher.PublishAsync(request, sources, () => request.Format == ComparisonExportFormat.Excel
                    ? ComparisonReport.Excel(request.Data)
                    : Encoding.UTF8.GetBytes(Describe(request.Data, request.Format == ComparisonExportFormat.Markdown)), cancellationToken);
            }
            catch (OperationCanceledException) { return new(ComparisonExportStatus.Cancelled, "已取消导出。"); }
            catch (Exception) { return new(ComparisonExportStatus.Failed, "无法生成或保存文件，请检查存储状态后重试。"); }
        });
}
