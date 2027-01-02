using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// B1.3c1 only: a proposed, explicit NEW read approval. No confirmation,
// BLOB read, shipping API/DI, durable permission, or object/source grant.
// Historic scope/host attestations remain evidence, not the new permission.
internal sealed record StandalonePosterReadApprovalRuntime(bool IsolatedEnabled = false, long AdminUserId = 0);
internal sealed record StandalonePosterReadPreview(Guid Nonce, long LibraryId, long ItemId, long TextRevision,
    long AssetRevision, string Kind, DateTimeOffset ExpiresAt);

// Metadata-only projection. ActualLength is SQL length(Bytes), not Bytes.
internal sealed record StandalonePosterReadObjectStamp(Guid OperationId, Guid RequestId, int Version, long ActorId,
    long LibraryId, long ItemId, long TextRevision, long TextHistoryRevision, long OwnershipRevision,
    long MembershipRevision, long PolicyRevision, string Kind, string SourceAlias, string ExternalId,
    Guid TextOperationId, Guid TextRequestId, string ChainDigest, string SnapshotDigest, string ScopeDigest,
    string HostDigest, string DescriptorDigest, string ApprovalDigest, int Phase, long AssetRevision,
    string SourceSha256, string CanonicalSha256, int ByteLength, int Width, int Height, int Channels,
    string ContentType, DateTimeOffset RecordedAt, int ActualLength)
{
    internal static StandalonePosterReadObjectStamp? Expected(StandalonePosterEvent terminal) =>
        StandalonePosterEvidenceRules.Valid(terminal) && terminal.Phase == 2 && terminal.Status == "applied"
            ? new(terminal.OperationId, terminal.RequestId, terminal.Version, terminal.ActorId, terminal.LibraryId,
                terminal.ItemId, terminal.TextRevision, terminal.TextHistoryRevision, terminal.OwnershipRevision,
                terminal.MembershipRevision, terminal.PolicyRevision, terminal.Kind, terminal.SourceAlias, terminal.ExternalId,
                terminal.TextOperationId, terminal.TextRequestId, terminal.ChainDigest, terminal.SnapshotDigest,
                terminal.ScopeDigest, terminal.HostDigest, terminal.DescriptorDigest, terminal.ApprovalDigest,
                terminal.Phase, terminal.AssetRevision!.Value, terminal.SourceSha256!, terminal.CanonicalSha256!,
                terminal.ByteLength!.Value, terminal.Width!.Value, terminal.Height!.Value, terminal.Channels!.Value,
                "image/png", terminal.RecordedAt, terminal.ByteLength!.Value) : null;
}

internal sealed record StandalonePosterReadPrepareBinding(StandalonePosterAuthorityStamp Authority,
    string HistoricalPairDigest, StandalonePosterReadObjectStamp Object);

