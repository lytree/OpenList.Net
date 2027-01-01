using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

internal sealed record GraphOwnershipInput(long TargetLibraryId, long ExpectedOwnershipRevision);
internal sealed record GraphOwnershipConfirm(Guid PreviewId, Guid RequestId);

internal static partial class ResourceGraphManagementEndpoints
{
    private static readonly MemoryCache OwnershipPlans = new(new MemoryCacheOptions { SizeLimit = 64 });
    private sealed record TransferState(long ItemId, long LegacyLibraryId, long Revision,
        TargetSnapshot From, TargetSnapshot To, GraphMembershipState FromMembership, GraphMembershipState ToMembership);
    private sealed record TransferPlan(TransferState State, ContentPlaybackAuthProof Auth, long ActorId,
        DateTimeOffset ExpiresAt, long StartStamp);

    private static async Task<(MediaItem Item, MediaWorkOwnership Work)?> CurrentTransferWorkAsync(
        OpenListDbContext db, long id, CancellationToken ct)
    {
        var item = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        var work = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleOrDefaultAsync(x => x.ItemId == id, ct);
        if (item == null || !DirectoryWork.IsDirectory(item) || item.AdditionalReadOnly || item.SourceRootDraftId != null ||
            work == null || work.Archived || work.PrimaryLibraryId is not long primary ||
            await ProtectedAsync(db, item.LibraryId, ct) || await ProtectedAsync(db, primary, ct)) return null;
        return await db.Set<MediaLibraryItemLink>().AsNoTracking().AnyAsync(x => x.ItemId == id &&
            x.LibraryId == primary && x.Status == "included", ct) ? (item, work) : null;
    }

    private static bool SameTransferState(TransferState a, TransferState b) =>
        a.ItemId == b.ItemId && a.LegacyLibraryId == b.LegacyLibraryId && a.Revision == b.Revision &&
        a.From == b.From && a.To == b.To &&
        ResourceGraphFoundation.SameMembershipState(a.FromMembership, b.FromMembership) &&
        ResourceGraphFoundation.SameMembershipState(a.ToMembership, b.ToMembership);

    private static async Task<TransferState?> CaptureTransferAsync(OpenListDbContext db, MountService mount,
        long id, long from, long to, long revision, CancellationToken ct)
    {
        var current = await CurrentTransferWorkAsync(db, id, ct);
        if (current == null || current.Value.Work.PrimaryLibraryId != from ||
            current.Value.Work.Revision != revision || from == to ||
            from != current.Value.Item.LibraryId && to != current.Value.Item.LibraryId)
            return null;
        var legacy = await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(x => x.Id == current.Value.Item.LibraryId, ct);
        var fromSnapshot = await CaptureTargetAsync(from, db, mount, ct);
        var toSnapshot = await CaptureTargetAsync(to, db, mount, ct);
        if (legacy == null || fromSnapshot == null || toSnapshot == null ||
            legacy.Private && (!fromSnapshot.Private || !toSnapshot.Private) ||
            fromSnapshot.Private && !toSnapshot.Private && to != legacy.Id) return null;
        var foundation = new ResourceGraphFoundation(db);
        var old = await foundation.ReadMembershipStateAsync(id, from, ct);
        var next = await foundation.ReadMembershipStateAsync(id, to, ct);
        if (old?.Status != "included" || next?.Status != "included") return null;
        return new TransferState(id, legacy.Id, revision, fromSnapshot, toSnapshot, old, next);
    }

    private static async Task<Resp<object>> OwnershipTransferPreviewAsync(long id, GraphOwnershipInput input,
        HttpContext http, OpenListDbContext db, IOperationMaintenanceGate gate, MountService mount, TimeProvider clock)
    {
        NoCache(http);
        if (!Enabled(http) || !OperatingSystem.IsWindows()) return Fail("resource_graph_writes_closed", 403);
        if (id <= 0 || input.TargetLibraryId <= 0 || input.ExpectedOwnershipRevision <= 0)
            return Fail("resource_graph_invalid", 400);
        var ct = http.RequestAborted;
        var auth = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
        if (auth == null || auth.Value.Actor.Id <= 0) return Fail("resource_graph_unauthorized", 403);
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        if (roots == null) return Fail("resource_graph_busy");
        var current = await CurrentTransferWorkAsync(db, id, ct);
        if (current == null || current.Value.Work.PrimaryLibraryId is not long from)
            return Fail("resource_graph_owner_changed");
        var to = input.TargetLibraryId;
        if (from == to || current.Value.Work.Revision != input.ExpectedOwnershipRevision)
            return Fail("resource_graph_owner_changed");
        if (from != current.Value.Item.LibraryId && to != current.Value.Item.LibraryId)
            return Fail("resource_graph_transfer_frozen");
        using var first = MediaLibraryLease.TryAcquire(db, Math.Min(from, to));
        using var second = first == null ? null : MediaLibraryLease.TryAcquire(db, Math.Max(from, to));
        if (second == null) return Fail("resource_graph_busy");
        TransferState? state;
        try { state = await CaptureTransferAsync(db, mount, id, from, to, input.ExpectedOwnershipRevision, ct); }
        catch (InvalidOperationException) { return Fail("resource_graph_membership_changed"); }
        if (state == null) return Fail("resource_graph_target_unverified");
        var fresh = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
        if (fresh?.Proof != auth.Value.Proof) return Fail("resource_graph_session_changed", 403);
        var previewId = Guid.NewGuid();
        var expiry = clock.GetUtcNow().Add(Lifetime);
        OwnershipPlans.Set(previewId, new TransferPlan(state, auth.Value.Proof, auth.Value.Actor.Id, expiry, clock.GetTimestamp()),
            new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(Lifetime));
        return Success(new { previewId, expiresAt = expiry, itemId = id, state.LegacyLibraryId,
            fromLibraryId = from, fromLibraryName = state.From.Name, targetLibraryId = to, targetLibraryName = state.To.Name,
            ownershipRevision = state.Revision, targetPlannedSourceCount = state.ToMembership.Sources.Count(x => x.Status == "included"),
            operation = "shadow_transfer", visibility = "shadow_only", productionAuthorityUnchanged = true,
            consumerStatus = to == state.LegacyLibraryId ? "legacy_authority" : "shadow_only_not_migrated" });
    }

