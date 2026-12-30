using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Tests;

/// <summary>
/// 批量操作端点（<c>POST /api/media/manage/tagging/items/tags/batch</c> 与
/// <c>POST /api/media/manage/review/items/correct/batch</c>）。
/// <para>
/// 这两个端点在服务层之上只做两件事：**校验批量参数**与**逐条委托服务**。
/// 所以这里盯的是批处理本身的口径 —— 部分失败原样返回原因、非法参数直接拒绝、
/// 未登录不能调用、去重后返回实际更新条数 —— 而不是重复服务层单测已覆盖的业务规则。
/// </para>
/// </summary>
[NotInParallel("WebIntegration")]
public class MediaBatchOperationsApiTests
{
    private static async Task<HttpClient> LoginAdminAsync(TestWebAppFactory factory)
    {
        var client = factory.CreateClient();
        var resp = await client.PostAsync("/api/auth/login",
            JsonContent.Create(new { username = "admin", password = "admin" }));
        var json = await resp.Content.ReadFromJsonAsync<JsonDocument>();
        var token = json!.RootElement.GetProperty("data").GetProperty("token").GetString()!;
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return client;
    }

    /** POST 到 <c>/api/{path}</c>，始终返回 200 信封（业务错误看 <c>code</c>）。 */
    private static async Task<JsonElement> PostApiAsync(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync("/api/" + path, body);
        response.EnsureSuccessStatusCode();
        using var doc = await response.Content.ReadFromJsonAsync<JsonDocument>();
        return doc!.RootElement.Clone();
    }

