using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Tests;

/// <summary>
/// 整理预览端点（<c>POST /api/media/manage/organize/libraries/{id}/preview</c>）与执行控制
/// （<c>POST /api/media/manage/organize/operations/{id}/{action}</c>）。
/// <para>
/// 前端重命名与回收站恢复都走「先预览、确认后再 apply」两步。这里钉住三步契约：
/// 预览只落 <c>preview</c> 记录且**不移动文件**、取消后文件原样不动且不能再执行、
/// 真实执行（apply / undo）才移动文件并同步更新 <c>MediaFile.Path</c>。
/// </para>
/// </summary>
[NotInParallel("WebIntegration")]
public class MediaOrganizePreviewApiTests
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

    private static async Task<JsonElement> GetApiAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync("/api/" + path);
        response.EnsureSuccessStatusCode();
        using var doc = await response.Content.ReadFromJsonAsync<JsonDocument>();
        return doc!.RootElement.Clone();
    }

    /// <summary>
    /// 预置一个库 + 一个条目 + 一个已落盘的文件。库路径固定 <c>/test/lib</c>，
    /// 文件在挂载根下的相对路径是 <c>lib/movie.mkv</c>。
    /// </summary>
    private static async Task<(long LibraryId, long ItemId, long FileId)> SeedLibraryAsync(
        TestWebAppFactory factory, string? trash = null)
    {
        var bytes = new byte[] { 1, 2, 3, 4, 5 };
        await factory.WriteFileAsync("lib/movie.mkv", bytes);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var now = DateTimeOffset.UtcNow;
        var lib = new MediaLibrary
        {
            Name = "整理测试库",
            Path = "/test/lib",
            Type = MediaLibraryType.Movie,
            AutoScan = false,
            TrashDirectory = trash,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.MediaLibraries.Add(lib);
        await db.SaveChangesAsync();

        var item = new MediaItem
        {
            LibraryId = lib.Id,
            Type = MediaLibraryType.Movie,
            Title = "电影",
            DirectoryPath = "/test/lib",
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.MediaItems.Add(item);
        await db.SaveChangesAsync();

        var file = new MediaFile
        {
            ItemId = item.Id,
            Path = "/test/lib/movie.mkv",
            Size = bytes.Length,
            CreatedAt = now,
        };
        db.MediaFiles.Add(file);
        await db.SaveChangesAsync();
        return (lib.Id, item.Id, file.Id);
    }

    private static Task<MediaOperation> OperationAsync(TestWebAppFactory factory, long id)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        return db.Set<MediaOperation>().AsNoTracking().FirstAsync(o => o.Id == id);
    }

    private static Task<string?> FilePathAsync(TestWebAppFactory factory, long fileId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        return db.MediaFiles.Where(f => f.Id == fileId).Select(f => f.Path).FirstOrDefaultAsync();
    }

    // ------------------------------------------------------------------
    // 重命名预览 → 应用 → 撤销
    // ------------------------------------------------------------------

    [Test]
    public async Task Rename_Preview_Creates_Draft_Without_Moving_File()
    {
        await using var factory = new TestWebAppFactory();
        await factory.SeedStorageAsync();
        var (libId, _, fileId) = await SeedLibraryAsync(factory);
        var admin = await LoginAdminAsync(factory);

        var resp = await PostApiAsync(admin, $"media/manage/organize/libraries/{libId}/preview",
            new { fileId, name = "新名字" });

        await Assert.That(resp.GetProperty("code").GetInt32()).IsEqualTo(200);
        var op = resp.GetProperty("data");
        await Assert.That(op.GetProperty("kind").GetString()).IsEqualTo("rename");
        await Assert.That(op.GetProperty("state").GetString()).IsEqualTo("preview");
        await Assert.That(op.GetProperty("source").GetString()).IsEqualTo("/test/lib/movie.mkv");
        await Assert.That(op.GetProperty("target").GetString()).IsEqualTo("/test/lib/新名字.mkv");
        await Assert.That(op.GetProperty("size").GetInt64()).IsEqualTo(5);

        // 预览只是草稿：源文件仍在，目标还不存在。
        await Assert.That(File.Exists(factory.ResolvePath("lib/movie.mkv"))).IsTrue();
        await Assert.That(File.Exists(factory.ResolvePath("lib/新名字.mkv"))).IsFalse();

        var saved = await OperationAsync(factory, op.GetProperty("id").GetInt64());
        await Assert.That(saved.State).IsEqualTo("preview");
    }

    [Test]
    public async Task Rename_Apply_Moves_File_And_Undo_Restores_It()
    {
        await using var factory = new TestWebAppFactory();
        await factory.SeedStorageAsync();
        var (libId, _, fileId) = await SeedLibraryAsync(factory);
        var admin = await LoginAdminAsync(factory);

        var preview = await PostApiAsync(admin, $"media/manage/organize/libraries/{libId}/preview",
            new { fileId, name = "新名字" });
        var opId = preview.GetProperty("data").GetProperty("id").GetInt64();

        var applied = await PostApiAsync(admin, $"media/manage/organize/operations/{opId}/apply", new { });

        await Assert.That(applied.GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That(File.Exists(factory.ResolvePath("lib/movie.mkv"))).IsFalse();
        await Assert.That(File.Exists(factory.ResolvePath("lib/新名字.mkv"))).IsTrue();
        await Assert.That(await FilePathAsync(factory, fileId)).IsEqualTo("/test/lib/新名字.mkv");
        await Assert.That((await OperationAsync(factory, opId)).State).IsEqualTo("completed");

        // 撤销后文件与数据库路径一起回到原处。
        var undone = await PostApiAsync(admin, $"media/manage/organize/operations/{opId}/undo", new { });

        await Assert.That(undone.GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That(File.Exists(factory.ResolvePath("lib/movie.mkv"))).IsTrue();
        await Assert.That(File.Exists(factory.ResolvePath("lib/新名字.mkv"))).IsFalse();
        await Assert.That(await FilePathAsync(factory, fileId)).IsEqualTo("/test/lib/movie.mkv");
    }

    [Test]
    public async Task Cancelled_Preview_Leaves_File_Untouched_And_Cannot_Be_Applied()
    {
        await using var factory = new TestWebAppFactory();
        await factory.SeedStorageAsync();
        var (libId, _, fileId) = await SeedLibraryAsync(factory);
        var admin = await LoginAdminAsync(factory);

        var preview = await PostApiAsync(admin, $"media/manage/organize/libraries/{libId}/preview",
            new { fileId, name = "取消的名字" });
        var opId = preview.GetProperty("data").GetProperty("id").GetInt64();

        var cancelled = await PostApiAsync(admin, $"media/manage/organize/operations/{opId}/cancel", new { });
        await Assert.That(cancelled.GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That((await OperationAsync(factory, opId)).State).IsEqualTo("cancelled");
        await Assert.That(File.Exists(factory.ResolvePath("lib/movie.mkv"))).IsTrue();
        await Assert.That(File.Exists(factory.ResolvePath("lib/取消的名字.mkv"))).IsFalse();

        // 已取消的预览不能再 apply（状态机拒绝，文件也不动）。
        var apply = await PostApiAsync(admin, $"media/manage/organize/operations/{opId}/apply", new { });
        await Assert.That(apply.GetProperty("code").GetInt32()).IsEqualTo(409);
        await Assert.That(File.Exists(factory.ResolvePath("lib/取消的名字.mkv"))).IsFalse();
    }

    // ------------------------------------------------------------------
    // 回收站恢复预览
    // ------------------------------------------------------------------

    [Test]
    public async Task Restore_Preview_Moves_File_Back_Into_Library_On_Apply()
    {
        await using var factory = new TestWebAppFactory();
        await factory.SeedStorageAsync();
        var (libId, _, _) = await SeedLibraryAsync(factory, trash: "/test/trash");
        // 回收站按原 VFS 路径镜像：/test/lib/ep.mkv 删除后落在 /test/trash/test/lib/ep.mkv。
        await factory.WriteFileAsync("trash/test/lib/ep.mkv", new byte[] { 9, 8, 7 });
        var admin = await LoginAdminAsync(factory);

        var preview = await PostApiAsync(admin, $"media/manage/organize/libraries/{libId}/preview",
            new { trashPath = "/test/trash/test/lib/ep.mkv" });

        await Assert.That(preview.GetProperty("code").GetInt32()).IsEqualTo(200);
        var op = preview.GetProperty("data");
        await Assert.That(op.GetProperty("kind").GetString()).IsEqualTo("restore");
        await Assert.That(op.GetProperty("source").GetString()).IsEqualTo("/test/trash/test/lib/ep.mkv");
        await Assert.That(op.GetProperty("target").GetString()).IsEqualTo("/test/lib/ep.mkv");
        // 预览阶段还没搬动：仍在回收站。
        await Assert.That(File.Exists(factory.ResolvePath("trash/test/lib/ep.mkv"))).IsTrue();
        await Assert.That(File.Exists(factory.ResolvePath("lib/ep.mkv"))).IsFalse();

        var applied = await PostApiAsync(admin, $"media/manage/organize/operations/{op.GetProperty("id").GetInt64()}/apply", new { });

        await Assert.That(applied.GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That(File.Exists(factory.ResolvePath("lib/ep.mkv"))).IsTrue();
        await Assert.That(File.Exists(factory.ResolvePath("trash/test/lib/ep.mkv"))).IsFalse();
    }

    // ------------------------------------------------------------------
    // 预览参数校验
    // ------------------------------------------------------------------

    [Test]
    public async Task Preview_Rejects_Invalid_Rename_And_Restore_Requests()
    {
        await using var factory = new TestWebAppFactory();
        await factory.SeedStorageAsync();
        var (libId, _, fileId) = await SeedLibraryAsync(factory, trash: "/test/trash");
        // 目标名已被占用：预览应报 409，而不是等 apply 才失败。
        await factory.WriteFileAsync("lib/taken.mkv", new byte[] { 1 });
        await factory.WriteFileAsync("trash/outside.mkv", new byte[] { 1 });
        var admin = await LoginAdminAsync(factory);

        var slashName = await PostApiAsync(admin, $"media/manage/organize/libraries/{libId}/preview",
            new { fileId, name = "bad/name" });
        var missingFile = await PostApiAsync(admin, $"media/manage/organize/libraries/{libId}/preview",
            new { fileId = 999999L, name = "新名字" });
        var occupied = await PostApiAsync(admin, $"media/manage/organize/libraries/{libId}/preview",
            new { fileId, name = "taken" });
        var outsideTrash = await PostApiAsync(admin, $"media/manage/organize/libraries/{libId}/preview",
            new { trashPath = "/test/other/x.mkv" });
        var outsideLibrary = await PostApiAsync(admin, $"media/manage/organize/libraries/{libId}/preview",
            new { trashPath = "/test/trash/outside.mkv" });

        await Assert.That(slashName.GetProperty("code").GetInt32()).IsEqualTo(400);
        await Assert.That(missingFile.GetProperty("code").GetInt32()).IsEqualTo(400);
        await Assert.That(occupied.GetProperty("code").GetInt32()).IsEqualTo(409);
        await Assert.That(outsideTrash.GetProperty("code").GetInt32()).IsEqualTo(400);
        // 回收站文件恢复后不能落到库目录之外（否则就是任意路径移动）。
        await Assert.That(outsideLibrary.GetProperty("code").GetInt32()).IsEqualTo(400);
        await Assert.That(File.Exists(factory.ResolvePath("lib/movie.mkv"))).IsTrue();
    }
}
