using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public class MediaManagementMigrationApiTests
{
    [Test]
    public async Task Canonical_Management_Routes_Operate_And_Old_Routes_Are_Retired()
    {
        await using var factory = new TestWebAppFactory();
        using var client = factory.CreateClient();
        await factory.SeedStorageAsync();
        var password = Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("migrationTester", password);

        foreach (var path in new[] { "media/manage/cleanup/orphans", "media/manage/review/queue" })
        {
            using var response = await client.GetAsync("/api/" + path);
            await Assert.That((int)response.StatusCode).IsEqualTo(401);
        }
        using (var response = await client.PostAsJsonAsync("/api/media/manage/tagging/tags", new { name = "qa" }))
            await Assert.That((int)response.StatusCode).IsEqualTo(401);
        using (var response = await client.GetAsync("/api/media/tags"))
            await Assert.That((int)response.StatusCode).IsEqualTo(200);

        async Task<JsonElement> Api(string path, object? body = null)
        {
            using var response = body is null ? await client.GetAsync("/api/" + path)
                : await client.PostAsJsonAsync("/api/" + path, body);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            await Assert.That(result.GetProperty("code").GetInt32()).IsEqualTo(200);
            return result.TryGetProperty("data", out var data) ? data : default;
        }

        var login = await Api("auth/login", new { username = "migrationTester", password });
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", login.GetProperty("token").GetString());
        var library = await Api("media/manage/library/libraries", new { name = "Migration", path = "/test", type = 2, auto_scan = false });
        var libraryId = library.GetProperty("id").GetInt64();
        var managedLibrary = $"media/manage/library/libraries/{libraryId}";
        var oldLibrary = $"media/libraries/{libraryId}";
        await Api(managedLibrary + "/update", new { name = "Migration updated" });

        await Assert.That((await Api(oldLibrary)).GetProperty("name").GetString()).IsEqualTo("Migration updated");
        await Assert.That((await Api(managedLibrary + "/series-folders")).ValueKind).IsEqualTo(JsonValueKind.Array);
        await Assert.That((await Api(managedLibrary + "/scan")).GetProperty("state").GetString()).IsEqualTo("idle");
        await Assert.That((await Api(managedLibrary + "/scan/logs")).ValueKind).IsEqualTo(JsonValueKind.Array);
        foreach (var suffix in new[] { "/series-folders", "/scan", "/scan/logs" })
        {
            using var retired = await client.GetAsync("/api/" + oldLibrary + suffix);
            await Assert.That((int)retired.StatusCode is 404 or 405).IsTrue();
        }
        foreach (var suffix in new[] { "/update", "/delete", "/series-folders", "/scan", "/scan/stop", "/scrape", "/scrape/cancel" })
        {
            using var retired = await client.PostAsJsonAsync("/api/" + oldLibrary + suffix, new { });
            await Assert.That((int)retired.StatusCode is 404 or 405).IsTrue();
        }
        using (var retired = await client.PostAsJsonAsync("/api/media/libraries", new { name = "must-not-create", path = "/test", type = 2 }))
            await Assert.That((int)retired.StatusCode is 404 or 405).IsTrue();
        using (var guest = factory.CreateClient())
        {
            using var scan = await guest.GetAsync("/api/" + managedLibrary + "/scan");
            await Assert.That((int)scan.StatusCode).IsEqualTo(401);
            using var publicList = await guest.GetAsync("/api/media/libraries");
            await Assert.That((int)publicList.StatusCode).IsEqualTo(200);
        }

        long itemId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var item = new MediaItem { LibraryId = libraryId, Title = "Fixture", DirectoryPath = "/test/synthetic",
                Status = MediaItemStatus.Matched, MatchConfidence = 0.25 };
            db.MediaItems.Add(item);
            await db.SaveChangesAsync();
            itemId = item.Id;
        }
        foreach (var path in new[] { "orphans", "duplicates" })
        {
            var payload = await Api($"media/manage/cleanup/{path}?library_id={libraryId}");
            await Assert.That(payload.ValueKind).IsEqualTo(JsonValueKind.Array);
            using var retired = await client.GetAsync($"/api/media/cleanup/{path}?library_id={libraryId}");
            await Assert.That((int)retired.StatusCode).IsEqualTo(404);
        }
        var canonicalReview = await Api("media/manage/review/queue?threshold=0.75");
        using (var oldReview = await client.GetAsync("/api/media/review"))
            await Assert.That((int)oldReview.StatusCode).IsEqualTo(404);
        await Assert.That(canonicalReview.GetProperty("content")[0].GetProperty("id").GetInt64()).IsEqualTo(itemId);

        var corrected = await Api($"media/manage/review/items/{itemId}/correct", new { title = "Manual fixture" });
        await Assert.That(corrected.GetProperty("title").GetString()).IsEqualTo("Manual fixture");
        await Assert.That((await Api("media/manage/review/queue")).GetProperty("total").GetInt32()).IsEqualTo(0);
        var tag = await Api("media/manage/tagging/tags", new { name = "fixture-tag" });
        using (var oldWrite = await client.PostAsJsonAsync("/api/media/tags", new { name = "must-not-create" }))
            await Assert.That((int)oldWrite.StatusCode is 404 or 405).IsTrue();
        var currentTags = await Api("media/tags");
        await Assert.That(currentTags.EnumerateArray().Any(t => t.GetProperty("id").GetInt64() == tag.GetProperty("id").GetInt64())).IsTrue();
        await Assert.That(currentTags.EnumerateArray().Any(t => t.GetProperty("name").GetString() == "must-not-create")).IsFalse();
        await Api($"media/manage/tagging/items/{itemId}/tags", new { tags = new[] { "fixture-tag" } });
        var tags = await Api($"media/items/{itemId}/tags");
        await Assert.That(tags[0].GetProperty("name").GetString()).IsEqualTo("fixture-tag");
        await Api("media/manage/tagging/items/tags/batch", new { item_ids = new[] { itemId }, add = new[] { "extra" }, remove = new[] { "fixture-tag" } });
        await Assert.That((await Api($"media/items/{itemId}/tags"))[0].GetProperty("name").GetString()).IsEqualTo("extra");
    }

    [Test]
    public async Task All_49_Migrated_Management_Routes_Have_No_Legacy_Alias()
    {
        await using var factory = new TestWebAppFactory();
        using var client = factory.CreateClient();
        var endpoints = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .SelectMany(route => (route.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [])
                .Select(method => (Path: "/" + (route.RoutePattern.RawText ?? "").TrimStart('/'), Method: method, Route: route)))
            .ToArray();
        var canonical = endpoints.Where(e => e.Path.StartsWith("/api/media/manage/", StringComparison.Ordinal)).ToArray();
        await Assert.That(canonical.Length).IsEqualTo(49);
        foreach (var entry in canonical)
        {
            var alias = entry.Path;
            foreach (var group in new[] { "association", "profile", "tagging", "library" })
                alias = alias.Replace("/api/media/manage/" + group, "/api/media", StringComparison.Ordinal);
            alias = alias.Replace("/api/media/manage/cleanup", "/api/media/cleanup", StringComparison.Ordinal)
                .Replace("/api/media/manage/review/queue", "/api/media/review", StringComparison.Ordinal)
                .Replace("/api/media/manage/review/", "/api/media/", StringComparison.Ordinal);
            var matches = endpoints.Where(e => e.Path == alias && e.Method == entry.Method).ToArray();
            await Assert.That(matches.Length).IsEqualTo(0);
            await Assert.That(entry.Route.Metadata.GetMetadata<IAllowAnonymous>() is null).IsTrue();
            await Assert.That(entry.Route.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(a => a.Policy == "admin")).IsTrue();
        }
    }
}
