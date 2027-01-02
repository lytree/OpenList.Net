using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

internal static class MediaWorkflowEndpoints
{
    internal sealed record PolicyInput(string Mode, string? Provider, bool AutoSync, long Revision);
    internal sealed record WorkInput(string Title, int? Year);
    internal sealed record Decision(Guid ResourceId, long Revision, string Action, long? ItemId, string? Title,
        string? Edition, int? Season, int? Episode, int? Segment);
    internal sealed record Membership(long ItemId, long Revision, string Action);
    internal sealed record Selection(string Path);

    internal static void MapWorkflow(this RouteGroupBuilder manage)
    {
        var group = manage.MapGroup("/workflow/{id:long}");
        group.MapGet("", Read);
        group.MapPost("/policy", Configure);
        group.MapPost("/works", CreateWork);
        group.MapPost("/selection", SelectFile);
        group.MapPost("/decision", Decide);
        group.MapPost("/membership", ChangeMembership);
    }

    private static Resp<object> Conflict(string message) => Resp<object>.Fail(message, 409);

    private static async Task<Resp<object>> SelectFile(long id, Selection input, OpenListDbContext db,
        IFileSystemService fs, MountService mount, CancellationToken ct)
    {
        using var roots = MediaRootOwnershipLease.TryRead(db);
        using var lease = MediaLibraryLease.TryAcquire(db, id);
        var lib = await db.MediaLibraries.FindAsync([id], ct);
        if (roots == null || lease == null || lib == null || !MediaScanRootPlan.IsCanonicalPath(input.Path) ||
            !MediaScanRootPlan.Contains(lib.Path, input.Path) || !MediaNaming.IsVideoFile(input.Path) ||
            !await db.Set<MediaWorkflowPolicy>().AnyAsync(x => x.LibraryId == id, ct) ||
            await MediaRootReservations.OverlapsAsync(db, input.Path, ct, mount)) return Conflict("source unavailable");
        var stat = await fs.GetAsync(new FsGetReq { Path = input.Path }, User.System("resource-selection"), ct);
        if (stat.Code != 200 || stat.Data is not { IsDir: false } obj) return Conflict("source unavailable");
        await MediaWorkflow.ObserveAsync(db, id, [new(input.Path, obj.Size, obj.Modified)], ct);
        return Resp<object>.Ok(new { selected = true });
    }

    private static async Task<Resp<object>> Read(long id, OpenListDbContext db, CancellationToken ct)
    {
        var policy = await db.Set<MediaWorkflowPolicy>().FindAsync([id], ct);
        var candidates = await (from c in db.Set<ResourceDiscoveryCandidate>()
            join r in db.Set<ResourceCatalogEntry>() on c.ResourceId equals r.Id
            where c.LibraryId == id && (c.Status == "pending" || c.Status == "review")
            orderby r.CurrentPath
            select new { c.ResourceId, c.Revision, c.Status, r.CurrentPath, r.Size }).Take(200).ToListAsync(ct);
        var works = await (from l in db.Set<MediaLibraryItemLink>()
            join w in db.Set<MediaWorkOwnership>() on l.ItemId equals w.ItemId
            join i in db.MediaItems on w.ItemId equals i.Id
            where l.LibraryId == id && l.Status == "included"
            orderby i.Id descending
            select new { i.Id, i.Title, w.PrimaryLibraryId, w.Revision }).Take(200).ToListAsync(ct);
        var sync = await (from s in db.Set<MediaSyncRecord>() join w in db.Set<MediaWorkOwnership>() on s.ItemId equals w.ItemId
            where w.PrimaryLibraryId == id orderby s.FileId descending
            select new { s.ItemId, s.FileId, s.Kind, s.Status }).Take(200).ToListAsync(ct);
        return Resp<object>.Ok(new { policy, candidates, works, sync });
    }

    private static async Task<Resp<object>> Configure(long id, PolicyInput input, OpenListDbContext db, CancellationToken ct)
    {
        using var lease = MediaLibraryLease.TryAcquire(db, id);
        if (lease == null || !await db.MediaLibraries.AnyAsync(l => l.Id == id, ct)) return Conflict("library unavailable");
        if (input.Mode is not ("manual" or "missing" or "high") || input.Provider?.Length > 32)
            return Conflict("invalid policy");
        var policy = await db.Set<MediaWorkflowPolicy>().FindAsync([id], ct);
        if ((policy?.Revision ?? 0) != input.Revision) return Conflict("policy changed");
        if (policy == null)
        {
            if (await db.Set<MediaLibraryItemLink>().AnyAsync(x => x.LibraryId == id, ct))
                return Conflict("review experimental links before enrollment");
            policy = new MediaWorkflowPolicy { LibraryId = id };
            db.Add(policy);
        }
        else policy.Revision++;
        policy.Mode = input.Mode;
        policy.Provider = string.IsNullOrWhiteSpace(input.Provider) ? null : input.Provider.Trim();
        policy.AutoSync = input.AutoSync;
        await db.SaveChangesAsync(ct);
        return Resp<object>.Ok(policy);
    }

