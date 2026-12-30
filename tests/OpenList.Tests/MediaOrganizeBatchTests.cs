using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Tests;

/// <summary>
/// 批量整理（0.9.0）：模板计划、分组确认、执行对账与撤销。
/// <para>
/// 重点钉住计划阶段的「零文件变更」、分组（视频 + 多语言字幕 + NFO）、冲突原因分类、
/// 确认时的整组复查与重复确认拒绝、撤销时的目标身份 / 原路径占用检查，
/// 以及重启对账只在能确认目标身份时补记路径、绝不自动重放移动。
/// </para>
/// </summary>
[NotInParallel("WebIntegration")]
public class MediaOrganizeBatchTests
{
    private const string LibraryRoot = "/test/lib";

    private static async Task<HttpClient> LoginAsync(TestWebAppFactory factory, string username = "admin", string password = "admin")
    {
        var client = factory.CreateClient();
        var resp = await client.PostAsync("/api/auth/login", JsonContent.Create(new { username, password }));
        var json = await resp.Content.ReadFromJsonAsync<JsonDocument>();
        var token = json!.RootElement.GetProperty("data").GetProperty("token").GetString()!;
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return client;
    }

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

    private static async Task<long> SeedLibraryAsync(
        TestWebAppFactory factory,
        string path = LibraryRoot,
        MediaLibraryType type = MediaLibraryType.Movie,
        string? trash = null)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var now = DateTimeOffset.UtcNow;
        var lib = new MediaLibrary
        {
            Name = "整理测试库",
            Path = path,
            Type = type,
            AutoScan = false,
            TrashDirectory = trash,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.MediaLibraries.Add(lib);
        await db.SaveChangesAsync();
        return lib.Id;
    }

    /// <summary>种一个条目与一个已落盘的媒体文件；<paramref name="diskBytes"/> 为 null 时只写数据库行。</summary>
    private static async Task<(long ItemId, long FileId)> SeedVideoAsync(
        TestWebAppFactory factory,
        long libraryId,
        string title,
        int? year,
        string relativePath,
        byte[]? diskBytes,
        MediaLibraryType type = MediaLibraryType.Movie)
    {
        if (diskBytes is not null) await factory.WriteFileAsync(relativePath, diskBytes);
        var vfsPath = "/test/" + relativePath;
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var now = DateTimeOffset.UtcNow;
        var directory = vfsPath[..vfsPath.LastIndexOf('/')];
        var item = new MediaItem
        {
            LibraryId = libraryId,
            Type = type,
            Title = title,
            Year = year,
            DirectoryPath = directory,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.MediaItems.Add(item);
        await db.SaveChangesAsync();
        var file = new MediaFile
        {
            ItemId = item.Id,
            Path = vfsPath,
            Size = diskBytes?.Length ?? 100,
            CreatedAt = now,
        };
        db.MediaFiles.Add(file);
        await db.SaveChangesAsync();
        return (item.Id, file.Id);
    }

    private static async Task<JsonElement> PlanAsync(HttpClient admin, long libraryId, object body)
        => await PostApiAsync(admin, $"media/manage/organize/libraries/{libraryId}/plan", body);

    private static async Task<string?> FilePathAsync(TestWebAppFactory factory, long fileId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        return await db.MediaFiles.AsNoTracking().Where(f => f.Id == fileId).Select(f => f.Path).FirstOrDefaultAsync();
    }

    private static async Task<MediaOrganizeBatch> BatchAsync(TestWebAppFactory factory, long id)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        return await db.Set<MediaOrganizeBatch>().AsNoTracking().FirstAsync(b => b.Id == id);
    }

    private static JsonElement GroupByReason(JsonElement batch, string reason)
        => batch.GetProperty("groups").EnumerateArray()
            .First(g => g.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String && r.GetString() == reason);

    // ==================================================================
    // 主流程：计划只落库 → 确认整组移动（视频 + 字幕 + NFO）→ 撤销
    // ==================================================================

    [Test]
    public async Task PreviewAndUndoRejectOldRootVersionUnboundPlanAndSameConfigurationRemount()
    {
        await using var factory = new TestWebAppFactory();
        await factory.SeedStorageAsync();
        var id = await SeedLibraryAsync(factory);
        var (_, fileId) = await SeedVideoAsync(factory, id, "Sample", 2024, "lib/raw/Sample.1080p.mkv", [9, 8, 7]);
        using var admin = await LoginAsync(factory);
        async Task<JsonElement> Plan()
        {
            var response = await PlanAsync(admin, id, new { preset = "movie" });
            await Assert.That(response.GetProperty("code").GetInt32()).IsEqualTo(200);
            var data = response.GetProperty("data");
            await Assert.That(data.TryGetProperty("rootBindingJson", out _)).IsFalse();
            return data;
        }
        async Task<JsonElement> Confirm(JsonElement preview)
            => await PostApiAsync(admin, $"media/manage/organize/batches/{preview.GetProperty("id").GetInt64()}/confirm",
                new { revision = preview.GetProperty("revision").GetInt32(),
                    groupIds = new[] { preview.GetProperty("groups")[0].GetProperty("id").GetInt64() } });
        async Task VerifyReview(JsonElement preview, bool required)
        {
            var bid = preview.GetProperty("id").GetInt64();
            var detail = await GetApiAsync(admin, $"media/manage/organize/batches/{bid}");
            await Assert.That(detail.GetProperty("code").GetInt32()).IsEqualTo(200);
            await Assert.That(detail.GetProperty("data").GetProperty("reviewRequired").GetBoolean()).IsEqualTo(required);
            var list = await GetApiAsync(admin, $"media/manage/organize/libraries/{id}/batches");
            var row = list.GetProperty("data").EnumerateArray().Single(x => x.GetProperty("id").GetInt64() == bid);
            await Assert.That(row.GetProperty("reviewRequired").GetBoolean()).IsEqualTo(required);
            await Assert.That(row.TryGetProperty("rootBindingJson", out _)).IsFalse();
        }
        var originalPath = factory.ResolvePath("lib/raw/Sample.1080p.mkv");
        var stale = await Plan();
        await VerifyReview(stale, false);
        await Assert.That((await BatchAsync(factory, stale.GetProperty("id").GetInt64())).RootBindingJson).IsNotNull();
        var change = await PostApiAsync(admin, $"media/manage/library/libraries/{id}/update", new { include_regexes = ".*" });
        await Assert.That(change.GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That((await Confirm(stale)).GetProperty("code").GetInt32()).IsEqualTo(409);
        await VerifyReview(stale, true);
        await Assert.That(await File.ReadAllBytesAsync(originalPath)).IsEquivalentTo(new byte[] { 9, 8, 7 });

        var old = await Plan();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var batch = await db.Set<MediaOrganizeBatch>().SingleAsync(b => b.Id == old.GetProperty("id").GetInt64());
            batch.RootBindingJson = null; // simulate a retained pre-migration preview
            await db.SaveChangesAsync();
        }
        await Assert.That((await Confirm(old)).GetProperty("code").GetInt32()).IsEqualTo(409);
        await VerifyReview(old, true);
        await Assert.That((await BatchAsync(factory, old.GetProperty("id").GetInt64())).RootBindingJson).IsNull();

        var remount = await Plan();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var mount = scope.ServiceProvider.GetRequiredService<OpenList.Infrastructure.Services.MountService>();
            var storage = await db.Storages.AsNoTracking().SingleAsync();
            await mount.UnloadAsync(storage.MountPath);
            await mount.LoadAsync(storage);
        }
        await Assert.That((await Confirm(remount)).GetProperty("code").GetInt32()).IsEqualTo(409);
        await VerifyReview(remount, true);
        await Assert.That(await File.ReadAllBytesAsync(originalPath)).IsEquivalentTo(new byte[] { 9, 8, 7 });

