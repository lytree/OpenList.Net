using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Endpoints;
using OpenList.Media.Services;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class StandaloneProviderAuthorityCaptureTests
{
    private sealed class TextFake : IStandaloneProviderTextTransport
    {
        internal int Searches, Details;
        internal Action? AfterSearch;
        internal Action? AfterDetail;
        public Task<IReadOnlyList<StandaloneProviderTextRow>?> SearchAsync(StandaloneProviderHostStamp host,
            StandaloneProviderTextQuery query, CancellationToken ct)
        {
            Searches++;
            AfterSearch?.Invoke();
            return Task.FromResult<IReadOnlyList<StandaloneProviderTextRow>?>([new("42", "Fake candidate", "Other original", 2026, "Synthetic overview")]);
        }
        public Task<StandaloneProviderTextRow?> DetailAsync(StandaloneProviderHostStamp host, string selectedId,
            MediaLibraryType type, string language, CancellationToken ct)
        {
            Details++;
            AfterDetail?.Invoke();
            return Task.FromResult<StandaloneProviderTextRow?>(new("42", "Fake candidate", "Other original", 2026, "Synthetic overview"));
        }
    }

    private static async Task<JsonElement> Api(HttpClient client, string path, object? body = null)
    {
        using var response = body == null ? await client.GetAsync("/api/" + path) : await client.PostAsJsonAsync("/api/" + path, body);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        if (!response.IsSuccessStatusCode || json.GetProperty("code").GetInt32() != 200)
            throw new InvalidOperationException("Synthetic existing API failed: " + path);
        return json.GetProperty("data");
    }

    private static async Task<(string Token, long Library, long Item)> Seed(TestWebAppFactory factory, HttpClient admin)
    {
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("authority-standalone/ordinary.txt", [1, 2, 3]);
        var login = await Api(admin, "auth/login", new { username = "admin", password = "admin" });
        var token = login.GetProperty("token").GetString()!;
        admin.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", token);
        var library = await Api(admin, "media/manage/library/libraries", new { name = "Synthetic authority", path = "/test/authority-standalone",
            type = 2, auto_scan = false, @private = true });
        var libraryId = library.GetProperty("id").GetInt64();
        var path = "media/manage/standalone-works/libraries/" + libraryId;
        var preview = await Api(admin, path + "/preview", new { title = "Human title", type = 0, originalTitle = "Human original", year = 2025 });
        var created = await Api(admin, path + "/confirm", new { previewId = preview.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() });
        var itemId = created.GetProperty("result").GetProperty("itemId").GetInt64();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            db.Add(new PrimaryMetadataPolicy { LibraryId = libraryId, Mode = "confirm_first", SourcesJson = "[\"tmdb\"]", Language = "zh-CN", Revision = 1 });
            db.Add(new LibraryProfile { LibraryId = libraryId, Revision = 1 });
            await db.SaveChangesAsync();
        }
        var edit = path + "/works/" + itemId + "/metadata";
        var edited = await Api(admin, edit + "/preview", new { expectedRevision = 1, title = "Human corrected", year = 2025 });
        await Api(admin, edit + "/confirm", new { previewId = edited.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() });
        return (token, libraryId, itemId);
    }

    private static DefaultHttpContext Context(IServiceProvider services, HttpClient client, string token)
    {
        // The synthetic context supplies the actual login token from the existing
        // API. Capture still independently calls IAuthService.ValidateTokenAsync
        // and checks the persisted current actor, epochs and local origin.
        var http = new DefaultHttpContext { RequestServices = services };
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        http.Request.Host = new HostString(client.BaseAddress!.Authority);
        http.Request.Scheme = "http";
        http.Request.Headers.Authorization = token;
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "1")], "Synthetic fixture"));
        return http;
    }
    private static StandaloneProviderHostStamp Host() => new("tmdb", "official.legacy-scraper-tmdb",
        "standalone:" + Guid.NewGuid().ToString("N"), "1.0.0", 1, new string('A',64));

    private static TestWebAppFactory Factory() => new(false, s =>
    {
        s.Replace(ServiceDescriptor.Singleton(new StandaloneWorkRuntime(true, 1)));
        s.Replace(ServiceDescriptor.Singleton(new PrimaryMetadataRuntime(true)));
        s.AddSingleton(new GlobalTokenEpoch(null));
    });

    [Test]
    public async Task Actual_current_manual_scope_and_fake_text_comparison_are_readonly()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        if (database.IsPostgres) throw new InvalidOperationException("A1.1 isolated SQLite fixture only");
        await using var factory = Factory();
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient();
        await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token);
        var host = Host();
        var runtime = new StandaloneProviderTextRuntime(true, 1);
        var capture = new StandaloneProviderAuthorityCapture(runtime, http, db, services.GetRequiredService<MountService>(),
            services.GetRequiredService<IOperationMaintenanceGate>(), () => host);
        var request = new StandaloneProviderTextRequest(ids.Library, ids.Item, 2, 1, "tmdb");
        var stamp = await capture.CaptureCurrentAsync(request, default);
        await Assert.That(stamp).IsNotNull();
        await Assert.That(stamp!.Current.Work.Title).IsEqualTo("Human corrected");
        await Assert.That(stamp.Current.HistoryRevision).IsEqualTo(1L);
        await Assert.That(stamp.ProfileDigest.Length).IsEqualTo(64);
        var fake = new TextFake();
        var pipeline = new StandaloneProviderTextPipeline(runtime, capture, fake, services.GetRequiredService<TimeProvider>());
        var search = await pipeline.SearchAsync(request);
        await Assert.That(search).IsNotNull();
        var compare = await pipeline.PreviewAsync(search!, "42");
        await Assert.That(compare).IsNotNull();
        await Assert.That(string.Join(",", compare!.Fields.AvailableFields)).IsEqualTo("overview");
        var proposal = await pipeline.ConfirmFieldsAsync(compare, ["overview"]);
        await Assert.That(proposal).IsNotNull();
        await Assert.That(proposal!.Fields.Overview).IsEqualTo("Synthetic overview");
        await Assert.That(proposal.Fields.OriginalTitle).IsNull();
        await Assert.That(fake.Searches).IsEqualTo(1);
        await Assert.That(fake.Details).IsEqualTo(2);
        await Assert.That(await capture.CaptureCurrentAsync(request, default)).IsEqualTo(stamp);
        var item = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == ids.Item);
        await Assert.That(item.Revision).IsEqualTo(2L);
        await Assert.That(item.Overview).IsNull();
        await Assert.That(item.DirectoryPath).IsNull();
        await Assert.That(await db.Set<WorkMetadataOperation>().AnyAsync(o => o.ItemId == ids.Item)).IsFalse();
        await Assert.That(await db.Set<WorkMetadataAsset>().AnyAsync(o => o.ItemId == ids.Item)).IsFalse();
        await Assert.That(await db.Set<MediaGraphConsumerGrant>().AnyAsync(o => o.ItemId == ids.Item)).IsFalse();
        await Assert.That(await db.Set<WorkMetadataRevision>().CountAsync(o => o.ItemId == ids.Item)).IsEqualTo(1);
    }

    [Test]
    public async Task Actual_scope_and_corrupt_history_deny_dispatch_and_cannot_revive_plan()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        if (database.IsPostgres) throw new InvalidOperationException("A1.1 isolated SQLite fixture only");
        await using var factory = Factory();
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient();
        await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token);
        var host = Host();
        var runtime = new StandaloneProviderTextRuntime(true, 1);
        var capture = new StandaloneProviderAuthorityCapture(runtime, http, db, services.GetRequiredService<MountService>(),
            services.GetRequiredService<IOperationMaintenanceGate>(), () => host);
        var fake = new TextFake();
        var pipeline = new StandaloneProviderTextPipeline(runtime, capture, fake, services.GetRequiredService<TimeProvider>());
        var request = new StandaloneProviderTextRequest(ids.Library, ids.Item, 2, 1, "tmdb");
        await Assert.That(await pipeline.SearchAsync(request with { ItemRevision = 1 })).IsNull();
        await Assert.That(await pipeline.SearchAsync(request with { PolicyRevision = 2 })).IsNull();
        await Assert.That(await pipeline.SearchAsync(request with { Source = "code" })).IsNull();
        http.Request.Headers.Authorization = "invalid-synthetic-token";
        await Assert.That(await pipeline.SearchAsync(request)).IsNull();
        http.Request.Headers.Authorization = ids.Token;
        http.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1");
        await Assert.That(await pipeline.SearchAsync(request)).IsNull();
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        await Assert.That(fake.Searches).IsEqualTo(0);
        var good = host;
        host = host with { PluginId = "isolated-untrusted" };
        await Assert.That(await pipeline.SearchAsync(request)).IsNull();
        host = good;
        var plan = await pipeline.SearchAsync(request);
        await Assert.That(plan).IsNotNull();
        host = host with { ConfigurationRevision = 2 };
        await Assert.That(await pipeline.PreviewAsync(plan!, "42")).IsNull();
        host = good;
        await Assert.That(await pipeline.PreviewAsync(plan!, "42")).IsNull();
        await Assert.That(fake.Details).IsEqualTo(0);
        await db.Set<LibraryProfile>().Where(p => p.LibraryId == ids.Library).ExecuteUpdateAsync(s => s.SetProperty(p => p.Offline, true));
        await Assert.That(await pipeline.SearchAsync(request)).IsNull();
        await db.Set<LibraryProfile>().Where(p => p.LibraryId == ids.Library).ExecuteUpdateAsync(s => s.SetProperty(p => p.Offline, false));
        await db.Set<MediaWorkOwnership>().Where(o => o.ItemId == ids.Item).ExecuteUpdateAsync(s => s.SetProperty(o => o.Archived, true));
        await Assert.That(await pipeline.SearchAsync(request)).IsNull();
        await db.Set<MediaWorkOwnership>().Where(o => o.ItemId == ids.Item).ExecuteUpdateAsync(s => s.SetProperty(o => o.Archived, false));
        await db.Set<PrimaryMetadataPolicy>().Where(p => p.LibraryId == ids.Library).ExecuteUpdateAsync(s => s.SetProperty(p => p.SourcesJson, "[]"));
        await Assert.That(await pipeline.SearchAsync(request)).IsNull();
        await db.Set<PrimaryMetadataPolicy>().Where(p => p.LibraryId == ids.Library).ExecuteUpdateAsync(s => s.SetProperty(p => p.SourcesJson, "[\"tmdb\"]"));
        await db.Set<MediaLibraryItemLink>().Where(m => m.ItemId == ids.Item).ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, "excluded"));
        await Assert.That(await pipeline.SearchAsync(request)).IsNull();
        await db.Set<MediaLibraryItemLink>().Where(m => m.ItemId == ids.Item).ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, "included"));
        var root = await db.MediaLibraries.AsNoTracking().SingleAsync(l => l.Id == ids.Library);
        await db.MediaLibraries.Where(l => l.Id == ids.Library).ExecuteUpdateAsync(s => s.SetProperty(l => l.RootVersion, 0));
        await Assert.That(await pipeline.SearchAsync(request)).IsNull();
        await db.MediaLibraries.Where(l => l.Id == ids.Library).ExecuteUpdateAsync(s => s.SetProperty(l => l.RootVersion, root.RootVersion));
        await Assert.That(fake.Searches).IsEqualTo(1);
        fake.AfterSearch = () => host = host with { ConfigurationRevision = 2 };
        await Assert.That(await pipeline.SearchAsync(request)).IsNull();
        fake.AfterSearch = null;
        host = good;
        var profilePlan = await pipeline.SearchAsync(request);
        await Assert.That(profilePlan).IsNotNull();
        await db.Set<LibraryProfile>().Where(p => p.LibraryId == ids.Library).ExecuteUpdateAsync(s => s.SetProperty(p => p.PreferencesJson, "{}"));
        await Assert.That(await pipeline.PreviewAsync(profilePlan!, "42")).IsNull();
        await db.Set<LibraryProfile>().Where(p => p.LibraryId == ids.Library).ExecuteUpdateAsync(s => s.SetProperty(p => p.PreferencesJson, (string?)null));
        await Assert.That(await pipeline.PreviewAsync(profilePlan!, "42")).IsNull();
        var beforeTamper = await pipeline.SearchAsync(request);
        await Assert.That(beforeTamper).IsNotNull();
        var revision = await db.Set<WorkMetadataRevision>().AsNoTracking().SingleAsync(r => r.ItemId == ids.Item);
        await db.Set<WorkMetadataRevision>().Where(r => r.ItemId == ids.Item).ExecuteUpdateAsync(s => s.SetProperty(r => r.MetadataJson, "{}"));
        await Assert.That(await pipeline.PreviewAsync(beforeTamper!, "42")).IsNull();
        await Assert.That(await pipeline.SearchAsync(request)).IsNull();
        await db.Set<WorkMetadataRevision>().Where(r => r.ItemId == ids.Item).ExecuteUpdateAsync(s => s.SetProperty(r => r.MetadataJson, revision.MetadataJson));
        await Assert.That(await pipeline.PreviewAsync(beforeTamper!, "42")).IsNull();
        await Assert.That(fake.Searches).IsEqualTo(4);
        await Assert.That(fake.Details).IsEqualTo(0);
    }

    [Test]
    public async Task Durable_intent_is_committed_before_fresh_fake_detail_and_replay_never_dispatches()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        // SQLite by default; actual PostgreSQL requires the existing per-test independent empty DB/role proof.
        await using var factory = Factory();
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient();
        await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token);
        var host = Host();
        var runtime = new StandaloneProviderTextRuntime(true, 1);
        var mount = services.GetRequiredService<MountService>();
        var gate = services.GetRequiredService<IOperationMaintenanceGate>();
        var clock = services.GetRequiredService<TimeProvider>();
        var capture = new StandaloneProviderAuthorityCapture(runtime, http, db, mount, gate, () => host);
        var journal = new StandaloneProviderIntentJournal(new(true, 1), runtime, http, db, mount, gate, () => host, clock);
        var fake = new TextFake();
        var pipeline = new StandaloneProviderTextPipeline(runtime, capture, fake, clock);
        var request = new StandaloneProviderTextRequest(ids.Library, ids.Item, 2, 1, "tmdb");
        async Task<StandaloneProviderTextPreviewPlan> Preview()
        {
            var search = await pipeline.SearchAsync(request);
            await Assert.That(search).IsNotNull();
            var preview = await pipeline.PreviewAsync(search!, "42");
            await Assert.That(preview).IsNotNull();
            return preview!;
        }
        var plan = await Preview();
        var requestId = Guid.NewGuid();
        bool pendingBeforeDispatch = false;
        fake.AfterDetail = () =>
        {
            var pending = db.Set<StandaloneProviderTextEvent>().AsNoTracking().SingleOrDefault(e => e.OperationId == plan.OperationId &&
                e.RequestId == requestId && e.Phase == 1);
            pendingBeforeDispatch = pending is { Status: "pending", ResultItemRevision: null, ResultHistoryRevision: null, SnapshotDigest: null } &&
                db.Database.CurrentTransaction == null;
        };
        var result = await pipeline.ConfirmWithDurableIntentAsync(plan, requestId, ["overview"], journal);
        fake.AfterDetail = null;
        await Assert.That(result).IsNotNull();
        await Assert.That(pendingBeforeDispatch).IsTrue();
        await Assert.That(result!.OperationId).IsEqualTo(plan.OperationId);
        await Assert.That(result.RequestId).IsEqualTo(requestId);
        await Assert.That(result.Proposal.Fields.Overview).IsEqualTo("Synthetic overview");
        await Assert.That(result.Proposal.Fields.OriginalTitle).IsNull();
        await Assert.That(fake.Searches).IsEqualTo(1);
        await Assert.That(fake.Details).IsEqualTo(2);
        var persisted = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().SingleAsync(e => e.ItemId == ids.Item);
        await Assert.That(persisted.CandidateDigest).IsEqualTo(result.Proposal.CandidateDigest);
        await Assert.That(persisted.ExpectedItemRevision).IsEqualTo(2L);
        await Assert.That(persisted.ExpectedHistoryRevision).IsEqualTo(1L);
        await Assert.That(StandaloneProviderTextEventRules.Valid(persisted)).IsTrue();
        await Assert.That(await pipeline.ConfirmWithDurableIntentAsync(plan, requestId, ["overview"], journal)).IsNull();
        await Assert.That(fake.Details).IsEqualTo(2);
        var duplicate = await Preview();
        await Assert.That(fake.Details).IsEqualTo(3);
        await Assert.That(await pipeline.ConfirmWithDurableIntentAsync(duplicate, requestId, ["overview"], journal)).IsNull();
        await Assert.That(fake.Details).IsEqualTo(3);
        var next = await Preview();
        await Assert.That(await pipeline.ConfirmWithDurableIntentAsync(next, Guid.NewGuid(), ["overview"], journal)).IsNull();
        // A new explicit preview may read candidate text, but unresolved prior
        // intent prevents any additional fresh confirmation dispatch.
        await Assert.That(fake.Details).IsEqualTo(4);
        await Assert.That(await db.Set<StandaloneProviderTextEvent>().CountAsync(e => e.ItemId == ids.Item)).IsEqualTo(1);
        var item = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == ids.Item);
        await Assert.That(item.Revision).IsEqualTo(2L);
        await Assert.That(item.Overview).IsNull();
        await Assert.That(item.DirectoryPath).IsNull();
        await Assert.That(await db.Set<WorkMetadataRevision>().CountAsync(r => r.ItemId == ids.Item)).IsEqualTo(1);
        await Assert.That(await db.Set<ResourceGraphReceipt>().AnyAsync(r => r.RequestId == requestId)).IsFalse();
        await Assert.That(await db.Set<WorkMetadataAsset>().AnyAsync(a => a.ItemId == ids.Item)).IsFalse();
        await Assert.That(await db.Set<MediaGraphConsumerGrant>().AnyAsync(g => g.ItemId == ids.Item)).IsFalse();
    }

    [Test]
    public async Task Closed_or_prior_receipt_or_stale_authority_never_dispatch_and_unknown_intent_stays_quarantined()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        // SQLite by default; actual PostgreSQL requires the existing per-test independent empty DB/role proof.
        await using var factory = Factory();
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient();
        await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token);
        var host = Host();
        var originalHost = host;
        var runtime = new StandaloneProviderTextRuntime(true, 1);
        var mount = services.GetRequiredService<MountService>();
        var gate = services.GetRequiredService<IOperationMaintenanceGate>();
        var clock = services.GetRequiredService<TimeProvider>();
        var capture = new StandaloneProviderAuthorityCapture(runtime, http, db, mount, gate, () => host);
        var journal = new StandaloneProviderIntentJournal(new(true, 1), runtime, http, db, mount, gate, () => host, clock);
        var closed = new StandaloneProviderIntentJournal(new(), runtime, http, db, mount, gate, () => host, clock);
        var fake = new TextFake();
        var pipeline = new StandaloneProviderTextPipeline(runtime, capture, fake, clock);
        var request = new StandaloneProviderTextRequest(ids.Library, ids.Item, 2, 1, "tmdb");
        async Task<StandaloneProviderTextPreviewPlan> Preview()
        {
            var search = await pipeline.SearchAsync(request);
            await Assert.That(search).IsNotNull();
            var preview = await pipeline.PreviewAsync(search!, "42");
            await Assert.That(preview).IsNotNull();
            return preview!;
        }
        var plan = await Preview();
        var before = fake.Details;
        await Assert.That(await pipeline.ConfirmWithDurableIntentAsync(plan, Guid.NewGuid(), ["original_title"], journal)).IsNull();
        await Assert.That(fake.Details).IsEqualTo(before);
        await Assert.That(await pipeline.ConfirmWithDurableIntentAsync(plan, Guid.NewGuid(), ["overview"], closed)).IsNull();
        await Assert.That(fake.Details).IsEqualTo(before);
        var existingReceipt = await db.Set<ResourceGraphReceipt>().AsNoTracking().FirstAsync(r => r.ActorId == 1);
        plan = await Preview(); before = fake.Details;
        await Assert.That(await pipeline.ConfirmWithDurableIntentAsync(plan, existingReceipt.RequestId, ["overview"], journal)).IsNull();
        await Assert.That(fake.Details).IsEqualTo(before);
        plan = await Preview(); before = fake.Details;
        host = host with { ConfigurationRevision = 2 };
        await Assert.That(await pipeline.ConfirmWithDurableIntentAsync(plan, Guid.NewGuid(), ["overview"], journal)).IsNull();
        await Assert.That(fake.Details).IsEqualTo(before);
        host = originalHost;
        await Assert.That(await db.Set<StandaloneProviderTextEvent>().AnyAsync()).IsFalse();
        plan = await Preview(); before = fake.Details;
        var requestId = Guid.NewGuid();
        fake.AfterDetail = () => host = host with { ConfigurationRevision = 2 };
        await Assert.That(await pipeline.ConfirmWithDurableIntentAsync(plan, requestId, ["overview"], journal)).IsNull();
        fake.AfterDetail = null;
        await Assert.That(fake.Details).IsEqualTo(before + 1);
        var pending = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().SingleAsync(e => e.RequestId == requestId);
        await Assert.That(pending.Status).IsEqualTo("pending");
        await Assert.That(pending.Phase).IsEqualTo(1);
        host = originalHost;
        await Assert.That(await pipeline.ConfirmWithDurableIntentAsync(plan, requestId, ["overview"], journal)).IsNull();
        await Assert.That(fake.Details).IsEqualTo(before + 1);
        // Instantiate a fresh pipeline instance (lost in-memory state) and a new
        // preview, but the preserved pending event still blocks fresh dispatch.
        pipeline = new StandaloneProviderTextPipeline(runtime, capture, fake, clock);
        var newPlan = await Preview(); before = fake.Details;
        await Assert.That(await pipeline.ConfirmWithDurableIntentAsync(newPlan, requestId, ["overview"], journal)).IsNull();
        await Assert.That(fake.Details).IsEqualTo(before);
        await Assert.That(await db.Set<StandaloneProviderTextEvent>().CountAsync()).IsEqualTo(1);
        await Assert.That(await db.Set<WorkMetadataRevision>().CountAsync(r => r.ItemId == ids.Item)).IsEqualTo(1);
        await Assert.That(await db.Set<ResourceGraphReceipt>().AnyAsync(r => r.RequestId == requestId)).IsFalse();
        await Assert.That(await db.Set<MediaGraphConsumerGrant>().AnyAsync(g => g.ItemId == ids.Item)).IsFalse();
    }
}