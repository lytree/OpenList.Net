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
public sealed class StandaloneMetadataApiTests
{
    private const string Manage = "media/manage/standalone-metadata";
    private const string Read = "media/standalone-metadata";
    private static async Task<JsonElement> Api(HttpClient client, string path, object? body = null, int code = 200)
    {
        using var response = body == null ? await client.GetAsync("/api/" + path) : await client.PostAsJsonAsync("/api/" + path, body);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        if ((int)response.StatusCode != 200 || json.GetProperty("code").GetInt32() != code)
            throw new InvalidOperationException("Unexpected response for " + path + ": " + response.StatusCode + " " + json);
        if (code != 200) await Assert.That(json.TryGetProperty("data", out var denied) && denied.ValueKind is not JsonValueKind.Null).IsFalse();
        return json.TryGetProperty("data", out var data) ? data : default;
    }

    private static async Task Login(HttpClient client, string name = "admin", string password = "admin")
    {
        var login = await Api(client, "auth/login", new { username = name, password });
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", login.GetProperty("token").GetString());
    }

    [Test]
    public async Task Default_gate_is_closed_even_with_authenticated_admin()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = new TestWebAppFactory();
        if (database.IsPostgres) factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient();
        await database.VerifyHostAsync(factory, admin);
        await Login(admin);
        await Assert.That((await Api(admin, Manage + "/capability")).GetProperty("enabled").GetBoolean()).IsFalse();
        await Api(admin, Read + "/libraries/1/works", code:403);
        await Api(admin, Manage + "/libraries/1/works/1/readers", code:403);
    }

    [Test]
    public async Task Real_isolated_metadata_requires_current_two_layer_explicit_grant_and_never_exposes_a_source()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = new TestWebAppFactory(false, s =>
        {
            s.Replace(ServiceDescriptor.Singleton(new StandaloneWorkRuntime(true, 1)));
            s.Replace(ServiceDescriptor.Singleton(new StandaloneMetadataRuntime(true)));
            s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true)));
            s.Replace(ServiceDescriptor.Singleton(new MediaGraphConsumerRuntime(true, 1)));
            s.AddSingleton(new GlobalTokenEpoch(null));
        });
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient();
        using var reader = factory.CreateClient();
        using var other = factory.CreateClient();
        using var anonymous = factory.CreateClient();
        await database.VerifyHostAsync(factory, admin);
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("standalone-meta-private/ordinary.txt", [1, 2, 3]);
        await factory.WriteFileAsync("standalone-meta-other/ordinary.txt", [4]);
        await factory.SeedUserAsync("meta-reader", "synthetic-meta-pass");
        await factory.SeedUserAsync("meta-other", "synthetic-other-pass");
        await Login(admin);
        await Login(reader, "meta-reader", "synthetic-meta-pass");
        await Login(other, "meta-other", "synthetic-other-pass");
        var lib = await Api(admin, "media/manage/library/libraries", new { name = "Synthetic isolated metadata", path = "/test/standalone-meta-private", type = 2, auto_scan = false, @private = true });
        var libId = lib.GetProperty("id").GetInt64();
        var second = await Api(admin, "media/manage/library/libraries", new { name = "Synthetic other metadata", path = "/test/standalone-meta-other", type = 2, auto_scan = false, @private = true });
        var secondId = second.GetProperty("id").GetInt64();
        var creation = "media/manage/standalone-works/libraries/" + libId;
        var preview = await Api(admin, creation + "/preview", new { title = "Synthetic metadata fixture", type = 0, originalTitle = "Synthetic original", year = 2026, overview = "Metadata, no sources." });
        var confirmed = await Api(admin, creation + "/confirm", new { previewId = preview.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() });
        var itemId = confirmed.GetProperty("result").GetProperty("itemId").GetInt64();
        long readerId, otherId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            readerId = await db.Users.Where(u => u.Username == "meta-reader").Select(u => u.Id).SingleAsync();
            otherId = await db.Users.Where(u => u.Username == "meta-other").Select(u => u.Id).SingleAsync();
        }

        string browse = Read + "/libraries/" + libId + "/works";
        string detail = browse + "/" + itemId;
        string manage = Manage + "/libraries/" + libId + "/works/" + itemId;
        async Task LibraryGrant(long userId, long libraryId, bool allowed, long? expectedRevision = null)
        {
            await Api(admin, "media/manage/resource-graph/reader-grants", new { requestId = Guid.NewGuid(), userId, libraryId, itemId = 0L, unitId = Guid.Empty, fileId = 0L, allowed, expectedRevision });
        }
        async Task<JsonElement> ReaderRow()
        {
            var r = await Api(admin, manage + "/readers");
            return r.GetProperty("readers").EnumerateArray().Single(x => x.GetProperty("userId").GetInt64() == readerId);
        }
        object Command(JsonElement row, bool allowed, Guid requestId) => new
        {
            requestId, userId = readerId, allowed, libraryRevision = row.GetProperty("libraryRevision").GetInt64(),
            expectedRevision = row.GetProperty("revision").ValueKind == JsonValueKind.Null ? (long?)null : row.GetProperty("revision").GetInt64(),
            scopeDigest = row.GetProperty("scopeDigest").GetString()
        };
        await Assert.That((await Api(admin, Manage + "/capability")).GetProperty("enabled").GetBoolean()).IsTrue();
        await Api(reader, detail, code:404);
        using (var guest = await anonymous.GetAsync("/api/" + detail))
            await Assert.That(guest.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        using (var unauthorized = await reader.GetAsync("/api/" + manage + "/readers"))
            await Assert.That(unauthorized.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await LibraryGrant(readerId, libId, true);
        await LibraryGrant(otherId, secondId, true);
        await Api(reader, detail, code:404); // exact library grant alone is insufficient
        await Assert.That((await Api(reader, browse)).GetProperty("works").GetArrayLength()).IsEqualTo(0);
        await Api(other, detail, code:404);
        var row = await ReaderRow();
        await Assert.That(row.GetProperty("allowed").GetBoolean()).IsFalse();
        var command = Command(row, true, Guid.NewGuid());
        var granted = await Api(admin, manage + "/grant", command);
        await Assert.That(granted.GetProperty("sourceGrant").GetBoolean()).IsFalse();
        await Assert.That(granted.GetProperty("revision").GetInt64()).IsEqualTo(1L);
        var replay = await Api(admin, manage + "/grant", command);
        await Assert.That(replay.GetProperty("revision").GetInt64()).IsEqualTo(1L);
        var visible = await Api(reader, detail);
        await Assert.That(visible.GetProperty("work").GetProperty("title").GetString()).IsEqualTo("Synthetic metadata fixture");
        await Assert.That(visible.GetProperty("fileCount").GetInt32()).IsEqualTo(0);
        await Assert.That(visible.GetProperty("files").GetArrayLength()).IsEqualTo(0);
        await Assert.That(visible.GetProperty("sourceGrant").GetBoolean()).IsFalse();
        await Assert.That(visible.GetRawText().Contains("/test/") || visible.GetRawText().Contains("directoryPath") ||
            visible.GetRawText().Contains("fileId") || visible.GetRawText().Contains("poster")).IsFalse();
        await Assert.That((await Api(reader, browse)).GetProperty("works").GetArrayLength()).IsEqualTo(1);
        await Api(other, detail, code:404);
        await Api(reader, Read + "/libraries/" + secondId + "/works/" + itemId, code:404);
        await Api(reader, "media/items/" + itemId, code:404); // previous catalog path unchanged
        // No new writes or file identity from the isolated DTO.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.Set<MediaGraphConsumerGrant>().CountAsync(g => g.ItemId == itemId && g.Allowed && g.UnitId == Guid.Empty && g.FileId == 0)).IsEqualTo(1);
            await Assert.That(await db.Set<MediaGraphConsumerGrant>().AnyAsync(g => g.ItemId == itemId && (g.UnitId != Guid.Empty || g.FileId != 0))).IsFalse();
            await Assert.That(await db.MediaFiles.IgnoreQueryFilters().AnyAsync(f => f.ItemId == itemId)).IsFalse();
            await Assert.That(await db.Set<MediaPlaybackUnit>().AnyAsync(u => u.ItemId == itemId)).IsFalse();
            await Assert.That(await db.Set<MediaFileResourceLink>().AnyAsync(f => f.ItemId == itemId)).IsFalse();
            await Assert.That(await db.Set<MediaLibrarySourceLink>().AnyAsync(f => f.ItemId == itemId)).IsFalse();
            await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync(r => r.ResultJson.Contains("standalone_metadata_grant_v1"))).IsEqualTo(1);
        }
        // A2.2c: each synthetic orphan marker alone invalidates the old
        // metadata-only scope, without adding a grant or changing ordinary
        // source paths. Remove each test-only mutation before the next case.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var work = db.MediaItems.IgnoreQueryFilters().Where(i => i.Id == itemId);
            var original = await work.AsNoTracking().SingleAsync();
            var time = DateTimeOffset.UtcNow.ToUniversalTime();
            var intent = new StandaloneProviderTextEvent
            {
                OperationId = Guid.NewGuid(), RequestId = Guid.NewGuid(), Phase = 1, ActorId = 1,
                LibraryId = libId, ItemId = itemId, ExpectedItemRevision = 1, ExpectedHistoryRevision = 0,
                SourceAlias = "tmdb", ScopeDigest = new string('A', 64), CandidateDigest = new string('B', 64),
                SelectionDigest = new string('C', 64), RecordedAt = time
            };
            StandaloneProviderTextEvent Terminal(string status) => new()
            {
                OperationId = intent.OperationId, RequestId = intent.RequestId, Phase = 2, ActorId = intent.ActorId,
                LibraryId = libId, ItemId = itemId, ExpectedItemRevision = 1, ExpectedHistoryRevision = 0,
                SourceAlias = intent.SourceAlias, ScopeDigest = intent.ScopeDigest, CandidateDigest = intent.CandidateDigest,
                SelectionDigest = intent.SelectionDigest, Status = status, RecordedAt = time,
                ResultItemRevision = status == "applied" ? 2 : null, ResultHistoryRevision = status == "applied" ? 1 : null,
                SnapshotDigest = status == "applied" ? new string('D', 64) : null
            };
            async Task MarkerDenied()
            {
                await Api(reader, detail, code:404);
                await Assert.That((await Api(reader, browse)).GetProperty("works").GetArrayLength()).IsEqualTo(0);
                await Api(admin, manage + "/readers", code:404);
                await Api(admin, manage + "/grant", command, 404);
                await Assert.That(await db.Set<MediaGraphConsumerGrant>().CountAsync(g => g.ItemId == itemId && g.Allowed)).IsEqualTo(1);
            }
            // Escaped owner label, independently parsed rather than accepted
            // as a raw canonical substring only.
            await work.ExecuteUpdateAsync(i => i.SetProperty(x => x.FieldOwnersJson, "{\"title\":\"standalone\\u002dprovider:tmdb\"}"));
            try { await MarkerDenied(); }
            finally { await work.ExecuteUpdateAsync(i => i.SetProperty(x => x.FieldOwnersJson, original.FieldOwnersJson)); }
            var typed = new WorkMetadataRevision { ItemId = itemId, LibraryId = libId, Revision = 1, AuthorityRevision = 1,
                PolicyRevision = 1, Provider = "standalone_provider_text_v1", ExternalId = "standalone_provider_text_v1:" + Guid.NewGuid().ToString("N"),
                MetadataJson = "{}", CreatedAt = time };
            db.Add(typed); await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            try { await MarkerDenied(); }
            finally { await db.Set<WorkMetadataRevision>().Where(r => r.ItemId == itemId && r.Revision == 1).ExecuteDeleteAsync(); }
            var orphan = new ResourceGraphReceipt { RequestId = Guid.NewGuid(), ActorId = 1, Fingerprint = new string('E', 64),
                ResultJson = JsonSerializer.Serialize(new { Binding = new { Action = "standalone_provider_text_v1", ItemId = itemId }, Result = new { ItemId = itemId } }).Replace("standalone_provider", "standalone\\u005fprovider", StringComparison.Ordinal),
                RecordedAt = time };
            db.Add(orphan); await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            try { await MarkerDenied(); }
            finally { await db.Set<ResourceGraphReceipt>().Where(r => r.RequestId == orphan.RequestId).ExecuteDeleteAsync(); }

            db.Add(Terminal("superseded")); await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            try { await MarkerDenied(); }
            finally { await db.Set<StandaloneProviderTextEvent>().Where(e => e.OperationId == intent.OperationId).ExecuteDeleteAsync(); }

            db.Add(intent); db.Add(Terminal("applied")); await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            try { await MarkerDenied(); }
            finally { await db.Set<StandaloneProviderTextEvent>().Where(e => e.OperationId == intent.OperationId).ExecuteDeleteAsync(); }

            // Valid all-manual work with only pending/non-applied quarantine
            // preserves the already existing two-layer grant and old review.
            db.Add(intent); await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            await Api(reader, detail);
            await Assert.That((await ReaderRow()).GetProperty("allowed").GetBoolean()).IsTrue();
            db.Add(Terminal("superseded")); await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            await Api(reader, detail);
            await Assert.That((await ReaderRow()).GetProperty("allowed").GetBoolean()).IsTrue();
            await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync(r => r.ResultJson.Contains("standalone_metadata_grant_v1"))).IsEqualTo(1);
        }
        // An old work grant remains inert after revocation and later re-grant
        // of the library, until a separately reviewed new work revision.
        await LibraryGrant(readerId, libId, false, 1);
        await Api(reader, detail, code:404);
        await LibraryGrant(readerId, libId, true, 2);
        await Api(reader, detail, code:404);
        await Api(admin, manage + "/grant", command, 409);
        row = await ReaderRow();
        await Assert.That(row.GetProperty("recordedAllowed").GetBoolean()).IsTrue();
        await Assert.That(row.GetProperty("allowed").GetBoolean()).IsFalse();
        await Api(admin, manage + "/grant", Command(row, false, Guid.NewGuid()));
        await Api(reader, detail, code:404);
        row = await ReaderRow();
        await Api(admin, manage + "/grant", Command(row, true, Guid.NewGuid()));
        await Api(reader, detail);
        // An offline profile independently denies access, and re-enabling it
        // with a new revision must not revive the prior work grant.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            db.Add(new LibraryProfile { LibraryId = libId, Offline = true, Revision = 1 });
            await db.SaveChangesAsync();
        }
        await Api(reader, detail, code:404);
        await Api(reader, browse, code:404);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.Set<LibraryProfile>().Where(p => p.LibraryId == libId).ExecuteUpdateAsync(s => s.SetProperty(p => p.Offline, false).SetProperty(p => p.Revision, p => p.Revision + 1));
        }
        await Api(reader, detail, code:404);
        row = await ReaderRow();
        await Assert.That(row.GetProperty("recordedAllowed").GetBoolean()).IsTrue();
        await Assert.That(row.GetProperty("allowed").GetBoolean()).IsFalse();
        await Api(admin, manage + "/grant", Command(row, false, Guid.NewGuid()));
        row = await ReaderRow();
        await Api(admin, manage + "/grant", Command(row, true, Guid.NewGuid()));
        await Api(reader, detail);
        // A change in current root authority invalidates a still allowed row.
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.MediaLibraries.Where(l => l.Id == libId).ExecuteUpdateAsync(s => s.SetProperty(l => l.RootVersion, l => l.RootVersion + 1));
        }
        await Api(reader, detail, code:404);
        await Assert.That((await Api(reader, browse)).GetProperty("works").GetArrayLength()).IsEqualTo(0);
    }
}
