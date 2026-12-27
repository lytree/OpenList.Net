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
/// 元数据复核（<see cref="MediaReviewService"/>）：低置信度列表的筛选口径与人工修正的所有权。
/// </summary>
public class MediaReviewTests
{
    private static readonly User Admin = new() { Id = 1, Username = "admin" };
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task List_Returns_Only_Low_Confidence_Matched_Items()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h.Db);
        await SeedItemAsync(h.Db, lib.Id, "低的", MediaItemStatus.Matched, 0.4);
        await SeedItemAsync(h.Db, lib.Id, "高的", MediaItemStatus.Matched, 0.9);
        await SeedItemAsync(h.Db, lib.Id, "未知", MediaItemStatus.Matched, null);
        await SeedItemAsync(h.Db, lib.Id, "待刮", MediaItemStatus.Pending, 0.2);

        var resp = await h.Service.ListAsync(0.75, 1, 20, Admin);

        await Assert.That(resp.Code).IsEqualTo(200);
        await Assert.That(resp.Data!.Total).IsEqualTo(1);
        await Assert.That(resp.Data!.Content.Single().Title).IsEqualTo("低的");
    }

    [Test]
    public async Task Correct_Marks_Fields_Manual_And_Sets_Confidence_One()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h.Db);
        var item = await SeedItemAsync(h.Db, lib.Id, "错的标题", MediaItemStatus.Matched, 0.3);
        item.Year = 1999;
        item.FieldOwnersJson = MediaFieldOwners.Serialize(new Dictionary<string, string>
        {
            ["year"] = MediaFieldOwners.Nfo,
        });
        await h.Db.SaveChangesAsync();

        var resp = await h.Service.CorrectAsync(item.Id, new MediaCorrectReq { Title = "对的标题", Year = 2024, Overview = "" }, Admin);

        await Assert.That(resp.Code).IsEqualTo(200);
        var saved = await h.Db.MediaItems.FirstAsync(i => i.Id == item.Id);
        await Assert.That(saved.Title).IsEqualTo("对的标题");
        await Assert.That(saved.Provenance).IsEqualTo(MediaProvenance.Manual);
        await Assert.That(await h.Db.Set<MediaMaintenanceEvidence>()
            .AnyAsync(e => e.ItemId == item.Id && e.Kind == "manual_clear" && e.FieldKey == "overview")).IsTrue();
        await Assert.That(saved.Year).IsEqualTo(2024);
        await Assert.That(saved.MatchConfidence).IsEqualTo(1d);
        var owners = MediaFieldOwners.Parse(saved.FieldOwnersJson);
        await Assert.That(owners.GetValueOrDefault("title")).IsEqualTo(MediaFieldOwners.Manual);
        await Assert.That(owners.GetValueOrDefault("year")).IsEqualTo(MediaFieldOwners.Manual);
    }

    [Test]
    public async Task Correct_Validates_Ranges_And_Rejects_Guest()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h.Db);
        var item = await SeedItemAsync(h.Db, lib.Id, "甲", MediaItemStatus.Matched, 0.2);
        var guest = new User { Id = 0 };

        var badYear = await h.Service.CorrectAsync(item.Id, new MediaCorrectReq { Year = 1200 }, Admin);
        var badRating = await h.Service.CorrectAsync(item.Id, new MediaCorrectReq { Rating = 12 }, Admin);
        var denied = await h.Service.CorrectAsync(item.Id, new MediaCorrectReq { Title = "乙" }, guest);

        await Assert.That(badYear.Code).IsEqualTo(400);
        await Assert.That(badRating.Code).IsEqualTo(400);
        await Assert.That(denied.Code).IsEqualTo(403);
    }

    // ------------------------------------------------------------------ 夹具

    private static async Task<MediaLibrary> SeedLibraryAsync(OpenListDbContext db)
    {
        var lib = new MediaLibrary
        {
            Name = "电影",
            Path = "/test/lib",
            Type = MediaLibraryType.Movie,
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        db.MediaLibraries.Add(lib);
        await db.SaveChangesAsync();
        return lib;
    }

    private static async Task<MediaItem> SeedItemAsync(
        OpenListDbContext db, long libraryId, string title, MediaItemStatus status, double? confidence)
    {
        var item = new MediaItem
        {
            LibraryId = libraryId,
            Type = MediaLibraryType.Movie,
            Title = title,
            Status = status,
            MatchConfidence = confidence,
            DirectoryPath = "/test/" + Guid.NewGuid().ToString("N"),
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        db.MediaItems.Add(item);
        await db.SaveChangesAsync();
        return item;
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
            Service = new MediaReviewService(Db, new MediaLibraryService(Db));
        }

        public OpenListDbContext Db { get; }
        public MediaReviewService Service { get; }

        public void Dispose()
        {
            Db.Dispose();
            _conn.Dispose();
        }
    }
}
