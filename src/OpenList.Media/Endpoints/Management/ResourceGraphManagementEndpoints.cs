using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Cors;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32.SafeHandles;
using OpenList.Core.Drivers;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Media.Endpoints;

// Deliberately not configuration-driven: only an isolated acceptance host can replace it.
// Existing media paths, user state, ACL and playback remain completely independent.
internal sealed record ResourceGraphRuntime(bool IsolatedEnabled, bool BackgroundDiscoveryEnabled = false, bool ResourceProposalTestEnabled = false);
internal sealed record GraphAssociationInput(long FileId, Guid? ExistingUnitId = null);
internal sealed record GraphAssociationConfirm(Guid PreviewId, Guid RequestId);

internal static partial class ResourceGraphManagementEndpoints
{
    private static readonly MemoryCache Plans = new(new MemoryCacheOptions { SizeLimit = 64 });
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private sealed record SourceSnapshot(long ItemId, long ItemRevision, long FileId, long FileRevision,
        long LibraryId, string RootIdentity, long RootVersion, long StorageId, string StorageIdentity,
        string Path, long Size, long SourceStamp, string ConfigurationDigest, string RuntimeDigest,
        string PhysicalPath, NativeSourceVersion Native);
    private sealed record Plan(SourceSnapshot Snapshot, Guid? UnitId, long? UnitRevision,
        long? OwnershipRevision, ContentPlaybackAuthProof Auth, long ActorId, DateTimeOffset ExpiresAt, long StartStamp);

    internal static void MapResourceGraphManagement(this RouteGroupBuilder group)
    {
        var works = group.MapGroup("/works/{id:long}/resource-graph").WithMetadata(new DisableCorsAttribute());
        works.MapGet("", StatusAsync);
        works.MapPost("/association/preview", PreviewAsync);
        works.MapPost("/association/confirm", ConfirmAsync);
        works.MapGet("/membership-targets", MembershipTargetsAsync);
        works.MapPost("/memberships/preview", MembershipPreviewAsync);
        works.MapPost("/memberships/confirm", MembershipConfirmAsync);
        works.MapPost("/ownership/transfer/preview", OwnershipTransferPreviewAsync);
        works.MapPost("/ownership/transfer/confirm", OwnershipTransferConfirmAsync);
        MapResourceIdentity(works);
    }

    private static Resp<object> Fail(string reason, int code = 409) => Resp<object>.Fail(reason, code);
    private static Resp<object> Success(object data) => Resp<object>.Ok(data);
    private static bool Enabled(HttpContext http) =>
        http.RequestServices.GetRequiredService<ResourceGraphRuntime>().IsolatedEnabled && ContentPlaybackGrantEndpoints.Local(http);
    private static void NoCache(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers["Referrer-Policy"] = "no-referrer";
    }

    private static async Task<bool> ProtectedAsync(OpenListDbContext db, long libraryId, CancellationToken ct) =>
        await db.MediaContentPublications.AsNoTracking().AnyAsync(x => x.LibraryId == libraryId, ct) ||
        await db.MediaContentPublicationStates.AsNoTracking().AnyAsync(x => x.LibraryId == libraryId, ct) ||
        await db.MediaContentPublicationHistories.AsNoTracking().AnyAsync(x => x.LibraryId == libraryId, ct) ||
        await db.MediaContentDrafts.AsNoTracking().AnyAsync(x => x.LibraryId == libraryId, ct);