// Bounded, process-local *previews*, deliberately no public issuance/consume
// route; consumption alone does not authorize BLOB access. Do not log the binding.
internal sealed class StandalonePosterReadApprovalStore(TimeProvider clock)
{
    private sealed record Entry(StandalonePosterReadPreview Preview, StandalonePosterReadPrepareBinding Binding,
        DateTimeOffset IssuedAt, long Stamp);
    internal const int MaxEntries = 64;
    internal static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);
    private readonly object sync = new();
    private readonly Dictionary<Guid, Entry> entries = new();

    private bool Alive(Entry entry, DateTimeOffset now, long stamp) =>
        now >= entry.IssuedAt && now < entry.Preview.ExpiresAt && stamp >= entry.Stamp &&
        clock.GetElapsedTime(entry.Stamp, stamp) < Lifetime;
    private void Prune(DateTimeOffset now, long stamp)
    {
        foreach (var key in entries.Where(x => !Alive(x.Value, now, stamp)).Select(x => x.Key).ToArray())
            entries.Remove(key);
    }

    internal StandalonePosterReadPreview? Issue(StandalonePosterReadPrepareBinding binding)
    {
        lock (sync)
        {
            var now = clock.GetUtcNow(); var stamp = clock.GetTimestamp();
            Prune(now, stamp);
            if (entries.Count >= MaxEntries || entries.Values.Any(e => e.Binding == binding)) return null;
            var id = Guid.NewGuid();
            var o = binding.Object;
            var preview = new StandalonePosterReadPreview(id, o.LibraryId, o.ItemId, o.TextRevision, o.AssetRevision, o.Kind, now.Add(Lifetime));
            return entries.TryAdd(id, new(preview, binding, now, stamp)) ? preview : null;
        }
    }

    internal StandalonePosterReadPrepareBinding? Inspect(Guid nonce, long actor, ContentPlaybackAuthProof auth)
    {
        lock (sync)
        {
            Prune(clock.GetUtcNow(), clock.GetTimestamp());
            return entries.TryGetValue(nonce, out var entry) && entry.Binding.Authority.ActorId == actor &&
                entry.Binding.Authority.Auth == auth ? entry.Binding : null;
        }
    }

    // Only the authenticated issuing session can consume; even a mismatched
    // explicit selection is terminal once the same session attempts Confirm.
    // Nothing is persisted, replayed, or recovered after this removal.
    internal (StandalonePosterReadPrepareBinding Binding, Func<bool> StillLive)? Consume(Guid nonce, long actor, ContentPlaybackAuthProof auth)
    {
        lock (sync)
        {
            Prune(clock.GetUtcNow(), clock.GetTimestamp());
            if (!entries.TryGetValue(nonce, out var entry) || entry.Binding.Authority.ActorId != actor ||
                entry.Binding.Authority.Auth != auth) return null;
            entries.Remove(nonce);
            return (entry.Binding, () => Alive(entry, clock.GetUtcNow(), clock.GetTimestamp()));
        }
    }
    internal void Discard(Guid nonce, long actor, ContentPlaybackAuthProof auth)
    {
        lock (sync)
        {
            if (entries.TryGetValue(nonce, out var entry) && entry.Binding.Authority.ActorId == actor && entry.Binding.Authority.Auth == auth)
                entries.Remove(nonce);
        }
    }

    internal int Count
    {
        get { lock (sync) { Prune(clock.GetUtcNow(), clock.GetTimestamp()); return entries.Count; } }
    }
}

internal static partial class StandaloneWorkEndpoints
{
    private static bool ReadApprovalRequestAllowed(StandalonePosterReadApprovalRuntime approval,
        StandalonePosterRuntime poster, HttpContext http)
    {
        var site = http.Request.Headers["Sec-Fetch-Site"];
        return approval.IsolatedEnabled && poster.IsolatedEnabled && approval.AdminUserId > 0 &&
            approval.AdminUserId == poster.AdminUserId && HttpMethods.IsPost(http.Request.Method) &&
            http.Request.Query.Count == 0 && !http.Request.Headers.ContainsKey("Range") && !http.Request.Headers.ContainsKey("If-Range") &&
            (site.Count == 0 || site.Count == 1 && site[0] is ("same-origin" or "none")) && ContentPlaybackGrantEndpoints.Local(http);
    }

    internal static async Task<StandalonePosterReadPreview?> PrepareStandalonePosterReadApprovalAsync(
        StandalonePosterReadApprovalRuntime approval, StandalonePosterRuntime poster, HttpContext http,
        OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate, Func<StandaloneProviderHostStamp?> isolatedHost,
        StandalonePosterReadApprovalStore store, long libraryId, long itemId, long textRevision, long assetRevision, string kind)
    {
        if (!ReadApprovalRequestAllowed(approval, poster, http)) return null;
        var binding = await CaptureStandalonePosterReadPrepareAsync(approval, poster, http, db, mount, gate, isolatedHost,
            libraryId, itemId, textRevision, assetRevision, kind);
        if (binding == null || !TryRestoreGeneration(http, gate, out var current) || current != binding.Authority.RestoreGeneration)
            return null;
        // No response can authorize a BLOB: this only gives the user an
        // opaque proposal. A separately reviewed confirm must re-capture.
        return store.Issue(binding);
    }

