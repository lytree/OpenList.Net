using System.Text;
using System.Text.RegularExpressions;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Subtitle;
using OpenList.Plugin.Download;
using OpenList.Plugin.Preview;
using OpenList.Plugin.Notification;
using OpenList.Plugin.Event;

namespace OpenList.Plugin.Hosting;

// These are application-facing typed facades. No provider instance or unrestricted
// invocation delegate escapes the host; old references use the same dispatch gate.
public abstract class ExtraPluginProvider
{
    private readonly PluginHost _host;
    private readonly PluginDescriptor _descriptor;
    internal ExtraPluginProvider(PluginHost host, PluginDescriptor descriptor, string providerId)
        => (_host, _descriptor, ProviderId) = (host, descriptor, providerId);
    public string ProviderId { get; }
    public string PluginId => _descriptor.Id;
    public string PluginVersion => _descriptor.ActiveVersion ?? "";
    public bool DispatchAvailable => _host.IsDispatchAvailable(_descriptor);
    internal PluginOperationBinding Binding(string instanceId) => new(PluginId, ProviderId, PluginVersion,
        PluginSettingsStore.NormalizeInstanceId(instanceId), _host.SettingsStore.GetRevision(PluginId, instanceId));

    protected Task<T> Run<T>(string instanceId, Func<PluginInvocationContext, Task<T>> call,
        CancellationToken ct, bool sideEffect = false, long? expectedRevision = null) =>
        RunWithLifetime(instanceId, (context, _) => call(context), ct, sideEffect, expectedRevision);

    private protected Task<T> RunWithLifetime<T>(string instanceId,
        Func<PluginInvocationContext, PluginHost.DispatchCall, Task<T>> call,
        CancellationToken ct, bool sideEffect = false, long? expectedRevision = null, Func<PluginStateDocument,bool>? stateProof=null) =>
        _host.DispatchWithLifetimeAsync(_descriptor, async admission =>
        {
            var context = _host.CreateInvocationContext(PluginId, instanceId, ct);
            if (expectedRevision is { } revision && context.ConfigurationRevision != revision)
                throw PluginErrors.Conflict("Plugin configuration changed; explicit reconciliation is required.");
            try { return await call(context, admission).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (PluginException ex)
            {
                // Provider exception messages/inner exceptions can contain credentials.
                // Consumers receive an error category, not that arbitrary text.
                throw new PluginException(sideEffect ? PluginErrorKind.Unknown : ex.Kind,
                    sideEffect ? "Plugin operation outcome is unknown; reconcile before retry." : "Plugin request failed.",
                    retryable: !sideEffect && ex.Retryable, retryAfter: !sideEffect ? SafeRetry(ex.RetryAfter) : null);
            }
            catch (Exception)
            {
                throw new PluginException(PluginErrorKind.Unknown, "Plugin request failed; no provider details disclosed.", retryable: false);
            }
        }, ct, stateProof);

    private static TimeSpan? SafeRetry(TimeSpan? delay) => delay is { } d && d >= TimeSpan.Zero && d <= TimeSpan.FromHours(24) ? d : null;
    internal static bool Token(string? value, int max = 128) => !string.IsNullOrEmpty(value) && value.Length <= max &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':');
    internal static void Require(bool valid, string reason)
    {
        if (!valid) throw PluginErrors.InvalidRequest(reason);
    }
    internal static string NormalizeExtension(string? extension)
    {
        var ext = (extension ?? "").TrimStart('.').ToLowerInvariant();
        Require(ext is { Length: >= 1 and <= 16 } && ext.All(char.IsAsciiLetterOrDigit), "Invalid preview format.");
        return ext;
    }
    internal static async Task<byte[]> ReadBounded(Stream stream, long limit, CancellationToken ct)
    {
        Require(stream.CanRead && limit is > 0 and <= 8 * 1024 * 1024, "Invalid content stream or limit.");
        using var output = new MemoryStream();
        var buffer = new byte[16384];
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read == 0) return output.ToArray();
            if (output.Length + read > limit) throw PluginErrors.InvalidRequest("Plugin content exceeds the permitted size.");
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
    }
    internal static string DecodePlainText(byte[] bytes)
    {
        var text = new UTF8Encoding(false, true).GetString(bytes);
        Require(text.All(c => !char.IsControl(c) || c is '\r' or '\n' or '\t'), "Content is not valid plain text.");
        return text.TrimStart('\uFEFF');
    }
}

