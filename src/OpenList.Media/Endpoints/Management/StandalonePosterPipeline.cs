using System.Security.Cryptography;
using OpenList.Infrastructure.Services;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// B1.1b: synthetic-only transport. No production adapter, URI, path, SDK
// ticket, credentials, byte stream, route, database or grant is exposed here.
internal sealed record StandalonePosterDescriptorQuery(string Kind, string Source, string ExternalId,
    StandaloneProviderHostStamp Host, string ChainDigest, string SnapshotDigest);
internal sealed record StandalonePosterDescriptor(Guid Id, StandalonePosterDescriptorQuery Query, string DetailDigest);
internal sealed record StandalonePosterSyntheticBuffer(StandalonePosterDescriptor Descriptor, string ContentType,
    string SourceSha256, byte[] Bytes);
internal interface IStandalonePosterSyntheticTransport
{
    Task<StandalonePosterDescriptor?> DescribeAsync(StandalonePosterDescriptorQuery query, CancellationToken ct);
    Task<StandalonePosterSyntheticBuffer?> FetchSyntheticAsync(StandalonePosterDescriptor descriptor, CancellationToken ct);
}
internal sealed record StandalonePosterApproval(Guid PreviewNonce, Guid DescriptorId, string Kind, bool Approved);

internal sealed partial class StandalonePosterPipeline
{
    private readonly StandalonePosterRuntime runtime;
    private readonly StandalonePosterAuthorityCapture capture;
    private readonly IStandalonePosterSyntheticTransport transport;
    private readonly TimeProvider clock;
    internal StandalonePosterPipeline(StandalonePosterRuntime runtime, StandalonePosterAuthorityCapture capture,
        IStandalonePosterSyntheticTransport transport, TimeProvider clock)
    {
        this.runtime = runtime; this.capture = capture; this.transport = transport; this.clock = clock;
    }
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan OperationBudget = TimeSpan.FromSeconds(15);
    private readonly object marker = new();
    private readonly SemaphoreSlim serial = new(1, 1);
    private static bool Digest(string? value) => MediaRootCoverageProof.ValidDigest(value);

    internal sealed class Preview(object owner, StandalonePosterAuthorityStamp authority, StandalonePosterDescriptor descriptor,
        DateTimeOffset expiresAt, long startStamp)
    {
        private int consumed;
        internal StandalonePosterAuthorityStamp Authority { get; } = authority;
        internal StandalonePosterDescriptor Descriptor { get; } = descriptor;
        internal Guid Nonce { get; } = Guid.NewGuid();
        internal DateTimeOffset ExpiresAt { get; } = expiresAt;
        internal long StartStamp { get; } = startStamp;
        internal bool BelongsTo(object candidate) => ReferenceEquals(owner, candidate);
        internal bool TryConsume() => Interlocked.Exchange(ref consumed, 1) == 0;
    }

    // Not a permission or a durable receipt. Own clean bytes only; callers
    // cannot mutate them through a reference to the fake provider's buffer.
    internal sealed class Candidate
    {
        private readonly byte[] clean;
        internal Candidate(StandalonePosterPngValidation.Sanitized value)
        {
            clean = (byte[])value.CanonicalBytes.Clone();
            Width = value.Width; Height = value.Height; Channels = value.Channels;
            SourceSha256 = value.SourceSha256; CanonicalSha256 = value.CanonicalSha256;
        }
        internal int Width { get; }
        internal int Height { get; }
        internal int Channels { get; }
        internal int ByteLength => clean.Length;
        internal string SourceSha256 { get; }
        internal string CanonicalSha256 { get; }
        internal byte[] CopyCanonicalBytes() => (byte[])clean.Clone();
    }

    private bool Alive(long start, DateTimeOffset expires, TimeSpan budget)
    {
        var now = clock.GetTimestamp();
        return clock.GetUtcNow() < expires && now >= start && clock.GetElapsedTime(start, now) < budget;
    }

