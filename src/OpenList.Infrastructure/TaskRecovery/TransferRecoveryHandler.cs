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

    public Task<TaskRecoveryOutcome> ReconcileAsync(TaskRecoveryContext context, CancellationToken ct = default)
    {
        var p = TaskRecoveryJson.Deserialize<OfflineTransferPayload>(context.Payload);
        if (p is null)
            return Task.FromResult(TaskRecoveryOutcome.Unrecoverable(
                "transfer task parameters are missing or invalid; please re-initiate the download"));

        if (p.Files.Count == 0)
        {
            if (!HasLocalFiles(p.WorkDir))
                return Task.FromResult(TaskRecoveryOutcome.Unrecoverable(
                    "temporary download files are gone; please re-initiate the download"));
            return Task.FromResult(TaskRecoveryOutcome.Retry(
                _support.BuildTransferResumeWork(p, forceOverwrite: false),
                "resuming transfer from remaining temp files"));
        }

        var root = _mount.Root;
        var items = new Dictionary<string, TaskItem>(StringComparer.Ordinal);
        foreach (var it in context.Items) items[it.RelativePath] = it;

        var ambiguous = new List<string>();
        var unrecoverable = new List<string>();
        var needsWork = 0;
        var total = 0;
        var retryable = true;

        foreach (var f in p.Files)
        {
            total++;
            var relative = f.Relative.Replace('\\', '/').Trim('/');
            var key = string.IsNullOrEmpty(relative) ? Path.GetFileName(f.Local) : relative;
            var dest = CombineVfsPath(p.DestPath, relative);
            items.TryGetValue(key, out var item);

            if (!root.TryResolve(new UPath(dest), out var mountedDest, out var fs))
                return Task.FromResult(TaskRecoveryOutcome.RetryLater(
                    $"destination storage for transfer is not mounted: {dest}"));

            var localExists = File.Exists(f.Local);
            long localSize = 0;
            if (localExists)
            {
                try { localSize = new FileInfo(f.Local).Length; }
                catch { localExists = false; }
            }
            var expected = localExists ? localSize : f.Size;
            var destExists = fs.FileExists(mountedDest);
            var destSize = destExists ? fs.GetFileLength(mountedDest) : 0;

            if (item is not null && item.Stage == ItemCompleted)
            {
                if (destExists && destSize == expected) continue;
                if (!localExists)
                {
                    unrecoverable.Add($"source and destination are both missing: {relative}");
                    continue;
                }
                ambiguous.Add($"destination was modified after interruption: {relative}");
                continue;
            }

            if (!localExists)
            {
                // Upload may have finished just before the crash without a Completed checkpoint.
                if (destExists && destSize == expected) continue;
                unrecoverable.Add($"temporary file is missing: {relative}");
                continue;
            }

            if (destExists)
            {
                ambiguous.Add(destSize == expected
                    ? $"destination already exists: {relative}"
                    : $"destination exists with a different size: {relative}");
                continue;
            }

            needsWork++;
        }

        if (ambiguous.Count > 0)
        {
            Func<ITaskContext, CancellationToken, Task>? retryWork = retryable
                ? _support.BuildTransferResumeWork(p, forceOverwrite: true)
                : null;
            return Task.FromResult(TaskRecoveryOutcome.NeedsConfirmation(
                "transfer state needs confirmation: " + string.Join("; ", ambiguous.Take(3)), retryWork));
        }
        if (unrecoverable.Count > 0)
        {
            return Task.FromResult(TaskRecoveryOutcome.Unrecoverable(
                "transfer cannot resume: " + string.Join("; ", unrecoverable.Take(3))
                + "; please re-initiate the download"));
        }
        if (needsWork > 0)
        {
            return Task.FromResult(TaskRecoveryOutcome.Retry(
                _support.BuildTransferResumeWork(p, forceOverwrite: false),
                $"restart reconciliation: resuming transfer ({needsWork}/{total} file(s) remaining)"));
        }
        return Task.FromResult(TaskRecoveryOutcome.Completed("transfer destination verified after restart"));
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
