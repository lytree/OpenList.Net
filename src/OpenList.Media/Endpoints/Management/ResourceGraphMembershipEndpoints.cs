using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Win32.SafeHandles;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Media.Endpoints;

internal sealed record GraphMembershipInput(long LibraryId, long[]? FileIds, string Action = "include");
internal sealed record GraphMembershipConfirm(Guid PreviewId, Guid RequestId, string Action = "include");

internal static partial class ResourceGraphManagementEndpoints
{
    private static readonly MemoryCache MembershipPlans = new(new MemoryCacheOptions { SizeLimit = 64 });
    private const int MembershipSourceLimit = 16;

    private sealed record TargetSnapshot(long LibraryId, string Name, string Root, string Identity, long Version,
        bool Private, string ConfigurationDigest, string RuntimeDigest);
    private sealed record MembershipSource(SourceSnapshot Source, Guid ResourceId, Guid UnitId,
        long LinkRevision, long ResourceRevision, string OriginalEvidence);
    private sealed record MembershipPlan(long ItemId, long OwnerRevision, string Operation, GraphMembershipState? Existing, TargetSnapshot Primary, TargetSnapshot Target,
        MembershipSource[] Sources, ContentPlaybackAuthProof Auth, long ActorId, DateTimeOffset ExpiresAt, long StartStamp);

    private static async Task<MediaWorkOwnership?> CurrentWorkAsync(OpenListDbContext db, long id, CancellationToken ct)
    {
        var work = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleOrDefaultAsync(x => x.ItemId == id, ct);
        if (work?.PrimaryLibraryId is not long primary || work.Archived) return null;
        return await DirectoryWork.Query(db.MediaItems.IgnoreQueryFilters().AsNoTracking()).AnyAsync(x => x.Id == id && x.LibraryId == primary &&
            x.SourceRootDraftId == null, ct)
            && await db.Set<MediaLibraryItemLink>().AsNoTracking().AnyAsync(x => x.ItemId == id && x.LibraryId == primary &&
                x.Status == "included", ct) && !await ProtectedAsync(db, primary, ct) ? work : null;
    }

    private static async Task<Resp<object>> MembershipTargetsAsync(long id, HttpContext http, OpenListDbContext db)
    {
        NoCache(http);
        if (!Enabled(http) || !OperatingSystem.IsWindows()) return Fail("resource_graph_writes_closed", 403);
        var ct = http.RequestAborted;
        var auth = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
        if (auth == null || auth.Value.Actor.Id <= 0) return Fail("resource_graph_unauthorized", 403);
        var work = await CurrentWorkAsync(db, id, ct);
        if (work?.PrimaryLibraryId is not long primaryId) return Fail("resource_graph_owner_changed");
        var primary = await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(x => x.Id == primaryId, ct);
        if (primary == null) return Fail("resource_graph_owner_changed");
        var included = await db.Set<MediaLibraryItemLink>().AsNoTracking().Where(x => x.ItemId == id && x.Status == "included")
            .Select(x => x.LibraryId).Take(101).ToListAsync(ct);
        if (included.Count > 100) return Fail("resource_graph_limit");
        var libraries = await db.MediaLibraries.AsNoTracking().Where(x => !included.Contains(x.Id))
            .OrderBy(x => x.Name).ThenBy(x => x.Id).Take(101).ToListAsync(ct);
        if (libraries.Count > 100) return Fail("resource_graph_limit");
        var excluded = await db.Set<MediaLibraryItemLink>().AsNoTracking().Where(x => x.ItemId == id && x.Status == "excluded").Select(x => x.LibraryId).Take(101).ToArrayAsync(ct);
        if (excluded.Length > 100) return Fail("resource_graph_limit");
        var candidates = new List<object>();
        foreach (var library in libraries)
        {
            if (await ProtectedAsync(db, library.Id, ct)) continue;
            candidates.Add(new { libraryId = library.Id, library.Name, library.Private, reinclude = excluded.Contains(library.Id),
                reason = primary.Private && !library.Private ? "resource_graph_target_visibility_conflict" : null });
        }
        return Success(new { targets = candidates, visibility = "shadow_only", primaryLibraryId = primaryId });
    }