public sealed class PluginSubtitleProvider : ExtraPluginProvider
{
    private readonly ISubtitlePlugin _plugin;
    internal PluginSubtitleProvider(PluginHost host, PluginDescriptor descriptor, string id, ISubtitlePlugin plugin)
        : base(host, descriptor, id) => _plugin = plugin;
    private const long MaxSubtitleBytes = 2 * 1024 * 1024;
    private static bool Scope(SubtitleSearchRequest r) => Token(r.WorkId) && Token(r.PlaybackUnitId) &&
        !string.IsNullOrWhiteSpace(r.Title) && r.Title.Length <= 300 && Token(r.Language, 35) &&
        (r.Season is null && r.Episode is null || r.Season is >= 0 && r.Episode is >= 1) &&
        (r.Duration is null || r.Duration.Value > TimeSpan.Zero);
    private static bool Matches(SubtitleSearchRequest r, SubtitleCandidate c, long limit) =>
        Token(c.CandidateId, 200) && Token(c.Version) && string.Equals(c.Language, r.Language, StringComparison.OrdinalIgnoreCase) &&
        Enum.IsDefined(c.Format) && c.Season == r.Season && c.Episode == r.Episode &&
        (c.Size is null || c.Size is > 0 && c.Size <= limit) &&
        (c.Duration is null || c.Duration.Value > TimeSpan.Zero);

    public Task<SubtitleSearchResult> SearchAsync(string instanceId, SubtitleSearchRequest request, CancellationToken ct = default)
    {
        Require(Scope(request), "Invalid subtitle search scope.");
        return Run(instanceId, async context =>
        {
            var result = await _plugin.SearchAsync(request, context, ct);
            Require(result?.Candidates is { Count: <= 100 } && result.Candidates.All(c => c is not null), "Invalid subtitle candidates.");
            // Cross-episode and unsupported/oversized results cannot be selected.
            var accepted = result!.Candidates.Where(c => Matches(request, c, MaxSubtitleBytes))
                .GroupBy(c => c.CandidateId, StringComparer.Ordinal).Where(g => g.Count() == 1).Select(g => g.Single()).ToArray();
            return new SubtitleSearchResult(accepted);
        }, ct);
    }

    public Task<VerifiedSubtitleContent> DownloadAsync(string instanceId, SubtitleDownloadRequest request, CancellationToken ct = default)
    {
        Require(Scope(request.Search) && request.MaxBytes is > 0 and <= MaxSubtitleBytes &&
            Matches(request.Search, request.Candidate, request.MaxBytes), "Invalid subtitle scope or size.");
        return Run(instanceId, async context =>
        {
            var response = await _plugin.DownloadAsync(request, context, ct);
            if (response?.Content is null) throw PluginErrors.InvalidRequest("Missing subtitle content.");
            await using var body = response.Content;
            Require(response.Candidate == request.Candidate, "Subtitle version or subject changed.");
            var bytes = await ReadBounded(body, request.MaxBytes, ct);
            Require(response.Candidate.Size is null || response.Candidate.Size.Value == bytes.LongLength, "Subtitle size changed.");
            var text = DecodePlainText(bytes);
            var formatMatches = response.Candidate.Format switch
            {
                SubtitleFormat.Srt => Regex.IsMatch(text, @"(?m)^\s*\d+\s*\r?\n\d{2}:\d{2}:\d{2},\d{3}\s+-->\s+\d{2}:\d{2}:\d{2},\d{3}", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)),
                SubtitleFormat.WebVtt => text.StartsWith("WEBVTT\n", StringComparison.Ordinal) || text.StartsWith("WEBVTT\r\n", StringComparison.Ordinal),
                SubtitleFormat.Ass => text.Contains("[Script Info]", StringComparison.OrdinalIgnoreCase) && text.Contains("[Events]", StringComparison.OrdinalIgnoreCase),
                _ => false
            };
            Require(formatMatches, "Subtitle content does not match its declared format.");
            return new VerifiedSubtitleContent(response.Candidate, bytes);
        }, ct);
    }
}