    // Lifecycle probe is internal and boolean only, not a read grant or
    // a confirm/consume operation. Stale same-actor proposals are discarded.
    internal static async Task<bool> InspectStandalonePosterReadApprovalAsync(
        StandalonePosterReadApprovalRuntime approval, StandalonePosterRuntime poster, HttpContext http,
        OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate, Func<StandaloneProviderHostStamp?> isolatedHost,
        StandalonePosterReadApprovalStore store, Guid nonce)
    {
        if (!ReadApprovalRequestAllowed(approval, poster, http) || nonce == Guid.Empty) return false;
        var auth = await ManualAdminAsync(http, db);
        if (auth == null || auth.Value.Actor.Id != approval.AdminUserId) return false;
        var saved = store.Inspect(nonce, auth.Value.Actor.Id, auth.Value.Proof);
        if (saved == null) return false;
        var o = saved.Object;
        var fresh = await CaptureStandalonePosterReadPrepareAsync(approval, poster, http, db, mount, gate, isolatedHost,
            o.LibraryId, o.ItemId, o.TextRevision, o.AssetRevision, o.Kind);
        if (fresh == saved && TryRestoreGeneration(http, gate, out var generation) && generation == saved.Authority.RestoreGeneration &&
            store.Inspect(nonce, auth.Value.Actor.Id, auth.Value.Proof) == saved) return true;
        store.Discard(nonce, auth.Value.Actor.Id, auth.Value.Proof);
        return false;
    }

