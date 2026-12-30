using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class MediaRootReadScopeTests
{
    [Test]
    public async Task Reserved_And_Disabled_Roots_Cannot_Leak_Through_Catalog_Or_Byte_Endpoints()
    {
        await using var factory = new TestWebAppFactory();
        using var client = factory.CreateClient();
        await factory.SetSettingAsync("media_guest_access", "true");
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("primary/safe/safe.mp4", [1,2,3]);
        await factory.WriteFileAsync("primary/disabled/old.mp4", [7,8,9]);
        await factory.WriteFileAsync("extra/old.mp4", [9,8,7,6]);
        await factory.WriteFileAsync("extra/old.srt", [1,2]);
        await factory.WriteFileAsync("extra/old.danmaku.xml", [1,2]);
        await factory.WriteFileAsync("extra/old.jpg", [5,6,7]);
        await factory.WriteFileAsync("extra-other/normal.mp4", [4,5]);
        var pass = Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("rootReadTester", pass);
        using var admin = factory.CreateClient();
        using (var login = await admin.PostAsJsonAsync("/api/auth/login", new {username="rootReadTester", password=pass}))
        {
            var body = await login.Content.ReadFromJsonAsync<JsonElement>();
            admin.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", body.GetProperty("data").GetProperty("token").GetString());
        }

        long safeId, hiddenId, disabledId, prefixId, mixedId, hiddenFile, safeFile;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var main = new MediaLibrary { Name="Main", Path="/test/primary", Type=MediaLibraryType.Mixed };
            var adjacent = new MediaLibrary { Name="Adjacent", Path="/test/extra-other", Type=MediaLibraryType.Mixed };
            db.MediaLibraries.AddRange(main, adjacent);
            await db.SaveChangesAsync();
            // A partial reservation and stale imported records simulate inconsistent
            // historical data without using the normal (conflict-rejecting) API.
            db.MediaLibraryRootDrafts.Add(new() {LibraryId=main.Id, Path="/test/extra", ReservedAt=DateTimeOffset.UtcNow, ReservationVersion=1});
            db.Storages.Add(new Storage {MountPath="/test/primary/disabled", Driver="Local", Disabled=true, Addition="{}"});
            var safe = new MediaItem {LibraryId=main.Id, Title="Safe", DirectoryPath="/test/primary/safe", PosterPath="/test/extra/old.jpg"};
            var hidden = new MediaItem {LibraryId=main.Id, Title="Hidden historical", DirectoryPath="/test/EXTRA"};
            var disabled = new MediaItem {LibraryId=main.Id, Title="Disabled historical", DirectoryPath="/test/primary/disabled"};
            var prefix = new MediaItem {LibraryId=adjacent.Id, Title="Prefix safe", DirectoryPath="/test/extra-other"};
            var mixed = new MediaItem {LibraryId=main.Id, Title="Only reserved file", DirectoryPath="/test/primary/mixed"};
            db.MediaItems.AddRange(safe, hidden, disabled, prefix, mixed);
            await db.SaveChangesAsync();
            var good = new MediaFile {ItemId=safe.Id, Path="/test/primary/safe/safe.mp4", Size=3};
            var stale = new MediaFile {ItemId=safe.Id, Path="/test/extra/old.mp4", Size=4};
            db.MediaFiles.AddRange(good, stale,
                new MediaFile {ItemId=hidden.Id, Path="/test/EXTRA/hidden.mp4", Size=4},
                new MediaFile {ItemId=disabled.Id, Path="/test/primary/disabled/old.mp4", Size=3},
                new MediaFile {ItemId=prefix.Id, Path="/test/extra-other/normal.mp4", Size=2},
                new MediaFile {ItemId=mixed.Id, Path="/test/extra/mixed.mp4", Size=4});
            await db.SaveChangesAsync();
            (safeId, hiddenId, disabledId, prefixId, mixedId, hiddenFile, safeFile) = (safe.Id, hidden.Id, disabled.Id, prefix.Id, mixed.Id, stale.Id, good.Id);
            db.FilterMediaDisplay = true;
            var files = await db.MediaFiles.AsNoTracking().OrderBy(x=>x.Id).Select(x=>x.Path).ToArrayAsync();
            await Assert.That(files.Length).IsEqualTo(3);
            var titles = await db.MediaItems.AsNoTracking().OrderBy(x=>x.Title).Select(x=>x.Title).ToArrayAsync();
            await Assert.That(string.Join(",", titles)).IsEqualTo("Disabled historical,Prefix safe,Safe");
            db.FilterMediaDisplay = false;
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(6);
            await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(5);
        }
        async Task<JsonElement> Query(HttpClient c, string path, object? body = null, int code = 200)
        {
            using var res = body == null ? await c.GetAsync("/api/media/" + path) : await c.PostAsJsonAsync("/api/media/" + path,body);
            res.EnsureSuccessStatusCode();
            var json = await res.Content.ReadFromJsonAsync<JsonElement>();
            await Assert.That(json.GetProperty("code").GetInt32()).IsEqualTo(code);
            return json.TryGetProperty("data", out var data) ? data : default;
        }
        foreach (var c in new[] {client, admin})
        {
            var result = await Query(c,"items");
            await Assert.That(result.GetProperty("total").GetInt32()).IsEqualTo(3);
            await Query(c,$"items/{hiddenId}",code:404);
            await Query(c,$"items/{mixedId}",code:404);
            var safe = await Query(c,$"items/{safeId}/files");
            await Assert.That(safe.GetArrayLength()).IsEqualTo(1);
            await Assert.That(safe[0].GetProperty("id").GetInt64()).IsEqualTo(safeFile);
            await Assert.That((await Query(c,$"items/{disabledId}/files")).GetArrayLength()).IsEqualTo(0);
            await Assert.That((await Query(c,$"items/{prefixId}/files")).GetArrayLength()).IsEqualTo(1);
            foreach (var pair in new[]{(safeId,"/test/extra/old.mp4"),(disabledId,"/test/primary/disabled/old.mp4")})
            {
                var url=$"/api/media/items/{pair.Item1}/stream?file={Uri.EscapeDataString(pair.Item2)}";
                using var get = await c.GetAsync(url);
                await Assert.That(get.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
                using var req = new HttpRequestMessage(HttpMethod.Head,url);
                using var head = await c.SendAsync(req);
                await Assert.That(head.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            }
            using var image = await c.GetAsync($"/api/media/items/{safeId}/image");
            await Assert.That(image.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            var locate=await Query(c,"playback/locate",new {path="/test/extra/old.mp4"});
            await Assert.That(locate.TryGetProperty("itemId",out var id) && id.ValueKind == JsonValueKind.Number && id.GetInt64()>0).IsFalse();
            using var stream = await c.GetAsync($"/api/media/items/{safeId}/stream?file={Uri.EscapeDataString("/test/primary/safe/safe.mp4")}");
            await Assert.That(stream.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That((await stream.Content.ReadAsByteArrayAsync()).SequenceEqual(new byte[]{1,2,3})).IsTrue();
            var subs=await Query(c,$"items/{safeId}/subtitles");
            await Assert.That(subs.GetArrayLength()).IsEqualTo(0);
            var dan=await Query(c,$"items/{safeId}/danmaku");
            await Assert.That(dan.GetArrayLength()).IsEqualTo(0);
        }
        using (var denied=await admin.PostAsJsonAsync("/api/media/playback/resolve",new {itemId=safeId,fileId=hiddenFile}))
            await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await using var verify=factory.Services.CreateAsyncScope();
        var finalDb=verify.ServiceProvider.GetRequiredService<OpenListDbContext>();
        await Assert.That(await finalDb.MediaFiles.CountAsync()).IsEqualTo(6);
        await Assert.That((await File.ReadAllBytesAsync(factory.ResolvePath("extra/old.mp4"))).SequenceEqual(new byte[]{9,8,7,6})).IsTrue();
    }
}
