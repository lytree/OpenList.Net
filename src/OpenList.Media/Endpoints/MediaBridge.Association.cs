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
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Media.Endpoints;

internal static partial class MediaBridgeEndpoints
{
    internal record Selection(string[] Paths, long? FileId = null, bool FilesOnly = false);
    internal record Confirmation(string PreviewId, string RequestId, string[] Paths);
    private record Candidate(string Path, long Size, long Stamp, string? Reason);
    private record Plan(long Owner, long LibraryId, string Root, string RootIdentity, long RootVersion, long? FileId, long? Revision,
        string? Original, Candidate[] Rows, MountScopeSnapshot Scope);
    private static readonly MemoryCache Plans = new(new MemoryCacheOptions { SizeLimit = 128 });

    internal record DisplayChange(long LibraryId, long ItemId, string Path, long Revision, bool Hidden, string RequestId);

    private static async Task<Resp<object>> SetDisplayAsync(long fileId, DisplayChange input,
        ClaimsPrincipal principal, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate, CancellationToken ct)
    {
        if (!principal.IsAdmin()) return Resp<object>.Fail("permission denied", 403);
        if (input.RequestId is not { Length: > 0 and <= 100 } || string.IsNullOrEmpty(input.Path))
            return Resp<object>.Fail("invalid request", 400);
        using var maintenance = gate.TryEnterBackgroundOperation();
        if (maintenance == null) return Resp<object>.Fail("maintenance", 409);
        using var rootLease = MediaRootOwnershipLease.TryRead(db);
        if (rootLease == null) return Resp<object>.Fail("library roots busy", 409);
        using var lease = MediaLibraryLease.TryAcquire(db, input.LibraryId);
        if (lease == null) return Resp<object>.Fail("library busy", 409);

        await using var displayTransaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        if(await PluginLandingQuarantine.BlocksPathAsync(db,mount,input.Path,ct))return Resp<object>.Fail("plugin_landing_path_review_required",409);
        var owner = principal.ToUser().Id;
        var encoded = JsonSerializer.Serialize(new { fileId, input });
        var saved = await db.Set<MediaDecision>().AsNoTracking()
            .SingleOrDefaultAsync(d => d.UserId == owner && d.RequestId == input.RequestId, ct);
        if (saved != null) return saved.Input == encoded
            ? Resp<object>.Ok(JsonSerializer.Deserialize<JsonElement>(saved.Result))
            : Resp<object>.Fail("request conflict", 409);

        var file = await db.MediaFiles.SingleOrDefaultAsync(f => f.Id == fileId && f.ItemId == input.ItemId &&
            f.Path == input.Path && db.MediaItems.Any(i => i.Id == f.ItemId && i.LibraryId == input.LibraryId), ct);
        if (file == null || file.Revision != input.Revision) return Resp<object>.Fail("selection changed", 409);
        var ownerRoots = await MediaActiveRootResolver.CaptureAsync(db, ct);
        if (!ownerRoots.OwnsForMutation(input.LibraryId, file.Path))
            return Resp<object>.Fail("root_conflict", 409);
        var row = await db.MediaSuppressions.SingleOrDefaultAsync(s => s.FileId == fileId, ct);
        if (row != null && (row.ItemId != file.ItemId || row.LibraryId != input.LibraryId))
            return Resp<object>.Fail("association changed", 409);
        if (input.Hidden && row == null)
            db.MediaSuppressions.Add(new() { FileId = fileId, ItemId = file.ItemId, LibraryId = input.LibraryId });
        if (!input.Hidden && row != null) db.MediaSuppressions.Remove(row);
        if (input.Hidden != (row != null)) file.Revision++;
        var result = new { fileId, input.Hidden };
        db.Add(new MediaDecision { UserId = owner, RequestId = input.RequestId, Input = encoded,
            Result = JsonSerializer.Serialize(result) });
        try
        {
            if(await PluginLandingQuarantine.BlocksPathAsync(db,mount,input.Path,ct))return Resp<object>.Fail("plugin_landing_path_review_required",409);
            await db.SaveChangesAsync(ct);
            await displayTransaction.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException) { return Resp<object>.Fail("selection changed", 409); }
        return Resp<object>.Ok(result);
    }

