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
    public async Task Canonical_And_Legacy_Management_Routes_Share_Contracts()
    {
        await using var factory = new TestWebAppFactory();
        using var client = factory.CreateClient();
        await factory.SeedStorageAsync();
        var password = Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("migrationTester", password);

        foreach (var path in new[] { "media/manage/cleanup/orphans", "media/cleanup/orphans",
            "media/manage/review/queue", "media/review" })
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
        var library = await Api("media/libraries", new { name = "Migration", path = "/test", type = 2, auto_scan = false });
        var libraryId = library.GetProperty("id").GetInt64();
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
            var oldPayload = await Api($"media/cleanup/{path}?library_id={libraryId}");
            var newPayload = await Api($"media/manage/cleanup/{path}?library_id={libraryId}");
            await Assert.That(newPayload.GetRawText()).IsEqualTo(oldPayload.GetRawText());
        }
        var legacyReview = await Api("media/review?threshold=0.75");
        var canonicalReview = await Api("media/manage/review/queue?threshold=0.75");
        await Assert.That(canonicalReview.GetRawText()).IsEqualTo(legacyReview.GetRawText());
        await Assert.That(canonicalReview.GetProperty("content")[0].GetProperty("id").GetInt64()).IsEqualTo(itemId);

        var corrected = await Api($"media/manage/review/items/{itemId}/correct", new { title = "Manual fixture" });
        await Assert.That(corrected.GetProperty("title").GetString()).IsEqualTo("Manual fixture");
        await Assert.That((await Api("media/review")).GetProperty("total").GetInt32()).IsEqualTo(0);
        var tag = await Api("media/manage/tagging/tags", new { name = "fixture-tag" });
        var sameTag = await Api("media/tags", new { name = "fixture-tag" });
        await Assert.That(tag.GetProperty("id").GetInt64()).IsEqualTo(sameTag.GetProperty("id").GetInt64());
        await Api($"media/manage/tagging/items/{itemId}/tags", new { tags = new[] { "fixture-tag" } });
        var tags = await Api($"media/items/{itemId}/tags");
        await Assert.That(tags[0].GetProperty("name").GetString()).IsEqualTo("fixture-tag");
        await Api("media/manage/tagging/items/tags/batch", new { item_ids = new[] { itemId }, add = new[] { "extra" }, remove = new[] { "fixture-tag" } });
        await Assert.That((await Api($"media/items/{itemId}/tags"))[0].GetProperty("name").GetString()).IsEqualTo("extra");
    }

    [Test]
    public async Task All_Migrated_Management_Routes_Have_Exactly_One_Legacy_Alias()
    {
        await using var factory = new TestWebAppFactory();
        using var client = factory.CreateClient();
        var endpoints = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .SelectMany(route => (route.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [])
                .Select(method => (Path: "/" + (route.RoutePattern.RawText ?? "").TrimStart('/'), Method: method, Route: route)))
            .ToArray();
        var canonical = endpoints.Where(e => e.Path.StartsWith("/api/media/manage/", StringComparison.Ordinal)).ToArray();
        await Assert.That(canonical.Length).IsEqualTo(36);
        foreach (var entry in canonical)
        {
            var alias = entry.Path;
            foreach (var group in new[] { "association", "profile", "tagging" })
                alias = alias.Replace("/api/media/manage/" + group, "/api/media", StringComparison.Ordinal);
            alias = alias.Replace("/api/media/manage/cleanup", "/api/media/cleanup", StringComparison.Ordinal)
                .Replace("/api/media/manage/review/queue", "/api/media/review", StringComparison.Ordinal)
                .Replace("/api/media/manage/review/", "/api/media/", StringComparison.Ordinal);
            var matches = endpoints.Where(e => e.Path == alias && e.Method == entry.Method).ToArray();
            await Assert.That(matches.Length).IsEqualTo(1);
            await Assert.That(entry.Route.Metadata.GetMetadata<IAllowAnonymous>() is null).IsTrue();
            await Assert.That(entry.Route.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(a => a.Policy == "admin")).IsTrue();
            await Assert.That(matches[0].Route.Metadata.GetMetadata<IAllowAnonymous>() is null).IsTrue();
        }
    }
}