    private static async Task<Resp<object>> CreateWork(long id, WorkInput input, OpenListDbContext db, CancellationToken ct)
    {
        using var lease = MediaLibraryLease.TryAcquire(db, id);
        var lib = await db.MediaLibraries.FindAsync([id], ct);
        if (lease == null || lib == null || string.IsNullOrWhiteSpace(input.Title) || input.Title.Length > 250 ||
            !await db.Set<MediaWorkflowPolicy>().AnyAsync(x => x.LibraryId == id, ct)) return Conflict("invalid library or title");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var item = await NewWork(db, lib, input.Title, input.Year, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Resp<object>.Ok(new { item.Id });
    }

    private static async Task<MediaItem> NewWork(OpenListDbContext db, MediaLibrary lib, string title, int? year, CancellationToken ct)
    {
        var item = new MediaItem { LibraryId = lib.Id, Type = lib.Type, Title = title.Trim(), Year = year,
            DirectoryPath = lib.Path.TrimEnd('/') + "/.openlist-works/" + Guid.NewGuid().ToString("N"),
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        db.Add(item);
        await db.SaveChangesAsync(ct);
        db.Add(new MediaWorkOwnership { ItemId = item.Id, PrimaryLibraryId = lib.Id });
        db.Add(new MediaLibraryItemLink { ItemId = item.Id, LibraryId = lib.Id });
        return item;
    }

    private static async Task<Resp<object>> Decide(long id, Decision input, OpenListDbContext db,
        IFileSystemService fs, MountService mount, CancellationToken ct)
    {
        using var roots = MediaRootOwnershipLease.TryRead(db);
        using var lease = MediaLibraryLease.TryAcquire(db, id);
        if (roots == null || lease == null) return Conflict("library busy");
        var policy = await db.Set<MediaWorkflowPolicy>().FindAsync([id], ct);
        var lib = await db.MediaLibraries.FindAsync([id], ct);
        var c = await db.Set<ResourceDiscoveryCandidate>().FindAsync([id, input.ResourceId], ct);
        var r = await db.Set<ResourceCatalogEntry>().FindAsync([input.ResourceId], ct);
        if (lib == null || policy == null || c == null || r == null || c.Status is not ("pending" or "review") ||
            c.Revision != input.Revision || r.Revision != c.ObservedRevision) return Conflict("candidate changed");
        if (input.Action == "ignore")
        {
            c.Status = "ignored";
            c.Revision++;
            await db.SaveChangesAsync(ct);
            return Resp<object>.Ok(new { c.Status });
        }
        if (input.Action != "confirm" || input.Season < 0 || input.Episode < 0 || input.Segment < 0 ||
            string.IsNullOrWhiteSpace(input.Edition) || input.Edition.Length > 128 ||
            (lib.Type == MediaLibraryType.TvShow && (input.Season == null || input.Episode == null)) ||
            !MediaScanRootPlan.Contains(lib.Path, r.CurrentPath) || !MediaNaming.IsVideoFile(r.CurrentPath) ||
            await MediaRootReservations.OverlapsAsync(db, r.CurrentPath, ct, mount) ||
            mount.UploadIdentity(r.CurrentPath) != r.StorageIdentity) return Conflict("invalid edition or source");
        var stat = await fs.GetAsync(new FsGetReq { Path = r.CurrentPath }, User.System("resource-confirm"), ct);
        if (stat.Code != 200 || stat.Data is not { IsDir: false } obj ||
            MediaWorkflow.Hash($"{r.StorageIdentity}:{r.ActivePathDigest}:{obj.Size}:{obj.Modified.UtcTicks}") != c.ScopeDigest ||
            mount.UploadIdentity(r.CurrentPath) != r.StorageIdentity) return Conflict("rescan source");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await db.MediaFiles.IgnoreQueryFilters().AnyAsync(f => f.Path == r.CurrentPath, ct))
            return Conflict("existing file requires review");
        MediaItem item;
        if (input.ItemId is long itemId)
        {
            var existing = await db.MediaItems.SingleOrDefaultAsync(i => i.LibraryId == id && i.Id == itemId &&
                i.SourceRootDraftId == null, ct);
            if (existing == null) return Conflict("work unavailable");
            item = existing;
            var owner = await db.Set<MediaWorkOwnership>().FindAsync([itemId], ct);
            if (owner == null)
            {
                db.Add(new MediaWorkOwnership { ItemId = itemId, PrimaryLibraryId = id });
                db.Add(new MediaLibraryItemLink { ItemId = itemId, LibraryId = id });
            }
            else if (owner.PrimaryLibraryId != id || owner.Archived) return Conflict("primary library changed");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(input.Title) || input.Title.Length > 250) return Conflict("title required");
            item = await NewWork(db, lib, input.Title, null, ct);
        }
        var edition = input.Edition.Trim();
        var unit = await db.Set<MediaPlaybackUnit>().SingleOrDefaultAsync(u => u.ItemId == item.Id &&
            u.VersionLabel == edition && u.Season == input.Season && u.Episode == input.Episode && u.Segment == input.Segment, ct);
        if (unit == null)
        {
            unit = new MediaPlaybackUnit { Id = Guid.NewGuid(), ItemId = item.Id, VersionLabel = edition,
                Season = input.Season, Episode = input.Episode, Segment = input.Segment };
            db.Add(unit);
        }
        var file = new MediaFile { ItemId = item.Id, Path = r.CurrentPath, Size = obj.Size, Season = input.Season,
            Episode = input.Episode, CreatedAt = DateTimeOffset.UtcNow, Availability = MediaAvailability.Available };
        db.Add(file);
        r.Size = obj.Size;
        c.Status = "confirmed";
        c.Revision++;
        await db.SaveChangesAsync(ct);
        db.Add(new MediaFileResourceLink { ItemId = item.Id, FileId = file.Id, UnitId = unit.Id, ResourceId = r.Id });
        db.Add(new MediaLibrarySourceLink { LibraryId = id, ItemId = item.Id, FileId = file.Id });
        foreach (var kind in await db.Set<MediaWorkAsset>().Where(x => x.ItemId == item.Id).Select(x => x.Kind).ToListAsync(ct))
            db.Add(new MediaSyncRecord { ItemId = item.Id, FileId = file.Id, Kind = kind });
        if (policy.Mode != "manual" && item.Status == MediaItemStatus.Pending)
            db.Add(new MediaDispatch { Id = Guid.NewGuid(), Consumer = "scrape", Kind = "work.confirmed",
                Payload = $"{item.Id}:{id}:{policy.Revision}" });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Resp<object>.Ok(new { item.Id, fileId = file.Id, unitId = unit.Id });
    }

