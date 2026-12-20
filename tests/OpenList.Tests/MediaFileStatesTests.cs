using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Configuration;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Services;

namespace OpenList.Tests;

/// <summary>
/// 按文件续播（x_user_media_file_states）。
///
/// 这张表存在的理由只有一个：多集 / 分段 / 同片多版本里，条目级进度回答不了
/// 「这一集看到哪」。所以测试盯的是三条口径 ——
/// 心跳把位置折到**当前文件**、起播心跳不抹掉已有续播点、播完只标记这一集。
/// </summary>
public class MediaFileStatesTests
{
    private static readonly User User = new() { Id = 1, Username = "admin" };

    [Test]
    public async Task Heartbeat_Folds_Position_Into_Current_File_Only()
    {
        using var ctx = BuildContext();
        var (item, first, second) = await SeedAsync(ctx);
        var sessions = new WatchSessionService(ctx, new FakeLibraryService());

        await ReportAsync(sessions, item.Id, first.Id, 120, duration: 600, closing: false);
        await ReportAsync(sessions, item.Id, second.Id, 30, duration: 900, closing: false);

        var states = await ctx.UserMediaFileStates.AsNoTracking()
            .Where(s => s.UserId == User.Id && s.ItemId == item.Id)
            .ToDictionaryAsync(s => s.FileId);
        await Assert.That(states.Count).IsEqualTo(2);
        await Assert.That(states[first.Id].PositionSeconds).IsEqualTo(120L);
        await Assert.That(states[first.Id].DurationSeconds).IsEqualTo(600L);
        await Assert.That(states[second.Id].PositionSeconds).IsEqualTo(30L);
        await Assert.That(states[second.Id].DurationSeconds).IsEqualTo(900L);
    }

    [Test]
    public async Task Starting_Playback_Does_Not_Wipe_Existing_Position()
    {
        using var ctx = BuildContext();
        var (item, first, _) = await SeedAsync(ctx);
        var sessions = new WatchSessionService(ctx, new FakeLibraryService());

        await ReportAsync(sessions, item.Id, first.Id, 300, duration: 600, closing: false);
        // 起播那一发：位置 0、非收尾 —— 不该把 300 秒抹成 0
        await ReportAsync(sessions, item.Id, first.Id, 0, duration: 600, closing: false);

        var state = await ctx.UserMediaFileStates.AsNoTracking()
            .FirstAsync(s => s.UserId == User.Id && s.FileId == first.Id);
        await Assert.That(state.PositionSeconds).IsEqualTo(300L);
    }

    [Test]
    public async Task Closing_At_Zero_Does_Forget_Position()
    {
        using var ctx = BuildContext();
        var (item, first, _) = await SeedAsync(ctx);
        var sessions = new WatchSessionService(ctx, new FakeLibraryService());

        await ReportAsync(sessions, item.Id, first.Id, 300, duration: 600, closing: false);
        // 收尾信号是「用户真的把进度条拖回片头了」，无条件采纳（新开一段会话再收尾）
        await ReportAsync(sessions, item.Id, first.Id, 0, duration: 600, closing: true);

        var state = await ctx.UserMediaFileStates.AsNoTracking()
            .FirstAsync(s => s.UserId == User.Id && s.FileId == first.Id);
        await Assert.That(state.PositionSeconds).IsEqualTo(0L);
    }

    [Test]
    public async Task Completing_Marks_Only_That_Episode_Watched()
    {
        using var ctx = BuildContext();
        var (item, first, second) = await SeedAsync(ctx);
        var sessions = new WatchSessionService(ctx, new FakeLibraryService());

        await ReportAsync(sessions, item.Id, first.Id, 590, duration: 600, closing: true, completed: true);
        await ReportAsync(sessions, item.Id, second.Id, 20, duration: 900, closing: false);

        var states = await ctx.UserMediaFileStates.AsNoTracking().ToDictionaryAsync(s => s.FileId);
        await Assert.That(states[first.Id].Watched).IsTrue();
        await Assert.That(states[first.Id].PositionSeconds).IsEqualTo(0L);
        await Assert.That(states[second.Id].Watched).IsFalse();
    }

