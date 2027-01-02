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

        var organizeLibrary = $"media/manage/organize/libraries/{libraryId}";
        await Assert.That((await Api(organizeLibrary + "/operations")).ValueKind).IsEqualTo(JsonValueKind.Array);
        await Assert.That((await Api(organizeLibrary + "/batches")).ValueKind).IsEqualTo(JsonValueKind.Array);
        await Assert.That((await Api(organizeLibrary + "/trash")).GetProperty("paths").GetArrayLength()).IsEqualTo(0);
        await Assert.That((await Api("media/manage/tasks/scan")).EnumerateArray()
            .Any(t => t.GetProperty("library_id").GetInt64() == libraryId)).IsTrue();
        await Assert.That((await Api("media/manage/tasks/scrape")).EnumerateArray()
            .Any(t => t.GetProperty("library_id").GetInt64() == libraryId)).IsTrue();
        foreach (var path in new[] { oldLibrary + "/operations", oldLibrary + "/trash",
            oldLibrary + "/organize/batches", "media/organize/batches/1", "media/tasks", "media/scrape/tasks" })
        {
            using var retired = await client.GetAsync("/api/" + path);
            await Assert.That((int)retired.StatusCode).IsEqualTo(404);
        }
        foreach (var path in new[] { oldLibrary + "/organize/preview", oldLibrary + "/organize/plan",
            oldLibrary + "/trash", "media/operations/1/apply", "media/organize/batches/1/confirm",
            "media/organize/batches/1/cancel", "media/organize/batches/1/undo",
            "media/tasks/scan:1/cancel", "media/tasks/scan:1/retry" })
        {
            using var retired = await client.PostAsJsonAsync("/api/" + path, new { });
            await Assert.That((int)retired.StatusCode).IsEqualTo(404);
        }
        using (var guest = factory.CreateClient())
        {
            using var schedule = await guest.GetAsync("/api/media/manage/tasks/scrape");
            await Assert.That((int)schedule.StatusCode).IsEqualTo(401);
            using var trash = await guest.GetAsync("/api/" + organizeLibrary + "/trash");
            await Assert.That((int)trash.StatusCode).IsEqualTo(401);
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
    public async Task Scrape_And_Rss_Administration_Use_Canonical_Routes_Without_External_Fetch()
    {
        await using var factory = new TestWebAppFactory();
        using var admin = factory.CreateClient();
        await factory.SeedStorageAsync();
        var password = Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("scrapeRssTester", password);

        async Task<JsonElement> Api(HttpMethod method, string route, object? body = null, int code = 200)
        {
            using var request = new HttpRequestMessage(method, "/api/" + route)
            { Content = body is null ? null : JsonContent.Create(body) };
            using var response = await admin.SendAsync(request);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            await Assert.That(result.GetProperty("code").GetInt32()).IsEqualTo(code);
            return result.TryGetProperty("data", out var data) ? data : default;
        }

        var login = await Api(HttpMethod.Post, "auth/login", new { username = "scrapeRssTester", password });
        admin.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", login.GetProperty("token").GetString());
        var library = await Api(HttpMethod.Post, "media/manage/library/libraries", new
        { name = "Scrape fixture", path = "/test", type = 2, auto_scan = false });
        var libraryId = library.GetProperty("id").GetInt64();
        long itemId, fileId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var item = new MediaItem { LibraryId = libraryId, Title = "Fixture", DirectoryPath = "/test/synthetic" };
            db.MediaItems.Add(item);
            await db.SaveChangesAsync();
            itemId = item.Id;
            var file = new MediaFile { ItemId = itemId, Path = "/test/synthetic/fixture.mp4", ScrapeEnabled = true };
            db.MediaFiles.Add(file);
            await db.SaveChangesAsync();
            fileId = file.Id;
        }

        const string scrape = "media/manage/scrape";
        var fileRoute = $"{scrape}/items/{itemId}/files/{fileId}";
        await Assert.That((await Api(HttpMethod.Get, scrape + "/providers")).ValueKind).IsEqualTo(JsonValueKind.Array);
        await Api(HttpMethod.Post, fileRoute + "/enabled?enabled=false", new { });
        await Api(HttpMethod.Post, $"{scrape}/items/{itemId}/run", new { }, code: 400);
        await Api(HttpMethod.Post, scrape + "/items", new { item_ids = Array.Empty<long>() }, code: 400);
        await Api(HttpMethod.Get, scrape + "/runs/nonexistent", code: 404);
        var readFiles = await Api(HttpMethod.Get, $"media/items/{itemId}/files");
        await Assert.That(readFiles[0].GetProperty("scrape_enabled").GetBoolean()).IsFalse();
        using (var retired = await admin.PostAsJsonAsync($"/api/media/items/{itemId}/files/{fileId}/scrape?enabled=true", new { }))
            await Assert.That((int)retired.StatusCode).IsEqualTo(404);
        await Assert.That((await Api(HttpMethod.Get, $"media/items/{itemId}/files"))[0].GetProperty("scrape_enabled").GetBoolean()).IsFalse();
        await Api(HttpMethod.Post, fileRoute + "/enabled?enabled=true", new { });
        await Assert.That((await Api(HttpMethod.Get, $"media/items/{itemId}/files"))[0].GetProperty("scrape_enabled").GetBoolean()).IsTrue();

        const string subscriptions = "media/manage/rss/subscriptions";
        var sub = await Api(HttpMethod.Post, subscriptions, new
        { name = "Offline RSS fixture", url = "https://feed.example/rss", enabled = false, auto_download = false });
        var subId = sub.GetProperty("id").GetInt64();
        var route = subscriptions + "/" + subId;
        await Assert.That(sub.GetProperty("enabled").GetBoolean()).IsFalse();
        await Assert.That(sub.GetProperty("auto_download").GetBoolean()).IsFalse();
        await Assert.That((await Api(HttpMethod.Get, subscriptions)).EnumerateArray()
            .Any(s => s.GetProperty("id").GetInt64() == subId)).IsTrue();
        await Api(HttpMethod.Put, route, new
        { name = "Updated offline fixture", url = "https://feed.example/rss", enabled = false, auto_download = false });
        await Assert.That((await Api(HttpMethod.Get, route)).GetProperty("name").GetString()).IsEqualTo("Updated offline fixture");
        await Assert.That((await Api(HttpMethod.Get, route + "/candidates")).GetProperty("total").GetInt32()).IsEqualTo(0);
        using (var retired = await admin.DeleteAsync($"/api/media/rss/subscriptions/{subId}"))
            await Assert.That((int)retired.StatusCode).IsEqualTo(404);
        await Assert.That((await Api(HttpMethod.Get, route)).GetProperty("id").GetInt64()).IsEqualTo(subId);
        await Api(HttpMethod.Delete, route);
        await Api(HttpMethod.Get, route, code: 404);

        using var guest = factory.CreateClient();
        foreach (var path in new[] { scrape + "/providers", subscriptions })
        {
            using var denied = await guest.GetAsync("/api/" + path);
            await Assert.That((int)denied.StatusCode).IsEqualTo(401);
        }
    }


    [Test]
    public async Task Governance_Catalog_And_Episode_Routes_Are_Admin_Only_And_Keep_Existing_Semantics()
    {
        await using var factory = new TestWebAppFactory();
        using var admin = factory.CreateClient();
        await factory.SeedStorageAsync();
        var password = Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("catalogMigration", password);
        async Task<JsonElement> Api(string path, object? body = null, int code = 200)
        {
            using var res = body == null ? await admin.GetAsync("/api/" + path)
                : await admin.PostAsJsonAsync("/api/" + path, body);
            res.EnsureSuccessStatusCode();
            var json = await res.Content.ReadFromJsonAsync<JsonElement>();
            await Assert.That(json.GetProperty("code").GetInt32()).IsEqualTo(code);
            return json.TryGetProperty("data", out var data) ? data : default;
        }
        var auth = await Api("auth/login", new { username = "catalogMigration", password });
        admin.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", auth.GetProperty("token").GetString());
        var lib = await Api("media/manage/library/libraries", new { name = "Governance fixture", path = "/test", type = 2, auto_scan = false });
        long libraryId = lib.GetProperty("id").GetInt64(), itemId, targetId, sourceId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var item = new MediaItem { LibraryId = libraryId, Title = "Synthetic fixture", DirectoryPath = "/test/synthetic" };
            var target = new MediaPerson { Name = "Fixture target" };
            var source = new MediaPerson { Name = "Fixture source" };
            db.AddRange(item, target, source);
            await db.SaveChangesAsync();
            (itemId, targetId, sourceId) = (item.Id, target.Id, source.Id);
        }
        const string catalog = "media/manage/catalog";
        await Api(catalog + $"/persons/{targetId}/aliases", new { aliases = new[] { "Alternate name" } });
        await Api(catalog + $"/persons/{targetId}/merge", new { source_id = sourceId });
        var preview = await Api(catalog + "/batch/preview", new { ids = new[] { itemId }, field = "studio", name = "Fixture studio", create = true });
        var token = preview.GetProperty("token").GetGuid();
        await Api(catalog + $"/batch/{token}/confirm", new { });
        await Api(catalog + $"/batch/{token}/undo", new { });
        await Api(catalog + "/search/rebuild", new { });
        var episode = $"media/manage/episode/items/{itemId}";
        await Assert.That((await Api(episode + "/gaps")).GetArrayLength()).IsEqualTo(0);
        await Assert.That((await Api(episode + "/episode-downloads")).GetArrayLength()).IsEqualTo(0);
        await Api(episode + "/episode-resources?season=1&episode=1&q=fixture", code: 409);
        await Api(episode + "/episode-downloads", new { resourceRef = "unissued", tool = "test", requestId = Guid.NewGuid().ToString() }, code: 409);
        var governance = $"media/manage/governance/libraries/{libraryId}/issues";
        await Assert.That((await Api(governance)).ValueKind).IsEqualTo(JsonValueKind.Array);
        using var guest = factory.CreateClient();
        foreach (var endpoint in new[] { episode + "/gaps", episode + "/episode-downloads", governance })
        {
            using var response = await guest.GetAsync("/api/" + endpoint);
            await Assert.That((int)response.StatusCode).IsEqualTo(401);
        }
        using (var response = await guest.PostAsJsonAsync("/api/" + catalog + "/search/rebuild", new { }))
            await Assert.That((int)response.StatusCode).IsEqualTo(401);
        foreach (var endpoint in new[] { $"media/items/{itemId}/gaps", $"media/items/{itemId}/episode-downloads", $"media/libraries/{libraryId}/issues" })
        {
            using var response = await admin.GetAsync("/api/" + endpoint);
            await Assert.That((int)response.StatusCode).IsEqualTo(404);
        }
        foreach (var endpoint in new[] { $"media/persons/{targetId}/aliases", $"media/persons/{targetId}/merge",
            "media/catalog/batch/preview", "media/search/rebuild", $"media/items/{itemId}/suggested-tag" })
        {
            using var response = await admin.PostAsJsonAsync("/api/" + endpoint, new { });
            await Assert.That((int)response.StatusCode).IsEqualTo(404);
        }
    }

    [Test]
    public async Task All_Registered_Management_Routes_Have_No_Legacy_Alias_And_Appropriate_Authorization()
    {
        var previous = Environment.GetEnvironmentVariable("OPENLIST_JELLYFIN");
        try
        {
            foreach (var jellyfinRegistered in new[] { false, true })
            {
                Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN", jellyfinRegistered ? "1" : null);
                await AssertCurrentManagementRoutes(jellyfinRegistered);
            }
        }
        finally { Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN", previous); }
    }

    private static async Task AssertCurrentManagementRoutes(bool jellyfinRegistered)
    {
        await using var factory = new TestWebAppFactory();
        using var client = factory.CreateClient();
        var endpoints = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .SelectMany(route => (route.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [])
                .Select(method => (Path: "/" + (route.RoutePattern.RawText ?? "").TrimStart('/'), Method: method, Route: route)))
            .ToArray();
        var canonical = endpoints.Where(e => e.Path.StartsWith("/api/media/manage/", StringComparison.Ordinal)).ToArray();
        // 229 administrator routes: the previous 226 plus exactly three
        // independently gated standalone administrator poster-read actions.
        // Optional Jellyfin pairing still adds two account-scoped actions;
        // no standalone reader/B2/provider production route is inherited.
        const string pairing = "/api/media/manage/client/jellyfin/protected/pair/";
        var consumerPairing = canonical.Where(e => e.Path.StartsWith(pairing, StringComparison.Ordinal)).ToArray();
        await Assert.That(canonical.Length).IsEqualTo(jellyfinRegistered ? 231 : 229);
        await Assert.That(consumerPairing.Length).IsEqualTo(jellyfinRegistered ? 2 : 0);
        const string standalone="/api/media/manage/standalone-works";
        var standaloneRoutes=canonical.Where(e=>e.Path.StartsWith(standalone+"/",StringComparison.Ordinal)).ToArray();
        await Assert.That(standaloneRoutes.Length).IsEqualTo(11);
        foreach(var (path,method) in new[]{("/capability","GET"),("/libraries","GET"),("/libraries/{libraryId:long}","GET"),("/libraries/{libraryId:long}/preview","POST"),("/libraries/{libraryId:long}/confirm","POST"),("/libraries/{libraryId:long}/works/{itemId:long}/metadata/preview","POST"),("/libraries/{libraryId:long}/works/{itemId:long}/metadata/confirm","POST"),("/libraries/{libraryId:long}/works/{itemId:long}/metadata/history","GET")})
            await Assert.That(standaloneRoutes.Count(e=>e.Path==standalone+path&&e.Method==method)).IsEqualTo(1);
        var posterRoutes=standaloneRoutes.Where(e=>e.Path.StartsWith(standalone+"/poster-read/",StringComparison.Ordinal) ||
            e.Path.Contains("/metadata/poster-read/",StringComparison.Ordinal)).ToArray();
        await Assert.That(posterRoutes.Length).IsEqualTo(3);
        foreach(var (path,method) in new[]{("/poster-read/capability","GET"),
            ("/libraries/{libraryId:long}/works/{itemId:long}/metadata/poster-read/prepare","POST"),
            ("/libraries/{libraryId:long}/works/{itemId:long}/metadata/poster-read/confirm","POST")})
        {
            var exact=posterRoutes.Where(e=>e.Path==standalone+path&&e.Method==method).ToArray();
            await Assert.That(exact.Length).IsEqualTo(1);
            await Assert.That(exact[0].Route.Metadata.GetMetadata<Microsoft.AspNetCore.Cors.DisableCorsAttribute>()).IsNotNull();
            await Assert.That(exact[0].Route.Metadata.GetMetadata<IAllowAnonymous>()).IsNull();
            await Assert.That(exact[0].Route.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(a=>a.Policy=="admin")).IsTrue();
        }
        const string standaloneMetadata="/api/media/manage/standalone-metadata";
        var metadataRoutes=canonical.Where(e=>e.Path.StartsWith(standaloneMetadata+"/",StringComparison.Ordinal)).ToArray();
        await Assert.That(metadataRoutes.Length).IsEqualTo(3);
        foreach(var (path,method) in new[]{("/capability","GET"),("/libraries/{libraryId:long}/works/{itemId:long}/readers","GET"),("/libraries/{libraryId:long}/works/{itemId:long}/grant","POST")})
            await Assert.That(metadataRoutes.Count(e=>e.Path==standaloneMetadata+path&&e.Method==method)).IsEqualTo(1);
        const string standaloneRead="/api/media/standalone-metadata";
        var metadataReads=endpoints.Where(e=>e.Path.StartsWith(standaloneRead+"/",StringComparison.Ordinal)).ToArray();
        await Assert.That(metadataReads.Length).IsEqualTo(2);
        await Assert.That(metadataReads.All(e=>e.Method=="GET")).IsTrue();
        foreach (var path in new[] { "/libraries/{libraryId:long}/works", "/libraries/{libraryId:long}/works/{itemId:long}" })
            await Assert.That(metadataReads.Count(e => e.Path == standaloneRead + path && e.Method == "GET")).IsEqualTo(1);
        foreach (var entry in metadataReads)
        {
            await Assert.That(entry.Route.Metadata.GetMetadata<IAllowAnonymous>() is null).IsTrue();
            var authorization = entry.Route.Metadata.GetOrderedMetadata<IAuthorizeData>();
            await Assert.That(authorization.Any()).IsTrue();
            await Assert.That(authorization.Any(a => a.Policy == "admin")).IsFalse();
        }
        const string graph = "/api/media/manage/works/{id:long}/resource-graph";
        const string intake = "/api/media/manage/resource-intake";
        var expectedGraphRoutes = new (string Path, string Method)[]
        {
            (graph + "/", "GET"), (graph + "/association/preview", "POST"),
            (graph + "/association/confirm", "POST"), (graph + "/membership-targets", "GET"),
            (graph + "/memberships/preview", "POST"), (graph + "/memberships/confirm", "POST"),
            (graph + "/ownership/transfer/preview", "POST"), (graph + "/ownership/transfer/confirm", "POST"),
            (graph + "/identity/seal/preview", "POST"), (graph + "/identity/seal/confirm", "POST"),
            (graph + "/identity/rebind/preview", "POST"), (graph + "/identity/rebind/confirm", "POST"),
            (graph + "/identity/directory-rebind/preview", "POST"), (graph + "/identity/directory-rebind/confirm", "POST"),
            (intake + "/status", "GET"), (intake + "/libraries/{id:long}/completed-downloads", "GET"),
            (intake + "/libraries/{id:long}/preview", "POST"), (intake + "/libraries/{id:long}/review", "POST"),
            (intake + "/plugin-download/status", "GET"), (intake + "/plugin-download/review-status", "GET"), (intake + "/libraries/{id:long}/plugin-download/preview", "POST"), (intake + "/libraries/{id:long}/plugin-download/confirm", "POST"), (intake + "/libraries/{id:long}/plugin-download/admission/preview", "POST"), (intake + "/libraries/{id:long}/plugin-download/admission/confirm", "POST"),
            (intake + "/libraries/{id:long}/queue", "GET"), (intake + "/libraries/{id:long}/queue/enqueue", "POST"),
            (intake + "/libraries/{id:long}/queue/{queueId:long}/targets", "GET"),
            (intake + "/libraries/{id:long}/queue/decision/preview", "POST"), (intake + "/libraries/{id:long}/queue/decision/confirm", "POST"),
            (intake + "/libraries/{id:long}/event-reviews", "GET"),
            (intake + "/libraries/{id:long}/queue/{queueId:long}/event-review/preview", "POST"),
            (intake + "/libraries/{id:long}/queue/{queueId:long}/event-review/confirm", "POST"),
            (intake + "/libraries/{id:long}/queue/{queueId:long}/event-review/history", "POST"),
            (intake + "/libraries/{id:long}/queue/{queueId:long}/event-proposal/preview", "POST"),
            (intake + "/libraries/{id:long}/queue/{queueId:long}/event-proposal/confirm", "POST"),
            (intake + "/libraries/{id:long}/queue/{queueId:long}/event-proposal/history", "POST")
        };
        var graphRoutes = canonical.Where(e => e.Path.StartsWith(graph, StringComparison.Ordinal) ||
            e.Path.StartsWith(intake + "/", StringComparison.Ordinal)).ToArray();
        await Assert.That(graphRoutes.Length).IsEqualTo(expectedGraphRoutes.Length);
        foreach (var expected in expectedGraphRoutes)
            await Assert.That(graphRoutes.Count(e => e.Path == expected.Path && e.Method == expected.Method)).IsEqualTo(1);
        var primaryRoutes = new (string Path, string Method)[]
        {
            ("/api/media/manage/library/{library:long}/primary-metadata-policy", "GET"),
            ("/api/media/manage/library/{library:long}/primary-metadata-policy", "PUT"),
            ("/api/media/manage/works/{id:long}/scrape/preview", "POST"),
            ("/api/media/manage/works/{id:long}/scrape/apply", "POST"),
            ("/api/media/manage/works/{id:long}/scrape/refresh", "POST"),
            ("/api/media/manage/works/{id:long}/metadata-history", "GET"),
            ("/api/media/manage/works/{id:long}/metadata-asset/{kind}", "GET"),
            ("/api/media/manage/works/{id:long}/sync", "GET"),
            ("/api/media/manage/sync/tasks", "GET"),
            ("/api/media/manage/works/{id:long}/sync/target", "POST"),
            ("/api/media/manage/sync/{id:guid}/resolve", "POST"),
        };
        var readerGrantRoutes = new (string Path, string Method)[] { ("/api/media/manage/resource-graph/reader-grants/", "GET"), ("/api/media/manage/resource-graph/reader-grants/", "POST"), ("/api/media/manage/resource-graph/reader-grants/works", "GET") };
        foreach (var expected in primaryRoutes.Concat(readerGrantRoutes))
            await Assert.That(canonical.Count(e => e.Path == expected.Path && e.Method == expected.Method)).IsEqualTo(1);
        if (jellyfinRegistered)
        {
            await Assert.That(consumerPairing.Any(e => e.Path == pairing + "confirm" && e.Method == "POST")).IsTrue();
            await Assert.That(consumerPairing.Any(e => e.Path == pairing + "revoke" && e.Method == "POST")).IsTrue();
        }
        foreach (var entry in canonical)
        {
            var alias = entry.Path;
            var isConsumerPairing = entry.Path.StartsWith(pairing, StringComparison.Ordinal);
            if (isConsumerPairing) alias = entry.Path.Replace("/api/media/manage/client/", "/api/media/client/", StringComparison.Ordinal);
            // Standalone management actions have no non-admin counterpart.
            // The separately enumerated two S2 reader routes are different
            // concrete paths; stripping /manage/ must not expose these actions.
            if (entry.Path.StartsWith(standalone + "/", StringComparison.Ordinal) ||
                entry.Path.StartsWith(standaloneMetadata + "/", StringComparison.Ordinal))
                alias = entry.Path.Replace("/api/media/manage/", "/api/media/", StringComparison.Ordinal);
            if (primaryRoutes.Concat(readerGrantRoutes).Any(e => e.Path == entry.Path && e.Method == entry.Method) || entry.Path.StartsWith(graph, StringComparison.Ordinal) || entry.Path.StartsWith(intake + "/", StringComparison.Ordinal))
                alias = entry.Path.Replace("/api/media/manage/", "/api/media/", StringComparison.Ordinal);
            foreach (var group in new[] { "association", "profile", "tagging", "library", "episode", "governance", "catalog" })
                alias = alias.Replace("/api/media/manage/" + group, "/api/media", StringComparison.Ordinal);
            alias = alias.Replace("/api/media/manage/cleanup", "/api/media/cleanup", StringComparison.Ordinal)
                .Replace("/api/media/manage/review/queue", "/api/media/review", StringComparison.Ordinal)
                .Replace("/api/media/manage/review/", "/api/media/", StringComparison.Ordinal);
            const string organize = "/api/media/manage/organize";
            const string tasks = "/api/media/manage/tasks";
            if (entry.Path.StartsWith(organize + "/libraries/", StringComparison.Ordinal))
            {
                alias = entry.Path.Replace(organize, "/api/media", StringComparison.Ordinal);
                if (alias.EndsWith("/preview", StringComparison.Ordinal) || alias.EndsWith("/plan", StringComparison.Ordinal)
                    || alias.EndsWith("/batches", StringComparison.Ordinal))
                    alias = alias.Insert(alias.LastIndexOf('/'), "/organize");
            }
            else if (entry.Path.StartsWith(organize + "/batches/", StringComparison.Ordinal))
                alias = entry.Path.Replace(organize, "/api/media/organize", StringComparison.Ordinal);
            else if (entry.Path.StartsWith(organize + "/operations/", StringComparison.Ordinal))
                alias = entry.Path.Replace(organize, "/api/media", StringComparison.Ordinal);
            else if (entry.Path.StartsWith(tasks + "/", StringComparison.Ordinal))
                alias = entry.Path switch
                {
                    tasks + "/scan" => "/api/media/tasks",
                    tasks + "/scrape" => "/api/media/scrape/tasks",
                    _ => entry.Path.Replace(tasks, "/api/media/tasks", StringComparison.Ordinal),
                };
            const string scrape = "/api/media/manage/scrape";
            const string rss = "/api/media/manage/rss";
            if (entry.Path.StartsWith(scrape + "/", StringComparison.Ordinal))
            {
                alias = entry.Path.StartsWith(scrape + "/items", StringComparison.Ordinal)
                    ? entry.Path.Replace(scrape, "/api/media", StringComparison.Ordinal)
                    : entry.Path.Replace(scrape, "/api/media/scrape", StringComparison.Ordinal);
                if (alias == "/api/media/items")
                    alias += "/scrape";
                else if (alias.EndsWith("/enabled", StringComparison.Ordinal))
                    alias = alias[..^"/enabled".Length] + "/scrape";
                else if (alias.EndsWith("/run", StringComparison.Ordinal))
                    alias = alias[..^"/run".Length] + (alias.Contains("/files/", StringComparison.Ordinal) ? "/scrape/run" : "/scrape");
            }
            else if (entry.Path.StartsWith(rss + "/", StringComparison.Ordinal))
                alias = entry.Path.Replace(rss, "/api/media/rss", StringComparison.Ordinal);
            if (entry.Path.StartsWith("/api/media/manage/catalog/batch/", StringComparison.Ordinal))
                alias = entry.Path.Replace("/api/media/manage/catalog", "/api/media/catalog", StringComparison.Ordinal);
            if (entry.Path.StartsWith("/api/media/manage/content-grade/", StringComparison.Ordinal))
                alias = entry.Path.Replace("/api/media/manage/content-grade", "/api/media/content-grade", StringComparison.Ordinal);
            await Assert.That(alias).IsNotEqualTo(entry.Path);
            var matches = endpoints.Where(e => e.Path == alias && e.Method == entry.Method).ToArray();
            await Assert.That(matches.Length).IsEqualTo(0);
            await Assert.That(entry.Route.Metadata.GetMetadata<IAllowAnonymous>() is null).IsTrue();
            var authorization = entry.Route.Metadata.GetOrderedMetadata<IAuthorizeData>();
            // Pairing uses current authenticated account and independent proof/gates, not site-admin privilege.
            if (isConsumerPairing)
            {
                await Assert.That(authorization.Any()).IsTrue();
                await Assert.That(authorization.Any(a => a.Policy == "admin")).IsFalse();
            }
            else await Assert.That(authorization.Any(a => a.Policy == "admin")).IsTrue();
        }
    }
}
