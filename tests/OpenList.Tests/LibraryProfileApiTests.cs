using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public class LibraryProfileApiTests
{
    [Test]
    public async Task PreviewRunQueryAndRollback()
    {
        await using var factory = new TestWebAppFactory();
        using var client = factory.CreateClient();
        await factory.SeedStorageAsync();
        var password = Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("profileTester", password);

        async Task<JsonElement> Api(string path, object? body = null)
        {
            using var response = body is null ? await client.GetAsync("/api/" + path)
                : await client.PostAsJsonAsync("/api/" + path, body);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (result.GetProperty("code").GetInt32() != 200)
                throw new InvalidOperationException(path + " " + result.GetProperty("message"));
            return result.TryGetProperty("data", out var data) ? data : default;
        }

        using (var response = await client.GetAsync("/api/media/manage/profile/libraries/1/profile"))
            await Assert.That((int)response.StatusCode).IsEqualTo(401);
        var login = await Api("auth/login", new { username = "profileTester", password });
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", login.GetProperty("token").GetString());
        var library = await Api("media/manage/library/libraries", new { name = "Test", path = "/test", type = 2, auto_scan = false });
        var id = library.GetProperty("id").GetInt64();
        var managedPath = $"media/manage/profile/libraries/{id}";
        long firstItemId = 0;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            foreach (var n in new[] { 42, 43 })
            {
                var item = new MediaItem { LibraryId = id, Title = $"Clip{n}", DirectoryPath = $"/test/{n}" };
                db.MediaItems.Add(item);
                await db.SaveChangesAsync();
                if (n == 42) firstItemId = item.Id;
                db.MediaFiles.Add(new MediaFile { ItemId = item.Id, Path = $"/test/{n}/Clip{n}.mp4" });
                await db.SaveChangesAsync();
            }
        }
        var fields = new[]
        {
            new LibraryField("episode", "Episode", "number", "filename", Fallbacks: "folder"),
            new LibraryField("title", "Title", "text", "filename")
        };
        var profile = new { fields, offline = true, revision = 0, sampleCount = 10 };
        await Api(managedPath + "/profile", profile);
        await Assert.That((await Api(managedPath + "/rules"))[0].GetProperty("version").GetInt32()).IsEqualTo(1);
        var preview = await Api(managedPath + "/extract/preview", profile);
        await Assert.That(preview.GetArrayLength()).IsEqualTo(2);
        await Assert.That(preview[0].GetProperty("fields")[0].GetProperty("source").GetString()).IsEqualTo("folder");
        var query = new { library_id = id, filters = new { episode = "42", title = "Clip42" }, sort = "title" };
        async Task<int> Count() => (await Api("media/items/query", query)).GetProperty("total").GetInt32();
        await Assert.That(await Count()).IsEqualTo(0);
        var run = await Api(managedPath + "/extract/run", new { });
        var runPath = "media/manage/profile/extract/runs/" + run.GetProperty("id").GetInt64();
        for (var i = 0; i < 100; i++)
        {
            if ((await Api(managedPath + "/extract/runs"))[0].GetProperty("state").GetString() == "completed") break;
            await Task.Delay(150);
        }
        await Assert.That((await Api(runPath + "/changes")).GetProperty("rows").GetArrayLength()).IsEqualTo(4);
        await Assert.That(await Count()).IsEqualTo(1);
        await Api("media/manage/profile/extract/runs/" + run.GetProperty("id").GetInt64() + "/rollback", new { });
        await Assert.That(await Count()).IsEqualTo(0);
        await Api($"media/manage/profile/items/{firstItemId}/fields", new { key = "episode", value = "99", locked = true });
        using (var oldWrite = await client.PostAsJsonAsync($"/api/media/items/{firstItemId}/fields", new { key = "episode", value = "100", locked = false }))
            await Assert.That((int)oldWrite.StatusCode is 404 or 405).IsTrue();
        var values = await Api($"media/items/{firstItemId}/fields");
        var saved = values.EnumerateArray().Single(x => x.GetProperty("key").GetString() == "episode");
        await Assert.That(saved.GetProperty("value").GetString()).IsEqualTo("99");
        await Assert.That(saved.GetProperty("locked").GetBoolean()).IsTrue();
    }
}
