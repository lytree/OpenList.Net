using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Media.Services;

internal static class SeriesFolderRules
{
    internal record Change(string Path, bool Enabled, string? Version = null);
    internal record Row(string Path, string Destination, int? Season, int? Episode);
    internal record Preview(string Version, int Total, int Unnumbered, Row[] Rows);

    internal static async Task<Resp<Preview>> ChangeAsync(OpenListDbContext db, long id, Change input, CancellationToken ct)
    {
        using var rootLease = MediaRootOwnershipLease.TryRead(db);
        if (rootLease is null) return Resp<Preview>.Fail("library roots busy", 409);
        using var lease = MediaLibraryLease.TryAcquire(db, id);
        if (lease is null) return Resp<Preview>.Fail("library busy", 409);
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var lib = await db.MediaLibraries.SingleOrDefaultAsync(l => l.Id == id, ct);
        if (lib is null) return Resp<Preview>.Fail("library not found", 404);
        if (string.IsNullOrWhiteSpace(input.Path) || !input.Path.StartsWith('/') ||
            input.Path.Contains('\\') || input.Path.Split('/').Any(segment => segment is "." or ".."))
            return Resp<Preview>.Fail("invalid directory", 400);
        var path = MediaLibraryService.NormalizePath(input.Path);
        if (!MediaScanRootPlan.IsCanonicalPath(path) || !MediaLibraryService.IsUnder(path, lib.Path))
            return Resp<Preview>.Fail("directory outside library", 400);
        var ownership = await MediaActiveRootResolver.CaptureAsync(db, ct);
        if (!ownership.OwnsForMutation(id, path))
            return Resp<Preview>.Fail("root_conflict", 409);
        if (input.Enabled && await db.MediaFiles.AnyAsync(f => f.Path == path &&
            db.MediaItems.Any(i => i.Id == f.ItemId && i.LibraryId == id), ct))
            return Resp<Preview>.Fail("expected a folder, got a video file", 400);

        var before = new SeriesFolders(lib.Path, lib.SeriesFoldersJson);
        var after = new SeriesFolders(lib.Path, lib.SeriesFoldersJson);
        if (input.Enabled ? !after.Paths.Add(path) : !after.Paths.Remove(path))
            return Resp<Preview>.Fail("rule already in requested state", 409);

        var prefix = path.TrimEnd('/') + "/";
        var candidates = await db.MediaFiles.Where(f => f.Path.StartsWith(prefix) &&
            db.MediaItems.Any(i => i.Id == f.ItemId && i.LibraryId == id)).OrderBy(f => f.Id).ToListAsync(ct);
        var files = candidates.Where(f => f.Path.StartsWith(prefix, StringComparison.Ordinal) &&
            (input.Enabled ? after : before).Resolve(f.Path) == path).ToList();
        var directories = files.Select(f => before.Resolve(f.Path)).Concat(files.Select(f => after.Resolve(f.Path)))
            .Append(path).Distinct().ToArray();
        if (directories.Any(dir => !ownership.OwnsForMutation(id, dir)) ||
            files.Any(f => !ownership.OwnsForMutation(id, f.Path)))
            return Resp<Preview>.Fail("root_conflict", 409);
        var items = (await DirectoryWork.Query(db.MediaItems.IgnoreQueryFilters())
            .Where(i => i.LibraryId == id && directories.Contains(i.DirectoryPath)).ToListAsync(ct))
            .Select(DirectoryWork.Require).ToDictionary(work => work.Path, work => work.Item);
        if (files.Any(f => !items.TryGetValue(before.Resolve(f.Path), out var current) || current.Id != f.ItemId))
            return Resp<Preview>.Fail("file association conflict", 409);

        // A source or destination item can contain historical files outside its current
        // root (e.g. a nested library was added since the original scan). Do not regroup
        // or change the metadata of such a mixed-ownership item.
        var involvedIds = items.Values.Select(i => i.Id).ToArray();
        var attachedPaths = await db.MediaFiles.IgnoreQueryFilters().AsNoTracking()
            .Where(f => involvedIds.Contains(f.ItemId)).Select(f => f.Path).ToListAsync(ct);
        if (attachedPaths.Any(filePath => !ownership.OwnsForMutation(id, filePath)))
            return Resp<Preview>.Fail("root_conflict", 409);

        var version = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            id, path, input.Enabled, lib.SeriesFoldersJson, lib.Type, roots = ownership.Snapshot(),
            files = files.Select(f => new { f.Id, f.ItemId, f.Path, f.Revision })
        })));
        void Identify(MediaFile file)
        {
            var dir = after.Resolve(file.Path);
            if (after.Paths.Contains(dir)) SeriesFolders.Identify(file, dir);
            else file.Season = file.Episode = null;
        }
        // Preview and rejected confirmation must not mutate tracked entities.
        var previewFiles = files.Select(f => new MediaFile { Path = f.Path }).ToArray();
        foreach (var file in previewFiles) Identify(file);
        var preview = new Preview(version, files.Count, input.Enabled ? previewFiles.Count(f => f.Episode == null) : 0,
            SeriesFolders.Ordered(previewFiles).Take(50).Select(f => new Row(f.Path, after.Resolve(f.Path), f.Season, f.Episode)).ToArray());
        if (input.Version is null) return Resp<Preview>.Ok(preview);
        if (input.Version != version) return Resp<Preview>.Fail("preview expired", 409);
        if (!ownership.SameAs(await MediaActiveRootResolver.CaptureAsync(db, ct)))
            return Resp<Preview>.Fail("root_conflict", 409);
        foreach (var file in files) Identify(file);

        var now = DateTimeOffset.UtcNow;
        var sources = files.Select(f => f.ItemId).ToHashSet();
        // 撤销时复用原条目，以便恢复原来的资料和收藏。新入库的集可能还没有原条目。
        foreach (var dir in files.Select(f => after.Resolve(f.Path)).Distinct())
        {
            if (!items.TryGetValue(dir, out var target))
            {
                target = after.NewItem(id, lib.Type, dir, now);
                db.MediaItems.Add(target);
                items.Add(dir, target);
            }
            target.Folded = false;
            after.ApplyType(target);
            target.UpdatedAt = now;
            target.Revision++;
        }
        if (items.TryGetValue(path, out var original)) after.ApplyType(original);
        lib.SeriesFoldersJson = JsonSerializer.Serialize(after.Paths.Order(StringComparer.Ordinal));
        lib.UpdatedAt = now;
        await db.SaveChangesAsync(ct);

        var moved = new Dictionary<long, long>();
        foreach (var file in files)
        {
            var target = items[after.Resolve(file.Path)];
            if (target.Id == file.ItemId) continue;
            file.ItemId = target.Id;
            file.Revision++;
            moved.Add(file.Id, target.Id);
        }
        if (moved.Count > 0)
        {
            var ids = moved.Keys.ToArray();
            foreach (var state in await db.UserMediaFileStates.Where(s => ids.Contains(s.FileId)).ToListAsync(ct))
                state.ItemId = moved[state.FileId];
            foreach (var session in await db.MediaWatchSessions.Where(s => s.FileId != null && ids.Contains(s.FileId.Value)).ToListAsync(ct))
                session.ItemId = moved[session.FileId!.Value];
            foreach (var hidden in await db.MediaSuppressions.Where(s => ids.Contains(s.FileId)).ToListAsync(ct))
                hidden.ItemId = moved[hidden.FileId];
            await db.SaveChangesAsync(ct);
            var occupied = await db.MediaFiles.Where(f => sources.Contains(f.ItemId)).Select(f => f.ItemId).Distinct().ToListAsync(ct);
            sources.ExceptWith(occupied);
            foreach (var source in items.Values.Where(i => sources.Contains(i.Id)))
            {
                source.Folded = true;
                source.Revision++;
                source.UpdatedAt = now;
            }
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return Resp<Preview>.Ok(preview);
    }
}
