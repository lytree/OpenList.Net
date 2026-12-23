using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Services;
using OpenList.Vfs;

namespace OpenList.Infrastructure.TaskRecovery;

/// <summary>
/// Reconciles interrupted move tasks conservatively: never deletes a source file
/// automatically after a restart; ambiguous destinations require user confirmation.
/// </summary>
public sealed class MoveRecoveryHandler : ITaskRecoveryHandler
{
    private readonly MountService _mount;

    public MoveRecoveryHandler(MountService mount) => _mount = mount;

    public bool CanHandle(TaskType type) => type == TaskType.Move;

    public Task<TaskRecoveryOutcome> ReconcileAsync(TaskRecoveryContext context, CancellationToken ct = default)
    {
        var p = TaskRecoveryJson.Deserialize<CopyMovePayload>(context.Payload);
        if (p is null)
            return Task.FromResult(TaskRecoveryOutcome.Unrecoverable(
                "move task parameters are missing or invalid; please re-initiate the move"));
        if (!Available(p.SourcePath) || !Available(p.DestinationDir))
            return Task.FromResult(TaskRecoveryOutcome.RetryLater(
                "storage for move task is not mounted or temporarily unavailable"));
        try
        {
            return Task.FromResult(Evaluate(p, context.Items));
        }
        catch (Exception ex)
        {
            return Task.FromResult(TaskRecoveryOutcome.RetryLater(
                $"failed to verify move state: {ex.Message}"));
        }
    }

