using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class PrimarySyncTasksApiTests
{
    private const string Path = "/api/media/manage/sync/tasks";

    private static async Task Login(HttpClient client)
    {
        using var response = await client.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "admin" });
        await Assert.That((int)response.StatusCode).IsEqualTo(200);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", json.GetProperty("data").GetProperty("token").GetString());
    }

    private static async Task<JsonElement> Get(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        await Assert.That((int)response.StatusCode).IsEqualTo(200);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<JsonElement> List(HttpClient client, string query = "")
    {
        var json = await Get(client, Path + query);
        await Assert.That(json.GetProperty("code").GetInt32()).IsEqualTo(200);
        return json.GetProperty("data");
    }

    private static async Task<MediaLibrary> Library(OpenListDbContext db, string name)
    {
        var library = new MediaLibrary { Name = name, Path = "/synthetic/" + name, AutoScan = false };
        db.Add(library);
        await db.SaveChangesAsync();
        db.Add(new PrimaryMetadataPolicy { LibraryId = library.Id, Revision = 2 });
        await db.SaveChangesAsync();
        return library;
    }

    private static async Task<(long Item, Guid Target)> Work(OpenListDbContext db, MediaLibrary library,
        string name, string kind, string state, int revisions = 1)
    {
        var item = new MediaItem { LibraryId = library.Id, DirectoryPath = "/synthetic/" + name,
            Title = name, Type = MediaLibraryType.Movie, Revision = 1 };
        db.Add(item);
        await db.SaveChangesAsync();
        db.Add(new MediaWorkOwnership { ItemId = item.Id, PrimaryLibraryId = library.Id, Revision = 3 });
        db.Add(new MediaLibraryItemLink { ItemId = item.Id, LibraryId = library.Id });
        var resource = Guid.NewGuid();
        db.Add(new ResourceCatalogEntry { Id = resource, StorageId = 1, StorageIdentity = "fixture-identity",
            CurrentPath = "/synthetic/" + name + ".mp4" });
        await db.SaveChangesAsync();
        var target = Guid.NewGuid();
        db.Add(new WorkMetadataSyncTarget { Id = target, ResourceId = resource, ResourceRevision = 1,
            ItemId = item.Id, StorageId = 1, StorageIdentity = "fixture-identity", Path = "/fixture/" + name,
            PathDigest = target.ToString(), Kind = kind, Enabled = true, Revision = 4 });
        for (int i = 1; i <= revisions; i++)
            db.Add(new WorkMetadataRevision { ItemId = item.Id, Revision = i, AuthorityRevision = 3,
                PolicyRevision = 2, LibraryId = library.Id, Provider = "fixture", MetadataJson = "{}",
                CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        for (int i = 1; i <= revisions; i++)
            db.Add(new WorkMetadataSyncReceipt { Id = Guid.NewGuid(), TargetId = target, ItemId = item.Id,
                MetadataRevision = i, TargetRevision = 4, AuthorityRevision = 3, PolicyRevision = 2,
                State = i == revisions ? state : "pending", ExpectedVersion = "fixture-version-before",
                ActualVersion = i == revisions ? "fixture-version-after" : null,
                ExpectedDigest = "fixture-expected", ActualDigest = "fixture-actual", DesiredDigest = "fixture-desired",
                Error = "fixture-detail", Attempts = i, UpdatedAt = DateTimeOffset.UtcNow, Revision = 5 });
        await db.SaveChangesAsync();
        return (item.Id, target);
    }

    [Test]
    public async Task Ordinary_closed_runtime_returns_closed()
    {
        await using var factory = new TestWebAppFactory(false);
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient();
        await Login(admin);
        var result = await Get(admin, Path);
        await Assert.That(result.GetProperty("code").GetInt32()).IsEqualTo(403);
    }

    [Test]
    public async Task Receipt_workbench_filters_before_pagination_and_reflects_current_work_without_writes()
    {
        await using var factory = new TestWebAppFactory(false, s =>
            s.Replace(ServiceDescriptor.Singleton(new PrimaryMetadataRuntime(true))));
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); await Login(admin);

        var empty = await List(admin);
        await Assert.That(empty.GetProperty("total").GetInt64()).IsEqualTo(0);
        (long Item, Guid Target) a, b, archived, offline, protectedItem;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var main = await Library(db, "main");
            var off = await Library(db, "offline");
            var guarded = await Library(db, "protected");
            a = await Work(db, main, "Fixture A", "nfo", "success", 2);
            b = await Work(db, main, "Fixture B", "poster", "conflict");
            archived = await Work(db, main, "Fixture archived", "nfo", "pending");
            offline = await Work(db, off, "Fixture offline", "nfo", "pending");
            protectedItem = await Work(db, guarded, "Fixture protected", "nfo", "pending");
            (await db.Set<MediaWorkOwnership>().SingleAsync(x => x.ItemId == archived.Item)).Archived = true;
            db.Add(new LibraryProfile { LibraryId = off.Id, Offline = true });
            db.Add(new MediaContentDraft { LibraryId = guarded.Id, PrimaryIdentity = "fixture", PrimaryVersion = 1, Revision = 1 });
            await db.SaveChangesAsync();
        }

        var first = await List(admin, "?page=1&pageSize=2");
        var second = await List(admin, "?page=2&pageSize=2");
        await Assert.That(first.GetProperty("total").GetInt64()).IsEqualTo(3);
        await Assert.That(second.GetProperty("total").GetInt64()).IsEqualTo(3);
        var firstRows = first.GetProperty("rows").EnumerateArray().ToArray();
        var secondRows = second.GetProperty("rows").EnumerateArray().ToArray();
        await Assert.That(firstRows.Length).IsEqualTo(2);
        await Assert.That(secondRows.Length).IsEqualTo(1);
        await Assert.That(firstRows[0].GetProperty("itemId").GetInt64()).IsEqualTo(a.Item);
        await Assert.That(firstRows[0].GetProperty("metadataRevision").GetInt64()).IsEqualTo(2);
        await Assert.That(firstRows[0].GetProperty("state").GetString()).IsEqualTo("success");
        await Assert.That(secondRows[0].GetProperty("itemId").GetInt64()).IsEqualTo(b.Item);
        var fields = firstRows[0].EnumerateObject().Select(x => x.Name).Order().ToArray();
        string[] expected = ["id", "itemId", "title", "targetId", "kind", "targetEnabled", "state", "metadataRevision",
            "authorityRevision", "policyRevision", "targetRevision", "currentTargetRevision", "receiptRevision", "attempts",
            "updatedAt", "hasExpectedVersion", "hasActualVersion"];
        await Assert.That(fields.SequenceEqual(expected.Order())).IsTrue();
        await Assert.That(firstRows[0].GetProperty("hasActualVersion").GetBoolean()).IsTrue();
        await Assert.That(firstRows[1].GetProperty("hasActualVersion").GetBoolean()).IsFalse();
        await Assert.That(firstRows[0].GetProperty("receiptRevision").GetInt64()).IsEqualTo(5);
        await Assert.That((await List(admin, "?kind=poster&state=conflict")).GetProperty("total").GetInt64()).IsEqualTo(1);
        await Assert.That((await List(admin, "?state=pending")).GetProperty("total").GetInt64()).IsEqualTo(1);
        await Assert.That((await List(admin, "?workId=" + a.Item + "&targetId=" + a.Target)).GetProperty("total").GetInt64()).IsEqualTo(2);
        foreach (var item in new[] { archived.Item, offline.Item, protectedItem.Item })
            await Assert.That((await List(admin, "?workId=" + item)).GetProperty("total").GetInt64()).IsEqualTo(0);
        await Assert.That((await List(admin, "?page=3&pageSize=2")).GetProperty("rows").GetArrayLength()).IsEqualTo(0);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var rows = await db.Set<WorkMetadataSyncReceipt>().AsNoTracking().ToArrayAsync();
            await Assert.That(rows.Length).IsEqualTo(6);
            await Assert.That(rows.All(x => x.Revision == 5)).IsTrue();
            var ownership = await db.Set<MediaWorkOwnership>().SingleAsync(x => x.ItemId == a.Item);
            ownership.Archived = true;
            ownership.Revision++;
            await db.SaveChangesAsync();
        }
        await Assert.That((await List(admin)).GetProperty("total").GetInt64()).IsEqualTo(1);
        await Assert.That((await List(admin, "?workId=" + a.Item)).GetProperty("total").GetInt64()).IsEqualTo(0);
        await Assert.That((await Get(admin, "/api/media/manage/works/" + a.Item + "/sync")).GetProperty("code").GetInt32()).IsEqualTo(409);
    }
}