    // File-level reference management. The canonical /api/media/manage/association group
    // owns the preview and idempotency store; migrated legacy HTTP routes are retired.
    internal static void MapAssociationRoutes(RouteGroupBuilder g)
    {
        g.MapPost("/files/{fileId:long}/display", SetDisplayAsync);
        g.MapPost("/files/links", async (Selection input, OpenListDbContext db, MountService mount, CancellationToken ct) =>
        {
            if (input.Paths is not { Length: > 0 and <= 500 }) return Resp<object>.Fail("invalid selection", 400);
            var allowed=await PluginLandingQuarantine.AllowedPathsAsync(db,mount,input.Paths,ct);
            if(allowed==null)return Resp<object>.Fail("plugin_landing_path_review_required",409);
            var acceptedPaths=allowed.ToArray();
            var links = await (from f in db.MediaFiles.AsNoTracking()
                join i in db.MediaItems on f.ItemId equals i.Id
                where acceptedPaths.Contains(f.Path)
                select new { f.Path, f.ItemId, fileId = f.Id, i.Title, i.LibraryId, f.Revision,
                    hidden = db.MediaSuppressions.Any(s => s.FileId == f.Id && s.ItemId == i.Id && s.LibraryId == i.LibraryId),
                    missing = f.Availability == MediaAvailability.Missing })
                .ToListAsync(ct);
            return Resp<object>.Ok(links);
        });
        g.MapGet("/files/{fileId:long}/relink/candidates", RelinkCandidatesAsync);
        g.MapPost("/libraries/{id:long}/selection/preview", PreviewAsync);
        g.MapPost("/libraries/{id:long}/selection/confirm", ConfirmAsync);
    }

    private static async Task<MountScopeSnapshot?> CaptureAssociationScopeAsync(string path, OpenListDbContext db,
        MountService mount, CancellationToken ct)
    {
        var catalog = await MediaRootMountCatalog.LoadAsync(db, ct);
        if (catalog.DisabledBoundary(path) is not null || await MediaRootReservations.OverlapsAsync(db, path, ct, mount)) return null;
        var scope = mount.CaptureScope(path, catalog.Enabled);
        return scope.State == MountScopeStates.Ok &&
            MediaRootCoverageProof.ValidDigest(scope.ConfigurationDigest) &&
            MediaRootCoverageProof.ValidDigest(scope.RuntimeDigest) ? scope : null;
    }

    private static async Task<bool> AssociationScopeMatchesAsync(MountScopeSnapshot scope, OpenListDbContext db,
        MountService mount, CancellationToken ct)
    {
        var catalog = await MediaRootMountCatalog.LoadAsync(db, ct);
        return catalog.DisabledBoundary(scope.RootPath) is null &&
            !await MediaRootReservations.OverlapsAsync(db, scope.RootPath, ct, mount) &&
            mount.ValidateScope(scope, catalog.Enabled).State == MountScopeStates.Ok;
    }