    private static async Task<Resp<object>> OwnershipTransferConfirmAsync(long id, GraphOwnershipConfirm input,
        HttpContext http, OpenListDbContext db, IOperationMaintenanceGate gate, MountService mount, TimeProvider clock)
    {
        NoCache(http);
        if (!Enabled(http) || !OperatingSystem.IsWindows()) return Fail("resource_graph_writes_closed", 403);
        if (id <= 0 || input.PreviewId == Guid.Empty || input.RequestId == Guid.Empty)
            return Fail("resource_graph_invalid", 400);
        var ct = http.RequestAborted;
        var auth = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
        if (auth == null || auth.Value.Actor.Id <= 0) return Fail("resource_graph_unauthorized", 403);
        var binding = new GraphReceiptBinding(input.PreviewId, auth.Value.Proof.TokenDigest,
            auth.Value.Proof.ActorDigest, "ownership_transfer", id);
        var graph = new ResourceGraphFoundation(db);
        try
        {
            if (await graph.ReplayApiReceiptAsync<OwnershipTransferResult>(input.RequestId, auth.Value.Actor.Id, binding, ct) is { } replay)
            {
                var current = await CurrentTransferWorkAsync(db, id, ct);
                if (current == null || current.Value.Item.LibraryId != replay.LegacyLibraryId ||
                    current.Value.Work.Revision != replay.OwnershipRevision ||
                    current.Value.Work.PrimaryLibraryId != replay.PrimaryLibraryId)
                    return Fail("resource_graph_receipt_review_required");
                return Success(replay);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException)
        { return Fail("resource_graph_request_conflict"); }
        if (!OwnershipPlans.TryGetValue(input.PreviewId, out TransferPlan? plan) || plan == null ||
            plan.ActorId != auth.Value.Actor.Id || plan.Auth != auth.Value.Proof || plan.State.ItemId != id ||
            clock.GetUtcNow() >= plan.ExpiresAt || clock.GetTimestamp() < plan.StartStamp ||
            clock.GetElapsedTime(plan.StartStamp) >= Lifetime)
            return Fail("resource_graph_preview_changed");
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        var old = plan.State;
        using var first = roots == null ? null : MediaLibraryLease.TryAcquire(db, Math.Min(old.From.LibraryId, old.To.LibraryId));
        using var second = first == null ? null : MediaLibraryLease.TryAcquire(db, Math.Max(old.From.LibraryId, old.To.LibraryId));
        if (second == null) return Fail("resource_graph_busy", 503);
        TransferState? state;
        try { state = await CaptureTransferAsync(db, mount, id, old.From.LibraryId, old.To.LibraryId, old.Revision, ct); }
        catch (InvalidOperationException) { return Fail("resource_graph_membership_changed"); }
        if (state == null || !SameTransferState(old, state)) return Fail("resource_graph_confirmation_changed");
        var fresh = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
        if (fresh?.Proof != auth.Value.Proof) return Fail("resource_graph_session_changed", 403);
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(state)));
        try
        {
            var result = await graph.ConfirmShadowOwnershipTransferAsync(new ConfirmShadowOwnershipTransfer(
                input.RequestId, auth.Value.Actor.Id, id, state.Revision, state.LegacyLibraryId, state.From.LibraryId,
                state.To.LibraryId, state.FromMembership, state.ToMembership, binding, digest), ct);
            OwnershipPlans.Remove(input.PreviewId);
            return Success(result);
        }
        catch (DbUpdateConcurrencyException) { return Fail("resource_graph_confirmation_changed"); }
        catch (Exception ex) when (ex is InvalidOperationException or DbUpdateException or IOException or TimeoutException)
        { return Fail("resource_graph_outcome_unknown", 503); }
    }
}
