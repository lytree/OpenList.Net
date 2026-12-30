using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.OfflineDownload;

namespace OpenList.Infrastructure.TaskRecovery;

/// <summary>
/// Reconciles interrupted offline download (download-phase) tasks after a server restart.
/// The external task id recorded at submit time is queried from the tool; the URL is
/// never resubmitted blindly.
/// </summary>
public sealed class DownloadRecoveryHandler : ITaskRecoveryHandler
{
    private readonly IOfflineDownloadToolFactory _tools;
    private readonly IOfflineDownloadRecoverySupport _support;

    public DownloadRecoveryHandler(IOfflineDownloadToolFactory tools, IOfflineDownloadRecoverySupport support)
    {
        _tools = tools;
        _support = support;
    }

    public bool CanHandle(TaskType type) => OfflineDownloadCatalog.IsDownloadType(type);

    public async Task<TaskRecoveryOutcome> ReconcileAsync(TaskRecoveryContext context, CancellationToken ct = default)
    {
        var p = TaskRecoveryJson.Deserialize<OfflineDownloadPayload>(context.Payload);
        if (p is null)
            return TaskRecoveryOutcome.Unrecoverable(
                "offline download parameters are missing or invalid; please re-initiate the download");

        if (!await _support.IsMediaDestinationValidAsync(context.TaskId, p.DestPath, p.MediaTarget, null, ct))
            return TaskRecoveryOutcome.NeedsConfirmation("root_conflict: media download destination changed");

        // No checkpoint at all: the task never started (queued in Pending when the server
        // stopped, or created but not scheduled). Nothing was submitted to the tool, so
        // starting the download from the persisted payload is safe and expected.
        if (string.IsNullOrWhiteSpace(context.Checkpoint))
            return TaskRecoveryOutcome.Retry(
                _support.BuildDownloadWork(p),
                "task was queued before server restart; starting download");

        if (p.Streaming)
            return IsCompletedStage(context.Checkpoint)
                ? TaskRecoveryOutcome.Completed("streaming download verified after restart")
                : TaskRecoveryOutcome.Unrecoverable(
                    "streaming download was interrupted and cannot be resumed; please re-initiate the download");

        var tool = await _tools.ResolveAsync(p.ToolKey, ct).ConfigureAwait(false);
        if (tool is null)
            return TaskRecoveryOutcome.Unrecoverable(
                $"offline download tool '{p.ToolKey}' is unknown; please re-initiate the download");
        if (!tool.Enabled)
            return TaskRecoveryOutcome.RetryLater(
                $"offline download tool '{tool.Name}' is not configured; configure it and re-check");

        var externalId = context.ExternalId;
        if (string.IsNullOrWhiteSpace(externalId))
        {
            // "Submitting" was recorded but the tool never returned (or we never persisted)
            // the external task id. Never resubmit blindly: the tool may already hold the URL.
            if (IsCompletedStage(context.Checkpoint) && HasOutput(p.WorkDir))
                return TaskRecoveryOutcome.Retry(
                    _support.BuildFinalizeDownloadFromDirectoryWork(p),
                    "download finished before the external id was recorded; resuming transfer from temp files");
            if (HasOutput(p.WorkDir))
                return TaskRecoveryOutcome.NeedsConfirmation(
                    $"the download submission was interrupted before its external task id was recorded; "
                    + $"temp files under '{p.WorkDir}' exist but may be incomplete. "
                    + "Confirm retry to transfer the existing temp files, or delete this task and re-initiate the download.",
                    _support.BuildFinalizeDownloadFromDirectoryWork(p));
            return TaskRecoveryOutcome.NeedsConfirmation(
                "the download submission was interrupted before its external task id was recorded; "
                + "check the download tool for a task under the temp directory, re-check, "
                + "or delete this task and re-initiate the download");
        }

        Resp<OfflineDownloadStatus> stResp;
        try
        {
            stResp = await tool.GetStatusAsync(externalId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return TaskRecoveryOutcome.RetryLater(
                $"offline download tool is temporarily unreachable: {ex.Message}");
        }

        if (stResp.Code != 200 || stResp.Data is null)
        {
            var message = stResp.Message ?? "no response";
            if (stResp.Code == RespCodes.NotFound || message.Contains("not found", StringComparison.OrdinalIgnoreCase))
                return HandleUnknownTask(p, message);
            return TaskRecoveryOutcome.RetryLater(
                $"offline download tool is temporarily unavailable: {message}");
        }

        var st = stResp.Data;
        switch (st.State)
        {
            case "complete":
                return await HandleCompleteAsync(p, externalId, st, tool, ct).ConfigureAwait(false);
            case "error":
                return TaskRecoveryOutcome.Unrecoverable(
                    $"offline download failed in tool: {st.Error ?? "unknown error"}; please re-initiate the download");
            case "canceled":
                return TaskRecoveryOutcome.Unrecoverable(
                    "offline download was canceled in the tool; please re-initiate the download");
            case "paused":
                return TaskRecoveryOutcome.NeedsConfirmation(
                    "offline download is paused in the tool; resume or cancel it there, then re-check");
            case "unknown":
                return HandleUnknownTask(p, "task not found in tool");
            default:
                // pending / running / queued: resume status polling without resubmitting.
                return TaskRecoveryOutcome.Retry(
                    _support.BuildDownloadResumeWork(p, externalId, alreadyComplete: false, st),
                    $"resuming status polling for external task {externalId}");
        }
    }

    private async Task<TaskRecoveryOutcome> HandleCompleteAsync(
        OfflineDownloadPayload p, string externalId, OfflineDownloadStatus st,
        IOfflineDownloadTool tool, CancellationToken ct)
    {
        if (tool is IOfflineDownloadFetcher)
        {
            return TaskRecoveryOutcome.Retry(
                _support.BuildDownloadResumeWork(p, externalId, alreadyComplete: true, st),
                "download completed in tool; fetching files and creating transfer task");
        }

        if (st.Files.Count > 0)
        {
            var anyExists = false;
            foreach (var f in st.Files)
            {
                if (File.Exists(f) || Directory.Exists(f)) { anyExists = true; break; }
            }
            if (!anyExists)
                return TaskRecoveryOutcome.Unrecoverable(
                    "download completed in the tool but its output files are missing from the temp directory; "
                    + "please re-initiate the download");
        }
        else if (!HasOutput(p.WorkDir))
        {
            return TaskRecoveryOutcome.Unrecoverable(
                "the tool reported the download complete but the temp directory has no usable files; "
                + "please re-initiate the download");
        }

        return TaskRecoveryOutcome.Retry(
            _support.BuildDownloadResumeWork(p, externalId, alreadyComplete: true, st),
            "download completed in tool; resuming transfer");
    }

    private TaskRecoveryOutcome HandleUnknownTask(OfflineDownloadPayload p, string detail)
    {
        if (HasOutput(p.WorkDir))
        {
            // Temp files exist but the tool lost the external task: their completeness is
            // unverified, so ask the user to confirm transferring them instead of uploading blindly.
            return TaskRecoveryOutcome.NeedsConfirmation(
                $"external download task is unknown to the tool ({detail}); temp files exist but may be incomplete. "
                + "Confirm re-run to transfer the existing temp files, or re-initiate the download.",
                _support.BuildFinalizeDownloadFromDirectoryWork(p));
        }
        return TaskRecoveryOutcome.NeedsConfirmation(
            $"external download task is unknown to the tool ({detail}) and the temp directory is empty; "
            + "re-check later, or delete this task and re-initiate the download");
    }

    private static bool IsCompletedStage(string? checkpoint)
        => checkpoint is not null
           && checkpoint.Contains("Completed", StringComparison.OrdinalIgnoreCase);

    private static bool HasOutput(string workDir)
    {
        if (string.IsNullOrEmpty(workDir) || !Directory.Exists(workDir)) return false;
        foreach (var file in Directory.EnumerateFiles(workDir, "*", SearchOption.AllDirectories))
        {
            if (!file.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
