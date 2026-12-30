using OpenList.Core.Interfaces;
using OpenList.Core.Models;

namespace OpenList.Infrastructure.TaskRecovery;

/// <summary>
/// Recovery support surface implemented by OfflineDownloadService.
/// Handlers only inspect state and delegate rebuild/continue actions to these closures.
/// </summary>
public interface IOfflineDownloadRecoverySupport
{
    Task<bool> IsMediaDestinationValidAsync(string taskId, string path, OfflineMediaTarget? target,
        IEnumerable<string>? relativePaths, CancellationToken ct) => Task.FromResult(true);

    Task<string> EnsureTransferTaskAsync(
        string toolKey, OfflineTransferPayload payload, string parentTaskId, CancellationToken ct = default);

    Func<ITaskContext, CancellationToken, Task> BuildDownloadWork(OfflineDownloadPayload payload);

    Func<ITaskContext, CancellationToken, Task> BuildDownloadResumeWork(
        OfflineDownloadPayload payload, string externalId, bool alreadyComplete, OfflineDownloadStatus? status);

    Func<ITaskContext, CancellationToken, Task> BuildFinalizeDownloadFromDirectoryWork(OfflineDownloadPayload payload);

    Func<ITaskContext, CancellationToken, Task> BuildTransferWork(OfflineTransferPayload payload);

    Func<ITaskContext, CancellationToken, Task> BuildTransferResumeWork(
        OfflineTransferPayload payload, bool forceOverwrite);

    OfflineTransferPayload? BuildTransferPayload(OfflineDownloadPayload p, IReadOnlyList<string> sources);
}