    private static async Task<(long LibraryId, long ItemA, long ItemB)> SeedItemsAsync(TestWebAppFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var now = DateTimeOffset.UtcNow;
        var lib = new MediaLibrary
        {
            Name = "测试库",
            Path = "/test/lib",
            Type = MediaLibraryType.Movie,
            AutoScan = false,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.MediaLibraries.Add(lib);
        await db.SaveChangesAsync();

        var a = new MediaItem
        {
            LibraryId = lib.Id,
            Type = MediaLibraryType.Movie,
            Title = "甲",
            DirectoryPath = "/test/lib/a",
            CreatedAt = now,
            UpdatedAt = now,
        };
        var b = new MediaItem
        {
            LibraryId = lib.Id,
            Type = MediaLibraryType.Movie,
            Title = "乙",
            DirectoryPath = "/test/lib/b",
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.MediaItems.AddRange(a, b);
        await db.SaveChangesAsync();
        return (lib.Id, a.Id, b.Id);
    }

    private static async Task<string[]> TagNamesAsync(TestWebAppFactory factory, long itemId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var tagIds = await db.MediaItemTags.Where(r => r.ItemId == itemId).Select(r => r.TagId).ToListAsync();
        return await db.MediaTags.Where(t => tagIds.Contains(t.Id)).Select(t => t.Name).ToArrayAsync();
    }

    private static async Task<string?> TitleAsync(TestWebAppFactory factory, long itemId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        return await db.MediaItems.Where(i => i.Id == itemId).Select(i => i.Title).FirstOrDefaultAsync();
    }

    // ------------------------------------------------------------------
    // 批量标签
    // ------------------------------------------------------------------

    [Test]
    public async Task Batch_Tags_Adds_And_Removes_Across_Items()
    {
        await using var factory = new TestWebAppFactory();
        var (_, a, b) = await SeedItemsAsync(factory);
        var admin = await LoginAdminAsync(factory);
        // 甲原有两个标签，乙只有一个：批量后「动作」从两条上移除，新增项同时挂到两条上。
        await PostApiAsync(admin, $"media/manage/tagging/items/{a}/tags", new { tags = new[] { "动作", "4K" } });
        await PostApiAsync(admin, $"media/manage/tagging/items/{b}/tags", new { tags = new[] { "动作" } });

        var resp = await PostApiAsync(admin, "media/manage/tagging/items/tags/batch", new
        {
            item_ids = new[] { a, b },
            add = new[] { " 收藏 ", "4K" },
            remove = new[] { "动作" },
        });

        await Assert.That(resp.GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That(resp.GetProperty("data").GetProperty("updated").GetInt32()).IsEqualTo(2);

        var tagsA = await TagNamesAsync(factory, a);
        var tagsB = await TagNamesAsync(factory, b);
        await Assert.That(tagsA.OrderBy(n => n).ToArray()).IsEquivalentTo(new[] { "4K", "收藏" });
        await Assert.That(tagsB.OrderBy(n => n).ToArray()).IsEquivalentTo(new[] { "4K", "收藏" });
    }

    [Test]
    public async Task Batch_Tags_Remove_Is_Case_Insensitive_And_Dedupes_Ids()
    {
        await using var factory = new TestWebAppFactory();
        var (_, a, _) = await SeedItemsAsync(factory);
        var admin = await LoginAdminAsync(factory);
        await PostApiAsync(admin, $"media/manage/tagging/items/{a}/tags", new { tags = new[] { "Sci-Fi", "保留" } });

        // 同一个 id 重复传入只处理一次；移除忽略大小写并去掉首尾空白。
        var resp = await PostApiAsync(admin, "media/manage/tagging/items/tags/batch", new
        {
            item_ids = new[] { a, a, a },
            add = Array.Empty<string>(),
            remove = new[] { "  sci-fi " },
        });

        await Assert.That(resp.GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That(resp.GetProperty("data").GetProperty("updated").GetInt32()).IsEqualTo(1);
        var names = await TagNamesAsync(factory, a);
        await Assert.That(names.Single()).IsEqualTo("保留");
    }

    [Test]
    public async Task Batch_Tags_Validates_Batch_Shape_And_Propagates_Item_Error()
    {
        await using var factory = new TestWebAppFactory();
        var (_, a, _) = await SeedItemsAsync(factory);
        var admin = await LoginAdminAsync(factory);

        var noIds = await PostApiAsync(admin, "media/manage/tagging/items/tags/batch", new
        {
            item_ids = Array.Empty<long>(),
            add = new[] { "收藏" },
        });
        var noChanges = await PostApiAsync(admin, "media/manage/tagging/items/tags/batch", new
        {
            item_ids = new[] { a },
            add = Array.Empty<string>(),
            remove = new[] { "  " },
        });
        var tooMany = await PostApiAsync(admin, "media/manage/tagging/items/tags/batch", new
        {
            item_ids = Enumerable.Range(1, 501).Select(i => (long)i).ToArray(),
            add = new[] { "收藏" },
        });
        var missing = await PostApiAsync(admin, "media/manage/tagging/items/tags/batch", new
        {
            item_ids = new[] { a, 999999L },
            add = new[] { "收藏" },
        });

        await Assert.That(noIds.GetProperty("code").GetInt32()).IsEqualTo(400);
        await Assert.That(noChanges.GetProperty("code").GetInt32()).IsEqualTo(400);
        await Assert.That(tooMany.GetProperty("code").GetInt32()).IsEqualTo(400);
        // 单条失败不吞成 200：原样带回 404 与原因。
        await Assert.That(missing.GetProperty("code").GetInt32()).IsEqualTo(404);
    }

    [Test]
    public async Task Batch_Tags_Rejects_Anonymous()
    {
        await using var factory = new TestWebAppFactory();
        var (_, a, _) = await SeedItemsAsync(factory);
        var client = factory.CreateClient();

        var resp = await client.PostAsJsonAsync("/api/media/manage/tagging/items/tags/batch", new
        {
            item_ids = new[] { a },
            add = new[] { "收藏" },
        });

        await Assert.That(resp.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    // ------------------------------------------------------------------
    // 批量修正
    // ------------------------------------------------------------------

    [Test]
    public async Task Batch_Correct_Applies_Patch_To_All_Selected_Items()
    {
        await using var factory = new TestWebAppFactory();
        var (_, a, b) = await SeedItemsAsync(factory);
        var admin = await LoginAdminAsync(factory);

        var resp = await PostApiAsync(admin, "media/manage/review/items/correct/batch", new
        {
            item_ids = new[] { a, b },
            patch = new { title = " 新标题 ", year = 2024, rating = 8.5, overview = " 新简介 " },
        });

        await Assert.That(resp.GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That(resp.GetProperty("data").GetProperty("updated").GetInt32()).IsEqualTo(2);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var saved = await db.MediaItems.Where(i => i.Id == a || i.Id == b).ToListAsync();
        await Assert.That(saved.Count).IsEqualTo(2);
        foreach (var item in saved)
        {
            await Assert.That(item.Title).IsEqualTo("新标题");
            await Assert.That(item.Year).IsEqualTo(2024);
            await Assert.That(item.Rating).IsEqualTo(8.5);
            await Assert.That(item.Overview).IsEqualTo("新简介");
            await Assert.That(item.MatchConfidence).IsEqualTo(1d);
            var owners = MediaFieldOwners.Parse(item.FieldOwnersJson);
            await Assert.That(owners.GetValueOrDefault("title")).IsEqualTo(MediaFieldOwners.Manual);
            await Assert.That(owners.GetValueOrDefault("year")).IsEqualTo(MediaFieldOwners.Manual);
            await Assert.That(owners.GetValueOrDefault("rating")).IsEqualTo(MediaFieldOwners.Manual);
            await Assert.That(owners.GetValueOrDefault("overview")).IsEqualTo(MediaFieldOwners.Manual);
        }
    }

    [Test]
    public async Task Batch_Correct_Validates_Batch_Shape()
    {
        await using var factory = new TestWebAppFactory();
        var (_, a, _) = await SeedItemsAsync(factory);
        var admin = await LoginAdminAsync(factory);

        var noIds = await PostApiAsync(admin, "media/manage/review/items/correct/batch", new
        {
            item_ids = Array.Empty<long>(),
            patch = new { title = "新标题" },
        });
        var noFields = await PostApiAsync(admin, "media/manage/review/items/correct/batch", new
        {
            item_ids = new[] { a },
            patch = new { },
        });
        var tooMany = await PostApiAsync(admin, "media/manage/review/items/correct/batch", new
        {
            item_ids = Enumerable.Range(1, 201).Select(i => (long)i).ToArray(),
            patch = new { title = "新标题" },
        });

        await Assert.That(noIds.GetProperty("code").GetInt32()).IsEqualTo(400);
        await Assert.That(noFields.GetProperty("code").GetInt32()).IsEqualTo(400);
        await Assert.That(tooMany.GetProperty("code").GetInt32()).IsEqualTo(400);
        // 校验失败不应改动任何条目。
        await Assert.That(await TitleAsync(factory, a)).IsEqualTo("甲");
    }

    [Test]
    public async Task Batch_Correct_Propagates_Service_Validation_Failure()
    {
        await using var factory = new TestWebAppFactory();
        var (_, a, b) = await SeedItemsAsync(factory);
        var admin = await LoginAdminAsync(factory);

        var badYear = await PostApiAsync(admin, "media/manage/review/items/correct/batch", new
        {
            item_ids = new[] { a },
            patch = new { title = "不该落库", year = 1200 },
        });
        var badRating = await PostApiAsync(admin, "media/manage/review/items/correct/batch", new
        {
            item_ids = new[] { b },
            patch = new { rating = 11 },
        });

        await Assert.That(badYear.GetProperty("code").GetInt32()).IsEqualTo(400);
        await Assert.That(badRating.GetProperty("code").GetInt32()).IsEqualTo(400);
        await Assert.That(await TitleAsync(factory, a)).IsEqualTo("甲");
        // 服务层先写字段再返回校验失败时，保存发生在端点单条调用内：失败条目保持不变。
        await Assert.That(await TitleAsync(factory, b)).IsEqualTo("乙");
    }

    [Test]
    public async Task Batch_Correct_Rejects_Anonymous()
    {
        await using var factory = new TestWebAppFactory();
        var (_, a, _) = await SeedItemsAsync(factory);
        var client = factory.CreateClient();

        var resp = await client.PostAsJsonAsync("/api/media/manage/review/items/correct/batch", new
        {
            item_ids = new[] { a },
            patch = new { title = "新标题" },
        });

        await Assert.That(resp.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }
}
