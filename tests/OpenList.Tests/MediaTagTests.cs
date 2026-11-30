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
/// 标签服务（<see cref="IMediaTagService"/>）的服务层用例。
/// <para>
/// 只覆盖「合并 / 设置 / 计数」这几条容易写错的规则：名称幂等、差集同步、
/// 合并去重（不能撞 UNIQUE(ItemId, TagId)）、游客计数排除私有库。
/// 外部服务（刮削 / 文件系统）都不参与，因此只需要一个内存 SQLite。
/// </para>
/// </summary>
public class MediaTagTests
{
    private static readonly User Admin = new() { Id = 1, Username = "admin" };
    private static readonly User Guest = new() { Id = 0 };
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Create_Is_Idempotent_By_Name()
    {
        using var h = new Harness();

        var first = await h.Service.CreateAsync("  Sci-Fi  ", Admin);
        var second = await h.Service.CreateAsync("Sci-Fi", Admin);

        await Assert.That(first.Code).IsEqualTo(200);
        await Assert.That(second.Code).IsEqualTo(200);
        // 名称去首尾空白后同名返回同一条，不产生第二行。
        await Assert.That(second.Data!.Id).IsEqualTo(first.Data!.Id);
        await Assert.That(await h.Db.MediaTags.CountAsync()).IsEqualTo(1);
    }

    [Test]
    public async Task Create_Rejects_Blank_And_Too_Long_Names()
    {
        using var h = new Harness();

        var blank = await h.Service.CreateAsync("   ", Admin);
        var tooLong = await h.Service.CreateAsync(new string('x', 129), Admin);

        await Assert.That(blank.Code).IsEqualTo(400);
        await Assert.That(tooLong.Code).IsEqualTo(400);
        await Assert.That(await h.Db.MediaTags.CountAsync()).IsEqualTo(0);
    }

