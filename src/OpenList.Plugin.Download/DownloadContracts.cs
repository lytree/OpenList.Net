using OpenList.Plugin.Abstractions;

namespace OpenList.Plugin.Download;

/// <summary>The provider stages output only. It cannot register resources or write the final library via this contract.</summary>
public interface IDownloadPlugin : IOpenListPlugin
{
    Task<DownloadSubmission> SubmitAsync(DownloadSubmitRequest request, PluginInvocationContext context, CancellationToken ct);
    Task<DownloadStatus> GetStatusAsync(DownloadStatusRequest request, PluginInvocationContext context, CancellationToken ct);
    Task<DownloadStatus> CancelAsync(DownloadStatusRequest request, PluginInvocationContext context, CancellationToken ct);
}
public interface IDownloadFetchPlugin : IDownloadPlugin
{
    Task<DownloadFetchResult> FetchAsync(DownloadFetchRequest request, PluginInvocationContext context, CancellationToken ct);
}
public sealed record DownloadSubmitRequest(string OperationId, string Source, string StagingLocation);
/// <summary>OperationId is the host idempotency key; ExternalTaskId is the provider's durable reference.</summary>
public sealed record DownloadSubmission(string OperationId, string ExternalTaskId);
public sealed record DownloadStatusRequest(string OperationId, string? ExternalTaskId = null);
public enum DownloadState { Unknown, Queued, Running, Completed, Cancelled, Failed, NotFound }
public sealed record DownloadArtifact(string RelativePath, long Size, string? Sha256 = null);
public sealed record DownloadStatus(string OperationId, string? ExternalTaskId, DownloadState State,
    long? BytesCompleted = null, long? TotalBytes = null, IReadOnlyList<DownloadArtifact>? Artifacts = null);
public sealed record DownloadFetchRequest(DownloadStatusRequest Task, DownloadArtifact Artifact, long Offset, long? Length);
public sealed record DownloadFetchResult(DownloadArtifact Artifact, Stream Content);