    private static async Task<Resp<object>> ChangeMembership(long id, Membership input, OpenListDbContext db, CancellationToken ct)
    {
        using var roots = MediaRootOwnershipLease.TryWrite(db);
        var owner = await db.Set<MediaWorkOwnership>().FindAsync([input.ItemId], ct);
        var item = await db.MediaItems.SingleOrDefaultAsync(i => i.Id == input.ItemId && i.SourceRootDraftId == null, ct);
        if (roots == null || owner == null || owner.Archived || item == null || owner.Revision != input.Revision ||
            !await db.Set<MediaWorkflowPolicy>().AnyAsync(p => p.LibraryId == id, ct) ||
            !await db.Set<MediaWorkflowPolicy>().AnyAsync(p => p.LibraryId == item.LibraryId, ct))
            return Conflict("ownership changed");
        var link = await db.Set<MediaLibraryItemLink>().FindAsync([id, input.ItemId], ct);
        if (input.Action == "include" && link == null)
            db.Add(new MediaLibraryItemLink { LibraryId = id, ItemId = input.ItemId });
        else if (input.Action == "include" && link != null) { link.Status = "included"; link.Revision++; }
        else if (input.Action == "remove" && link != null && id != owner.PrimaryLibraryId && id != item.LibraryId)
        { link.Status = "removed"; link.Revision++; }
        else if (input.Action == "transfer" && link?.Status == "included") owner.PrimaryLibraryId = id;
        else return Conflict("invalid membership transition");
        owner.Revision++;
        await db.SaveChangesAsync(ct);
        return Resp<object>.Ok(new { owner.Revision, owner.PrimaryLibraryId });
    }
}
