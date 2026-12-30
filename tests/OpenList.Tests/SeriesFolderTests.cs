using Microsoft.EntityFrameworkCore;
using OpenList.Core.Configuration;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Services;

namespace OpenList.Tests;

public class SeriesFolderTests
{
    private static async Task<OpenListDbContext> CreateAsync()
    {
        var db = new OpenListDbContext(new DbContextOptionsBuilder<OpenListDbContext>()
            .UseSqlite("Data Source=:memory:").Options, new DatabaseConfig());
        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();
        db.MediaLibraries.Add(new MediaLibrary { Id = 1, Path = "/TV", Name = "TV" });
        await db.SaveChangesAsync();
        return db;
    }

    private static async Task Scan(OpenListDbContext db, params string[] paths)
    {
        var now = DateTimeOffset.UtcNow;
        await new MediaLibraryScanner(null!).PersistAsync(db, 1, "/TV", MediaLibraryType.Mixed,
            paths.Select(p => new MediaFileCandidate("/TV/" + p, 1, now)).ToList(), now, default);
        db.ChangeTracker.Clear();
    }

    private static async Task Apply(OpenListDbContext db, string path, bool enabled)
    {
        var preview = await SeriesFolderRules.ChangeAsync(db, 1, new(path, enabled), default);
        await Assert.That(preview.Code).IsEqualTo(200);
        var saved = await SeriesFolderRules.ChangeAsync(db, 1, new(path, enabled, preview.Data!.Version), default);
        await Assert.That(saved.Code).IsEqualTo(200);
        db.ChangeTracker.Clear();
    }

    [Test]
    public async Task MergeSeasons_ExistingAndNewFiles_PreserveIdentityAndUndo()
    {
        await using var db = await CreateAsync();
        await Scan(db, "剧/10.mkv", "剧/2.mkv", "剧/第二季/EP03.mp4", "剧/花絮/片段.mp4", "剧场/1.mkv");
        var episode = await db.MediaFiles.SingleAsync(f => f.Path.EndsWith("EP03.mp4"));
        var original = await db.MediaItems.SingleAsync(i => i.Id == episode.ItemId);
        original.Title = "手工标题";
        db.UserMediaFileStates.Add(new() { UserId = 1, FileId = episode.Id, ItemId = original.Id, PositionSeconds = 98 });
        db.MediaWatchSessions.Add(new() { UserId = 1, FileId = episode.Id, ItemId = original.Id, Token = "test" });
        db.MediaSuppressions.Add(new() { LibraryId = 1, FileId = episode.Id, ItemId = original.Id });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var plan = await SeriesFolderRules.ChangeAsync(db, 1, new("/TV/剧", true), default);
        await Assert.That(plan.Data!.Total).IsEqualTo(3);
        await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(4);
        await Apply(db, "/TV/剧", true);
        await Scan(db, "剧/Season 02/第1集.mp4", "剧/第二季/EP03.mp4", "剧/S03E01.mkv", "剧/未编号.mkv");
        var show = await db.MediaItems.SingleAsync(i => i.DirectoryPath == "/TV/剧");
        await Assert.That(show.Type).IsEqualTo(MediaLibraryType.TvShow);
        await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(3);
        await Assert.That((await db.MediaWatchSessions.SingleAsync()).ItemId).IsEqualTo(show.Id);
        await Assert.That((await db.UserMediaFileStates.SingleAsync()).ItemId).IsEqualTo(show.Id);
        var service = new MediaLibraryService(db);
        var list = (await service.ListItemFilesAsync(show.Id, new User { Id = 1 })).Data!;
        await Assert.That(string.Join(",", list.Select(f => $"{f.Season}/{f.Episode}"))).IsEqualTo("1/2,1/10,1/,2/1,2/3,3/1");
        db.FilterMediaDisplay = true;
        await Assert.That((await service.ListItemFilesAsync(show.Id, new User { Id = 1 })).Data!.Count).IsEqualTo(5);
        db.FilterMediaDisplay = false;
        await Apply(db, "/TV/剧", false);
        await Assert.That((await db.MediaItems.SingleAsync(i => i.Id == show.Id)).Type).IsEqualTo(MediaLibraryType.Movie);
        await Assert.That((await db.MediaItems.SingleAsync(i => i.Id == original.Id)).Title).IsEqualTo("手工标题");
        await Assert.That((await db.MediaFiles.SingleAsync(f => f.Id == episode.Id)).ItemId).IsEqualTo(original.Id);
        await Assert.That((await db.UserMediaFileStates.SingleAsync()).PositionSeconds).IsEqualTo(98L);
        await Assert.That((await db.MediaSuppressions.SingleAsync()).ItemId).IsEqualTo(original.Id);
        await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(5);
    }

    [Test]
    public async Task RuleBeforeScan_OnlyClaimsDirectFilesAndSeasonFolders()
    {
        await using var db = await CreateAsync();
        await Apply(db, "/TV/剧", true);
        await Scan(db, "剧/Season 02/EP03.mkv", "剧/Season 02/EP01.mkv", "剧/特别篇/01.mkv",
            "剧/片段10.mp4", "剧/片段2.mp4", "剧/Season 02/幕后/01.mkv");
        var show = await db.MediaItems.SingleAsync(i => i.DirectoryPath == "/TV/剧");
        await Assert.That(show.Type).IsEqualTo(MediaLibraryType.TvShow);
        await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(3);
        var files = (await new MediaLibraryService(db).ListItemFilesAsync(show.Id, new User { Id = 1 })).Data!;
        await Assert.That(string.Join(",", files.Select(f => Path.GetFileName(f.Path))))
            .IsEqualTo("片段2.mp4,片段10.mp4,EP01.mkv,EP03.mkv");
        var gaps = await OpenList.Media.Endpoints.MediaBridgeEndpoints.GapsAsync(show.Id, db, default);
        var missing = ((List<OpenList.Media.Endpoints.MediaBridgeEndpoints.Gap>)gaps.Data!).Single();
        await Assert.That(missing.Season).IsEqualTo(2);
        await Assert.That(missing.Episode).IsEqualTo(2);
        await Apply(db, "/TV/剧/Season 02", true);
        await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(4);
        await Apply(db, "/TV/剧/Season 02", false);
        await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(3);
    }