    private TaskRecoveryOutcome Evaluate(CopyMovePayload p, IReadOnlyList<TaskItem> items)
    {
        var root = _mount.Root;
        var ambiguous = new List<string>();
        var unrecoverable = new List<string>();
        var needsWork = 0;
        var deleteCandidates = 0;
        var otherAmbiguous = 0;
        var nonRetryable = false;
        var allDeleteVerified = true;

        void AddAmbiguous(string message, bool retryable, bool isDeleteCandidate = false)
        {
            ambiguous.Add(message);
            if (isDeleteCandidate) return;
            otherAmbiguous++;
            if (!retryable) nonRetryable = true;
        }

        void Classify(string rel, string stage, long recordedSrc, long recordedDst,
            bool recorded, bool srcExists, long srcSize, bool dstExists, long dstSize)
        {
            if (recorded && stage == FileTaskExecutor.Stages.Completed)
            {
                if (dstExists && dstSize == recordedDst)
                {
                    if (!srcExists) return;
                    if (srcSize != recordedSrc)
                    {
                        allDeleteVerified = false;
                        AddAmbiguous($"source file changed after interruption: {rel}", retryable: false);
                        return;
                    }
                    deleteCandidates++;
                    AddAmbiguous(
                        $"destination verified complete but source still exists: {rel}; confirm deleting source or keep it",
                        retryable: true, isDeleteCandidate: true);
                    return;
                }

                allDeleteVerified = false;
                if (!srcExists)
                {
                    if (dstExists)
                        AddAmbiguous($"destination was modified and source is missing: {rel}; check both paths manually", retryable: false);
                    else
                        unrecoverable.Add($"source and destination are both missing: {rel}");
                    return;
                }
                if (srcSize != recordedSrc)
                {
                    AddAmbiguous($"source file changed after interruption: {rel}", retryable: false);
                    return;
                }
                if (dstExists)
                {
                    AddAmbiguous(
                        $"destination was modified after interruption: {rel}; confirm overwriting and completing the move",
                        retryable: true);
                    return;
                }
                needsWork++;
                return;
            }

            if (recorded && stage == FileTaskExecutor.Stages.Moving)
            {
                if (!srcExists)
                {
                    if (dstExists && dstSize == recordedSrc)
                    {
                        // Destination verified; only the Completed checkpoint is missing.
                        needsWork++;
                        return;
                    }
                    allDeleteVerified = false;
                    if (dstExists)
                        AddAmbiguous($"source is missing and destination may be incomplete: {rel}", retryable: false);
                    else
                        unrecoverable.Add($"source and destination are both missing: {rel}");
                    return;
                }
                if (srcSize != recordedSrc)
                {
                    allDeleteVerified = false;
                    AddAmbiguous($"source file changed after interruption: {rel}", retryable: false);
                    return;
                }
                if (!dstExists)
                {
                    allDeleteVerified = false;
                    needsWork++;
                    return;
                }
                if (dstSize == recordedSrc)
                {
                    deleteCandidates++;
                    AddAmbiguous(
                        $"destination appears complete and source still exists: {rel}; confirm deleting source or keep it",
                        retryable: true, isDeleteCandidate: true);
                    return;
                }
                allDeleteVerified = false;
                AddAmbiguous(
                    $"destination may be incomplete after interruption: {rel}; confirm overwriting and completing the move",
                    retryable: true);
                return;
            }

            // Pending checkpoint or a source file that was never recorded.
            if (!srcExists)
            {
                allDeleteVerified = false;
                if (dstExists)
                    AddAmbiguous($"source is missing while destination exists: {rel}; check both paths manually", retryable: false);
                else
                    unrecoverable.Add($"source and destination are both missing: {rel}");
                return;
            }
            if (recorded && srcSize != recordedSrc)
            {
                allDeleteVerified = false;
                AddAmbiguous($"source file changed after interruption: {rel}", retryable: false);
                return;
            }
            if (dstExists)
            {
                allDeleteVerified = false;
                AddAmbiguous(
                    $"destination already exists before move started: {rel}; confirm overwriting",
                    retryable: true);
                return;
            }
            allDeleteVerified = false;
            needsWork++;
        }

        if (items.Count == 0)
        {
            var count = 0;
            foreach (var f in FileTaskExecutor.EnumerateSourceFiles(root, p))
            {
                count++;
                var dstExists = root.FileExists(f.Destination);
                Classify(f.Relative, FileTaskExecutor.Stages.Pending, 0, 0, recorded: false,
                    srcExists: true, f.Size, dstExists,
                    dstExists ? root.GetFileLength(f.Destination) : 0);
            }
            if (count == 0)
            {
                var src = new UPath(p.SourcePath);
                if (p.IsDirectory && root.DirectoryExists(src))
                    return TaskRecoveryOutcome.Retry(
                        (ctx, token) => FileTaskExecutor.MoveAsync(_mount, p, ctx, resume: true, forceOverwrite: false, token),
                        "restart reconciliation: moving empty directory structure");
                return TaskRecoveryOutcome.Unrecoverable(
                    "move source is missing: " + p.SourcePath + "; check both paths and re-initiate the move");
            }
        }
        else
        {
            var recorded = new HashSet<string>(items.Select(i => i.RelativePath), StringComparer.Ordinal);
            foreach (var item in items)
            {
                var (src, dst) = FileTaskExecutor.MapPaths(p, item.RelativePath);
                var srcExists = root.FileExists(src);
                var dstExists = root.FileExists(dst);
                Classify(item.RelativePath, item.Stage, item.SourceSize, item.DestinationSize,
                    recorded: true, srcExists, srcExists ? root.GetFileLength(src) : 0,
                    dstExists, dstExists ? root.GetFileLength(dst) : 0);
            }
            foreach (var f in FileTaskExecutor.EnumerateSourceFiles(root, p))
            {
                if (recorded.Contains(f.Relative)) continue;
                var dstExists = root.FileExists(f.Destination);
                Classify(f.Relative, FileTaskExecutor.Stages.Pending, 0, 0, recorded: false,
                    srcExists: true, f.Size, dstExists,
                    dstExists ? root.GetFileLength(f.Destination) : 0);
            }
        }

        if (unrecoverable.Count > 0)
            return TaskRecoveryOutcome.Unrecoverable(
                "move cannot resume: " + string.Join("; ", unrecoverable.Take(3))
                + "; check both paths and re-initiate the move");

        if (ambiguous.Count > 0)
        {
            Func<ITaskContext, CancellationToken, Task>? retryWork = null;
            if (!nonRetryable && (otherAmbiguous > 0 || needsWork > 0))
                retryWork = (ctx, token) =>
                    FileTaskExecutor.MoveAsync(_mount, p, ctx, resume: true, forceOverwrite: true, token);
            Func<ITaskContext, CancellationToken, Task>? deleteSourceWork = null;
            if (deleteCandidates > 0 && allDeleteVerified && needsWork == 0 && !nonRetryable)
                deleteSourceWork = (ctx, token) =>
                    FileTaskExecutor.DeleteMovedSourcesAsync(_mount, p, ctx, token);
            return TaskRecoveryOutcome.NeedsConfirmation(
                "move state needs confirmation: " + string.Join("; ", ambiguous.Take(3)),
                retryWork, deleteSourceWork);
        }
        if (needsWork > 0)
            return TaskRecoveryOutcome.Retry(
                (ctx, token) =>
                    FileTaskExecutor.MoveAsync(_mount, p, ctx, resume: true, forceOverwrite: false, token),
                $"restart reconciliation: resuming move ({needsWork} file(s) remaining)");
        return TaskRecoveryOutcome.Completed("move destination verified after restart");
    }

    private bool Available(string path)
        => path == "/" || _mount.Root.TryResolve(new UPath(path), out _, out _);
}
