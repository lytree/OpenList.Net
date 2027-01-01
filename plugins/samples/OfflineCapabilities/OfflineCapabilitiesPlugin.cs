using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Subtitle;
using OpenList.Plugin.Download;
using OpenList.Plugin.Preview;
using OpenList.Plugin.Notification;
using OpenList.Plugin.Event;

namespace OpenList.Plugin.Sample.OfflineCapabilities;

/// <summary>Explicitly offline synthetic sample; not distributed as a preinstalled provider.</summary>
public sealed class OfflineCapabilitiesPlugin : ISubtitlePlugin, IDownloadFetchPlugin, IPreviewPlugin, INotificationPlugin, IEventHandlerPlugin
{
    private static readonly byte[] Subtitle = Encoding.UTF8.GetBytes("1\n00:00:00,000 --> 00:00:01,000\nSynthetic subtitle\n");
    private static readonly byte[] ArtifactBytes = [1,2,3];
    private static readonly DownloadArtifact Artifact = new("synthetic.bin", 3, Convert.ToHexString(SHA256.HashData(ArtifactBytes)));
    private readonly ConcurrentDictionary<string, DownloadStatus> _downloads = new();
    private readonly ConcurrentDictionary<string, int> _messages = new();
    private readonly ConcurrentDictionary<string,int> _events = new();

    public Task<SubtitleSearchResult> SearchAsync(SubtitleSearchRequest r, PluginInvocationContext c, CancellationToken ct)
    {
        var candidate = new SubtitleCandidate("fixture", r.Language, SubtitleFormat.Srt, "v1", r.Season, r.Episode, Subtitle.Length);
        return Task.FromResult(new SubtitleSearchResult([candidate, candidate with {CandidateId="wrong-episode", Episode=(r.Episode ?? 0)+1}, candidate with {CandidateId="oversize", Size=99999999}]));
    }
    public Task<SubtitleDownloadResult> DownloadAsync(SubtitleDownloadRequest r, PluginInvocationContext c, CancellationToken ct) =>
        Task.FromResult(new SubtitleDownloadResult(r.Candidate, new MemoryStream(Subtitle, writable:false)));

    public Task<DownloadSubmission> SubmitAsync(DownloadSubmitRequest r, PluginInvocationContext c, CancellationToken ct)
    {
        if (!r.Source.StartsWith("synthetic:", StringComparison.Ordinal)) throw PluginErrors.InvalidRequest("Only synthetic source supported.");
        var id = "task-" + r.OperationId;
        var output = r.Source == "synthetic:invalid" ? Artifact with { RelativePath="../escape.bin" } : Artifact;
        if (!_downloads.TryAdd(r.OperationId, new(r.OperationId,id, DownloadState.Completed, 3, 3,[output]))) throw PluginErrors.Conflict("Unexpected duplicate submission.");
        if (r.Source == "synthetic:lost") throw new InvalidOperationException("Synthetic lost response.");
        return Task.FromResult(new DownloadSubmission(r.OperationId,id));
    }
    public Task<DownloadStatus> GetStatusAsync(DownloadStatusRequest r, PluginInvocationContext c, CancellationToken ct) =>
        Task.FromResult(_downloads.TryGetValue(r.OperationId, out var s) ? s : new(r.OperationId,null, DownloadState.NotFound));
    public Task<DownloadStatus> CancelAsync(DownloadStatusRequest r, PluginInvocationContext c, CancellationToken ct)
    {
        var s = new DownloadStatus(r.OperationId, r.ExternalTaskId, DownloadState.Cancelled);
        _downloads[r.OperationId] = s;
        return Task.FromResult(s);
    }
    public Task<DownloadFetchResult> FetchAsync(DownloadFetchRequest r, PluginInvocationContext c, CancellationToken ct) =>
        Task.FromResult(new DownloadFetchResult(r.Artifact,new MemoryStream(ArtifactBytes[(int)r.Offset..(int)(r.Offset+(r.Length ?? ArtifactBytes.Length-r.Offset))], writable:false)));

    public Task<IReadOnlyList<PreviewFormat>> DescribeFormatsAsync(PluginInvocationContext c, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PreviewFormat>>([new("txt",4096,PreviewKind.PlainText)]);
    public async Task<PreviewResult> CreatePreviewAsync(PreviewRequest r, PluginInvocationContext c, CancellationToken ct)
    {
        if (r.Source.CanWrite || r.Source.CanSeek) throw new InvalidOperationException("Unsafe source stream.");
        using var buffer = new MemoryStream();
        await r.Source.CopyToAsync(buffer,ct);
        return new(PreviewOutcome.Rendered,PreviewKind.PlainText,new MemoryStream(buffer.ToArray(),writable:false));
    }

    public Task<NotificationChannelValidation> ValidateChannelAsync(PluginInvocationContext c, CancellationToken ct) =>
        Task.FromResult(new NotificationChannelValidation(true));
    public Task<NotificationReceipt> SendAsync(NotificationRequest r, PluginInvocationContext c, CancellationToken ct)
    {
        var attempts = _messages.AddOrUpdate(r.MessageId,1,(_,x)=>x+1);
        if (r.MessageId == "unknown" || c.InstanceId=="qa-unknown") throw new InvalidOperationException("Synthetic lost response.");
        return Task.FromResult(new NotificationReceipt(r.MessageId,(r.MessageId=="retry" || c.InstanceId=="qa-retry") && attempts==1 ? NotificationDelivery.DefinitelyNotDelivered : NotificationDelivery.Delivered));
    }
    public Task<IReadOnlyList<EventSubscription>> SubscriptionsAsync(PluginInvocationContext c, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<EventSubscription>>([new(PluginEventType.ScanCompleted, 1),new(PluginEventType.DownloadCompleted,1),new(PluginEventType.ResourceDiscovered,1)]);
    public async Task<EventHandlerResult> HandleAsync(PluginEvent e, PluginInvocationContext c, CancellationToken ct)
    {
        var attempts=_events.AddOrUpdate(e.EventId,1,(_,x)=>x+1);
        if(e.Type==PluginEventType.ResourceDiscovered&&c.InstanceId=="qa-hold")await Task.Delay(TimeSpan.FromSeconds(1.5),ct);
        if(e.Type==PluginEventType.ResourceDiscovered&&c.InstanceId=="qa-wrong-subject")return new EventHandlerResult([new(ProposedActionKind.CreateMetadataCandidate,"foreign-subject")]);
        if(c.InstanceId=="qa-unknown")throw new InvalidOperationException("Synthetic unknown event response.");
        if(c.InstanceId=="qa-retry"&&attempts==1)throw new PluginException(PluginErrorKind.TemporarilyUnavailable,"Synthetic retryable proposal computation.",retryable:true);
        return e.Type==PluginEventType.DownloadCompleted?new EventHandlerResult([]):new EventHandlerResult([new(ProposedActionKind.CreateMetadataCandidate,e.ResourceId ?? e.WorkId!)]);
    }
}
