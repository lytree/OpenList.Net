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
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

/// <summary>Administrator-only preview and staging of additional roots; never activates or scans them.</summary>
internal static partial class LibraryRootDraftEndpoints
{
    internal record DraftInput(string[]? Paths);
    internal record Confirmation(string PreviewId, string RequestId);
    private record Root(long Id, string Path, string Identity, long Version, string? TrashDirectory, bool Private);
    private record Draft(long Id, long LibraryId, string Path, string? ReservationIdentity, long ReservationVersion,
        string? ReservationConfigurationDigest, string? ReservationRuntimeDigest, string? ReservationPrimaryIdentity,
        long? ReservationPrimaryVersion, DateTimeOffset? ReservedAt, long? ReservedBy)
    {
        internal bool Reserved => ReservationIdentity != null || ReservedAt != null || ReservedBy != null ||
            ReservationConfigurationDigest != null || ReservationRuntimeDigest != null ||
            ReservationPrimaryIdentity != null || ReservationPrimaryVersion != null;
    }
    private record Snapshot(Root[] Primary, Draft[] Drafts);
    private record Plan(long Owner, long LibraryId, string[] Paths, string Snapshot);
    private static readonly MemoryCache Plans = new(new MemoryCacheOptions { SizeLimit = 128 });
    private static readonly SemaphoreSlim Gate = new(1);

    internal static void MapLibraryRootDrafts(this RouteGroupBuilder g)
    {
        g.MapGet("/libraries/{id:long}/roots", ListAsync);
        g.MapPost("/libraries/{id:long}/roots/preview", PreviewAsync);
        g.MapPost("/libraries/{id:long}/roots/confirm", ConfirmAsync);
        g.MapPost("/libraries/{id:long}/roots/{draftId:long}/reservation/preview", PreviewReservationAsync);
        g.MapPost("/libraries/{id:long}/roots/{draftId:long}/reservation/confirm", ConfirmReservationAsync);
        g.MapPost("/libraries/{id:long}/roots/inspection", InspectRootsAsync);
        g.MapGet("/libraries/{id:long}/roots/inspection/latest", LatestRootInspectionAsync);
        g.MapGet("/libraries/{id:long}/roots/batch/candidates", BatchCandidatesAsync);
        g.MapPost("/libraries/{id:long}/roots/batch/preview", PreviewBatchAsync);
        g.MapPost("/libraries/{id:long}/roots/batch/confirm", ConfirmBatchAsync);
        g.MapGet("/libraries/{id:long}/roots/batch/latest", LatestBatchAsync);
        g.MapGet("/libraries/{id:long}/roots/batch/receipts/{requestId}", BatchReceiptAsync);
        g.MapGet("/libraries/{id:long}/roots/{draftId:long}/pilot", PilotStatusAsync);
        g.MapPost("/libraries/{id:long}/roots/{draftId:long}/pilot/preview", PreviewPilotAsync);
        g.MapPost("/libraries/{id:long}/roots/{draftId:long}/pilot/confirm", ConfirmPilotAsync);
        g.MapPost("/libraries/{id:long}/roots/{draftId:long}/pilot/disable", DisablePilotAsync);
        g.MapPost("/libraries/{id:long}/roots/{draftId:long}/pilot/canonical", CanonicalizePilotAsync);
        g.MapPost("/libraries/{id:long}/roots/{draftId:long}/pilot/canonical/clear", ClearCanonicalPilotAsync);
        g.MapAdditionalRootMetadata();
        g.MapAdditionalRootScrape();
        g.MapAdditionalRootIntake();
        g.MapAdditionalRootLanding();
        g.MapRootOperations();
        g.MapAdditionalRootRename();
        g.MapAdditionalRootRenameExecution();
        g.MapAdditionalRootRenameResolution();
        g.MapAdditionalRootNativeAttempt();
        g.MapAdditionalRootRejectedReconciliation();
        g.MapAdditionalRootSuccessfulReconciliation();
        g.MapGet("/libraries/{id:long}/roots/{draftId:long}/pilot/files", ListPilotFilesAsync);
        g.MapMethods("/libraries/{id:long}/roots/{draftId:long}/pilot/{generation}/files/{ordinal:int}/stream", ["GET", "HEAD"], StreamPilotFileAsync);
    }

    private static async Task<Snapshot> ReadAsync(OpenListDbContext db, CancellationToken ct)
    {
        var primary = await db.MediaLibraries.AsNoTracking().OrderBy(l => l.Id).Select(l => new Root(l.Id, l.Path, l.RootIdentity, l.RootVersion, l.TrashDirectory, l.Private)).ToArrayAsync(ct);
        var drafts = await db.MediaLibraryRootDrafts.AsNoTracking().OrderBy(r => r.Id).Select(r => new Draft(r.Id, r.LibraryId, r.Path, r.ReservationIdentity,
            r.ReservationVersion, r.ReservationConfigurationDigest, r.ReservationRuntimeDigest, r.ReservationPrimaryIdentity,
            r.ReservationPrimaryVersion, r.ReservedAt, r.ReservedBy)).ToArrayAsync(ct);
        return new(primary, drafts);
    }

    private static bool Conflicts(string path, long id, Snapshot state)
    {
        // Invalid legacy roots are not guessed: require review rather than staging ambiguous paths.
        return state.Primary.Any(r => !MediaRootPath.HasValidIdentity(r.Identity, r.Version) || !MediaRootPath.TryNormalize(r.Path, out var root) || MediaRootReservations.Overlaps(root, path))
            || state.Drafts.Any(r => r.LibraryId != id && MediaRootReservations.Overlaps(r.Path, path));
    }