    private static async Task<TargetSnapshot?> CaptureTargetAsync(long id, OpenListDbContext db, MountService mount,
        CancellationToken ct)
    {
        var library = await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (library == null || !MediaRootPath.HasValidIdentity(library.RootIdentity, library.RootVersion) ||
            !MediaScanRootPlan.IsCanonicalPath(library.Path) || await ProtectedAsync(db, id, ct)) return null;
        var roots = await MediaActiveRootResolver.CaptureAsync(db, ct);
        if (!roots.OwnsForMutation(id, library.Path)) return null;
        var catalog = await MediaRootMountCatalog.LoadAsync(db, ct);
        if (catalog.DisabledBoundary(library.Path) != null ||
            await MediaRootReservations.OverlapsAsync(db, library.Path, ct, mount)) return null;
        var scope = mount.CaptureScope(library.Path, catalog.Enabled);
        if (scope.State != MountScopeStates.Ok || !MediaRootCoverageProof.ValidDigest(scope.ConfigurationDigest) ||
            !MediaRootCoverageProof.ValidDigest(scope.RuntimeDigest) ||
            mount.FindDriverForPath(library.Path)?.GetType().FullName != "OpenList.Drivers.Local.LocalDriver" ||
            !MediaCleanupService.NoLocalLink(mount, library.Path, true)) return null;
        try
        {
            if (!mount.Root.DirectoryExists(new UPath(library.Path)) ||
                mount.ValidateScope(scope, catalog.Enabled).State != MountScopeStates.Ok) return null;
            return new TargetSnapshot(id, library.Name, library.Path, library.RootIdentity, library.RootVersion,
                library.Private, scope.ConfigurationDigest!, scope.RuntimeDigest!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return null; }
    }

    private static async Task<MembershipSource[]?> CaptureMembershipSourcesAsync(long itemId, long[] fileIds,
        OpenListDbContext db, MountService mount, CancellationToken ct)
    {
        var service = new ResourceGraphFoundation(db);
        var sources = new List<MembershipSource>();
        foreach (var fileId in fileIds)
        {
            var current = await CaptureAsync(itemId, fileId, db, mount, ct);
            if (current == null) return null;
            var link = await db.Set<MediaFileResourceLink>().AsNoTracking().SingleOrDefaultAsync(x => x.FileId == fileId && x.ItemId == itemId, ct);
            if (link == null) return null;
            var resource = await db.Set<ResourceCatalogEntry>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == link.ResourceId, ct);
            if (resource == null || resource.Availability != "observed" || resource.StorageId != current.StorageId ||
                resource.StorageIdentity != current.StorageIdentity || resource.CurrentPath != current.Path || resource.Size != current.Size ||
                resource.ActivePathDigest == null) return null;
            string? evidence;
            try { evidence = await service.ReadConfirmedSourceEvidenceAsync(itemId, fileId, link.ResourceId, ct); }
            catch (JsonException) { return null; }
            // A path and file length are not proof of continuity with the original association.
            if (evidence == null || evidence != ObservationDigest(current)) return null;
            sources.Add(new MembershipSource(current, link.ResourceId, link.UnitId, link.Revision, resource.Revision, evidence));
        }
        return sources.ToArray();
    }