public sealed class PluginDownloadProvider : ExtraPluginProvider
{
    private readonly IDownloadPlugin _plugin;
    internal PluginDownloadProvider(PluginHost host, PluginDescriptor descriptor, string id, IDownloadPlugin plugin)
        : base(host, descriptor, id) => _plugin = plugin;
    public bool CanFetch => _plugin is IDownloadFetchPlugin;
    internal static bool ValidSubmit(DownloadSubmitRequest request) =>
        Token(request.OperationId) && !string.IsNullOrWhiteSpace(request.Source) && request.Source.Length <= 4096 &&
        !request.Source.Any(char.IsControl) && Token(request.StagingLocation);
    private static bool ValidStatusRequest(DownloadStatusRequest r) =>
        Token(r.OperationId) && (r.ExternalTaskId is null || Token(r.ExternalTaskId, 200));
    private static bool ValidArtifact(DownloadArtifact a) =>
        a.Size >= 0 && !string.IsNullOrEmpty(a.RelativePath) && a.RelativePath.Length <= 1024 &&
        PluginPackageInspector.TryNormalizeEntryName(a.RelativePath, false, out var normalized) &&
        normalized == a.RelativePath && (a.Sha256 is null || a.Sha256.Length == 64 && a.Sha256.All(char.IsAsciiHexDigit));
    private static DownloadStatus CheckStatus(DownloadStatusRequest request, DownloadStatus response)
    {
        Require(response is not null && response.OperationId == request.OperationId &&
            (response.ExternalTaskId is null || Token(response.ExternalTaskId, 200)) &&
            (request.ExternalTaskId is null || response.ExternalTaskId == request.ExternalTaskId) &&
            (response.State is DownloadState.Unknown or DownloadState.NotFound || response.ExternalTaskId is not null) &&
            Enum.IsDefined(response.State) && response.BytesCompleted is null or >= 0 && response.TotalBytes is null or >= 0 &&
            (response.BytesCompleted is null || response.TotalBytes is null || response.BytesCompleted <= response.TotalBytes),
            "Provider returned a mismatched download status.");
        var artifacts = response!.Artifacts ?? [];
        Require(artifacts.Count <= 100 && artifacts.All(a => a is not null && ValidArtifact(a)) &&
            artifacts.Select(x => x.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() == artifacts.Count &&
            (response.State == DownloadState.Completed || artifacts.Count == 0),
            "Invalid staged download artifact manifest.");
        // A status is evidence of staged candidates, not evidence of a successful final transfer.
        return response with { Artifacts = artifacts.ToArray() };
    }
    internal Task<DownloadSubmission> SubmitAsync(string instanceId, DownloadSubmitRequest request, CancellationToken ct = default, long? expectedRevision = null)
    {
        Require(ValidSubmit(request), "Invalid download operation or staging grant.");
        return Run(instanceId, async context =>
        {
            var receipt = await _plugin.SubmitAsync(request, context, ct);
            Require(receipt is not null && receipt.OperationId == request.OperationId && Token(receipt.ExternalTaskId, 200),
                "Provider returned a different download receipt.");
            return receipt!;
        }, ct, sideEffect: true, expectedRevision: expectedRevision);
    }
    internal Task<DownloadStatus> GetStatusAsync(string instanceId, DownloadStatusRequest request, CancellationToken ct = default, long? expectedRevision = null)
    {
        Require(ValidStatusRequest(request), "Invalid download status request.");
        return Run(instanceId, async context => CheckStatus(request, await _plugin.GetStatusAsync(request, context, ct)), ct, expectedRevision: expectedRevision);
    }
    internal Task<DownloadStatus> CancelAsync(string instanceId, DownloadStatusRequest request, CancellationToken ct = default, long? expectedRevision = null)
    {
        Require(ValidStatusRequest(request), "Invalid download cancellation request.");
        return Run(instanceId, async context => CheckStatus(request, await _plugin.CancelAsync(request, context, ct)), ct, sideEffect: true, expectedRevision: expectedRevision);
    }
    internal Task<Stream> OpenFetchAsync(string instanceId, DownloadFetchRequest request, CancellationToken ct = default, long? expectedRevision = null)
    {
        Require(ValidStatusRequest(request.Task) && ValidArtifact(request.Artifact) && request.Offset >= 0 &&
            request.Offset <= request.Artifact.Size && (request.Length is null || request.Length >= 0 && request.Length <= request.Artifact.Size - request.Offset),
            "Invalid download artifact or byte range.");
        if (_plugin is not IDownloadFetchPlugin fetch) throw PluginErrors.NotSupported("This downloader exposes no fetch capability.");
        return RunWithLifetime(instanceId, async (context, admission) =>
        {
            var current = CheckStatus(request.Task, await _plugin.GetStatusAsync(request.Task, context, ct));
            Require(current.State == DownloadState.Completed && current.Artifacts!.Contains(request.Artifact),
                "Staged download output changed or is not complete.");
            var result = await fetch.FetchAsync(request, context, ct);
            if (result?.Content is null) throw PluginErrors.InvalidRequest("Missing download artifact stream.");
            var retained = admission.RetainStream(result.Content);
            try
            {
                Require(result.Artifact == request.Artifact && retained.CanRead, "Staged artifact changed.");
                return (Stream)new PluginReadOnlyStream(retained, request.Length ?? request.Artifact.Size - request.Offset, exact: true);
            }
            catch { await retained.DisposeAsync(); throw; }
        }, ct, expectedRevision: expectedRevision);
    }
}

/// <summary>Application-owned authorization callbacks; never pass those callbacks to plugin code.</summary>
public sealed record AuthorizedPreviewSource(string Extension, long Size,
    Func<CancellationToken, ValueTask<bool>> CheckAccess,
    Func<CancellationToken, Task<Stream>> OpenRead);

public sealed class PluginPreviewProvider : ExtraPluginProvider
{
    private readonly IPreviewPlugin _plugin;
    internal PluginPreviewProvider(PluginHost host, PluginDescriptor descriptor, string id, IPreviewPlugin plugin)
        : base(host, descriptor, id) => _plugin = plugin;

