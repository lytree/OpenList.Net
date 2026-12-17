using System.Security.Claims;
using System.Text.Json;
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
    internal sealed record MarksInput(double[] Marks, double Intro, double Outro, int Version);
    internal sealed record MoveInput(long? FileId, string? Name, string? TrashPath);
    internal sealed record TrashInput(string Directory);
    private static readonly SemaphoreSlim Gate = new(1);

    internal static void MapOperations(this RouteGroupBuilder g)
    {
        g.MapGet("/files/{id:long}/bookmarks", async (long id, ClaimsPrincipal principal, OpenListDbContext db, CancellationToken ct) =>
        {
            var row = await db.Set<PlaybackMarks>().FindAsync([principal.ToUser().Id, id], ct);
            return Resp<MarksInput>.Ok(row is null ? new([], 0, 0, 0) :
                new(JsonSerializer.Deserialize<double[]>(row.Marks) ?? [], row.Intro, row.Outro, row.Version));
        });
        g.MapPost("/files/{id:long}/bookmarks", async (long id, MarksInput input, ClaimsPrincipal principal, OpenListDbContext db, CancellationToken ct) =>
        {
            if (input.Marks is null || input.Marks.Length > 500 || input.Marks.Append(input.Intro).Append(input.Outro)
                .Any(n => !double.IsFinite(n) || n < 0 || n > 604800)) return Resp<int>.Fail("Invalid time", 400);
            var uid = principal.ToUser().Id;
            if (!await db.MediaFiles.AnyAsync(f => f.Id == id, ct)) return Resp<int>.Fail("File missing", 404);
            var row = await db.Set<PlaybackMarks>().FindAsync([uid, id], ct);
            if (row is null) db.Add(row = new PlaybackMarks { UserId = uid, FileId = id });
            if (row.Version != input.Version) return Resp<int>.Fail("Bookmarks changed", 409);
            row.Marks = JsonSerializer.Serialize(input.Marks.Distinct());
            row.Intro = input.Intro;
            row.Outro = input.Outro;
            row.Version++;
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { return Resp<int>.Fail("Bookmarks changed", 409); }
            return Resp<int>.Ok(row.Version);
        });

        g.MapGet("/libraries/{id:long}/operations", async (long id, OpenListDbContext db, CancellationToken ct) =>
            Resp<object>.Ok(await db.Set<MediaOperation>().AsNoTracking().Where(j => j.LibraryId == id)
                .OrderByDescending(j => j.Id).Take(100).ToListAsync(ct)));
        g.MapPost("/operations/{id:long}/{action}", Control);
        g.MapPost("/libraries/{id:long}/organize/preview", Preview);
        g.MapPost("/libraries/{id:long}/trash", async (long id, TrashInput input, OpenListDbContext db, CancellationToken ct) =>
        {
            var library = await db.MediaLibraries.FindAsync([id], ct);
            if (library is null) return Resp.Fail("Library missing", 404);
            var root = MediaLibraryService.NormalizePath(input.Directory);
            if (root == "/" || !Safe(root) || Under(library.Path, root) || Under(root, library.Path))
                return Resp.Fail("Choose a separate trash directory outside the library", 400);
            library.TrashDirectory = root;
            await db.SaveChangesAsync(ct);
            return Resp.Ok();
        });
        g.MapGet("/libraries/{id:long}/trash", async (long id, OpenListDbContext db, MountService mount, CancellationToken ct) =>
        {
            var lib = await db.MediaLibraries.FindAsync([id], ct);
            var paths = new List<string>();
            var root = MediaLibraryService.NormalizePath(lib?.TrashDirectory ?? "");
            if (lib is not null && root != "/" && Safe(root))
            {
                var pending = new Stack<UPath>();
                var start = new UPath(root + (lib.Path == "/" ? "" : lib.Path));
                if (mount.Root.DirectoryExists(start)) pending.Push(start);
                while (pending.TryPop(out var dir) && paths.Count < 500)
                {
                    ct.ThrowIfCancellationRequested();
                    foreach (var file in mount.Root.EnumerateItems(dir, SearchDepth.TopDirectoryOnly))
                    {
                        if (file.IsDirectory) pending.Push(file.Path);
                        else paths.Add(file.Path.ToString());
                        if (paths.Count >= 500) break;
                    }
                }
            }
            return Resp<object>.Ok(new { directory = lib?.TrashDirectory, paths });
        });
    }

    private static bool Under(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(root.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase);
    private static bool Safe(string path) => path.StartsWith('/') && !path.Contains('\\') &&
        path.Split('/').Skip(1).All(part => part.Length > 0 && part is not ("." or "..") && !part.Contains(':') && part == part.Trim());

    private static async Task<Resp<MediaOperation>> Preview(long id, MoveInput request, OpenListDbContext db, MountService mount, CancellationToken ct)
    {
        var lib = await db.MediaLibraries.FindAsync([id], ct);
        if (lib is null) return Resp<MediaOperation>.Fail("Library missing", 404);
        string source, target;
        if (request.FileId is long fileId)
        {
            var file = await db.MediaFiles.SingleOrDefaultAsync(f => f.Id == fileId &&
                db.MediaItems.Any(i => i.Id == f.ItemId && i.LibraryId == id), ct);
            if (file is null || !Safe(file.Path) || !Under(file.Path, lib.Path) || string.IsNullOrWhiteSpace(request.Name) ||
                request.Name.Length > 220 || request.Name.Contains('/') || request.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return Resp<MediaOperation>.Fail("Invalid file or name", 400);
            source = file.Path;
            target = source[..(source.LastIndexOf('/') + 1)] + request.Name.Trim() + Path.GetExtension(source);
        }
        else
        {
            var root = MediaLibraryService.NormalizePath(lib.TrashDirectory ?? "");
            source = request.TrashPath ?? "";
            if (root == "/" || !Safe(root) || !Safe(source) || !source.StartsWith(root + "/", StringComparison.Ordinal))
                return Resp<MediaOperation>.Fail("Invalid trash path", 400);
            target = source[root.Length..];
            if (!Under(target, lib.Path) || Under(target, root)) return Resp<MediaOperation>.Fail("Invalid destination", 400);
        }
        if (!Safe(target) || !mount.Root.FileExists(new UPath(source)) || Occupied(mount, target))
            return Resp<MediaOperation>.Fail("Missing source or occupied target", 409);
        var job = new MediaOperation { LibraryId = id, Kind = request.FileId is null ? "restore" : "rename",
            Source = source, Target = target, FileId = request.FileId, State = "preview",
            Size = mount.Root.GetFileLength(new UPath(source)), Stamp = mount.Root.GetLastWriteTime(new UPath(source)).Ticks };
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
        var mount = sp.GetRequiredService<MountService>();
        var fs = sp.GetRequiredService<IFileSystemService>();
        var from = (undo ? job.Target : job.Source)!;
        var to = (undo ? job.Source : job.Target)!;
        var lib = await db.MediaLibraries.FindAsync([job.LibraryId], ct);
        var trash = MediaLibraryService.NormalizePath(lib?.TrashDirectory ?? "");
        if (lib is null || !Safe(from) || !Safe(to) || !Under(job.Target!, lib.Path) ||
            (job.Kind == "restore" ? trash == "/" || !Under(job.Source!, trash) : !Under(job.Source!, lib.Path)))
            return Resp.Fail("Paths changed", 409);
        var file = job.FileId is long fid ? await db.MediaFiles.FindAsync([fid], ct) : null;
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
            var created = await fs.MkdirAsync(dir, actor, ct);
            if (created.Code != 200) return created;
        }
        job.State = "running";
        job.Owner = MediaOperationRecovery.Owner;
        await db.SaveChangesAsync(ct);
        var result = await fs.RenameAsync(from, to, actor, CancellationToken.None);
        if (result.Code == 200)
        {
            if (file is not null) file.Path = to;
            job.Stamp = mount.Root.GetLastWriteTime(new UPath(to)).Ticks;
            job.State = undo ? "undone" : "completed";
            job.Error = null;
        }
        else
        {
            job.State = undo ? "completed" : "failed";
            job.Error = result.Message;
        }
        job.Updated = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(CancellationToken.None);
        return result;
    }
}
