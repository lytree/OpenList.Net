using System.Data;
using System.Data.Common;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Media.Endpoints;

internal static partial class LibraryRootDraftEndpoints
{
    internal record ReservationInput(string Action);
    private record ScopeProof(string Configuration, string Runtime);
    private record ReservationPlan(long Owner, long LibraryId, long DraftId, string Action, string Snapshot, ScopeProof? Scope);
    private static readonly MemoryCache ReservationPlans = new(new MemoryCacheOptions { SizeLimit = 128 });

    private static bool ValidAction(Draft draft, string action) => draft.ReservationVersion >= 0 &&
        draft.ReservationVersion < long.MaxValue && (action == "reserve" && !draft.Reserved || action == "release" && draft.Reserved);

    private static async Task<ScopeProof?> GetReservationProofAsync(Snapshot state, Draft draft,
        OpenListDbContext db, MountService mount, CancellationToken ct)
    {
        var path = draft.Path;
        if (!MediaRootPath.TryNormalize(path, out var normalized) || normalized != path || path == "/" ||
            path.Split('/').Any(p => p.Contains(':')) ||
            Conflicts(path, draft.LibraryId, state) ||
            state.Primary.Any(r => !MediaScanRootPlan.IsCanonicalPath(r.Path) ||
                !string.IsNullOrEmpty(r.TrashDirectory) && (!MediaScanRootPlan.IsCanonicalPath(r.TrashDirectory) ||
                MediaRootReservations.Overlaps(r.TrashDirectory, path))) ||
            state.Drafts.Any(r => r.Id != draft.Id && MediaRootReservations.Overlaps(r.Path, path)) ||
            await MediaDownloadTargetGuard.BlocksCreationAsync(db, path, ct)) return null;

        // A reservation never adopts historical or foreign rows. Once explicitly indexed,
        // only exact bindings for this still-reserved root can coexist with its proof.
        var upper = path.ToUpperInvariant();
        var bound = draft.Reserved && MediaRootPath.HasValidIdentity(draft.ReservationIdentity, draft.ReservationVersion);
        var items = db.MediaItems.IgnoreQueryFilters().AsNoTracking();
        var files = db.MediaFiles.IgnoreQueryFilters().AsNoTracking();
        if (await items.AnyAsync(i =>
            (i.DirectoryPath.ToUpper() == upper || i.DirectoryPath.ToUpper().StartsWith(upper + "/")) &&
            (!bound || i.LibraryId != draft.LibraryId || i.SourceRootDraftId != draft.Id ||
             i.SourceRootIdentity != draft.ReservationIdentity || i.SourceRootVersion != draft.ReservationVersion ||
             i.SourceRootGeneration == null), ct) ||
            await files.AnyAsync(f =>
                (f.Path.ToUpper() == upper || f.Path.ToUpper().StartsWith(upper + "/")) &&
                (!bound || f.SourceRootDraftId != draft.Id || f.SourceRootIdentity != draft.ReservationIdentity ||
                 f.SourceRootVersion != draft.ReservationVersion || f.SourceRootGeneration == null ||
                 !items.Any(i => i.Id == f.ItemId && i.LibraryId == draft.LibraryId &&
                   i.SourceRootDraftId == draft.Id && i.SourceRootIdentity == draft.ReservationIdentity &&
                   i.SourceRootVersion == draft.ReservationVersion)), ct) ||
            await items.AnyAsync(i => i.SourceRootDraftId == draft.Id &&
                (!bound || i.LibraryId != draft.LibraryId || i.SourceRootIdentity != draft.ReservationIdentity ||
                 i.SourceRootVersion != draft.ReservationVersion ||
                 !(i.DirectoryPath == path || i.DirectoryPath.StartsWith(path + "/"))), ct) ||
            await files.AnyAsync(f => f.SourceRootDraftId == draft.Id &&
                (!bound || f.SourceRootIdentity != draft.ReservationIdentity || f.SourceRootVersion != draft.ReservationVersion ||
                 !(f.Path == path || f.Path.StartsWith(path + "/"))), ct) ||
            await files.AnyAsync(f => items.Any(i => i.Id == f.ItemId && i.SourceRootDraftId == draft.Id) &&
                (f.SourceRootDraftId != draft.Id || f.SourceRootIdentity != draft.ReservationIdentity ||
                 f.SourceRootVersion != draft.ReservationVersion), ct)) return null;

        var catalog = await MediaRootMountCatalog.LoadAsync(db, ct);
        if (!catalog.HasEnabledAncestor(path) || catalog.DisabledBoundary(path) is not null || catalog.HasConfiguredChild(path)) return null;
        try
        {
            if (!MediaCleanupService.NoLocalLink(mount, path, true) || !mount.Root.DirectoryExists(new UPath(path)) ||
                MediaRootReservations.LocalOverlap(mount, path, state.Primary.Select(r => r.Path)
                    .Concat(state.Primary.Select(r => r.TrashDirectory).OfType<string>().Where(p => p.Length > 0))
                    .Concat(state.Drafts.Where(r => r.Id != draft.Id && r.Reserved).Select(r => r.Path)))) return null;
            var scope = mount.CaptureScope(path, catalog.Enabled);
            return scope.State == MountScopeStates.Ok &&
                MediaRootCoverageProof.ValidDigest(scope.ConfigurationDigest) &&
                MediaRootCoverageProof.ValidDigest(scope.RuntimeDigest)
                ? new(scope.ConfigurationDigest!, scope.RuntimeDigest!) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    private static async Task<Resp<object>> PreviewReservationAsync(long id, long draftId, ReservationInput input,
        ClaimsPrincipal principal, OpenListDbContext db, MountService mount, CancellationToken ct)
    {
        var owner = principal.ToUser().Id;
        if (owner <= 0) return Resp<object>.Fail("permission denied", 403);
        if (input.Action is not ("reserve" or "release")) return Resp<object>.Fail("invalid reservation action", 400);
        using var rootLease = MediaRootOwnershipLease.TryRead(db);
        if (rootLease == null) return Resp<object>.Fail("library roots busy", 409);
        var state = await ReadAsync(db, ct);
        var draft = state.Drafts.SingleOrDefault(r => r.Id == draftId && r.LibraryId == id);
        if (draft == null || !state.Primary.Any(r => r.Id == id)) return Resp<object>.Fail("root draft not found", 404);
        if (!ValidAction(draft, input.Action)) return Resp<object>.Fail("reservation state changed", 409);
        if (await AdditionalRenameExecutionLedger.BlocksRootAsync(db,id,draftId,ct)) return Resp<object>.Fail("rename execution requires manual review",409);
        if (input.Action == "release" && (await db.MediaRootPilots.AsNoTracking().AnyAsync(p => p.DraftId == draftId && p.Enabled, ct) || await db.MediaItems.IgnoreQueryFilters().AnyAsync(i => i.SourceRootDraftId == draftId, ct) || await db.MediaFiles.IgnoreQueryFilters().AnyAsync(f => f.SourceRootDraftId == draftId, ct)))
            return Resp<object>.Fail("disable read-only pilot before releasing reservation", 409);
        ScopeProof? scope = null;
        if (input.Action == "reserve")
        {
            scope = await GetReservationProofAsync(state, draft, db, mount, ct);
            if (scope == null) return Resp<object>.Fail("root_conflict: unavailable or overlapping reservation", 409);
        }
        var previewId = Guid.NewGuid().ToString("N");
        ReservationPlans.Set(previewId, new ReservationPlan(owner, id, draftId, input.Action,
                JsonSerializer.Serialize(state), scope),
            new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(5)));
        return Resp<object>.Ok(new { previewId, libraryId = id, draftId, path = draft.Path,
            action = input.Action, canActivate = false, reserved = draft.Reserved, reservationVersion = draft.ReservationVersion });
    }

    private static async Task<Resp<object>> ConfirmReservationAsync(long id, long draftId, Confirmation input,
        ClaimsPrincipal principal, OpenListDbContext db, MountService mount,
        IOperationMaintenanceGate maintenance, CancellationToken ct)
    {
        var owner = principal.ToUser().Id;
        if (owner <= 0) return Resp<object>.Fail("permission denied", 403);
        if (!Guid.TryParseExact(input.PreviewId, "N", out _) || !Guid.TryParse(input.RequestId, out var requestGuid))
            return Resp<object>.Fail("invalid request", 400);
        using var permit = maintenance.TryEnterBackgroundOperation();
        if (permit == null) return Resp<object>.Fail("maintenance", 409);
        await Gate.WaitAsync(ct);
        try
        {
            using var rootLease = MediaRootOwnershipLease.TryWrite(db);
            if (rootLease == null) return Resp<object>.Fail("library roots busy", 409);
            using var libraryLease = MediaLibraryLease.TryAcquire(db, id);
            if (libraryLease == null) return Resp<object>.Fail("library busy", 409);
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var requestKey = "root-reservation:" + requestGuid.ToString("N");
            var fingerprint = JsonSerializer.Serialize(new { id, draftId, input.PreviewId });
            var receipt = await db.Set<MediaDecision>().AsNoTracking().SingleOrDefaultAsync(r =>
                r.UserId == owner && r.RequestId == requestKey, ct);
            var state = await ReadAsync(db, ct);
            var primary = state.Primary.SingleOrDefault(r => r.Id == id);
            if (primary == null) return Resp<object>.Fail("library not found", 404);
            // Retry is read-only and reports current state, not stale activation authorization.
            if (receipt != null) return receipt.Input == fingerprint
                ? Resp<object>.Ok(View(id, state)) : Resp<object>.Fail("request conflict", 409);
            if (!ReservationPlans.TryGetValue<ReservationPlan>(input.PreviewId, out var plan) ||
                plan == null || plan.Owner != owner || plan.LibraryId != id || plan.DraftId != draftId ||
                plan.Snapshot != JsonSerializer.Serialize(state)) return Resp<object>.Fail("preview changed or expired", 409);
            var draft = state.Drafts.SingleOrDefault(r => r.Id == draftId && r.LibraryId == id);
            if (draft == null || !ValidAction(draft, plan.Action)) return Resp<object>.Fail("reservation state changed", 409);
            if (await AdditionalRenameExecutionLedger.BlocksRootAsync(db,id,draftId,ct)) return Resp<object>.Fail("rename execution requires manual review",409);
            if (plan.Action == "release" && (await db.MediaRootPilots.AsNoTracking().AnyAsync(p => p.DraftId == draftId && p.Enabled, ct) || await db.MediaItems.IgnoreQueryFilters().AnyAsync(i => i.SourceRootDraftId == draftId, ct) || await db.MediaFiles.IgnoreQueryFilters().AnyAsync(f => f.SourceRootDraftId == draftId, ct)))
                return Resp<object>.Fail("disable read-only pilot before releasing reservation", 409);
            if (plan.Action == "reserve")
            {
                var scope = await GetReservationProofAsync(state, draft, db, mount, ct);
                if (scope == null || scope != plan.Scope) return Resp<object>.Fail("root_conflict: reservation source changed", 409);
            }
            var row = await db.MediaLibraryRootDrafts.SingleAsync(r => r.Id == draftId && r.LibraryId == id, ct);
            row.ReservationVersion++;
            if (plan.Action == "reserve")
            {
                row.ReservationIdentity = Guid.NewGuid().ToString("N");
                row.ReservationConfigurationDigest = plan.Scope!.Configuration;
                row.ReservationRuntimeDigest = plan.Scope.Runtime;
                row.ReservationPrimaryIdentity = primary.Identity;
                row.ReservationPrimaryVersion = primary.Version;
                row.ReservedAt = DateTimeOffset.UtcNow;
                row.ReservedBy = owner;
            }
            else
            {
                row.ReservationIdentity = row.ReservationConfigurationDigest = row.ReservationRuntimeDigest = row.ReservationPrimaryIdentity = null;
                row.ReservationPrimaryVersion = row.ReservedBy = null;
                row.ReservedAt = null;
            }
            // No source I/O, scan scheduling, metadata or file writes.
            await db.SaveChangesAsync(ct);
            if (plan.Action == "reserve" && await GetReservationProofAsync(state, draft, db, mount, ct) != plan.Scope)
                return Resp<object>.Fail("root_conflict: reservation source changed", 409);
            var result = View(id, await ReadAsync(db, ct));
            db.Add(new MediaDecision { UserId = owner, RequestId = requestKey, Input = fingerprint, Result = JsonSerializer.Serialize(result) });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            ReservationPlans.Remove(input.PreviewId);
            return Resp<object>.Ok(result);
        }
        catch (DbUpdateException) { return Resp<object>.Fail("library roots changed; preview again", 409); }
        catch (DbException) { return Resp<object>.Fail("library roots changed; preview again", 409); }
        finally { Gate.Release(); }
    }
}