    [Test]
    public async Task SetItemTags_Creates_Missing_And_Syncs_Diff()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h.Db);
        var item = await SeedItemAsync(h.Db, lib.Id, "甲");

        var set = await h.Service.SetItemTagsAsync(item.Id, ["动作", "4K"], Admin);
        await Assert.That(set.Code).IsEqualTo(200);
        await Assert.That(set.Data!.Select(t => t.Name)).IsEquivalentTo(new[] { "4K", "动作" });

        // 第二次换成另一组：动作应被移除，4K 保留，新名字自动创建。
        var again = await h.Service.SetItemTagsAsync(item.Id, ["4K", "收藏"], Admin);
        await Assert.That(again.Code).IsEqualTo(200);
        var names = again.Data!.Select(t => t.Name).ToList();
        await Assert.That(names).Contains("4K");
        await Assert.That(names).Contains("收藏");
        await Assert.That(names).DoesNotContain("动作");

        // 标签表里「动作」还在（设置条目标签不清理孤儿标签），关联只剩两条。
        await Assert.That(await h.Db.MediaTags.CountAsync()).IsEqualTo(3);
        await Assert.That(await h.Db.MediaItemTags.CountAsync(r => r.ItemId == item.Id)).IsEqualTo(2);
    }

    [Test]
    public async Task SetItemTags_Is_Case_Insensitive_For_Existing_Tags()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h.Db);
        var item = await SeedItemAsync(h.Db, lib.Id, "甲");
        await h.Service.CreateAsync("Sci-Fi", Admin);

        var resp = await h.Service.SetItemTagsAsync(item.Id, ["sci-fi"], Admin);

        await Assert.That(resp.Code).IsEqualTo(200);
        // 复用已有那条（保留原拼写），而不是新建一条只差大小写的重复标签。
        await Assert.That(await h.Db.MediaTags.CountAsync()).IsEqualTo(1);
        await Assert.That(resp.Data!.Single().Name).IsEqualTo("Sci-Fi");
    }

    [Test]
    public async Task Merge_Moves_Links_And_Dedupes_Then_Deletes_Sources()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h.Db);
        var a = await SeedItemAsync(h.Db, lib.Id, "甲");
        var b = await SeedItemAsync(h.Db, lib.Id, "乙");

        var keep = (await h.Service.CreateAsync("合集", Admin)).Data!;
        var move = (await h.Service.CreateAsync("待合并", Admin)).Data!;
        var other = (await h.Service.CreateAsync("无关联", Admin)).Data!;

        // 「合集」与「待合并」都挂了甲（合并后必须只剩一条关联）；「待合并」还挂了乙。
        await h.Service.SetItemTagsAsync(a.Id, ["合集", "待合并"], Admin);
        await h.Service.SetItemTagsAsync(b.Id, ["待合并"], Admin);

        var merged = await h.Service.MergeAsync(
            new MergeMediaTagsReq { SourceIds = [move.Id, other.Id], TargetId = keep.Id }, Admin);

        await Assert.That(merged.Code).IsEqualTo(200);
        await Assert.That(merged.Data!.Id).IsEqualTo(keep.Id);
        await Assert.That(merged.Data!.ItemCount).IsEqualTo(2);

        // 来源标签（含没有关联的那个）被删除，目标保留。
        var remaining = await h.Db.MediaTags.Select(t => t.Name).ToListAsync();
        await Assert.That(remaining).IsEquivalentTo(new[] { "合集" });

        // 甲只有一条关联（去重生效），乙迁到目标。
        var links = await h.Db.MediaItemTags.Where(r => r.TagId == keep.Id).ToListAsync();
        await Assert.That(links.Count).IsEqualTo(2);
        await Assert.That(links.Select(r => r.ItemId).Distinct().Count()).IsEqualTo(2);
    }

    [Test]
    public async Task Merge_Can_Create_Target_By_Name()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h.Db);
        var item = await SeedItemAsync(h.Db, lib.Id, "甲");
        var one = (await h.Service.CreateAsync("一", Admin)).Data!;
        var two = (await h.Service.CreateAsync("二", Admin)).Data!;
        await h.Service.SetItemTagsAsync(item.Id, ["一", "二"], Admin);

        var merged = await h.Service.MergeAsync(
            new MergeMediaTagsReq { SourceIds = [one.Id, two.Id], Name = "新目标" }, Admin);

        await Assert.That(merged.Code).IsEqualTo(200);
        await Assert.That(merged.Data!.Name).IsEqualTo("新目标");
        await Assert.That(merged.Data!.ItemCount).IsEqualTo(1);
        await Assert.That(await h.Db.MediaTags.CountAsync()).IsEqualTo(1);
    }

    [Test]
    public async Task Merge_Requires_Sources_And_Existing_Target()
    {
        using var h = new Harness();
        var tag = (await h.Service.CreateAsync("甲", Admin)).Data!;

        var noSource = await h.Service.MergeAsync(new MergeMediaTagsReq { TargetId = tag.Id }, Admin);
        var badTarget = await h.Service.MergeAsync(
            new MergeMediaTagsReq { SourceIds = [tag.Id], TargetId = 9999 }, Admin);
        var badSource = await h.Service.MergeAsync(
            new MergeMediaTagsReq { SourceIds = [9999], TargetId = tag.Id }, Admin);

        await Assert.That(noSource.Code).IsEqualTo(400);
        await Assert.That(badTarget.Code).IsEqualTo(404);
        await Assert.That(badSource.Code).IsEqualTo(404);
    }

    [Test]
    public async Task List_Counts_Only_Visible_Libraries_For_Guests()
    {
        using var h = new Harness();
        var pub = await SeedLibraryAsync(h.Db, name: "公开库");
        var priv = await SeedLibraryAsync(h.Db, path: "/test/priv", name: "私有库", @private: true);
        var pubItem = await SeedItemAsync(h.Db, pub.Id, "公开的");
        var privItem = await SeedItemAsync(h.Db, priv.Id, "私有的");
        await h.Service.SetItemTagsAsync(pubItem.Id, ["共同"], Admin);
        await h.Service.SetItemTagsAsync(privItem.Id, ["共同", "仅私有"], Admin);

        var adminList = await h.Service.ListAsync(Admin);
        var guestList = await h.Service.ListAsync(Guest);

        await Assert.That(adminList.Data!.Single(t => t.Name == "共同").ItemCount).IsEqualTo(2);
        // 游客看不到私有库条目贡献的计数，也不该看到只在私有库出现的标签计数。
        await Assert.That(guestList.Data!.Single(t => t.Name == "共同").ItemCount).IsEqualTo(1);
        await Assert.That(guestList.Data!.Single(t => t.Name == "仅私有").ItemCount).IsEqualTo(0);
    }

    [Test]
    public async Task ListItems_Filters_Private_And_Pages()
    {
        using var h = new Harness();
        var pub = await SeedLibraryAsync(h.Db, name: "公开库");
        var priv = await SeedLibraryAsync(h.Db, path: "/test/priv", name: "私有库", @private: true);
        var first = await SeedItemAsync(h.Db, pub.Id, "一");
        var second = await SeedItemAsync(h.Db, pub.Id, "二");
        var hidden = await SeedItemAsync(h.Db, priv.Id, "私有的");
        var tag = (await h.Service.CreateAsync("共同", Admin)).Data!;
        await h.Service.SetItemTagsAsync(first.Id, ["共同"], Admin);
        await h.Service.SetItemTagsAsync(second.Id, ["共同"], Admin);
        await h.Service.SetItemTagsAsync(hidden.Id, ["共同"], Admin);

        var guestPage = await h.Service.ListItemsAsync(tag.Id, 1, 1, Guest);
        var adminPage = await h.Service.ListItemsAsync(tag.Id, 1, 10, Admin);

        await Assert.That(guestPage.Code).IsEqualTo(200);
        await Assert.That(guestPage.Data!.Total).IsEqualTo(2);
        await Assert.That(guestPage.Data!.Content.Count).IsEqualTo(1);
        await Assert.That(adminPage.Data!.Total).IsEqualTo(3);
        // 越界页返回空内容但总数不变。
        var beyond = await h.Service.ListItemsAsync(tag.Id, 9, 10, Guest);
        await Assert.That(beyond.Data!.Content.Count).IsEqualTo(0);
        await Assert.That(beyond.Data!.Total).IsEqualTo(2);
    }

    [Test]
    public async Task ItemTags_Are_Hidden_With_The_Item()
    {
        using var h = new Harness();
        var priv = await SeedLibraryAsync(h.Db, path: "/test/priv", name: "私有库", @private: true);
        var item = await SeedItemAsync(h.Db, priv.Id, "私有的");
        await h.Service.SetItemTagsAsync(item.Id, ["内部"], Admin);

        var guestRead = await h.Service.ListItemTagsAsync(item.Id, Guest);
        var guestWrite = await h.Service.SetItemTagsAsync(item.Id, ["外部"], Guest);
        var adminRead = await h.Service.ListItemTagsAsync(item.Id, Admin);

        await Assert.That(guestRead.Code).IsEqualTo(404);
        await Assert.That(guestWrite.Code).IsEqualTo(404);
        await Assert.That(adminRead.Code).IsEqualTo(200);
    }

    // ------------------------------------------------------------------
    // 种子与夹具
    // ------------------------------------------------------------------

    private static async Task<MediaLibrary> SeedLibraryAsync(
        OpenListDbContext db, string path = "/test/lib", string name = "电影", bool @private = false)
    {
        var lib = new MediaLibrary
        {
            Name = name,
            Path = path,
            Type = MediaLibraryType.Movie,
            Private = @private,
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        db.MediaLibraries.Add(lib);
        await db.SaveChangesAsync();
        return lib;
    }

    private static async Task<MediaItem> SeedItemAsync(OpenListDbContext db, long libraryId, string title)
    {
        var item = new MediaItem
        {
            LibraryId = libraryId,
            Type = MediaLibraryType.Movie,
            Title = title,
            DirectoryPath = "/test/" + Guid.NewGuid().ToString("N"),
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        db.MediaItems.Add(item);
        await db.SaveChangesAsync();
        return item;
    }

    /// <summary>内存库 + 被测服务（没有任何外部依赖）。</summary>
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
            Service = new MediaTagService(Db, new MediaLibraryService(Db));
        }

        public OpenListDbContext Db { get; }
        public MediaTagService Service { get; }

        public void Dispose()
        {
            Db.Dispose();
            _conn.Dispose();
        }
    }
}