    private static async Task<Resp<object>> StatusAsync(long id, HttpContext http, OpenListDbContext db, MountService mount)
    {
        NoCache(http);
        var ct = http.RequestAborted;
        var auth = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
        if (auth == null || auth.Value.Actor.Id <= 0) return Fail("resource_graph_unauthorized", 403);
        var item = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (item == null || !DirectoryWork.IsDirectory(item)) return Fail("resource_graph_not_found", 404);
        if (item.AdditionalReadOnly || await ProtectedAsync(db, item.LibraryId, ct))
            return Success(new { itemId = id, enabled = false, reason = "resource_graph_protected", visibility = "shadow_only" });
        var library = await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(x => x.Id == item.LibraryId, ct);
        if (library == null) return Fail("resource_graph_not_found", 404);
        var ownership = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleOrDefaultAsync(x => x.ItemId == id, ct);
        var membership = await db.Set<MediaLibraryItemLink>().AsNoTracking().Where(x => x.ItemId == id).Take(101).ToArrayAsync(ct);
        var links = await db.Set<MediaFileResourceLink>().AsNoTracking().Where(x => x.ItemId == id).Take(1001).ToArrayAsync(ct);
        var planned = await db.Set<MediaLibrarySourceLink>().AsNoTracking().Where(x => x.ItemId == id).Take(1001).ToArrayAsync(ct);
        var resourceIds=links.Select(x=>x.ResourceId).ToArray();
        var nativeIds=await db.Set<ResourceNativeIdentity>().AsNoTracking().Where(x=>resourceIds.Contains(x.ResourceId)).Select(x=>x.ResourceId).ToArrayAsync(ct);
        var units = await db.Set<MediaPlaybackUnit>().AsNoTracking().Where(x => x.ItemId == id).Take(1001).ToArrayAsync(ct);
        var files = await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().Where(x => x.ItemId == id)
            .OrderBy(x => x.Id).Take(1001).ToArrayAsync(ct);
        var hidden = (await db.MediaSuppressions.AsNoTracking().Where(x => x.ItemId == id).Select(x => x.FileId).Take(1001).ToArrayAsync(ct)).ToHashSet();
        if (membership.Length > 100 || links.Length > 1000 || planned.Length > 1000 || units.Length > 1000 ||
            files.Length > 1000 || hidden.Count > 1000) return Fail("resource_graph_limit");
        var primaryId = ownership == null ? item.LibraryId : ownership.PrimaryLibraryId;
        var primary = primaryId == item.LibraryId ? library : primaryId.HasValue
            ? await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(x => x.Id == primaryId, ct) : null;
        var ownerChanged = ownership != null && (ownership.Archived || primaryId != item.LibraryId || primary == null);
        var permittedPaths = await PluginLandingQuarantine.AllowedPathsAsync(db, mount, files.Select(x => x.Path), ct);
        if (permittedPaths == null) return Fail("plugin_landing_path_review_required");
        var currentFileIds = files.Where(x => !hidden.Contains(x.Id) && x.SourceRootDraftId == null && permittedPaths.Contains(x.Path)).Select(x => x.Id).ToHashSet();
        var currentUnitIds = links.Where(x => currentFileIds.Contains(x.FileId)).Select(x => x.UnitId).ToHashSet();
        // Planned links are not current ACL grants. If target visibility/protection
        // changes, suppress the previously planned per-file matrix from status.
        var membershipRows = new List<object>();
        foreach (var link in membership)
        {
            var member = await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(x => x.Id == link.LibraryId, ct);
            var reason = member == null || await ProtectedAsync(db, link.LibraryId, ct)
                ? "resource_graph_target_unverified"
                : library.Private && !member.Private ? "resource_graph_target_visibility_conflict" : null;
            membershipRows.Add(new { link.LibraryId, libraryName = member?.Name, link.Status, reason,
                plannedFileIds = reason != null || link.Status != "included" ? [] : planned.Where(p => p.LibraryId == link.LibraryId &&
                    p.Status == "included" && currentFileIds.Contains(p.FileId)).Select(p => p.FileId).ToArray(),
                validation = "requires_explicit_preview" });
        }
        var ready = Enabled(http) && OperatingSystem.IsWindows() && !ownerChanged;
        var transferReady = Enabled(http) && OperatingSystem.IsWindows() && ownership != null &&
            !ownership.Archived && primary != null && !await ProtectedAsync(db, primary.Id, ct) &&
            membership.Any(x => x.LibraryId == primary.Id && x.Status == "included");
        var divergence = primaryId != item.LibraryId && transferReady;
        return Success(new { itemId = id, title = item.Title, enabled = ready,
            reason = divergence ? "resource_graph_consumer_migration_pending" : ownerChanged ? "resource_graph_owner_changed" : ready ? null : "resource_graph_writes_closed", visibility = "shadow_only",
            legacyLibraryId = item.LibraryId, legacyLibraryName = library.Name, primaryLibraryId = primaryId, transferEnabled = transferReady, consumerStatus = primaryId == item.LibraryId ? "legacy_authority" : "shadow_only_not_migrated",
            readerGrantsEnabled=ready && await MediaGraphGrantEndpoints.CanManageAsync(http,db),
            identityEnabled=ready, primaryLibraryName = primary?.Name, ownershipRevision = ownership?.Revision, ownershipArchived = ownership?.Archived ?? false,
            memberships = membershipRows,

            units = units.Where(x => currentUnitIds.Contains(x.Id)).Select(x => new { unitId = x.Id, x.VersionLabel, x.Season, x.Episode, x.Segment }),
            files = files.Where(x => currentFileIds.Contains(x.Id)).Select(f => new
            {
                fileId = f.Id, path = f.Path, size = f.Size, availability = f.Availability.ToString(),
                resourceId = links.SingleOrDefault(x => x.FileId == f.Id)?.ResourceId,
                unitId = links.SingleOrDefault(x => x.FileId == f.Id)?.UnitId,
                nativeIdentity=links.Any(x=>x.FileId==f.Id&&nativeIds.Contains(x.ResourceId))
            }) });
    }

