using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

internal static partial class ResourceGraphManagementEndpoints
{
    private static readonly MemoryCache RemovalPlans = new(new MemoryCacheOptions { SizeLimit = 64 });
    private sealed record RemovalPlan(long ItemId, long OwnerRevision, long PrimaryLibraryId,
        string PrimaryIdentity, long PrimaryVersion, long TargetLibraryId, GraphMembershipState Existing,
        ContentPlaybackAuthProof Auth, long ActorId, DateTimeOffset ExpiresAt, long StartStamp);

    // Removal revokes only a planned shadow relationship. It never consults or
    // modifies the target's physical path; an unavailable target can still be removed.
    private static async Task<Resp<object>> MembershipRemovalPreviewAsync(long id, GraphMembershipInput input,
        HttpContext http, OpenListDbContext db, IOperationMaintenanceGate gate, TimeProvider clock)
    {
        if (id <= 0 || input.LibraryId <= 0 || input.FileIds is not { Length: 0 })
            return Fail("resource_graph_invalid", 400);
        var ct = http.RequestAborted;
        var auth = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
        if (auth == null || auth.Value.Actor.Id <= 0) return Fail("resource_graph_unauthorized", 403);
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        if (roots == null) return Fail("resource_graph_busy");
        var work = await CurrentWorkAsync(db, id, ct);
        if (work?.PrimaryLibraryId is not long primaryId) return Fail("resource_graph_owner_changed");
        if (input.LibraryId == primaryId) return Fail("resource_graph_primary_remove_requires_transfer");
        using var first = MediaLibraryLease.TryAcquire(db, Math.Min(primaryId, input.LibraryId));
        using var second = first == null ? null : MediaLibraryLease.TryAcquire(db, Math.Max(primaryId, input.LibraryId));
        if (second == null) return Fail("resource_graph_busy");
        var primary = await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(x => x.Id == primaryId, ct);
        if (primary == null || !MediaRootPath.HasValidIdentity(primary.RootIdentity, primary.RootVersion))
            return Fail("resource_graph_owner_changed");
        var graph = new ResourceGraphFoundation(db);
        GraphMembershipState? existing;
        try { existing = await graph.ReadMembershipStateAsync(id, input.LibraryId, ct); }
        catch (InvalidOperationException) { return Fail("resource_graph_membership_changed"); }
        if (existing?.Status != "included") return Fail("resource_graph_membership_changed");
        var target = await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(x => x.Id == input.LibraryId, ct);
        var fresh = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
        if (fresh?.Proof != auth.Value.Proof) return Fail("resource_graph_session_changed", 403);
        var previewId = Guid.NewGuid();
        var expiry = clock.GetUtcNow().Add(Lifetime);
        RemovalPlans.Set(previewId, new RemovalPlan(id, work.Revision, primaryId, primary.RootIdentity, primary.RootVersion,
            input.LibraryId, existing, auth.Value.Proof, auth.Value.Actor.Id, expiry, clock.GetTimestamp()),
            new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(Lifetime));
        return Success(new { previewId, expiresAt = expiry, itemId = id, ownershipRevision = work.Revision,
            operation = "remove", primaryLibraryId = primaryId, primaryLibraryName = primary.Name,
            targetLibraryId = input.LibraryId, targetLibraryName = target?.Name ?? "#" + input.LibraryId,
            targetPrivate = target?.Private, sources = Array.Empty<object>(), mode = "remove",
            plannedSourceCount = existing.Sources.Count(x => x.Status == "included"), visibility = "shadow_only" });
    }

    private static async Task<Resp<object>> MembershipRemovalConfirmAsync(long id, GraphMembershipConfirm input,
        HttpContext http, OpenListDbContext db, IOperationMaintenanceGate gate, TimeProvider clock)
    {
        if (id <= 0 || input.PreviewId == Guid.Empty || input.RequestId == Guid.Empty)
            return Fail("resource_graph_invalid", 400);
        var ct = http.RequestAborted;
        var auth = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
        if (auth == null || auth.Value.Actor.Id <= 0) return Fail("resource_graph_unauthorized", 403);
        var binding = new GraphReceiptBinding(input.PreviewId, auth.Value.Proof.TokenDigest, auth.Value.Proof.ActorDigest,
            "membership_remove", id);
        var graph = new ResourceGraphFoundation(db);
        try
        {
            if (await graph.ReplayApiReceiptAsync<MembershipRemovalResult>(input.RequestId, auth.Value.Actor.Id, binding, ct) is { } replay)
                return await CurrentWorkAsync(db, id, ct) == null ? Fail("resource_graph_receipt_review_required") : Success(replay);
        }
        catch (InvalidOperationException) { return Fail("resource_graph_request_conflict"); }
        if (!RemovalPlans.TryGetValue(input.PreviewId, out RemovalPlan? plan) || plan == null ||
            plan.ActorId != auth.Value.Actor.Id || plan.Auth != auth.Value.Proof || plan.ItemId != id ||
            clock.GetUtcNow() >= plan.ExpiresAt || clock.GetTimestamp() < plan.StartStamp ||
            clock.GetElapsedTime(plan.StartStamp) >= Lifetime)
            return Fail("resource_graph_preview_changed");
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var first = roots == null ? null : MediaLibraryLease.TryAcquire(db, Math.Min(plan.PrimaryLibraryId, plan.TargetLibraryId));
        using var second = first == null ? null : MediaLibraryLease.TryAcquire(db, Math.Max(plan.PrimaryLibraryId, plan.TargetLibraryId));
        if (second == null) return Fail("resource_graph_busy", 503);
        var work = await CurrentWorkAsync(db, id, ct);
        var primary = await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(x => x.Id == plan.PrimaryLibraryId, ct);
        if (work == null || primary == null || work.Revision != plan.OwnerRevision ||
            work.PrimaryLibraryId != plan.PrimaryLibraryId || primary.RootIdentity != plan.PrimaryIdentity ||
            primary.RootVersion != plan.PrimaryVersion)
            return Fail("resource_graph_owner_changed");
        GraphMembershipState? existing;
        try { existing = await graph.ReadMembershipStateAsync(id, plan.TargetLibraryId, ct); }
        catch (InvalidOperationException) { return Fail("resource_graph_membership_changed"); }
        if (!ResourceGraphFoundation.SameMembershipState(existing, plan.Existing))
            return Fail("resource_graph_membership_changed");
        var fresh = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
        if (fresh?.Proof != auth.Value.Proof) return Fail("resource_graph_session_changed", 403);
        var evidence = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        { plan.ItemId, plan.OwnerRevision, plan.PrimaryLibraryId, plan.PrimaryIdentity, plan.PrimaryVersion, plan.TargetLibraryId, plan.Existing })));
        try
        {
            var result = await graph.ConfirmMembershipRemovalAsync(new ConfirmMembershipRemoval(input.RequestId, auth.Value.Actor.Id,
                id, work.Revision, plan.TargetLibraryId, plan.Existing.Revision, plan.Existing.Sources, binding, evidence), ct);
            RemovalPlans.Remove(input.PreviewId);
            return Success(result);
        }
        catch (DbUpdateConcurrencyException) { return Fail("resource_graph_confirmation_changed"); }
        catch (Exception ex) when (ex is InvalidOperationException or DbUpdateException or IOException or TimeoutException)
        { return Fail("resource_graph_outcome_unknown", 503); }
    }
}
