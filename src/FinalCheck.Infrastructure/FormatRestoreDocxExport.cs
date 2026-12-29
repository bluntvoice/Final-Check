using FinalCheck.Core.Formatting;

namespace FinalCheck.Infrastructure;

public sealed partial class FormatRestoreWorkingCopyService
{
    private static readonly DocxExportResult Changed = new(DocxExportStatus.SourceChanged,
        "工作文件或恢复记录已变化，请重新分析并核对外部修改。");

    public async Task<DocxExportResult> ExportAsync(DocxExportRequest request, IReadOnlyCollection<string> protectedPaths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(protectedPaths);
        if (request.Choice == DocxConflictChoice.Cancel) return new(DocxExportStatus.Cancelled, "已取消导出。");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var expected = request.Confirmation;
            var id = expected.ContractVersionId;
            await using var exclusive = AcquireVersionLock(id, out var directory);
            if ((await store.LoadPendingAsync(id, cancellationToken)).Count != 0) return Changed;
            var copy = await store.LoadWorkingCopyAsync(id, cancellationToken);
            if (copy is null || !MatchesConfirmation(copy, expected) || copy.Sha256 != expected.ObservedSha256) return Changed;
            ValidateMetadataPath(copy, directory);
            if (await HashAsync(copy.WorkingPath, cancellationToken) != copy.Sha256) return Changed;

            var root = Path.TrimEndingDirectorySeparator(paths.GetAppDataDirectory()) + Path.DirectorySeparatorChar;
            var originals = protectedPaths.Append(copy.OriginalPath).Append(expected.OriginalPath)
                .Select(path => Path.GetFullPath(path).Normalize()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool Protected(string path) => path.Normalize().StartsWith(root.Normalize(), StringComparison.OrdinalIgnoreCase) ||
                originals.Contains(path.Normalize());

            if (!Enum.IsDefined(request.Choice) || !ValidDestination(request.Destination))
                return new(DocxExportStatus.Failed, "请选择已有本地文件夹，并填写有效的 DOCX 完整路径。");
            var target = Path.GetFullPath(request.Destination);
            if (Protected(target)) return new(DocxExportStatus.Failed, "不能覆盖原合同、模板或内部数据，请另选位置或文件名。");
            RejectLinks(target);
            var parent = Path.GetDirectoryName(target)!;
            if (!Directory.Exists(parent) || Directory.Exists(target))
                return new(DocxExportStatus.Failed, "导出目录不存在或目标是文件夹，请另选路径。");

            var overwrite = request.Choice == DocxConflictChoice.Overwrite;
            if (request.Choice == DocxConflictChoice.Rename)
            {
                var stem = Path.GetFileNameWithoutExtension(target);
                for (var n = 1; ; n++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    target = Path.Combine(parent, $"{stem} ({n}).docx");
                    if (!Protected(target) && !File.Exists(target) && !Directory.Exists(target)) break;
                }
                RejectLinks(target);
            }
            else if (File.Exists(target))
            {
                var hash = await HashAsync(target, cancellationToken);
                if (!overwrite || hash != request.ConflictSha256)
                    return new(DocxExportStatus.Conflict, overwrite ? "目标已变化，请重新确认覆盖。" : "目标文件已存在，请选择处理方式。",
                        target, hash);
            }
            else if (overwrite) return new(DocxExportStatus.Failed, "待覆盖文件已移走，请重新导出。");

            return await PublishExportAsync(copy, target, overwrite ? request.ConflictSha256 : null, cancellationToken);
        }
        catch (OperationCanceledException) { return new(DocxExportStatus.Cancelled, "已取消导出。"); }
        catch (UnauthorizedAccessException) { return new(DocxExportStatus.Failed, "没有写入权限，请选择可写的文件夹。"); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return new(DocxExportStatus.Failed, "未能导出，请关闭占用文件的程序，检查路径、权限和空间，避免符号链接或目录联接。");
        }
    }

    private static bool ValidDestination(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !path.EndsWith(".docx", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(path)) || path.Any(c => char.IsControl(c) || c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069')) return false;
        if (!OperatingSystem.IsWindows()) return true;
        // Exclude UNC/device namespaces, alternate streams and Win32 trailing-dot/space aliases.
        if (!char.IsAsciiLetter(path[0]) || path[1] != ':') return false;
        var invalid = Path.GetInvalidFileNameChars();
        foreach (var part in path[3..].Split(['\\', '/']))
        {
            if (part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(invalid) >= 0) return false;
            var name = part.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                name.Length == 4 && name[..3] is "COM" or "LPT" && "0123456789¹²³".Contains(name[3])) return false;
        }
        return true;
    }

    private static async Task<DocxExportResult> PublishExportAsync(RestoredWorkingCopy copy, string target,
        string? overwriteHash, CancellationToken token)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(target)!, $".finalcheck-{Guid.NewGuid():N}.tmp");
        var owned = false;
        try
        {
            await using var source = OpenRead(copy.WorkingPath);
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                owned = true;
                await source.CopyToAsync(output, token);
                output.Flush(true);
            }
            RejectLinks(temporary);
            RejectLinks(copy.WorkingPath);
            if (await HashAsync(temporary, token) != copy.Sha256 || await HashAsync(copy.WorkingPath, token) != copy.Sha256)
                return Changed;
            RejectLinks(target);
            if (overwriteHash is not null && await HashAsync(target, token) != overwriteHash)
                return new(DocxExportStatus.Failed, "目标在导出期间已变化，已停止覆盖。请重新导出。");
            token.ThrowIfCancellationRequested();
            // Same-directory rename. A concurrent creator wins unless this exact replacement was confirmed.
            File.Move(temporary, target, overwriteHash is not null);
            owned = false;
            return new(DocxExportStatus.Completed, "已导出独立格式恢复版。", target);
        }
        finally
        {
            if (owned) File.Delete(temporary);
        }
    }
}