    private async Task<StandalonePosterAuthorityStamp?> CurrentAsync(StandalonePosterRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!runtime.IsolatedEnabled || runtime.AdminUserId <= 0 || request.Kind != "poster") return null;
        var stamp = await capture.CaptureAsync(request, ct);
        return stamp != null && stamp.ActorId == runtime.AdminUserId && stamp.Request == request &&
            stamp.Work.ItemId == request.ItemId && stamp.Work.LibraryId == request.LibraryId && stamp.Work.Revision == request.ItemRevision &&
            stamp.RestoreGeneration != Guid.Empty && stamp.TextOperationId != Guid.Empty && stamp.TextRequestId != Guid.Empty &&
            Digest(stamp.ChainDigest) && Digest(stamp.SnapshotDigest) ? stamp : null;
    }
    private async Task<bool> StillCurrent(StandalonePosterAuthorityStamp stamp, CancellationToken ct)
        => await CurrentAsync(stamp.Request, ct) == stamp;
    private static StandalonePosterDescriptorQuery Query(StandalonePosterAuthorityStamp stamp)
        => new("poster", stamp.Request.Source, stamp.ExternalId, stamp.Host, stamp.ChainDigest, stamp.SnapshotDigest);
    private static bool Exact(StandalonePosterDescriptor? value, StandalonePosterDescriptorQuery query)
        => value != null && value.Id != Guid.Empty && value.Query == query && query.Kind == "poster" && Digest(value.DetailDigest);

    internal async Task<Preview?> PrepareAsync(StandalonePosterRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!runtime.IsolatedEnabled || request.Kind != "poster" || !await serial.WaitAsync(0, ct)) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(OperationBudget);
        var cancel = timeout.Token;
        var start = clock.GetTimestamp(); var expires = clock.GetUtcNow() + OperationBudget;
        try
        {
            var stamp = await CurrentAsync(request, cancel);
            if (stamp == null || !Alive(start, expires, OperationBudget)) return null;
            var query = Query(stamp);
            var descriptor = await transport.DescribeAsync(query, cancel);
            if (!Exact(descriptor, query) || !Alive(start, expires, OperationBudget) || !await StillCurrent(stamp, cancel) ||
                !Alive(start, expires, OperationBudget)) return null;
            cancel.ThrowIfCancellationRequested();
            // Descriptor-only. No bytes or text-provider call at prepare time.
            return new(marker, stamp, descriptor!, clock.GetUtcNow() + Lifetime, clock.GetTimestamp());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException or TimeoutException) { return null; }
        finally { serial.Release(); }
    }

    internal async Task<Candidate?> ConfirmAsync(Preview preview, StandalonePosterApproval approval, CancellationToken ct = default)
    {
        if (!preview.BelongsTo(marker) || !preview.TryConsume()) return null;
        // Even invalid/cancelled attempts consume the own one-time approval;
        // another pipeline cannot consume a preview it does not own.
        ct.ThrowIfCancellationRequested();
        if (!runtime.IsolatedEnabled || !approval.Approved || approval.Kind != "poster" ||
            approval.PreviewNonce != preview.Nonce || approval.DescriptorId != preview.Descriptor.Id ||
            !Alive(preview.StartStamp, preview.ExpiresAt, Lifetime) || !await serial.WaitAsync(0, ct)) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(OperationBudget);
        var cancel = timeout.Token;
        var start = clock.GetTimestamp(); var expires = clock.GetUtcNow() + OperationBudget;
        bool Timely() => Alive(start, expires, OperationBudget) && Alive(preview.StartStamp, preview.ExpiresAt, Lifetime);
        try
        {
            var stamp = preview.Authority;
            if (!Timely() || !await StillCurrent(stamp, cancel) || !Timely()) return null;
            var query = Query(stamp);
            var fresh = await transport.DescribeAsync(query, cancel);
            if (!Exact(fresh, query) || fresh != preview.Descriptor || !Timely() || !await StillCurrent(stamp, cancel) || !Timely()) return null;
            cancel.ThrowIfCancellationRequested();
            // Exactly one bounded synthetic fetch, after independent explicit
            // approval and exact fresh detail. Real dispatch is not implemented.
            var incoming = await transport.FetchSyntheticAsync(fresh!, cancel);
            if (!Timely() || incoming == null || incoming.Descriptor != fresh || incoming.ContentType != "image/png" ||
                !Digest(incoming.SourceSha256) || incoming.Bytes is not { Length: > 0 and <= StandalonePosterPngValidation.MaxInputBytes }) return null;
            byte[] owned = (byte[])incoming.Bytes.Clone();
            if (Convert.ToHexString(SHA256.HashData(owned)) != incoming.SourceSha256 || !await StillCurrent(stamp, cancel) || !Timely()) return null;
            var validated = StandalonePosterPngValidation.Verify(owned, incoming.ContentType, clock, cancel);
            if (validated == null || validated.SourceSha256 != incoming.SourceSha256 || !Timely() ||
                !await StillCurrent(stamp, cancel) || !Timely()) return null;
            cancel.ThrowIfCancellationRequested();
            // No durable replay or asset write. B1.2 must independently prove
            // intent/receipt before any non-synthetic dispatch; do not reuse this
            // in-memory candidate as authority for a persistent row or read.
            return new(validated);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException or TimeoutException) { return null; }
        finally { serial.Release(); }
    }
}