    // 目录和显式文件允许重叠。只沿本次选择向下枚举，不穿过嵌套库边界。
    private static async Task<(string[] Paths, Candidate[] Skipped)> ExpandAsync(MediaLibrary lib, string[] input,
        OpenListDbContext db, MountService mount, CancellationToken ct)
    {
        var ownership = await MediaActiveRootResolver.CaptureAsync(db, ct);
        var rootKey = $"primary:{lib.Id}";
        var pending = new Queue<string>(input.Select(p => p == "/" ? p : p.TrimEnd('/')));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var videos = new List<string>();
        var skipped = new List<Candidate>();
        while (pending.TryDequeue(out var path))
        {
            ct.ThrowIfCancellationRequested();
            if (!seen.Add(path)) continue;
            if (seen.Count > 20000 || videos.Count + skipped.Count >= 2000)
                throw new InvalidDataException("selection_too_large");
            if (!ownership.Owns(lib.Id, rootKey, path))
            {
                skipped.Add(new(path, 0, 0, "outside_or_filtered"));
                continue;
            }
            try
            {
                var p = new UPath(path);
                if (mount.Root.DirectoryExists(p))
                {
                    foreach (var child in mount.Root.EnumeratePaths(p))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (pending.Count + seen.Count >= 20000) throw new InvalidDataException("selection_too_large");
                        pending.Enqueue(child.ToString());
                    }
                }
                else if (MediaNaming.IsVideoFile(path)) videos.Add(path);
                else if (input.Contains(path)) skipped.Add(new(path, 0, 0, "outside_or_filtered"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                skipped.Add(new(path, 0, 0, "unreadable"));
            }
        }
        return (videos.ToArray(), skipped.ToArray());
    }

    // The old identity is just as important as the new destination. A historic row
    // in a newly independent child library must not be repurposed by its former parent.
    private static async Task<bool> OwnsRelinkSourceAsync(MediaActiveRootResolver roots,
        OpenListDbContext db, MountService mount,long libraryId, long itemId, string sourcePath, CancellationToken ct)
    {
        if (!roots.OwnsForMutation(libraryId, sourcePath)) return false;
        var directory = await DirectoryWork.Query(db.MediaItems.IgnoreQueryFilters().AsNoTracking())
            .Where(i => i.Id == itemId && i.LibraryId == libraryId).Select(i => i.DirectoryPath).SingleOrDefaultAsync(ct);
        if (directory == null || !roots.OwnsForMutation(libraryId, directory)) return false;
        var paths = await db.MediaFiles.IgnoreQueryFilters().AsNoTracking()
            .Where(f => f.ItemId == itemId).Select(f => f.Path).ToListAsync(ct);
        var allowed=await PluginLandingQuarantine.AllowedPathsAsync(db,mount,paths.Append(sourcePath),ct);
        return allowed!=null&&allowed.Count==paths.Append(sourcePath).Distinct(StringComparer.Ordinal).Count()&&paths.All(p => roots.OwnsForMutation(libraryId, p));
    }

    private static async Task<Resp<object>> RelinkCandidatesAsync(long fileId, OpenListDbContext db, MountService mount, CancellationToken ct)
    {
        var source = await (from f in db.MediaFiles.AsNoTracking()
                            join item in db.MediaItems on f.ItemId equals item.Id
                            join library in db.MediaLibraries on item.LibraryId equals library.Id
                            where f.Id == fileId && f.Availability == MediaAvailability.Missing
                            select new { f.Path, f.Size, f.ItemId, library }).SingleOrDefaultAsync(ct);
        if (source == null) return Resp<object>.Fail("missing record changed", 409);
        var roots = await MediaActiveRootResolver.CaptureAsync(db, ct);
        if (!await OwnsRelinkSourceAsync(roots, db, mount, source.library.Id, source.ItemId, source.Path, ct))
            return Resp<object>.Fail("root_conflict", 409);
        var scope = await CaptureAssociationScopeAsync(source.library.Path, db, mount, ct);
        if (scope is null) return Resp<object>.Fail("source unavailable", 409);
        try
        {
            var scan = await ExpandAsync(source.library, [source.library.Path], db, mount, ct);
            var old = await db.MediaFiles.AsNoTracking().SingleAsync(f => f.Id == fileId, ct);
            var checkedFiles = await InspectAsync(source.library, scan.Paths, old, db, mount, ct);
            if (!await AssociationScopeMatchesAsync(scope, db, mount, ct))
                return Resp<object>.Fail("mount changed", 409);
            var choices = checkedFiles.Where(c => c.Reason == null)
                .OrderByDescending(c => c.Path == source.Path)
                .ThenByDescending(c => Path.GetFileName(c.Path) == Path.GetFileName(source.Path))
                .ThenBy(c => c.Path, StringComparer.Ordinal).Take(30);
            return Resp<object>.Ok(new { original = source.Path, size = source.Size, choices, incomplete = scan.Skipped.Length > 0 });
        }
        catch (InvalidDataException) { return Resp<object>.Fail("selection_too_large", 400); }
    }

    private static async Task<Candidate[]> InspectAsync(MediaLibrary lib, string[] paths, MediaFile? old,
        OpenListDbContext db, MountService mount, CancellationToken ct,string[]? explicitlySelected=null)
    {
        var permitted=await PluginLandingQuarantine.AllowedPathsAsync(db,mount,paths,ct);
        var ownership = await MediaActiveRootResolver.CaptureAsync(db, ct);
        var filter = MediaLibraryFilter.Create(lib.IncludeRegexes, lib.ExcludeRegexes, lib.Path);
        var occupied = new HashSet<string>(StringComparer.Ordinal);
        foreach (var batch in paths.Chunk(400))
            occupied.UnionWith(await db.MediaFiles.AsNoTracking().Where(f => batch.Contains(f.Path)).Select(f => f.Path).ToListAsync(ct));
        var rows = new List<Candidate>();
        foreach (var path in paths.Distinct(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if(permitted==null||!permitted.Contains(path)){if(explicitlySelected?.Contains(path,StringComparer.OrdinalIgnoreCase)==true)rows.Add(new(path,0,0,"plugin_landing_path_review_required"));continue;}
            if (!ownership.Owns(lib.Id, $"primary:{lib.Id}", path) || path == lib.Path ||
                !MediaNaming.IsVideoFile(path) || !filter.IsIncluded(path))
            { rows.Add(new(path, 0, 0, "outside_or_filtered")); continue; }
            if (occupied.Contains(path) && path != old?.Path)
            { rows.Add(new(path, 0, 0, "occupied")); continue; }
            try
            {
                var p = new UPath(path);
                if (!mount.Root.FileExists(p)) { rows.Add(new(path, 0, 0, "not_found")); continue; }
                var size = mount.Root.GetFileLength(p);
                if (size <= 0) { rows.Add(new(path, size, 0, "empty_file")); continue; }
                rows.Add(new(path, size, mount.Root.GetLastWriteTime(p).Ticks, old != null && old.Size != size ? "size_changed" : null));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            { rows.Add(new(path, 0, 0, "unreadable")); }
        }
        return rows.ToArray();
    }

    private static async Task<Resp<object>> PreviewAsync(long id, Selection input, OpenListDbContext db,
        MountService mount, ClaimsPrincipal principal, CancellationToken ct)
    {
        if (input.Paths is not { Length: > 0 and <= 100 } || input.Paths.Any(string.IsNullOrWhiteSpace) ||
            input.FileId != null && input.Paths.Length != 1) return Resp<object>.Fail("invalid selection", 400);
        var lib = await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(l => l.Id == id, ct);
        if (lib == null) return Resp<object>.Fail("library not found", 404);
        MediaFile? old = null;
        if (input.FileId != null)
        {
            old = await db.MediaFiles.AsNoTracking().SingleOrDefaultAsync(f => f.Id == input.FileId &&
                f.Availability == MediaAvailability.Missing && db.MediaItems.Any(i => i.Id == f.ItemId && i.LibraryId == id), ct);
            if (old == null) return Resp<object>.Fail("missing record changed", 409);
            var roots = await MediaActiveRootResolver.CaptureAsync(db, ct);
            if (!await OwnsRelinkSourceAsync(roots, db, mount, id, old.ItemId, old.Path, ct))
                return Resp<object>.Fail("root_conflict", 409);
        }
        var scope = await CaptureAssociationScopeAsync(lib.Path, db, mount, ct);
        if (scope is null) return Resp<object>.Fail("source unavailable", 409);
        Candidate[] rows;
        if (old == null && !input.FilesOnly)
        {
            try
            {
                var expansion = await ExpandAsync(lib, input.Paths, db, mount, ct);
                var inspected = await InspectAsync(lib, expansion.Paths, null, db, mount, ct,input.Paths);
                var permittedSkipped = await PluginLandingQuarantine.AllowedPathsAsync(db, mount, expansion.Skipped.Select(x => x.Path), ct);
                rows = [.. inspected, .. expansion.Skipped.Where(x => permittedSkipped?.Contains(x.Path) == true || input.Paths.Contains(x.Path, StringComparer.OrdinalIgnoreCase))];
            }
            catch (InvalidDataException) { return Resp<object>.Fail("selection_too_large", 400); }
        }
        else rows = await InspectAsync(lib, input.Paths, old, db, mount, ct,input.Paths);
        if (!await AssociationScopeMatchesAsync(scope, db, mount, ct))
            return Resp<object>.Fail("mount changed", 409);
        var previewId = Guid.NewGuid().ToString("N");
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
        Plans.Set(previewId, new Plan(principal.ToUser().Id, id, lib.Path, lib.RootIdentity, lib.RootVersion, old?.Id, old?.Revision, old?.Path, rows, scope),
            new MemoryCacheEntryOptions { Size = 1, AbsoluteExpiration = expiresAt });
        return Resp<object>.Ok(new { previewId, expiresAt, original = old?.Path, rows });
    }

    private static async Task<Resp<object>> ConfirmAsync(long id, Confirmation input, OpenListDbContext db,
        IFileSystemService fs, MountService mount, ClaimsPrincipal principal, IOperationMaintenanceGate gate, CancellationToken ct)
    {
        var owner = principal.ToUser().Id;
        using var maintenance = gate.TryEnterBackgroundOperation();
        if (maintenance == null) return Resp<object>.Fail("maintenance", 409);
        using var ownershipLease = MediaRootOwnershipLease.TryRead(db);
        if (ownershipLease is null) return Resp<object>.Fail("library roots busy", 409);
        using var lease = MediaLibraryLease.TryAcquire(db, id);
        if (lease == null) return Resp<object>.Fail("library busy", 409);
        if (input.Paths is not { Length: > 0 and <= 2000 } || input.RequestId is not { Length: > 0 and <= 100 } ||
            string.IsNullOrEmpty(input.PreviewId)) return Resp<object>.Fail("invalid request", 400);
        var permitted=await PluginLandingQuarantine.AllowedPathsAsync(db,mount,input.Paths,ct);
        if(permitted==null||permitted.Count!=input.Paths.Distinct(StringComparer.Ordinal).Count())return Resp<object>.Fail("plugin_landing_path_review_required",409);
        var encoded = JsonSerializer.Serialize(new { id, input });
        var saved = await db.Set<MediaDecision>().AsNoTracking().SingleOrDefaultAsync(d => d.UserId == owner && d.RequestId == input.RequestId, ct);
        if (saved != null) return saved.Input == encoded ? Resp<object>.Ok(JsonSerializer.Deserialize<JsonElement>(saved.Result)) :
            Resp<object>.Fail("request conflict", 409);
        if (!Plans.TryGetValue<Plan>(input.PreviewId, out var plan) || plan == null || plan.Owner != owner || plan.LibraryId != id ||
            input.Paths.Distinct(StringComparer.Ordinal).Count() != input.Paths.Length || input.Paths.Any(p => !plan.Rows.Any(r => r.Path == p && r.Reason == null)))
            return Resp<object>.Fail("selection changed", 409);
        var lib = await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(l => l.Id == id, ct);
        if (lib is null) return Resp<object>.Fail("selection changed", RespCodes.Conflict);
        var old = plan.FileId == null ? null : await db.MediaFiles.SingleOrDefaultAsync(f => f.Id == plan.FileId, ct);
        if (lib.Path != plan.Root || lib.RootIdentity != plan.RootIdentity || lib.RootVersion != plan.RootVersion || plan.FileId != null && (old == null || old.Path != plan.Original ||
            old.Availability != MediaAvailability.Missing || old.Revision != plan.Revision))
            return Resp<object>.Fail("source changed", 409);
        var roots = await MediaActiveRootResolver.CaptureAsync(db, ct);
        if (old != null && !await OwnsRelinkSourceAsync(roots, db, mount, id, old.ItemId, old.Path, ct))
            return Resp<object>.Fail("root_conflict", 409);
        if (!await AssociationScopeMatchesAsync(plan.Scope, db, mount, ct))
            return Resp<object>.Fail("mount changed", 409);
        var current = await InspectAsync(lib, input.Paths, old, db, mount, ct,input.Paths);
        var accepted = current.Where(r => r.Reason == null && plan.Rows.Contains(r)).ToArray();
        if (!await AssociationScopeMatchesAsync(plan.Scope, db, mount, ct))
            return Resp<object>.Fail("mount changed", 409);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var transactionPaths=await PluginLandingQuarantine.AllowedPathsAsync(db,mount,input.Paths,ct);
        if(transactionPaths==null||transactionPaths.Count!=input.Paths.Distinct(StringComparer.Ordinal).Count()||old!=null&&await PluginLandingQuarantine.BlocksPathAsync(db,mount,old.Path,ct))
            return Resp<object>.Fail("plugin_landing_path_review_required",409);
        if (old != null && accepted.Length == 1)
        {
            var item = await db.MediaItems.SingleAsync(i => i.Id == old.ItemId && i.LibraryId == id, ct);
            if(!DirectoryWork.IsDirectory(item))return Resp<object>.Fail("directory conflict",409);
            var series = new SeriesFolders(lib.Path, lib.SeriesFoldersJson);
            var dir = series.Resolve(accepted[0].Path);
            if (!roots.OwnsForMutation(id, dir))
                return Resp<object>.Fail("root_conflict", 409);
            if (dir != item.DirectoryPath)
            {
                if (await db.MediaFiles.AnyAsync(f => f.ItemId == item.Id && f.Id != old.Id, ct)
                    || await db.MediaItems.IgnoreQueryFilters().AnyAsync(i => i.LibraryId == id && i.DirectoryPath == dir, ct))
                    return Resp<object>.Fail("directory conflict", 409);
                item.DirectoryPath = dir;
                series.ApplyType(item);
            }
            old.Path = accepted[0].Path;
            old.Availability = MediaAvailability.Available;
            old.MissingSince = null;
            old.Disposition = MediaRetentionDisposition.Available;
            old.RetentionReasons = old.LastVerifiedRunId = null;
            old.Revision++;
            db.Add(new MediaMaintenanceEvidence { ItemId = old.ItemId, Kind = "manual_relink" });
        }
        else if (accepted.Length > 0)
        {
            var session = await MediaScanSession.CreateRootScopedAsync(db, fs, id, lib.Path, lib.Type, ct,
                path => roots.Owns(id, $"primary:{id}", path));
            try
            {
                await session.FlushAsync(accepted.Select(r => new MediaFileCandidate(r.Path, r.Size,
                    new DateTimeOffset(r.Stamp, TimeSpan.Zero))).ToList(), DateTimeOffset.UtcNow, ct);
            }
            catch (MediaScanIncompleteException ex) when (ex.Code == MediaScanFailureCodes.RootConflict)
            {
                return Resp<object>.Fail("root_conflict", 409);
            }
        }
        var finalPaths=await PluginLandingQuarantine.AllowedPathsAsync(db,mount,input.Paths,ct);
        if(finalPaths==null||finalPaths.Count!=input.Paths.Distinct(StringComparer.Ordinal).Count())return Resp<object>.Fail("plugin_landing_path_review_required",409);
        var result = new { applied = accepted.Select(r => r.Path).ToArray(), skipped = current.Except(accepted).Select(r => r.Path).ToArray() };
        db.Add(new MediaDecision { UserId = owner, RequestId = input.RequestId, Input = encoded, Result = JsonSerializer.Serialize(result) });
        if (!await AssociationScopeMatchesAsync(plan.Scope, db, mount, ct))
            return Resp<object>.Fail("mount changed", 409);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        Plans.Remove(input.PreviewId);
        return Resp<object>.Ok(result);
    }

}