    private static async Task<StandalonePosterReadPrepareBinding?> CaptureStandalonePosterReadPrepareAsync(
        StandalonePosterReadApprovalRuntime approval, StandalonePosterRuntime poster, HttpContext http,
        OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate, Func<StandaloneProviderHostStamp?> isolatedHost,
        long libraryId, long itemId, long textRevision, long assetRevision, string kind)
    {
        if (libraryId <= 0 || itemId <= 0 || textRevision is < 2 or > 130 || assetRevision != 1 || kind != "poster" ||
            !ReadApprovalRequestAllowed(approval, poster, http)) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        try
        {
            var auth = await ManualAdminAsync(http, db);
            if (auth == null || auth.Value.Actor.Id != approval.AdminUserId) return null;
            using var permit = gate.TryEnterBackgroundOperation();
            using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
            using var lib = roots == null ? null : MediaLibraryLease.TryAcquire(db, libraryId);
            if (lib == null || await LibraryAsync(db, auth.Value.Actor.Id, libraryId, ct) == null ||
                !await VisibleAdminWorks(db, libraryId).AnyAsync(i => i.Id == itemId && i.Revision == textRevision, ct)) return null;
            var events = db.Set<StandalonePosterEvent>().AsNoTracking();
            var pair = await events.Where(e => e.ItemId == itemId).OrderBy(e => e.Phase).Take(3).ToListAsync(ct);
            if (pair.Count != 2 || !StandalonePosterEvidenceRules.MatchingTerminal(pair[0], pair[1]) ||
                pair[1].Status != "applied" || pair[1].AssetRevision != assetRevision ||
                pair[0].ActorId != auth.Value.Actor.Id || pair[0].LibraryId != libraryId ||
                pair[0].TextRevision != textRevision || pair[0].Kind != kind || pair[0].OperationId == pair[0].RequestId) return null;
            var intent = pair[0]; var terminal = pair[1];
            var request = new StandalonePosterRequest(libraryId, itemId, textRevision, intent.PolicyRevision, intent.SourceAlias, kind);
            var current = await CaptureStandalonePosterHeldAsync(poster, http, db, mount, gate, isolatedHost, request, ct);
            if (current == null || current.Auth != auth.Value.Proof || !HistoricalPosterReadBinding(intent, current)) return null;
            var expected = StandalonePosterReadObjectStamp.Expected(terminal);
            if (expected == null || await PosterCrossActionCollisionCoreAsync(db, intent.OperationId, intent.RequestId, ct) ||
                !await StandalonePosterBudgetAsync(db, libraryId, 0, ct)) return null;
            var objects = db.Set<StandalonePosterObject>().AsNoTracking().Where(o =>
                o.ItemId == itemId || o.OperationId == intent.OperationId || o.OperationId == intent.RequestId ||
                o.RequestId == intent.OperationId || o.RequestId == intent.RequestId);
            var projection = objects.Select(o => new StandalonePosterReadObjectStamp(o.OperationId, o.RequestId, o.Version,
                o.ActorId, o.LibraryId, o.ItemId, o.TextRevision, o.TextHistoryRevision, o.OwnershipRevision, o.MembershipRevision,
                o.PolicyRevision, o.Kind, o.SourceAlias, o.ExternalId, o.TextOperationId, o.TextRequestId, o.ChainDigest, o.SnapshotDigest,
                o.ScopeDigest, o.HostDigest, o.DescriptorDigest, o.ApprovalDigest, o.Phase, o.AssetRevision, o.SourceSha256,
                o.CanonicalSha256, o.ByteLength, o.Width, o.Height, o.Channels, o.ContentType, o.RecordedAt, o.Bytes.Length));
            var rows = await projection.Take(2).ToListAsync(ct);
            if (rows.Count != 1 || rows[0] != expected || !rows[0].RecordedAt.EqualsExact(expected.RecordedAt)) return null;
            var again = await events.Where(e => e.ItemId == itemId || e.OperationId == intent.OperationId ||
                e.OperationId == intent.RequestId || e.RequestId == intent.OperationId || e.RequestId == intent.RequestId)
                .OrderBy(e => e.Phase).Take(3).ToListAsync(ct);
            var digest = ManualDigest(pair);
            if (again.Count != 2 || !StandalonePosterEvidenceRules.MatchingTerminal(again[0], again[1]) || ManualDigest(again) != digest ||
                await PosterCrossActionCollisionCoreAsync(db, intent.OperationId, intent.RequestId, ct) ||
                !await StandalonePosterBudgetAsync(db, libraryId, 0, ct)) return null;
            var second = await projection.Take(2).ToListAsync(ct);
            if (second.Count != 1 || second[0] != expected || !second[0].RecordedAt.EqualsExact(expected.RecordedAt) ||
                await CaptureStandalonePosterHeldAsync(poster, http, db, mount, gate, isolatedHost, request, ct) != current ||
                (await ManualAdminAsync(http, db))?.Proof != auth.Value.Proof) return null;
            ct.ThrowIfCancellationRequested();
            return new(current, digest, rows[0]);
        }
        catch (Exception ex) when (ex is OperationCanceledException or System.Data.Common.DbException or DbUpdateException or InvalidOperationException or JsonException)
        { return null; }
    }

    // Historical identity must match EXACTLY, but the old session/host/epoch
    // digest is not the new approval. The fresh complete authority stamp
    // above is what the bounded preview binds. No BLOB is loaded or returned.
    private static bool HistoricalPosterReadBinding(StandalonePosterEvent intent, StandalonePosterAuthorityStamp current) =>
        intent.ActorId == current.ActorId && intent.LibraryId == current.Request.LibraryId &&
        intent.ItemId == current.Request.ItemId && intent.TextRevision == current.Request.ItemRevision &&
        intent.TextHistoryRevision == current.HistoryRevision && intent.OwnershipRevision == current.OwnerRevision &&
        intent.MembershipRevision == current.MembershipRevision && intent.PolicyRevision == current.Request.PolicyRevision &&
        intent.Kind == current.Request.Kind && intent.SourceAlias == current.Request.Source && intent.ExternalId == current.ExternalId &&
        intent.TextOperationId == current.TextOperationId && intent.TextRequestId == current.TextRequestId &&
        intent.ChainDigest == current.ChainDigest && intent.SnapshotDigest == current.SnapshotDigest;
}