using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Configuration;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Tests;

/// <summary>
/// 媒体清理服务（<c>IMediaCleanupService</c>）的服务层用例。
/// <para>
/// 文件系统用 <see cref="MemoryFileSystem"/> 挂在 <c>/test</c>：用例要断言「文件被移进回收站 /
/// 被删掉 / 真的还在」，只有真实实现才测得出来；内存实现比临时目录快且不会留垃圾。
/// </para>
/// <para>
/// 注意挂载后的路径换算：VFS 上是 <c>/test/lib/a.mkv</c>，内存文件系统里看到的是 <c>/lib/a.mkv</c>
/// （挂载点被剥掉）。<see cref="MemPath"/> 负责这层换算，避免每个用例各写一遍。
/// </para>
/// </summary>
public class MediaCleanupTests
{
    private static readonly User Admin = new() { Id = 1, Username = "admin" };
    private static readonly User Guest = new() { Id = 0 };
    private static readonly DateTimeOffset Now = new(2026, 11, 25, 8, 0, 0, TimeSpan.Zero);

    // ------------------------------------------------------------------
    // 孤儿条目
    // ------------------------------------------------------------------

    [Test]
    public async Task Unverified_Mount_And_Forged_Tickets_Cannot_Remove_Episodes()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);
        await SeedItemAsync(h.Db, lib.Id, "A", "lib/a", ("1.mkv", 32, 120));
        await SeedItemAsync(h.Db, lib.Id, "B", "lib/b", ("1.mkv", 32, 120), ("2.mkv", 64, 120));
        var list = await h.Service.ListDuplicatesAsync(lib.Id, Admin);
        var pair = list.Data!.Single().Items;
        await Assert.That(pair.Any(x => x.LocalCandidate)).IsFalse();
        var gate = new OpenList.Infrastructure.Backup.BackupMaintenanceGate();
        var input = new DuplicateReview(pair[0].FileId,pair[1].FileId);
        await Assert.That((await h.Service.ReviewCopies(input,Admin,gate,default)).Code).IsEqualTo(409);
        await Assert.That((await h.Service.ReviewCopies(input,Guest,gate,default)).Code).IsEqualTo(403);
        await Assert.That((await h.Service.ReviewCopies(input with {Token=Guid.NewGuid().ToString("N"), ConfirmPermanent=true},Admin,gate,default)).Code).IsEqualTo(409);
        await Assert.That(await h.Db.MediaFiles.CountAsync()).IsEqualTo(3);
    }

    [Test]
    public async Task Review_Isolates_Row_Write_Failure()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);
        var a = await SeedItemAsync(h.Db, lib.Id, "a", "lib/a", ("a.mkv", 1, 0));
        var b = await SeedItemAsync(h.Db, lib.Id, "b", "lib/b", ("b.mkv", 1, 0));
        a.Provenance = b.Provenance = MediaProvenance.Unknown;
        await h.Db.SaveChangesAsync();
        await h.Db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER refuse_first BEFORE DELETE ON x_media_items
            WHEN OLD.Id = (SELECT min(Id) FROM x_media_items)
            BEGIN SELECT RAISE(ABORT, 'isolated conflict'); END;
            """);
        var request = new MissingRequest(lib.Id, "remove", [new("item", a.Id, 0), new("item", b.Id, 0)]);
        var preview = await h.Service.PreviewAsync(request, Admin.Id, default);
        var key = System.Text.Json.JsonSerializer.SerializeToElement(preview.Data).GetProperty("previewId").GetString();
        var result = await h.Service.ConfirmAsync(request with { PreviewId = key, RequestId = "partial" }, Admin.Id,
            new OpenList.Infrastructure.Backup.BackupMaintenanceGate(), default);
        await Assert.That(result.Code).IsEqualTo(200);
        await Assert.That((await h.Db.MediaItems.SingleAsync()).Id).IsEqualTo(a.Id);
        await Assert.That((await h.Db.MediaFiles.SingleAsync()).ItemId).IsEqualTo(a.Id);
        await Assert.That((await h.Db.Set<MediaDecision>().SingleAsync()).Result.Contains("write_conflict")).IsTrue();
    }

    [Test]
    public async Task Review_Rechecks_Each_Row_And_Replays_Result()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);
        var a = await SeedItemAsync(h.Db, lib.Id, "a", "lib/a", ("a.mkv", 1, 0));
        var b = await SeedItemAsync(h.Db, lib.Id, "b", "lib/b", ("b.mkv", 1, 0));
        var c = await SeedItemAsync(h.Db, lib.Id, "c", "lib/c", ("c.mkv", 1, 0));
        a.Provenance = b.Provenance = c.Provenance = MediaProvenance.Unknown;
        await h.Db.SaveChangesAsync();
        var request = new MissingRequest(lib.Id, "remove", [new("item", a.Id, 0), new("item", b.Id, 0), new("item", c.Id, 0)]);
        var preview = await h.Service.PreviewAsync(request, Admin.Id, default);
        var key = System.Text.Json.JsonSerializer.SerializeToElement(preview.Data).GetProperty("previewId").GetString();
        h.Memory.CreateDirectory(new UPath("/lib/a"));
        h.Write("/test/lib/a/a.mkv", [1]);
        h.Db.UserMediaStates.Add(new UserMediaState { UserId = Admin.Id, ItemId = b.Id, Favorite = true });
        await h.Db.SaveChangesAsync();
        var gate = new OpenList.Infrastructure.Backup.BackupMaintenanceGate();
        var confirm = request with { PreviewId = key, RequestId = "confirm" };
        var result = await h.Service.ConfirmAsync(confirm, Admin.Id, gate, default);
        await Assert.That(result.Code).IsEqualTo(200);
        await Assert.That((await h.Service.ConfirmAsync(confirm, Admin.Id, gate, default)).Code).IsEqualTo(200);
        await Assert.That(await h.Db.MediaItems.CountAsync()).IsEqualTo(2);
        await Assert.That(await h.Db.MediaItems.AnyAsync(i => i.Id == c.Id)).IsFalse();
        await Assert.That(await h.Db.Set<MediaDecision>().CountAsync()).IsEqualTo(1);
        await Assert.That(h.Mount.Root.FileExists(new UPath("/test/lib/a/a.mkv"))).IsTrue();
    }

    [Test]
    public async Task MissingAndOrphanCleanupRequireCurrentRootProofAndRejectOldPreview()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);
        var item = await SeedItemAsync(h.Db, lib.Id, "missing", "lib/missing", ("a.mkv", 3, 0));
        item.Provenance = MediaProvenance.Unknown;
        await h.Db.SaveChangesAsync();
        var req = new MissingRequest(lib.Id, "remove", [new("item", item.Id, 0)]);
        var first = await h.Service.PreviewAsync(req, Admin.Id, default);
        var preview = System.Text.Json.JsonSerializer.SerializeToElement(first.Data);
        await Assert.That(preview.GetProperty("executable").GetInt32()).IsEqualTo(1);
        lib.RootVersion++;
        await h.Db.SaveChangesAsync();
        var result = await h.Service.ConfirmAsync(req with
        {
            PreviewId = preview.GetProperty("previewId").GetString(), RequestId = "old-root-review"
        }, Admin.Id, new OpenList.Infrastructure.Backup.BackupMaintenanceGate(), default);
        await Assert.That(result.Code).IsEqualTo(200);
        await Assert.That(await h.Db.MediaItems.AnyAsync(i => i.Id == item.Id)).IsTrue();
        var outcome = System.Text.Json.JsonSerializer.SerializeToElement(result.Data, System.Text.Json.JsonSerializerOptions.Web);
        await Assert.That(outcome.GetProperty("rows")[0].GetProperty("reason").GetString()).IsEqualTo("root_conflict");
        // Even if legacy identity/version fields are made to match, missing coverage is not proof.
        var log = await h.Db.MediaScanLogs.SingleAsync(l => l.LibraryId == lib.Id);
        log.RootVersion = lib.RootVersion;
        log.RootCoverageJson = null;
        item.Provenance = MediaProvenance.Automatic;
        await h.Db.SaveChangesAsync();
        var next = await h.Service.PreviewAsync(req, Admin.Id, default);
        await Assert.That(System.Text.Json.JsonSerializer.SerializeToElement(next.Data).GetProperty("executable").GetInt32()).IsEqualTo(0);
        await Assert.That((await h.Service.DeleteOrphansAsync([item.Id], Admin)).Code).IsEqualTo(409);
        await Assert.That(await h.Db.MediaItems.AnyAsync(i => i.Id == item.Id)).IsTrue();
    }

    [Test]
    public async Task SharedTrashCannotBeEmptiedByOneLibraryAndScheduledRetentionKeepsFreshFiles()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h, trash: "/test/trash");
        await SeedLibraryAsync(h, path: "/test/priv", name: "other", trash: "/test/trash");
        h.Memory.CreateDirectory(new UPath("/trash"));
        h.Write("/test/trash/old.mkv", [1,2,3]);
        h.Write("/test/trash/fresh.mkv", [4,5,6]);
        h.Memory.SetLastWriteTime(new UPath("/trash/old.mkv"), DateTime.UtcNow.AddDays(-30));
        await Assert.That((await h.Service.EmptyTrashAsync(lib.Id, Admin)).Code).IsEqualTo(409);
        await Assert.That(h.Exists("/test/trash/old.mkv")).IsTrue();
        await Assert.That(h.Exists("/test/trash/fresh.mkv")).IsTrue();
        await Assert.That(await h.Service.PurgeTrashAsync(7)).IsEqualTo(1);
        await Assert.That(h.Exists("/test/trash/old.mkv")).IsFalse();
        await Assert.That(h.Exists("/test/trash/fresh.mkv")).IsTrue();
    }

    [Test]
    public async Task Orphans_Are_Items_Whose_Files_Are_All_Gone()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);
        var alive = await SeedItemAsync(h.Db, lib.Id, "还在的", "lib/alive", ("a.mkv", 10, 0));
        var gone = await SeedItemAsync(h.Db, lib.Id, "文件没了的", "lib/gone", ("a.mkv", 10, 0), ("b.mkv", 20, 0));
        var empty = await SeedItemAsync(h.Db, lib.Id, "本来就没文件", "lib/empty");
        // 「还在的」必须真的有文件：孤儿判定的依据是 VFS 上的存在性，不是数据库行数。
        h.Write("/test/lib/alive/a.mkv", [1, 2, 3]);

        var resp = await h.Service.ListOrphansAsync(lib.Id, Admin);

        await Assert.That(resp.Code).IsEqualTo(200);
        var ids = resp.Data!.Select(o => o.ItemId).ToList();
        await Assert.That(ids).DoesNotContain(alive.Id);
        await Assert.That(ids).Contains(gone.Id);
        await Assert.That(ids).DoesNotContain(empty.Id);

        // MissingFiles 记录「这条原来有几个文件行」：没有文件关联的条目缺乏扫描证明。
        await Assert.That(resp.Data!.First(o => o.ItemId == gone.Id).MissingFiles).IsEqualTo(2);
        // 跨库扫描时前端要靠库名标出来源。
        await Assert.That(resp.Data!.First(o => o.ItemId == gone.Id).LibraryName).IsEqualTo(lib.Name);
    }

    [Test]
    public async Task Orphans_Only_Look_At_Visible_Libraries()
    {
        using var h = new Harness();
        var pub = await SeedLibraryAsync(h, name: "公开库");
        var priv = await SeedLibraryAsync(h, path: "/test/priv", name: "私有库", @private: true);
        var pubItem = await SeedItemAsync(h.Db, pub.Id, "公开的", "lib/x", ("gone.mkv", 10, 0));
        var privItem = await SeedItemAsync(h.Db, priv.Id, "私有的", "priv/x", ("gone.mkv", 10, 0));

        // 指定库：不存在与不可见都按 404 处理（不泄露私有库的存在性）。
        var missing = await h.Service.ListOrphansAsync(9999, Admin);
        await Assert.That(missing.Code).IsEqualTo(404);

        var guestOnPrivate = await h.Service.ListOrphansAsync(priv.Id, Guest);
        await Assert.That(guestOnPrivate.Code).IsEqualTo(404);

        var adminOnPrivate = await h.Service.ListOrphansAsync(priv.Id, Admin);
        await Assert.That(adminOnPrivate.Code).IsEqualTo(200);
        await Assert.That(adminOnPrivate.Data!.Select(o => o.ItemId)).Contains(privItem.Id);

        // 不指定库（0 = 全部可见库）：游客看不到私有库的条目。
        var guestAll = await h.Service.ListOrphansAsync(0, Guest);
        await Assert.That(guestAll.Code).IsEqualTo(200);
        await Assert.That(guestAll.Data!.Select(o => o.ItemId)).DoesNotContain(privItem.Id).And.Contains(pubItem.Id);

        var adminAll = await h.Service.ListOrphansAsync(0, Admin);
        await Assert.That(adminAll.Data!.Select(o => o.LibraryId)).Contains(pub.Id).And.Contains(priv.Id);
    }

    [Test]
    public async Task Delete_Orphans_Removes_Eligible_Rows_But_Never_Touches_Files()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);
        var item = await SeedItemAsync(h.Db, lib.Id, "孤儿", "lib/orphan", ("a.mkv", 10, 0));
        // 源文件确实缺失（未写入内存盘），同目录留有无关文件：清理只删库内行，不碰任何文件。
        h.Write("/test/lib/orphan/unrelated.txt", [1, 2, 3]);

        var resp = await h.Service.DeleteOrphansAsync([item.Id], Admin);

        await Assert.That(resp.Code).IsEqualTo(200);
        await Assert.That(await h.Db.MediaItems.CountAsync()).IsEqualTo(0);
        await Assert.That(await h.Db.MediaFiles.CountAsync()).IsEqualTo(0);
        await Assert.That(h.Exists("/test/lib/orphan/unrelated.txt")).IsTrue();
    }

    [Test]
    public async Task Delete_Orphans_Rejects_When_File_Is_Restored()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);
        var item = await SeedItemAsync(h.Db, lib.Id, "恢复了", "lib/back", ("a.mkv", 10, 0));
        // 列清单之后文件重新出现：提交必须整批拒绝，不能按过期列表删行。
        h.Write("/test/lib/back/a.mkv", [1, 2, 3]);

        var list = await h.Service.ListOrphansAsync(lib.Id, Admin);
        await Assert.That(list.Data!.Select(o => o.ItemId)).DoesNotContain(item.Id);

        var resp = await h.Service.DeleteOrphansAsync([item.Id], Admin);

        await Assert.That(resp.Code).IsEqualTo(RespCodes.Conflict);
        await Assert.That(resp.Message).Contains("file_available");
        await Assert.That(await h.Db.MediaItems.CountAsync()).IsEqualTo(1);
        await Assert.That(await h.Db.MediaFiles.CountAsync()).IsEqualTo(1);
        await Assert.That(h.Exists("/test/lib/back/a.mkv")).IsTrue();
    }

    [Test]
    public async Task Delete_Orphans_Rejects_When_Source_Mount_Unavailable()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);
        var item = await SeedItemAsync(h.Db, lib.Id, "孤儿", "lib/orphan", ("a.mkv", 10, 0));
        // 库根范围内存在已启用的配置挂载，但运行时并未成功挂上：
        // 无法证明「文件确实不存在」，清理确认必须整批拒绝。
        h.Db.Storages.Add(new Storage
        {
            MountPath = "/test/lib",
            Driver = "Local",
            Addition = "{}",
            Order = 0,
            Status = "work",
            Modified = Now,
            CreatedAt = Now,
            UpdatedAt = Now,
        });
        await h.Db.SaveChangesAsync();

        var resp = await h.Service.DeleteOrphansAsync([item.Id], Admin);

        await Assert.That(resp.Code).IsEqualTo(RespCodes.Conflict);
        await Assert.That(resp.Message).Contains("source_unavailable");
        await Assert.That(resp.Message).Contains("submount_missing");
        await Assert.That(await h.Db.MediaItems.CountAsync()).IsEqualTo(1);
        await Assert.That(await h.Db.MediaFiles.CountAsync()).IsEqualTo(1);
    }

    [Test]
    public async Task Delete_Orphans_Rejects_When_Personal_Data_Is_Added()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);
        var item = await SeedItemAsync(h.Db, lib.Id, "刚被收藏", "lib/fav", ("a.mkv", 10, 0));
        h.Db.UserMediaStates.Add(new UserMediaState { UserId = Admin.Id, ItemId = item.Id, Favorite = true });
        await h.Db.SaveChangesAsync();

        var list = await h.Service.ListOrphansAsync(lib.Id, Admin);
        await Assert.That(list.Data!.Select(o => o.ItemId)).DoesNotContain(item.Id);

        var resp = await h.Service.DeleteOrphansAsync([item.Id], Admin);

        await Assert.That(resp.Code).IsEqualTo(RespCodes.Conflict);
        await Assert.That(resp.Message).Contains("favorite");
        await Assert.That(await h.Db.MediaItems.CountAsync()).IsEqualTo(1);
        await Assert.That(await h.Db.UserMediaStates.CountAsync()).IsEqualTo(1);
    }

    [Test]
    public async Task Delete_Orphans_Rejects_Whole_Batch_When_Any_Item_Is_Not_Eligible()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);
        var eligible = await SeedItemAsync(h.Db, lib.Id, "可清理", "lib/ok", ("a.mkv", 10, 0));
        var protectedItem = await SeedItemAsync(h.Db, lib.Id, "稍后看", "lib/later", ("b.mkv", 10, 0));
        h.Db.UserMediaStates.Add(new UserMediaState { UserId = Admin.Id, ItemId = protectedItem.Id, WatchLater = true });
        await h.Db.SaveChangesAsync();

        // 旧客户端全选提交：只要混入一条不可清理，整批拒绝且不写入（避免部分删除造成误解）。
        var resp = await h.Service.DeleteOrphansAsync([eligible.Id, protectedItem.Id], Admin);

        await Assert.That(resp.Code).IsEqualTo(RespCodes.Conflict);
        await Assert.That(resp.Message).Contains("watch_later");
        await Assert.That(await h.Db.MediaItems.CountAsync()).IsEqualTo(2);
    }

    [Test]
    public async Task Orphans_List_Omits_Protected_Manual_And_Unknown_Provenance_Items()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);

        var eligible = await SeedItemAsync(h.Db, lib.Id, "可清理", "lib/auto", ("a.mkv", 10, 0));
        var manualMeta = await SeedItemAsync(h.Db, lib.Id, "手改过", "lib/manual", ("a.mkv", 10, 0));
        manualMeta.FieldOwnersJson = """{"title":"manual"}""";
        var unknown = await SeedItemAsync(h.Db, lib.Id, "来源不明", "lib/unknown", ("a.mkv", 10, 0));
        unknown.Status = MediaItemStatus.Matched;
        unknown.Provenance = MediaProvenance.Unknown;
        unknown.MetadataProvider = "tmdb";
        unknown.MatchConfidence = 1.0;
        var tagged = await SeedItemAsync(h.Db, lib.Id, "自建标签", "lib/tag", ("a.mkv", 10, 0));
        var tag = new MediaTag { Name = "收藏夹" };
        h.Db.MediaTags.Add(tag);
        await h.Db.SaveChangesAsync();
        h.Db.MediaItemTags.Add(new MediaItemTag { ItemId = tagged.Id, TagId = tag.Id });
        h.Db.Set<LibraryFieldValue>().Add(new LibraryFieldValue
        {
            ItemId = unknown.Id, Key = "note", Value = "手填", Source = "manual", Locked = true,
        });
        await h.Db.SaveChangesAsync();

        var list = await h.Service.ListOrphansAsync(lib.Id, Admin);

        await Assert.That(list.Code).IsEqualTo(200);
        var ids = list.Data!.Select(o => o.ItemId).ToList();
        await Assert.That(ids).Contains(eligible.Id);
        await Assert.That(ids).DoesNotContain(manualMeta.Id).And.DoesNotContain(unknown.Id).And.DoesNotContain(tagged.Id);
    }

    [Test]
    public async Task Retention_Protects_Each_Single_Personal_Or_Manual_Evidence()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);
        var cases = new List<(MediaItem Item, string Reason)>();

        async Task<MediaItem> Seed(string dir, Action<MediaItem>? configure = null)
        {
            var item = await SeedItemAsync(h.Db, lib.Id, dir, "lib/" + dir, ("a.mkv", 10, 0));
            configure?.Invoke(item);
            await h.Db.SaveChangesAsync();
            return item;
        }

        var favorite = await Seed("favorite");
        h.Db.UserMediaStates.Add(new UserMediaState { UserId = Admin.Id, ItemId = favorite.Id, Favorite = true });
        var watched = await Seed("watched");
        h.Db.UserMediaStates.Add(new UserMediaState { UserId = Admin.Id, ItemId = watched.Id, Watched = true });
        var later = await Seed("later");
        h.Db.UserMediaStates.Add(new UserMediaState { UserId = Admin.Id, ItemId = later.Id, WatchLater = true });
        var flagged = await Seed("flagged");
        h.Db.UserMediaStates.Add(new UserMediaState { UserId = Admin.Id, ItemId = flagged.Id, Flagged = true });
        var note = await Seed("note");
        h.Db.UserMediaStates.Add(new UserMediaState { UserId = Admin.Id, ItemId = note.Id, FlagNote = "留一留" });
        var rating = await Seed("rating");
        h.Db.UserMediaStates.Add(new UserMediaState { UserId = Admin.Id, ItemId = rating.Id, UserRating = 8 });
        var progress = await Seed("progress");
        h.Db.UserMediaStates.Add(new UserMediaState { UserId = Admin.Id, ItemId = progress.Id, ProgressSeconds = 42 });
        var history = await Seed("history");
        h.Db.MediaWatchSessions.Add(new MediaWatchSession
        {
            UserId = Admin.Id, ItemId = history.Id, Token = "t", StartedAt = Now, LastAt = Now,
        });
        var playlist = await Seed("playlist");
        var list = new MediaPlaylist { UserId = Admin.Id, Name = "p", CreatedAt = Now, UpdatedAt = Now };
        h.Db.MediaPlaylists.Add(list);
        await h.Db.SaveChangesAsync();
        h.Db.MediaPlaylistItems.Add(new MediaPlaylistItem { PlaylistId = list.Id, ItemId = playlist.Id, Position = 0, AddedAt = Now });

        var fileProgress = await Seed("file-progress");
        var fp = await h.Db.MediaFiles.SingleAsync(f => f.ItemId == fileProgress.Id);
        h.Db.UserMediaFileStates.Add(new UserMediaFileState
        {
            UserId = Admin.Id, ItemId = fileProgress.Id, FileId = fp.Id, PositionSeconds = 30, UpdatedAt = Now,
        });
        var track = await Seed("track");
        var tf = await h.Db.MediaFiles.SingleAsync(f => f.ItemId == track.Id);
        h.Db.UserMediaFileStates.Add(new UserMediaFileState
        {
            UserId = Admin.Id, ItemId = track.Id, FileId = tf.Id, AudioTrack = "ja", UpdatedAt = Now,
        });
        var bookmarks = await Seed("bookmarks");
        var bf = await h.Db.MediaFiles.SingleAsync(f => f.ItemId == bookmarks.Id);
        h.Db.Set<PlaybackMarks>().Add(new PlaybackMarks { UserId = Admin.Id, FileId = bf.Id, Marks = "[12.5]" });
        var intro = await Seed("intro");
        var inf = await h.Db.MediaFiles.SingleAsync(f => f.ItemId == intro.Id);
        h.Db.Set<PlaybackMarks>().Add(new PlaybackMarks { UserId = Admin.Id, FileId = inf.Id, Intro = 15 });

        var manualOwner = await Seed("manual-owner", i => i.FieldOwnersJson = """{"title":"manual"}""");
        var manualField = await Seed("manual-field");
        h.Db.Set<LibraryFieldValue>().Add(new LibraryFieldValue
        {
            ItemId = manualField.Id, Key = "note", Value = "x", Source = "manual",
        });
        var lockedField = await Seed("locked-field");
        h.Db.Set<LibraryFieldValue>().Add(new LibraryFieldValue
        {
            ItemId = lockedField.Id, Key = "note2", Value = "y", Source = "filename", Locked = true,
        });
        var tagged = await Seed("tagged");
        var tag = new MediaTag { Name = "t" };
        h.Db.MediaTags.Add(tag);
        await h.Db.SaveChangesAsync();
        h.Db.MediaItemTags.Add(new MediaItemTag { ItemId = tagged.Id, TagId = tag.Id });
        await h.Db.SaveChangesAsync();

        cases.Add((favorite, MediaRetentionReasons.Favorite));
        cases.Add((watched, MediaRetentionReasons.Watched));
        cases.Add((later, MediaRetentionReasons.WatchLater));
        cases.Add((flagged, MediaRetentionReasons.Flagged));
        cases.Add((note, MediaRetentionReasons.FlagNote));
        cases.Add((rating, MediaRetentionReasons.UserRating));
        cases.Add((progress, MediaRetentionReasons.Progress));
        cases.Add((history, MediaRetentionReasons.PlayHistory));
        cases.Add((playlist, MediaRetentionReasons.Playlist));
        cases.Add((fileProgress, MediaRetentionReasons.FileProgress));
        cases.Add((track, MediaRetentionReasons.TrackPreference));
        cases.Add((bookmarks, MediaRetentionReasons.Bookmarks));
        cases.Add((intro, MediaRetentionReasons.IntroOutro));
        cases.Add((manualOwner, MediaRetentionReasons.ManualMetadata));
        cases.Add((manualField, MediaRetentionReasons.ManualFields));
        cases.Add((lockedField, MediaRetentionReasons.LockedFields));
        cases.Add((tagged, MediaRetentionReasons.ManualTags));

        var listed = (await h.Service.ListOrphansAsync(lib.Id, Admin)).Data!.Select(o => o.ItemId).ToHashSet();
        foreach (var (item, reason) in cases)
        {
            // 每种依据单独触发保护：不进入旧清理清单，提交也被拒绝并点名原因。
            await Assert.That(listed).DoesNotContain(item.Id);
            var resp = await h.Service.DeleteOrphansAsync([item.Id], Admin);
            await Assert.That(resp.Code).IsEqualTo(RespCodes.Conflict);
            await Assert.That(resp.Message).Contains(reason);
        }
        await Assert.That(await h.Db.MediaItems.CountAsync()).IsEqualTo(cases.Count);
    }

    [Test]
    public async Task Offline_Library_Root_Is_Treated_As_Unknown_Availability_And_Blocks_Cleanup()
    {
        using var h = new Harness();
        // 库根 /test/offline 在挂载上不存在（模拟来源离线/未挂载），条目下的文件自然 stat 不到。
        var lib = await SeedLibraryAsync(h, path: "/test/offline", name: "离线库");
        var item = await SeedItemAsync(h.Db, lib.Id, "离线条目", "offline/x", ("a.mkv", 10, 0));

        var list = await h.Service.ListOrphansAsync(lib.Id, Admin);
        await Assert.That(list.Code).IsEqualTo(200);
        await Assert.That(list.Data!).IsEmpty();

        var resp = await h.Service.DeleteOrphansAsync([item.Id], Admin);
        await Assert.That(resp.Code).IsEqualTo(RespCodes.Conflict);
        await Assert.That(resp.Message).Contains(MediaRetentionReasons.AvailabilityUnknown);
        await Assert.That(await h.Db.MediaItems.CountAsync()).IsEqualTo(1);
    }

    [Test]
    public async Task Empty_State_Rows_And_Manual_Match_Provenance()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);

        // 空状态行（取消收藏后的全默认行）本身不触发保留，仍可进入旧清理清单。
        var canceled = await SeedItemAsync(h.Db, lib.Id, "取消收藏后", "lib/canceled", ("a.mkv", 10, 0));
        h.Db.UserMediaStates.Add(new UserMediaState { UserId = Admin.Id, ItemId = canceled.Id });
        // 人工指定匹配（旧字段上表现为 provider + 置信度 1）无法证明为纯自动 → 来源不明，拒绝清理。
        var manualMatch = await SeedItemAsync(h.Db, lib.Id, "人工匹配", "lib/manual-match", ("a.mkv", 10, 0));
        manualMatch.Status = MediaItemStatus.Matched;
        manualMatch.Provenance = MediaProvenance.Unknown;
        manualMatch.MetadataProvider = "tmdb";
        manualMatch.MatchConfidence = 1.0;
        // 扫描创建并记录自动来源且无个人数据：可清理。
        var autoMatch = await SeedItemAsync(h.Db, lib.Id, "自动匹配", "lib/auto-match", ("a.mkv", 10, 0));
        autoMatch.Status = MediaItemStatus.Matched;
        autoMatch.MetadataProvider = "tmdb";
        autoMatch.MatchConfidence = 1.0;
        await h.Db.SaveChangesAsync();

        var listed = (await h.Service.ListOrphansAsync(lib.Id, Admin)).Data!.Select(o => o.ItemId).ToList();
        await Assert.That(listed).Contains(canceled.Id).And.Contains(autoMatch.Id).And.DoesNotContain(manualMatch.Id);

        var rejected = await h.Service.DeleteOrphansAsync([manualMatch.Id], Admin);
        await Assert.That(rejected.Code).IsEqualTo(RespCodes.Conflict);
        await Assert.That(rejected.Message).Contains(MediaRetentionReasons.ProvenanceUnknown);

        await Assert.That((await h.Service.DeleteOrphansAsync([canceled.Id, autoMatch.Id], Admin)).Code).IsEqualTo(200);
        await Assert.That(await h.Db.MediaItems.CountAsync()).IsEqualTo(1);
    }

    [Test]
    public async Task Delete_Orphans_Is_Idempotent_And_Rejects_Guests()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);
        var item = await SeedItemAsync(h.Db, lib.Id, "孤儿", "lib/orphan", ("gone.mkv", 10, 0));

        await Assert.That((await h.Service.DeleteOrphansAsync([item.Id], Guest)).Code).IsEqualTo(403);

        await Assert.That((await h.Service.DeleteOrphansAsync([item.Id], Admin)).Code).IsEqualTo(200);
        // 第二次：行已经没了，仍然 200（清理页可能重复点）。
        await Assert.That((await h.Service.DeleteOrphansAsync([item.Id], Admin)).Code).IsEqualTo(200);
        // 空列表同样直接成功。
        await Assert.That((await h.Service.DeleteOrphansAsync([], Admin)).Code).IsEqualTo(200);
    }

    [Test]
    public async Task Delete_Orphans_Clears_Related_Rows_And_Want_Backfill()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);
        var item = await SeedItemAsync(h.Db, lib.Id, "孤儿", "lib/orphan", ("gone.mkv", 10, 0));
        var person = new MediaPerson { Name = "演员", TmdbId = "42" };
        h.Db.MediaPersons.Add(person);
        await h.Db.SaveChangesAsync();

        h.Db.MediaItemPersons.Add(new MediaItemPerson { ItemId = item.Id, PersonId = person.Id, Role = "actor" });
        var want = new MediaWant { ExternalId = "550", MediaType = "movie", Title = "孤儿", ItemId = item.Id, CreatedAt = Now };
        h.Db.MediaWants.Add(want);
        await h.Db.SaveChangesAsync();

        var resp = await h.Service.DeleteOrphansAsync([item.Id], Admin);

        await Assert.That(resp.Code).IsEqualTo(200);
        await Assert.That(await h.Db.MediaItemPersons.CountAsync()).IsEqualTo(0);
        // 想看记录保留，只把指向已删条目的回填写空，否则会显示一条点进去 404 的「已入库」。
        await Assert.That(await h.Db.MediaWants.CountAsync()).IsEqualTo(1);
        await Assert.That((await h.Db.MediaWants.SingleAsync()).ItemId).IsNull();
    }

    // ------------------------------------------------------------------
    // 重复文件
    // ------------------------------------------------------------------

    [Test]
    public async Task Metadata_Candidates_Include_Unverified_Content()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);
        // 同一部片子被扫成两个条目，文件内容一致 → 应当成组。
        var a = await SeedItemAsync(h.Db, lib.Id, "甲", "lib/a", ("movie.mkv", 1024, 5400));
        var b = await SeedItemAsync(h.Db, lib.Id, "乙", "lib/b", ("movie.mkv", 1024, 5400));
        h.Write("/test/lib/a/movie.mkv", Filler(1024, 7));
        h.Write("/test/lib/b/movie.mkv", Filler(1024, 7));

        // 同尺寸不同内容也只显示为候选。
        var c = await SeedItemAsync(h.Db, lib.Id, "丙", "lib/c", ("movie.mkv", 1024, 5400));
        h.Write("/test/lib/c/movie.mkv", Filler(1024, 9));

        var resp = await h.Service.ListDuplicatesAsync(lib.Id, Admin);

        await Assert.That(resp.Code).IsEqualTo(200);
        await Assert.That(resp.Data!.Count).IsEqualTo(1);
        var group = resp.Data![0];
        await Assert.That(group.SizeBytes).IsEqualTo(1024);
        await Assert.That(group.Count).IsEqualTo(3);
        await Assert.That(group.Items.Select(i => i.ItemId)).IsEquivalentTo(new List<long> { a.Id, b.Id, c.Id });
    }

    [Test]
    public async Task Duplicates_Do_Not_Group_Files_With_Different_Duration()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);
        // 内容与大小都一样，但时长不同 —— 一个是正片一个是预告，不能算重复。
        await SeedItemAsync(h.Db, lib.Id, "正片", "lib/a", ("movie.mkv", 512, 5400));
        await SeedItemAsync(h.Db, lib.Id, "预告", "lib/b", ("movie.mkv", 512, 120));
        h.Write("/test/lib/a/movie.mkv", Filler(512, 3));
        h.Write("/test/lib/b/movie.mkv", Filler(512, 3));

        var resp = await h.Service.ListDuplicatesAsync(lib.Id, Admin);

        await Assert.That(resp.Code).IsEqualTo(200);
        await Assert.That(resp.Data!.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Reject_Legacy_Duplicate_Delete_With_Trash()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h, trash: "/test/trash");
        var keep = await SeedItemAsync(h.Db, lib.Id, "保留", "lib/keep", ("m.mkv", 256, 100));
        var dup = await SeedItemAsync(h.Db, lib.Id, "重复", "lib/dup", ("m.mkv", 256, 100));
        h.Write("/test/lib/keep/m.mkv", Filler(256, 1));
        h.Write("/test/lib/dup/m.mkv", Filler(256, 1));

        var resp = await h.Service.DeleteDuplicatesAsync([dup.Id], Admin);

        await Assert.That(resp.Code).IsEqualTo(409);
        await Assert.That(await h.Db.MediaItems.CountAsync()).IsEqualTo(2);
        await Assert.That(h.Exists("/test/lib/dup/m.mkv")).IsTrue();
    }

    [Test]
    public async Task Reject_Legacy_Duplicate_Delete_Without_Trash()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);
        var dup = await SeedItemAsync(h.Db, lib.Id, "重复", "lib/dup", ("m.mkv", 128, 100));
        h.Write("/test/lib/dup/m.mkv", Filler(128, 2));

        var resp = await h.Service.DeleteDuplicatesAsync([dup.Id], Admin);

        await Assert.That(resp.Code).IsEqualTo(409);
        await Assert.That(await h.Db.MediaItems.CountAsync()).IsEqualTo(1);
        await Assert.That(h.Exists("/test/lib/dup/m.mkv")).IsTrue();
    }

    // ------------------------------------------------------------------
    // 单条删除 / 回收站
    // ------------------------------------------------------------------

    [Test]
    public async Task Delete_Item_With_DeleteFiles_False_Only_Drops_Rows()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);
        var item = await SeedItemAsync(h.Db, lib.Id, "条目", "lib/x", ("m.mkv", 32, 10));
        h.Write("/test/lib/x/m.mkv", Filler(32, 4));

        var resp = await h.Service.DeleteItemAsync(item.Id, deleteFiles: false, Admin);

        await Assert.That(resp.Code).IsEqualTo(200);
        await Assert.That(await h.Db.MediaItems.CountAsync()).IsEqualTo(0);
        await Assert.That(h.Exists("/test/lib/x/m.mkv")).IsTrue();
    }

    [Test]
    public async Task Missing_Item_Physical_Preview_Refused_And_Metadata_Only_Removes_Row()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);
        var item = await SeedItemAsync(h.Db, lib.Id, "条目", "lib/x", ("m.mkv", 32, 10));

        // deleteFiles = true，但文件早没了：不该卡在「删不掉」上。
        var denied = await h.Service.DeleteItemAsync(item.Id, deleteFiles: true, Admin);
        await Assert.That(denied.Code).IsEqualTo(409);
        await Assert.That((await h.Service.PreviewPhysicalItemAsync(item.Id, Admin, default)).Code).IsEqualTo(409);
        await Assert.That(await h.Db.MediaItems.CountAsync()).IsEqualTo(1);
        var resp = await h.Service.DeleteItemAsync(item.Id, deleteFiles: false, Admin);
        await Assert.That(resp.Code).IsEqualTo(200);
        await Assert.That(await h.Db.MediaItems.CountAsync()).IsEqualTo(0);
    }

    [Test]
    public async Task Empty_Trash_Clears_Contents_And_Keeps_The_Directory()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h, trash: "/test/trash");
        h.Write("/test/trash/old/a.mkv", Filler(8, 1));
        h.Write("/test/trash/old/b.mkv", Filler(8, 2));

        await Assert.That((await h.Service.EmptyTrashAsync(lib.Id, Admin)).Code).IsEqualTo(409);
        var preview = await h.Service.PreviewPhysicalTrashAsync(lib.Id, Admin, default);
        await Assert.That(preview.Code).IsEqualTo(200);
        await Assert.That(preview.Data!.Files.Length).IsEqualTo(2);
        await Assert.That(preview.Data!.Permanent).IsTrue();
        await Assert.That(h.Exists("/test/trash/old/a.mkv")).IsTrue();
        await Assert.That((await h.Service.ConfirmPhysicalTrashAsync(lib.Id, preview.Data.Token, false, Admin, default)).Code).IsEqualTo(400);
        var resp = await h.Service.ConfirmPhysicalTrashAsync(lib.Id, preview.Data.Token, true, Admin, default);
        await Assert.That(resp.Code).IsEqualTo(200);
        await Assert.That((await h.Service.ConfirmPhysicalTrashAsync(lib.Id, preview.Data.Token, true, Admin, default)).Code).IsEqualTo(409);
        await Assert.That(h.Exists("/test/trash/old/a.mkv")).IsFalse();
        await Assert.That(h.Exists("/test/trash/old/b.mkv")).IsFalse();
        await Assert.That(h.Exists("/test/trash/old")).IsFalse();
        // 回收站目录本身保留，后续删除还能直接往里放。
        await Assert.That(h.Exists("/test/trash")).IsTrue();
    }

    [Test]
    public async Task Empty_Trash_Requires_A_Configured_Directory()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);
        var resp = await h.Service.PreviewPhysicalTrashAsync(lib.Id, Admin, default);
        await Assert.That(resp.Code).IsEqualTo(400);
    }

    [Test]
    public async Task Empty_Trash_Refuses_Storage_Root_And_Unknown_Library()
    {
        using var h = new Harness();
        var root = await SeedLibraryAsync(h, name: "指到根", trash: "/");
        await Assert.That((await h.Service.PreviewPhysicalTrashAsync(root.Id, Admin, default)).Code).IsEqualTo(400);
        await Assert.That((await h.Service.PreviewPhysicalTrashAsync(9999, Admin, default)).Code).IsEqualTo(404);
    }


    [Test]
    public async Task Physical_Trash_Preview_Rejects_Added_File_And_Unavailable_Is_Not_Empty()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h, trash: "/test/trash");
        await Assert.That((await h.Service.PreviewPhysicalTrashAsync(lib.Id, Admin, default)).Code).IsEqualTo(409);
        h.Memory.CreateDirectory("/trash");
        var empty = await h.Service.PreviewPhysicalTrashAsync(lib.Id, Admin, default);
        await Assert.That(empty.Code).IsEqualTo(200);
        await Assert.That(empty.Data!.Files.Length).IsEqualTo(0);
        h.Write("/test/trash/old/a.mkv", [1,2,3]);
        var preview = await h.Service.PreviewPhysicalTrashAsync(lib.Id, Admin, default);
        await Assert.That(preview.Code).IsEqualTo(200);
        var token = preview.Data!.Token;
        await Assert.That((await h.Service.ConfirmPhysicalTrashAsync(lib.Id, token, true, new User { Id = 2 }, default)).Code).IsEqualTo(409);
        h.Write("/test/trash/old/new.mkv", [4,5,6]);
        await Assert.That((await h.Service.ConfirmPhysicalTrashAsync(lib.Id, token, true, Admin, default)).Code).IsEqualTo(409);
        await Assert.That(h.Exists("/test/trash/old/a.mkv")).IsTrue();
        await Assert.That(h.Exists("/test/trash/old/new.mkv")).IsTrue();
        var fresh = await h.Service.PreviewPhysicalTrashAsync(lib.Id, Admin, default);
        await Assert.That(fresh.Data!.Files.Length).IsEqualTo(2);
        await Assert.That((await h.Service.ConfirmPhysicalTrashAsync(lib.Id, fresh.Data.Token, true, Admin, default)).Code).IsEqualTo(200);
        await Assert.That(h.Exists("/test/trash/old/a.mkv")).IsFalse();
        await Assert.That(h.Exists("/test/trash/old/new.mkv")).IsFalse();
        await Assert.That(h.Exists("/test/trash")).IsTrue();
    }

    [Test]
    public async Task Physical_Item_Preview_Binds_Current_File_Revision_And_Exact_Trash_Target()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h, trash: "/test/trash");
        h.Memory.CreateDirectory("/trash");
        var item = await SeedItemAsync(h.Db, lib.Id, "reviewed", "lib/x", ("a.mkv", 3, 10));
        h.Write("/test/lib/x/a.mkv", [1,2,3]);
        var row = await h.Db.MediaFiles.SingleAsync();
        row.Availability = MediaAvailability.Available;
        await h.Db.SaveChangesAsync();
        var preview = await h.Service.PreviewPhysicalItemAsync(item.Id, Admin, default);
        await Assert.That(preview.Code).IsEqualTo(200);
        await Assert.That(preview.Data!.Permanent).IsFalse();
        var dest = preview.Data.Files[0].Destination!;
        await Assert.That(dest).IsEqualTo("/test/trash/test/lib/x/a.mkv");
        await Assert.That((await h.Service.DeleteItemAsync(item.Id, true, Admin)).Code).IsEqualTo(409);
        await Assert.That((await h.Service.ConfirmPhysicalTrashAsync(lib.Id, preview.Data.Token, true, Admin, default)).Code).IsEqualTo(409);
        h.Write(dest, [8,9]);
        await Assert.That((await h.Service.ConfirmPhysicalItemAsync(item.Id, preview.Data.Token, false, Admin, default)).Code).IsEqualTo(409);
        await Assert.That(h.Exists("/test/lib/x/a.mkv")).IsTrue();
        var revised = await h.Service.PreviewPhysicalItemAsync(item.Id, Admin, default);
        await Assert.That(revised.Code).IsEqualTo(200);
        var next = revised.Data!.Files[0].Destination!;
        await Assert.That(next).IsNotEqualTo(dest);
        row.Revision++;
        await h.Db.SaveChangesAsync();
        await Assert.That((await h.Service.ConfirmPhysicalItemAsync(item.Id, revised.Data.Token, false, Admin, default)).Code).IsEqualTo(409);
        var fresh = await h.Service.PreviewPhysicalItemAsync(item.Id, Admin, default);
        await Assert.That(fresh.Code).IsEqualTo(200);
        await Assert.That((await h.Service.ConfirmPhysicalItemAsync(item.Id, fresh.Data!.Token, false, Admin, default)).Code).IsEqualTo(200);
        await Assert.That(h.Exists("/test/lib/x/a.mkv")).IsFalse();
        await Assert.That(h.Exists(dest)).IsTrue();
        await Assert.That(h.Exists(next)).IsTrue();
        await Assert.That(h.Memory.ReadAllBytes(new UPath(MemPath(dest))).SequenceEqual(new byte[] { 8,9 })).IsTrue();
        await Assert.That(h.Memory.ReadAllBytes(new UPath(MemPath(next))).SequenceEqual(new byte[] { 1,2,3 })).IsTrue();
        await Assert.That(await h.Db.MediaItems.CountAsync()).IsEqualTo(0);
    }

    [Test]
    public async Task Physical_Item_Partial_Move_Preserves_Record_And_Refuses_Replay()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h, trash: "/test/trash");
        h.Memory.CreateDirectory("/trash");
        var item = await SeedItemAsync(h.Db, lib.Id, "partial", "lib/x", ("a.mkv", 3, 10), ("b.mkv", 3, 10));
        h.Write("/test/lib/x/a.mkv", [1,2,3]);
        h.Write("/test/lib/x/b.mkv", [4,5,6]);
        foreach (var row in await h.Db.MediaFiles.ToListAsync()) row.Availability = MediaAvailability.Available;
        await h.Db.SaveChangesAsync();

        var fs = System.Reflection.DispatchProxy.Create<IFileSystemService, PhysicalFaultProxy>();
        var fault = (PhysicalFaultProxy)fs;
        fault.Inner = new FileSystemService(h.Mount);
        var calls = 0;
        fault.Intercept = (method, args) => method.Name == nameof(IFileSystemService.MoveFileOnlyAsync) && ++calls == 2
            ? Task.FromResult(Resp.Fail("synthetic move failure", 500)) : null;
        var service = new MediaCleanupService(h.Db, new MediaLibraryService(h.Db), h.Mount, fs);
        var preview = await service.PreviewPhysicalItemAsync(item.Id, Admin, default);
        await Assert.That(preview.Code).IsEqualTo(200);
        var plan = preview.Data!;
        await Assert.That((await service.ConfirmPhysicalItemAsync(item.Id, plan.Token, false, Admin, default)).Code).IsEqualTo(409);
        await Assert.That(h.Exists(plan.Files[0].Path)).IsFalse();
        await Assert.That(h.Exists(plan.Files[0].Destination!)).IsTrue();
        await Assert.That(h.Exists(plan.Files[1].Path)).IsTrue();
        await Assert.That(h.Exists(plan.Files[1].Destination!)).IsFalse();
        await Assert.That(await h.Db.MediaItems.CountAsync()).IsEqualTo(1);
        await Assert.That(await h.Db.MediaFiles.CountAsync()).IsEqualTo(2);
        await Assert.That((await service.ConfirmPhysicalItemAsync(item.Id, plan.Token, false, Admin, default)).Code).IsEqualTo(409);
        await Assert.That((await service.PreviewPhysicalItemAsync(item.Id, Admin, default)).Code).IsEqualTo(409);
    }

    [Test]
    public async Task Physical_Trash_Late_New_File_Remains_Protected_After_Confirmed_File_Removal()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h, trash: "/test/trash");
        h.Write("/test/trash/folder/old.mkv", [1,2,3]);
        var fs = System.Reflection.DispatchProxy.Create<IFileSystemService, PhysicalFaultProxy>();
        var fault = (PhysicalFaultProxy)fs;
        fault.Inner = new FileSystemService(h.Mount);
        fault.Intercept = (method, args) =>
        {
            if (method.Name == nameof(IFileSystemService.RemoveFileOnlyAsync))
                h.Write("/test/trash/folder/new.mkv", [8,9]);
            return null;
        };
        var service = new MediaCleanupService(h.Db, new MediaLibraryService(h.Db), h.Mount, fs);
        var preview = await service.PreviewPhysicalTrashAsync(lib.Id, Admin, default);
        await Assert.That(preview.Code).IsEqualTo(200);
        await Assert.That((await service.ConfirmPhysicalTrashAsync(lib.Id, preview.Data!.Token, true, Admin, default)).Code).IsEqualTo(409);
        await Assert.That(h.Exists("/test/trash/folder/old.mkv")).IsFalse();
        await Assert.That(h.Exists("/test/trash/folder/new.mkv")).IsTrue();
        await Assert.That(h.Memory.ReadAllBytes(new UPath("/trash/folder/new.mkv")).SequenceEqual(new byte[] {8,9})).IsTrue();
        await Assert.That(h.Exists("/test/trash/folder")).IsTrue();
    }


    [Test]
    public async Task Physical_Receipt_Intent_Must_Be_Committed_Before_IO_And_Outcome_After()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h, trash: "/test/trash");
        h.Memory.CreateDirectory("/trash");
        var item = await SeedItemAsync(h.Db, lib.Id, "receipt", "lib/x", ("a.mkv", 3, 10), ("b.mkv", 3, 10), ("c.mkv", 3, 10));
        foreach (var row in await h.Db.MediaFiles.ToListAsync())
        {
            row.Availability = MediaAvailability.Available;
            h.Write(row.Path, [1, 2, 3]);
        }
        await h.Db.SaveChangesAsync();
        var fs = System.Reflection.DispatchProxy.Create<IFileSystemService, PhysicalFaultProxy>();
        var fault = (PhysicalFaultProxy)fs;
        fault.Inner = new FileSystemService(h.Mount);
        var seen = new List<string[]>();
        fault.Intercept = (method, args) =>
        {
            if (method.Name != nameof(IFileSystemService.MoveFileOnlyAsync)) return null;
            using var separate = h.OpenContext();
            seen.Add(separate.Set<MediaDecision>().AsNoTracking()
                .Where(d => d.RequestId.Contains(":file:")).OrderBy(d => d.RequestId).Select(d => d.Result).ToArray());
            return seen.Count == 2 ? Task.FromResult(Resp.Fail("synthetic move failure", 500)) : null;
        };
        var service = new MediaCleanupService(h.Db, new MediaLibraryService(h.Db), h.Mount, fs);
        var plan = (await service.PreviewPhysicalItemAsync(item.Id, Admin, default)).Data!;
        await Assert.That((await service.ConfirmPhysicalItemAsync(item.Id, plan.Token, false, Admin, default)).Code).IsEqualTo(409);
        await Assert.That(seen.Count).IsEqualTo(2);
        await Assert.That(seen[0].SequenceEqual(new[] {"intent", "not_started", "not_started"})).IsTrue();
        await Assert.That(seen[1].SequenceEqual(new[] {"verified", "intent", "not_started"})).IsTrue();
        using var reopened = h.OpenContext();
        var after = new MediaCleanupService(reopened, new MediaLibraryService(reopened), h.Mount, new FileSystemService(h.Mount));
        var page = (await after.ListPhysicalReceiptsAsync(lib.Id, null, Admin, default)).Data!;
        await Assert.That(page.Content.Single().Status).IsEqualTo("review_required");
        var id = page.Content.Single().Id;
        var detail = (await after.GetPhysicalReceiptAsync(lib.Id, id, Admin, default)).Data!;
        await Assert.That(detail.Entries.Select(e => e.Status).SequenceEqual(new[] {"verified", "uncertain", "not_started"})).IsTrue();
        await Assert.That(detail.Entries[0].Destination).IsEqualTo(plan.Files[0].Destination);
        await Assert.That(detail.Entries[0].FileId).IsEqualTo(plan.Files[0].FileId);
        await Assert.That(detail.Entries[0].Stamp).IsEqualTo(plan.Files[0].Stamp);
        var other = new User { Id = 2 };
        await Assert.That((await after.ListPhysicalReceiptsAsync(lib.Id, null, other, default)).Data!.Content.Length).IsEqualTo(0);
        await Assert.That((await after.GetPhysicalReceiptAsync(lib.Id, id, other, default)).Code).IsEqualTo(404);
        await Assert.That((await after.GetPhysicalReceiptAsync(lib.Id, id, Guest, default)).Code).IsEqualTo(404);
        await Assert.That((await after.ConfirmPhysicalItemAsync(item.Id, plan.Token, false, Admin, default)).Code).IsEqualTo(409);
        await Assert.That(h.Exists(plan.Files[0].Path)).IsFalse();
        await Assert.That(h.Exists(plan.Files[1].Path)).IsTrue();
        await Assert.That(h.Exists(plan.Files[2].Path)).IsTrue();
        await Assert.That(await reopened.MediaItems.CountAsync()).IsEqualTo(1);
    }

    [Test]
    public async Task Physical_Receipt_Initial_Persistence_Fails_Closed_Before_IO()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);
        var item = await SeedItemAsync(h.Db, lib.Id, "receipt", "lib/x", ("a.mkv", 3, 10));
        var file = await h.Db.MediaFiles.SingleAsync();
        file.Availability = MediaAvailability.Available;
        h.Write(file.Path, [1, 2, 3]);
        await h.Db.SaveChangesAsync();
        await h.Db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER fail_physical_receipt BEFORE INSERT ON x_media_decisions
            WHEN NEW.RequestId LIKE 'physical-v1:%'
            BEGIN SELECT RAISE(ABORT, 'synthetic receipt insert failure'); END;
            """);
        var plan = (await h.Service.PreviewPhysicalItemAsync(item.Id, Admin, default)).Data!;
        await Assert.That((await h.Service.ConfirmPhysicalItemAsync(item.Id, plan.Token, true, Admin, default)).Code).IsEqualTo(409);
        await Assert.That(h.Exists(file.Path)).IsTrue();
        using var reopened = h.OpenContext();
        await Assert.That(await reopened.Set<MediaDecision>().CountAsync()).IsEqualTo(0);
        await Assert.That(await reopened.MediaItems.CountAsync()).IsEqualTo(1);
    }

    [Test]
    public async Task Physical_Receipt_Interrupted_Outcome_Remains_Uncertain_And_Is_Not_Replayed()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);
        var item = await SeedItemAsync(h.Db, lib.Id, "receipt", "lib/x", ("a.mkv", 3, 10));
        var file = await h.Db.MediaFiles.SingleAsync();
        file.Availability = MediaAvailability.Available;
        h.Write(file.Path, [1, 2, 3]);
        await h.Db.SaveChangesAsync();
        // Simulate loss of the durable outcome write and the failure-handler write,
        // leaving only the committed intent (the same evidence as process exit).
        await h.Db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER fail_physical_outcome BEFORE UPDATE ON x_media_decisions
            WHEN OLD.Result = 'intent' OR (OLD.Result = 'executing' AND NEW.Result = 'review_required')
            BEGIN SELECT RAISE(ABORT, 'synthetic outcome persistence failure'); END;
            """);
        var plan = (await h.Service.PreviewPhysicalItemAsync(item.Id, Admin, default)).Data!;
        await Assert.That((await h.Service.ConfirmPhysicalItemAsync(item.Id, plan.Token, true, Admin, default)).Code).IsEqualTo(409);
        await Assert.That(h.Exists(file.Path)).IsFalse();
        using var reopened = h.OpenContext();
        var after = new MediaCleanupService(reopened, new MediaLibraryService(reopened), h.Mount, new FileSystemService(h.Mount));
        var page = (await after.ListPhysicalReceiptsAsync(lib.Id, null, Admin, default)).Data!;
        await Assert.That(page.Content.Single().Status).IsEqualTo("review_required");
        var detail = (await after.GetPhysicalReceiptAsync(lib.Id, page.Content.Single().Id, Admin, default)).Data!;
        await Assert.That(detail.Entries.Single().Status).IsEqualTo("uncertain");
        await Assert.That(await reopened.MediaItems.CountAsync()).IsEqualTo(1);
        await Assert.That((await after.ConfirmPhysicalItemAsync(item.Id, plan.Token, true, Admin, default)).Code).IsEqualTo(409);
    }

    [Test]
    public async Task Physical_Receipt_Success_Survives_Item_Row_Removal_And_Rejects_Cross_Library()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);
        var other = await SeedLibraryAsync(h, path: "/test/priv", name: "other");
        var item = await SeedItemAsync(h.Db, lib.Id, "receipt", "lib/x", ("a.mkv", 3, 10));
        var file = await h.Db.MediaFiles.SingleAsync();
        file.Availability = MediaAvailability.Available;
        h.Write(file.Path, [1, 2, 3]);
        await h.Db.SaveChangesAsync();
        var plan = (await h.Service.PreviewPhysicalItemAsync(item.Id, Admin, default)).Data!;
        await Assert.That((await h.Service.ConfirmPhysicalItemAsync(item.Id, plan.Token, true, Admin, default)).Code).IsEqualTo(200);
        using var reopened = h.OpenContext();
        var after = new MediaCleanupService(reopened, new MediaLibraryService(reopened), h.Mount, new FileSystemService(h.Mount));
        var page = (await after.ListPhysicalReceiptsAsync(lib.Id, null, Admin, default)).Data!;
        await Assert.That(page.Content.Single().Status).IsEqualTo("completed");
        var id = page.Content.Single().Id;
        var detail = (await after.GetPhysicalReceiptAsync(lib.Id, id, Admin, default)).Data!;
        await Assert.That(detail.Entries.Single().Status).IsEqualTo("verified");
        await Assert.That((await after.GetPhysicalReceiptAsync(other.Id, id, Admin, default)).Code).IsEqualTo(404);
        await Assert.That((await after.ListPhysicalReceiptsAsync(lib.Id, id, Admin, default)).Data!.Content.Length).IsEqualTo(0);
        await Assert.That(await reopened.MediaItems.CountAsync()).IsEqualTo(0);
    }

    public class PhysicalFaultProxy : System.Reflection.DispatchProxy
    {
        public IFileSystemService Inner { get; set; } = null!;
        public Func<System.Reflection.MethodInfo, object?[]?, object?>? Intercept { get; set; }
        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            var method = targetMethod ?? throw new InvalidOperationException("missing method");
            var intercepted = Intercept?.Invoke(method, args);
            return intercepted ?? method.Invoke(Inner, args);
        }
    }

    [Test]
    public async Task File_Only_System_Operations_Do_Not_Fall_Back_To_Directory_Deletion_Or_Move()
    {
        using var h = new Harness();
        h.Write("/test/lib/dir/keep.txt", [1,2,3]);
        var fs = new FileSystemService(h.Mount);
        await Assert.That((await fs.RemoveFileOnlyAsync("/test/lib/dir", Admin)).Code).IsEqualTo(409);
        await Assert.That((await fs.MoveFileOnlyAsync("/test/lib/dir", "/test/lib/moved", Admin)).Code).IsEqualTo(409);
        await Assert.That(h.Exists("/test/lib/dir/keep.txt")).IsTrue();
        await Assert.That(h.Exists("/test/lib/moved")).IsFalse();
    }

    [Test]
    public async Task Physical_Item_Permanent_Delete_Requires_Explicit_Flag_And_Current_Root()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);
        var item = await SeedItemAsync(h.Db, lib.Id, "reviewed", "lib/x", ("a.mkv", 3, 10));
        h.Write("/test/lib/x/a.mkv", [1,2,3]);
        (await h.Db.MediaFiles.SingleAsync()).Availability = MediaAvailability.Available;
        await h.Db.SaveChangesAsync();
        var preview = await h.Service.PreviewPhysicalItemAsync(item.Id, Admin, default);
        await Assert.That(preview.Code).IsEqualTo(200);
        await Assert.That(preview.Data!.Permanent).IsTrue();
        await Assert.That((await h.Service.ConfirmPhysicalItemAsync(item.Id, preview.Data.Token, false, Admin, default)).Code).IsEqualTo(400);
        lib.RootVersion++;
        await h.Db.SaveChangesAsync();
        await Assert.That((await h.Service.ConfirmPhysicalItemAsync(item.Id, preview.Data.Token, true, Admin, default)).Code).IsEqualTo(409);
        await Assert.That(h.Exists("/test/lib/x/a.mkv")).IsTrue();
        var fresh = await h.Service.PreviewPhysicalItemAsync(item.Id, Admin, default);
        await Assert.That(fresh.Code).IsEqualTo(200);
        await Assert.That((await h.Service.ConfirmPhysicalItemAsync(item.Id, fresh.Data!.Token, true, Admin, default)).Code).IsEqualTo(200);
        await Assert.That(h.Exists("/test/lib/x/a.mkv")).IsFalse();
        await Assert.That(await h.Db.MediaItems.CountAsync()).IsEqualTo(0);
    }

    [Test]
    public async Task Purge_Trash_Deletes_Expired_Files_And_Empty_Directories()
    {
        using var h = new Harness();
        await SeedLibraryAsync(h, trash: "/test/trash");
        h.Write("/test/trash/old/expired.mkv", Filler(8, 1));
        h.Write("/test/trash/old/fresh.mkv", Filler(8, 2));
        h.Write("/test/trash/deep/sub/expired.mkv", Filler(8, 3));
        var old = DateTime.UtcNow.AddDays(-30);
        h.Memory.SetLastWriteTime(new UPath(MemPath("/test/trash/old/expired.mkv")), old);
        h.Memory.SetLastWriteTime(new UPath(MemPath("/test/trash/deep/sub/expired.mkv")), old);

        // 前置：时间确实写到了挂载视图里（否则下面的断言只会测到「枚举没拿到时间」）。
        await Assert.That(h.Mount.Root.GetLastWriteTime(new UPath("/test/trash/old/expired.mkv")))
            .IsLessThan(DateTime.UtcNow.AddDays(-7));

        var removed = await h.Service.PurgeTrashAsync(7);

        await Assert.That(removed).IsEqualTo(2);
        await Assert.That(h.Exists("/test/trash/old/expired.mkv")).IsFalse();
        await Assert.That(h.Exists("/test/trash/deep/sub/expired.mkv")).IsFalse();
        // 未过期的文件不动；删空的子目录一起收走，但回收站根保留。
        await Assert.That(h.Exists("/test/trash/old/fresh.mkv")).IsTrue();
        await Assert.That(h.Exists("/test/trash/deep/sub")).IsFalse();
        await Assert.That(h.Exists("/test/trash")).IsTrue();
    }

    [Test]
    public async Task Purge_Trash_Is_Disabled_At_Zero_And_Never_Touches_Storage_Root()
    {
        using var h = new Harness();
        await SeedLibraryAsync(h, trash: "/test/trash");
        await SeedLibraryAsync(h, path: "/test/root", name: "指到根", trash: "/");
        h.Write("/test/trash/expired.mkv", Filler(8, 1));
        h.Write("/test/outside.mkv", Filler(8, 2));
        var old = DateTime.UtcNow.AddDays(-30);
        h.Memory.SetLastWriteTime(new UPath(MemPath("/test/trash/expired.mkv")), old);
        h.Memory.SetLastWriteTime(new UPath(MemPath("/test/outside.mkv")), old);

        // 0 天 = 永久保留：一个文件都不删。
        await Assert.That(await h.Service.PurgeTrashAsync(0)).IsEqualTo(0);
        await Assert.That(h.Exists("/test/trash/expired.mkv")).IsTrue();

        // 回收站配成 "/" 的库被跳过；否则这一步会把 /test 下的文件一起清掉。
        await Assert.That(await h.Service.PurgeTrashAsync(7)).IsEqualTo(1);
        await Assert.That(h.Exists("/test/trash/expired.mkv")).IsFalse();
        await Assert.That(h.Exists("/test/outside.mkv")).IsTrue();
    }

    [Test]
    public async Task Nested_And_Case_Alias_Roots_Protect_Historical_Parent_Rows()
    {
        using var h = new Harness();
        var parent = await SeedLibraryAsync(h);
        var old = await SeedItemAsync(h.Db, parent.Id, "historical", "lib/nested/x", ("a.mkv", 3, 0));
        var alias = await SeedItemAsync(h.Db, parent.Id, "alias", "lib/NESTED/y", ("b.mkv", 3, 0));
        var sibling = await SeedItemAsync(h.Db, parent.Id, "safe", "lib/nested-other", ("c.mkv", 3, 0));
        await SeedLibraryAsync(h, path: "/test/lib/nested", name: "child");
        var list = await h.Service.ListOrphansAsync(parent.Id, Admin);
        await Assert.That(list.Data!.Select(r => r.ItemId)).IsEquivalentTo(new[] { sibling.Id });
        await Assert.That((await h.Service.DeleteOrphansAsync([old.Id, sibling.Id], Admin)).Code).IsEqualTo(409);
        await Assert.That((await h.Service.DeleteItemAsync(alias.Id, false, Admin)).Code).IsEqualTo(409);
        h.Write("/test/lib/nested/x/a.mkv", [1, 2, 3]);
        await Assert.That((await h.Service.DeleteItemAsync(old.Id, true, Admin)).Code).IsEqualTo(409);
        await Assert.That(h.Exists("/test/lib/nested/x/a.mkv")).IsTrue();
        await Assert.That(await h.Db.MediaItems.CountAsync()).IsEqualTo(3);
        await Assert.That((await h.Service.DeleteOrphansAsync([sibling.Id], Admin)).Code).IsEqualTo(200);
    }

    [Test]
    public async Task Missing_Review_Rechecks_Ownership_Changed_After_Preview()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h);
        var x = await SeedItemAsync(h.Db, lib.Id, "x", "lib/new-owner", ("gone.mkv", 1, 0));
        var request = new MissingRequest(lib.Id, "remove", [new("item", x.Id, 0)]);
        var preview = await h.Service.PreviewAsync(request, Admin.Id, default);
        var data = System.Text.Json.JsonSerializer.SerializeToElement(preview.Data);
        await Assert.That(data.GetProperty("executable").GetInt32()).IsEqualTo(1);
        await SeedLibraryAsync(h, path: "/test/lib/new-owner", name: "new owner");
        var result = await h.Service.ConfirmAsync(request with
        {
            PreviewId = data.GetProperty("previewId").GetString(), RequestId = "ownership-change"
        }, Admin.Id, new OpenList.Infrastructure.Backup.BackupMaintenanceGate(), default);
        await Assert.That(result.Code).IsEqualTo(200);
        await Assert.That(await h.Db.MediaItems.AnyAsync(i => i.Id == x.Id)).IsTrue();
        await Assert.That((await h.Db.Set<MediaDecision>().SingleAsync()).Result.Contains("root_conflict")).IsTrue();
    }

    [Test]
    public async Task Trash_Overlapping_Any_Active_Root_Or_Mount_Is_Never_Used()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h, trash: "/test/unsafe");
        await SeedLibraryAsync(h, path: "/test/unsafe/child", name: "child");
        var item = await SeedItemAsync(h.Db, lib.Id, "live", "lib/x", ("a.mkv", 3, 0));
        h.Write("/test/lib/x/a.mkv", [1, 2, 3]);
        h.Write("/test/unsafe/child/keep.mkv", [4, 5, 6]);
        h.Memory.SetLastWriteTime(new UPath("/unsafe/child/keep.mkv"), DateTime.UtcNow.AddDays(-30));
        await Assert.That((await h.Service.PreviewPhysicalTrashAsync(lib.Id, Admin, default)).Code).IsEqualTo(400);
        await Assert.That(await h.Service.PurgeTrashAsync(7)).IsEqualTo(0);
        await Assert.That((await h.Service.DeleteItemAsync(item.Id, true, Admin)).Code).IsEqualTo(409);
        await Assert.That(h.Exists("/test/unsafe/child/keep.mkv")).IsTrue();
        await Assert.That(h.Exists("/test/lib/x/a.mkv")).IsTrue();
        lib.TrashDirectory = "/test";
        await h.Db.SaveChangesAsync();
        await Assert.That((await h.Service.PreviewPhysicalTrashAsync(lib.Id, Admin, default)).Code).IsEqualTo(400);
        await Assert.That(await h.Service.PurgeTrashAsync(7)).IsEqualTo(0);
        using var separate = new MemoryFileSystem();
        h.Mount.Root.Mount(new UPath("/other"), separate);
        separate.CreateDirectory(new UPath("/older"));
        using (var file = separate.OpenFile(new UPath("/older/keep.mkv"), FileMode.Create, FileAccess.Write))
            file.Write(new byte[] { 5, 6, 7 });
        separate.SetLastWriteTime(new UPath("/older/keep.mkv"), DateTime.UtcNow.AddDays(-30));
        lib.TrashDirectory = "/other";
        await h.Db.SaveChangesAsync();
        await Assert.That((await h.Service.PreviewPhysicalTrashAsync(lib.Id, Admin, default)).Code).IsEqualTo(400);
        await Assert.That(await h.Service.PurgeTrashAsync(7)).IsEqualTo(0);
        await Assert.That(separate.FileExists(new UPath("/older/keep.mkv"))).IsTrue();
    }

    [Test]
    public async Task Cleanup_Respects_Active_Reader_Writer_And_Library_Leases()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h, trash: "/test/trash");
        var item = await SeedItemAsync(h.Db, lib.Id, "live", "lib/x", ("a.mkv", 3, 0));
        h.Write("/test/lib/x/a.mkv", [1, 2, 3]);
        using (var rootRead = MediaRootOwnershipLease.TryRead(h.Db))
        {
            await Assert.That(rootRead).IsNotNull();
            await Assert.That((await h.Service.EmptyTrashAsync(lib.Id, Admin)).Code).IsEqualTo(409);
        }
        using (var libraryLease = MediaLibraryLease.TryAcquire(h.Db, lib.Id))
        {
            await Assert.That(libraryLease).IsNotNull();
            await Assert.That((await h.Service.DeleteItemAsync(item.Id, true, Admin)).Code).IsEqualTo(409);
        }
        using (var rootWrite = MediaRootOwnershipLease.TryWrite(h.Db))
        {
            await Assert.That(rootWrite).IsNotNull();
            await Assert.That((await h.Service.DeleteOrphansAsync([item.Id], Admin)).Code).IsEqualTo(409);
        }
        await Assert.That(h.Exists("/test/lib/x/a.mkv")).IsTrue();
        await Assert.That(await h.Db.MediaItems.CountAsync()).IsEqualTo(1);
    }

    // ------------------------------------------------------------------
    // 帮助方法与替身
    // ------------------------------------------------------------------

    /// <summary>把 VFS 路径换算成内存文件系统里的路径（剥掉挂载点 <c>/test</c>）。</summary>
    private static string MemPath(string vfsPath)
        => vfsPath.StartsWith("/test", StringComparison.Ordinal) ? vfsPath["/test".Length..] : vfsPath;

    /// <summary>生成可复现的定长内容：同一 seed 得同一份字节。</summary>
    private static byte[] Filler(int size, byte seed)
    {
        var bytes = new byte[size];
        for (var i = 0; i < size; i++) bytes[i] = (byte)((seed + i * 31) & 0xFF);
        return bytes;
    }

    private static async Task<MediaLibrary> SeedLibraryAsync(
        Harness h, string path = "/test/lib", string name = "电影", bool @private = false, string? trash = null)
    {
        var db = h.Db;
        var lib = new MediaLibrary
        {
            Name = name,
            Path = path,
            Type = MediaLibraryType.Movie,
            Private = @private,
            TrashDirectory = trash,
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        db.MediaLibraries.Add(lib);
        await db.SaveChangesAsync();
        var binding = await MediaRootOperationBinding.CaptureAsync(db, h.Mount, lib.Id, false, [], default);
        var proof = binding == null ? null : MediaRootCoverageProof.Encode([new($"primary:{lib.Id}", lib.Path,
            lib.RootIdentity, lib.RootVersion, binding.RootConfigurationDigest, binding.RootRuntimeDigest)]);
        db.MediaScanLogs.Add(new MediaScanLog { LibraryId = lib.Id, Scope = "full", Coverage = "complete", RunId = "seed",
            StartedAt = Now.AddSeconds(-1), FinishedAt = Now, RootIdentity = lib.RootIdentity, RootVersion = lib.RootVersion,
            RootCoverageJson = proof });
        await db.SaveChangesAsync();
        return lib;
    }

    /// <summary>
    /// 种一个条目及其文件行。<paramref name="dir"/> 是相对 <c>/test</c> 的目录，
    /// 文件路径为 <c>/test/{dir}/{name}</c>。
    /// </summary>
    private static async Task<MediaItem> SeedItemAsync(
        OpenListDbContext db, long libraryId, string title, string dir,
        params (string Name, long Size, int? Duration)[] files)
    {
        var item = new MediaItem
        {
            LibraryId = libraryId,
            Type = MediaLibraryType.Movie,
            Title = title,
            Provenance = MediaProvenance.Automatic,
            DirectoryPath = "/test/" + dir.Trim('/'),
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        db.MediaItems.Add(item);
        await db.SaveChangesAsync();

        foreach (var (fileName, size, duration) in files)
        {
            db.MediaFiles.Add(new MediaFile
            {
                ItemId = item.Id,
                Path = $"/test/{dir.Trim('/')}/{fileName}",
                Size = size,
                LastVerifiedRunId = "seed",
                Availability = MediaAvailability.Missing,
                DurationSeconds = duration,
                CreatedAt = Now,
            });
        }
        await db.SaveChangesAsync();
        return item;
    }

    /// <summary>一整套替身：内存库 + 挂在 <c>/test</c> 的内存文件系统 + 被测服务。</summary>
    private sealed class CleanupMemoryDriver(MemoryFileSystem memory) : OpenList.Core.Drivers.Base.DriverBase
    {
        public override string DriverName => "QA.Memory";
        public override Task InitAsync(OpenList.Core.Drivers.DriverConfig config, CancellationToken ct = default)
        {
            System = memory;
            return Task.CompletedTask;
        }
    }

    private sealed class Harness : IDisposable
    {
        private readonly SqliteConnection _conn;

        public Harness()
        {
            _conn = new SqliteConnection("DataSource=:memory:");
            _conn.Open();
            var options = new DbContextOptionsBuilder<OpenListDbContext>().UseSqlite(_conn).Options;
            Db = new OpenListDbContext(options, new DatabaseConfig());
            Db.Database.EnsureCreated();

            Memory = new MemoryFileSystem();
            Mount = new MountService(driverFactory: _ => new CleanupMemoryDriver(Memory));
            var storage = new Storage { MountPath = "/test", Driver = "QA.Memory", Addition = "{}",
                CreatedAt = Now, UpdatedAt = Now };
            Db.Storages.Add(storage);
            Db.SaveChanges();
            Mount.LoadAsync(storage).GetAwaiter().GetResult();
            // 库根目录存在（清理只应在来源可访问时判定「文件缺失」）。
            Memory.CreateDirectory(new UPath("/lib"));
            Memory.CreateDirectory(new UPath("/priv"));
            Memory.CreateDirectory(new UPath("/root"));

            var fs = new FileSystemService(Mount);
            var libraries = new MediaLibraryService(Db);
            Service = new MediaCleanupService(Db, libraries, Mount, fs);
        }

        public OpenListDbContext OpenContext() => new(new DbContextOptionsBuilder<OpenListDbContext>().UseSqlite(_conn).Options, new DatabaseConfig());
        public OpenListDbContext Db { get; }
        public MemoryFileSystem Memory { get; }
        public MountService Mount { get; }
        public MediaCleanupService Service { get; }

        public void Write(string vfsPath, byte[] content) => Memory.WriteAllBytes(new UPath(MemPath(vfsPath)), content);

        public bool Exists(string vfsPath)
        {
            var path = new UPath(MemPath(vfsPath));
            return Memory.FileExists(path) || Memory.DirectoryExists(path);
        }

        public void Dispose()
        {
            Mount.Dispose();
            Db.Dispose();
            _conn.Dispose();
        }
    }
}
