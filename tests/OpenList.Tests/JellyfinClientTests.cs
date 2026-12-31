using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Configuration;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Tests;

/// <summary>
/// 0.9.3 Jellyfin 客户端兼容性：开关关闭时路由不可用、管理台状态与已验证客户端记录、
/// 设备令牌登录 / 退出失效、双因素与禁用账号拒绝、媒体库 / 条目 / 海报 / 字幕 / 播放信息与直链 Range、
/// 进度上报与 Web 端双向续播，以及请求日志只留脱敏路径。
/// </summary>
public sealed class JellyfinClientTests
{
    private sealed record MediaSeed(long LibraryId, long ItemId, long FileId, string ItemToken, string FileToken, string SourceId, byte[] Video, byte[] Poster);

    // ------------------------------------------------------------------
    // 开关关闭：路由不存在，管理台仍可复核状态与限制
    // ------------------------------------------------------------------

    [Test]
    [NotInParallel("WebIntegration")]
    public async Task Jellyfin_Routes_Are_Hidden_When_Switch_Is_Off_And_Status_Reports_Disabled()
    {
        var previous = Environment.GetEnvironmentVariable("OPENLIST_JELLYFIN");
        Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN", null);
        var previousDist=Environment.GetEnvironmentVariable("OpenList__DistDir");
        try
        {
            using var factory = new TestWebAppFactory();
            var spa=factory.ResolvePath("spa");
            Directory.CreateDirectory(spa);
            File.WriteAllText(Path.Combine(spa,"index.html"),"<html><body>isolated-spa</body></html>");
            Environment.SetEnvironmentVariable("OpenList__DistDir",spa);
            using var anonymous = factory.CreateClient();
            using(var ui=await anonymous.GetAsync("/example-frontend-route"))
            {
                await Assert.That(ui.StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That((await ui.Content.ReadAsStringAsync()).Contains("isolated-spa")).IsTrue();
            }

            using (var hidden = await anonymous.GetAsync("/jellyfin/System/Info/Public"))
                await Assert.That(hidden.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            using (var hiddenLogin = await anonymous.PostAsJsonAsync("/jellyfin/Users/AuthenticateByName", new { Username = "admin", Pw = "admin" }))
                await Assert.That(hiddenLogin.StatusCode).IsEqualTo(HttpStatusCode.NotFound);

            using (var denied = await anonymous.GetAsync("/api/admin/jellyfin/status"))
                await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);

            using var admin = await LoginAdminAsync(factory);
            var status = await GetApiAsync(admin, "/api/admin/jellyfin/status");
            await Assert.That(status.GetProperty("code").GetInt32()).IsEqualTo(200);
            var data = status.GetProperty("data");
            await Assert.That(data.GetProperty("enabled").GetBoolean()).IsFalse();
            await Assert.That(data.GetProperty("experimental").GetBoolean()).IsTrue();
            await Assert.That(data.GetProperty("path").GetString()).IsEqualTo("/jellyfin");
            await Assert.That(data.GetProperty("baseUrl").GetString()!.EndsWith("/jellyfin", StringComparison.Ordinal)).IsTrue();
            await Assert.That(data.GetProperty("sessionCount").GetInt32()).IsEqualTo(0);
            await Assert.That(data.GetProperty("clientCount").GetInt32()).IsEqualTo(0);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OpenList__DistDir",previousDist);
            Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN", previous);
        }
    }

    // ------------------------------------------------------------------
    // 开关开启：协议主链路 + 与 Web 端双向续播
    // ------------------------------------------------------------------

    [Test]
    [NotInParallel("WebIntegration")]
    public async Task Jellyfin_Api_Covers_Auth_Browse_Images_Subtitle_Playback_Progress_And_Logout()
    {
        var previous = Environment.GetEnvironmentVariable("OPENLIST_JELLYFIN");
        Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN", "1");
        try
        {
            using var factory = new TestWebAppFactory();
            using var anonymous = factory.CreateClient();
            await factory.SeedStorageAsync();
            _ = factory.CreateClient();
            var seed = await SeedMediaAsync(factory);

            // --- 公共信息（无需令牌）---
            using (var resp = await anonymous.GetAsync("/jellyfin/System/Info/Public"))
            {
                await Assert.That(resp.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var publicInfo = await ReadJsonAsync(resp.Content);
                await Assert.That(publicInfo.GetProperty("ServerName").GetString()).IsEqualTo("OpenList.Net");
                await Assert.That(publicInfo.GetProperty("Id").GetString()!.Length).IsEqualTo(32);
            }

            // --- 认证拒绝：错误凭据、空凭据、双因素账号、禁用账号 ---
            await factory.SeedUserAsync("tv2fa", "pass1234");
            await factory.SeedUserAsync("tvdisabled", "pass1234");
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                (await db.Users.FirstAsync(u => u.Username == "tv2fa")).TwoFactorEnabled = true;
                (await db.Users.FirstAsync(u => u.Username == "tvdisabled")).Disabled = true;
                await db.SaveChangesAsync();
            }
            await Assert.That((await JellyfinLoginAsync(anonymous, "admin", "wrong")).Status).IsEqualTo(HttpStatusCode.Unauthorized);
            await Assert.That((await JellyfinLoginAsync(anonymous, "tv2fa", "pass1234")).Status).IsEqualTo(HttpStatusCode.Unauthorized);
            await Assert.That((await JellyfinLoginAsync(anonymous, "tvdisabled", "pass1234")).Status).IsEqualTo(HttpStatusCode.Unauthorized);
            await Assert.That((await JellyfinLoginAsync(anonymous, "nobody", "pass1234")).Status).IsEqualTo(HttpStatusCode.Unauthorized);
            await Assert.That((await JellyfinLoginAsync(anonymous, "", "")).Status).IsEqualTo(HttpStatusCode.Unauthorized);

            // --- 正确凭据登录（带 MediaBrowser 客户端信息头）---
            var (loginStatus, login) = await JellyfinLoginAsync(anonymous, "admin", "admin");
            await Assert.That(loginStatus).IsEqualTo(HttpStatusCode.OK);
            var token = login!.Value.GetProperty("AccessToken").GetString()!;
            await Assert.That(token.Length).IsEqualTo(64);
            await Assert.That(login.Value.GetProperty("User").GetProperty("Name").GetString()).IsEqualTo("admin");
            await Assert.That(login.Value.GetProperty("User").GetProperty("Id").GetString()!.StartsWith("a", StringComparison.Ordinal)).IsTrue();
            await Assert.That(login.Value.GetProperty("SessionInfo").GetProperty("DeviceName").GetString()).IsEqualTo("E2E TV");
            await Assert.That(login.Value.GetProperty("SessionInfo").GetProperty("Client").GetString()).IsEqualTo("Jellyfin Android TV");
            await Assert.That(login.Value.GetProperty("SessionInfo").GetProperty("ApplicationVersion").GetString()).IsEqualTo("0.16.0");

            using var tv = JellyfinClient(factory, token);
            using var noToken = JellyfinClient(factory);
            using var badToken = JellyfinClient(factory, new string('0', 64));
            using (var resp = await noToken.GetAsync("/jellyfin/Users/Me"))
                await Assert.That(resp.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
            using (var resp = await badToken.GetAsync("/jellyfin/Users/Me"))
                await Assert.That(resp.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);

            // --- 用户 / 媒体库 ---
            var me = await GetJellyfinJsonAsync(tv, "/jellyfin/Users/Me");
            await Assert.That(me.GetProperty("Name").GetString()).IsEqualTo("admin");

            var views = await GetJellyfinJsonAsync(tv, "/jellyfin/UserViews");
            await Assert.That(views.GetProperty("TotalRecordCount").GetInt32()).IsEqualTo(1);
            var library = views.GetProperty("Items")[0];
            var libraryToken = library.GetProperty("Id").GetString()!;
            await Assert.That(library.GetProperty("Name").GetString()).IsEqualTo("电影库");
            await Assert.That(library.GetProperty("Type").GetString()).IsEqualTo("CollectionFolder");
            await Assert.That(library.GetProperty("CollectionType").GetString()).IsEqualTo("movies");
            await Assert.That(libraryToken.StartsWith("b", StringComparison.Ordinal)).IsTrue();

            // --- 列表 / 搜索 / 分页字段 ---
            var items = await GetJellyfinJsonAsync(tv,
                $"/jellyfin/Items?ParentId={libraryToken}&IncludeItemTypes=Movie&Recursive=true&SortBy=SortName&SortOrder=Ascending&StartIndex=0&Limit=50");
            await Assert.That(items.GetProperty("TotalRecordCount").GetInt32()).IsEqualTo(1);
            var card = items.GetProperty("Items")[0];
            var itemToken = card.GetProperty("Id").GetString()!;
            await Assert.That(itemToken).IsEqualTo(seed.ItemToken);
            await Assert.That(card.GetProperty("Name").GetString()).IsEqualTo("测试电影");
            await Assert.That(card.GetProperty("Type").GetString()).IsEqualTo("Movie");
            await Assert.That(card.GetProperty("MediaType").GetString()).IsEqualTo("Video");
            await Assert.That(card.GetProperty("ProductionYear").GetInt32()).IsEqualTo(2020);
            await Assert.That(card.GetProperty("ImageTags").TryGetProperty("Primary", out _)).IsTrue();
            await Assert.That(card.GetProperty("UserData").GetProperty("Played").GetBoolean()).IsFalse();

            var search = await GetJellyfinJsonAsync(tv, $"/jellyfin/Items?SearchTerm={Uri.EscapeDataString("测试")}&IncludeItemTypes=Movie");
            await Assert.That(search.GetProperty("TotalRecordCount").GetInt32()).IsEqualTo(1);
            var noSearch = await GetJellyfinJsonAsync(tv, "/jellyfin/Items?SearchTerm=does-not-exist");
            await Assert.That(noSearch.GetProperty("TotalRecordCount").GetInt32()).IsEqualTo(0);
            // 只要 Episode 且没有剧集父级：空结果而不是把电影混进来
            var episodesOnly = await GetJellyfinJsonAsync(tv, $"/jellyfin/Items?ParentId={libraryToken}&IncludeItemTypes=Episode");
            await Assert.That(episodesOnly.GetProperty("TotalRecordCount").GetInt32()).IsEqualTo(0);

            // --- 详情 ---
            var detail = await GetJellyfinJsonAsync(tv, $"/jellyfin/Items/{itemToken}");
            await Assert.That(detail.GetProperty("Type").GetString()).IsEqualTo("Movie");
            await Assert.That(detail.GetProperty("RunTimeTicks").GetInt64()).IsEqualTo(120L * TimeSpan.TicksPerSecond);
            await Assert.That(detail.GetProperty("UserData").GetProperty("PlaybackPositionTicks").GetInt64()).IsEqualTo(0);

            // --- 海报：令牌头 / query api_key 均可，匿名 401 ---
            using (var imageClient = JellyfinClient(factory))
            using (var resp = await imageClient.GetAsync($"/jellyfin/Items/{itemToken}/Images/Primary?api_key={token}"))
            {
                await Assert.That(resp.StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That(resp.Content.Headers.ContentType!.MediaType).IsEqualTo("image/jpeg");
                var bytes = await resp.Content.ReadAsByteArrayAsync();
                await Assert.That(bytes.SequenceEqual(seed.Poster)).IsTrue();
            }
            using (var resp = await anonymous.GetAsync($"/jellyfin/Items/{itemToken}/Images/Primary"))
                await Assert.That(resp.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);

            // --- 播放信息：直链 + 外挂字幕轨道（无 ffmpeg 时转码不可用，不影响直放）---
            using var infoRequest = new HttpRequestMessage(HttpMethod.Post, $"/jellyfin/Items/{itemToken}/PlaybackInfo")
            {
                Content = JsonContent.Create(new { EnableDirectPlay = true, MaxStreamingBitrate = 20_000_000 }),
            };
            using var infoResponse = await tv.SendAsync(infoRequest);
            await Assert.That(infoResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
            var info = await ReadJsonAsync(infoResponse.Content);
            var source = info.GetProperty("MediaSources")[0];
            var sourceId = source.GetProperty("Id").GetString()!;
            await Assert.That(sourceId).IsEqualTo(seed.SourceId);
            await Assert.That(source.GetProperty("SupportsDirectPlay").GetBoolean()).IsTrue();
            var directUrl = source.GetProperty("DirectStreamUrl").GetString()!;
            await Assert.That(directUrl).Contains($"/Videos/{itemToken}/stream");
            var subtitleStream = source.GetProperty("MediaStreams").EnumerateArray()
                .FirstOrDefault(s => s.GetProperty("Type").GetString() == "Subtitle");
            await Assert.That(subtitleStream.ValueKind).IsEqualTo(JsonValueKind.Object);
            await Assert.That(subtitleStream.GetProperty("DeliveryMethod").GetString()).IsEqualTo("External");
            await Assert.That(subtitleStream.GetProperty("DeliveryUrl").GetString())
                .IsEqualTo($"/Videos/{itemToken}/{sourceId}/Subtitles/1000/Stream.srt");

            // --- 直链：完整内容 + Range 206 ---
            using (var streamResponse = await tv.GetAsync("/jellyfin" + directUrl))
            {
                await Assert.That(streamResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var streamed = await streamResponse.Content.ReadAsByteArrayAsync();
                await Assert.That(streamed.SequenceEqual(seed.Video)).IsTrue();
            }
            using (var rangeRequest = new HttpRequestMessage(HttpMethod.Get, "/jellyfin" + directUrl))
            {
                rangeRequest.Headers.Range = new RangeHeaderValue(0, 3);
                using var rangeResponse = await tv.SendAsync(rangeRequest);
                await Assert.That(rangeResponse.StatusCode).IsEqualTo(HttpStatusCode.PartialContent);
                var part = await rangeResponse.Content.ReadAsByteArrayAsync();
                await Assert.That(part.Length).IsEqualTo(4);
                await Assert.That(part.SequenceEqual(seed.Video.Take(4))).IsTrue();
            }

            // --- 外挂字幕读取（query api_key）---
            using (var subClient = JellyfinClient(factory))
            using (var subResponse = await subClient.GetAsync(
                $"/jellyfin/Videos/{itemToken}/{sourceId}/Subtitles/1000/Stream.srt?api_key={token}"))
            {
                await Assert.That(subResponse.StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That(await subResponse.Content.ReadAsStringAsync()).Contains("Hello subtitle");
            }

            // --- 未匹配 / 不存在的条目 ---
            using (var missing = await tv.GetAsync("/jellyfin/NotARealRoute"))
                await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            using (var missingItem = await tv.GetAsync($"/jellyfin/Items/{Token('c', 999999)}"))
                await Assert.That(missingItem.StatusCode).IsEqualTo(HttpStatusCode.NotFound);

            // --- 进度上报（开始 / 暂停）→ Web 端读到同一文件进度 ---
            using (var start = await tv.PostAsJsonAsync("/jellyfin/Sessions/Playing", new
            {
                ItemId = itemToken,
                MediaSourceId = sourceId,
                PositionTicks = 30L * TimeSpan.TicksPerSecond,
                PlayMethod = "DirectPlay",
            }))
                await Assert.That(start.StatusCode).IsEqualTo(HttpStatusCode.NoContent);

            using var admin = await LoginAdminAsync(factory);
            var state = await GetApiAsync(admin, $"/api/media/items/{seed.ItemId}/state");
            await Assert.That(state.GetProperty("code").GetInt32()).IsEqualTo(200);
            await Assert.That(state.GetProperty("data").GetProperty("progress_seconds").GetInt64()).IsEqualTo(30);
            var fileStates = await GetApiAsync(admin, $"/api/media/items/{seed.ItemId}/file-states");
            await Assert.That(fileStates.GetProperty("data").GetArrayLength()).IsEqualTo(1);
            await Assert.That(fileStates.GetProperty("data")[0].GetProperty("position_seconds").GetInt64()).IsEqualTo(30);
            await Assert.That(fileStates.GetProperty("data")[0].GetProperty("file_id").GetInt64()).IsEqualTo(seed.FileId);

            using (var pause = await tv.PostAsJsonAsync("/jellyfin/Sessions/Playing/Progress", new
            {
                ItemId = itemToken,
                MediaSourceId = sourceId,
                PositionTicks = 40L * TimeSpan.TicksPerSecond,
                IsPaused = true,
            }))
                await Assert.That(pause.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
            using (var noPosition = await tv.PostAsJsonAsync("/jellyfin/Sessions/Playing/Stopped",
                new { ItemId = itemToken, MediaSourceId = sourceId }))
                await Assert.That(noPosition.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
            state = await GetApiAsync(admin, $"/api/media/items/{seed.ItemId}/state");
            await Assert.That(state.GetProperty("data").GetProperty("progress_seconds").GetInt64()).IsEqualTo(40);

            // --- 反向：Web 端改进度 → Jellyfin 详情与继续观看读到同一位置 ---
            using (var setItem = await admin.PostAsJsonAsync($"/api/media/items/{seed.ItemId}/state", new { progress_seconds = 55 }))
                await Assert.That(setItem.StatusCode).IsEqualTo(HttpStatusCode.OK);
            using (var setFile = await admin.PostAsJsonAsync($"/api/media/files/{seed.FileId}/state", new { position_seconds = 55 }))
                await Assert.That(setFile.StatusCode).IsEqualTo(HttpStatusCode.OK);
            var resumed = await GetJellyfinJsonAsync(tv, $"/jellyfin/Items/{itemToken}");
            await Assert.That(resumed.GetProperty("UserData").GetProperty("PlaybackPositionTicks").GetInt64())
                .IsEqualTo(55L * TimeSpan.TicksPerSecond);
            var resumeList = await GetJellyfinJsonAsync(tv, "/jellyfin/UserItems/Resume");
            await Assert.That(resumeList.GetProperty("TotalRecordCount").GetInt32()).IsEqualTo(1);

            // --- 收藏 / 已看同步 ---
            using (var favorite = await tv.PostAsync($"/jellyfin/UserFavoriteItems/{itemToken}", null))
            {
                await Assert.That(favorite.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var body = await ReadJsonAsync(favorite.Content);
                await Assert.That(body.GetProperty("IsFavorite").GetBoolean()).IsTrue();
            }
            state = await GetApiAsync(admin, $"/api/media/items/{seed.ItemId}/state");
            await Assert.That(state.GetProperty("data").GetProperty("favorite").GetBoolean()).IsTrue();
            using (var unfavorite = await tv.DeleteAsync($"/jellyfin/UserFavoriteItems/{itemToken}"))
            {
                await Assert.That(unfavorite.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var body = await ReadJsonAsync(unfavorite.Content);
                await Assert.That(body.GetProperty("IsFavorite").GetBoolean()).IsFalse();
            }
            using (var played = await tv.PostAsync($"/jellyfin/UserPlayedItems/{itemToken}", null))
            {
                await Assert.That(played.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var body = await ReadJsonAsync(played.Content);
                await Assert.That(body.GetProperty("Played").GetBoolean()).IsTrue();
            }
            state = await GetApiAsync(admin, $"/api/media/items/{seed.ItemId}/state");
            await Assert.That(state.GetProperty("data").GetProperty("watched").GetBoolean()).IsTrue();
            using (var unplayed = await tv.DeleteAsync($"/jellyfin/UserPlayedItems/{itemToken}"))
                await Assert.That(unplayed.StatusCode).IsEqualTo(HttpStatusCode.OK);
            state = await GetApiAsync(admin, $"/api/media/items/{seed.ItemId}/state");
            await Assert.That(state.GetProperty("data").GetProperty("watched").GetBoolean()).IsFalse();

            // --- 播放到 90% 以上停止：标记看完、进度归零 ---
            using (var stop = await tv.PostAsJsonAsync("/jellyfin/Sessions/Playing/Stopped", new
            {
                ItemId = itemToken,
                MediaSourceId = sourceId,
                PlaySessionId = info.GetProperty("PlaySessionId").GetString(),
                PositionTicks = 119L * TimeSpan.TicksPerSecond,
            }))
                await Assert.That(stop.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
            foreach (var operation in new[] { "Progress", "Stopped" })
            {
                using var late = await tv.PostAsJsonAsync("/jellyfin/Sessions/Playing/" + operation, new
                {
                    ItemId = itemToken, MediaSourceId = sourceId,
                    PlaySessionId = info.GetProperty("PlaySessionId").GetString(),
                    PositionTicks = 40L * TimeSpan.TicksPerSecond
                });
                await Assert.That(late.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
            }
            state = await GetApiAsync(admin, $"/api/media/items/{seed.ItemId}/state");
            await Assert.That(state.GetProperty("data").GetProperty("watched").GetBoolean()).IsTrue();
            await Assert.That(state.GetProperty("data").GetProperty("progress_seconds").GetInt64()).IsEqualTo(0);
            fileStates = await GetApiAsync(admin, $"/api/media/items/{seed.ItemId}/file-states");
            await Assert.That(fileStates.GetProperty("data")[0].GetProperty("watched").GetBoolean()).IsTrue();

            // --- 退出后旧令牌立即失效 ---
            using (var logout = await tv.PostAsync("/jellyfin/Sessions/Logout", null))
                await Assert.That(logout.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
            using (var afterLogout = await tv.GetAsync("/jellyfin/Users/Me"))
                await Assert.That(afterLogout.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);

            // --- 管理台状态：会话已归零；请求日志只有脱敏路径 ---
            var status = await GetApiAsync(admin, "/api/admin/jellyfin/status");
            await Assert.That(status.GetProperty("data").GetProperty("enabled").GetBoolean()).IsTrue();
            await Assert.That(status.GetProperty("data").GetProperty("sessionCount").GetInt32()).IsEqualTo(0);
            await Assert.That(status.GetProperty("data").GetProperty("baseUrl").GetString()!.EndsWith("/jellyfin", StringComparison.Ordinal)).IsTrue();

            var log = await GetApiAsync(admin, "/api/admin/jellyfin/requests?limit=300");
            var entries = log.GetProperty("data").EnumerateArray().ToList();
            await Assert.That(entries.Count).IsGreaterThan(0);
            await Assert.That(entries.All(e => e.GetProperty("path").GetString()!.StartsWith("/jellyfin", StringComparison.Ordinal))).IsTrue();
            await Assert.That(entries.Any(e => e.GetProperty("path").GetString()!.Contains(token, StringComparison.Ordinal))).IsFalse();
            await Assert.That(entries.Any(e => e.GetProperty("path").GetString()!.Contains("api_key", StringComparison.Ordinal))).IsFalse();
            await Assert.That(entries.Any(e => e.GetProperty("path").GetString()!.Contains('?'))).IsFalse();
            await Assert.That(entries.Any(e => e.GetProperty("status").GetInt32() == 401 && e.GetProperty("failed").GetBoolean())).IsTrue();
            await Assert.That(entries.Any(e => e.GetProperty("method").GetString() == "POST" &&
                                               e.GetProperty("path").GetString() == "/jellyfin/Sessions/Playing" &&
                                               e.GetProperty("status").GetInt32() == 204)).IsTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN", previous);
        }
    }

    // ------------------------------------------------------------------
    // 管理台：已验证客户端记录 CRUD 与校验
    // ------------------------------------------------------------------

    [Test]
    public async Task Jellyfin_ServerBuild_Removes_Only_Duplicate_Revision()
    {
        var sha = new string('a', 40);
        var info = $"1.2.3+Sha.{sha}";
        var build = JellyfinCompatService.ParseBuild($"{info}.{sha}");
        await Assert.That(build.Version).IsEqualTo("1.2.3");
        await Assert.That(build.Commit).IsEqualTo($"Sha.{sha}");
        await Assert.That(JellyfinCompatService.ParseBuild(info).Commit).IsEqualTo(build.Commit);
        await Assert.That(JellyfinCompatService.ParseBuild($"{info}.other").Commit).IsEqualTo($"Sha.{sha}.other");
    }

    [Test]
    [NotInParallel("WebIntegration")]
    public async Task Jellyfin_Admin_Manages_Verified_Client_Records()
    {
        var previous = Environment.GetEnvironmentVariable("OPENLIST_JELLYFIN");
        Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN", "1");
        try
        {
            using var factory = new TestWebAppFactory();
            using var anonymous = factory.CreateClient();
            using (var denied = await anonymous.PostAsJsonAsync("/api/admin/jellyfin/clients",
                new { client = "Jellyfin Android TV", version = "0.16.0", result = "partial", steps = "login=pass" }))
                await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
            using (var deniedList = await anonymous.GetAsync("/api/admin/jellyfin/clients"))
                await Assert.That(deniedList.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);

            using var admin = await LoginAdminAsync(factory);
            var status = await GetApiAsync(admin, "/api/admin/jellyfin/status");
            await Assert.That(status.GetProperty("data").GetProperty("enabled").GetBoolean()).IsTrue();
            await Assert.That(status.GetProperty("data").GetProperty("clientCount").GetInt32()).IsEqualTo(0);

            // passed 必须带逐项结果
            var missingSteps = await PostApiAsync(admin, "/api/admin/jellyfin/clients", new
            {
                client = "Jellyfin Android TV", version = "0.16.0", result = "passed", steps = "",
            });
            await Assert.That(missingSteps.GetProperty("code").GetInt32()).IsEqualTo(400);
            // 非法 result
            var badResult = await PostApiAsync(admin, "/api/admin/jellyfin/clients", new
            {
                client = "Jellyfin Android TV", version = "0.16.0", result = "maybe", steps = "",
            });
            await Assert.That(badResult.GetProperty("code").GetInt32()).IsEqualTo(400);
            // 缺 client / version
            var missingClient = await PostApiAsync(admin, "/api/admin/jellyfin/clients", new
            {
                client = "", version = "0.16.0", result = "partial", steps = "",
            });
            await Assert.That(missingClient.GetProperty("code").GetInt32()).IsEqualTo(400);
            var missingVersion = await PostApiAsync(admin, "/api/admin/jellyfin/clients", new
            {
                client = "Jellyfin Android TV", version = "", result = "partial", steps = "",
            });
            await Assert.That(missingVersion.GetProperty("code").GetInt32()).IsEqualTo(400);

            // 新增：partial 不算已验证
            var created = await PostApiAsync(admin, "/api/admin/jellyfin/clients", new
            {
                client = "Jellyfin Android TV",
                version = "0.16.0",
                platform = "Android 12",
                device = "Chromecast with Google TV",
                sample = "sample-720p.mkv",
                result = "partial",
                steps = "login=pass\nbrowse=pass",
                notes = "awaiting real device",
            });
            await Assert.That(created.GetProperty("code").GetInt32()).IsEqualTo(200);
            var record = created.GetProperty("data");
            var id = record.GetProperty("id").GetInt64();
            await Assert.That(id).IsGreaterThan(0);
            await Assert.That(record.GetProperty("result").GetString()).IsEqualTo("partial");
            await Assert.That(record.GetProperty("verifiedAt").ValueKind).IsEqualTo(JsonValueKind.Null);
            await Assert.That(record.GetProperty("steps").GetString()).Contains("login=pass");
            await Assert.That(record.GetProperty("serverCommit").ValueKind).IsEqualTo(JsonValueKind.String);

            // 更新为 passed → 记验证时间
            using (var put = await admin.PutAsJsonAsync($"/api/admin/jellyfin/clients/{id}", new
            {
                client = "Jellyfin Android TV",
                version = "0.16.0",
                platform = "Android 12",
                device = "Chromecast with Google TV",
                sample = "sample-720p.mkv",
                result = "passed",
                steps = "login=pass\nbrowse=pass\nplay=pass\nprogress=pass\nlogout=pass",
                notes = "full pass on sample",
            }))
            {
                await Assert.That(put.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var body = await ReadJsonAsync(put.Content);
                await Assert.That(body.GetProperty("code").GetInt32()).IsEqualTo(200);
                await Assert.That(body.GetProperty("data").GetProperty("result").GetString()).IsEqualTo("passed");
                await Assert.That(body.GetProperty("data").GetProperty("verifiedAt").ValueKind).IsEqualTo(JsonValueKind.String);
            }

            // 更新为 failed → verifiedAt 清空
            using (var downgrade = await admin.PutAsJsonAsync($"/api/admin/jellyfin/clients/{id}", new
            {
                client = "Jellyfin Android TV",
                version = "0.16.1",
                platform = "Android 12",
                device = "Chromecast with Google TV",
                sample = "sample-720p.mkv",
                result = "failed",
                steps = "play=fail",
                notes = "",
            }))
            {
                await Assert.That(downgrade.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var body = await ReadJsonAsync(downgrade.Content);
                await Assert.That(body.GetProperty("data").GetProperty("result").GetString()).IsEqualTo("failed");
                await Assert.That(body.GetProperty("data").GetProperty("verifiedAt").ValueKind).IsEqualTo(JsonValueKind.Null);
                await Assert.That(body.GetProperty("data").GetProperty("notes").ValueKind).IsEqualTo(JsonValueKind.Null);
            }

            var list = await GetApiAsync(admin, "/api/admin/jellyfin/clients");
            await Assert.That(list.GetProperty("data").GetArrayLength()).IsEqualTo(1);
            await Assert.That(list.GetProperty("data")[0].GetProperty("id").GetInt64()).IsEqualTo(id);
            await Assert.That(list.GetProperty("data")[0].GetProperty("version").GetString()).IsEqualTo("0.16.1");

            // 更新不存在的记录 → 404 信封
            using (var missing = await admin.PutAsJsonAsync("/api/admin/jellyfin/clients/987654321", new
            {
                client = "x", version = "1", result = "partial", steps = "",
            }))
            {
                var body = await ReadJsonAsync(missing.Content);
                await Assert.That(body.GetProperty("code").GetInt32()).IsEqualTo(404);
            }

            // 删除 → 再删 404
            var deleted = await GetApiAsync(admin, $"/api/admin/jellyfin/clients");
            await Assert.That(deleted.GetProperty("data").GetArrayLength()).IsEqualTo(1);
            using (var delete = await admin.DeleteAsync($"/api/admin/jellyfin/clients/{id}"))
            {
                await Assert.That(delete.StatusCode).IsEqualTo(HttpStatusCode.OK);
                var body = await ReadJsonAsync(delete.Content);
                await Assert.That(body.GetProperty("code").GetInt32()).IsEqualTo(200);
            }
            using (var deleteAgain = await admin.DeleteAsync($"/api/admin/jellyfin/clients/{id}"))
            {
                var body = await ReadJsonAsync(deleteAgain.Content);
                await Assert.That(body.GetProperty("code").GetInt32()).IsEqualTo(404);
            }
            var empty = await GetApiAsync(admin, "/api/admin/jellyfin/clients");
            await Assert.That(empty.GetProperty("data").GetArrayLength()).IsEqualTo(0);

            // 没有任何 Jellyfin 请求时，最近请求列表为空数组
            var requests = await GetApiAsync(admin, "/api/admin/jellyfin/requests");
            await Assert.That(requests.GetProperty("code").GetInt32()).IsEqualTo(200);
            await Assert.That(requests.GetProperty("data").GetArrayLength()).IsEqualTo(0);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN", previous);
        }
    }

    // ------------------------------------------------------------------
    // 模型 / 备份顺序
    // ------------------------------------------------------------------

    [Test]
    public async Task Jellyfin_Client_Record_Is_Mapped_And_Ordered_For_Restore()
    {
        var options = new DbContextOptionsBuilder<OpenListDbContext>()
            .UseNpgsql("Host=localhost;Database=openlist;Username=openlist;Password=openlist",
                npgsql => npgsql.MigrationsAssembly("OpenList.Migrations.Postgres"))
            .Options;
        await using var db = new OpenListDbContext(options, new DatabaseConfig { Type = "postgres" });
        var tables = BackupSchema.Discover(db);
        var clients = tables.SingleOrDefault(t => t.Name == "x_jellyfin_clients");
        await Assert.That(clients).IsNotNull();
        await Assert.That(clients!.Columns.Any(c => c.Name == "Result")).IsTrue();
        await Assert.That(clients.Columns.Any(c => c.Name == "Steps")).IsTrue();
        await Assert.That(clients.Columns.Any(c => c.Name == "VerifiedAt")).IsTrue();
        await Assert.That(tables.Single(t => t.Name == "x_search_index").Excluded).IsTrue();

        var ordered = BackupSchema.OrderForRestore(BackupSchema.Included(db)).Select(t => t.Name).ToList();
        await Assert.That(ordered.IndexOf("x_backup_runs")).IsLessThan(ordered.IndexOf("x_jellyfin_clients"));
        await Assert.That(ordered.IndexOf("x_jellyfin_clients")).IsLessThan(ordered.IndexOf("x_tasks"));
    }

    // ------------------------------------------------------------------
    // helpers
    // ------------------------------------------------------------------

    private static string Token(char type, long value) => type + value.ToString("x31");

    private static HttpClient JellyfinClient(TestWebAppFactory factory, string? token = null)
    {
        var client = factory.CreateClient();
        if (!string.IsNullOrEmpty(token))
            client.DefaultRequestHeaders.TryAddWithoutValidation("X-Emby-Token", token);
        return client;
    }

    private static async Task<(HttpStatusCode Status, JsonElement? Body)> JellyfinLoginAsync(HttpClient client, string username, string password)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/jellyfin/Users/AuthenticateByName")
        {
            Content = JsonContent.Create(new { Username = username, Pw = password }),
        };
        request.Headers.TryAddWithoutValidation("Authorization",
            "MediaBrowser Client=\"Jellyfin Android TV\", Device=\"E2E TV\", DeviceId=\"e2e-device-1\", Version=\"0.16.0\"");
        using var response = await client.SendAsync(request);
        if (!response.IsSuccessStatusCode) return (response.StatusCode, null);
        var body = await ReadJsonAsync(response.Content);
        return (response.StatusCode, body);
    }

    private static async Task<HttpClient> LoginAdminAsync(TestWebAppFactory factory)
    {
        var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "admin" });
        response.EnsureSuccessStatusCode();
        var body = await ReadJsonAsync(response.Content);
        var token = body.GetProperty("data").GetProperty("token").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpContent content)
    {
        using var doc = JsonDocument.Parse(await content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    private static async Task<JsonElement> GetApiAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        return await ReadJsonAsync(response.Content);
    }

    private static async Task<JsonElement> PostApiAsync(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        return await ReadJsonAsync(response.Content);
    }

    private static async Task<JsonElement> GetJellyfinJsonAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        return await ReadJsonAsync(response.Content);
    }

    private static async Task<MediaSeed> SeedMediaAsync(TestWebAppFactory factory)
    {
        var video = System.Text.Encoding.UTF8.GetBytes("fake-mkv-video-bytes-0123456789");
        var poster = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46 };
        const string subtitle = "1\n00:00:01,000 --> 00:00:03,000\nHello subtitle\n";
        await factory.WriteFileAsync("lib/movie.mkv", video);
        await factory.WriteFileAsync("lib/poster.jpg", poster);
        await factory.WriteFileAsync("lib/movie.zh.srt", System.Text.Encoding.UTF8.GetBytes(subtitle));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var now = DateTimeOffset.UtcNow;
        var lib = new MediaLibrary
        {
            Name = "电影库",
            Path = "/test/lib",
            Type = MediaLibraryType.Movie,
            AutoScan = false,
            CreatedBy = 1,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.MediaLibraries.Add(lib);
        await db.SaveChangesAsync();

        var item = new MediaItem
        {
            LibraryId = lib.Id,
            Type = MediaLibraryType.Movie,
            Title = "测试电影",
            Year = 2020,
            Overview = "测试用样本",
            PosterPath = "/test/lib/poster.jpg",
            GenresJson = "[\"剧情\"]",
            Status = MediaItemStatus.Matched,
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
            Size = video.Length,
            DurationSeconds = 120,
            CreatedAt = now,
        };
        db.MediaFiles.Add(file);
        await db.SaveChangesAsync();

        return new MediaSeed(lib.Id, item.Id, file.Id, Token('c', item.Id), Token('d', file.Id), Token('d', file.Id), video, poster);
    }
}