        var fresh = await Plan();
        await VerifyReview(fresh, false);
        var applied = await Confirm(fresh);
        await Assert.That(applied.GetProperty("code").GetInt32()).IsEqualTo(200);
        var completed = applied.GetProperty("data");
        await Assert.That(completed.GetProperty("state").GetString()).IsEqualTo("completed");
        var target = completed.GetProperty("groups")[0].GetProperty("items")[0].GetProperty("target").GetString()!;
        var targetDisk = factory.ResolvePath(target["/test/".Length..]);
        await Assert.That(await File.ReadAllBytesAsync(targetDisk)).IsEquivalentTo(new byte[] { 9, 8, 7 });
        await Assert.That(File.Exists(originalPath)).IsFalse();

        var another = await PostApiAsync(admin, $"media/manage/library/libraries/{id}/update", new { include_regexes = ".*mkv$" });
        await Assert.That(another.GetProperty("code").GetInt32()).IsEqualTo(200);
        var undo = await PostApiAsync(admin, $"media/manage/organize/batches/{fresh.GetProperty("id").GetInt64()}/undo",
            new { revision = completed.GetProperty("revision").GetInt32() });
        await Assert.That(undo.GetProperty("code").GetInt32()).IsEqualTo(409);
        await VerifyReview(fresh, true);
        await Assert.That(await FilePathAsync(factory, fileId)).IsEqualTo(target);
        await Assert.That(await File.ReadAllBytesAsync(targetDisk)).IsEquivalentTo(new byte[] { 9, 8, 7 });
    }

    [Test]
    public async Task Movie_Plan_Then_Confirm_Moves_Video_Subtitles_And_Nfo_And_Undo_Restores()
    {
        await using var factory = new TestWebAppFactory();
        await factory.SeedStorageAsync();
        var libId = await SeedLibraryAsync(factory);
        var (itemId, fileId) = await SeedVideoAsync(factory, libId, "片名", 2024, "lib/raw/A.1080p.mkv",
            [1, 2, 3, 4, 5, 6, 7, 8, 9, 10]);
        await factory.WriteFileAsync("lib/raw/A.1080p.zh.srt", new byte[] { 1, 1, 1 });
        await factory.WriteFileAsync("lib/raw/A.1080p.en.srt", new byte[] { 2, 2, 2 });
        await factory.WriteFileAsync("lib/raw/A.1080p.nfo", new byte[] { 3, 3, 3, 3 });

        // 保存播放进度与收藏：整理后文件 ID 不变，个人状态应继续挂在同一文件上。
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            db.UserMediaStates.Add(new UserMediaState { UserId = 1, ItemId = itemId, Favorite = true });
            db.UserMediaFileStates.Add(new UserMediaFileState
            {
                UserId = 1,
                ItemId = itemId,
                FileId = fileId,
                PositionSeconds = 42,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var admin = await LoginAsync(factory);
        var planned = await PlanAsync(admin, libId, new { preset = "movie" });
        await Assert.That(planned.GetProperty("code").GetInt32()).IsEqualTo(200);
        var batch = planned.GetProperty("data");
        var batchId = batch.GetProperty("id").GetInt64();
        var revision = batch.GetProperty("revision").GetInt32();
        await Assert.That(batch.GetProperty("state").GetString()).IsEqualTo("preview");
        await Assert.That(batch.GetProperty("readyGroups").GetInt32()).IsEqualTo(1);
        await Assert.That(batch.GetProperty("conflictGroups").GetInt32()).IsEqualTo(0);

        var groups = batch.GetProperty("groups").EnumerateArray().ToList();
        await Assert.That(groups.Count).IsEqualTo(1);
        var group = groups[0];
        var items = group.GetProperty("items").EnumerateArray().ToList();
        await Assert.That(items.Count).IsEqualTo(4);
        var videoItem = items.First(i => i.GetProperty("role").GetString() == "video");
        await Assert.That(videoItem.GetProperty("target").GetString())
            .IsEqualTo("/test/lib/片名 (2024)/片名 (2024) - 1080p.mkv");
        var subtitles = items.Where(i => i.GetProperty("role").GetString() == "subtitle")
            .Select(i => i.GetProperty("target").GetString()).OrderBy(x => x).ToList();
        await Assert.That(subtitles).IsEquivalentTo(new[]
        {
            "/test/lib/片名 (2024)/片名 (2024) - 1080p.en.srt",
            "/test/lib/片名 (2024)/片名 (2024) - 1080p.zh.srt",
        });
        var nfo = items.Single(i => i.GetProperty("role").GetString() == "nfo");
        await Assert.That(nfo.GetProperty("target").GetString())
            .IsEqualTo("/test/lib/片名 (2024)/片名 (2024) - 1080p.nfo");
        await Assert.That(items.All(i => i.GetProperty("storage").GetString() == "/test")).IsTrue();

        // 预览只保存计划：目录不存在、源文件原样不动。
        await Assert.That(File.Exists(factory.ResolvePath("lib/raw/A.1080p.mkv"))).IsTrue();
        await Assert.That(Directory.Exists(factory.ResolvePath("lib/片名 (2024)"))).IsFalse();

        var confirmed = await PostApiAsync(admin, $"media/manage/organize/batches/{batchId}/confirm",
            new { revision, groupIds = new[] { group.GetProperty("id").GetInt64() } });
        await Assert.That(confirmed.GetProperty("code").GetInt32()).IsEqualTo(200);
        var done = confirmed.GetProperty("data");
        await Assert.That(done.GetProperty("state").GetString()).IsEqualTo("completed");
        await Assert.That(done.GetProperty("groups")[0].GetProperty("state").GetString()).IsEqualTo("completed");

        await Assert.That(File.Exists(factory.ResolvePath("lib/raw/A.1080p.mkv"))).IsFalse();
        await Assert.That(File.Exists(factory.ResolvePath("lib/raw/A.1080p.zh.srt"))).IsFalse();
        await Assert.That(File.Exists(factory.ResolvePath("lib/raw/A.1080p.en.srt"))).IsFalse();
        await Assert.That(File.Exists(factory.ResolvePath("lib/raw/A.1080p.nfo"))).IsFalse();
        await Assert.That(File.Exists(factory.ResolvePath("lib/片名 (2024)/片名 (2024) - 1080p.mkv"))).IsTrue();
        await Assert.That(File.Exists(factory.ResolvePath("lib/片名 (2024)/片名 (2024) - 1080p.zh.srt"))).IsTrue();
        await Assert.That(File.Exists(factory.ResolvePath("lib/片名 (2024)/片名 (2024) - 1080p.en.srt"))).IsTrue();
        await Assert.That(File.Exists(factory.ResolvePath("lib/片名 (2024)/片名 (2024) - 1080p.nfo"))).IsTrue();
        await Assert.That(await FilePathAsync(factory, fileId))
            .IsEqualTo("/test/lib/片名 (2024)/片名 (2024) - 1080p.mkv");

        var afterConfirmRevision = done.GetProperty("revision").GetInt32();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var states = await db.UserMediaFileStates.AsNoTracking().Where(s => s.FileId == fileId).ToListAsync();
            await Assert.That(states.Count).IsEqualTo(1);
            await Assert.That(states[0].PositionSeconds).IsEqualTo(42);
            await Assert.That(await db.MediaFiles.Where(f => f.Id == fileId).Select(f => f.Id).FirstAsync()).IsEqualTo(fileId);
            await Assert.That(await db.UserMediaStates.AsNoTracking().AnyAsync(s => s.ItemId == itemId && s.Favorite)).IsTrue();
        }

        // 重复确认：同一修订号与最新修订号都必须被拒绝，且不产生额外移动。
        var replayOld = await PostApiAsync(admin, $"media/manage/organize/batches/{batchId}/confirm",
            new { revision, groupIds = new[] { group.GetProperty("id").GetInt64() } });
        await Assert.That(replayOld.GetProperty("code").GetInt32()).IsEqualTo(409);
        var replayNew = await PostApiAsync(admin, $"media/manage/organize/batches/{batchId}/confirm",
            new { revision = afterConfirmRevision, groupIds = new[] { group.GetProperty("id").GetInt64() } });
        await Assert.That(replayNew.GetProperty("code").GetInt32()).IsEqualTo(409);
        await Assert.That(File.Exists(factory.ResolvePath("lib/片名 (2024)/片名 (2024) - 1080p.mkv"))).IsTrue();

        // 撤销：逆序移回原路径并恢复媒体文件路径，文件 ID 与个人状态保持。
        var undone = await PostApiAsync(admin, $"media/manage/organize/batches/{batchId}/undo",
            new { revision = afterConfirmRevision });
        await Assert.That(undone.GetProperty("code").GetInt32()).IsEqualTo(200);
        var undoneData = undone.GetProperty("data");
        await Assert.That(undoneData.GetProperty("state").GetString()).IsEqualTo("undone");
        await Assert.That(File.Exists(factory.ResolvePath("lib/raw/A.1080p.mkv"))).IsTrue();
        await Assert.That(File.Exists(factory.ResolvePath("lib/raw/A.1080p.zh.srt"))).IsTrue();
        await Assert.That(File.Exists(factory.ResolvePath("lib/片名 (2024)/片名 (2024) - 1080p.mkv"))).IsFalse();
        await Assert.That(await FilePathAsync(factory, fileId)).IsEqualTo("/test/lib/raw/A.1080p.mkv");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.UserMediaFileStates.AsNoTracking().AnyAsync(s => s.FileId == fileId && s.PositionSeconds == 42)).IsTrue();
        }
    }

    [Test]
    public async Task Series_Preset_Uses_Season_Episode_And_Version()
    {
        await using var factory = new TestWebAppFactory();
        await factory.SeedStorageAsync();
        var libId = await SeedLibraryAsync(factory, type: MediaLibraryType.TvShow);
        await SeedVideoAsync(factory, libId, "剧名", 2021, "lib/tv/Show.S02E03.720p.mkv",
            [1, 2, 3], MediaLibraryType.TvShow);
        await factory.WriteFileAsync("lib/tv/Show.S02E03.720p.zh.srt", new byte[] { 9 });

        var admin = await LoginAsync(factory);
        var planned = await PlanAsync(admin, libId, new { preset = "series" });
        await Assert.That(planned.GetProperty("code").GetInt32()).IsEqualTo(200);
        var group = planned.GetProperty("data").GetProperty("groups")[0];
        await Assert.That(group.GetProperty("state").GetString()).IsEqualTo("ready");
        var videoTarget = group.GetProperty("items").EnumerateArray()
            .First(i => i.GetProperty("role").GetString() == "video").GetProperty("target").GetString();
        await Assert.That(videoTarget).IsEqualTo("/test/lib/剧名 (2021)/Season 02/剧名 - S02E03 - 720p.mkv");
        var subtitleTarget = group.GetProperty("items").EnumerateArray()
            .First(i => i.GetProperty("role").GetString() == "subtitle").GetProperty("target").GetString();
        await Assert.That(subtitleTarget).IsEqualTo("/test/lib/剧名 (2021)/Season 02/剧名 - S02E03 - 720p.zh.srt");
    }

    // ==================================================================
    // 模板白名单与权限
    // ==================================================================

    [Test]
    public async Task Plan_Rejects_Invalid_Templates_And_Non_Admin()
    {
        await using var factory = new TestWebAppFactory();
        await factory.SeedStorageAsync();
        var libId = await SeedLibraryAsync(factory);
        await SeedVideoAsync(factory, libId, "片名", 2024, "lib/raw/A.1080p.mkv", [1, 2]);
        // 单管理员产品里「非管理员」指未登录访客（User.Id == 0）；额外账号仍视为管理员。
        await factory.SeedUserAsync("bob", "bob");

        var admin = await LoginAsync(factory);
        var unknown = await PlanAsync(admin, libId, new { preset = "movie", pattern = "{title}/{bad}" });
        await Assert.That(unknown.GetProperty("code").GetInt32()).IsEqualTo(400);
        var absolute = await PlanAsync(admin, libId, new { preset = "movie", pattern = "/{title}" });
        await Assert.That(absolute.GetProperty("code").GetInt32()).IsEqualTo(400);
        var unbalanced = await PlanAsync(admin, libId, new { preset = "movie", pattern = "{title}[ - {version}" });
        await Assert.That(unbalanced.GetProperty("code").GetInt32()).IsEqualTo(400);
        var escape = await PlanAsync(admin, libId, new { preset = "movie", pattern = "../{title}" });
        await Assert.That(escape.GetProperty("code").GetInt32()).IsEqualTo(400);
        var unknownPreset = await PlanAsync(admin, libId, new { preset = "music" });
        await Assert.That(unknownPreset.GetProperty("code").GetInt32()).IsEqualTo(400);

        using (var scope = factory.Services.CreateScope())
        {
            var organize = scope.ServiceProvider.GetRequiredService<IMediaOrganizeService>();
            var guest = new OpenList.Core.Models.User { Id = 0, Username = "guest" };
            var deniedPlan = await organize.PlanAsync(libId, new OrganizePlanRequest { Preset = "movie" }, guest);
            await Assert.That(deniedPlan.Code).IsEqualTo(403);
            var deniedList = await organize.ListAsync(libId, guest);
            await Assert.That(deniedList.Code).IsEqualTo(403);
            var deniedGet = await organize.GetAsync(1, guest);
            await Assert.That(deniedGet.Code).IsEqualTo(403);
            var deniedConfirm = await organize.ConfirmAsync(1, new OrganizeConfirmRequest { Revision = 1, GroupIds = [1] }, guest);
            await Assert.That(deniedConfirm.Code).IsEqualTo(403);
            var deniedCancel = await organize.CancelAsync(1, new OrganizeRevisionRequest { Revision = 1 }, guest);
            await Assert.That(deniedCancel.Code).IsEqualTo(403);
            var deniedUndo = await organize.UndoAsync(1, new OrganizeRevisionRequest { Revision = 1 }, guest);
            await Assert.That(deniedUndo.Code).IsEqualTo(403);
        }
    }

    // ==================================================================
    // 冲突分类
    // ==================================================================

    [Test]
    public async Task Plan_Reports_Missing_Value_Duplicate_Target_Target_Exists_And_Missing_Source()
    {
        await using var factory = new TestWebAppFactory();
        await factory.SeedStorageAsync();
        var libId = await SeedLibraryAsync(factory);

        // 缺年份 → missing_value
        await SeedVideoAsync(factory, libId, "缺年份", null, "lib/raw/NoYear.1080p.mkv", [1]);
        // 同条目两个同版本文件 → 同一目标 → duplicate_target
        var (dupItemId, _) = await SeedVideoAsync(factory, libId, "同名", 2024, "lib/dup/A.1080p.mkv", [1, 2]);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            db.MediaFiles.Add(new MediaFile { ItemId = dupItemId, Path = "/test/lib/dup/B.1080p.mkv", Size = 2 });
            await db.SaveChangesAsync();
        }
        await factory.WriteFileAsync("lib/dup/B.1080p.mkv", new byte[] { 3, 4 });
        // 目标已存在 → target_exists
        await SeedVideoAsync(factory, libId, "已占用", 2020, "lib/taken/C.1080p.mkv", [1, 2]);
        await factory.WriteFileAsync("lib/已占用 (2020)/已占用 (2020) - 1080p.mkv", new byte[] { 9 });
        // 仅数据库行、磁盘已缺失 → missing_source
        await SeedVideoAsync(factory, libId, "缺源", 2019, "lib/gone/D.1080p.mkv", null);

        var admin = await LoginAsync(factory);
        var planned = await PlanAsync(admin, libId, new { preset = "movie" });
        await Assert.That(planned.GetProperty("code").GetInt32()).IsEqualTo(200);
        var batch = planned.GetProperty("data");
        await Assert.That(batch.GetProperty("readyGroups").GetInt32()).IsEqualTo(0);
        await Assert.That(batch.GetProperty("conflictGroups").GetInt32()).IsEqualTo(5);

        await Assert.That(GroupByReason(batch, "missing_value").GetProperty("label").GetString()).Contains("缺年份");
        var named = batch.GetProperty("groups").EnumerateArray()
            .Where(g => g.GetProperty("label").GetString()!.Contains("同名")).ToList();
        await Assert.That(named.Count).IsEqualTo(2);
        await Assert.That(named.All(g => g.GetProperty("reason").GetString() == "duplicate_target")).IsTrue();
        await Assert.That(GroupByReason(batch, "target_exists").GetProperty("label").GetString()).Contains("已占用");
        await Assert.That(GroupByReason(batch, "missing_source").GetProperty("label").GetString()).Contains("缺源");

        // 冲突组不能被确认；且计划未创建任何目标目录。
        var conflictGroupId = GroupByReason(batch, "missing_source").GetProperty("id").GetInt64();
        var rejected = await PostApiAsync(admin,
            $"media/manage/organize/batches/{batch.GetProperty("id").GetInt64()}/confirm",
            new { revision = batch.GetProperty("revision").GetInt32(), groupIds = new[] { conflictGroupId } });
        await Assert.That(rejected.GetProperty("code").GetInt32()).IsEqualTo(409);
        await Assert.That(Directory.Exists(factory.ResolvePath("lib/已占用 (2020)"))).IsTrue();
        await Assert.That(Directory.Exists(factory.ResolvePath("lib/缺年份 (0)"))).IsFalse();
        await Assert.That(File.Exists(factory.ResolvePath("lib/dup/A.1080p.mkv"))).IsTrue();
    }

    [Test]
    public async Task Plan_Flags_Shared_Nfo_And_Ambiguous_Subtitles_For_Manual_Confirmation()
    {
        await using var factory = new TestWebAppFactory();
        await factory.SeedStorageAsync();
        var libId = await SeedLibraryAsync(factory);

        // 同目录双版本 + 共享 movie.nfo → 两个可执行组都转冲突 shared_nfo。
        var (itemId, _) = await SeedVideoAsync(factory, libId, "双版本", 2023, "lib/multi/A.1080p.mkv", [1, 2]);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            db.MediaFiles.Add(new MediaFile { ItemId = itemId, Path = "/test/lib/multi/A.720p.mkv", Size = 5 });
            await db.SaveChangesAsync();
        }
        await factory.WriteFileAsync("lib/multi/A.720p.mkv", new byte[] { 5, 5, 5, 5, 5 });
        await factory.WriteFileAsync("lib/multi/movie.nfo", new byte[] { 7 });
        // 归属不清的字幕：A.zh.srt 只共享前缀 A，无法判定属于 1080p 还是 720p。
        await factory.WriteFileAsync("lib/multi/A.zh.srt", new byte[] { 8 });

        var admin = await LoginAsync(factory);
        var planned = await PlanAsync(admin, libId, new { preset = "movie" });
        await Assert.That(planned.GetProperty("code").GetInt32()).IsEqualTo(200);
        var batch = planned.GetProperty("data");
        await Assert.That(batch.GetProperty("readyGroups").GetInt32()).IsEqualTo(0);
        await Assert.That(batch.GetProperty("conflictGroups").GetInt32()).IsEqualTo(3);
        var groups = batch.GetProperty("groups").EnumerateArray().ToList();
        await Assert.That(groups.Count(g => g.GetProperty("reason").GetString() == "shared_nfo")).IsEqualTo(2);
        var ambiguous = GroupByReason(batch, "ambiguous_subtitle");
        await Assert.That(ambiguous.GetProperty("items")[0].GetProperty("source").GetString())
            .IsEqualTo("/test/lib/multi/A.zh.srt");
        await Assert.That(File.Exists(factory.ResolvePath("lib/multi/A.1080p.mkv"))).IsTrue();
        await Assert.That(File.Exists(factory.ResolvePath("lib/multi/A.zh.srt"))).IsTrue();
    }

    [Test]
    public async Task Plan_Marks_Cross_Mount_Moves_As_Conflict()
    {
        await using var factory = new TestWebAppFactory();
        await factory.SeedStorageAsync();
        // 库根在 /：源文件落在 /test 挂载内，而默认模板的目标落在未挂载的根路径 → 跨挂载。
        var libId = await SeedLibraryAsync(factory, path: "/");
        var (itemId, fileId) = await SeedVideoAsync(factory, libId, "跨挂载", 2022, "lib/raw/E.1080p.mkv", [1, 2, 3]);
        // 修正：库路径 / 下条目目录仍应位于 /test 内（SeedVideoAsync 按 /test/<relative> 建行）。
        _ = itemId;
        _ = fileId;

        var admin = await LoginAsync(factory);
        var planned = await PlanAsync(admin, libId, new { preset = "movie" });
        await Assert.That(planned.GetProperty("code").GetInt32()).IsEqualTo(200);
        var batch = planned.GetProperty("data");
        await Assert.That(batch.GetProperty("readyGroups").GetInt32()).IsEqualTo(0);
        await Assert.That(batch.GetProperty("conflictGroups").GetInt32()).IsEqualTo(1);
        var group = batch.GetProperty("groups")[0];
        await Assert.That(group.GetProperty("reason").GetString()).IsEqualTo("cross_mount");
        await Assert.That(File.Exists(factory.ResolvePath("lib/raw/E.1080p.mkv"))).IsTrue();
    }

    // ==================================================================
    // 确认复查、选中子集与重新生成
    // ==================================================================

    [Test]
    public async Task Confirm_Rechecks_Source_After_Preview_And_Stops_Only_That_Group()
    {
        await using var factory = new TestWebAppFactory();
        await factory.SeedStorageAsync();
        var libId = await SeedLibraryAsync(factory);
        await SeedVideoAsync(factory, libId, "第一", 2020, "lib/one/a.mkv", [1, 2, 3, 4]);
        await SeedVideoAsync(factory, libId, "第二", 2021, "lib/two/b.mkv", [5, 6, 7, 8]);

        var admin = await LoginAsync(factory);
        var planned = await PlanAsync(admin, libId, new { preset = "movie" });
        var batch = planned.GetProperty("data");
        var groups = batch.GetProperty("groups").EnumerateArray().ToList();
        await Assert.That(groups.Count).IsEqualTo(2);
        var second = groups.First(g => g.GetProperty("label").GetString()!.Contains("第二"));
        var first = groups.First(g => g.GetProperty("label").GetString()!.Contains("第一"));

        // 预览后修改了第二个源文件（大小变化）→ 只拒绝该组，第一组照常执行。
        await factory.WriteFileAsync("lib/two/b.mkv", new byte[] { 5, 6, 7, 8, 9, 10 });
        var confirmed = await PostApiAsync(admin,
            $"media/manage/organize/batches/{batch.GetProperty("id").GetInt64()}/confirm",
            new
            {
                revision = batch.GetProperty("revision").GetInt32(),
                groupIds = new[] { first.GetProperty("id").GetInt64(), second.GetProperty("id").GetInt64() },
            });
        await Assert.That(confirmed.GetProperty("code").GetInt32()).IsEqualTo(200);
        var done = confirmed.GetProperty("data");
        await Assert.That(done.GetProperty("state").GetString()).IsEqualTo("partial");
        var doneGroups = done.GetProperty("groups").EnumerateArray().ToList();
        var doneFirst = doneGroups.Single(g => g.GetProperty("id").GetInt64() == first.GetProperty("id").GetInt64());
        var doneSecond = doneGroups.Single(g => g.GetProperty("id").GetInt64() == second.GetProperty("id").GetInt64());
        await Assert.That(doneFirst.GetProperty("state").GetString()).IsEqualTo("completed");
        await Assert.That(doneSecond.GetProperty("state").GetString()).IsEqualTo("conflict");
        await Assert.That(doneSecond.GetProperty("reason").GetString()).IsEqualTo("source_changed");
        await Assert.That(File.Exists(factory.ResolvePath("lib/第一 (2020)/第一 (2020).mkv"))).IsTrue();
        await Assert.That(File.Exists(factory.ResolvePath("lib/two/b.mkv"))).IsTrue();
        await Assert.That(File.Exists(factory.ResolvePath("lib/第二 (2021)"))).IsFalse();
    }

    [Test]
    public async Task Confirm_Only_Selected_Group_And_Stale_Revision_Rejected_Then_Regenerate_Supersedes()
    {
        await using var factory = new TestWebAppFactory();
        await factory.SeedStorageAsync();
        var libId = await SeedLibraryAsync(factory);
        await SeedVideoAsync(factory, libId, "选中", 2020, "lib/one/a.mkv", [1, 2]);
        await SeedVideoAsync(factory, libId, "未选", 2021, "lib/two/b.mkv", [3, 4]);

        var admin = await LoginAsync(factory);
        var planned = await PlanAsync(admin, libId, new { preset = "movie" });
        var batch = planned.GetProperty("data");
        var batchId = batch.GetProperty("id").GetInt64();
        var revision = batch.GetProperty("revision").GetInt32();
        var groups = batch.GetProperty("groups").EnumerateArray().ToList();
        var chosen = groups.First(g => g.GetProperty("label").GetString()!.Contains("选中"));

        // 错误修订号：拒绝，不移动。
        var stale = await PostApiAsync(admin, $"media/manage/organize/batches/{batchId}/confirm",
            new { revision = revision + 99, groupIds = new[] { chosen.GetProperty("id").GetInt64() } });
        await Assert.That(stale.GetProperty("code").GetInt32()).IsEqualTo(409);
        await Assert.That(File.Exists(factory.ResolvePath("lib/one/a.mkv"))).IsTrue();

        var confirmed = await PostApiAsync(admin, $"media/manage/organize/batches/{batchId}/confirm",
            new { revision, groupIds = new[] { chosen.GetProperty("id").GetInt64() } });
        await Assert.That(confirmed.GetProperty("code").GetInt32()).IsEqualTo(200);
        var done = confirmed.GetProperty("data");
        await Assert.That(done.GetProperty("state").GetString()).IsEqualTo("completed");
        var doneGroups = done.GetProperty("groups").EnumerateArray().ToList();
        await Assert.That(doneGroups.Single(g => g.GetProperty("id").GetInt64() == chosen.GetProperty("id").GetInt64())
            .GetProperty("state").GetString()).IsEqualTo("completed");
        var untouched = doneGroups.Single(g => g.GetProperty("id").GetInt64() != chosen.GetProperty("id").GetInt64());
        await Assert.That(untouched.GetProperty("state").GetString()).IsEqualTo("skipped");
        await Assert.That(untouched.GetProperty("reason").GetString()).IsEqualTo("not_selected");
        await Assert.That(File.Exists(factory.ResolvePath("lib/two/b.mkv"))).IsTrue();
        await Assert.That(File.Exists(factory.ResolvePath("lib/未选 (2021)"))).IsFalse();

        // 改模板重新生成：已确认的历史批次保持 completed；重新生成使尚未确认的 preview 计划 superseded。
        var regenerated = await PlanAsync(admin, libId, new { preset = "movie", pattern = "{title} ({year})/{title} [{version}]" });
        await Assert.That(regenerated.GetProperty("code").GetInt32()).IsEqualTo(200);
        var second = regenerated.GetProperty("data");
        var secondId = second.GetProperty("id").GetInt64();
        await Assert.That(secondId).IsNotEqualTo(batchId);
        await Assert.That(second.GetProperty("state").GetString()).IsEqualTo("preview");
        await Assert.That((await BatchAsync(factory, batchId)).State).IsEqualTo("completed");
        var regeneratedAgain = await PlanAsync(admin, libId, new { preset = "movie" });
        await Assert.That(regeneratedAgain.GetProperty("code").GetInt32()).IsEqualTo(200);
        var third = regeneratedAgain.GetProperty("data");
        await Assert.That(third.GetProperty("id").GetInt64()).IsNotEqualTo(secondId);
        await Assert.That((await BatchAsync(factory, secondId)).State).IsEqualTo("superseded");
        var confirmSuperseded = await PostApiAsync(admin, $"media/manage/organize/batches/{secondId}/confirm",
            new { revision = second.GetProperty("revision").GetInt32(), groupIds = new[] { chosen.GetProperty("id").GetInt64() } });
        await Assert.That(confirmSuperseded.GetProperty("code").GetInt32()).IsEqualTo(409);
        var confirmOld = await PostApiAsync(admin, $"media/manage/organize/batches/{batchId}/confirm",
            new { revision = done.GetProperty("revision").GetInt32(), groupIds = new[] { untouched.GetProperty("id").GetInt64() } });
        await Assert.That(confirmOld.GetProperty("code").GetInt32()).IsEqualTo(409);
    }

    [Test]
    public async Task Cancel_Only_Allows_Preview_Plans()
    {
        await using var factory = new TestWebAppFactory();
        await factory.SeedStorageAsync();
        var libId = await SeedLibraryAsync(factory);
        await SeedVideoAsync(factory, libId, "取消", 2020, "lib/one/a.mkv", [1, 2]);

        var admin = await LoginAsync(factory);
        var planned = await PlanAsync(admin, libId, new { preset = "movie" });
        var batch = planned.GetProperty("data");
        var batchId = batch.GetProperty("id").GetInt64();
        var cancelled = await PostApiAsync(admin, $"media/manage/organize/batches/{batchId}/cancel",
            new { revision = batch.GetProperty("revision").GetInt32() });
        await Assert.That(cancelled.GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That(cancelled.GetProperty("data").GetProperty("state").GetString()).IsEqualTo("cancelled");
        var groupId = batch.GetProperty("groups")[0].GetProperty("id").GetInt64();
        var confirm = await PostApiAsync(admin, $"media/manage/organize/batches/{batchId}/confirm",
            new { revision = cancelled.GetProperty("data").GetProperty("revision").GetInt32(), groupIds = new[] { groupId } });
        await Assert.That(confirm.GetProperty("code").GetInt32()).IsEqualTo(409);
        await Assert.That(File.Exists(factory.ResolvePath("lib/one/a.mkv"))).IsTrue();
    }

    // ==================================================================
    // 撤销冲突
    // ==================================================================

    [Test]
    public async Task Undo_Blocks_Modified_Target_And_Occupied_Source_Leaving_Files_And_Reasons()
    {
        await using var factory = new TestWebAppFactory();
        await factory.SeedStorageAsync();
        var libId = await SeedLibraryAsync(factory);
        var (_, fileA) = await SeedVideoAsync(factory, libId, "改动", 2020, "lib/one/a.mkv", [1, 2, 3]);
        var (_, fileB) = await SeedVideoAsync(factory, libId, "占用", 2021, "lib/two/b.mkv", [4, 5, 6]);

        var admin = await LoginAsync(factory);
        var planned = await PlanAsync(admin, libId, new { preset = "movie" });
        var batch = planned.GetProperty("data");
        var batchId = batch.GetProperty("id").GetInt64();
        var groups = batch.GetProperty("groups").EnumerateArray().ToList();
        var confirmed = await PostApiAsync(admin, $"media/manage/organize/batches/{batchId}/confirm",
            new
            {
                revision = batch.GetProperty("revision").GetInt32(),
                groupIds = groups.Select(g => g.GetProperty("id").GetInt64()).ToArray(),
            });
        await Assert.That(confirmed.GetProperty("data").GetProperty("state").GetString()).IsEqualTo("completed");

        // 目标文件被修改（大小变化）→ 撤销受阻 target_changed。
        await factory.WriteFileAsync("lib/改动 (2020)/改动 (2020).mkv", new byte[] { 9, 9, 9, 9, 9 });
        // 原路径被新文件占用 → 撤销受阻 source_occupied。
        await factory.WriteFileAsync("lib/two/b.mkv", new byte[] { 7, 7, 7 });

        var undone = await PostApiAsync(admin, $"media/manage/organize/batches/{batchId}/undo",
            new { revision = confirmed.GetProperty("data").GetProperty("revision").GetInt32() });
        await Assert.That(undone.GetProperty("code").GetInt32()).IsEqualTo(200);
        var data = undone.GetProperty("data");
        await Assert.That(data.GetProperty("state").GetString()).IsEqualTo("undo_partial");
        var items = data.GetProperty("groups").EnumerateArray().SelectMany(g => g.GetProperty("items").EnumerateArray()).ToList();
        var modified = items.Single(i => i.GetProperty("fileId").ValueKind == JsonValueKind.Number &&
            i.GetProperty("fileId").GetInt64() == fileA);
        var occupied = items.Single(i => i.GetProperty("fileId").ValueKind == JsonValueKind.Number &&
            i.GetProperty("fileId").GetInt64() == fileB);
        await Assert.That(modified.GetProperty("state").GetString()).IsEqualTo("undo_blocked");
        await Assert.That(modified.GetProperty("error").GetString()).IsEqualTo("target_changed");
        await Assert.That(occupied.GetProperty("state").GetString()).IsEqualTo("undo_blocked");
        await Assert.That(occupied.GetProperty("error").GetString()).IsEqualTo("source_occupied");

        // 受阻项留在原处：目标仍在、数据库路径仍指向目标，原位置由新文件占用。
        await Assert.That(await FilePathAsync(factory, fileA)).IsEqualTo("/test/lib/改动 (2020)/改动 (2020).mkv");
        await Assert.That(File.Exists(factory.ResolvePath("lib/改动 (2020)/改动 (2020).mkv"))).IsTrue();
        await Assert.That(File.Exists(factory.ResolvePath("lib/one/a.mkv"))).IsFalse();
        await Assert.That(await FilePathAsync(factory, fileB)).IsEqualTo("/test/lib/占用 (2021)/占用 (2021).mkv");
        await Assert.That(File.ReadAllBytes(factory.ResolvePath("lib/two/b.mkv"))).IsEquivalentTo(new byte[] { 7, 7, 7 });
    }

    [Test]
    public async Task Plan_And_Confirm_Respect_Nested_Root_Takeover()
    {
        await using var factory = new TestWebAppFactory();
        await factory.SeedStorageAsync();
        var lib = await SeedLibraryAsync(factory);
        var (_, file) = await SeedVideoAsync(factory, lib, "Target", 2020, "lib/raw/a.mkv", [1, 2, 3]);
        var admin = await LoginAsync(factory);
        var planned = await PlanAsync(admin, lib, new { preset = "movie" });
        var batch = planned.GetProperty("data");
        await Assert.That(batch.GetProperty("readyGroups").GetInt32()).IsEqualTo(1);
        await SeedLibraryAsync(factory, path: "/test/lib/Target (2020)");
        var result = await PostApiAsync(admin, $"media/manage/organize/batches/{batch.GetProperty("id").GetInt64()}/confirm",
            new { revision = batch.GetProperty("revision").GetInt32(), groupIds = new[] { batch.GetProperty("groups")[0].GetProperty("id").GetInt64() } });
        await Assert.That(result.GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That(result.GetProperty("data").GetProperty("state").GetString()).IsEqualTo("failed");
        await Assert.That(GroupByReason(result.GetProperty("data"), "out_of_bounds").GetProperty("detail").GetString()!.Contains("root_conflict")).IsTrue();
        await Assert.That(await FilePathAsync(factory, file)).IsEqualTo("/test/lib/raw/a.mkv");
        await Assert.That(File.ReadAllBytes(factory.ResolvePath("lib/raw/a.mkv"))).IsEquivalentTo(new byte[] { 1, 2, 3 });
        var next = await PlanAsync(admin, lib, new { preset = "movie" });
        await Assert.That(next.GetProperty("data").GetProperty("conflictGroups").GetInt32()).IsEqualTo(1);
        await Assert.That(Directory.Exists(factory.ResolvePath("lib/Target (2020)"))).IsFalse();
    }

    [Test]
    public async Task Undo_And_Rename_Cannot_Cross_New_Child_Root()
    {
        await using var factory = new TestWebAppFactory();
        await factory.SeedStorageAsync();
        var lib = await SeedLibraryAsync(factory);
        var (_, file) = await SeedVideoAsync(factory, lib, "Target", 2020, "lib/raw/a.mkv", [1, 2, 3]);
        var admin = await LoginAsync(factory);
        var planned = await PlanAsync(admin, lib, new { preset = "movie" });
        var batch = planned.GetProperty("data");
        var id = batch.GetProperty("id").GetInt64();
        var done = await PostApiAsync(admin, $"media/manage/organize/batches/{id}/confirm",
            new { revision = batch.GetProperty("revision").GetInt32(), groupIds = new[] { batch.GetProperty("groups")[0].GetProperty("id").GetInt64() } });
        await Assert.That(done.GetProperty("data").GetProperty("state").GetString()).IsEqualTo("completed");
        var preview = await PostApiAsync(admin, $"media/manage/organize/libraries/{lib}/preview", new { fileId = file, name = "renamed" });
        await Assert.That(preview.GetProperty("code").GetInt32()).IsEqualTo(200);
        var op = preview.GetProperty("data").GetProperty("id").GetInt64();
        await SeedLibraryAsync(factory, path: "/test/lib/Target (2020)");
        var undo = await PostApiAsync(admin, $"media/manage/organize/batches/{id}/undo",
            new { revision = done.GetProperty("data").GetProperty("revision").GetInt32() });
        await Assert.That(undo.GetProperty("data").GetProperty("state").GetString()).IsEqualTo("undo_partial");
        await Assert.That((await PostApiAsync(admin, $"media/manage/organize/operations/{op}/apply", new {})).GetProperty("code").GetInt32()).IsEqualTo(409);
        await Assert.That(await FilePathAsync(factory, file)).IsEqualTo("/test/lib/Target (2020)/Target (2020).mkv");
        await Assert.That(File.ReadAllBytes(factory.ResolvePath("lib/Target (2020)/Target (2020).mkv"))).IsEquivalentTo(new byte[] { 1, 2, 3 });
        await Assert.That(File.Exists(factory.ResolvePath("lib/raw/a.mkv"))).IsFalse();
    }

    // ==================================================================
    // 重启对账：只补记能确认身份的移动，不自动重放
    // ==================================================================

    [Test]
    public async Task Recovery_Backfills_Path_Only_When_Target_Identity_Is_Confirmed()
    {
        await using var factory = new TestWebAppFactory();
        await factory.SeedStorageAsync();
        var libId = await SeedLibraryAsync(factory);
        var (_, fileId) = await SeedVideoAsync(factory, libId, "断电", 2020, "lib/one/a.mkv", [1, 2, 3, 4]);
        await factory.WriteFileAsync("lib/one/a.zh.srt", new byte[] { 5 });

        var admin = await LoginAsync(factory);
        var planned = await PlanAsync(admin, libId, new { preset = "movie" });
        var batch = planned.GetProperty("data");
        var batchId = batch.GetProperty("id").GetInt64();
        var group = batch.GetProperty("groups")[0];
        var groupId = group.GetProperty("id").GetInt64();
        var videoTarget = group.GetProperty("items").EnumerateArray()
            .First(i => i.GetProperty("role").GetString() == "video").GetProperty("target").GetString()!;

        // 模拟：视频已移动（写意图=moving、文件已在目标、DB 路径还没更新），同组字幕尚未移动时断电。
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var b = await db.Set<MediaOrganizeBatch>().FirstAsync(x => x.Id == batchId);
            b.State = "running";
            var g = await db.Set<MediaOrganizeGroup>().FirstAsync(x => x.Id == groupId);
            g.State = "running";
            var video = await db.Set<MediaOrganizeItem>()
                .FirstAsync(x => x.GroupId == groupId && x.Role == "video");
            video.State = "moving";
            await db.SaveChangesAsync();
        }
        Directory.CreateDirectory(Path.GetDirectoryName(factory.ResolvePath("lib/断电 (2020)/断电 (2020).mkv"))!);
        File.Move(factory.ResolvePath("lib/one/a.mkv"), factory.ResolvePath("lib/断电 (2020)/断电 (2020).mkv"));

        using (var scope = factory.Services.CreateScope())
        {
            var organize = scope.ServiceProvider.GetRequiredService<IMediaOrganizeService>();
            await organize.RecoverAsync();
        }

        var recovered = await BatchAsync(factory, batchId);
        await Assert.That(recovered.State).IsEqualTo("failed");
        await Assert.That(await FilePathAsync(factory, fileId)).IsEqualTo(videoTarget);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var video = await db.Set<MediaOrganizeItem>().AsNoTracking()
                .FirstAsync(x => x.GroupId == groupId && x.Role == "video");
            var subtitle = await db.Set<MediaOrganizeItem>().AsNoTracking()
                .FirstAsync(x => x.GroupId == groupId && x.Role == "subtitle");
            await Assert.That(video.State).IsEqualTo("completed");
            await Assert.That(subtitle.State).IsEqualTo("stopped");
            await Assert.That(subtitle.Error).IsEqualTo("interrupted");
        }
        // 没有自动重放：字幕仍在原位置，目标目录没有凭空出现字幕。
        await Assert.That(File.Exists(factory.ResolvePath("lib/one/a.zh.srt"))).IsTrue();
        await Assert.That(File.Exists(factory.ResolvePath("lib/断电 (2020)/断电 (2020).zh.srt"))).IsFalse();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Recovery_Marks_Unfinished_Group_For_Manual_Review_Without_Touching_Files(bool started)
    {
        await using var factory = new TestWebAppFactory();
        await factory.SeedStorageAsync();
        var libId = await SeedLibraryAsync(factory);
        var (_, fileId) = await SeedVideoAsync(factory, libId, "未移动", 2021, "lib/one/a.mkv", [1, 2, 3]);

        var admin = await LoginAsync(factory);
        var planned = await PlanAsync(admin, libId, new { preset = "movie" });
        var batch = planned.GetProperty("data");
        var batchId = batch.GetProperty("id").GetInt64();
        var groupId = batch.GetProperty("groups")[0].GetProperty("id").GetInt64();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            (await db.Set<MediaOrganizeBatch>().FirstAsync(x => x.Id == batchId)).State = "running";
            if (started)
            {
                (await db.Set<MediaOrganizeGroup>().FirstAsync(x => x.Id == groupId)).State = "running";
                (await db.Set<MediaOrganizeItem>().FirstAsync(x => x.GroupId == groupId && x.Role == "video")).State = "moving";
            }
            await db.SaveChangesAsync();
        }

        using (var scope = factory.Services.CreateScope())
        {
            var organize = scope.ServiceProvider.GetRequiredService<IMediaOrganizeService>();
            await organize.RecoverAsync();
        }

        var recovered = await BatchAsync(factory, batchId);
        await Assert.That(recovered.State).IsEqualTo("failed");
        await Assert.That(recovered.Error).IsEqualTo("interrupted");
        await Assert.That(await FilePathAsync(factory, fileId)).IsEqualTo("/test/lib/one/a.mkv");
        await Assert.That(File.Exists(factory.ResolvePath("lib/one/a.mkv"))).IsTrue();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var video = await db.Set<MediaOrganizeItem>().AsNoTracking()
                .FirstAsync(x => x.GroupId == groupId && x.Role == "video");
            await Assert.That(video.State).IsEqualTo(started ? "failed" : "stopped");
            await Assert.That(video.Error).IsEqualTo("interrupted");
        }
    }

    [Test]
    public async Task Batches_List_And_Detail_Expose_Counts_For_History()
    {
        await using var factory = new TestWebAppFactory();
        await factory.SeedStorageAsync();
        var libId = await SeedLibraryAsync(factory);
        await SeedVideoAsync(factory, libId, "历史", 2020, "lib/one/a.mkv", [1, 2]);
        var admin = await LoginAsync(factory);

        var planned = await PlanAsync(admin, libId, new { preset = "movie" });
        var batchId = planned.GetProperty("data").GetProperty("id").GetInt64();
        var listed = await GetApiAsync(admin, $"media/manage/organize/libraries/{libId}/batches");
        await Assert.That(listed.GetProperty("code").GetInt32()).IsEqualTo(200);
        var rows = listed.GetProperty("data").EnumerateArray().ToList();
        await Assert.That(rows.Count).IsEqualTo(1);
        await Assert.That(rows[0].GetProperty("id").GetInt64()).IsEqualTo(batchId);
        await Assert.That(rows[0].GetProperty("readyGroups").GetInt32()).IsEqualTo(1);
        await Assert.That(rows[0].GetProperty("itemCount").GetInt32()).IsEqualTo(1);

        var detail = await GetApiAsync(admin, $"media/manage/organize/batches/{batchId}");
        await Assert.That(detail.GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That(detail.GetProperty("data").GetProperty("groups").GetArrayLength()).IsEqualTo(1);
    }
}
