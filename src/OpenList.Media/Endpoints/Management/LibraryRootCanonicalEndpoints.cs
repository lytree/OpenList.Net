using System.Data;
using System.Data.Common;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

internal static partial class LibraryRootDraftEndpoints
{
    internal sealed record CanonicalInput(string Generation);

    // Explicitly project the already-complete, still-authorized read-only source into
    // real MediaItem and MediaFile identities. Never traverse or mutate source bytes here.
    private static async Task<Resp<object>> CanonicalizePilotAsync(long id, long draftId, CanonicalInput input,
        ClaimsPrincipal principal, OpenListDbContext db, MountService mount,
        IOperationMaintenanceGate maintenance, CancellationToken ct)
    {
        var owner = principal.ToUser().Id;
        if (owner <= 0 || !Guid.TryParseExact(input.Generation, "N", out _))
            return Resp<object>.Fail("invalid canonical index request", 400);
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
            var valid = await ResolvePilot(id, draftId, input.Generation, owner, db, mount, ct);
            if (valid == null) return Resp<object>.Fail("pilot unavailable; reindex required", 409);
            var (evidence, context) = valid.Value;
            var grant = await db.MediaRootPilots.SingleAsync(p => p.DraftId == draftId, ct);
            if (grant.Generation != evidence.Generation) return Resp<object>.Fail("pilot changed", 409);
            var error = await ProjectCanonicalAsync(id, draftId, grant, context, db, mount, ct);
            if (error != null) return Resp<object>.Fail(error, 409);
            if (await ResolvePilot(id, draftId, input.Generation, owner, db, mount, ct) == null)
                return Resp<object>.Fail("pilot changed; retry", 409);
            await tx.CommitAsync(ct);
            return Resp<object>.Ok(PilotView(grant, "ready", true));
        }
        catch (DbUpdateException) { return Resp<object>.Fail("canonical index conflict", 409); }
        catch (DbException) { return Resp<object>.Fail("canonical index conflict", 409); }
        finally { Gate.Release(); }
    }

    // Caller holds the root/library write leases and a serializable transaction.
    private static async Task<string?> ProjectCanonicalAsync(long id, long draftId, MediaRootPilot grant,
        PilotContext context, OpenListDbContext db, MountService mount,CancellationToken ct)
    {
        var root = context.Draft.Path;
        if(await PluginLandingQuarantine.BlocksRootAsync(db,mount,root,ct))return "plugin_landing_path_review_required";
        var candidates = await db.MediaRootPilotFiles.AsNoTracking().Where(f => f.DraftId == draftId)
            .OrderBy(f => f.Ordinal).Take(PilotMaxFiles + 1).ToArrayAsync(ct);
        if (candidates.Length != grant.FileCount || candidates.Length > PilotMaxFiles ||
            candidates.Where((f, n) => f.Ordinal != n + 1).Any() ||
            candidates.Any(f => !ValidPilotRelativePath(f.RelativePath) || f.Size < 0 ||
                f.ModifiedUtcTicks < DateTime.MinValue.Ticks || f.ModifiedUtcTicks > DateTime.MaxValue.Ticks ||
                !MediaNaming.IsVideoFile(Path.GetFileName(f.RelativePath))) ||
            candidates.Select(f => f.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != candidates.Length)
            return "pilot index inconsistent";
        // Read all historic rows first: silently filtering a conflicting origin would
        // allow a new directory identity to be projected over retained evidence.
        var rawItems = await db.MediaItems.IgnoreQueryFilters().Where(i => i.SourceRootDraftId == draftId)
            .ToListAsync(ct);
        if (rawItems.Any(i => !DirectoryWork.IsDirectory(i))) return "canonical index has non-directory work";
        var items = rawItems.Select(DirectoryWork.Require).ToDictionary(i => i.Path, i => i.Item, StringComparer.Ordinal);
        var files = (await db.MediaFiles.IgnoreQueryFilters().Where(f => f.SourceRootDraftId == draftId)
            .ToListAsync(ct)).ToDictionary(f => f.Path, StringComparer.Ordinal);
        // Keep IDs and historical rows alive through reindex. Old generation records
        // will not appear in ordinary browse, even when a source no longer contains them.
        var series = new SeriesFolders(root, context.Library.SeriesFoldersJson);
        var now = DateTimeOffset.UtcNow;
        var groupings = candidates.GroupBy(f => series.Resolve(root + "/" + f.RelativePath), StringComparer.Ordinal).ToArray();
        if (groupings.Any(g => !MediaScanRootPlan.Contains(root, g.Key)))
            return "canonical grouping outside root";
        foreach (var group in groupings)
        {
            ct.ThrowIfCancellationRequested();
            if (!items.TryGetValue(group.Key, out var item))
            {
                item = series.NewItem(id, context.Library.Type, group.Key, now);
                db.MediaItems.Add(item);
                items.Add(group.Key, item);
            }
            item.SourceRootDraftId = draftId;
            item.SourceRootIdentity = grant.ReservationIdentity;
            item.SourceRootVersion = grant.ReservationVersion;
            item.SourceRootGeneration = grant.Generation;
            item.Status = MediaItemStatus.Ignored; // never queue old background scraper
        }
        await db.SaveChangesAsync(ct);
        foreach (var group in groupings)
        {
            var item = items[group.Key];
            foreach (var candidate in group)
            {
                var path = root + "/" + candidate.RelativePath;
                if (!MediaScanRootPlan.Contains(root, path)) return "canonical path outside root";
                if (!files.TryGetValue(path, out var file))
                {
                    file = new MediaFile { ItemId = item.Id, Path = path, CreatedAt = now };
                    db.MediaFiles.Add(file);
                }
                else if (file.ItemId != item.Id)
                    return "canonical grouping changed; preserve prior association";
                file.SourceRootDraftId = draftId;
                file.SourceRootIdentity = grant.ReservationIdentity;
                file.SourceRootVersion = grant.ReservationVersion;
                file.SourceRootGeneration = grant.Generation;
                file.Size = candidate.Size;
                file.Availability = MediaAvailability.Available;
                file.ScrapeEnabled = false;
            }
        }
        grant.CanonicalGeneration = grant.Generation;
        await db.SaveChangesAsync(ct);
        return null;
    }

    // Clearing derived entries is a distinct action, only after stopping authorization.
    // Refuse if any user evidence has attached; never delete data/files as part of release.
    private static async Task<Resp<object>> ClearCanonicalPilotAsync(long id, long draftId, ClaimsPrincipal principal,
        OpenListDbContext db, IOperationMaintenanceGate maintenance, CancellationToken ct)
    {
        var owner = principal.ToUser().Id;
        if (owner <= 0) return Resp<object>.Fail("permission denied", 403);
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
            var grant = await db.MediaRootPilots.SingleOrDefaultAsync(p => p.DraftId == draftId && p.LibraryId == id, ct);
            if (await AdditionalRenameExecutionLedger.BlocksRootAsync(db,id,draftId,ct))
                return Resp<object>.Fail("rename execution requires manual review",409);
            if (grant == null || grant.Enabled || grant.OwnerId != owner)
                return Resp<object>.Fail("disable owned canonical index first", 409);
            var items = db.MediaItems.IgnoreQueryFilters().Where(i => i.SourceRootDraftId == draftId);
            var files = db.MediaFiles.IgnoreQueryFilters().Where(f => f.SourceRootDraftId == draftId);
            if (await items.AnyAsync(i => i.WorkOrigin != MediaWorkOrigin.Directory || i.DirectoryPath == null ||
                i.LibraryId != id || i.SourceRootIdentity != grant.ReservationIdentity ||
                i.SourceRootVersion != grant.ReservationVersion || i.MetadataProvider != null || i.FieldOwnersJson != null ||
                i.Status != MediaItemStatus.Ignored, ct) ||
                await files.AnyAsync(f => f.SourceRootIdentity != grant.ReservationIdentity ||
                f.SourceRootVersion != grant.ReservationVersion || !items.Any(i => i.Id == f.ItemId), ct) ||
                await db.MediaFiles.IgnoreQueryFilters().AnyAsync(f => items.Any(i => i.Id == f.ItemId) && f.SourceRootDraftId != draftId, ct) ||
                await db.UserMediaStates.AnyAsync(s => items.Any(i => i.Id == s.ItemId), ct) ||
                await db.UserMediaFileStates.AnyAsync(s => files.Any(f => f.Id == s.FileId), ct) ||
                await db.MediaWatchSessions.AnyAsync(s => items.Any(i => i.Id == s.ItemId), ct) ||
                await db.MediaPlaylistItems.AnyAsync(s => items.Any(i => i.Id == s.ItemId), ct) ||
                await db.Set<PlaybackMarks>().AnyAsync(s => files.Any(f => f.Id == s.FileId), ct) ||
                await db.MediaItemTags.AnyAsync(s => items.Any(i => i.Id == s.ItemId), ct) ||
                await db.MediaItemPersons.AnyAsync(s => items.Any(i => i.Id == s.ItemId), ct) ||
                await db.Set<MediaMaintenanceEvidence>().AnyAsync(s => items.Any(i => i.Id == s.ItemId), ct) ||
                await db.Set<LibraryFieldValue>().AnyAsync(s => items.Any(i => i.Id == s.ItemId), ct))
                return Resp<object>.Fail("canonical index has conflicting or retained records", 409);
            await files.ExecuteDeleteAsync(ct);
            await items.ExecuteDeleteAsync(ct);
            grant.CanonicalGeneration = null;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Resp<object>.Ok(PilotView(grant, "disabled"));
        }
        catch (DbUpdateException) { return Resp<object>.Fail("canonical clear conflict", 409); }
        catch (DbException) { return Resp<object>.Fail("canonical clear conflict", 409); }
        finally { Gate.Release(); }
    }

    internal static async Task<string[]> ReadableCanonicalGenerationsAsync(long owner, OpenListDbContext db,
        MountService mount, CancellationToken ct)
    {
        if (owner <= 0) return [];
        var grants = await db.MediaRootPilots.AsNoTracking().Where(p => p.OwnerId == owner && p.Enabled &&
            p.CanonicalGeneration == p.Generation).OrderBy(p => p.DraftId).Take(33).ToArrayAsync(ct);
        if (grants.Length > 32) return [];
        var generations = new List<string>();
        foreach (var grant in grants)
            if (await ResolvePilot(grant.LibraryId, grant.DraftId, grant.Generation, owner, db, mount, ct) != null)
                generations.Add(grant.Generation);
        return generations.ToArray();
    }

    internal static async Task<bool> CanReadCanonicalItemAsync(MediaItem item, long owner, OpenListDbContext db,
        MountService? mount, CancellationToken ct)
    {
        if (mount == null || owner <= 0 || db.ReadableAdditionalOwnerId != owner || item.SourceRootDraftId is not long draft ||
            item.SourceRootGeneration is not string generation || !db.ReadableAdditionalGenerations.Contains(generation)) return false;
        var grant = await ResolvePilot(item.LibraryId, draft, generation, owner, db, mount, ct);
        return grant != null && grant.Value.Grant.CanonicalGeneration == generation &&
            item.SourceRootIdentity == grant.Value.Grant.ReservationIdentity &&
            item.SourceRootVersion == grant.Value.Grant.ReservationVersion &&
            MediaScanRootPlan.Contains(grant.Value.Context.Draft.Path, item.DirectoryPath);
    }

    internal static async Task<List<MediaFile>> CanonicalFilesAsync(MediaItem item, List<MediaFile> files, long owner,
        OpenListDbContext db, MountService? mount, CancellationToken ct)
    {
        if (!await CanReadCanonicalItemAsync(item, owner, db, mount, ct)) return [];
        var valid = await ResolvePilot(item.LibraryId, item.SourceRootDraftId!.Value, item.SourceRootGeneration!, owner, db, mount!, ct);
        if (valid == null) return [];
        var root = valid.Value.Context.Draft.Path;
        var entries = await db.MediaRootPilotFiles.AsNoTracking().Where(p => p.DraftId == item.SourceRootDraftId)
            .ToDictionaryAsync(p => root + "/" + p.RelativePath, StringComparer.Ordinal, ct);
        return files.Where(f => f.SourceRootDraftId == item.SourceRootDraftId && f.SourceRootIdentity == item.SourceRootIdentity &&
            f.SourceRootVersion == item.SourceRootVersion && f.SourceRootGeneration == item.SourceRootGeneration &&
            entries.TryGetValue(f.Path, out var entry) && f.Size == entry.Size && ValidPilotRelativePath(entry.RelativePath) &&
            MediaScanRootPlan.Contains(root, f.Path)).ToList();
    }

    internal static async Task<IResult> StreamCanonicalFileAsync(MediaFile file, long itemId, HttpContext http,
        ClaimsPrincipal principal, OpenListDbContext db, MountService mount, IOperationMaintenanceGate maintenance, CancellationToken ct)
    {
        var item = await db.MediaItems.AsNoTracking().SingleOrDefaultAsync(i => i.Id == itemId, ct);
        if (item == null || !await CanReadCanonicalItemAsync(item, principal.ToUser().Id, db, mount, ct))
            return Results.NotFound();
        var valid = await ResolvePilot(item.LibraryId, item.SourceRootDraftId!.Value, item.SourceRootGeneration!, principal.ToUser().Id, db, mount, ct);
        if (valid == null) return Results.NotFound();
        var root = valid.Value.Context.Draft.Path;
        if (!MediaScanRootPlan.Contains(root, file.Path) || file.Path.Length <= root.Length + 1) return Results.NotFound();
        var relative = file.Path[(root.Length + 1)..];
        var entry = await db.MediaRootPilotFiles.AsNoTracking().SingleOrDefaultAsync(p => p.DraftId == item.SourceRootDraftId &&
            p.RelativePath == relative, ct);
        return entry == null ? Results.NotFound() : await StreamPilotFileAsync(item.LibraryId, item.SourceRootDraftId.Value,
            item.SourceRootGeneration!, entry.Ordinal, http, principal, db, mount, maintenance, ct);
    }
}
