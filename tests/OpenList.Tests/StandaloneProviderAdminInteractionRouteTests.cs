using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Endpoints;
using OpenList.Media.Services;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class StandaloneProviderAdminInteractionRouteTests
{
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        private long stamp;
        public override DateTimeOffset GetUtcNow() => now;
        public override long GetTimestamp() => stamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        internal void Advance(TimeSpan time) { now += time; stamp += time.Ticks; }
    }
    private sealed class SyntheticSource : IStandaloneProviderAdminSyntheticSource
    {
        internal int SearchCount, DetailCount;
        internal bool IsConfigured = true;
        internal Action? AfterSearch, AfterDetail;
        internal StandaloneProviderHostStamp Stamp = new("tmdb", "official.legacy-scraper-tmdb",
            "standalone:" + Guid.NewGuid().ToString("N"), "1.0.0", 1, new string('A',64));
        internal IReadOnlyList<StandaloneProviderTextRow>? Rows = [new("42", "Fixture candidate", "Candidate original", 2026, "Synthetic overview")];
        internal StandaloneProviderTextRow? Detail = new("42", "Fixture candidate", "Candidate original", 2026, "Synthetic overview");
        public StandaloneProviderHostStamp? Current(string source) => source == "tmdb" ? Stamp : null;
        public bool Configured(StandaloneProviderTextRequest request) => request.Source == "tmdb" && IsConfigured;
        public Task<IReadOnlyList<StandaloneProviderTextRow>?> SearchAsync(StandaloneProviderTextRequest request,
            StandaloneProviderTextQuery query, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (query != new StandaloneProviderTextQuery("tmdb", "Human corrected", 2025, MediaLibraryType.Movie, "zh-CN"))
                throw new InvalidOperationException("Unexpected isolated derived query");
            SearchCount++; AfterSearch?.Invoke(); return Task.FromResult(Rows);
        }
        public Task<StandaloneProviderTextRow?> DetailAsync(StandaloneProviderTextRequest request, string syntheticId,
            MediaLibraryType type, string language, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (syntheticId != "42" || type != MediaLibraryType.Movie || language != "zh-CN")
                throw new InvalidOperationException("Unexpected isolated selected fixture");
            DetailCount++; AfterDetail?.Invoke(); return Task.FromResult(Detail);
        }
    }

    private static async Task<JsonElement> SeedApi(HttpClient c, string path, object? body = null)
    {
        using var r = body == null ? await c.GetAsync("/api/" + path) : await c.PostAsJsonAsync("/api/" + path, body);
        var json = await r.Content.ReadFromJsonAsync<JsonElement>();
        if (!r.IsSuccessStatusCode || json.GetProperty("code").GetInt32() != 200)
            throw new InvalidOperationException("Synthetic setup API failed: " + path);
        return json.GetProperty("data");
    }
    private sealed record Seeded(string Token, long Library, long Item);
    private static async Task<Seeded> SeedAsync(TestWebAppFactory factory, HttpClient c)
    {
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("admin-provider-s1/ordinary.txt", [1,2,3]);
        var login = await SeedApi(c, "auth/login", new { username = "admin", password = "admin" });
        var token = login.GetProperty("token").GetString()!;
        c.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", token);
        var lib = await SeedApi(c, "media/manage/library/libraries", new { name = "Fixture admin provider", path = "/test/admin-provider-s1",
            type = 2, auto_scan = false, @private = true });
        var library = lib.GetProperty("id").GetInt64();
        var path = "media/manage/standalone-works/libraries/" + library;
        var creation = await SeedApi(c, path + "/preview", new { title = "Human title", type = 0, originalTitle = "Human original", year = 2025 });
        var created = await SeedApi(c, path + "/confirm", new { previewId = creation.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() });
        var item = created.GetProperty("result").GetProperty("itemId").GetInt64();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            db.Add(new PrimaryMetadataPolicy { LibraryId = library, Mode = "confirm_first", SourcesJson = "[\"tmdb\"]", Language = "zh-CN", Revision = 1 });
            db.Add(new LibraryProfile { LibraryId = library, Revision = 1 }); await db.SaveChangesAsync();
        }
        var edit = path + "/works/" + item + "/metadata";
        var p = await SeedApi(c, edit + "/preview", new { expectedRevision = 1, title = "Human corrected", year = 2025 });
        await SeedApi(c, edit + "/confirm", new { previewId = p.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() });
        return new(token, library, item);
    }

    private sealed record Fixture(TestWebAppFactory Factory, HttpClient LoginClient, HttpClient Client, Seeded Ids, Clock Clock, SyntheticSource Fake)
    {
        internal string Path => $"/api/media/manage/standalone-works/libraries/{Ids.Library}/works/{Ids.Item}/metadata/provider";
        internal const string Query = "?itemRevision=2&policyRevision=1";
        internal object Search => new { expectedItemRevision = 2, expectedPolicyRevision = 1, source = "tmdb" };
        internal object Preview(Guid search, Guid candidate) => new { expectedItemRevision = 2, expectedPolicyRevision = 1,
            source = "tmdb", searchId = search, candidateId = candidate };
        internal async Task<string> SnapshotAsync()
        {
            await using var scope = Factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var item = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == Ids.Item);
            var h = await db.Set<WorkMetadataRevision>().AsNoTracking().Where(x => x.ItemId == Ids.Item).OrderBy(x => x.Revision).ToArrayAsync();
            var r = await db.Set<ResourceGraphReceipt>().AsNoTracking().OrderBy(x => x.RequestId).ToArrayAsync();
            return JsonSerializer.Serialize(new { item.Id, item.Revision, item.Title, item.OriginalTitle, item.Year, item.Overview, item.FieldOwnersJson,
                history = h, receipts = r, events = await db.Set<StandaloneProviderTextEvent>().CountAsync(),
                assets = await db.Set<WorkMetadataAsset>().CountAsync(), files = await db.MediaFiles.IgnoreQueryFilters().CountAsync() });
        }
    }

    // Independent Kestrel route map only. Uses scoped services from the fresh
    // existing server fixture, including its actual JWT authentication handler,
    // DB, mount and maintenance gate. No production Map* call is changed.
    private static async Task WithFixture(Func<Fixture,Task> action, bool enabled = true)
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        if (database.IsPostgres) throw new InvalidOperationException("S1a initial SQLite fixture only");
        var clock = new Clock(); var fake = new SyntheticSource();
        await using var factory = new TestWebAppFactory(false, services =>
        {
            services.Replace(ServiceDescriptor.Singleton(new StandaloneWorkRuntime(true,1)));
            services.Replace(ServiceDescriptor.Singleton(new PrimaryMetadataRuntime(true)));
            services.AddSingleton(new GlobalTokenEpoch(null));
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
            services.AddSingleton(new StandaloneProviderAdminInteractionRuntime(enabled,1));
            services.AddSingleton(new StandaloneProviderAdminSyntheticSupplier(fake));
            services.AddSingleton(new StandaloneProviderAdminInteractionStore(clock));
        });
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var login = factory.CreateClient();
        await database.VerifyHostAsync(factory, login);
        var ids = await SeedAsync(factory, login);
        var builder = WebApplication.CreateSlimBuilder();
        var isolatedPort = StandaloneHighPortFixture.ProbePort();
        builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, isolatedPort));
        builder.Services.AddCors();
        await using var app = builder.Build();
        app.UseCors();
        app.Use(async (http, next) =>
        {
            await using var scope = factory.Services.CreateAsyncScope();
            var original = http.RequestServices;
            http.RequestServices = scope.ServiceProvider;
            try
            {
                var authenticated = await http.AuthenticateAsync();
                if (authenticated.Succeeded && authenticated.Principal != null) http.User = authenticated.Principal;
                await next(http);
            }
            finally { http.RequestServices = original; }
        });
        StandaloneWorkEndpoints.MapStandaloneProviderAdminInteractionIsolated(app.MapGroup("/api/media/manage/standalone-works"));
        await app.StartAsync();
        try
        {
            var origin = StandaloneHighPortFixture.RequireOrigin(app.Services, isolatedPort);
            using var client = new HttpClient { BaseAddress = origin };
            if (client.BaseAddress is not { Scheme: "http", Host: "127.0.0.1", Port: >= 49152 and <= 65535 } ||
                client.BaseAddress.Port != isolatedPort) throw new InvalidOperationException("Isolated address required");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", ids.Token);
            await action(new(factory, login, client, ids, clock, fake));
        }
        finally { await app.StopAsync(); }
    }
    private static async Task<JsonElement> Data(HttpResponseMessage r, int expected)
    {
        await Assert.That((int)r.StatusCode).IsEqualTo(expected);
        var json = await r.Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That(json.GetProperty("code").GetInt32()).IsEqualTo(expected);
        await Assert.That(r.Headers.CacheControl?.NoStore == true).IsTrue();
        await Assert.That(r.Headers.GetValues("Cross-Origin-Resource-Policy").Single()).IsEqualTo("same-origin");
        return json.GetProperty("data");
    }
    private static async Task<(Guid Search,Guid Candidate)> SearchAsync(Fixture f)
    {
        using var response = await f.Client.PostAsJsonAsync(f.Path + "/search", f.Search);
        var data = await Data(response,200);
        return (data.GetProperty("searchId").GetGuid(), data.GetProperty("candidates")[0].GetProperty("candidateId").GetGuid());
    }
    [Test]
    public async Task Default_gate_and_unmapped_confirmation_are_closed()
    {
        await WithFixture(async f =>
        {
            using var cap = await f.Client.GetAsync(f.Path+"/capability"+Fixture.Query);
            await Assert.That((await Data(cap,200)).GetProperty("enabled").GetBoolean()).IsFalse();
            using var search = await f.Client.PostAsJsonAsync(f.Path+"/search",f.Search); await Data(search,403);
            using var confirm = await f.Client.PostAsJsonAsync(f.Path+"/confirm",new{}); await Assert.That(confirm.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            using var readback = await f.Client.GetAsync(f.Path+"/readback"); await Assert.That(readback.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            await Assert.That(f.Fake.SearchCount==0&&f.Fake.DetailCount==0).IsTrue();
        },false);
    }
    [Test]
    public async Task Actual_scoped_search_compare_history_are_readonly_and_opaque()
    {
        await WithFixture(async f =>
        {
            var before = await f.SnapshotAsync();
            using var cap = await f.Client.GetAsync(f.Path+"/capability"+Fixture.Query);
            var capability = await Data(cap,200);
            await Assert.That(capability.GetProperty("mode").GetString()).IsEqualTo("isolatedSynthetic");
            await Assert.That(capability.GetProperty("sources")[0].GetProperty("state").GetString()).IsEqualTo("configured");
            using var hist = await f.Client.GetAsync(f.Path+"/history"+Fixture.Query);
            var history = await Data(hist,200);
            await Assert.That(history.GetProperty("rows").GetArrayLength()).IsEqualTo(1);
            var changes = history.GetProperty("rows")[0].GetProperty("changedFields").EnumerateArray().Select(x=>x.GetString()).ToArray();
            await Assert.That(changes.SequenceEqual(new[]{"title","original_title"})).IsTrue();
            await Assert.That(f.Fake.SearchCount==0&&f.Fake.DetailCount==0).IsTrue();
            var handles = await SearchAsync(f);
            await Assert.That(handles.Candidate != Guid.Empty && handles.Search != Guid.Empty).IsTrue();
            using var preview = await f.Client.PostAsJsonAsync(f.Path+"/preview",f.Preview(handles.Search,handles.Candidate));
            var comparison = await Data(preview,200);
            var protectedFields = comparison.GetProperty("protectedFields").EnumerateArray().Select(x=>x.GetString()).ToArray();
            await Assert.That(protectedFields.Contains("title")&&protectedFields.Contains("original_title")&&protectedFields.Contains("year")).IsTrue();
            await Assert.That(comparison.GetProperty("availableFields")[0].GetString()).IsEqualTo("overview");
            await Assert.That(comparison.GetProperty("proposed").GetProperty("title").GetString()).IsEqualTo("Human corrected");
            await Assert.That(comparison.GetProperty("proposed").GetProperty("original_title").ValueKind).IsEqualTo(JsonValueKind.Null);
            using var second = await f.Client.PostAsJsonAsync(f.Path+"/preview",f.Preview(handles.Search,handles.Candidate)); await Data(second,409);
            await Assert.That(f.Fake.SearchCount==1&&f.Fake.DetailCount==1).IsTrue();
            await Assert.That(await f.SnapshotAsync()).IsEqualTo(before);
        });
    }
    [Test]
    public async Task Strict_wire_and_foreign_session_cannot_consume_an_owner_handle()
    {
        await WithFixture(async f =>
        {
            var h=await SearchAsync(f);
            var login = await SeedApi(f.LoginClient,"auth/login",new {username="admin",password="admin"});
            using var other=new HttpClient {BaseAddress=f.Client.BaseAddress};
            other.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",login.GetProperty("token").GetString());
            using var reject=await other.PostAsJsonAsync(f.Path+"/preview",f.Preview(h.Search,h.Candidate)); await Data(reject,409);
            using var good=await f.Client.PostAsJsonAsync(f.Path+"/preview",f.Preview(h.Search,h.Candidate)); await Data(good,200);
            var invalid=new StringContent("{\"expectedItemRevision\":2,\"expectedItemRevision\":2,\"expectedPolicyRevision\":1,\"source\":\"tmdb\"}",Encoding.UTF8,"application/json");
            using var dup=await f.Client.PostAsync(f.Path+"/search",invalid); await Data(dup,400);
            using var large=await f.Client.PostAsync(f.Path+"/search",new StringContent(new string('x',1025),Encoding.UTF8,"application/json")); await Data(large,400);
            using var query=await f.Client.GetAsync(f.Path+"/capability"+Fixture.Query+"&itemRevision=2"); await Data(query,400);
            using var noId=await f.Client.PostAsJsonAsync(f.Path+"/search?token=bad",f.Search); await Data(noId,400);
            using var cross=new HttpRequestMessage(HttpMethod.Get,f.Path+"/capability"+Fixture.Query);
            cross.Headers.TryAddWithoutValidation("Origin","https://invalid.example");
            using var cors=await f.Client.SendAsync(cross); await Data(cors,404);
            var wrong=await SearchAsync(f);
            using var badCandidate=await f.Client.PostAsJsonAsync(f.Path+"/preview",f.Preview(wrong.Search,Guid.NewGuid())); await Data(badCandidate,409);
            using var burned=await f.Client.PostAsJsonAsync(f.Path+"/preview",f.Preview(wrong.Search,wrong.Candidate)); await Data(burned,409);
            await Assert.That(f.Fake.SearchCount==2&&f.Fake.DetailCount==1).IsTrue();
        });
    }
    [Test]
    public async Task Expired_host_and_restore_generation_invalidate_without_detail()
    {
        await WithFixture(async f =>
        {
            var before=await f.SnapshotAsync();
            var old=await SearchAsync(f);f.Clock.Advance(TimeSpan.FromMinutes(5));
            using var expired=await f.Client.PostAsJsonAsync(f.Path+"/preview",f.Preview(old.Search,old.Candidate)); await Data(expired,409);
            var host=await SearchAsync(f);f.Fake.Stamp=f.Fake.Stamp with {ConfigurationRevision=2};
            using var changed=await f.Client.PostAsJsonAsync(f.Path+"/preview",f.Preview(host.Search,host.Candidate)); await Data(changed,409);
            var restore=await SearchAsync(f);using(f.Factory.Services.GetRequiredService<BackupMaintenanceGate>().BeginRestore()){}
            using var stale=await f.Client.PostAsJsonAsync(f.Path+"/preview",f.Preview(restore.Search,restore.Candidate)); await Data(stale,409);
            await Assert.That(f.Fake.DetailCount).IsEqualTo(0);await Assert.That(await f.SnapshotAsync()).IsEqualTo(before);
        });
    }
    [Test]
    public async Task Source_unconfigured_empty_invalid_and_post_dispatch_change_are_bounded()
    {
        await WithFixture(async f =>
        {
            f.Fake.IsConfigured=false;
            using var cap=await f.Client.GetAsync(f.Path+"/capability"+Fixture.Query);
            await Assert.That((await Data(cap,200)).GetProperty("sources")[0].GetProperty("state").GetString()).IsEqualTo("notConfigured");
            using var closed=await f.Client.PostAsJsonAsync(f.Path+"/search",f.Search); await Data(closed,403);
            await Assert.That(f.Fake.SearchCount).IsEqualTo(0);
            f.Fake.IsConfigured=true;f.Fake.Rows=[];
            using var empty=await f.Client.PostAsJsonAsync(f.Path+"/search",f.Search);
            await Assert.That((await Data(empty,200)).GetProperty("candidates").GetArrayLength()).IsEqualTo(0);
            f.Fake.Rows=[new("42","Fixture candidate",null,2026,"https://invalid.example")];
            using var invalid=await f.Client.PostAsJsonAsync(f.Path+"/search",f.Search); await Data(invalid,503);
            f.Fake.Rows=[f.Fake.Detail!];
            f.Fake.AfterSearch=()=>f.Fake.Stamp=f.Fake.Stamp with {ConfigurationRevision=2};
            using var changed=await f.Client.PostAsJsonAsync(f.Path+"/search",f.Search); await Data(changed,409);
            f.Fake.AfterSearch=null;
            var h=await SearchAsync(f);f.Fake.AfterDetail=()=>f.Fake.Stamp=f.Fake.Stamp with {ConfigurationRevision=3};
            using var detailChanged=await f.Client.PostAsJsonAsync(f.Path+"/preview",f.Preview(h.Search,h.Candidate));await Data(detailChanged,409);
            await Assert.That(f.Fake.SearchCount==4&&f.Fake.DetailCount==1).IsTrue();
        });
    }
    [Test]
    public async Task Pending_provider_event_and_cross_library_are_closed_without_dispatch()
    {
        await WithFixture(async f =>
        {
            var wrong=f.Path.Replace($"/libraries/{f.Ids.Library}/",$"/libraries/{f.Ids.Library+999}/");
            using var miss=await f.Client.PostAsJsonAsync(wrong+"/search",f.Search); await Data(miss,404);
            await using (var scope=f.Factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var pending=new StandaloneProviderTextEvent { OperationId=Guid.NewGuid(),RequestId=Guid.NewGuid(),Phase=1,ActorId=1,
                    LibraryId=f.Ids.Library,ItemId=f.Ids.Item,ExpectedItemRevision=2,ExpectedHistoryRevision=1,SourceAlias="tmdb",
                    ScopeDigest=new string('A',64),CandidateDigest=new string('B',64),SelectionDigest=new string('C',64),RecordedAt=DateTimeOffset.UtcNow };
                await Assert.That(StandaloneProviderTextEventRules.Valid(pending)).IsTrue();db.Add(pending);await db.SaveChangesAsync();
            }
            var before=await f.SnapshotAsync();
            using var cap=await f.Client.GetAsync(f.Path+"/capability"+Fixture.Query);await Data(cap,404);
            using var search=await f.Client.PostAsJsonAsync(f.Path+"/search",f.Search);await Data(search,404);
            using var history=await f.Client.GetAsync(f.Path+"/history"+Fixture.Query);await Data(history,404);
            await Assert.That(f.Fake.SearchCount==0&&f.Fake.DetailCount==0).IsTrue();await Assert.That(await f.SnapshotAsync()).IsEqualTo(before);
        });
    }
}

/// <summary>
/// Test-only high IPv4 loopback port selection. On Linux, port zero can
/// legitimately select an ephemeral port below the standalone QA boundary.
/// Probe without connecting to another listener, then release so the actual
/// Kestrel host must bind the exact port. A bind race fails the fixture; no
/// client is ever pointed at the probe or an unverified replacement server.
/// </summary>
internal static class StandaloneHighPortFixture
{
    internal static int ProbePort()
    {
        for (var attempt = 0; attempt < 32; attempt++)
        {
            var port = System.Security.Cryptography.RandomNumberGenerator.GetInt32(49152, 65536);
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, port);
            try
            {
                probe.Start();
                return port;
            }
            catch (System.Net.Sockets.SocketException)
            {
                // No connection or reuse of an occupied endpoint.
            }
            finally
            {
                probe.Stop();
            }
        }
        throw new InvalidOperationException("No available isolated high IPv4 loopback port.");
    }

    internal static Uri RequireOrigin(IServiceProvider services, int expectedPort)
    {
        var addresses = services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()?.Addresses;
        if (addresses is null || addresses.Count != 1 ||
            !Uri.TryCreate(addresses.Single(), UriKind.Absolute, out var origin) ||
            origin is not { Scheme: "http", Host: "127.0.0.1", Port: >= 49152 and <= 65535 } ||
            origin.Port != expectedPort)
            throw new InvalidOperationException("Expected the actual Kestrel isolated high-port IPv4 origin.");
        return origin;
    }

    internal static void RequireClientOrigin(IServiceProvider services, HttpClient client, int expectedPort)
    {
        var actual = RequireOrigin(services, expectedPort);
        if (client.BaseAddress != actual)
            throw new InvalidOperationException("Isolated client origin differs from the actual Kestrel binding.");
    }
}