    [Test]
    public async Task Root_RejectsStalePlanAndOutsidePaths_RoundTrips()
    {
        await using var db = await CreateAsync();
        foreach (var path in new[] { "/TV2", "/TV/../Other", "TV" })
            await Assert.That((await SeriesFolderRules.ChangeAsync(db, 1, new(path, true), default)).Code).IsEqualTo(400);
        var empty = await SeriesFolderRules.ChangeAsync(db, 1, new("/TV", true), default);
        await Scan(db, "01.mp4", "02.mp4", "Other/03.mp4");
        var stale = await SeriesFolderRules.ChangeAsync(db, 1, new("/TV", true, empty.Data!.Version), default);
        await Assert.That(stale.Code).IsEqualTo(409);
        await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(3);
        await Apply(db, "/TV", true);
        await Scan(db, "03.mp4");
        await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(2);
        await Assert.That((await db.MediaItems.SingleAsync(i => i.DirectoryPath == "/TV")).Title).IsEqualTo("TV");
        await Apply(db, "/TV", false);
        await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(4);
        await Apply(db, "/TV", true);
        await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(2);
        await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(4);
    }

    [Test]
    public async Task NestedOwnerInvalidatesGroupingPreviewWithoutChangingHistory()
    {
        await using var db = await CreateAsync();
        await Scan(db, "Show/Season 02/EP03.mp4", "Show/01.mp4", "Show-other/01.mp4");
        var episode = await db.MediaFiles.SingleAsync(f => f.Path.EndsWith("EP03.mp4"));
        var fileId = episode.Id;
        var originalItem = episode.ItemId;
        db.UserMediaFileStates.Add(new() { UserId = 1, FileId = fileId, ItemId = originalItem, PositionSeconds = 98 });
        await db.SaveChangesAsync();
        var preview = await SeriesFolderRules.ChangeAsync(db, 1, new("/TV/Show", true), default);
        await Assert.That(preview.Code).IsEqualTo(200);
        await Assert.That(episode.Episode).IsNull();
        db.MediaLibraries.Add(new MediaLibrary { Id = 2, Path = "/TV/Show/Season 02", Name = "Child" });
        await db.SaveChangesAsync();
        var stale = await SeriesFolderRules.ChangeAsync(db, 1, new("/TV/Show", true, preview.Data!.Version), default);
        await Assert.That(stale.Code).IsEqualTo(409);
        await Assert.That(stale.Message).IsEqualTo("root_conflict");
        await Assert.That((await SeriesFolderRules.ChangeAsync(db, 1, new("/TV/Show/Season 02", true), default)).Code).IsEqualTo(409);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var unchanged = await db.MediaFiles.SingleAsync(f => f.Id == fileId);
        await Assert.That(unchanged.ItemId).IsEqualTo(originalItem);
        await Assert.That(unchanged.Episode).IsNull();
        await Assert.That((await db.UserMediaFileStates.SingleAsync()).PositionSeconds).IsEqualTo(98L);
        await Assert.That((await db.MediaLibraries.FindAsync(1L))!.SeriesFoldersJson).IsNull();
        await Apply(db, "/TV/Show-other", true);
    }

    [Test]
    public async Task AliasAndMixedItemAreBlocked_AndRootLeaseSerializesRuleChanges()
    {
        await using var db = await CreateAsync();
        await Scan(db, "Show/01.mp4", "Show/Season 02/EP03.mp4");
        await Apply(db, "/TV/Show", true);
        db.MediaLibraries.Add(new MediaLibrary { Id = 2, Path = "/TV/Show/SEASON 02", Name = "Child" });
        await db.SaveChangesAsync();
        var owner = await MediaActiveRootResolver.CaptureAsync(db, default);
        await Assert.That(owner.OwnsForMutation(1, "/TV/Show/Season 02/EP03.mp4")).IsFalse();
        await Assert.That(owner.OwnsSubtree(1, "/TV/Show")).IsFalse();
        await Assert.That(owner.OwnsSubtree(1, "/TV/Show-other")).IsTrue();
        await Assert.That((await SeriesFolderRules.ChangeAsync(db, 1, new("/TV/Show", false), default)).Message).IsEqualTo("root_conflict");
        using (var writer = MediaRootOwnershipLease.TryWrite(db))
        {
            await Assert.That(writer).IsNotNull();
            await Assert.That((await SeriesFolderRules.ChangeAsync(db, 1, new("/TV/Other", true), default)).Code).IsEqualTo(409);
        }
        var denied = await new MediaLibraryService(db).CreateAsync(new CreateMediaLibraryReq
            { Name = "Alias", Path = "/tv/show/season 02" }, User.System("test"));
        await Assert.That(denied.Code).IsEqualTo(409);
        await Assert.That(await db.MediaLibraries.CountAsync()).IsEqualTo(2);
    }
}
