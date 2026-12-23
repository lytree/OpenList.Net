using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Services;
using OpenList.Vfs;

namespace OpenList.Infrastructure.TaskRecovery;

/// <summary>Reconciles interrupted copy tasks using file checkpoints (x_task_items).</summary>
public sealed class CopyRecoveryHandler : ITaskRecoveryHandler
{
    private readonly MountService _mount;

    public CopyRecoveryHandler(MountService mount) => _mount = mount;

    public bool CanHandle(TaskType type) => type == TaskType.Copy;

    public Task<TaskRecoveryOutcome> ReconcileAsync(TaskRecoveryContext context, CancellationToken ct = default)
    {
        var p = TaskRecoveryJson.Deserialize<CopyMovePayload>(context.Payload);
        if (p is null)
            return Task.FromResult(TaskRecoveryOutcome.Unrecoverable(
                "copy task parameters are missing or invalid; please re-initiate the copy"));
        if (!Available(p.SourcePath) || !Available(p.DestinationDir))
            return Task.FromResult(TaskRecoveryOutcome.RetryLater(
                "storage for copy task is not mounted or temporarily unavailable"));
        try
        {
            return Task.FromResult(Evaluate(p, context.Items));
        }
        catch (Exception ex)
        {
            return Task.FromResult(TaskRecoveryOutcome.RetryLater(
                $"failed to verify copy destination: {ex.Message}"));
        }
    }

    private TaskRecoveryOutcome Evaluate(CopyMovePayload p, IReadOnlyList<TaskItem> items)
    {
        var root = _mount.Root;
        var ambiguous = new List<string>();
        var unrecoverable = new List<string>();
        var needsCopy = 0;
        var total = 0;
        var retryable = true;

        if (items.Count == 0)
        {
            foreach (var f in FileTaskExecutor.EnumerateSourceFiles(root, p))
            {
                total++;
                if (root.FileExists(f.Destination))
                    ambiguous.Add($"destination already exists without a recorded checkpoint: {f.Relative}");
                else
                    needsCopy++;
            }
            if (total == 0)
            {
                var src = new UPath(p.SourcePath);
                if (p.IsDirectory && root.DirectoryExists(src))
                    return TaskRecoveryOutcome.Retry(
                        (ctx, token) => FileTaskExecutor.CopyAsync(_mount, p, ctx, resume: true, forceOverwrite: false, token),
                        "restart reconciliation: recreating empty directory structure");
                unrecoverable.Add("source files are missing or empty: " + p.SourcePath);
            }
        }
        else
        {
            total = items.Count;
            foreach (var item in items)
            {
                var (src, dst) = FileTaskExecutor.MapPaths(p, item.RelativePath);
                var srcExists = root.FileExists(src);
                var dstExists = root.FileExists(dst);
                var srcSize = srcExists ? root.GetFileLength(src) : 0;
                var dstSize = dstExists ? root.GetFileLength(dst) : 0;

                if (item.Stage == FileTaskExecutor.Stages.Completed)
                {
                    if (dstExists && dstSize == item.DestinationSize)
                    {
                        if (!srcExists || srcSize == item.SourceSize) continue;
                        ambiguous.Add($"source file changed after interruption: {item.RelativePath}");
                        retryable = false;
                        continue;
                    }
                    if (!dstExists)
                    {
                        if (srcExists && srcSize == item.SourceSize)
                        {
                            needsCopy++;
                            continue;
                        }
                        if (srcExists)
                        {
                            ambiguous.Add($"source file changed after interruption: {item.RelativePath}");
                            retryable = false;
                        }
                        else
                        {
                            unrecoverable.Add($"source and destination are both missing: {item.RelativePath}");
                        }
                        continue;
                    }
                    ambiguous.Add($"destination was modified after interruption: {item.RelativePath}");
                    if (!srcExists || srcSize != item.SourceSize) retryable = false;
                    continue;
                }

                if (!srcExists)
                {
                    unrecoverable.Add($"source file is missing: {item.RelativePath}");
                    continue;
                }
                if (srcSize != item.SourceSize)
                {
                    ambiguous.Add($"source file changed after interruption: {item.RelativePath}");
                    retryable = false;
                    continue;
                }
                if (item.Stage == FileTaskExecutor.Stages.Pending && dstExists)
                {
                    ambiguous.Add($"destination already exists before copy started: {item.RelativePath}");
                    continue;
                }
                needsCopy++;
            }

            // Source files left unrecorded (e.g. crash while still recording the initial
            // Pending rows of a large directory) must still be copied.
            var recorded = new HashSet<string>(items.Select(i => i.RelativePath), StringComparer.Ordinal);
            foreach (var f in FileTaskExecutor.EnumerateSourceFiles(root, p))
            {
                if (recorded.Contains(f.Relative)) continue;
                total++;
                if (root.FileExists(f.Destination))
                    ambiguous.Add($"destination already exists without a recorded checkpoint: {f.Relative}");
                else
                    needsCopy++;
            }
        }

        if (unrecoverable.Count > 0)
            return TaskRecoveryOutcome.Unrecoverable(
                "copy cannot resume: " + string.Join("; ", unrecoverable.Take(3))
                + "; please re-initiate the copy");
        if (ambiguous.Count > 0)
        {
            Func<ITaskContext, CancellationToken, Task>? retryWork = null;
            if (retryable)
                retryWork = (ctx, token) =>
                    FileTaskExecutor.CopyAsync(_mount, p, ctx, resume: true, forceOverwrite: true, token);
            return TaskRecoveryOutcome.NeedsConfirmation(
                "copy state needs confirmation: " + string.Join("; ", ambiguous.Take(3)), retryWork);
        }
        if (needsCopy > 0)
            return TaskRecoveryOutcome.Retry(
                (ctx, token) => FileTaskExecutor.CopyAsync(_mount, p, ctx, resume: true, forceOverwrite: false, token),
                $"restart reconciliation: resuming copy ({needsCopy}/{total} file(s) remaining)");
        return TaskRecoveryOutcome.Completed("copy destination verified after restart");
    }

    private bool Available(string path)
        => path == "/" || _mount.Root.TryResolve(new UPath(path), out _, out _);
}