    private static object View(long id, Snapshot state)
    {
        var root = state.Primary.Single(l => l.Id == id);
        return new
        {
        libraryId = id,
        primary = new { key = $"primary:{id}", path = root.Path, active = true, identity = root.Identity,
            version = root.Version, valid = MediaRootPath.HasValidIdentity(root.Identity, root.Version) },
        drafts = state.Drafts.Where(r => r.LibraryId == id).Select(r => new
        {
            id = r.Id, path = r.Path, active = false, conflict = Conflicts(r.Path, id, state),
            reserved = r.Reserved, reservationVersion = r.ReservationVersion,
            reservedAt = r.ReservedAt,
            pilotEligible = root.Private && r.Reserved && MediaRootPath.HasValidIdentity(r.ReservationIdentity, r.ReservationVersion)
        }).ToArray(),
        canActivate = false
        };
    }

    private static async Task<Resp<object>> ListAsync(long id, OpenListDbContext db, CancellationToken ct)
    {
        var state = await ReadAsync(db, ct);
        return state.Primary.Any(r => r.Id == id) ? Resp<object>.Ok(View(id, state)) : Resp<object>.Fail("library not found", 404);
    }

    private static async Task<Resp<object>> PreviewAsync(long id, DraftInput input, ClaimsPrincipal principal, OpenListDbContext db, CancellationToken ct)
    {
        if (input.Paths is not { Length: <= 32 }) return Resp<object>.Fail("invalid root list", 400);
        var paths = new List<string>();
        foreach (var raw in input.Paths)
        {
            if (!MediaRootPath.TryNormalize(raw, out var path) || path == "/" ||
                paths.Any(p => MediaRootReservations.Overlaps(p, path)))
                return Resp<object>.Fail("invalid or overlapping proposed roots", 400);
            paths.Add(path);
        }
        var state = await ReadAsync(db, ct);
        if (!state.Primary.Any(r => r.Id == id)) return Resp<object>.Fail("library not found", 404);
        if (paths.Any(p => Conflicts(p, id, state)))
            return Resp<object>.Fail("proposed root overlaps an existing library or another draft", 409);
        var old = state.Drafts.Where(r => r.LibraryId == id).ToArray();
        if (old.Any(r => r.Reserved && !paths.Contains(r.Path)))
            return Resp<object>.Fail("release the root reservation before removing the draft", 409);
        var previewId = Guid.NewGuid().ToString("N");
        var sorted = paths.Order(StringComparer.Ordinal).ToArray();
        Plans.Set(previewId, new Plan(principal.ToUser().Id, id, sorted, JsonSerializer.Serialize(state)),
            new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(5)));
        return Resp<object>.Ok(new { previewId, canActivate = false, add = sorted.Except(old.Select(r => r.Path)).ToArray(),
            remove = old.Select(r => r.Path).Except(sorted).ToArray(), keep = sorted.Intersect(old.Select(r => r.Path)).ToArray() });
    }

    private static async Task<Resp<object>> ConfirmAsync(long id, Confirmation input, ClaimsPrincipal principal,
        OpenListDbContext db, IOperationMaintenanceGate maintenance, CancellationToken ct)
    {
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
            var owner = principal.ToUser().Id;
            var requestKey = "root-draft:" + requestGuid.ToString("N");
            var fingerprint = JsonSerializer.Serialize(new { id, input.PreviewId });
            var receipt = await db.Set<MediaDecision>().AsNoTracking()
                .SingleOrDefaultAsync(r => r.UserId == owner && r.RequestId == requestKey, ct);
            if (receipt != null) return receipt.Input == fingerprint
                ? Resp<object>.Ok(JsonSerializer.Deserialize<JsonElement>(receipt.Result))
                : Resp<object>.Fail("request conflict", 409);
            if (!Plans.TryGetValue<Plan>(input.PreviewId, out var plan) || plan == null || plan.LibraryId != id || plan.Owner != owner)
                return Resp<object>.Fail("preview changed or expired", 409);
            var state = await ReadAsync(db, ct);
            if (JsonSerializer.Serialize(state) != plan.Snapshot || plan.Paths.Any(p => Conflicts(p, id, state)) ||
                state.Drafts.Any(r => r.LibraryId == id && r.Reserved && !plan.Paths.Contains(r.Path)))
                return Resp<object>.Fail("library roots changed; preview again", 409);
            var current = await db.MediaLibraryRootDrafts.Where(r => r.LibraryId == id).ToArrayAsync(ct);
            db.MediaLibraryRootDrafts.RemoveRange(current.Where(r => !plan.Paths.Contains(r.Path)));
            foreach (var path in plan.Paths.Except(current.Select(r => r.Path)))
                db.MediaLibraryRootDrafts.Add(new() { LibraryId = id, Path = path, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(ct);
            var result = View(id, await ReadAsync(db, ct));
            db.Add(new MediaDecision { UserId = owner, RequestId = requestKey, Input = fingerprint, Result = JsonSerializer.Serialize(result) });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            Plans.Remove(input.PreviewId);
            return Resp<object>.Ok(result);
        }
        catch (DbUpdateException) { return Resp<object>.Fail("library roots changed; preview again", 409); }
        catch (DbException) { return Resp<object>.Fail("library roots changed; preview again", 409); }
        finally { Gate.Release(); }
    }
}
