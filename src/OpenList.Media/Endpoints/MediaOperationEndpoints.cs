using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Hosting;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Media.Endpoints;

internal static class MediaOperationEndpoints
{
    internal sealed record MoveInput(long? FileId, string? Name, string? TrashPath);
    internal sealed record TrashInput(string Directory);
    private static readonly SemaphoreSlim Gate = new(1);

    internal static void MapOrganizeOperations(this RouteGroupBuilder g)
    {
        g.MapGet("/libraries/{id:long}/operations", ListOperations);
        g.MapPost("/operations/{id:long}/{action}", Control);
        g.MapPost("/libraries/{id:long}/preview", Preview);
        g.MapPost("/libraries/{id:long}/trash", async (long id, TrashInput input, OpenListDbContext db, MountService mount,
            IOperationMaintenanceGate gate, CancellationToken ct) =>
        {
            using var maintenance = gate.TryEnterBackgroundOperation();
            if (maintenance is null) return Resp.Fail("maintenance", 409);
            using var rootLease = MediaRootOwnershipLease.TryWrite(db);
            if (rootLease is null) return Resp.Fail("library roots busy", 409);
            using var libraryLease = MediaLibraryLease.TryAcquire(db, id);
            if (libraryLease is null) return Resp.Fail("library busy", 409);
            var library = await db.MediaLibraries.FindAsync([id], ct);
            if (library is null) return Resp.Fail("Library missing", 404);
            var root = input.Directory;
            var roots = await MediaActiveRootResolver.CaptureAsync(db, ct);
            if (!Safe(root) || !await MediaRootOperationGuard.TrashSafeAsync(db, mount, roots, root, ct))
                return Resp.Fail("Choose a separate trash directory outside the library", 400);
            library.TrashDirectory = root;
            await db.SaveChangesAsync(ct);
            return Resp.Ok();
        });
        g.MapGet("/libraries/{id:long}/trash", async (long id, OpenListDbContext db, MountService mount, CancellationToken ct) =>
        {
            using var rootLease = MediaRootOwnershipLease.TryRead(db);
            if (rootLease is null) return Resp<object>.Fail("library roots busy", 409);
            var lib = await db.MediaLibraries.FindAsync([id], ct);
            var paths = new List<string>();
            var root = lib?.TrashDirectory ?? "";
            var roots = await MediaActiveRootResolver.CaptureAsync(db, ct);
            if (lib is not null && !string.IsNullOrWhiteSpace(root))
            {
                if (!Safe(root) || !await MediaRootOperationGuard.TrashSafeAsync(db, mount, roots, root, ct))
                    return Resp<object>.Fail("trash_unavailable", 409);
                var binding = await MediaRootOperationBinding.CaptureAsync(db, mount, id, true, [], ct);
                if (binding is null || !MediaCleanupService.NoLocalLink(mount, root, true) || !mount.Root.DirectoryExists(new UPath(root)))
                    return Resp<object>.Fail("trash_unavailable", 409);
                var pending = new Stack<UPath>();
                var start = new UPath(root + (lib.Path == "/" ? "" : lib.Path));
                if (mount.Root.DirectoryExists(start)) pending.Push(start);
                while (pending.TryPop(out var dir) && paths.Count < 500)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!MediaCleanupService.NoLocalLink(mount, dir.FullName, true))
                        return Resp<object>.Fail("trash_unavailable", 409);
                    foreach (var file in mount.Root.EnumerateItems(dir, SearchDepth.TopDirectoryOnly))
                    {
                        var path = file.Path.ToString();
                        if (!Safe(path) || path == dir.ToString() ||
                            !MediaRootPath.Contains(dir.ToString(), path)) continue;
                        if (!MediaCleanupService.NoLocalLink(mount, path, true))
                            return Resp<object>.Fail("trash_unavailable", 409);
                        var target = path[root.Length..];
                        if (!roots.OwnsForMutation(id, target)) continue;
                        if (file.IsDirectory) pending.Push(file.Path);
                        else paths.Add(path);
                        if (paths.Count >= 500) break;
                    }
                }
                if (!await MediaRootOperationBinding.MatchesAsync(db, mount, id, binding.Encode(), true, [], ct))
                    return Resp<object>.Fail("trash_unavailable", 409);
            }
            return Resp<object>.Ok(new { directory = lib?.TrashDirectory, paths });
        });
    }

    private static async Task<Resp<object>> ListOperations(long id, OpenListDbContext db, MountService mount, CancellationToken ct)
    {
        var rows = await db.Set<MediaOperation>().AsNoTracking().Where(j => j.LibraryId == id)
            .OrderByDescending(j => j.Id).Take(100).ToListAsync(ct);
        static bool Reviewable(MediaOperation row) => row.Kind is "rename" or "restore" &&
            row.State is "preview" or "failed" or "completed" or "interrupted";
        using var rootLease = MediaRootOwnershipLease.TryRead(db);
        var roots = rootLease is null ? null : await MediaActiveRootResolver.CaptureAsync(db, ct);
        var rename = roots != null && rows.Any(r => r.Kind == "rename" && Reviewable(r))
            ? await MediaRootOperationBinding.CaptureAsync(db, mount, id, false, [], ct) : null;
        var restore = roots != null && rows.Any(r => r.Kind == "restore" && Reviewable(r))
            ? await MediaRootOperationBinding.CaptureAsync(db, mount, id, true, [], ct) : null;
        bool RequiresReview(MediaOperation row)
        {
            if (!Reviewable(row)) return false;
            if (row.State == "interrupted" || roots is null || !Safe(row.Source) || !Safe(row.Target) ||
                !roots.OwnsForMutation(id, row.Target!)) return true;
            if (row.Kind == "rename")
                return !roots.OwnsForMutation(id, row.Source!) || rename?.EquivalentTo(row.RootBindingJson) != true;
            return restore?.EquivalentTo(row.RootBindingJson) != true || restore.TrashPath is not { } trash ||
                !row.Source!.StartsWith(trash + "/", StringComparison.Ordinal) || row.Source[trash.Length..] != row.Target;
        }
        // Only report current review eligibility; never fill, refresh or return historical grants.
        return Resp<object>.Ok(rows.Select(row => new
        {
            row.Id, row.LibraryId, row.Owner, row.Kind, row.State, row.FileId, row.Source, row.Target,
            row.Size, row.Stamp, row.Error, row.Updated, reviewRequired = RequiresReview(row)
        }).ToArray());
    }

    private static bool Safe(string? path) => MediaScanRootPlan.IsCanonicalPath(path) && path != "/" &&
        path!.Split('/').Skip(1).All(part => !part.Contains(':') && part == part.Trim());

    private static async Task<Resp<MediaOperation>> Preview(long id, MoveInput request, OpenListDbContext db, MountService mount,
        IOperationMaintenanceGate gate, CancellationToken ct)
    {
        using var maintenance = gate.TryEnterBackgroundOperation();
        if (maintenance is null) return Resp<MediaOperation>.Fail("maintenance", 409);
        using var rootLease = MediaRootOwnershipLease.TryRead(db);
        if (rootLease is null) return Resp<MediaOperation>.Fail("library roots busy", 409);
        using var libraryLease = MediaLibraryLease.TryAcquire(db, id);
        if (libraryLease is null) return Resp<MediaOperation>.Fail("library busy", 409);
        var roots = await MediaActiveRootResolver.CaptureAsync(db, ct);
        var lib = await db.MediaLibraries.FindAsync([id], ct);
        if (lib is null) return Resp<MediaOperation>.Fail("Library missing", 404);
        string source, target;
        if (request.FileId is long fileId)
        {
            var file = await db.MediaFiles.SingleOrDefaultAsync(f => f.Id == fileId &&
                db.MediaItems.Any(i => i.Id == f.ItemId && i.LibraryId == id), ct);
            if (file is null || !Safe(file.Path) || !roots.OwnsForMutation(id, file.Path) || string.IsNullOrWhiteSpace(request.Name) ||
                request.Name.Length > 220 || request.Name.Contains('/') || request.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return Resp<MediaOperation>.Fail("Invalid file or name", 400);
            source = file.Path;
            target = source[..(source.LastIndexOf('/') + 1)] + request.Name.Trim() + Path.GetExtension(source);
        }
        else
        {
            var root = lib.TrashDirectory ?? "";
            source = request.TrashPath ?? "";
            if (!Safe(root) || !Safe(source) || !source.StartsWith(root + "/", StringComparison.Ordinal) ||
                !await MediaRootOperationGuard.TrashSafeAsync(db, mount, roots, root, ct))
                return Resp<MediaOperation>.Fail("Invalid trash path", 400);
            target = source[root.Length..];
            if (!roots.OwnsForMutation(id, target)) return Resp<MediaOperation>.Fail("Invalid destination", 400);
        }
        if (!Safe(target) || !roots.OwnsForMutation(id, target) || !mount.Root.FileExists(new UPath(source)) || Occupied(mount, target))
            return Resp<MediaOperation>.Fail("Missing source or occupied target", 409);
        var restore = request.FileId is null;
        string[] libraryPaths = restore ? [target] : [source, target];
        var binding = await MediaRootOperationBinding.CaptureAsync(db, mount, id, restore, libraryPaths, ct);
        if (binding == null) return Resp<MediaOperation>.Fail(MediaRootOperationBinding.Conflict, 409);
        var job = new MediaOperation { LibraryId = id, Kind = restore ? "restore" : "rename",
            Source = source, Target = target, FileId = request.FileId, State = "preview",
            RootBindingJson = binding.Encode(),
            Size = mount.Root.GetFileLength(new UPath(source)), Stamp = mount.Root.GetLastWriteTime(new UPath(source)).Ticks };
        if (!await MediaRootOperationBinding.MatchesAsync(db, mount, id, job.RootBindingJson, restore, libraryPaths, ct))
            return Resp<MediaOperation>.Fail(MediaRootOperationBinding.Conflict, 409);
        db.Add(job);
        await db.SaveChangesAsync(ct);
        return Resp<MediaOperation>.Ok(job);
    }

    private static bool Occupied(MountService mount, string path) =>
        mount.Root.FileExists(new UPath(path)) || mount.Root.DirectoryExists(new UPath(path));

    private static async Task<Resp> Control(long id, string action, OpenListDbContext db, IServiceProvider sp, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var job = await db.Set<MediaOperation>().FindAsync([id], ct);
            if (job is null) return Resp.Fail("Missing job", 404);
            if (job.Kind is "rename" or "restore")
            {
                if (action == "cancel" && job.State == "preview") job.State = "cancelled";
                else if ((action == "apply" && job.State is "preview" or "failed") || (action == "undo" && job.State == "completed"))
                    return await Move(job, action == "undo", db, sp, ct);
                else return Resp.Fail("Invalid move transition", 409);
            }
            else if ((action == "resume" && job.State == "paused") || (action == "retry" && job.State is "cancelled" or "failed"))
                return await MediaOperationRecovery.RestartAsync(job, db, sp, ct);
            else if (action == "cancel" && job.State == "paused") job.State = "cancelled";
            else if (action is "pause" or "cancel" && job.State == "running")
            {
                var actor = User.System("media-control");
                var stopped = job.Kind == "scan"
                    ? await sp.GetRequiredService<IMediaScanService>().StopAsync(job.LibraryId, actor, ct)
                    : await sp.GetRequiredService<IMediaMetadataService>().CancelScrapeAsync(job.LibraryId, actor, ct);
                if (stopped.Code != 200) return stopped;
                job.State = action == "pause" ? "paused" : "cancelled";
                db.Entry(job).Property(j => j.State).OriginalValue = (await db.Entry(job).GetDatabaseValuesAsync(ct))?.GetValue<string>("State") ?? "running";
            }
            else return Resp.Fail("Invalid transition", 409);
            job.Updated = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            return Resp.Ok();
        }
        catch (DbUpdateConcurrencyException) { return Resp.Fail("Refresh job status", 409); }
        finally { Gate.Release(); }
    }

    private static async Task<Resp> Move(MediaOperation job, bool undo, OpenListDbContext db, IServiceProvider sp, CancellationToken ct)
    {
        using var maintenance = sp.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        if (maintenance is null) return Resp.Fail("maintenance", 409);
        using var rootLease = MediaRootOwnershipLease.TryRead(db);
        if (rootLease is null) return Resp.Fail("library roots busy", 409);
        using var libraryLease = MediaLibraryLease.TryAcquire(db, job.LibraryId);
        if (libraryLease is null) return Resp.Fail("library busy", 409);
        var roots = await MediaActiveRootResolver.CaptureAsync(db, ct);
        var mount = sp.GetRequiredService<MountService>();
        var fs = sp.GetRequiredService<IFileSystemService>();
        var from = (undo ? job.Target : job.Source)!;
        var to = (undo ? job.Source : job.Target)!;
        var lib = await db.MediaLibraries.FindAsync([job.LibraryId], ct);
        var trash = lib?.TrashDirectory ?? "";
        if (lib is null || !Safe(from) || !Safe(to) || !roots.OwnsForMutation(job.LibraryId, job.Target!) ||
            (job.Kind == "restore" ? !Safe(trash) || !job.Source!.StartsWith(trash + "/", StringComparison.Ordinal) ||
                job.Source[trash.Length..] != job.Target ||
                !await MediaRootOperationGuard.TrashSafeAsync(db, mount, roots, trash, ct)
                : !roots.OwnsForMutation(job.LibraryId, job.Source!)))
            return Resp.Fail("Paths changed (root_conflict)", 409);
        var restore = job.Kind == "restore";
        string[] libraryPaths = restore ? [job.Target!] : [job.Source!, job.Target!];
        Task<bool> BoundAsync(CancellationToken token) => MediaRootOperationBinding.MatchesAsync(
            db, mount, job.LibraryId, job.RootBindingJson, restore, libraryPaths, token);
        if (!await BoundAsync(ct)) return Resp.Fail(MediaRootOperationBinding.Conflict, 409);
        async Task<List<ConfiguredMount>> MountsAsync() => await db.Storages.AsNoTracking()
            .Where(s => !s.Disabled).Select(s => new ConfiguredMount(s.Id, s.MountPath)).ToListAsync(ct);
        var mounts = await MountsAsync();
        var sourceScope = mount.CaptureScope(from, mounts);
        var targetScope = mount.CaptureScope(to, mounts);
        if (sourceScope.State != MountScopeStates.Ok || targetScope.State != MountScopeStates.Ok)
            return Resp.Fail("source_unavailable", 409);
        var file = job.FileId is long fid ? await db.MediaFiles.SingleOrDefaultAsync(f => f.Id == fid &&
            db.MediaItems.Any(i => i.Id == f.ItemId && i.LibraryId == job.LibraryId), ct) : null;
        if ((job.FileId != null && file?.Path != from) || Occupied(mount, to) || await db.MediaFiles.AnyAsync(f => f.Path == to, ct)
            || !mount.Root.FileExists(new UPath(from)) || mount.Root.GetFileLength(new UPath(from)) != job.Size ||
            mount.Root.GetLastWriteTime(new UPath(from)).Ticks != job.Stamp)
            return Resp.Fail("File changed or destination occupied", 409);
        var actor = User.System("media-organize");
        var dir = "";
        foreach (var part in to[..to.LastIndexOf('/')].Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            dir += "/" + part;
            if (mount.Root.DirectoryExists(new UPath(dir))) continue;
            if (!await BoundAsync(ct) ||
                !(restore && undo ? MediaRootPath.Contains(trash, dir) : roots.OwnsForMutation(job.LibraryId, dir)))
                return Resp.Fail(MediaRootOperationBinding.Conflict, 409);
            var created = await fs.MkdirAsync(dir, actor, ct);
            if (created.Code != 200) return created;
            if (!await BoundAsync(CancellationToken.None)) return Resp.Fail(MediaRootOperationBinding.Conflict, 409);
        }
        mounts = await MountsAsync();
        if (!await BoundAsync(ct) || mount.ValidateScope(sourceScope, mounts).State != MountScopeStates.Ok ||
            mount.ValidateScope(targetScope, mounts).State != MountScopeStates.Ok ||
            job.Kind == "restore" && !await MediaRootOperationGuard.TrashSafeAsync(db, mount, roots, trash, ct))
            return Resp.Fail("source_unavailable", 409);
        job.State = "running";
        job.Owner = MediaOperationRecovery.Owner;
        await db.SaveChangesAsync(ct);
        Resp result;
        if (!await BoundAsync(CancellationToken.None))
        {
            result = Resp.Fail(MediaRootOperationBinding.Conflict, 409);
            job.State = "interrupted";
            job.Error = result.Message;
        }
        else
        {
            result = await fs.RenameAsync(from, to, actor, CancellationToken.None);
            if (!await BoundAsync(CancellationToken.None))
            {
                result = Resp.Fail("root_conflict; move outcome requires manual verification", 409);
                job.State = "interrupted";
                job.Error = result.Message;
            }
            else if (result.Code == 200)
            {
                try
                {
                    job.Stamp = mount.Root.GetLastWriteTime(new UPath(to)).Ticks;
                    if (file is not null) file.Path = to;
                    job.State = undo ? "undone" : "completed";
                    job.Error = null;
                }
                catch (Exception)
                {
                    result = Resp.Fail("move result requires manual verification", 409);
                    job.State = "interrupted";
                    job.Error = result.Message;
                }
            }
            else
            {
                job.State = undo ? "completed" : "failed";
                job.Error = result.Message;
            }
        }
        job.Updated = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(CancellationToken.None);
        return result;
    }
}
