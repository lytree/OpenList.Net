using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class DirectoryWorkProcessingTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const string Root = "/c1-synthetic";
    private const string Neighbor = "/c1-synthetic-neighbor";

    [Test]
    public async Task Ordinary_scan_series_and_missing_keep_existing_IDs_fileless_history_and_neighbor()
    {
        await StandaloneWorkOriginFoundationTests.WithFixture(async (open, pg) =>
        {
            await using var db = open("__EFMigrationsHistory");
            await db.Database.MigrateAsync();
            var lib = new MediaLibrary { Path = Root, Name = "synthetic directory library", Type = MediaLibraryType.Mixed };
            var neighbor = new MediaLibrary { Path = Neighbor, Name = "synthetic neighbor" };
            db.AddRange(lib, neighbor);
            await db.SaveChangesAsync();
            var fileless = new MediaItem { LibraryId = lib.Id, DirectoryPath = Root + "/catalog-only", Title = "ordinary no files" };
            var adjacent = new MediaItem { LibraryId = neighbor.Id, DirectoryPath = Neighbor + "/work", Title = "ordinary neighbor" };
            db.AddRange(fileless, adjacent);
            await db.SaveChangesAsync();
            db.Add(new UserMediaState { UserId = 7, ItemId = fileless.Id, Favorite = true });
            await db.SaveChangesAsync();
            var filelessId = fileless.Id;
            var neighborId = adjacent.Id;
            var neighborRevision = adjacent.Revision;

            // All files are actual synthetic in-memory VFS objects, never a user mount.
            using var memory = new MemoryFileSystem();
            var mount = new MountService();
            mount.Root.Mount(new UPath(Root), memory);
            memory.CreateDirectory(new UPath("/Show"));
            memory.CreateDirectory(new UPath("/Show/Season 01"));
            memory.CreateDirectory(new UPath("/Show/Season 02"));
            memory.CreateDirectory(new UPath("/Gone"));
            memory.WriteAllBytes(new UPath("/Show/Season 01/S01E01.mkv"), [1]);
            memory.WriteAllBytes(new UPath("/Show/Season 02/S02E01.mkv"), [2]);
            memory.WriteAllBytes(new UPath("/Gone/lost.mkv"), [3]);
            var fs = new FileSystemService(mount);
            var scanner = new MediaLibraryScanner(fs);
            var plan = MediaScanRootPlan.Primary(lib.Id, Root, lib.RootIdentity, lib.RootVersion);
            async Task Scan(string run)
            {
                var batch = await MediaRootScanExecutor.ScanAsync(plan, db, fs, scanner,
                    lib.Id, lib.Type, null, null, new MediaScanProgress(), TimeProvider.System, default);
                var log = new MediaScanLog { RunId = run, LibraryId = lib.Id, Scope = "full", Coverage = "complete" };
                await batch.ClassifyAsync(log, Now, default);
                db.MediaScanLogs.Add(log);
                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();
            }
            await Scan("c1-initial");
            var file = await db.MediaFiles.SingleAsync(f => f.Path.EndsWith("/S02E01.mkv"));
            var lost = await db.MediaFiles.SingleAsync(f => f.Path.EndsWith("/lost.mkv"));
            var lostId = lost.Id;
            var lostWorkId = lost.ItemId;
            var episodeId = file.Id;
            db.UserMediaFileStates.Add(new UserMediaFileState { UserId = 7, ItemId = file.ItemId, FileId = episodeId, PositionSeconds = 19 });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var preview = await SeriesFolderRules.ChangeAsync(db, lib.Id, new(Root + "/Show", true), default);
            await Assert.That(preview.Code).IsEqualTo(200);
            await Assert.That(preview.Data!.Total).IsEqualTo(2);
            var confirmed = await SeriesFolderRules.ChangeAsync(db, lib.Id, new(Root + "/Show", true, preview.Data.Version), default);
            await Assert.That(confirmed.Code).IsEqualTo(200);
            db.ChangeTracker.Clear();

            var grouped = await db.MediaItems.SingleAsync(i => i.DirectoryPath == Root + "/Show");
            await Assert.That(grouped.WorkOrigin).IsEqualTo(MediaWorkOrigin.Directory);
            await Assert.That(DirectoryWork.Require(grouped).Path).IsEqualTo(Root + "/Show");
            await Assert.That((await db.MediaFiles.SingleAsync(f => f.Id == episodeId)).ItemId).IsEqualTo(grouped.Id);
            await Assert.That((await db.UserMediaFileStates.SingleAsync(f => f.FileId == episodeId)).ItemId).IsEqualTo(grouped.Id);

            memory.DeleteFile(new UPath("/Gone/lost.mkv"));
            await Scan("c1-confirmed-missing");
            var oldMissing = await db.MediaFiles.SingleAsync(f => f.Id == lostId);
            await Assert.That(oldMissing.ItemId).IsEqualTo(lostWorkId);
            await Assert.That(oldMissing.Availability).IsEqualTo(MediaAvailability.Missing);
            await Assert.That(oldMissing.LastVerifiedRunId).IsEqualTo("c1-confirmed-missing");
            await Assert.That(await db.MediaFiles.CountAsync(f => f.ItemId == filelessId)).IsEqualTo(0);
            await Assert.That((await db.UserMediaStates.SingleAsync(s => s.ItemId == filelessId)).Favorite).IsTrue();
            await Assert.That((await db.MediaItems.SingleAsync(i => i.Id == filelessId)).DirectoryPath).IsEqualTo(Root + "/catalog-only");
            await Assert.That((await db.MediaItems.SingleAsync(i => i.Id == neighborId)).Revision).IsEqualTo(neighborRevision);
            await Assert.That((await db.UserMediaFileStates.SingleAsync(f => f.FileId == episodeId)).PositionSeconds).IsEqualTo(19L);
            var all = await DirectoryWork.Query(db.MediaItems.IgnoreQueryFilters()).Select(i => i.Id).ToArrayAsync();
            await Assert.That(all.Contains(filelessId) && all.Contains(lostWorkId) && all.Contains(neighborId)).IsTrue();
            await Assert.That(await db.MediaItems.IgnoreQueryFilters().CountAsync(i => i.WorkOrigin != MediaWorkOrigin.Directory)).IsEqualTo(0);

            var cleanup = new MediaCleanupService(db, new MediaLibraryService(db), mount, fs);
            var rows = await cleanup.MissingAsync(lib.Id, null, 1, 100, default);
            await Assert.That(rows.Code).IsEqualTo(200);
            var payload = JsonSerializer.SerializeToElement(rows.Data, JsonSerializerOptions.Web);
            await Assert.That(payload.GetProperty("total").GetInt32()).IsEqualTo(1);
            var row = payload.GetProperty("content")[0];
            await Assert.That(row.GetProperty("itemId").GetInt64()).IsEqualTo(lostWorkId);
            await Assert.That(row.GetProperty("targetType").GetString()).IsEqualTo("item");
            await Assert.That(row.GetProperty("path").GetString()).IsEqualTo(Root + "/Gone");
            Console.WriteLine($"PASS { (pg ? "PostgreSQL" : "SQLite") }: actual directory VFS walk, series preview/confirm, missing review, old file/fileless/history/neighbor IDs retained.");
        });
    }

    [Test]
    public async Task Scoped_index_never_forgets_a_real_out_of_scope_ordinary_file_association()
    {
        await StandaloneWorkOriginFoundationTests.WithFixture(async (open, pg) =>
        {
            await using var db = open("__EFMigrationsHistory");
            await db.Database.MigrateAsync();
            var library = new MediaLibrary { Path = Root, Name = "synthetic library", Type = MediaLibraryType.Mixed };
            db.Add(library);
            await db.SaveChangesAsync();
            // Actual old directory-origin history crossing the scope boundary. No
            // standalone row or invented placeholder directory is involved.
            var original = new MediaItem { LibraryId = library.Id, DirectoryPath = Neighbor + "/older", Title = "old ordinary association" };
            db.Add(original);
            await db.SaveChangesAsync();
            var existing = new MediaFile { ItemId = original.Id, Path = Root + "/present.mkv", Size = 1 };
            db.Add(existing);
            await db.SaveChangesAsync();
            var fileId = existing.Id;
            var itemId = original.Id;
            db.ChangeTracker.Clear();
            var session = await MediaScanSession.CreateRootScopedAsync(db, null!, library.Id, Root, library.Type);
            await Assert.That(session.HasExistingRecords).IsTrue();
            var refused = await Assert.ThrowsAsync<MediaScanIncompleteException>(() => session.FlushAsync([new MediaFileCandidate(existing.Path, 1, Now)], Now));
            await Assert.That(refused!.Code).IsEqualTo(MediaScanFailureCodes.RootConflict);
            await Assert.That(await db.MediaFiles.IgnoreQueryFilters().CountAsync()).IsEqualTo(1);
            await Assert.That((await db.MediaFiles.IgnoreQueryFilters().SingleAsync(f => f.Id == fileId)).ItemId).IsEqualTo(itemId);
            await Assert.That((await db.MediaItems.IgnoreQueryFilters().SingleAsync()).DirectoryPath).IsEqualTo(Neighbor + "/older");
            Console.WriteLine($"PASS { (pg ? "PostgreSQL" : "SQLite") }: ordinary cross-boundary physical conflict remains visible to the raw scan index and is not rebound.");
        });
    }
}
