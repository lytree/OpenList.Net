using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Endpoints;
using OpenList.Media.Services;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class StandaloneManualMetadataApiTests
{
    private const string Path = "media/manage/standalone-works";
    private static async Task<JsonElement> Api(HttpClient client, string path, object? body = null, int code = 200)
    {
        using var response = body == null ? await client.GetAsync("/api/" + path) : await client.PostAsJsonAsync("/api/" + path, body);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        if ((int)response.StatusCode != 200 || json.GetProperty("code").GetInt32() != code)
            throw new InvalidOperationException("Unexpected response for " + path + ": " + response.StatusCode + " " + json);
        return json.TryGetProperty("data", out var data) ? data : default;
    }

    private static async Task Login(HttpClient client)
    {
        var login = await Api(client, "auth/login", new { username = "admin", password = "admin" });
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", login.GetProperty("token").GetString());
    }

    [Test]
    public async Task Default_primary_gate_denies_manual_mutation()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = new TestWebAppFactory();
        if (database.IsPostgres) factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient();
        await database.VerifyHostAsync(factory, admin);
        await Login(admin);
        await Assert.That((await Api(admin, Path + "/capability")).GetProperty("manualMetadataEnabled").GetBoolean()).IsFalse();
        await Api(admin, Path + "/libraries/1/works/1/metadata/history", code:403);
        await Api(admin, Path + "/libraries/1/works/1/metadata/preview", new { expectedRevision = 1, title = "Synthetic", year = 2026 }, 403);
    }

    [Test]
    public async Task Real_manual_edit_preserves_identity_owner_and_initial_history_and_offline_invalidates_preview()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = new TestWebAppFactory(false, s =>
        {
            s.Replace(ServiceDescriptor.Singleton(new StandaloneWorkRuntime(true, 1)));
            s.Replace(ServiceDescriptor.Singleton(new PrimaryMetadataRuntime(true)));
            s.AddSingleton(new GlobalTokenEpoch(null));
        });
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient();
        await database.VerifyHostAsync(factory, admin);
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("manual-standalone/ordinary.txt", [1, 2, 3]);
        await Login(admin);
        await Assert.That((await Api(admin, Path + "/capability")).GetProperty("manualMetadataEnabled").GetBoolean()).IsTrue();
        var lib = await Api(admin, "media/manage/library/libraries", new { name = "Synthetic manual metadata", path = "/test/manual-standalone", type = 2, auto_scan = false, @private = true });
        var libraryId = lib.GetProperty("id").GetInt64();
        var path = Path + "/libraries/" + libraryId;
        var createdPreview = await Api(admin, path + "/preview", new { title = "Original synthetic title", type = 0, year = 2025, overview = "Initial description" });
        var createCommand = new { previewId = createdPreview.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() };
        var created = await Api(admin, path + "/confirm", createCommand);
        var itemId = created.GetProperty("result").GetProperty("itemId").GetInt64();
        var edit = path + "/works/" + itemId + "/metadata";
        async Task<JsonElement> ReadHistory() => await Api(admin, edit + "/history");
        var initial = await ReadHistory();
        await Assert.That(initial.GetProperty("creation").GetProperty("title").GetString()).IsEqualTo("Original synthetic title");
        await Assert.That(initial.GetProperty("fields").GetProperty("title").GetString()).IsEqualTo("manual");
        await Assert.That(initial.GetProperty("fields").GetProperty("year").GetString()).IsEqualTo("manual");
        await Assert.That(initial.GetProperty("fields").TryGetProperty("original_title", out _)).IsFalse();
        await Assert.That(initial.GetProperty("revisions").GetArrayLength()).IsEqualTo(0);
        await Api(admin, edit + "/preview", new { expectedRevision = 99, title = "stale", overview = "Synthetic" }, 409);
        var preview = await Api(admin, edit + "/preview", new { expectedRevision = 1, title = "Corrected synthetic title", originalTitle = "Manual original name", year = (int?)null, overview = "Initial description" });
        await Assert.That(preview.GetProperty("current").GetProperty("title").GetString()).IsEqualTo("Original synthetic title");
        await Assert.That(preview.GetProperty("proposed").GetProperty("year").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(preview.GetProperty("fileCount").GetInt32()).IsEqualTo(0);
        var command = new { previewId = preview.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() };
        var result = await Api(admin, edit + "/confirm", command);
        await Assert.That(result.GetProperty("work").GetProperty("itemId").GetInt64()).IsEqualTo(itemId);
        await Assert.That(result.GetProperty("work").GetProperty("revision").GetInt64()).IsEqualTo(2L);
        await Assert.That(result.GetProperty("historyRevision").GetInt64()).IsEqualTo(1L);
        var replay = await Api(admin, edit + "/confirm", command);
        await Assert.That(replay.GetProperty("historyRevision").GetInt64()).IsEqualTo(1L);
        await Api(admin, edit + "/confirm", new { previewId = command.previewId, requestId = Guid.NewGuid() }, 409);
        var history = await ReadHistory();
        await Assert.That(history.GetProperty("creation").GetProperty("title").GetString()).IsEqualTo("Original synthetic title");
        await Assert.That(history.GetProperty("revisions").GetArrayLength()).IsEqualTo(1);
        var row = history.GetProperty("revisions")[0];
        await Assert.That(row.GetProperty("title").GetString()).IsEqualTo("Corrected synthetic title");
        await Assert.That(row.GetProperty("year").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(row.GetProperty("fieldOwners").GetProperty("year").GetString()).IsEqualTo("manual");
        await Assert.That(row.GetProperty("fieldOwners").GetProperty("original_title").GetString()).IsEqualTo("manual");

        // A real isolated profile state change invalidates a preview and
        // excludes the library from both creation and manual history.
        var stale = await Api(admin, edit + "/preview", new { expectedRevision = 2, title = "must not auto apply", overview = "Synthetic offline check" });
        var staleId = stale.GetProperty("previewId").GetGuid();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            db.Add(new LibraryProfile { LibraryId = libraryId, Offline = true, Revision = 1 });
            await db.SaveChangesAsync();
        }
        await Assert.That((await Api(admin, Path + "/libraries")).GetProperty("libraries").GetArrayLength()).IsEqualTo(0);
        await Api(admin, path + "/preview", new { title = "not eligible", type = 0 }, 404);
        await Api(admin, edit + "/history", code:404);
        await Api(admin, edit + "/confirm", new { previewId = staleId, requestId = Guid.NewGuid() }, 404);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.Set<LibraryProfile>().Where(p => p.LibraryId == libraryId).ExecuteUpdateAsync(s => s.SetProperty(p => p.Offline, false).SetProperty(p => p.Revision, p => p.Revision + 1));
        }
        await Api(admin, edit + "/confirm", new { previewId = staleId, requestId = Guid.NewGuid() }, 409);
        await Api(admin, "media/items/" + itemId, code:404);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var item = await db.MediaItems.IgnoreQueryFilters().SingleAsync(i => i.Id == itemId);
            await Assert.That(item.DirectoryPath == null && item.WorkOrigin == MediaWorkOrigin.Standalone && item.Revision == 2 && item.Year == null &&
                item.MetadataProvider == null && item.Status == MediaItemStatus.Ignored).IsTrue();
            await Assert.That(item.Title).IsEqualTo("Corrected synthetic title");
            await Assert.That(await db.Set<MediaWorkOwnership>().CountAsync(o => o.ItemId == itemId && o.PrimaryLibraryId == libraryId && o.Revision == 1)).IsEqualTo(1);
            await Assert.That(await db.Set<MediaLibraryItemLink>().CountAsync(m => m.ItemId == itemId && m.LibraryId == libraryId && m.Revision == 1)).IsEqualTo(1);
            await Assert.That(await db.Set<WorkMetadataRevision>().CountAsync(r => r.ItemId == itemId)).IsEqualTo(1);
            await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync(r => r.ResultJson.Contains("standalone_manual_metadata_v1"))).IsEqualTo(1);
            await Assert.That(await db.Set<WorkMetadataOperation>().AnyAsync(o => o.ItemId == itemId)).IsFalse();
            await Assert.That(await db.Set<WorkMetadataAsset>().AnyAsync(a => a.ItemId == itemId)).IsFalse();
            await Assert.That(await db.Set<WorkMetadataSyncTarget>().AnyAsync(t => t.ItemId == itemId)).IsFalse();
            await Assert.That(await db.Set<WorkMetadataSyncReceipt>().AnyAsync(r => r.ItemId == itemId)).IsFalse();
            await Assert.That(await db.MediaFiles.IgnoreQueryFilters().AnyAsync(f => f.ItemId == itemId)).IsFalse();
            await Assert.That(await db.Set<MediaTextIndex>().AnyAsync(t => t.ItemId == itemId)).IsFalse();
            await Assert.That(await db.Set<MediaGraphConsumerGrant>().AnyAsync(g => g.ItemId == itemId)).IsFalse();
        }
    }
}