    private static IReadOnlyList<PreviewFormat> CheckFormats(IReadOnlyList<PreviewFormat> formats)
    {
        Require(formats is { Count: <= 100 } && formats.All(f => f is not null && f.MaxSourceBytes is > 0 and <= 64 * 1024 * 1024 &&
            Enum.IsDefined(f.Kind) && NormalizeExtension(f.Extension) == f.Extension), "Invalid preview format declaration.");
        Require(formats.Select(x => x.Extension).Distinct(StringComparer.Ordinal).Count() == formats.Count, "Duplicate preview formats.");
        return formats.ToArray();
    }
    public Task<IReadOnlyList<PreviewFormat>> DescribeFormatsAsync(string instanceId, CancellationToken ct = default) =>
        Run(instanceId, async context => CheckFormats(await _plugin.DescribeFormatsAsync(context, ct)), ct);

    public Task<VerifiedPreview> CreatePreviewAsync(string instanceId, AuthorizedPreviewSource source, long maxOutputBytes,
        CancellationToken ct = default)
    {
        var extension = NormalizeExtension(source.Extension);
        Require(source.Size >= 0 && maxOutputBytes is > 0 and <= 8 * 1024 * 1024 &&
            source.CheckAccess is not null && source.OpenRead is not null, "Invalid preview source or output limit.");
        return Run(instanceId, async context =>
        {
            if (!await source.CheckAccess!(ct)) throw new PluginException(PluginErrorKind.NotFound, "Preview resource is unavailable.", retryable: false);
            var supported = CheckFormats(await _plugin.DescribeFormatsAsync(context, ct))
                .SingleOrDefault(f => f.Extension == extension && source.Size <= f.MaxSourceBytes);
            if (supported is null) return new VerifiedPreview(PreviewOutcome.Unsupported);
            if (!await source.CheckAccess!(ct)) throw new PluginException(PluginErrorKind.NotFound, "Preview resource is unavailable.", retryable: false);
            await using var body = new PluginReadOnlyStream(await source.OpenRead!(ct), source.Size);
            var result = await _plugin.CreatePreviewAsync(new PreviewRequest(extension, source.Size, body, maxOutputBytes), context, ct);
            if (result?.Content is null)
            {
                Require(result?.Outcome == PreviewOutcome.Unsupported && result.Kind is null, "Invalid preview response.");
                return new VerifiedPreview(PreviewOutcome.Unsupported);
            }
            await using var output = result.Content;
            Require(result.Outcome == PreviewOutcome.Rendered && result.Kind == supported.Kind, "Undeclared preview type.");
            var data = await ReadBounded(output, maxOutputBytes, ct);
            var valid = supported.Kind switch
            {
                PreviewKind.PlainText => DecodePlainText(data).Length > 0,
                PreviewKind.Png => data.Length >= 45 && data.AsSpan(0, 8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}) &&
                    data.AsSpan(12, 4).SequenceEqual("IHDR"u8) && data.AsSpan(data.Length - 8, 4).SequenceEqual("IEND"u8) &&
                    System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(16,4)) is > 0 and <= 8192 &&
                    System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(20,4)) is > 0 and <= 8192,
                PreviewKind.Jpeg => data.Length >= 4 && data[0] == 255 && data[1] == 216 && data[^2] == 255 && data[^1] == 217,
                _ => false
            };
            Require(valid, "Invalid preview content.");
            // An already-rendered result is still private until final application authorization.
            if (!await source.CheckAccess!(ct)) throw new PluginException(PluginErrorKind.NotFound, "Preview resource is unavailable.", retryable: false);
            return new VerifiedPreview(PreviewOutcome.Rendered, result.Kind, data);
        }, ct);
    }
}

