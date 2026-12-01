using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Configuration;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Tests;

/// <summary>
/// 人物合并 / 别名（<see cref="MediaPersonService"/>）的服务层用例。
/// <para>
/// 只覆盖容易写错的规则：关联迁移去重、来源名字并入别名、来源行打上合并标记、
/// 旧 id 沿合并链解析、关注迁移；外部服务不参与，因此只需要一个内存 SQLite。
/// </para>
/// </summary>
public class MediaPersonMergeTests
{
    private static readonly User Admin = new() { Id = 1, Username = "admin" };
    private static readonly User Guest = new() { Id = 0 };
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Merge_Moves_Links_And_Dedupes_Same_Role()
    {
        using var h = new Harness();
        var (target, source) = await SeedTwoPersonsAsync(h.Db);
        var lib = await SeedLibraryAsync(h.Db);
        var itemA = await SeedItemAsync(h.Db, lib.Id, "甲");
        var itemB = await SeedItemAsync(h.Db, lib.Id, "乙");

        // 两个人物都挂了「甲/actor」：合并后必须只剩一条关联，避免撞唯一索引。
        h.Db.MediaItemPersons.Add(new MediaItemPerson { ItemId = itemA.Id, PersonId = target.Id, Role = "actor", Order = 0 });
        h.Db.MediaItemPersons.Add(new MediaItemPerson { ItemId = itemA.Id, PersonId = source.Id, Role = "actor", Order = 1 });
        h.Db.MediaItemPersons.Add(new MediaItemPerson { ItemId = itemB.Id, PersonId = source.Id, Role = "director", Order = 0 });
        await h.Db.SaveChangesAsync();

        var resp = await h.Service.MergeAsync(target.Id, source.Id, Admin);

        await Assert.That(resp.Code).IsEqualTo(200);
        var links = await h.Db.MediaItemPersons.Where(r => r.PersonId == target.Id).ToListAsync();
        await Assert.That(links.Count).IsEqualTo(2);
        await Assert.That(links.Select(r => (r.ItemId, r.Role)).Distinct().Count()).IsEqualTo(2);
        await Assert.That(await h.Db.MediaItemPersons.CountAsync(r => r.PersonId == source.Id)).IsEqualTo(0);
    }

    [Test]
    public async Task Merge_Appends_Source_Name_And_Aliases_To_Target()
    {
        using var h = new Harness();
        var (target, source) = await SeedTwoPersonsAsync(h.Db);
        source.SetAliases(["旧名", "英文名"]);
        target.SetAliases(["已有的别名"]);
        await h.Db.SaveChangesAsync();

        var resp = await h.Service.MergeAsync(target.Id, source.Id, Admin);

        await Assert.That(resp.Code).IsEqualTo(200);
        var merged = await h.Db.MediaPersons.FirstAsync(p => p.Id == target.Id);
        var aliases = MediaAliases.Parse(merged.AliasesJson);
        await Assert.That(aliases).Contains("已有的别名");
        await Assert.That(aliases).Contains("旧名");
        await Assert.That(aliases).Contains("英文名");
        // 来源的姓名本身也是别名（否则旧页面上的名字就再也搜不到了）。
        await Assert.That(aliases).Contains(source.Name);
    }

    [Test]
    public async Task Merge_Marks_Source_And_Old_Id_Resolves_To_Target()
    {
        using var h = new Harness();
        var (target, source) = await SeedTwoPersonsAsync(h.Db);

        await h.Service.MergeAsync(target.Id, source.Id, Admin);

        var sourceRow = await h.Db.MediaPersons.FirstAsync(p => p.Id == source.Id);
        await Assert.That(sourceRow.MergedIntoId).IsEqualTo(target.Id);

        var resolved = await MediaPersonService.ResolveAsync(h.Db, source.Id, CancellationToken.None);
        await Assert.That(resolved).IsNotNull();
        await Assert.That(resolved!.Id).IsEqualTo(target.Id);
    }

    [Test]
    public async Task Merge_Adopts_Missing_TmdbId_And_Profile()
    {
        using var h = new Harness();
        var (target, source) = await SeedTwoPersonsAsync(h.Db);
        source.TmdbId = "12345";
        source.ProfilePath = "/data/avatar.jpg";
        await h.Db.SaveChangesAsync();

        await h.Service.MergeAsync(target.Id, source.Id, Admin);

        var merged = await h.Db.MediaPersons.FirstAsync(p => p.Id == target.Id);
        await Assert.That(merged.TmdbId).IsEqualTo("12345");
        await Assert.That(merged.ProfilePath).IsEqualTo("/data/avatar.jpg");
    }

    [Test]
    public async Task Merge_Rejects_Guest_Self_And_Already_Merged()
    {
        using var h = new Harness();
        var (target, source) = await SeedTwoPersonsAsync(h.Db);

        var guest = await h.Service.MergeAsync(target.Id, source.Id, Guest);
        var self = await h.Service.MergeAsync(target.Id, target.Id, Admin);
        await h.Service.MergeAsync(target.Id, source.Id, Admin);
        var twice = await h.Service.MergeAsync(target.Id, source.Id, Admin);

        await Assert.That(guest.Code).IsEqualTo(403);
        await Assert.That(self.Code).IsEqualTo(400);
        await Assert.That(twice.Code).IsEqualTo(400);
    }

    [Test]
    public async Task SetAliases_Dedupes_And_Excludes_Own_Name()
    {
        using var h = new Harness();
        var person = await SeedPersonAsync(h.Db, "本名");

        var resp = await h.Service.SetAliasesAsync(person.Id, [" 别名 ", "别名", "本名", " "], Admin);

        await Assert.That(resp.Code).IsEqualTo(200);
        var aliases = MediaAliases.Parse(resp.Data!.AliasesJson);
        await Assert.That(aliases.Count).IsEqualTo(1);
        await Assert.That(aliases[0]).IsEqualTo("别名");
    }

    [Test]
    public async Task SetAliases_Rejects_Guest()
    {
        using var h = new Harness();
        var person = await SeedPersonAsync(h.Db, "本名");

        var resp = await h.Service.SetAliasesAsync(person.Id, ["别名"], Guest);

        await Assert.That(resp.Code).IsEqualTo(403);
        await Assert.That((await h.Db.MediaPersons.FirstAsync(p => p.Id == person.Id)).AliasesJson).IsNull();
    }

    // ------------------------------------------------------------------ 夹具

    private static async Task<(MediaPerson Target, MediaPerson Source)> SeedTwoPersonsAsync(OpenListDbContext db)
    {
        var target = await SeedPersonAsync(db, "目标人物");
        var source = await SeedPersonAsync(db, "来源人物");
        return (target, source);
    }

    private static async Task<MediaPerson> SeedPersonAsync(OpenListDbContext db, string name)
    {
        var person = new MediaPerson { Name = name, CreatedAt = Now, UpdatedAt = Now };
        db.MediaPersons.Add(person);
        await db.SaveChangesAsync();
        return person;
    }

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
            Service = new MediaPersonService(Db);
        }

        public OpenListDbContext Db { get; }
        public MediaPersonService Service { get; }

        public void Dispose()
        {
            Db.Dispose();
            _conn.Dispose();
        }
    }
}
