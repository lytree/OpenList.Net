using OpenList.Media.Endpoints;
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
/// 全局搜索（<see cref="IMediaCatalogService.SearchAsync"/>）与多选题材/年份筛选的服务层用例。
/// <para>
/// 搜索的关键取舍只有两条：**跨库**（不要求先选库）与**可见性**（游客不能从结果或计数里
/// 看到私有库的内容）。这里用内存 SQLite 直接验证这两条，外加分组与上限。
/// </para>
/// </summary>
public class MediaSearchTests
{
    private static readonly User Admin = new() { Id = 1, Username = "admin" };
    private static readonly User Guest = new() { Id = 0 };
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Han_Index_Tracks_Edit_Rebuild_And_Delete()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h.Db);
        var movie = await SeedItemAsync(h.Db, lib.Id, "深海纪录片");
        var terms = h.Db.Set<MediaTextIndex>();
        await Assert.That(await terms.AnyAsync(t => t.ItemId == movie.Id && t.Term == "深海")).IsTrue();
        movie.Title = "星空";
        await h.Db.SaveChangesAsync();
        await Assert.That(await terms.AnyAsync(t => t.Term == "深海")).IsFalse();
        await terms.ExecuteDeleteAsync();
        h.Db.ChangeTracker.Clear();
        var result = await h.Catalog.SearchAsync("星空", 12, Guest);
        await Assert.That(result.Data!.Items.Count).IsEqualTo(1);
        await Assert.That(await MediaTextIndex.Rebuild(h.Db,default)).IsEqualTo(1);
        await Assert.That(await terms.AnyAsync(t => t.Term == "星空")).IsTrue();
        h.Db.MediaItems.Remove(movie);
        await h.Db.SaveChangesAsync();
        await Assert.That(await terms.CountAsync()).IsEqualTo(0);
    }

    [Test]
    public async Task Catalog_Batch_Preview_Idempotence_And_Undo()
    {
        foreach (var field in new[] { "studio", "series", "persons" })
        {
            using var h = new Harness();
            var lib = await SeedLibraryAsync(h.Db);
            var item = await SeedItemAsync(h.Db, lib.Id, "蓝色");
            var preview = await CatalogBatch.Preview(new([item.Id],field,"档案",true),Admin,h.Db,default);
            var token = System.Text.Json.JsonSerializer.SerializeToElement(preview.Data).GetProperty("token").GetGuid();
            await Assert.That(item.FieldOwners.ContainsKey(field)).IsFalse();
            for (int n = 0; n < 2; n++)
            {
                var applied = await CatalogBatch.Apply(token,"confirm",Admin,h.Db,default);
                await Assert.That(applied.Code).IsEqualTo(200);
            }
            var match = await h.Catalog.SearchAsync("档案",10,Admin);
            await Assert.That(match.Data!.Items.Count).IsEqualTo(1);
            var undone = await CatalogBatch.Apply(token,"undo",Admin,h.Db,default);
            await Assert.That(undone.Code).IsEqualTo(200);
            var after = await h.Catalog.SearchAsync("档案",10,Admin);
            await Assert.That(after.Data!.Items.Count).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Cross_Field_Terms_Stay_On_One_Item_And_Reflect_Removal()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h.Db);
        var movie = await SeedItemAsync(h.Db, lib.Id, "深海 Blue");
        await SeedItemAsync(h.Db, lib.Id, "深海");
        var tag = new MediaTag { Name = "纪录片", CreatedAt = Now, UpdatedAt = Now };
        h.Db.MediaTags.Add(tag);
        await h.Db.SaveChangesAsync();
        var link = new MediaItemTag { ItemId = movie.Id, TagId = tag.Id };
        h.Db.MediaItemTags.Add(link);
        await h.Db.SaveChangesAsync();
        var global = await h.Catalog.SearchAsync("深海 纪录片", 12, Guest);
        await Assert.That(global.Data!.Items.Single().Id).IsEqualTo(movie.Id);
        var list = await h.Libs.ListItemsAsync(new MediaItemQuery { Keyword = "BLUE 纪录片", PerPage = 50 }, Admin);
        await Assert.That(list.Data!.Content.Single().Id).IsEqualTo(movie.Id);
        h.Db.MediaItemTags.Remove(link);
        await h.Db.SaveChangesAsync();
        var after = await h.Catalog.SearchAsync("深海 纪录片", 12, Guest);
        await Assert.That(after.Data!.Items.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Search_With_Blank_Keyword_Returns_Empty_Groups()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h.Db);
        await SeedItemAsync(h.Db, lib.Id, "Neo Genesis");

        var resp = await h.Catalog.SearchAsync("   ", 12, Admin);

        await Assert.That(resp.Code).IsEqualTo(200);
        await Assert.That(resp.Data!.Items.Count).IsEqualTo(0);
        await Assert.That(resp.Data!.Persons.Count).IsEqualTo(0);
        await Assert.That(resp.Data!.Tags.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Search_Groups_Items_Persons_Studios_Series_And_Tags()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h.Db);
        var item = await SeedItemAsync(h.Db, lib.Id, "Neo Genesis");

        var person = new MediaPerson { Name = "Neo Director", CreatedAt = Now, UpdatedAt = Now };
        h.Db.MediaPersons.Add(person);
        var studio = new MediaStudio { Name = "Neo Studio", CreatedAt = Now };
        h.Db.MediaStudios.Add(studio);
        var series = new MediaSeries { Name = "Neo Series", CreatedAt = Now };
        h.Db.MediaSeries.Add(series);
        var tag = new MediaTag { Name = "Neo Tag", CreatedAt = Now, UpdatedAt = Now };
        h.Db.MediaTags.Add(tag);
        await h.Db.SaveChangesAsync();

        item.StudioId = studio.Id;
        item.SeriesId = series.Id;
        h.Db.MediaItemPersons.Add(new MediaItemPerson
        {
            ItemId = item.Id,
            PersonId = person.Id,
            Role = "director",
        });
        h.Db.MediaItemTags.Add(new MediaItemTag { ItemId = item.Id, TagId = tag.Id });
        await h.Db.SaveChangesAsync();

        var resp = await h.Catalog.SearchAsync("neo", 12, Guest);

        await Assert.That(resp.Code).IsEqualTo(200);
        await Assert.That(resp.Data!.Items.Single().Id).IsEqualTo(item.Id);
        await Assert.That(resp.Data!.Persons.Single().Name).IsEqualTo("Neo Director");
        await Assert.That(resp.Data!.Persons.Single().ItemCount).IsEqualTo(1);
        await Assert.That(resp.Data!.Studios.Single().Name).IsEqualTo("Neo Studio");
        await Assert.That(resp.Data!.Series.Single().Name).IsEqualTo("Neo Series");
        await Assert.That(resp.Data!.Tags.Single().Name).IsEqualTo("Neo Tag");
        await Assert.That(resp.Data!.Tags.Single().ItemCount).IsEqualTo(1);
    }

    [Test]
    public async Task Search_Hides_Private_Library_From_Guests()
    {
        using var h = new Harness();
        var pub = await SeedLibraryAsync(h.Db, name: "公开库");
        var priv = await SeedLibraryAsync(h.Db, path: "/test/priv", name: "私有库", @private: true);
        await SeedItemAsync(h.Db, pub.Id, "Neo Public");
        var hidden = await SeedItemAsync(h.Db, priv.Id, "Neo Private");

        var tag = new MediaTag { Name = "Neo Hidden", CreatedAt = Now, UpdatedAt = Now };
        h.Db.MediaTags.Add(tag);
        await h.Db.SaveChangesAsync();
        h.Db.MediaItemTags.Add(new MediaItemTag { ItemId = hidden.Id, TagId = tag.Id });
        await h.Db.SaveChangesAsync();

        var guestResp = await h.Catalog.SearchAsync("neo", 12, Guest);
        var adminResp = await h.Catalog.SearchAsync("neo", 12, Admin);

        // 游客只看得到公开库那一条；私有内容连标签建议都不出现（点进去会是空页）。
        await Assert.That(guestResp.Data!.Items.Count).IsEqualTo(1);
        await Assert.That(guestResp.Data!.Items.Single().Title).IsEqualTo("Neo Public");
        await Assert.That(guestResp.Data!.Tags.Count).IsEqualTo(0);
        await Assert.That(adminResp.Data!.Items.Count).IsEqualTo(2);
        await Assert.That(adminResp.Data!.Tags.Single().ItemCount).IsEqualTo(1);
    }

    [Test]
    public async Task Search_Matches_Code_And_Original_Title()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h.Db);
        var byCode = await SeedItemAsync(h.Db, lib.Id, "无关标题");
        byCode.Code = "MIDE-883";
        var byOriginal = await SeedItemAsync(h.Db, lib.Id, "另一个标题");
        byOriginal.OriginalTitle = "Neo Origin";
        await h.Db.SaveChangesAsync();

        var codeResp = await h.Catalog.SearchAsync("mide-883", 12, Admin);
        var originalResp = await h.Catalog.SearchAsync("neo origin", 12, Admin);

        await Assert.That(codeResp.Data!.Items.Single().Id).IsEqualTo(byCode.Id);
        await Assert.That(originalResp.Data!.Items.Single().Id).IsEqualTo(byOriginal.Id);
    }

    [Test]
    public async Task Search_And_Library_List_Match_Directory_And_Source_File_Path()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h.Db);
        var byDirectory = await SeedItemAsync(h.Db, lib.Id, "目录条目");
        byDirectory.DirectoryPath = "/mnt/depth/ALBUM-42";
        var byFile = await SeedItemAsync(h.Db, lib.Id, "文件条目");
        byFile.DirectoryPath = "/mnt/other";
        await h.Db.SaveChangesAsync();
        h.Db.MediaFiles.Add(new MediaFile
        {
            ItemId = byFile.Id,
            Path = "/mnt/other/Season/Deep-File-77.mkv",
            CreatedAt = Now,
        });
        await h.Db.SaveChangesAsync();

        // 小写关键词也要命中大写标题/路径：SQLite 的 instr 区分大小写，不能直接 Contains。
        var directoryList = await h.Libs.ListItemsAsync(
            new MediaItemQuery { Keyword = "album-42", PerPage = 50 }, Admin);
        var fileList = await h.Libs.ListItemsAsync(
            new MediaItemQuery { Keyword = "deep-file-77", PerPage = 50 }, Admin);
        var global = await h.Catalog.SearchAsync("deep-file-77", 12, Admin);

        await Assert.That(directoryList.Data!.Content.Single().Id).IsEqualTo(byDirectory.Id);
        await Assert.That(fileList.Data!.Content.Single().Id).IsEqualTo(byFile.Id);
        await Assert.That(global.Data!.Items.Single().Id).IsEqualTo(byFile.Id);
    }

    [Test]
    public async Task Search_Respects_Limit_Per_Group()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h.Db);
        for (var i = 0; i < 5; i++) await SeedItemAsync(h.Db, lib.Id, $"Neo {i}");

        var resp = await h.Catalog.SearchAsync("neo", 3, Admin);

        await Assert.That(resp.Data!.Items.Count).IsEqualTo(3);
    }

    [Test]
    public async Task ListItems_Supports_Multi_Select_Genres_And_Years()
    {
        using var h = new Harness();
        var lib = await SeedLibraryAsync(h.Db);
        var sciFi = await SeedItemAsync(h.Db, lib.Id, "科幻 2016", year: 2016);
        sciFi.SetGenres(["Sci-Fi"]);
        var dramaOld = await SeedItemAsync(h.Db, lib.Id, "剧情 2016", year: 2016);
        dramaOld.SetGenres(["Drama"]);
        var dramaNew = await SeedItemAsync(h.Db, lib.Id, "剧情 2020", year: 2020);
        dramaNew.SetGenres(["Drama"]);
        await h.Db.SaveChangesAsync();

        // 题材多选是 OR（科幻或剧情），年份再收窄到 2016：应剩下 2016 的那两部。
        var genresOnly = await h.Libs.ListItemsAsync(new MediaItemQuery
        {
            LibraryId = lib.Id,
            Genres = ["Sci-Fi", "Drama"],
        }, Admin);
        var both = await h.Libs.ListItemsAsync(new MediaItemQuery
        {
            LibraryId = lib.Id,
            Genres = ["Sci-Fi", "Drama"],
            Years = [2016],
        }, Admin);

        await Assert.That(genresOnly.Data!.Total).IsEqualTo(3);
        await Assert.That(both.Data!.Total).IsEqualTo(2);
        await Assert.That(both.Data!.Content.Select(i => i.Title).OrderBy(t => t))
            .IsEquivalentTo(new[] { "剧情 2016", "科幻 2016" });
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

    private static async Task<MediaItem> SeedItemAsync(
        OpenListDbContext db, long libraryId, string title, int? year = null)
    {
        var item = new MediaItem
        {
            LibraryId = libraryId,
            Type = MediaLibraryType.Movie,
            Title = title,
            Year = year,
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
            Libs = new MediaLibraryService(Db);
            Catalog = new MediaCatalogService(Db, Libs);
        }

        public OpenListDbContext Db { get; }
        public MediaLibraryService Libs { get; }
        public MediaCatalogService Catalog { get; }

        public void Dispose()
        {
            Db.Dispose();
            _conn.Dispose();
        }
    }
}