public sealed class PluginNotificationProvider : ExtraPluginProvider
{
    private readonly INotificationPlugin _plugin;
    internal PluginNotificationProvider(PluginHost host, PluginDescriptor descriptor, string id, INotificationPlugin plugin)
        : base(host, descriptor, id) => _plugin = plugin;
    internal static bool ValidMessage(NotificationRequest r) => Token(r.MessageId) && Enum.IsDefined(r.Topic) && r.Count is >= 0 and <= 100_000;
    public Task<NotificationChannelValidation> ValidateChannelAsync(string instanceId, CancellationToken ct = default) =>
        Run(instanceId, async context => (await _plugin.ValidateChannelAsync(context, ct)) ?? throw PluginErrors.InvalidRequest("Invalid channel validation."), ct);
    internal Task<NotificationReceipt> SendAsync(string instanceId, NotificationRequest request, CancellationToken ct = default, long? expectedRevision = null)
    {
        Require(ValidMessage(request), "Invalid notification message.");
        return Run(instanceId, async context =>
        {
            var receipt = await _plugin.SendAsync(request, context, ct);
            Require(receipt is not null && receipt.MessageId == request.MessageId && Enum.IsDefined(receipt.Delivery) &&
                (receipt.RetryAfter is null || receipt.Delivery == NotificationDelivery.DefinitelyNotDelivered &&
                    receipt.RetryAfter.Value >= TimeSpan.Zero && receipt.RetryAfter.Value <= TimeSpan.FromHours(24)),
                "Invalid notification delivery receipt.");
            return receipt!;
        }, ct, sideEffect: true, expectedRevision: expectedRevision);
    }
}

public sealed class PluginEventProvider : ExtraPluginProvider
{
    private readonly IEventHandlerPlugin _plugin;
    internal PluginEventProvider(PluginHost host, PluginDescriptor descriptor, string id, IEventHandlerPlugin plugin)
        : base(host, descriptor, id) => _plugin = plugin;
    internal static bool ValidEvent(PluginEvent e) => Token(e.EventId) && Token(e.CorrelationId) &&
        Enum.IsDefined(e.Type) && e.SchemaVersion == 1 && e.Revision >= 0 &&
        (e.CausationId is null || Token(e.CausationId) && e.CausationId != e.EventId) &&
        (e.ResourceId is null || Token(e.ResourceId)) && (e.WorkId is null || Token(e.WorkId));
    private static IReadOnlyList<EventSubscription> CheckSubscriptions(IReadOnlyList<EventSubscription> subscriptions)
    {
        Require(subscriptions is { Count: <= 32 } && subscriptions.All(s => s is not null && Enum.IsDefined(s.Type) && s.SchemaVersion == 1) &&
            subscriptions.Distinct().Count() == subscriptions.Count, "Invalid event subscription declaration.");
        return subscriptions.ToArray();
    }
    public Task<IReadOnlyList<EventSubscription>> SubscriptionsAsync(string instanceId, CancellationToken ct = default) =>
        Run(instanceId, async context => CheckSubscriptions(await _plugin.SubscriptionsAsync(context, ct)), ct);
    internal Task<EventHandlerResult> HandleAsync(string instanceId, PluginEvent @event, CancellationToken ct = default, long? expectedRevision = null)
        => HandleCoreAsync(instanceId,@event,ct,expectedRevision,null,null);