    // Capture independently authorized native identity, not just path/length/timestamp.
    // A read handle is retained during confirm below on supported Windows NTFS;
    // no physical side effect or new file/path permission is granted.
    private static async Task<SourceSnapshot?> CaptureAsync(long itemId, long fileId, OpenListDbContext db,
        MountService mount, CancellationToken ct)
    {
        var item = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(x => x.Id == itemId, ct);
        var file = await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(x => x.Id == fileId && x.ItemId == itemId, ct);
        if (item == null || !DirectoryWork.IsDirectory(item) || file == null || item.AdditionalReadOnly || file.SourceRootDraftId != null ||
            file.Availability != MediaAvailability.Available || file.Size <= 0 ||
            !MediaScanRootPlan.IsCanonicalPath(file.Path) || await PluginLandingQuarantine.BlocksPathAsync(db,mount,file.Path,ct) || await ProtectedAsync(db, item.LibraryId, ct) ||
            await db.MediaSuppressions.AsNoTracking().AnyAsync(x => x.FileId == file.Id, ct))
            return null;
        var library = await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(x => x.Id == item.LibraryId, ct);
        if (library == null) return null;
        var ownership = await MediaActiveRootResolver.CaptureAsync(db, ct);
        if (!ownership.OwnsForMutation(library.Id, file.Path) ||
            !ownership.OwnsForMutation(library.Id, DirectoryWork.Require(item).Path) ||
            !MediaLibraryFilter.Create(library.IncludeRegexes, library.ExcludeRegexes, library.Path).IsIncluded(file.Path)) return null;
        var catalog = await MediaRootMountCatalog.LoadAsync(db, ct);
        if (catalog.DisabledBoundary(file.Path) != null ||
            await MediaRootReservations.OverlapsAsync(db, file.Path, ct, mount)) return null;
        var scope = mount.CaptureScope(file.Path, catalog.Enabled);
        if (scope.State != MountScopeStates.Ok ||
            !MediaRootCoverageProof.ValidDigest(scope.ConfigurationDigest) ||
            !MediaRootCoverageProof.ValidDigest(scope.RuntimeDigest)) return null;
        var storage = catalog.Enabled.Where(x => MediaActiveRootResolver.ContainsIgnoringCase(x.MountPath, file.Path))
            .OrderByDescending(x => x.MountPath.Length).FirstOrDefault();
        var identity = mount.UploadIdentity(file.Path);
        if (storage == null || identity == null || identity != storage.ConfigurationIdentity ||
            mount.FindDriverForPath(file.Path)?.GetType().FullName != "OpenList.Drivers.Local.LocalDriver" ||
            !MediaCleanupService.NoLocalLink(mount, file.Path, false) ||
            mount.FindDriverForPath(file.Path) is not IFileSystemLocalPath driver ||
            !driver.TryMapLocalPath(mount.ToDriverRelativePath(file.Path), out var physical)) return null;
        try
        {
            var path = new UPath(file.Path);
            if (!mount.Root.FileExists(path)) return null;
            var entry = mount.Root.GetFileEntry(path);
            if (entry.Length != file.Size) return null;
            var stamp = entry.LastWriteTime.ToUniversalTime().Ticks;
            using var handle = File.OpenHandle(physical, FileMode.Open, FileAccess.Read, FileShare.Read);
            var native = NativeSourceVersionReader.Capture(handle);
            if (native == null || native.Platform != "ntfs" || native.Size != file.Size ||
                !BoundedNativeSourceHash.CurrentMatches(physical, native) ||
                !MediaCleanupService.NoLocalLink(mount, file.Path, false) ||
                mount.ValidateScope(scope, catalog.Enabled).State != MountScopeStates.Ok) return null;
            var info = new FileInfo(physical);
            if (!info.Exists || info.Length != file.Size || info.LastWriteTimeUtc.Ticks != stamp) return null;
            return new SourceSnapshot(item.Id, item.Revision, file.Id, file.Revision, library.Id,
                library.RootIdentity, library.RootVersion, storage.StorageId, identity, file.Path, file.Size, stamp,
                scope.ConfigurationDigest!, scope.RuntimeDigest!, physical, native);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        { return null; }
    }

    // Durable digest proves the observed version at initial association; it is not
    // a stable provider identity or an authorization token. Mount runtime epoch
    // is checked by preview/confirm separately and deliberately not persisted.
    private static string ObservationDigest(SourceSnapshot source) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            source.ItemId, source.FileId, source.LibraryId, source.RootIdentity, source.RootVersion,
            source.StorageId, source.StorageIdentity, source.Path, source.Size, source.SourceStamp, source.Native
        })));
    private static async Task<Resp<object>> PreviewAsync(long id, GraphAssociationInput input, HttpContext http,
        OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate, TimeProvider clock)
    {
        NoCache(http);
        if (!Enabled(http) || !OperatingSystem.IsWindows()) return Fail("resource_graph_writes_closed", 403);
        if (id <= 0 || input.FileId <= 0 || input.ExistingUnitId == Guid.Empty) return Fail("resource_graph_invalid", 400);
        var ct = http.RequestAborted;
        var auth = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
        if (auth == null || auth.Value.Actor.Id <= 0) return Fail("resource_graph_unauthorized", 403);
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        if (roots == null) return Fail("resource_graph_busy");
        var snapshot = await CaptureAsync(id, input.FileId, db, mount, ct);
        if (snapshot == null) return Fail("resource_graph_source_unverified");
        using var lease = MediaLibraryLease.TryAcquire(db, snapshot.LibraryId);
        if (lease == null || await CaptureAsync(id, input.FileId, db, mount, ct) != snapshot)
            return Fail("resource_graph_source_changed");
        if (await db.Set<MediaFileResourceLink>().AnyAsync(x => x.FileId == input.FileId, ct)) return Fail("resource_graph_already_linked");
        var nativeProof=GraphNativeIdentity(snapshot.StorageIdentity,snapshot.Native,null);
        if(await db.Set<ResourceNativeIdentity>().AnyAsync(x=>x.Driver==nativeProof.Driver&&x.ScopeDigest==nativeProof.ScopeDigest&&x.NativeObjectDigest==nativeProof.ObjectDigest,ct))return Fail("resource_identity_review_required");
        var owner = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleOrDefaultAsync(x => x.ItemId == id, ct);
        if (owner != null && (owner.Archived || owner.PrimaryLibraryId != snapshot.LibraryId)) return Fail("resource_graph_owner_changed");
        MediaPlaybackUnit? unit = null;
        if (input.ExistingUnitId.HasValue)
        {
            unit = await db.Set<MediaPlaybackUnit>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == input.ExistingUnitId, ct);
            if (unit == null || unit.ItemId != id || owner == null) return Fail("resource_graph_unit_changed");
            if (await db.UserMediaFileStates.AnyAsync(x => x.FileId == input.FileId, ct))
                return Fail("resource_graph_progress_review_required");
        }
        var fresh = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
        if (fresh?.Proof != auth.Value.Proof) return Fail("resource_graph_session_changed", 403);
        var previewId = Guid.NewGuid();
        var expiry = clock.GetUtcNow().Add(Lifetime);
        Plans.Set(previewId, new Plan(snapshot, unit?.Id, unit?.Revision, owner?.Revision, auth.Value.Proof,
            auth.Value.Actor.Id, expiry, clock.GetTimestamp()), new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(Lifetime));
        return Success(new { previewId, expiresAt = expiry, itemId = id, fileId = input.FileId,
            primaryLibraryId = snapshot.LibraryId, path = snapshot.Path, size = snapshot.Size, unitId = unit?.Id,
            mode = unit == null ? "new_unit" : "same_unit", visibility = "shadow_only", warnings = new[] { "no_playback_grant", "legacy_state_preserved" } });
    }

    private static async Task<Resp<object>> ConfirmAsync(long id, GraphAssociationConfirm input, HttpContext http,
        OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate, TimeProvider clock)
    {
        NoCache(http);
        if (!Enabled(http) || !OperatingSystem.IsWindows()) return Fail("resource_graph_writes_closed", 403);
        if (id <= 0 || input.PreviewId == Guid.Empty || input.RequestId == Guid.Empty) return Fail("resource_graph_invalid", 400);
        var ct = http.RequestAborted;
        var auth = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
        if (auth == null || auth.Value.Actor.Id <= 0) return Fail("resource_graph_unauthorized", 403);
        var binding = new GraphReceiptBinding(input.PreviewId, auth.Value.Proof.TokenDigest, auth.Value.Proof.ActorDigest, "association", id);
        var graph = new ResourceGraphFoundation(db);
        try
        {
            if (await graph.ReplayApiReceiptAsync<AssociationResult>(input.RequestId, auth.Value.Actor.Id, binding, ct) is { } replay)
            {
                var replayItem = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(x => x.Id == replay.ItemId, ct);
                if (replayItem == null || !DirectoryWork.IsDirectory(replayItem) || replayItem.AdditionalReadOnly || await ProtectedAsync(db, replayItem.LibraryId, ct) ||
                    await db.MediaSuppressions.AsNoTracking().AnyAsync(x => x.FileId == replay.FileId, ct))
                    return Fail("resource_graph_receipt_review_required");
                return Success(replay);
            }
        }
        catch (InvalidOperationException) { return Fail("resource_graph_request_conflict"); }
        if (!Plans.TryGetValue(input.PreviewId, out Plan? plan) || plan == null ||
            plan.ActorId != auth.Value.Actor.Id || plan.Auth != auth.Value.Proof || plan.Snapshot.ItemId != id ||
            clock.GetUtcNow() >= plan.ExpiresAt || clock.GetTimestamp() < plan.StartStamp ||
            clock.GetElapsedTime(plan.StartStamp) >= Lifetime)
            return Fail("resource_graph_preview_changed");
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var lease = roots == null ? null : MediaLibraryLease.TryAcquire(db, plan.Snapshot.LibraryId);
        if (lease == null) return Fail("resource_graph_busy", 503);
        var current = await CaptureAsync(id, plan.Snapshot.FileId, db, mount, ct);
        if (current == null || current != plan.Snapshot) return Fail("resource_graph_source_changed");
        var owner = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleOrDefaultAsync(x => x.ItemId == id, ct);
        if (owner?.Revision != plan.OwnershipRevision || owner != null &&
            (owner.Archived || owner.PrimaryLibraryId != current.LibraryId)) return Fail("resource_graph_owner_changed");
        if (await db.Set<MediaFileResourceLink>().AnyAsync(x => x.FileId == current.FileId, ct)) return Fail("resource_graph_already_linked");
        if (plan.UnitId.HasValue)
        {
            var unit = await db.Set<MediaPlaybackUnit>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == plan.UnitId, ct);
            if (unit == null || unit.ItemId != id || unit.Revision != plan.UnitRevision) return Fail("resource_graph_unit_changed");
            if (await db.UserMediaFileStates.AnyAsync(x => x.FileId == current.FileId, ct)) return Fail("resource_graph_progress_review_required");
        }
        SafeFileHandle? sourceHandle = null;
        try
        {
            // Keep Windows read-only share handle until the shadow receipt commits.
            sourceHandle = File.OpenHandle(current.PhysicalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (NativeSourceVersionReader.Capture(sourceHandle) != current.Native ||
                !BoundedNativeSourceHash.CurrentMatches(current.PhysicalPath, current.Native) ||
                !MediaCleanupService.NoLocalLink(mount, current.Path, false)) return Fail("resource_graph_source_changed");
            var fresh = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
            if (fresh?.Proof != auth.Value.Proof) return Fail("resource_graph_session_changed", 403);
            AssociationResult result;
            try
            {
                result = await graph.ConfirmLegacyAssociationAsync(new ConfirmLegacyAssociation(input.RequestId, auth.Value.Actor.Id,
                current.ItemId, current.ItemRevision, current.FileId, current.FileRevision, current.LibraryId,
                new LegacyAssociationObservation(current.StorageId, current.StorageIdentity, current.Path, current.Size),
                plan.UnitId, plan.UnitRevision, binding, ObservationDigest(current)), ct,nativeIdentity:await CaptureGraphNativeIdentityAsync(current,ct));
            }
            catch (DbUpdateConcurrencyException) { return Fail("resource_graph_confirmation_changed"); }
            catch (Exception ex) when (ex is InvalidOperationException or DbUpdateException or IOException or TimeoutException)
            { return Fail("resource_graph_outcome_unknown", 503); }
            Plans.Remove(input.PreviewId);
            return Success(result);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DbUpdateException or IOException or UnauthorizedAccessException)
        { return Fail("resource_graph_confirmation_changed"); }
        finally { sourceHandle?.Dispose(); }
    }
}