    private static string MembershipEvidence(MembershipPlan plan) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            plan.ItemId, plan.OwnerRevision, plan.Operation, plan.Existing,
            Primary = new { plan.Primary.LibraryId, plan.Primary.Identity, plan.Primary.Version, plan.Primary.Private },
            Target = new { plan.Target.LibraryId, plan.Target.Identity, plan.Target.Version, plan.Target.Private },
            Sources = plan.Sources.Select(s => new { s.Source.FileId, s.ResourceId, s.UnitId, s.LinkRevision, s.ResourceRevision, s.OriginalEvidence })
        })));

    private static async Task<Resp<object>> MembershipPreviewAsync(long id, GraphMembershipInput input, HttpContext http,
        OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate, TimeProvider clock)
    {
        NoCache(http);
        if (!Enabled(http) || !OperatingSystem.IsWindows()) return Fail("resource_graph_writes_closed", 403);
        if (input.Action == "remove") return await MembershipRemovalPreviewAsync(id, input, http, db, gate, clock);
        if (input.Action is not ("include" or "replace_sources")) return Fail("resource_graph_invalid", 400);
        if (id <= 0 || input.LibraryId <= 0 || input.FileIds == null || input.FileIds.Length > MembershipSourceLimit ||
            input.FileIds.Any(x => x <= 0) || input.FileIds.Distinct().Count() != input.FileIds.Length)
            return Fail("resource_graph_invalid", 400);
        var ids = input.FileIds.Order().ToArray();
        var ct = http.RequestAborted;
        var auth = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
        if (auth == null || auth.Value.Actor.Id <= 0) return Fail("resource_graph_unauthorized", 403);
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        if (roots == null) return Fail("resource_graph_busy");
        var work = await CurrentWorkAsync(db, id, ct);
        if (work?.PrimaryLibraryId is not long primaryId || primaryId == input.LibraryId) return Fail("resource_graph_owner_changed");
        var graph = new ResourceGraphFoundation(db);
        GraphMembershipState? existing;
        try { existing = await graph.ReadMembershipStateAsync(id, input.LibraryId, ct); }
        catch (InvalidOperationException) { return Fail("resource_graph_membership_changed"); }
        if (input.Action == "include" && existing?.Status == "included") return Fail("resource_graph_membership_exists");
        if (input.Action == "replace_sources" && existing?.Status != "included") return Fail("resource_graph_membership_changed");
        var operation = input.Action == "replace_sources" ? "replace_sources" : existing == null ? "include" : "reinclude";
        if (operation == "replace_sources" && ids.SequenceEqual(existing!.Sources.Where(x => x.Status == "included").Select(x => x.FileId)))
            return Fail("resource_graph_scope_unchanged");
        using var first = MediaLibraryLease.TryAcquire(db, Math.Min(primaryId, input.LibraryId));
        using var second = first == null ? null : MediaLibraryLease.TryAcquire(db, Math.Max(primaryId, input.LibraryId));
        if (second == null) return Fail("resource_graph_busy");
        var primary = await CaptureTargetAsync(primaryId, db, mount, ct);
        var target = await CaptureTargetAsync(input.LibraryId, db, mount, ct);
        if (primary == null || target == null) return Fail("resource_graph_target_unverified");
        if (primary.Private && !target.Private) return Fail("resource_graph_target_visibility_conflict");
        var sources = await CaptureMembershipSourcesAsync(id, ids, db, mount, ct);
        if (sources == null) return Fail("resource_graph_membership_source_unverified");
        var refreshedWork = await CurrentWorkAsync(db, id, ct);
        if (refreshedWork == null || refreshedWork.Revision != work.Revision ||
            refreshedWork.PrimaryLibraryId != primaryId || !ResourceGraphFoundation.SameMembershipState(existing, await graph.ReadMembershipStateAsync(id, input.LibraryId, ct)) ||
            await CaptureTargetAsync(primaryId, db, mount, ct) != primary ||
            await CaptureTargetAsync(input.LibraryId, db, mount, ct) != target) return Fail("resource_graph_owner_changed");
        var fresh = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
        if (fresh?.Proof != auth.Value.Proof) return Fail("resource_graph_session_changed", 403);
        var previewId = Guid.NewGuid();
        var expiry = clock.GetUtcNow().Add(Lifetime);
        MembershipPlans.Set(previewId, new MembershipPlan(id, work.Revision, operation, existing, primary, target, sources,
            auth.Value.Proof, auth.Value.Actor.Id, expiry, clock.GetTimestamp()),
            new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(Lifetime));
        return Success(new { previewId, expiresAt = expiry, itemId = id, ownershipRevision = work.Revision, operation,
            primaryLibraryId = primaryId, primaryLibraryName = primary.Name, targetLibraryId = target.LibraryId,
            targetLibraryName = target.Name, targetPrivate = target.Private,
            sources = sources.Select(x => new { fileId = x.Source.FileId, x.Source.Path, x.Source.Size }),
            mode = sources.Length == 0 ? "metadata_only" : "explicit_sources", visibility = "shadow_only" });
    }

    private static async Task<Resp<object>> MembershipConfirmAsync(long id, GraphMembershipConfirm input, HttpContext http,
        OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate, TimeProvider clock)
    {
        NoCache(http);
        if (!Enabled(http) || !OperatingSystem.IsWindows()) return Fail("resource_graph_writes_closed", 403);
        if (input.Action == "remove") return await MembershipRemovalConfirmAsync(id, input, http, db, gate, clock);
        if (input.Action is not ("include" or "replace_sources")) return Fail("resource_graph_invalid", 400);
        if (id <= 0 || input.PreviewId == Guid.Empty || input.RequestId == Guid.Empty) return Fail("resource_graph_invalid", 400);
        var ct = http.RequestAborted;
        var auth = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
        if (auth == null || auth.Value.Actor.Id <= 0) return Fail("resource_graph_unauthorized", 403);
        var binding = new GraphReceiptBinding(input.PreviewId, auth.Value.Proof.TokenDigest, auth.Value.Proof.ActorDigest, input.Action == "replace_sources" ? "membership_scope" : "membership", id);
        var graph = new ResourceGraphFoundation(db);
        try
        {
            if (await graph.ReplayApiReceiptAsync<MembershipResult>(input.RequestId, auth.Value.Actor.Id, binding, ct) is { } replay)
            {
                var replayWork = await CurrentWorkAsync(db, id, ct);
                var replayPrimary = replayWork?.PrimaryLibraryId is long primaryId
                    ? await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(x => x.Id == primaryId, ct) : null;
                var replayTarget = await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(x => x.Id == replay.LibraryId, ct);
                if (replayPrimary == null || replayTarget == null || await ProtectedAsync(db, replay.LibraryId, ct) ||
                    replayPrimary.Private && !replayTarget.Private)
                    return Fail("resource_graph_receipt_review_required");
                return Success(replay);
            }
        }
        catch (InvalidOperationException) { return Fail("resource_graph_request_conflict"); }
        if (!MembershipPlans.TryGetValue(input.PreviewId, out MembershipPlan? plan) || plan == null ||
            plan.ActorId != auth.Value.Actor.Id || plan.Auth != auth.Value.Proof || plan.ItemId != id ||
            (plan.Operation == "replace_sources") != (input.Action == "replace_sources") ||
            clock.GetUtcNow() >= plan.ExpiresAt || clock.GetTimestamp() < plan.StartStamp ||
            clock.GetElapsedTime(plan.StartStamp) >= Lifetime) return Fail("resource_graph_preview_changed");
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var first = roots == null ? null : MediaLibraryLease.TryAcquire(db, Math.Min(plan.Primary.LibraryId, plan.Target.LibraryId));
        using var second = first == null ? null : MediaLibraryLease.TryAcquire(db, Math.Max(plan.Primary.LibraryId, plan.Target.LibraryId));
        if (second == null) return Fail("resource_graph_busy", 503);
        var work = await CurrentWorkAsync(db, id, ct);
        if (work == null || work.Revision != plan.OwnerRevision || work.PrimaryLibraryId != plan.Primary.LibraryId)
            return Fail("resource_graph_owner_changed");
        GraphMembershipState? currentMembership;
        try { currentMembership = await graph.ReadMembershipStateAsync(id, plan.Target.LibraryId, ct); }
        catch (InvalidOperationException) { return Fail("resource_graph_membership_changed"); }
        if (!ResourceGraphFoundation.SameMembershipState(plan.Existing, currentMembership))
            return Fail("resource_graph_membership_changed");
        var primary = await CaptureTargetAsync(plan.Primary.LibraryId, db, mount, ct);
        var target = await CaptureTargetAsync(plan.Target.LibraryId, db, mount, ct);
        if (primary != plan.Primary || target != plan.Target || primary == null || target == null || primary.Private && !target.Private)
            return Fail("resource_graph_target_changed");
        var ids = plan.Sources.Select(x => x.Source.FileId).ToArray();
        var sources = await CaptureMembershipSourcesAsync(id, ids, db, mount, ct);
        if (sources == null || !sources.SequenceEqual(plan.Sources)) return Fail("resource_graph_membership_source_unverified");
        var handles = new List<SafeFileHandle>();
        try
        {
            foreach (var source in sources)
            {
                var handle = File.OpenHandle(source.Source.PhysicalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                handles.Add(handle);
                if (NativeSourceVersionReader.Capture(handle) != source.Source.Native ||
                    !BoundedNativeSourceHash.CurrentMatches(source.Source.PhysicalPath, source.Source.Native) ||
                    !MediaCleanupService.NoLocalLink(mount, source.Source.Path, false)) return Fail("resource_graph_source_changed");
            }
            var fresh = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
            if (fresh?.Proof != auth.Value.Proof) return Fail("resource_graph_session_changed", 403);
            MembershipResult result;
            try
            {
                result = await graph.ConfirmMembershipAsync(new ConfirmLibraryMembership(input.RequestId, auth.Value.Actor.Id, id,
                    work.Revision, target.LibraryId, ids, binding, MembershipEvidence(plan), plan.Operation,
                    plan.Existing?.Revision, plan.Existing?.Sources), ct);
            }
            catch (DbUpdateConcurrencyException) { return Fail("resource_graph_confirmation_changed"); }
            catch (Exception ex) when (ex is InvalidOperationException or DbUpdateException or IOException or TimeoutException)
            { return Fail("resource_graph_outcome_unknown", 503); }
            MembershipPlans.Remove(input.PreviewId);
            return Success(result);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { return Fail("resource_graph_source_changed"); }
        finally { foreach (var handle in handles) handle.Dispose(); }
    }
}