    [Test]
    public async Task Late_Heartbeat_After_Close_Cannot_Clear_Watched()
    {
        using var ctx = BuildContext();
        var (item, first, _) = await SeedAsync(ctx);
        var sessions = new WatchSessionService(ctx, new FakeLibraryService());

        // 播完 → 会话收尾并标记这一集已看
        var token = await ReportAsync(sessions, item.Id, first.Id, 600, duration: 600, closing: true, completed: true);
        // 迟到的进度心跳（同一个 token）不该让已看退回去
        await ReportAsync(sessions, item.Id, first.Id, 10, duration: 600, closing: false, token: token);

        var state = await ctx.UserMediaFileStates.AsNoTracking()
            .FirstAsync(s => s.UserId == User.Id && s.FileId == first.Id);
        await Assert.That(state.Watched).IsTrue();
        await Assert.That(state.PositionSeconds).IsEqualTo(0L);
    }

    [Test]
    public async Task Item_Level_Progress_Is_Not_Touched_By_File_Fold()
    {
        using var ctx = BuildContext();
        var (item, first, _) = await SeedAsync(ctx);
        var sessions = new WatchSessionService(ctx, new FakeLibraryService());

        await ReportAsync(sessions, item.Id, first.Id, 240, duration: 600, closing: false);

        // 条目级进度由前端显式写回，心跳不该替用户"顺手"改掉它
        var state = await ctx.UserMediaStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.UserId == User.Id && s.ItemId == item.Id);
        await Assert.That(state?.ProgressSeconds ?? 0).IsEqualTo(0L);
    }

    [Test]
    public async Task Update_Stores_Track_Preferences_And_Rejects_Negative_Position()
    {
        using var ctx = BuildContext();
        var (_, first, _) = await SeedAsync(ctx);
        var svc = new UserMediaFileStateService(ctx, new FakeLibraryService());

        var ok = await svc.UpdateAsync(first.Id, new UpdateFileWatchStateReq
        {
            PositionSeconds = 42,
            DurationSeconds = 600,
            Watched = true,
            AudioTrack = "a:1",
            SubtitleTrack = "zh-Hans",
        }, User);
        await Assert.That(ok.Code).IsEqualTo(200);
        await Assert.That(ok.Data!.PositionSeconds).IsEqualTo(42L);
        await Assert.That(ok.Data.Watched).IsTrue();
        await Assert.That(ok.Data.AudioTrack).IsEqualTo("a:1");
        await Assert.That(ok.Data.SubtitleTrack).IsEqualTo("zh-Hans");

        ctx.ChangeTracker.Clear();
        var saved = (await svc.ListAsync(first.ItemId, User)).Data!.Single();
        await Assert.That(saved.PositionSeconds).IsEqualTo(42L);
        await Assert.That(saved.AudioTrack).IsEqualTo("a:1");
        await Assert.That(saved.SubtitleTrack).IsEqualTo("zh-Hans");

        var bad = await svc.UpdateAsync(first.Id, new UpdateFileWatchStateReq { PositionSeconds = -1 }, User);
        await Assert.That(bad.Code).IsEqualTo(400);

        var missing = await svc.UpdateAsync(9999, new UpdateFileWatchStateReq { PositionSeconds = 1 }, User);
        await Assert.That(missing.Code).IsEqualTo(404);
    }

    [Test]
    public async Task List_Returns_Only_Played_Files_For_Visible_Items()
    {
        using var ctx = BuildContext();
        var (item, first, _) = await SeedAsync(ctx);
        var sessions = new WatchSessionService(ctx, new FakeLibraryService());
        await ReportAsync(sessions, item.Id, first.Id, 90, duration: 600, closing: false);

        var svc = new UserMediaFileStateService(ctx, new FakeLibraryService());
        var resp = await svc.ListAsync(item.Id, User);

        await Assert.That(resp.Code).IsEqualTo(200);
        await Assert.That(resp.Data!.Select(s => s.FileId).ToArray()).IsEquivalentTo(new[] { first.Id });

        // 隐藏库（/secret）里的条目对普通用户不可见
        var hiddenItem = new MediaItem
        {
            LibraryId = 1,
            Title = "H",
            DirectoryPath = "/secret/h",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        ctx.MediaItems.Add(hiddenItem);
        await ctx.SaveChangesAsync();
        var denied = await svc.ListAsync(hiddenItem.Id, User);
        await Assert.That(denied.Code).IsEqualTo(403);
    }

    // ------------------------------------------------------------------
    // 装置
    // ------------------------------------------------------------------

    /// <summary>上报一次心跳；返回 token 便于模拟迟到事件。</summary>
    private static async Task<string> ReportAsync(
        WatchSessionService sessions, long itemId, long fileId, long position,
        long duration, bool closing, bool completed = false, string? token = null)
    {
        token ??= Guid.NewGuid().ToString("N");
        await sessions.ReportAsync(new ReportWatchReq
        {
            Token = token,
            ItemId = itemId,
            FileId = fileId,
            PositionSeconds = position,
            DurationSeconds = duration,
            Closing = closing,
            Completed = completed,
        }, User);
        return token;
    }

    private static async Task<(MediaItem Item, MediaFile First, MediaFile Second)> SeedAsync(OpenListDbContext ctx)
    {
        var now = DateTimeOffset.UtcNow;
        var item = new MediaItem
        {
            LibraryId = 1,
            Title = "Show",
            DirectoryPath = "/visible/show",
            CreatedAt = now,
            UpdatedAt = now,
        };
        ctx.MediaItems.Add(item);
        await ctx.SaveChangesAsync();

        var first = new MediaFile { ItemId = item.Id, Path = "/visible/show/01.mkv", Size = 1, CreatedAt = now };
        var second = new MediaFile { ItemId = item.Id, Path = "/visible/show/02.mkv", Size = 1, CreatedAt = now };
        ctx.MediaFiles.AddRange(first, second);
        await ctx.SaveChangesAsync();
        return (item, first, second);
    }

    private static OpenListDbContext BuildContext()
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var opts = new DbContextOptionsBuilder<OpenListDbContext>()
            .UseSqlite(conn)
            .Options;
        var ctx = new OpenListDbContext(opts, new DatabaseConfig());
        ctx.Database.EnsureCreated();
        return ctx;
    }

    /// <summary>IMediaLibraryService 假件：`/secret` 前缀不可见，其余都可见。</summary>
    private sealed class FakeLibraryService : IMediaLibraryService
    {
        public Task<Resp<MediaLibrary>> CreateAsync(CreateMediaLibraryReq req, User user, CancellationToken ct = default)
            => Task.FromResult(Resp<MediaLibrary>.Fail("not implemented", 500));
        public Task<Resp> UpdateAsync(long id, UpdateMediaLibraryReq req, User user, CancellationToken ct = default)
            => Task.FromResult(Resp.Fail("not implemented", 500));
        public Task<Resp> DeleteAsync(long id, User user, CancellationToken ct = default)
            => Task.FromResult(Resp.Fail("not implemented", 500));
        public Task<Resp<List<MediaLibrary>>> ListAsync(User user, CancellationToken ct = default)
            => Task.FromResult(Resp<List<MediaLibrary>>.Ok([]));
        public Task<Resp<MediaLibrary>> GetAsync(long id, User user, CancellationToken ct = default)
            => Task.FromResult(Resp<MediaLibrary>.Fail("not implemented", 500));
        public Task<Resp<PageResp<MediaItem>>> ListItemsAsync(MediaItemQuery query, User user, CancellationToken ct = default)
            => Task.FromResult(Resp<PageResp<MediaItem>>.Fail("not implemented", 500));
        public Task<Resp<MediaItem>> GetItemAsync(long itemId, User user, CancellationToken ct = default)
            => Task.FromResult(Resp<MediaItem>.Fail("not implemented", 500));
        public Task<Resp<List<MediaFile>>> ListItemFilesAsync(long itemId, User user, CancellationToken ct = default)
            => Task.FromResult(Resp<List<MediaFile>>.Fail("not implemented", 500));
        public bool CanSeeLibrary(User user, MediaLibrary library) => true;
        public bool CanSeeItem(User user, MediaItem item)
            => !item.DirectoryPath.StartsWith("/secret", StringComparison.Ordinal);
        public Task<bool> CanSeeItemAsync(User user, MediaItem item, CancellationToken ct = default)
            => Task.FromResult(CanSeeItem(user, item));
        public Task<Resp<MediaFile>> SetFileScrapeEnabledAsync(long itemId, long fileId, bool enabled, User user, CancellationToken ct = default)
            => Task.FromResult(Resp<MediaFile>.Fail("not implemented", 500));
    }
}
