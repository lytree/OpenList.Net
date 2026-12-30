using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.OfflineDownload;
using OpenList.Infrastructure.Services;
using OpenList.Vfs;

namespace OpenList.Infrastructure.TaskRecovery;

/// <summary>
/// Reconciles interrupted offline download transfer-phase tasks.
/// Verifies local temp files and VFS destinations before resuming uploads.
/// </summary>
public sealed class TransferRecoveryHandler : ITaskRecoveryHandler
{
    private const string ItemCompleted = "Completed";

    private readonly MountService _mount;
    private readonly IOfflineDownloadRecoverySupport _support;

    public TransferRecoveryHandler(MountService mount, IOfflineDownloadRecoverySupport support)
    {
        _mount = mount;
        _support = support;
    }

    public bool CanHandle(TaskType type) => OfflineDownloadCatalog.IsTransferType(type);

    public async Task<TaskRecoveryOutcome> ReconcileAsync(TaskRecoveryContext context, CancellationToken ct = default)
    {
        var p = TaskRecoveryJson.Deserialize<OfflineTransferPayload>(context.Payload);
        if (p is null)
            return TaskRecoveryOutcome.Unrecoverable(
                "transfer task parameters are missing or invalid; please re-initiate the download");

        if (!await _support.IsMediaDestinationValidAsync(context.TaskId, p.DestPath, p.MediaTarget,
            p.Files.Select(f => f.Relative), ct))
            return TaskRecoveryOutcome.NeedsConfirmation("root_conflict: media transfer destination changed");

        if (p.Files.Count == 0)
        {
            if (!HasLocalFiles(p.WorkDir))
                return TaskRecoveryOutcome.Unrecoverable(
                    "temporary download files are gone; please re-initiate the download");
            return TaskRecoveryOutcome.Retry(
                _support.BuildTransferResumeWork(p, forceOverwrite: false),
                "resuming transfer from remaining temp files");
        }

        var root = _mount.Root;
        var items = new Dictionary<string, TaskItem>(StringComparer.Ordinal);
        foreach (var it in context.Items) items[it.RelativePath] = it;

        var ambiguous = new List<string>();
        var unrecoverable = new List<string>();
        var needsWork = 0;
        var total = 0;
        var remaining = new List<TransferFileEntry>();

        foreach (var f in p.Files)
        {
            total++;
            var relative = f.Relative.Replace('\\', '/').Trim('/');
            var key = string.IsNullOrEmpty(relative) ? Path.GetFileName(f.Local) : relative;
            var dest = CombineVfsPath(p.DestPath, relative);
            items.TryGetValue(key, out var item);

            var target = new UPath(dest);
            if (!root.TryResolve(target, out _, out _))
                return TaskRecoveryOutcome.RetryLater(
                    $"destination storage for transfer is not mounted: {dest}");

            var localExists = File.Exists(f.Local);
            long localSize = 0;
            if (localExists)
            {
                try { localSize = new FileInfo(f.Local).Length; }
                catch { localExists = false; }
            }
            var destExists = root.FileExists(target);
            var expected = f.Size;
            var matches = destExists && root.GetFileLength(target) == expected;
            if (matches && item?.Stage == ItemCompleted) continue;
            if (!localExists || localSize != expected)
            {
                unrecoverable.Add($"temporary file missing or changed: {relative}");
                continue;
            }

            remaining.Add(f);
            if (destExists)
            {
                ambiguous.Add(matches ? $"destination already exists: {relative}"
                    : $"destination exists with a different size: {relative}");
                continue;
            }
            needsWork++;
        }

        if (unrecoverable.Count > 0)
            return TaskRecoveryOutcome.Unrecoverable(
                "transfer cannot resume: " + string.Join("; ", unrecoverable.Take(3)));
        // 只裁剪本次反序列化的副本，持久化清单仍保留全部文件供下一轮核对。
        p.Files = remaining;
        if (ambiguous.Count > 0)
            return TaskRecoveryOutcome.NeedsConfirmation(
                "transfer state needs confirmation: " + string.Join("; ", ambiguous.Take(3)),
                _support.BuildTransferResumeWork(p, forceOverwrite: true));
        if (needsWork > 0)
        {
            return TaskRecoveryOutcome.Retry(
                _support.BuildTransferResumeWork(p, forceOverwrite: false),
                $"restart reconciliation: resuming transfer ({needsWork}/{total} file(s) remaining)");
        }
        return TaskRecoveryOutcome.Completed("transfer destination verified after restart");
    }

    private static string CombineVfsPath(string destPath, string relative)
    {
        var rel = relative.Replace('\\', '/').Trim('/');
        var dest = destPath.TrimEnd('/');
        return string.IsNullOrEmpty(rel) ? dest : dest + "/" + rel;
    }

    private static bool HasLocalFiles(string workDir)
    {
        if (string.IsNullOrEmpty(workDir) || !Directory.Exists(workDir)) return false;
        foreach (var file in Directory.EnumerateFiles(workDir, "*", SearchOption.AllDirectories))
        {
            if (!file.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