    // An explicit reviewed one-shot operation tests exactly the lifecycle snapshot
    // used by the cooperative host at admission, not a separate preflight read.
    internal Task<EventHandlerResult> HandleReviewedOnceAsync(string instanceId,PluginEvent @event,long expectedRevision,
        Func<PluginStateDocument,bool> stateProof,Func<CancellationToken,Task<bool>> authorize,CancellationToken ct)
        =>HandleCoreAsync(instanceId,@event,ct,expectedRevision,stateProof,authorize);

    private Task<EventHandlerResult> HandleCoreAsync(string instanceId,PluginEvent @event,CancellationToken ct,long? expectedRevision,
        Func<PluginStateDocument,bool>? stateProof,Func<CancellationToken,Task<bool>>? authorize)
    {
        Require(ValidEvent(@event), "Invalid event envelope.");
        return RunWithLifetime(instanceId, async (context,_) =>
        {
            if(authorize is not null&&!await authorize(ct))throw PluginErrors.Conflict("Reviewed event authority changed.");
            var subscriptions = CheckSubscriptions(await _plugin.SubscriptionsAsync(context, ct));
            Require(subscriptions.Contains(new EventSubscription(@event.Type, @event.SchemaVersion)), "Handler is not subscribed to this event.");
            // Subscriptions are plugin code, so check the application authority again
            // before invoking the actual event handler; no external action is executed.
            if(authorize is not null&&!await authorize(ct))throw PluginErrors.Conflict("Reviewed event authority changed.");
            var result = await _plugin.HandleAsync(@event, context, ct);
            Require(result?.Actions is { Count: <= 8 } && result.Actions.All(a => a is not null &&
                Enum.IsDefined(a.Kind) && Token(a.SubjectId) && (a.SubjectId == @event.ResourceId || a.SubjectId == @event.WorkId)) &&
                result.Actions.Distinct().Count() == result.Actions.Count, "Handler requested an action outside its permitted subject.");
            if(authorize is not null&&!await authorize(ct))throw PluginErrors.Conflict("Reviewed event authority changed.");
            return new EventHandlerResult(result!.Actions.ToArray());
        }, ct, expectedRevision: expectedRevision,stateProof:stateProof);
    }
}

// Nonseekable, nonwritable, bounded read lease. It never allows a provider to obtain
// the underlying file stream. Disposing it releases the caller's authorized stream.
internal sealed class PluginReadOnlyStream(Stream inner, long remaining, bool exact = false) : Stream
{
    private long _left = remaining;
    private int _disposed;
    private bool _endChecked;
    public override bool CanRead => _disposed == 0 && inner.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    private int Bound(int length) { ObjectDisposedException.ThrowIf(_disposed != 0, this); return (int)Math.Min(length, _left); }
    private int Consume(int read, int requested)
    {
        if (exact && requested != 0 && read == 0 && _left > 0) throw new IOException("Staged content ended before the verified range.");
        _left -= read; return read;
    }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer)
    {
        var count = Bound(buffer.Length);
        if(count==0)
        {
            if(exact && buffer.Length>0 && !_endChecked)
            {
                if(inner.Read(buffer[..1])!=0)throw new IOException("Staged content exceeds the verified range.");
                _endChecked=true;
            }
            return 0;
        }
        return Consume(inner.Read(buffer[..count]),count);
    }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var count = Bound(buffer.Length);
        if(count==0)
        {
            if(exact && buffer.Length>0 && !_endChecked)
            {
                if(await inner.ReadAsync(buffer[..1],ct)!=0)throw new IOException("Staged content exceeds the verified range.");
                _endChecked=true;
            }
            return 0;
        }
        return Consume(await inner.ReadAsync(buffer[..count],ct),count);
    }
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0) inner.Dispose();
        base.Dispose(disposing);
    }
    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) await inner.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}
