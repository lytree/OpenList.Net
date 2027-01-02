using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using OpenList.Infrastructure.Backup;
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
        internal Func<Task>? AfterDetailAsync;
        public Task<IReadOnlyList<StandaloneProviderTextRow>?> SearchAsync(StandaloneProviderHostStamp host,
            StandaloneProviderTextQuery query, CancellationToken ct)
        {
            Searches++;
            AfterSearch?.Invoke();
            return Task.FromResult<IReadOnlyList<StandaloneProviderTextRow>?>([new("42", "Fake candidate", "Other original", 2026, "Synthetic overview")]);
        }
        public async Task<StandaloneProviderTextRow?> DetailAsync(StandaloneProviderHostStamp host, string selectedId,
            MediaLibraryType type, string language, CancellationToken ct)
        {
            Details++;
            AfterDetail?.Invoke();
            if (AfterDetailAsync != null) await AfterDetailAsync();
            return new("42", "Fake candidate", "Other original", 2026, "Synthetic overview");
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

    private static TestWebAppFactory Factory(bool readerFixture = false, Action<IServiceCollection>? extra = null) => new(false, s =>
    {
        s.Replace(ServiceDescriptor.Singleton(new StandaloneWorkRuntime(true, 1)));
        s.Replace(ServiceDescriptor.Singleton(new PrimaryMetadataRuntime(true)));
        s.AddSingleton(new GlobalTokenEpoch(null));
        if (readerFixture)
        {
            s.Replace(ServiceDescriptor.Singleton(new StandaloneMetadataRuntime(true)));
            s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true)));
            s.Replace(ServiceDescriptor.Singleton(new MediaGraphConsumerRuntime(true, 1)));
        }
        extra?.Invoke(s);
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

    private static async Task Denied(HttpClient client, string path, int code, object? body = null)
    {
        using var response = body == null ? await client.GetAsync("/api/" + path) : await client.PostAsJsonAsync("/api/" + path, body);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That(response.IsSuccessStatusCode && json.GetProperty("code").GetInt32() == code).IsTrue();
        await Assert.That(json.TryGetProperty("data", out var data) && data.ValueKind != JsonValueKind.Null).IsFalse();
    }

    [Test]
    public async Task First_isolated_apply_atomically_records_four_rows_and_old_grant_is_inert()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        // SQLite by default; PostgreSQL requires the existing exact isolated DB/role and Npgsql host proof.
        await using var factory = Factory(readerFixture: true);
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient();
        using var reader = factory.CreateClient();
        using var otherReader = factory.CreateClient();
        await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        // Only synthetic fixture uses the already existing S2 two-layer grant
        // APIs BEFORE the new metadata revision. Never authorize a new grant
        // after provider apply; A2.2 mixed verifier is not yet implemented.
        await factory.SeedUserAsync("synthetic-reader-apply", "synthetic-reader-pass");
        var login = await Api(reader, "auth/login", new { username = "synthetic-reader-apply", password = "synthetic-reader-pass" });
        reader.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", login.GetProperty("token").GetString());
        await factory.SeedUserAsync("synthetic-library-only-apply", "synthetic-reader-pass");
        var otherLogin = await Api(otherReader, "auth/login", new { username = "synthetic-library-only-apply", password = "synthetic-reader-pass" });
        otherReader.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", otherLogin.GetProperty("token").GetString());
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<OpenListDbContext>();
        var readerId = await db.Users.Where(u => u.Username == "synthetic-reader-apply").Select(u => u.Id).SingleAsync();
        await Api(admin, "media/manage/resource-graph/reader-grants", new { requestId = Guid.NewGuid(), userId = readerId, libraryId = ids.Library,
            itemId = 0L, unitId = Guid.Empty, fileId = 0L, allowed = true, expectedRevision = (long?)null });
        var otherId = await db.Users.Where(u => u.Username == "synthetic-library-only-apply").Select(u => u.Id).SingleAsync();
        await Api(admin, "media/manage/resource-graph/reader-grants", new { requestId = Guid.NewGuid(), userId = otherId, libraryId = ids.Library,
            itemId = 0L, unitId = Guid.Empty, fileId = 0L, allowed = true, expectedRevision = (long?)null });
        var manage = "media/manage/standalone-metadata/libraries/" + ids.Library + "/works/" + ids.Item;
        var detail = "media/standalone-metadata/libraries/" + ids.Library + "/works/" + ids.Item;
        var row = (await Api(admin, manage + "/readers")).GetProperty("readers").EnumerateArray()
            .Single(x => x.GetProperty("userId").GetInt64() == readerId);
        var oldGrantRequest = new { requestId = Guid.NewGuid(), userId = readerId, allowed = true,
            libraryRevision = row.GetProperty("libraryRevision").GetInt64(), expectedRevision = (long?)null,
            scopeDigest = row.GetProperty("scopeDigest").GetString() };
        await Api(admin, manage + "/grant", oldGrantRequest);
        // Compute the exact former S2 work-scope digest only in this synthetic
        // fixture, and prove it matches an actual pre-apply review. After the
        // provider revision even a current-form command must be denied.
        async Task<(string Digest, long LibraryRevision)> LegacyScope(long userId)
        {
            string Hash<T>(T value) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
            var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == userId);
            var library = await db.MediaLibraries.AsNoTracking().SingleAsync(l => l.Id == ids.Library);
            var currentWork = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == ids.Item);
            var ownership = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleAsync(o => o.ItemId == ids.Item);
            var member = await db.Set<MediaLibraryItemLink>().AsNoTracking().SingleAsync(m => m.ItemId == ids.Item && m.LibraryId == ids.Library);
            var libGrant = await db.Set<MediaGraphConsumerGrant>().AsNoTracking().SingleAsync(g => g.UserId == userId &&
                g.LibraryId == ids.Library && g.ItemId == 0 && g.UnitId == Guid.Empty && g.FileId == 0);
            var profile = await db.Set<LibraryProfile>().Where(p => p.LibraryId == ids.Library).Select(p => (int?)p.Revision).SingleOrDefaultAsync();
            return (Hash(new { UserId = userId, UserDigest = ContentPlaybackGrantEndpoints.ActorDigest(user),
                LibraryId = library.Id, library.RootIdentity, library.RootVersion, RootPathDigest = Hash(library.Path),
                LibraryCreatedAt = library.CreatedAt.ToUniversalTime(), LibraryUpdatedAt = library.UpdatedAt.ToUniversalTime(),
                ProfileRevision = profile, ItemId = currentWork.Id, CreatedAt = currentWork.CreatedAt.ToUniversalTime(),
                ItemRevision = currentWork.Revision, OwnershipRevision = ownership.Revision, MembershipRevision = member.Revision,
                LibraryGrantRevision = libGrant.Revision, LibraryGrantActor = libGrant.ChangedBy,
                LibraryGrantChangedAt = libGrant.ChangedAt.ToUniversalTime() }), libGrant.Revision);
        }
        var beforeOtherScope = await LegacyScope(otherId);
        var otherRow = (await Api(admin, manage + "/readers")).GetProperty("readers").EnumerateArray()
            .Single(x => x.GetProperty("userId").GetInt64() == otherId);
        await Assert.That(otherRow.GetProperty("scopeDigest").GetString()).IsEqualTo(beforeOtherScope.Digest);
        await Denied(otherReader, detail, 404);
        var visible = await Api(reader, detail);
        await Assert.That(visible.GetProperty("work").GetProperty("revision").GetInt64()).IsEqualTo(2L);
        var historyPath = "media/manage/standalone-works/libraries/" + ids.Library + "/works/" + ids.Item + "/metadata/history";
        await Assert.That((await Api(admin, historyPath)).GetProperty("revisions").GetArrayLength()).IsEqualTo(1);
        var priorItem = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == ids.Item);
        var priorHistory = await db.Set<WorkMetadataRevision>().AsNoTracking().SingleAsync(i => i.ItemId == ids.Item);
        var priorGrants = await db.Set<MediaGraphConsumerGrant>().AsNoTracking().Where(g => g.UserId == readerId).OrderBy(g => g.ItemId).ToListAsync();

        var http = Context(services, admin, ids.Token);
        var host = Host();
        var text = new StandaloneProviderTextRuntime(true, 1);
        var intent = new StandaloneProviderIntentRuntime(true, 1);
        var mount = services.GetRequiredService<MountService>();
        var gate = services.GetRequiredService<IOperationMaintenanceGate>();
        var clock = services.GetRequiredService<TimeProvider>();
        var capture = new StandaloneProviderAuthorityCapture(text, http, db, mount, gate, () => host);
        var journal = new StandaloneProviderIntentJournal(intent, text, http, db, mount, gate, () => host, clock);
        var writer = new StandaloneProviderAtomicApply(new(true, 1), intent, text, http, db, mount, gate, () => host, clock);
        var closedWriter = new StandaloneProviderAtomicApply(new(), intent, text, http, db, mount, gate, () => host, clock);
        var fake = new TextFake();
        var pipeline = new StandaloneProviderTextPipeline(text, capture, fake, clock);
        var request = new StandaloneProviderTextRequest(ids.Library, ids.Item, 2, 1, "tmdb");
        var search = await pipeline.SearchAsync(request);
        await Assert.That(search).IsNotNull();
        var plan = await pipeline.PreviewAsync(search!, "42");
        await Assert.That(plan).IsNotNull();
        var requestId = Guid.NewGuid();
        // Internal code cannot mint a valid application proof with an arbitrary
        // marker, even if it copied the current preview/scope and selected field.
        var counterfeitFields = new StandaloneProviderFieldProposal(
            new("Human corrected", MediaLibraryType.Movie, null, 2025, "Synthetic overview"), "tmdb", "42", ["overview"], new string('A',64));
        var counterfeit = new StandaloneProviderTextPipeline.PreparedDurableConfirmation(new object(),
            new(plan!.OperationId, requestId, request, plan.Search.Authority, counterfeitFields.CandidateDigest, ["overview"]),
            plan.Fields, new("42","Fake candidate",null,2025,"Synthetic overview"), counterfeitFields,
            clock, clock.GetUtcNow().AddMinutes(5), clock.GetTimestamp());
        await Assert.That(await writer.ApplyAsync(counterfeit, default)).IsNull();
        await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(plan!, requestId, ["overview"], journal, closedWriter)).IsNull();
        await Assert.That(fake.Details).IsEqualTo(1);
        await Assert.That(await db.Set<StandaloneProviderTextEvent>().AnyAsync()).IsFalse();
        bool pendingSeen = false;
        fake.AfterDetail = () => pendingSeen = db.Set<StandaloneProviderTextEvent>().AsNoTracking().Any(e => e.OperationId == plan!.OperationId &&
            e.Phase == 1 && e.Status == "pending") && db.Database.CurrentTransaction == null;
        var applied = await pipeline.ConfirmAndApplyIsolatedAsync(plan!, requestId, ["overview"], journal, writer);
        fake.AfterDetail = null;
        await Assert.That(applied).IsNotNull();
        await Assert.That(pendingSeen).IsTrue();
        await Assert.That(applied!.Work.Revision).IsEqualTo(3L);
        await Assert.That(applied.HistoryRevision).IsEqualTo(2L);
        await Assert.That(applied.Work.Overview).IsEqualTo("Synthetic overview");
        await Assert.That(applied.Work.OriginalTitle).IsNull();
        await Assert.That(fake.Details).IsEqualTo(2);
        var item = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == ids.Item);
        await Assert.That(item.Title).IsEqualTo(priorItem.Title);
        await Assert.That(item.Type).IsEqualTo(priorItem.Type);
        await Assert.That(item.CreatedAt).IsEqualTo(priorItem.CreatedAt);
        await Assert.That(item.Year).IsEqualTo(priorItem.Year);
        await Assert.That(item.WorkOrigin == priorItem.WorkOrigin && item.DirectoryPath == null && item.MetadataProvider == null &&
            item.TmdbId == null && item.Code == null && item.PosterPath == null && item.BackdropPath == null).IsTrue();
        var owners = MediaFieldOwners.Parse(item.FieldOwnersJson);
        await Assert.That(owners["original_title"]).IsEqualTo(MediaFieldOwners.Manual);
        await Assert.That(owners["overview"]).IsEqualTo("standalone-provider:tmdb");
        var events = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().Where(e => e.OperationId == plan!.OperationId).OrderBy(e => e.Phase).ToListAsync();
        await Assert.That(events.Count).IsEqualTo(2);
        await Assert.That(StandaloneProviderTextEventRules.MatchingTerminal(events[0], events[1])).IsTrue();
        await Assert.That(events[1].Status).IsEqualTo("applied");
        var revisions = await db.Set<WorkMetadataRevision>().AsNoTracking().Where(r => r.ItemId == ids.Item).OrderBy(r => r.Revision).ToListAsync();
        await Assert.That(revisions.Count).IsEqualTo(2);
        await Assert.That(revisions[0].MetadataJson).IsEqualTo(priorHistory.MetadataJson);
        await Assert.That(revisions[1].Provider).IsEqualTo("standalone_provider_text_v1");
        var receipt = await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleAsync(r => r.RequestId == requestId);
        using var snapshot = JsonDocument.Parse(revisions[1].MetadataJson);
        using var envelope = JsonDocument.Parse(receipt.ResultJson);
        await Assert.That(snapshot.RootElement.GetProperty("Work").GetProperty("Revision").GetInt64()).IsEqualTo(3L);
        await Assert.That(envelope.RootElement.GetProperty("Result").GetProperty("SnapshotDigest").GetString()).IsEqualTo(events[1].SnapshotDigest);
        // A2.2a verifies the actual committed creation/manual/provider prefix.
        // Supply the complete bounded fixture inventory; the verifier neither
        // queries nor grants and all negative-case mutations are detached only.
        var chainReceipts = await db.Set<ResourceGraphReceipt>().AsNoTracking()
            .Where(r => r.ResultJson.Contains("\"Action\":\"standalone_metadata_create\"") ||
                r.ResultJson.Contains("\"Action\":\"standalone_manual_metadata_v1\"") ||
                r.ResultJson.Contains("\"Action\":\"standalone_provider_text_v1\"")).ToListAsync();
        await Assert.That(chainReceipts.Count).IsEqualTo(3);
        bool Valid() => StandaloneProviderHistoryVerifier.VerifyFirstApplication(item, 1, revisions, chainReceipts, events);
        await Assert.That(Valid()).IsTrue();
        await Assert.That(StandaloneProviderHistoryVerifier.VerifyFirstApplication(item, 2, revisions, chainReceipts, events)).IsFalse();
        await Assert.That(StandaloneProviderHistoryVerifier.VerifyFirstApplication(item, 1, revisions, chainReceipts, events.Take(1).ToArray())).IsFalse();
        await Assert.That(StandaloneProviderHistoryVerifier.VerifyFirstApplication(item, 1, revisions, chainReceipts.Take(2).ToArray(), events)).IsFalse();
        await Assert.That(StandaloneProviderHistoryVerifier.VerifyFirstApplication(item, 1, revisions, chainReceipts.Append(chainReceipts[0]).ToArray(), events)).IsFalse();
        await Assert.That(StandaloneProviderHistoryVerifier.VerifyFirstApplication(item, 1, revisions.Take(1).ToArray(), chainReceipts, events)).IsFalse();
        await Assert.That(StandaloneProviderHistoryVerifier.VerifyFirstApplication(item, 1, revisions, chainReceipts, events.Append(events[0]).ToArray())).IsFalse();
        var savedYear = item.Year;
        item.Year = 1900;
        await Assert.That(Valid()).IsFalse();
        item.Year = savedYear;
        var savedOverview = item.Overview;
        item.Overview = "tampered";
        await Assert.That(Valid()).IsFalse();
        item.Overview = savedOverview;
        var savedOwners = item.FieldOwnersJson;
        item.FieldOwnersJson = "{}";
        await Assert.That(Valid()).IsFalse();
        item.FieldOwnersJson = savedOwners;
        var savedManual = revisions[0].MetadataJson;
        revisions[0].MetadataJson = savedManual.Replace("Human corrected", "Tampered title", StringComparison.Ordinal);
        await Assert.That(Valid()).IsFalse();
        revisions[0].MetadataJson = savedManual;
        var savedProvider = revisions[1].MetadataJson;
        revisions[1].MetadataJson = savedProvider.Replace("Synthetic overview", "Tampered overview", StringComparison.Ordinal);
        await Assert.That(Valid()).IsFalse();
        revisions[1].MetadataJson = savedProvider;
        var savedFingerprint = chainReceipts.Single(r => r.RequestId == requestId).Fingerprint;
        chainReceipts.Single(r => r.RequestId == requestId).Fingerprint = new string('B', 64);
        await Assert.That(Valid()).IsFalse();
        chainReceipts.Single(r => r.RequestId == requestId).Fingerprint = savedFingerprint;
        var savedEvent = events[1].SelectionDigest;
        events[1].SelectionDigest = new string('C', 64);
        await Assert.That(Valid()).IsFalse();
        events[1].SelectionDigest = savedEvent;
        var savedTime = events[1].RecordedAt;
        events[1].RecordedAt = savedTime.AddTicks(10);
        await Assert.That(Valid()).IsFalse();
        events[1].RecordedAt = savedTime;
        await Assert.That(Valid()).IsTrue();
        // No new grant or asset; old grants deliberately remain as historical
        // rows yet the earlier item-revision evidence cannot read this result.
        var afterGrants = await db.Set<MediaGraphConsumerGrant>().AsNoTracking().Where(g => g.UserId == readerId).OrderBy(g => g.ItemId).ToListAsync();
        await Assert.That(afterGrants.Select(g => (g.ItemId,g.Revision,g.Allowed)).SequenceEqual(priorGrants.Select(g => (g.ItemId,g.Revision,g.Allowed)))).IsTrue();
        await Denied(reader, detail, 404);
        await Denied(otherReader, detail, 404);
        var browse = "media/standalone-metadata/libraries/" + ids.Library + "/works";
        await Assert.That((await Api(reader, browse)).GetProperty("works").GetArrayLength()).IsEqualTo(0);
        await Assert.That((await Api(otherReader, browse)).GetProperty("works").GetArrayLength()).IsEqualTo(0);
        await Denied(admin, manage + "/readers", 404);
        await Denied(admin, manage + "/grant", 404, oldGrantRequest);
        var afterOtherScope = await LegacyScope(otherId);
        await Assert.That(afterOtherScope.Digest).IsNotEqualTo(beforeOtherScope.Digest);
        var rejectedRequest = Guid.NewGuid();
        await Denied(admin, manage + "/grant", 404, new { requestId = rejectedRequest, userId = otherId, allowed = true,
            libraryRevision = afterOtherScope.LibraryRevision, expectedRevision = (long?)null, scopeDigest = afterOtherScope.Digest });
        await Assert.That(await db.Set<MediaGraphConsumerGrant>().AnyAsync(g => g.UserId == otherId && g.ItemId == ids.Item)).IsFalse();
        await Assert.That(await db.Set<ResourceGraphReceipt>().AnyAsync(r => r.RequestId == rejectedRequest)).IsFalse();
        await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync(r => r.ResultJson.Contains("standalone_metadata_grant_v1"))).IsEqualTo(1);
        await Denied(admin, historyPath, 404);
        await Denied(admin, "media/items/" + ids.Item, 404);
        await Assert.That(await db.Set<WorkMetadataAsset>().AnyAsync(a => a.ItemId == ids.Item)).IsFalse();
        await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(plan!, requestId, ["overview"], journal, writer)).IsNull();
        await Assert.That(fake.Details).IsEqualTo(2);
        await Assert.That(await db.Set<WorkMetadataRevision>().CountAsync(r => r.ItemId == ids.Item)).IsEqualTo(2);
        await VerifyAppliedRestoreAsync(db, services, ids.Item, readerId, item, events);
        await Denied(admin, manage + "/readers", 404);
        await Denied(admin, manage + "/grant", 404, oldGrantRequest);
        await Denied(otherReader, detail, 404);
        await Denied(reader, detail, 404);
    }

    // The database is already proven synthetic by BeforeHost/VerifyHostAsync.
    // Generate real manifest-valid full archives from that sandbox only, then
    // restore the original rows before attempting the rejected restore.
    private static FullBackupService Backup(OpenListDbContext db, IServiceProvider services) =>
        new(db, services.GetRequiredService<OpenList.Core.Configuration.DatabaseConfig>(),
            services.GetRequiredService<BackupMaintenanceGate>(), services.GetRequiredService<TimeProvider>());

    private static async Task<byte[]> ExportBackupAsync(FullBackupService backup)
    {
        using var output = new MemoryStream();
        await backup.ExportAsync(output, null);
        return output.ToArray();
    }

    private static async Task VerifyAppliedRestoreAsync(OpenListDbContext db, IServiceProvider services, long itemId,
        long readerId, MediaItem original, IReadOnlyList<StandaloneProviderTextEvent> ledger)
    {
        var backup = Backup(db, services);
        var good = await ExportBackupAsync(backup);
        var query = db.MediaItems.IgnoreQueryFilters().Where(x => x.Id == itemId);
        var beforeGrants = await db.Set<MediaGraphConsumerGrant>().AsNoTracking().Where(g => g.UserId == readerId).OrderBy(g => g.ItemId).ToListAsync();
        async Task RejectAsync(Func<Task> change, Func<Task> undo)
        {
            byte[] bad;
            await change();
            try { bad = await ExportBackupAsync(backup); }
            finally { await undo(); db.ChangeTracker.Clear(); }
            using var input = new MemoryStream(bad, writable: false);
            var inserted = false;
            backup.BeforeRowInsertAsync = (_, _) => { inserted = true; return Task.CompletedTask; };
            try
            {
                var error = await Assert.ThrowsAsync<BackupException>(() => backup.RestoreAsync(input, null, null));
                await Assert.That(error).IsNotNull();
                await Assert.That(error!.StatusCode).IsEqualTo(409);
                await Assert.That(error.Message.Contains("Standalone provider history restore refused", StringComparison.Ordinal)).IsTrue();
                await Assert.That(inserted).IsTrue();
            }
            finally { backup.BeforeRowInsertAsync = null; }
            await Assert.That(await query.AsNoTracking().AnyAsync(i => i.Revision == original.Revision &&
                i.Title == original.Title && i.Overview == original.Overview && i.FieldOwnersJson == original.FieldOwnersJson)).IsTrue();
            await Assert.That(await db.Set<StandaloneProviderTextEvent>().CountAsync(e => e.ItemId == itemId)).IsEqualTo(2);
            await Assert.That(await db.Set<WorkMetadataAsset>().AnyAsync(a => a.ItemId == itemId)).IsFalse();
            var currentGrants = await db.Set<MediaGraphConsumerGrant>().AsNoTracking().Where(g => g.UserId == readerId).OrderBy(g => g.ItemId).ToListAsync();
            await Assert.That(currentGrants.Select(g => (g.ItemId, g.Revision, g.Allowed))
                .SequenceEqual(beforeGrants.Select(g => (g.ItemId, g.Revision, g.Allowed)))).IsTrue();
        }
        await RejectAsync(async () => { await query.ExecuteUpdateAsync(q => q.SetProperty(i => i.Overview, "Synthetic archive change")); },
            async () => { await query.ExecuteUpdateAsync(q => q.SetProperty(i => i.Overview, original.Overview)); });
        await RejectAsync(async () => { await query.ExecuteUpdateAsync(q => q.SetProperty(i => i.FieldOwnersJson, "{}")); },
            async () => { await query.ExecuteUpdateAsync(q => q.SetProperty(i => i.FieldOwnersJson, original.FieldOwnersJson)); });
        await RejectAsync(async () => { await query.ExecuteUpdateAsync(q => q.SetProperty(i => i.Revision, original.Revision - 1)); },
            async () => { await query.ExecuteUpdateAsync(q => q.SetProperty(i => i.Revision, original.Revision)); });
        var terminal = ledger.Single(e => e.Phase == 2);
        await RejectAsync(async () => { await db.Set<StandaloneProviderTextEvent>().Where(e => e.OperationId == terminal.OperationId && e.Phase == 2).ExecuteDeleteAsync(); },
            async () => { db.Add(terminal); await db.SaveChangesAsync(); });
        // No actual image or source: deliberately invalid synthetic bytes with
        // matching digest test whether an added asset row is rejected by shape.
        byte[] bytes = [1, 2, 3];
        var asset = new WorkMetadataAsset { ItemId = itemId, Revision = original.Revision - 1,
            Kind = "poster", Source = "synthetic", ContentType = "application/octet-stream", Bytes = bytes,
            Digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) };
        await RejectAsync(async () => { db.Add(asset); await db.SaveChangesAsync(); db.ChangeTracker.Clear(); },
            async () => { await db.Set<WorkMetadataAsset>().Where(a => a.ItemId == itemId).ExecuteDeleteAsync(); });

        using var goodInput = new MemoryStream(good, writable: false);
        var result = await backup.RestoreAsync(goodInput, null, null);
        await Assert.That(result.RestoredRows).IsGreaterThan(0);
        await Assert.That(await query.AsNoTracking().AnyAsync(i => i.Revision == original.Revision &&
            i.Overview == original.Overview && i.FieldOwnersJson == original.FieldOwnersJson)).IsTrue();
        var grants = await db.Set<MediaGraphConsumerGrant>().AsNoTracking().Where(g => g.UserId == readerId).OrderBy(g => g.ItemId).ToListAsync();
        await Assert.That(grants.Count).IsEqualTo(beforeGrants.Count);
        await Assert.That(grants.Select(g => (g.ItemId, g.Revision, g.Allowed))
            .SequenceEqual(beforeGrants.Select(g => (g.ItemId, g.Revision + (g.Allowed ? 1 : 0), false)))).IsTrue();
        await Assert.That(await db.Set<StandaloneProviderTextEvent>().CountAsync(e => e.ItemId == itemId)).IsEqualTo(2);
        await Assert.That(await db.Set<WorkMetadataAsset>().AnyAsync(a => a.ItemId == itemId)).IsFalse();
    }
    private sealed class FailAfterAppliedSave : SaveChangesInterceptor
    {
        private bool armed;
        internal bool ObservedSqlBeforeCommit;
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            armed = eventData.Context!.ChangeTracker.Entries<StandaloneProviderTextEvent>().Any(e =>
                e.State == EntityState.Added && e.Entity.Phase == 2 && e.Entity.Status == "applied");
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (armed)
            {
                ObservedSqlBeforeCommit = result >= 4 && eventData.Context!.Database.CurrentTransaction != null;
                throw new InvalidOperationException("Synthetic applied SQL completed; deliberately fail before commit.");
            }
            return base.SavedChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Test]
    public async Task Isolated_apply_real_saved_changes_failure_rolls_back_all_four_writes_and_leaves_pending()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        // SQLite by default; PostgreSQL requires the existing exact isolated DB/role and Npgsql host proof.
        await using var factory = Factory();
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient();
        await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var original = services.GetRequiredService<OpenListDbContext>();
        var fault = new FailAfterAppliedSave();
        // The existing QA helper independently proves the original and exact
        // sibling synthetic connection; the product has no fault callback.
        await using var db = await database.CreateSiblingWithInterceptorAsync(original, fault,
            services.GetRequiredService<BackupMaintenanceGate>());
        var http = Context(services, admin, ids.Token);
        var host = Host();
        var text = new StandaloneProviderTextRuntime(true, 1);
        var intent = new StandaloneProviderIntentRuntime(true, 1);
        var mount = services.GetRequiredService<MountService>();
        var gate = services.GetRequiredService<IOperationMaintenanceGate>();
        var clock = services.GetRequiredService<TimeProvider>();
        var capture = new StandaloneProviderAuthorityCapture(text, http, db, mount, gate, () => host);
        var journal = new StandaloneProviderIntentJournal(intent, text, http, db, mount, gate, () => host, clock);
        var writer = new StandaloneProviderAtomicApply(new(true, 1), intent, text, http, db, mount, gate, () => host, clock);
        var fake = new TextFake();
        var pipeline = new StandaloneProviderTextPipeline(text, capture, fake, clock);
        var request = new StandaloneProviderTextRequest(ids.Library, ids.Item, 2, 1, "tmdb");
        var search = await pipeline.SearchAsync(request);
        await Assert.That(search).IsNotNull();
        var plan = await pipeline.PreviewAsync(search!, "42");
        await Assert.That(plan).IsNotNull();
        var requestId = Guid.NewGuid();
        await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(plan!, requestId, ["overview"], journal, writer)).IsNull();
        await Assert.That(fault.ObservedSqlBeforeCommit).IsTrue();
        await Assert.That(fake.Details).IsEqualTo(2);
        var item = await original.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == ids.Item);
        await Assert.That(item.Revision).IsEqualTo(2L);
        await Assert.That(item.Overview).IsNull();
        var pending = await original.Set<StandaloneProviderTextEvent>().AsNoTracking().SingleAsync(e => e.OperationId == plan!.OperationId);
        await Assert.That(pending.Status).IsEqualTo("pending");
        await Assert.That(await original.Set<ResourceGraphReceipt>().AnyAsync(r => r.RequestId == requestId)).IsFalse();
        await Assert.That(await original.Set<WorkMetadataRevision>().CountAsync(r => r.ItemId == ids.Item)).IsEqualTo(1);
        await Assert.That(await original.Set<MediaGraphConsumerGrant>().AnyAsync(g => g.ItemId == ids.Item)).IsFalse();
        await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(plan!, requestId, ["overview"], journal, writer)).IsNull();
        await Assert.That(fake.Details).IsEqualTo(2);
    }

    // QA-only interceptor on the independently verified sibling synthetic
    // connection; fail immediately before the actual restore transaction commit.
    private sealed class FailBeforeSupersededCommit(Guid operation, bool poster = false) : DbTransactionInterceptor
    {
        internal bool ObservedSupersededBeforeCommit;
        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(System.Data.Common.DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context is not OpenListDbContext db) throw new InvalidOperationException("Synthetic restore context missing.");
            var table = BackupSchema.Included(db).Single(t => BackupSchema.ShortName(t.Name) == (poster ? "standalone_poster_events" : "standalone_provider_text_events"));
            await using var command = transaction.Connection!.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"SELECT COUNT(*) FROM {table.QualifiedName} WHERE {BackupTable.Quote("OperationId")} = @operation AND {BackupTable.Quote("Phase")} = @phase AND {BackupTable.Quote("Status")} = @status";
            BackupSchema.AddParameter(command, "@operation", operation, table.Columns.Single(c => c.Name == "OperationId"));
            BackupSchema.AddParameter(command, "@phase", 2, table.Columns.Single(c => c.Name == "Phase"));
            BackupSchema.AddParameter(command, "@status", "superseded", table.Columns.Single(c => c.Name == "Status"));
            ObservedSupersededBeforeCommit = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) == 1;
            throw new InvalidOperationException("Synthetic superseded SQL completed; deliberate failure before commit.");
        }
    }
    [Test]
    public async Task Isolated_apply_stale_after_fresh_fake_detail_leaves_pending_without_terminal_or_fields()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        // SQLite by default; PostgreSQL requires the existing exact isolated DB/role and Npgsql host proof.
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
        var text = new StandaloneProviderTextRuntime(true, 1);
        var intent = new StandaloneProviderIntentRuntime(true, 1);
        var mount = services.GetRequiredService<MountService>();
        var gate = services.GetRequiredService<IOperationMaintenanceGate>();
        var clock = services.GetRequiredService<TimeProvider>();
        var capture = new StandaloneProviderAuthorityCapture(text, http, db, mount, gate, () => host);
        var journal = new StandaloneProviderIntentJournal(intent, text, http, db, mount, gate, () => host, clock);
        var writer = new StandaloneProviderAtomicApply(new(true, 1), intent, text, http, db, mount, gate, () => host, clock);
        var fake = new TextFake();
        var pipeline = new StandaloneProviderTextPipeline(text, capture, fake, clock);
        var request = new StandaloneProviderTextRequest(ids.Library, ids.Item, 2, 1, "tmdb");
        var search = await pipeline.SearchAsync(request);
        await Assert.That(search).IsNotNull();
        var plan = await pipeline.PreviewAsync(search!, "42");
        await Assert.That(plan).IsNotNull();
        var requestId = Guid.NewGuid();
        fake.AfterDetail = () => host = host with { ConfigurationRevision = host.ConfigurationRevision + 1 };
        await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(plan!, requestId, ["overview"], journal, writer)).IsNull();
        fake.AfterDetail = null;
        await Assert.That(fake.Details).IsEqualTo(2);
        host = originalHost;
        await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(plan!, requestId, ["overview"], journal, writer)).IsNull();
        await Assert.That(fake.Details).IsEqualTo(2);
        var pending = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().SingleAsync(e => e.OperationId == plan!.OperationId);
        await Assert.That(pending.Status).IsEqualTo("pending");
        await Assert.That(await db.Set<ResourceGraphReceipt>().AnyAsync(r => r.RequestId == requestId)).IsFalse();
        await Assert.That(await db.Set<WorkMetadataRevision>().CountAsync(r => r.ItemId == ids.Item)).IsEqualTo(1);
        var item = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == ids.Item);
        await Assert.That(item.Revision).IsEqualTo(2L);
        await Assert.That(item.Overview).IsNull();
        // A2.2b2: same full restore transaction appends a terminal exactly
        // once, only after all existing guards. First prove an actual SQL
        // append is rolled back by a synthetic exception before commit.
        var backup = Backup(db, services);
        var oldArchive = await ExportBackupAsync(backup);
        var failure = new FailBeforeSupersededCommit(pending.OperationId);
        await using (var sibling = await database.CreateSiblingWithInterceptorAsync(db, failure,
            services.GetRequiredService<BackupMaintenanceGate>()))
        {
            using var failedInput = new MemoryStream(oldArchive, writable: false);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Backup(sibling, services).RestoreAsync(failedInput, null, null));
            await Assert.That(error).IsNotNull();
            await Assert.That(error!.Message.Contains("Synthetic superseded SQL completed", StringComparison.Ordinal)).IsTrue();
            await Assert.That(failure.ObservedSupersededBeforeCommit).IsTrue();
        }
        var rolledBack = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().SingleAsync(e => e.OperationId == pending.OperationId);
        await Assert.That(JsonSerializer.Serialize(rolledBack)).IsEqualTo(JsonSerializer.Serialize(pending));
        await Assert.That(await db.Set<ResourceGraphReceipt>().AnyAsync(r => r.RequestId == requestId)).IsFalse();
        await Assert.That(await db.Set<WorkMetadataRevision>().CountAsync(r => r.ItemId == ids.Item)).IsEqualTo(1);

        using var input = new MemoryStream(oldArchive, writable: false);
        await Assert.That((await backup.RestoreAsync(input, null, null)).RestoredRows).IsGreaterThan(0);
        var saved = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().Where(e => e.OperationId == pending.OperationId).OrderBy(e => e.Phase).ToListAsync();
        await Assert.That(saved.Count).IsEqualTo(2);
        await Assert.That(JsonSerializer.Serialize(saved[0])).IsEqualTo(JsonSerializer.Serialize(pending));
        await Assert.That(StandaloneProviderTextEventRules.MatchingTerminal(saved[0], saved[1])).IsTrue();
        await Assert.That(saved[1].Status == "superseded" && saved[1].ResultItemRevision == null &&
            saved[1].ResultHistoryRevision == null && saved[1].SnapshotDigest == null && saved[1].RecordedAt.Offset == TimeSpan.Zero).IsTrue();
        await Assert.That(await db.Set<ResourceGraphReceipt>().AnyAsync(r => r.RequestId == requestId)).IsFalse();
        await Assert.That(await db.Set<WorkMetadataRevision>().CountAsync(r => r.ItemId == ids.Item)).IsEqualTo(1);

        var currentArchive = await ExportBackupAsync(backup);
        using var repeat = new MemoryStream(currentArchive, writable: false);
        await Assert.That((await backup.RestoreAsync(repeat, null, null)).RestoredRows).IsGreaterThan(0);
        using var old = new MemoryStream(oldArchive, writable: false);
        var refused = await Assert.ThrowsAsync<BackupException>(() => backup.RestoreAsync(old, null, null));
        await Assert.That(refused).IsNotNull();
        await Assert.That(refused!.StatusCode).IsEqualTo(409);
        await Assert.That(refused.Message.Contains("archive omits or changes", StringComparison.Ordinal)).IsTrue();
        var after = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().Where(e => e.OperationId == pending.OperationId).OrderBy(e => e.Phase).ToListAsync();
        await Assert.That(JsonSerializer.Serialize(after)).IsEqualTo(JsonSerializer.Serialize(saved));
        await Assert.That(await db.Set<ResourceGraphReceipt>().AnyAsync(r => r.RequestId == requestId)).IsFalse();
        await Assert.That(await db.Set<WorkMetadataRevision>().CountAsync(r => r.ItemId == ids.Item)).IsEqualTo(1);
        var finalWork = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == ids.Item);
        await Assert.That(finalWork.Revision == item.Revision && finalWork.Title == item.Title && finalWork.FieldOwnersJson == item.FieldOwnersJson &&
            finalWork.Overview == item.Overview).IsTrue();
        await Assert.That(fake.Details).IsEqualTo(2);
    }

    [Test]
    public async Task Actual_restore_generation_rejects_old_search_and_preview_on_success_and_failure_without_dispatch()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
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
        var text = new StandaloneProviderTextRuntime(true, 1);
        var intent = new StandaloneProviderIntentRuntime(true, 1);
        var mount = services.GetRequiredService<MountService>();
        var gate = services.GetRequiredService<BackupMaintenanceGate>();
        var clock = services.GetRequiredService<TimeProvider>();
        var capture = new StandaloneProviderAuthorityCapture(text, http, db, mount, gate, () => host);
        var wrongGate = new StandaloneProviderAuthorityCapture(text, http, db, mount, new BackupMaintenanceGate(), () => host);
        var journal = new StandaloneProviderIntentJournal(intent, text, http, db, mount, gate, () => host, clock);
        var writer = new StandaloneProviderAtomicApply(new(true, 1), intent, text, http, db, mount, gate, () => host, clock);
        var fake = new TextFake();
        var pipeline = new StandaloneProviderTextPipeline(text, capture, fake, clock);
        var request = new StandaloneProviderTextRequest(ids.Library, ids.Item, 2, 1, "tmdb");
        var backup = Backup(db, services);
        var archive = await ExportBackupAsync(backup);
        var before = await capture.CaptureCurrentAsync(request, default);
        await Assert.That(before).IsNotNull();
        await Assert.That(before!.RestoreGeneration).IsEqualTo(gate.RestoreGeneration);
        await Assert.That(await wrongGate.CaptureCurrentAsync(request, default)).IsNull();

        // Rejected Busy does not change the generation; accepted restoration
        // does, even when the archive and actual current rows are unchanged.
        using (var lease = gate.TryEnterBackgroundOperation())
        {
            await Assert.That(lease).IsNotNull();
            using var blocked = new MemoryStream(archive, writable: false);
            var error = await Assert.ThrowsAsync<BackupException>(() => backup.RestoreAsync(blocked, null, null));
            await Assert.That(error).IsNotNull();
            await Assert.That(error!.StatusCode).IsEqualTo(409);
            await Assert.That(gate.RestoreGeneration).IsEqualTo(before.RestoreGeneration);
        }
        using (gate.BeginRestore())
        {
            await Assert.That(gate.RestoreGeneration).IsNotEqualTo(before.RestoreGeneration);
            await Assert.That(await capture.CaptureCurrentAsync(request, default)).IsNull();
        }

        async Task CheckOldPlansAsync(bool good)
        {
            var initial = await capture.CaptureCurrentAsync(request, default);
            await Assert.That(initial).IsNotNull();
            var oldSearch = await pipeline.SearchAsync(request);
            var previewSearch = await pipeline.SearchAsync(request);
            await Assert.That(oldSearch).IsNotNull();
            await Assert.That(previewSearch).IsNotNull();
            var oldPreview = await pipeline.PreviewAsync(previewSearch!, "42");
            await Assert.That(oldPreview).IsNotNull();
            var searchCount = fake.Searches;
            var detailCount = fake.Details;
            using var input = new MemoryStream(good ? archive : new byte[] { 1, 2, 3 }, writable: false);
            if (good) await Assert.That((await backup.RestoreAsync(input, null, null)).RestoredRows).IsGreaterThan(0);
            else await Assert.ThrowsAsync<BackupException>(() => backup.RestoreAsync(input, null, null));
            var current = await capture.CaptureCurrentAsync(request, default);
            await Assert.That(current).IsNotNull();
            await Assert.That(current!.RestoreGeneration).IsNotEqualTo(initial!.RestoreGeneration);
            await Assert.That(current with { RestoreGeneration = initial.RestoreGeneration }).IsEqualTo(initial);
            await Assert.That(await pipeline.PreviewAsync(oldSearch!, "42")).IsNull();
            await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(oldPreview!, Guid.NewGuid(), ["overview"], journal, writer)).IsNull();
            await Assert.That(fake.Searches).IsEqualTo(searchCount);
            await Assert.That(fake.Details).IsEqualTo(detailCount);
            await Assert.That(await db.Set<StandaloneProviderTextEvent>().AnyAsync(e => e.ItemId == ids.Item)).IsFalse();
            await Assert.That(await db.Set<WorkMetadataRevision>().CountAsync(r => r.ItemId == ids.Item)).IsEqualTo(1);
        }
        await CheckOldPlansAsync(good: true);
        await CheckOldPlansAsync(good: false);
        var final = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == ids.Item);
        await Assert.That(final.Revision == 2 && final.Overview == null && final.Title == "Human corrected").IsTrue();
    }

    [Test]
    public async Task Actual_restore_during_inflight_fake_detail_supersedes_intent_and_rejects_old_result()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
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
        var text = new StandaloneProviderTextRuntime(true, 1);
        var intent = new StandaloneProviderIntentRuntime(true, 1);
        var mount = services.GetRequiredService<MountService>();
        var gate = services.GetRequiredService<BackupMaintenanceGate>();
        var clock = services.GetRequiredService<TimeProvider>();
        var capture = new StandaloneProviderAuthorityCapture(text, http, db, mount, gate, () => host);
        var journal = new StandaloneProviderIntentJournal(intent, text, http, db, mount, gate, () => host, clock);
        var writer = new StandaloneProviderAtomicApply(new(true, 1), intent, text, http, db, mount, gate, () => host, clock);
        var fake = new TextFake();
        var pipeline = new StandaloneProviderTextPipeline(text, capture, fake, clock);
        var request = new StandaloneProviderTextRequest(ids.Library, ids.Item, 2, 1, "tmdb");
        var search = await pipeline.SearchAsync(request);
        await Assert.That(search).IsNotNull();
        var preview = await pipeline.PreviewAsync(search!, "42");
        await Assert.That(preview).IsNotNull();
        var requestId = Guid.NewGuid();
        var backup = Backup(db, services);
        bool restoreReturned = false;
        fake.AfterDetailAsync = async () =>
        {
            await Assert.That(await db.Set<StandaloneProviderTextEvent>().AsNoTracking().AnyAsync(e => e.RequestId == requestId && e.Phase == 1)).IsTrue();
            await Assert.That(db.Database.CurrentTransaction).IsNull();
            using var archivedPending = new MemoryStream(await ExportBackupAsync(backup), writable: false);
            await Assert.That((await backup.RestoreAsync(archivedPending, null, null)).RestoredRows).IsGreaterThan(0);
            restoreReturned = true;
        };
        await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(preview!, requestId, ["overview"], journal, writer)).IsNull();
        fake.AfterDetailAsync = null;
        await Assert.That(restoreReturned).IsTrue();
        await Assert.That(fake.Details).IsEqualTo(2); // Already-started fake cannot be unsent.
        await Assert.That(gate.RestoreGeneration).IsNotEqualTo(search!.Authority.RestoreGeneration);
        var pair = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().Where(e => e.RequestId == requestId).OrderBy(e => e.Phase).ToListAsync();
        await Assert.That(pair.Count).IsEqualTo(2);
        await Assert.That(StandaloneProviderTextEventRules.MatchingTerminal(pair[0], pair[1]) && pair[1].Status == "superseded").IsTrue();
        await Assert.That(await db.Set<ResourceGraphReceipt>().AnyAsync(r => r.RequestId == requestId)).IsFalse();
        await Assert.That(await db.Set<WorkMetadataRevision>().CountAsync(r => r.ItemId == ids.Item)).IsEqualTo(1);
        var item = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == ids.Item);
        await Assert.That(item.Revision == 2 && item.Overview == null && item.Title == "Human corrected").IsTrue();
        await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(preview!, requestId, ["overview"], journal, writer)).IsNull();
        await Assert.That(fake.Details).IsEqualTo(2);
    }

    [Test]
    public async Task Poster_authority_is_independent_current_first_applied_admin_scope_only()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory(readerFixture: true);
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient();
        await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token);
        var host = Host();
        var text = new StandaloneProviderTextRuntime(true, 1);
        var intent = new StandaloneProviderIntentRuntime(true, 1);
        var mount = services.GetRequiredService<MountService>();
        var gate = services.GetRequiredService<BackupMaintenanceGate>();
        var clock = services.GetRequiredService<TimeProvider>();
        var textCapture = new StandaloneProviderAuthorityCapture(text, http, db, mount, gate, () => host);
        var journal = new StandaloneProviderIntentJournal(intent, text, http, db, mount, gate, () => host, clock);
        var writer = new StandaloneProviderAtomicApply(new(true, 1), intent, text, http, db, mount, gate, () => host, clock);
        var fake = new TextFake();
        var pipeline = new StandaloneProviderTextPipeline(text, textCapture, fake, clock);
        var textRequest = new StandaloneProviderTextRequest(ids.Library, ids.Item, 2, 1, "tmdb");
        var poster = new StandalonePosterAuthorityCapture(new(true, 1), http, db, mount, gate, () => host);
        var request = new StandalonePosterRequest(ids.Library, ids.Item, 3, 1, "tmdb", "poster");
        await Assert.That(await poster.CaptureAsync(request with { ItemRevision = 2 })).IsNull();
        var search = await pipeline.SearchAsync(textRequest);
        await Assert.That(search).IsNotNull();
        var preview = await pipeline.PreviewAsync(search!, "42");
        await Assert.That(preview).IsNotNull();
        var requestId = Guid.NewGuid();
        var applied = await pipeline.ConfirmAndApplyIsolatedAsync(preview!, requestId, ["overview"], journal, writer);
        await Assert.That(applied).IsNotNull();
        var stamp = await poster.CaptureAsync(request);
        await Assert.That(stamp).IsNotNull();
        await Assert.That(stamp!.Work.Revision).IsEqualTo(3L);
        await Assert.That(stamp.ExternalId).IsEqualTo("42");
        await Assert.That(stamp.TextRequestId).IsEqualTo(requestId);
        await Assert.That(stamp.TextOperationId).IsEqualTo(preview!.OperationId);
        await Assert.That(stamp.SnapshotDigest.Length).IsEqualTo(64);
        await Assert.That(stamp.ChainDigest.Length).IsEqualTo(64);
        await Assert.That(stamp.OwnerRevision > 0 && stamp.MembershipRevision > 0 && stamp.HistoryRevision == 2).IsTrue();
        await Assert.That(await poster.CaptureAsync(request)).IsEqualTo(stamp);
        await Assert.That(await textCapture.CaptureCurrentAsync(textRequest with { ItemRevision = 3 }, default)).IsNull();
        await Assert.That(await new StandalonePosterAuthorityCapture(new(), http, db, mount, gate, () => host).CaptureAsync(request)).IsNull();
        await Assert.That(await new StandalonePosterAuthorityCapture(new(true, 2), http, db, mount, gate, () => host).CaptureAsync(request)).IsNull();
        await Assert.That(await new StandalonePosterAuthorityCapture(new(true, 1), http, db, mount, new BackupMaintenanceGate(), () => host).CaptureAsync(request)).IsNull();
        await Assert.That(await poster.CaptureAsync(request with { ItemRevision = 2 })).IsNull();
        await Assert.That(await poster.CaptureAsync(request with { PolicyRevision = 2 })).IsNull();
        await Assert.That(await poster.CaptureAsync(request with { LibraryId = ids.Library + 1 })).IsNull();
        await Assert.That(await poster.CaptureAsync(request with { Source = "code" })).IsNull();
        await Assert.That(await poster.CaptureAsync(request with { Kind = "backdrop" })).IsNull();
        var savedHost = host;
        host = host with { PluginId = "untrusted" };
        await Assert.That(await poster.CaptureAsync(request)).IsNull();
        host = savedHost with { ConfigurationRevision = 2 };
        var changedHost = await poster.CaptureAsync(request);
        await Assert.That(changedHost).IsNotNull();
        await Assert.That(changedHost).IsNotEqualTo(stamp);
        host = savedHost;
        http.Request.Headers.Authorization = "invalid synthetic token";
        await Assert.That(await poster.CaptureAsync(request)).IsNull();
        http.Request.Headers.Authorization = ids.Token;
        using (gate.BeginRestore())
            await Assert.That(await poster.CaptureAsync(request)).IsNull();
        var afterEpoch = await poster.CaptureAsync(request);
        await Assert.That(afterEpoch).IsNotNull();
        await Assert.That(afterEpoch!.RestoreGeneration).IsNotEqualTo(stamp.RestoreGeneration);
        await Assert.That(afterEpoch with { RestoreGeneration = stamp.RestoreGeneration }).IsEqualTo(stamp);
        var policy = await db.Set<PrimaryMetadataPolicy>().SingleAsync(p => p.LibraryId == ids.Library);
        policy.SourcesJson = "[]";
        await db.SaveChangesAsync();
        await Assert.That(await poster.CaptureAsync(request)).IsNull();
        policy.SourcesJson = "[\"tmdb\"]";
        await db.SaveChangesAsync();
        var profile = await db.Set<LibraryProfile>().SingleAsync(p => p.LibraryId == ids.Library);
        profile.Offline = true;
        await db.SaveChangesAsync();
        await Assert.That(await poster.CaptureAsync(request)).IsNull();
        profile.Offline = false;
        await db.SaveChangesAsync();
        var owner = await db.Set<MediaWorkOwnership>().SingleAsync(o => o.ItemId == ids.Item);
        owner.Revision++;
        await db.SaveChangesAsync();
        await Assert.That(await poster.CaptureAsync(request)).IsNull();
        owner.Revision--;
        await db.SaveChangesAsync();
        var member = await db.Set<MediaLibraryItemLink>().SingleAsync(m => m.ItemId == ids.Item);
        member.Revision++;
        await db.SaveChangesAsync();
        await Assert.That(await poster.CaptureAsync(request)).IsNull();
        member.Revision--;
        await db.SaveChangesAsync();
        // A corrupt persisted row can exist despite the unchanged tracked EF
        // append-only guard. Alter only this fixture's exact synthetic receipt.
        var receipt = await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleAsync(r => r.RequestId == requestId);
        var original = receipt.ResultJson;
        var corrupt = original.Replace("standalone_provider_text_v1", "standalone_provider_text_unknown", StringComparison.Ordinal);
        await Assert.That(await db.Set<ResourceGraphReceipt>().Where(r => r.RequestId == requestId)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.ResultJson, corrupt))).IsEqualTo(1);
        await Assert.That(await poster.CaptureAsync(request)).IsNull();
        await Assert.That(await db.Set<ResourceGraphReceipt>().Where(r => r.RequestId == requestId)
            .ExecuteUpdateAsync(set => set.SetProperty(r => r.ResultJson, original))).IsEqualTo(1);
        await Assert.That(await poster.CaptureAsync(request)).IsNotNull();
        // No new authority or asset, no extra transport, no ordinary source.
        await Assert.That(fake.Searches).IsEqualTo(1);
        await Assert.That(fake.Details).IsEqualTo(2);
        await Assert.That(await db.Set<MediaGraphConsumerGrant>().AnyAsync(g => g.ItemId == ids.Item)).IsFalse();
        await Assert.That(await db.Set<WorkMetadataAsset>().AnyAsync(a => a.ItemId == ids.Item)).IsFalse();
        await Assert.That(await db.Set<WorkMetadataOperation>().AnyAsync(a => a.ItemId == ids.Item)).IsFalse();
        await Assert.That(await db.Set<WorkMetadataRevision>().CountAsync(r => r.ItemId == ids.Item)).IsEqualTo(2);
        await Assert.That(await db.Set<StandaloneProviderTextEvent>().CountAsync(r => r.ItemId == ids.Item)).IsEqualTo(2);
    }

    private sealed class PosterClock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now = now;
        internal long Stamp;
        public override DateTimeOffset GetUtcNow() => Now;
        public override long GetTimestamp() => Stamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        internal void Advance(TimeSpan span) { Now += span; Stamp += span.Ticks; }
    }

    private sealed class PosterFake : IStandalonePosterSyntheticTransport
    {
        internal int Describes, Fetches;
        internal Guid DescriptorId = Guid.NewGuid();
        internal string DetailDigest = new('A', 64);
        internal byte[] Bytes = StandalonePosterPngVerifierTests.SyntheticRgbPoster();
        internal string Mime = "image/png";
        internal Func<StandalonePosterDescriptor, StandalonePosterDescriptor>? AlterDescriptor;
        internal Func<StandalonePosterSyntheticBuffer, StandalonePosterSyntheticBuffer>? AlterBuffer;
        internal Action? AfterDescribe, AfterFetch;
        internal Func<Task>? AfterFetchAsync;
        public Task<StandalonePosterDescriptor?> DescribeAsync(StandalonePosterDescriptorQuery query, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested(); Describes++;
            var descriptor = new StandalonePosterDescriptor(DescriptorId, query, DetailDigest);
            descriptor = AlterDescriptor?.Invoke(descriptor) ?? descriptor;
            AfterDescribe?.Invoke();
            return Task.FromResult<StandalonePosterDescriptor?>(descriptor);
        }
        public async Task<StandalonePosterSyntheticBuffer?> FetchSyntheticAsync(StandalonePosterDescriptor descriptor, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested(); Fetches++;
            var buffer = new StandalonePosterSyntheticBuffer(descriptor, Mime,
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Bytes)), Bytes);
            buffer = AlterBuffer?.Invoke(buffer) ?? buffer;
            AfterFetch?.Invoke();
            if (AfterFetchAsync != null) await AfterFetchAsync();
            return buffer;
        }
    }

    [Test]
    public async Task Poster_explicit_one_use_approval_and_fresh_bound_synthetic_png_only()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory(readerFixture: true);
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient();
        await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token);
        var host = Host();
        var text = new StandaloneProviderTextRuntime(true, 1);
        var intent = new StandaloneProviderIntentRuntime(true, 1);
        var mount = services.GetRequiredService<MountService>();
        var gate = services.GetRequiredService<BackupMaintenanceGate>();
        var clock = services.GetRequiredService<TimeProvider>();
        var textCapture = new StandaloneProviderAuthorityCapture(text, http, db, mount, gate, () => host);
        var journal = new StandaloneProviderIntentJournal(intent, text, http, db, mount, gate, () => host, clock);
        var writer = new StandaloneProviderAtomicApply(new(true, 1), intent, text, http, db, mount, gate, () => host, clock);
        var textFake = new TextFake();
        var textPipeline = new StandaloneProviderTextPipeline(text, textCapture, textFake, clock);
        var textRequest = new StandaloneProviderTextRequest(ids.Library, ids.Item, 2, 1, "tmdb");
        var runtime = new StandalonePosterRuntime(true, 1);
        var capture = new StandalonePosterAuthorityCapture(runtime, http, db, mount, gate, () => host);
        var fake = new PosterFake();
        var posterClock = new PosterClock(clock.GetUtcNow());
        var poster = new StandalonePosterPipeline(runtime, capture, fake, posterClock);
        var request = new StandalonePosterRequest(ids.Library, ids.Item, 3, 1, "tmdb", "poster");
        await Assert.That(await poster.PrepareAsync(request with { ItemRevision = 2 })).IsNull();
        await Assert.That(fake.Describes).IsEqualTo(0);
        var search = await textPipeline.SearchAsync(textRequest);
        await Assert.That(search).IsNotNull();
        var compare = await textPipeline.PreviewAsync(search!, "42");
        await Assert.That(compare).IsNotNull();
        await Assert.That(await textPipeline.ConfirmAndApplyIsolatedAsync(compare!, Guid.NewGuid(), ["overview"], journal, writer)).IsNotNull();
        await Assert.That(await new StandalonePosterPipeline(new(), capture, fake, posterClock).PrepareAsync(request)).IsNull();
        await Assert.That(await poster.PrepareAsync(request with { Kind = "backdrop" })).IsNull();
        await Assert.That(fake.Describes).IsEqualTo(0);
        fake.AlterDescriptor = d => d with { Query = d.Query with { ExternalId = "43" } };
        await Assert.That(await poster.PrepareAsync(request)).IsNull();
        fake.AlterDescriptor = null;
        async Task<StandalonePosterPipeline.Preview> Make()
        {
            var p = await poster.PrepareAsync(request);
            await Assert.That(p).IsNotNull();
            return p!;
        }
        static StandalonePosterApproval Approve(StandalonePosterPipeline.Preview p) => new(p.Nonce, p.Descriptor.Id, "poster", true);
        var p = await Make();
        var other = new StandalonePosterPipeline(runtime, capture, fake, posterClock);
        await Assert.That(await other.ConfirmAsync(p, Approve(p))).IsNull();
        await Assert.That(await poster.ConfirmAsync(p, Approve(p) with { Approved = false })).IsNull();
        await Assert.That(await poster.ConfirmAsync(p, Approve(p))).IsNull();
        p = await Make(); await Assert.That(await poster.ConfirmAsync(p, Approve(p) with { PreviewNonce = Guid.NewGuid() })).IsNull();
        await Assert.That(await poster.ConfirmAsync(p, Approve(p))).IsNull();
        p = await Make(); await Assert.That(await poster.ConfirmAsync(p, Approve(p) with { Kind = "backdrop" })).IsNull();
        p = await Make(); await Assert.That(await poster.ConfirmAsync(p, Approve(p) with { DescriptorId = Guid.NewGuid() })).IsNull();
        p = await Make(); posterClock.Advance(TimeSpan.FromMinutes(6));
        await Assert.That(await poster.ConfirmAsync(p, Approve(p))).IsNull();
        p = await Make(); var savedHost = host; host = host with { ConfigurationRevision = 2 };
        await Assert.That(await poster.ConfirmAsync(p, Approve(p))).IsNull(); host = savedHost;
        p = await Make(); http.Request.Headers.Authorization = "invalid synthetic token";
        await Assert.That(await poster.ConfirmAsync(p, Approve(p))).IsNull(); http.Request.Headers.Authorization = ids.Token;
        p = await Make(); fake.DetailDigest = new('B', 64);
        await Assert.That(await poster.ConfirmAsync(p, Approve(p))).IsNull(); fake.DetailDigest = new('A', 64);
        p = await Make(); fake.AfterDescribe = () => host = savedHost with { ConfigurationRevision = 2 };
        await Assert.That(await poster.ConfirmAsync(p, Approve(p))).IsNull(); fake.AfterDescribe = null; host = savedHost;
        p = await Make(); fake.AfterDescribe = () => posterClock.Advance(TimeSpan.FromSeconds(16));
        await Assert.That(await poster.ConfirmAsync(p, Approve(p))).IsNull(); fake.AfterDescribe = null;
        await Assert.That(fake.Fetches).IsEqualTo(0);
        var valid = fake.Bytes.ToArray();
        p = await Make(); fake.AlterBuffer = b => b with { Descriptor = b.Descriptor with { Id = Guid.NewGuid() } };
        await Assert.That(await poster.ConfirmAsync(p, Approve(p))).IsNull(); fake.AlterBuffer = null;
        p = await Make(); fake.Mime = "image/jpeg";
        await Assert.That(await poster.ConfirmAsync(p, Approve(p))).IsNull(); fake.Mime = "image/png";
        p = await Make(); fake.AlterBuffer = b => b with { SourceSha256 = new string('0', 64) };
        await Assert.That(await poster.ConfirmAsync(p, Approve(p))).IsNull(); fake.AlterBuffer = null;
        p = await Make(); fake.Bytes = new byte[2 * 1024 * 1024 + 1];
        await Assert.That(await poster.ConfirmAsync(p, Approve(p))).IsNull();
        p = await Make(); fake.Bytes = valid.Concat(new byte[] { 0 }).ToArray();
        await Assert.That(await poster.ConfirmAsync(p, Approve(p))).IsNull(); fake.Bytes = valid.ToArray();
        p = await Make(); fake.AfterFetch = () => { using var accepted = gate.BeginRestore(); };
        await Assert.That(await poster.ConfirmAsync(p, Approve(p))).IsNull(); fake.AfterFetch = null;
        p = await Make(); fake.AfterFetch = () => posterClock.Advance(TimeSpan.FromSeconds(16));
        await Assert.That(await poster.ConfirmAsync(p, Approve(p))).IsNull(); fake.AfterFetch = null;
        p = await Make(); var cancelled = new CancellationToken(true);
        await Assert.ThrowsAsync<OperationCanceledException>(() => poster.ConfirmAsync(p, Approve(p), cancelled));
        await Assert.That(await poster.ConfirmAsync(p, Approve(p))).IsNull();
        p = await Make(); var source = fake.Bytes;
        var candidate = await poster.ConfirmAsync(p, Approve(p));
        await Assert.That(candidate).IsNotNull();
        await Assert.That(candidate!.Width == 1 && candidate.Height == 1 && candidate.Channels == 3).IsTrue();
        await Assert.That(candidate.SourceSha256).IsEqualTo(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(valid)));
        var clean = candidate.CopyCanonicalBytes();
        await Assert.That(candidate.CanonicalSha256).IsEqualTo(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(clean)));
        await Assert.That(candidate.CanonicalSha256).IsNotEqualTo(candidate.SourceSha256);
        source[0] = 0; clean[0] = 0;
        await Assert.That(candidate.CopyCanonicalBytes()[0]).IsEqualTo((byte)137);
        await Assert.That(await poster.ConfirmAsync(p, Approve(p))).IsNull();
        await Assert.That(fake.Fetches).IsEqualTo(8);
        await Assert.That(textFake.Searches).IsEqualTo(1); await Assert.That(textFake.Details).IsEqualTo(2);
        await Assert.That(await db.Set<MediaGraphConsumerGrant>().AnyAsync(g => g.ItemId == ids.Item)).IsFalse();
        await Assert.That(await db.Set<WorkMetadataAsset>().AnyAsync(a => a.ItemId == ids.Item)).IsFalse();
        await Assert.That(await db.Set<WorkMetadataOperation>().AnyAsync(a => a.ItemId == ids.Item)).IsFalse();
        await Assert.That(await db.Set<WorkMetadataRevision>().CountAsync(r => r.ItemId == ids.Item)).IsEqualTo(2);
        await Assert.That(await db.Set<StandaloneProviderTextEvent>().CountAsync(r => r.ItemId == ids.Item)).IsEqualTo(2);
    }

    private static async Task SeedFirstPosterText(OpenListDbContext db, HttpContext http, MountService mount,
        BackupMaintenanceGate gate, StandaloneProviderHostStamp host, TimeProvider clock, long library, long item)
    {
        var text = new StandaloneProviderTextRuntime(true, 1);
        var intent = new StandaloneProviderIntentRuntime(true, 1);
        var capture = new StandaloneProviderAuthorityCapture(text, http, db, mount, gate, () => host);
        var journal = new StandaloneProviderIntentJournal(intent, text, http, db, mount, gate, () => host, clock);
        var writer = new StandaloneProviderAtomicApply(new(true, 1), intent, text, http, db, mount, gate, () => host, clock);
        var fake = new TextFake();
        var pipeline = new StandaloneProviderTextPipeline(text, capture, fake, clock);
        var search = await pipeline.SearchAsync(new(library, item, 2, 1, "tmdb"));
        await Assert.That(search).IsNotNull();
        var compare = await pipeline.PreviewAsync(search!, "42");
        await Assert.That(compare).IsNotNull();
        await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(compare!, Guid.NewGuid(), ["overview"], journal, writer)).IsNotNull();
        await Assert.That(fake.Searches).IsEqualTo(1); await Assert.That(fake.Details).IsEqualTo(2);
    }

    private static StandalonePosterApproval ApprovePoster(StandalonePosterPipeline.Preview p) => new(p.Nonce, p.Descriptor.Id, "poster", true);
    private static async Task PosterTextUnchanged(OpenListDbContext db, long itemId)
    {
        var item = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == itemId);
        await Assert.That(item.Revision == 3 && item.DirectoryPath == null && item.PosterPath == null && item.Overview == "Synthetic overview").IsTrue();
        await Assert.That(await db.Set<StandaloneProviderTextEvent>().CountAsync(e => e.ItemId == itemId)).IsEqualTo(2);
        await Assert.That(await db.Set<WorkMetadataRevision>().CountAsync(e => e.ItemId == itemId)).IsEqualTo(2);
        await Assert.That(await db.Set<StandalonePosterObject>().AnyAsync(e => e.ItemId == itemId)).IsFalse();
        await Assert.That(await db.Set<WorkMetadataAsset>().AnyAsync(e => e.ItemId == itemId)).IsFalse();
        await Assert.That(await db.Set<MediaGraphConsumerGrant>().AnyAsync(e => e.ItemId == itemId)).IsFalse();
    }

    [Test]
    public async Task Poster_durable_intent_precedes_fresh_descriptor_and_fetch_and_cross_context_replay_denied()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory(readerFixture: true);
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var db = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token); var host = Host();
        var mount = services.GetRequiredService<MountService>(); var gate = services.GetRequiredService<BackupMaintenanceGate>();
        var clock = services.GetRequiredService<TimeProvider>();
        await SeedFirstPosterText(db, http, mount, gate, host, clock, ids.Library, ids.Item);
        var runtime = new StandalonePosterRuntime(true, 1);
        var capture = new StandalonePosterAuthorityCapture(runtime, http, db, mount, gate, () => host);
        var journal = new StandalonePosterIntentJournal(new(true, 1), runtime, http, db, mount, gate, () => host, clock);
        var fake = new PosterFake(); var pipeline = new StandalonePosterPipeline(runtime, capture, fake, clock);
        var request = new StandalonePosterRequest(ids.Library, ids.Item, 3, 1, "tmdb", "poster");
        async Task<StandalonePosterPipeline.Preview> Make()
        {
            var p = await pipeline.PrepareAsync(request); await Assert.That(p).IsNotNull(); return p!;
        }
        var p = await Make(); var requestId = Guid.NewGuid();
        // A copied exact stamp/descriptor/approval is not issued authorization.
        var forged = new StandalonePosterPipeline.PreparedPosterIntent(new object(),
            new(Guid.NewGuid(), requestId, p.Authority, p.Descriptor, ApprovePoster(p), p.Nonce),
            clock, clock.GetUtcNow().AddMinutes(5), clock.GetTimestamp(), clock.GetUtcNow().AddSeconds(15), clock.GetTimestamp());
        await Assert.That(await journal.BeginAsync(forged, default)).IsNull();
        var closed = new StandalonePosterIntentJournal(new(), runtime, http, db, mount, gate, () => host, clock);
        await Assert.That(await pipeline.ConfirmWithDurableIntentAsync(p, ApprovePoster(p), requestId, closed)).IsNull();
        p = await Make(); await Assert.That(await pipeline.ConfirmWithDurableIntentAsync(p, ApprovePoster(p) with { Approved = false }, requestId, journal)).IsNull();
        p = await Make(); await Assert.That(await pipeline.ConfirmWithDurableIntentAsync(p, ApprovePoster(p), p.Authority.TextRequestId, journal)).IsNull();
        await Assert.That(fake.Fetches).IsEqualTo(0);
        await Assert.That(await db.Set<StandalonePosterEvent>().AnyAsync()).IsFalse();
        await using var siblingScope = factory.Services.CreateAsyncScope();
        var siblingServices = siblingScope.ServiceProvider; var sibling = siblingServices.GetRequiredService<OpenListDbContext>();
        var siblingHttp = Context(siblingServices, admin, ids.Token);
        var siblingCapture = new StandalonePosterAuthorityCapture(runtime, siblingHttp, sibling, mount, gate, () => host);
        var siblingJournal = new StandalonePosterIntentJournal(new(true, 1), runtime, siblingHttp, sibling, mount, gate, () => host, clock);
        var otherFake = new PosterFake(); var other = new StandalonePosterPipeline(runtime, siblingCapture, otherFake, clock);
        var otherPreview = await other.PrepareAsync(request); await Assert.That(otherPreview).IsNotNull();
        p = await Make(); var observedBeforeDescribe = false; var observedBeforeFetch = false;
        bool VisiblePending() => db.Database.CurrentTransaction == null && sibling.Database.CurrentTransaction == null &&
            sibling.Set<StandalonePosterEvent>().AsNoTracking().Count(e => e.RequestId == requestId && e.Phase == 1 && e.Status == "pending") == 1;
        fake.AfterDescribe = () => observedBeforeDescribe = VisiblePending(); fake.AfterFetch = () => observedBeforeFetch = VisiblePending();
        var result = await pipeline.ConfirmWithDurableIntentAsync(p, ApprovePoster(p), requestId, journal);
        fake.AfterDescribe = null; fake.AfterFetch = null;
        await Assert.That(result).IsNotNull();
        await Assert.That(observedBeforeDescribe && observedBeforeFetch).IsTrue();
        await Assert.That(fake.Fetches).IsEqualTo(1);
        await Assert.That(result!.CanonicalSha256.Length).IsEqualTo(64);
        var row = await sibling.Set<StandalonePosterEvent>().AsNoTracking().SingleAsync(e => e.RequestId == requestId);
        await Assert.That(row.OperationId).IsEqualTo(result.OperationId);
        await Assert.That(StandalonePosterEvidenceRules.Valid(row) && row.Phase == 1 && row.Status == "pending" && row.AssetRevision == null).IsTrue();
        await Assert.That(row.TextRequestId).IsEqualTo(p.Authority.TextRequestId);
        await Assert.That(row.ScopeDigest.Length == 64 && row.DescriptorDigest.Length == 64 && row.ApprovalDigest.Length == 64).IsTrue();
        await Assert.That(await other.ConfirmWithDurableIntentAsync(otherPreview!, ApprovePoster(otherPreview!), requestId, siblingJournal)).IsNull();
        var newOther = await other.PrepareAsync(request); await Assert.That(newOther).IsNotNull();
        await Assert.That(await other.ConfirmWithDurableIntentAsync(newOther!, ApprovePoster(newOther!), Guid.NewGuid(), siblingJournal)).IsNull();
        await Assert.That(otherFake.Describes).IsEqualTo(2); await Assert.That(otherFake.Fetches).IsEqualTo(0);
        await Assert.That(await pipeline.ConfirmWithDurableIntentAsync(p, ApprovePoster(p), requestId, journal)).IsNull();
        await Assert.That(fake.Fetches).IsEqualTo(1);
        // Actual DB unique index independently rejects another synthetic row
        // from the other DbContext, even with different operation/request IDs.
        var clone = JsonSerializer.Deserialize<StandalonePosterEvent>(JsonSerializer.Serialize(row))!;
        clone.OperationId = Guid.NewGuid(); clone.RequestId = Guid.NewGuid(); sibling.Add(clone);
        bool refused = false;
        try { await sibling.SaveChangesAsync(); }
        catch (DbUpdateException ex) when (ex.InnerException is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 } or Npgsql.PostgresException { SqlState: "23505" }) { refused = true; }
        await Assert.That(refused).IsTrue(); sibling.ChangeTracker.Clear();
        await Assert.That(await sibling.Set<StandalonePosterEvent>().CountAsync()).IsEqualTo(1);
        await PosterTextUnchanged(sibling, ids.Item);
    }

    private sealed class FailAfterPosterIntentCommit : DbTransactionInterceptor
    {
        internal bool ObservedActualCommit;
        public override Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction,
            TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<StandalonePosterEvent>().Any(e => e.Entity.Phase == 1))
            {
                ObservedActualCommit = true;
                throw new InvalidOperationException("Synthetic unknown outcome after actual poster intent commit.");
            }
            return base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
        }
    }

    [Test]
    public Task Poster_durable_unknown_commit_stays_pending_without_dispatch() => PosterDurableFailure("unknown");

    [Test]
    public Task Poster_durable_failed_fetch_stays_pending_without_redispatch() => PosterDurableFailure("bad-digest");

    [Test]
    public Task Poster_durable_inflight_restore_generation_stays_pending_without_redispatch() => PosterDurableFailure("restore");

    [Test]
    public Task Poster_durable_cancelled_fetch_stays_pending_without_redispatch() => PosterDurableFailure("cancel");

    private async Task PosterDurableFailure(string mode)
    {
        bool unknownCommit = mode == "unknown";
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory(); factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var original = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token); var host = Host();
        var mount = services.GetRequiredService<MountService>(); var gate = services.GetRequiredService<BackupMaintenanceGate>();
        var clock = services.GetRequiredService<TimeProvider>();
        await SeedFirstPosterText(original, http, mount, gate, host, clock, ids.Library, ids.Item);
        var fault = new FailAfterPosterIntentCommit();
        await using var sibling = unknownCommit ? await database.CreateSiblingWithInterceptorAsync(original, fault, gate) : null;
        var db = sibling ?? original;
        var runtime = new StandalonePosterRuntime(true, 1);
        var capture = new StandalonePosterAuthorityCapture(runtime, http, db, mount, gate, () => host);
        var journal = new StandalonePosterIntentJournal(new(true, 1), runtime, http, db, mount, gate, () => host, clock);
        var fake = new PosterFake(); var pipeline = new StandalonePosterPipeline(runtime, capture, fake, clock);
        var request = new StandalonePosterRequest(ids.Library, ids.Item, 3, 1, "tmdb", "poster");
        var preview = await pipeline.PrepareAsync(request); await Assert.That(preview).IsNotNull();
        using var cancelled = new CancellationTokenSource();
        if (mode == "bad-digest") fake.AlterBuffer = b => b with { SourceSha256 = new string('0', 64) };
        if (mode == "restore") fake.AfterFetch = () => { using var accepted = gate.BeginRestore(); };
        if (mode == "cancel") fake.AfterFetch = () => cancelled.Cancel();
        var requestId = Guid.NewGuid();
        if (mode == "cancel") await Assert.ThrowsAsync<OperationCanceledException>(() =>
            pipeline.ConfirmWithDurableIntentAsync(preview!, ApprovePoster(preview!), requestId, journal, cancelled.Token));
        else await Assert.That(await pipeline.ConfirmWithDurableIntentAsync(preview!, ApprovePoster(preview!), requestId, journal)).IsNull();
        await Assert.That(fault.ObservedActualCommit).IsEqualTo(unknownCommit);
        await Assert.That(fake.Describes).IsEqualTo(unknownCommit ? 1 : 2);
        await Assert.That(fake.Fetches).IsEqualTo(unknownCommit ? 0 : 1);
        var pending = await original.Set<StandalonePosterEvent>().AsNoTracking().SingleAsync(e => e.RequestId == requestId);
        await Assert.That(pending.Phase == 1 && pending.Status == "pending" && pending.AssetRevision == null).IsTrue();
        var beforeFetch = fake.Fetches; fake.AlterBuffer = null; fake.AfterFetch = null;
        var again = await pipeline.PrepareAsync(request); await Assert.That(again).IsNotNull();
        var beforeDescribe = fake.Describes;
        await Assert.That(await pipeline.ConfirmWithDurableIntentAsync(again!, ApprovePoster(again!), Guid.NewGuid(), journal)).IsNull();
        await Assert.That(fake.Describes).IsEqualTo(beforeDescribe);
        await Assert.That(fake.Fetches).IsEqualTo(beforeFetch);
        await Assert.That(await original.Set<StandalonePosterEvent>().CountAsync()).IsEqualTo(1);
        await PosterTextUnchanged(original, ids.Item);
    }

    private sealed class PosterBudgetProjectionProbe : DbCommandInterceptor
    {
        internal int SumCalls, LengthCheckCalls;
        public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            var sql = command.CommandText;
            if (sql.Contains("standalone_poster_objects", StringComparison.OrdinalIgnoreCase) &&
                sql.Contains("length(", StringComparison.OrdinalIgnoreCase) && sql.Contains("Bytes", StringComparison.Ordinal))
            {
                if (sql.Contains("sum(", StringComparison.OrdinalIgnoreCase)) SumCalls++;
                else if (sql.Contains("ByteLength", StringComparison.Ordinal)) LengthCheckCalls++;
            }
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static async Task PosterOnlyObjectState(OpenListDbContext db, long itemId, int receiptCount)
    {
        var item = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == itemId);
        await Assert.That(item.Revision == 3 && item.DirectoryPath == null && item.PosterPath == null && item.BackdropPath == null &&
            item.MetadataProvider == null && item.TmdbId == null && item.Code == null && item.Overview == "Synthetic overview").IsTrue();
        await Assert.That(await db.Set<StandaloneProviderTextEvent>().CountAsync(e => e.ItemId == itemId)).IsEqualTo(2);
        await Assert.That(await db.Set<WorkMetadataRevision>().CountAsync(e => e.ItemId == itemId)).IsEqualTo(2);
        await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(receiptCount);
        await Assert.That(await db.Set<WorkMetadataAsset>().AnyAsync(e => e.ItemId == itemId)).IsFalse();
        await Assert.That(await db.Set<MediaGraphConsumerGrant>().AnyAsync(e => e.ItemId == itemId)).IsFalse();
    }

    [Test]
    public async Task Poster_atomic_two_rows_exact_current_readback_and_real_sql_byte_budget()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory(readerFixture: true); factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var db = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token); var host = Host();
        var mount = services.GetRequiredService<MountService>(); var gate = services.GetRequiredService<BackupMaintenanceGate>();
        var clock = services.GetRequiredService<TimeProvider>();
        await SeedFirstPosterText(db, http, mount, gate, host, clock, ids.Library, ids.Item);
        var receiptCount = await db.Set<ResourceGraphReceipt>().CountAsync();
        var runtime = new StandalonePosterRuntime(true, 1);
        var capture = new StandalonePosterAuthorityCapture(runtime, http, db, mount, gate, () => host);
        var journal = new StandalonePosterIntentJournal(new(true, 1), runtime, http, db, mount, gate, () => host, clock);
        var writer = new StandalonePosterAtomicApply(new(true, 1), runtime, http, db, mount, gate, () => host, clock);
        var closed = new StandalonePosterAtomicApply(new(), runtime, http, db, mount, gate, () => host, clock);
        var fake = new PosterFake(); var pipeline = new StandalonePosterPipeline(runtime, capture, fake, clock);
        var request = new StandalonePosterRequest(ids.Library, ids.Item, 3, 1, "tmdb", "poster");
        var preview = await pipeline.PrepareAsync(request); await Assert.That(preview).IsNotNull();
        await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(preview!, ApprovePoster(preview!), Guid.NewGuid(), journal, closed)).IsNull();
        await Assert.That(fake.Fetches).IsEqualTo(0); await Assert.That(await db.Set<StandalonePosterEvent>().AnyAsync()).IsFalse();
        preview = await pipeline.PrepareAsync(request); await Assert.That(preview).IsNotNull();
        var requestId = Guid.NewGuid();
        var result = await pipeline.ConfirmAndApplyIsolatedAsync(preview!, ApprovePoster(preview!), requestId, journal, writer);
        await Assert.That(result).IsNotNull(); await Assert.That(fake.Fetches).IsEqualTo(1);
        await using var observerScope = factory.Services.CreateAsyncScope();
        var observer = observerScope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var rows = await observer.Set<StandalonePosterEvent>().AsNoTracking().Where(e => e.RequestId == requestId).OrderBy(e => e.Phase).ToListAsync();
        var obj = await observer.Set<StandalonePosterObject>().AsNoTracking().SingleAsync(e => e.RequestId == requestId);
        await Assert.That(rows.Count).IsEqualTo(2); await Assert.That(StandalonePosterEvidenceRules.MatchingTerminal(rows[0], rows[1])).IsTrue();
        await Assert.That(StandalonePosterEvidenceRules.MatchingObject(rows[1], obj)).IsTrue();
        await Assert.That(result!.OperationId == rows[0].OperationId && result.AssetRevision == 1 && result.ByteLength == obj.Bytes.Length).IsTrue();
        await Assert.That(result.SourceSha256).IsEqualTo(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fake.Bytes)));
        await Assert.That(obj.CanonicalSha256).IsEqualTo(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(obj.Bytes)));
        var verified = StandalonePosterPngVerifier.Verify(obj.Bytes, "image/png", clock);
        await Assert.That(verified).IsNotNull(); await Assert.That(verified!.CanonicalBytes.SequenceEqual(obj.Bytes)).IsTrue();
        await PosterOnlyObjectState(observer, ids.Item, receiptCount);
        // Real SQL against the populated DB, independently intercepted. Pure
        // arithmetic boundary cases supplement (not replace) the later c2
        // real multi-library large aggregate/concurrency fixture.
        var probe = new PosterBudgetProjectionProbe();
        await using var sibling = await database.CreateSiblingWithInterceptorAsync(observer, probe, gate);
        await Assert.That(await StandaloneWorkEndpoints.StandalonePosterBudgetAsync(sibling, ids.Library, 0, default)).IsTrue();
        await Assert.That(probe.SumCalls >= 2 && probe.LengthCheckCalls >= 1).IsTrue();
        await Assert.That(await StandaloneWorkEndpoints.StandalonePosterBudgetAsync(sibling, ids.Library, StandalonePosterEvidenceRules.MaxObjectBytes + 1, default)).IsFalse();
        var g = StandalonePosterEvidenceRules.MaxGlobalBytes; var l = StandalonePosterEvidenceRules.MaxLibraryBytes;
        var m = StandalonePosterEvidenceRules.MaxObjectBytes;
        await Assert.That(StandaloneWorkEndpoints.FitsStandalonePosterBudget(g - m, l - m, m)).IsTrue();
        await Assert.That(StandaloneWorkEndpoints.FitsStandalonePosterBudget(g - m + 1, l - m, m)).IsFalse();
        await Assert.That(StandaloneWorkEndpoints.FitsStandalonePosterBudget(g - m, l - m + 1, m)).IsFalse();
        await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(preview!, ApprovePoster(preview!), requestId, journal, writer)).IsNull();
        var again = await pipeline.PrepareAsync(request); await Assert.That(again).IsNotNull();
        var describes = fake.Describes;
        await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(again!, ApprovePoster(again!), Guid.NewGuid(), journal, writer)).IsNull();
        await Assert.That(fake.Describes).IsEqualTo(describes); await Assert.That(fake.Fetches).IsEqualTo(1);
        await Assert.That(await observer.Set<StandalonePosterObject>().CountAsync()).IsEqualTo(1);
    }

    private sealed class FailBeforePosterObjectCommit : SaveChangesInterceptor
    {
        private bool armed;
        internal bool ObservedBothSqlRows;
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var tracker = eventData.Context!.ChangeTracker;
            armed = tracker.Entries<StandalonePosterEvent>().Any(e => e.State == EntityState.Added && e.Entity.Phase == 2) &&
                tracker.Entries<StandalonePosterObject>().Any(e => e.State == EntityState.Added);
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (armed)
            {
                ObservedBothSqlRows = result >= 2 && eventData.Context!.Database.CurrentTransaction != null;
                throw new InvalidOperationException("Synthetic poster terminal and object SQL executed before commit.");
            }
            return base.SavedChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class FailAfterPosterObjectCommit : DbTransactionInterceptor
    {
        internal bool ObservedActualPairCommit;
        public override Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction,
            TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            var tracker = eventData.Context!.ChangeTracker;
            if (tracker.Entries<StandalonePosterEvent>().Any(e => e.Entity.Phase == 2) && tracker.Entries<StandalonePosterObject>().Any())
            {
                ObservedActualPairCommit = true;
                throw new InvalidOperationException("Synthetic unknown after real poster pair commit.");
            }
            return base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
        }
    }

    [Test]
    public Task Poster_atomic_rollback_after_real_two_row_sql_leaves_pending() => PosterAtomicFailure("rollback");

    [Test]
    public Task Poster_atomic_unknown_real_commit_keeps_both_rows_no_redispatch() => PosterAtomicFailure("unknown");

    [Test]
    public Task Poster_atomic_oversized_synthetic_fetch_never_allocates_object() => PosterAtomicFailure("oversized");

    private async Task PosterAtomicFailure(string mode)
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory(); factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var original = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token); var host = Host();
        var mount = services.GetRequiredService<MountService>(); var gate = services.GetRequiredService<BackupMaintenanceGate>();
        var clock = services.GetRequiredService<TimeProvider>();
        await SeedFirstPosterText(original, http, mount, gate, host, clock, ids.Library, ids.Item);
        var receiptCount = await original.Set<ResourceGraphReceipt>().CountAsync();
        var rollback = new FailBeforePosterObjectCommit(); var unknown = new FailAfterPosterObjectCommit();
        await using var sibling = mode == "oversized" ? null : await database.CreateSiblingWithInterceptorAsync(original,
            mode == "rollback" ? (IInterceptor)rollback : unknown, gate);
        var runtime = new StandalonePosterRuntime(true, 1);
        var capture = new StandalonePosterAuthorityCapture(runtime, http, original, mount, gate, () => host);
        var journal = new StandalonePosterIntentJournal(new(true, 1), runtime, http, original, mount, gate, () => host, clock);
        var writer = new StandalonePosterAtomicApply(new(true, 1), runtime, http, sibling ?? original, mount, gate, () => host, clock);
        var fake = new PosterFake(); var pipeline = new StandalonePosterPipeline(runtime, capture, fake, clock);
        var request = new StandalonePosterRequest(ids.Library, ids.Item, 3, 1, "tmdb", "poster");
        var preview = await pipeline.PrepareAsync(request); await Assert.That(preview).IsNotNull();
        if (mode == "oversized") fake.Bytes = new byte[StandalonePosterEvidenceRules.MaxObjectBytes + 1];
        var requestId = Guid.NewGuid();
        await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(preview!, ApprovePoster(preview!), requestId, journal, writer)).IsNull();
        await Assert.That(fake.Fetches).IsEqualTo(1);
        await Assert.That(rollback.ObservedBothSqlRows).IsEqualTo(mode == "rollback");
        await Assert.That(unknown.ObservedActualPairCommit).IsEqualTo(mode == "unknown");
        await using var observerScope = factory.Services.CreateAsyncScope();
        var observer = observerScope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var rows = await observer.Set<StandalonePosterEvent>().AsNoTracking().Where(e => e.RequestId == requestId).OrderBy(e => e.Phase).ToListAsync();
        await Assert.That(rows.Count).IsEqualTo(mode == "unknown" ? 2 : 1);
        await Assert.That(rows[0].Phase == 1 && rows[0].Status == "pending" && rows[0].AssetRevision == null).IsTrue();
        var objects = await observer.Set<StandalonePosterObject>().AsNoTracking().Where(o => o.RequestId == requestId).ToListAsync();
        await Assert.That(objects.Count).IsEqualTo(mode == "unknown" ? 1 : 0);
        if (mode == "unknown")
            await Assert.That(StandalonePosterEvidenceRules.MatchingTerminal(rows[0], rows[1]) && StandalonePosterEvidenceRules.MatchingObject(rows[1], objects[0])).IsTrue();
        await PosterOnlyObjectState(observer, ids.Item, receiptCount);
        var again = await pipeline.PrepareAsync(request); await Assert.That(again).IsNotNull();
        var describes = fake.Describes;
        await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(again!, ApprovePoster(again!), Guid.NewGuid(), journal, writer)).IsNull();
        await Assert.That(fake.Describes).IsEqualTo(describes); await Assert.That(fake.Fetches).IsEqualTo(1);
    }

    [Test]
    public async Task Poster_archive_entry_bounds_preview_restore_and_real_small_pair_same_database()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory(); factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var db = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token); var host = Host();
        var mount = services.GetRequiredService<MountService>(); var gate = services.GetRequiredService<BackupMaintenanceGate>();
        var clock = services.GetRequiredService<TimeProvider>();
        await SeedFirstPosterText(db, http, mount, gate, host, clock, ids.Library, ids.Item);
        var receiptCount = await db.Set<ResourceGraphReceipt>().CountAsync();
        var runtime = new StandalonePosterRuntime(true, 1);
        var capture = new StandalonePosterAuthorityCapture(runtime, http, db, mount, gate, () => host);
        var journal = new StandalonePosterIntentJournal(new(true, 1), runtime, http, db, mount, gate, () => host, clock);
        var writer = new StandalonePosterAtomicApply(new(true, 1), runtime, http, db, mount, gate, () => host, clock);
        var fake = new PosterFake(); var pipeline = new StandalonePosterPipeline(runtime, capture, fake, clock);
        var request = new StandalonePosterRequest(ids.Library, ids.Item, 3, 1, "tmdb", "poster");
        var plan = await pipeline.PrepareAsync(request); await Assert.That(plan).IsNotNull();
        var requestId = Guid.NewGuid();
        await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(plan!, ApprovePoster(plan!), requestId, journal, writer)).IsNotNull();
        var backup = Backup(db, services);
        var original = await db.Set<StandalonePosterObject>().AsNoTracking().SingleAsync();
        var archive = await ExportBackupAsync(backup);
        var table = BackupSchema.Included(db).Single(t => BackupSchema.ShortName(t.Name) == "standalone_poster_objects").Name;
        var entry = FullBackupTests.FindManifestEntry(archive, table);
        byte[] Tamper(Action<System.Text.Json.Nodes.JsonObject> change)
        {
            var rows = System.Text.Json.Nodes.JsonNode.Parse(FullBackupTests.ReadZipEntry(archive, entry))!.AsArray();
            change(rows[0]!.AsObject());
            return FullBackupTests.RewriteTableRows(archive, table, System.Text.Encoding.UTF8.GetBytes(rows.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })), 1);
        }
        int inserts = 0;
        backup.BeforeRowInsertAsync = (_, _) => { inserts++; return Task.CompletedTask; };
        foreach (var corrupt in new[]
        {
            Tamper(row => row["ByteLength"] = original.ByteLength + 1),
            Tamper(row => row["Bytes"] = new string('A', StandalonePosterArchiveBudget.MaxEncodedBytes + 4)),
            Tamper(row => row["HostDigest"] = new string('A', StandalonePosterArchiveBudget.MaxMetadataTokenBytes + 1))
        })
        {
            using var previewStream = new MemoryStream(corrupt, writable: false);
            var preview = await backup.PreviewAsync(previewStream, null);
            await Assert.That(preview.CanRestore).IsFalse();
            await Assert.That(preview.Errors.Any(x => x.Contains("Standalone poster archive", StringComparison.Ordinal))).IsTrue();
            using var restored = new MemoryStream(corrupt, writable: false);
            var generation = gate.RestoreGeneration;
            await Assert.ThrowsAsync<BackupException>(() => backup.RestoreAsync(restored, null, null));
            await Assert.That(gate.RestoreGeneration != generation && inserts == 0).IsTrue();
            await Assert.That(await db.Set<StandalonePosterObject>().CountAsync()).IsEqualTo(1);
        }
        // Exercise both plaintext and encrypted bounded spools for the same
        // tiny verified synthetic pair; no large quota or concurrency test.
        using var plain = new MemoryStream(archive, writable: false);
        await Assert.That((await backup.RestoreAsync(plain, null, null)).RestoredRows > 0).IsTrue();
        using var encrypted = new MemoryStream();
        await backup.ExportAsync(encrypted, "synthetic-poster-archive-only");
        encrypted.Position = 0;
        await Assert.That((await backup.RestoreAsync(encrypted, "synthetic-poster-archive-only", null)).RestoredRows > 0).IsTrue();
        var value = await db.Set<StandalonePosterObject>().AsNoTracking().SingleAsync();
        var ledger = await db.Set<StandalonePosterEvent>().AsNoTracking().OrderBy(e => e.Phase).ToListAsync();
        await Assert.That(ledger.Count == 2 && StandalonePosterEvidenceRules.MatchingTerminal(ledger[0], ledger[1]) &&
            StandalonePosterEvidenceRules.MatchingObject(ledger[1], value) && value.Bytes.AsSpan().SequenceEqual(original.Bytes)).IsTrue();
        await Assert.That(fake.Fetches).IsEqualTo(1);
        await PosterOnlyObjectState(db, ids.Item, receiptCount);
    }

    [Test]
    public Task Poster_restore_applied_pair_preserves_full_provenance_and_refuses_tampered_archive() => PosterRestoreD1(true);

    [Test]
    public Task Poster_restore_pending_is_immutable_quarantine_and_old_archive_cannot_erase_it() => PosterRestoreD1(false);

    private async Task PosterRestoreD1(bool applied)
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory(); factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var db = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token); var host = Host();
        var mount = services.GetRequiredService<MountService>(); var gate = services.GetRequiredService<BackupMaintenanceGate>();
        var clock = services.GetRequiredService<TimeProvider>();
        await SeedFirstPosterText(db, http, mount, gate, host, clock, ids.Library, ids.Item);
        var receiptCount = await db.Set<ResourceGraphReceipt>().CountAsync();
        var backup = Backup(db, services);
        var before = await ExportBackupAsync(backup);
        var runtime = new StandalonePosterRuntime(true, 1);
        var capture = new StandalonePosterAuthorityCapture(runtime, http, db, mount, gate, () => host);
        var journal = new StandalonePosterIntentJournal(new(true, 1), runtime, http, db, mount, gate, () => host, clock);
        var writer = new StandalonePosterAtomicApply(new(true, 1), runtime, http, db, mount, gate, () => host, clock);
        var fake = new PosterFake(); var pipeline = new StandalonePosterPipeline(runtime, capture, fake, clock);
        var request = new StandalonePosterRequest(ids.Library, ids.Item, 3, 1, "tmdb", "poster");
        var plan = await pipeline.PrepareAsync(request); await Assert.That(plan).IsNotNull();
        var requestId = Guid.NewGuid();
        if (applied)
            await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(plan!, ApprovePoster(plan!), requestId, journal, writer)).IsNotNull();
        else
            await Assert.That(await pipeline.ConfirmWithDurableIntentAsync(plan!, ApprovePoster(plan!), requestId, journal)).IsNotNull();
        var ledger = await db.Set<StandalonePosterEvent>().AsNoTracking().OrderBy(e => e.Phase).ToListAsync();
        var original = await db.Set<StandalonePosterObject>().AsNoTracking().SingleOrDefaultAsync();
        await Assert.That(ledger.Count == (applied ? 2 : 1) && (original != null) == applied).IsTrue();
        var good = await ExportBackupAsync(backup);
        var schemas = BackupSchema.Included(db);
        var eventTable = schemas.Single(t => BackupSchema.ShortName(t.Name) == "standalone_poster_events").Name;
        var objectTable = schemas.Single(t => BackupSchema.ShortName(t.Name) == "standalone_poster_objects").Name;
        System.Text.Json.Nodes.JsonArray Rows(byte[] archive, string table) =>
            System.Text.Json.Nodes.JsonNode.Parse(FullBackupTests.ReadZipEntry(archive, FullBackupTests.FindManifestEntry(archive, table)))!.AsArray();
        byte[] Rewrite(byte[] archive, string table, System.Text.Json.Nodes.JsonArray rows) =>
            FullBackupTests.RewriteTableRows(archive, table, System.Text.Encoding.UTF8.GetBytes(rows.ToJsonString(
                new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })), rows.Count);
        byte[] AlterBoth(Action<System.Text.Json.Nodes.JsonObject> change)
        {
            var events = Rows(good, eventTable);
            foreach (var row in events) change(row!.AsObject());
            var changed = Rewrite(good, eventTable, events);
            if (!applied) return changed;
            var objects = Rows(good, objectTable); change(objects[0]!.AsObject());
            return Rewrite(changed, objectTable, objects);
        }
        async Task Exact()
        {
            var now = await db.Set<StandalonePosterEvent>().AsNoTracking().OrderBy(e => e.Phase).ToListAsync();
            await Assert.That(JsonSerializer.Serialize(now)).IsEqualTo(JsonSerializer.Serialize(ledger));
            var value = await db.Set<StandalonePosterObject>().AsNoTracking().SingleOrDefaultAsync();
            if (applied)
                await Assert.That(value != null && value.Bytes.AsSpan().SequenceEqual(original!.Bytes) &&
                    StandalonePosterEvidenceRules.MatchingTerminal(now[0], now[1]) && StandalonePosterEvidenceRules.MatchingObject(now[1], value)).IsTrue();
            else await Assert.That(value).IsNull();
            await PosterOnlyObjectState(db, ids.Item, receiptCount);
        }
        if (applied)
        {
            using var valid = new MemoryStream(good, writable: false);
            await Assert.That((await backup.RestoreAsync(valid, null, null)).RestoredRows > 0).IsTrue();
            await Exact();
        }
        // All these archives have valid manifest entries/hash and schema
        // shapes. d1 itself must reject them after transactional insertion.
        var tampered = new List<byte[]> { before, AlterBoth(row => row["ExternalId"] = "43"),
            AlterBoth(row => row["ChainDigest"] = new string('A', 64)) };
        var createReceipt = (await db.Set<ResourceGraphReceipt>().AsNoTracking().ToListAsync())
            .Single(r => r.ResultJson.Contains("standalone_metadata_create", StringComparison.Ordinal)).RequestId;
        tampered.Add(AlterBoth(row => row["OperationId"] = createReceipt.ToString("D")));
        if (applied)
        {
            // Mutate bytes and both canonical SHA fields consistently. SQL
            // shape/length and actual SHA then agree, but strict PNG must fail.
            var invalid = original!.Bytes.ToArray(); invalid[0] ^= 1;
            var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(invalid));
            var events = Rows(good, eventTable); events.Single(row => row!["Phase"]!.GetValue<int>() == 2)!["CanonicalSha256"] = sha;
            var changed = Rewrite(good, eventTable, events);
            var objects = Rows(good, objectTable); objects[0]!["CanonicalSha256"] = sha;
            objects[0]!["Bytes"] = Convert.ToBase64String(invalid);
            tampered.Add(Rewrite(changed, objectTable, objects));
            // Valid-looking old pending archive cannot remove an already
            // immutable terminal/object.
            events = Rows(good, eventTable); events.Remove(events.Single(row => row!["Phase"]!.GetValue<int>() == 2));
            changed = Rewrite(good, eventTable, events);
            tampered.Add(Rewrite(changed, objectTable, new()));
        }
        else
        {
            // Imported archives may never invent this terminal. Only the
            // actual guarded restore transaction can append it.
            var events = Rows(good, eventTable);
            var invented = events[0]!.DeepClone().AsObject();
            invented["Phase"] = 2; invented["Status"] = "superseded"; events.Add(invented);
            tampered.Add(Rewrite(good, eventTable, events));
        }
        var diagnosticBadIndex = 0;
        foreach (var bad in tampered)
        {
            using var previewStream = new MemoryStream(bad, writable: false);
            await Assert.That((await backup.PreviewAsync(previewStream, null)).CanRestore).IsTrue();
            var inserts = 0;
            backup.BeforeRowInsertAsync = (_, _) => { inserts++; return Task.CompletedTask; };
            using var input = new MemoryStream(bad, writable: false);
            var error = await Assert.ThrowsAsync<BackupException>(() => backup.RestoreAsync(input, null, null));
            // Fixed categories only: never print archive contents or exception detail.
            var diagnosticCategory = error?.Message switch
            {
                string m when m.Contains("Standalone poster restore refused", StringComparison.Ordinal) => "poster_guard",
                string m when m.Contains("Standalone provider", StringComparison.OrdinalIgnoreCase) => "provider_guard",
                string m when m.Contains("Primary metadata", StringComparison.OrdinalIgnoreCase) => "primary_guard",
                string m when m.Contains("foreign key", StringComparison.OrdinalIgnoreCase) => "foreign_key",
                string m when m.Contains("constraint", StringComparison.OrdinalIgnoreCase) => "constraint",
                string m when m.Contains("budget", StringComparison.OrdinalIgnoreCase) => "budget",
                string m when m.Contains("backup", StringComparison.OrdinalIgnoreCase) => "backup_other",
                string m when m.Contains("restore", StringComparison.OrdinalIgnoreCase) => "restore_other",
                null => "missing_exception",
                _ => "other"
            };
            Console.WriteLine($"Synthetic poster restore rejection case={diagnosticBadIndex++} status={error?.StatusCode} type={error?.GetType().Name} classification={diagnosticCategory} inserts={inserts}");
            await Assert.That(error != null && error.StatusCode == 409 &&
                error.Message.Contains("Standalone poster restore refused", StringComparison.Ordinal) && inserts > 0).IsTrue();
            await Exact();
        }
        if (!applied)
        {
            // All original d1 negative cases ran against the exact pending
            // intent. Now prove d2's real SQL append and fault rollback.
            var fault = new FailBeforeSupersededCommit(ledger[0].OperationId, poster: true);
            var generation = gate.RestoreGeneration;
            await using (var sibling = await database.CreateSiblingWithInterceptorAsync(db, fault, gate))
            {
                using var failedInput = new MemoryStream(good, writable: false);
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Backup(sibling, services).RestoreAsync(failedInput, null, null));
                await Assert.That(error != null && error.Message.Contains("Synthetic superseded SQL completed", StringComparison.Ordinal) &&
                    fault.ObservedSupersededBeforeCommit).IsTrue();
            }
            await Assert.That(gate.RestoreGeneration != generation).IsTrue();
            await Exact();
            generation = gate.RestoreGeneration;
            using (var valid = new MemoryStream(good, writable: false))
                await Assert.That((await backup.RestoreAsync(valid, null, null)).RestoredRows > 0).IsTrue();
            await Assert.That(gate.RestoreGeneration != generation).IsTrue();
            var saved = await db.Set<StandalonePosterEvent>().AsNoTracking().OrderBy(e => e.Phase).ToListAsync();
            await Assert.That(saved.Count == 2 && JsonSerializer.Serialize(saved[0]) == JsonSerializer.Serialize(ledger[0]) &&
                StandalonePosterEvidenceRules.MatchingTerminal(saved[0], saved[1]) && saved[1].Status == "superseded" &&
                saved[1].AssetRevision == null && saved[1].SourceSha256 == null && saved[1].CanonicalSha256 == null &&
                saved[1].ByteLength == null && saved[1].Width == null && saved[1].Height == null && saved[1].Channels == null &&
                saved[1].RecordedAt.Offset == TimeSpan.Zero && saved[1].RecordedAt.UtcTicks % 10 == 0).IsTrue();
            ledger = saved; // Exact now includes the sole actual d2 terminal.
            await Exact();
            var currentArchive = await ExportBackupAsync(backup);
            using (var repeat = new MemoryStream(currentArchive, writable: false))
                await Assert.That((await backup.RestoreAsync(repeat, null, null)).RestoredRows > 0).IsTrue();
            await Exact();
            using (var oldPending = new MemoryStream(good, writable: false))
            {
                var refusal = await Assert.ThrowsAsync<BackupException>(() => backup.RestoreAsync(oldPending, null, null));
                await Assert.That(refusal != null && refusal.StatusCode == 409).IsTrue();
            }
            await Exact();
            var again = await pipeline.PrepareAsync(request); await Assert.That(again).IsNotNull();
            var describes = fake.Describes;
            await Assert.That(await pipeline.ConfirmWithDurableIntentAsync(again!, ApprovePoster(again!), Guid.NewGuid(), journal)).IsNull();
            await Assert.That(fake.Describes).IsEqualTo(describes);
        }
        await Assert.That(fake.Fetches).IsEqualTo(1);
    }

    [Test]
    public async Task Poster_restore_epoch_invalidates_old_preview_and_real_inflight_result_without_replay()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory(); factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var db = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token); var host = Host();
        var mount = services.GetRequiredService<MountService>(); var gate = services.GetRequiredService<BackupMaintenanceGate>();
        var clock = services.GetRequiredService<TimeProvider>();
        await SeedFirstPosterText(db, http, mount, gate, host, clock, ids.Library, ids.Item);
        var receiptCount = await db.Set<ResourceGraphReceipt>().CountAsync();
        var backup = Backup(db, services);
        var runtime = new StandalonePosterRuntime(true, 1);
        var capture = new StandalonePosterAuthorityCapture(runtime, http, db, mount, gate, () => host);
        var journal = new StandalonePosterIntentJournal(new(true, 1), runtime, http, db, mount, gate, () => host, clock);
        var writer = new StandalonePosterAtomicApply(new(true, 1), runtime, http, db, mount, gate, () => host, clock);
        var fake = new PosterFake(); var pipeline = new StandalonePosterPipeline(runtime, capture, fake, clock);
        var request = new StandalonePosterRequest(ids.Library, ids.Item, 3, 1, "tmdb", "poster");
        var stale = await pipeline.PrepareAsync(request); await Assert.That(stale).IsNotNull();
        var generation = gate.RestoreGeneration;
        using (var invalid = new MemoryStream([1, 2, 3], writable: false))
            await Assert.ThrowsAsync<BackupException>(() => backup.RestoreAsync(invalid, null, null));
        await Assert.That(gate.RestoreGeneration != generation).IsTrue();
        var describes = fake.Describes;
        await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(stale!, ApprovePoster(stale!), Guid.NewGuid(), journal, writer)).IsNull();
        await Assert.That(fake.Fetches == 0 && fake.Describes == describes && !await db.Set<StandalonePosterEvent>().AnyAsync()).IsTrue();

        var good = await ExportBackupAsync(backup);
        var current = await pipeline.PrepareAsync(request); await Assert.That(current).IsNotNull();
        generation = gate.RestoreGeneration;
        using (gate.EnterBackgroundOperation())
        using (var busy = new MemoryStream(good, writable: false))
        {
            var blocked = await Assert.ThrowsAsync<BackupException>(() => backup.RestoreAsync(busy, null, null));
            await Assert.That(blocked != null && blocked.StatusCode == 409).IsTrue();
        }
        await Assert.That(gate.RestoreGeneration == generation).IsTrue();

        // During the only actual fake BLOB fetch, after the real durable
        // pending transaction ended, restore its current archive. This is
        // not a concurrent writer or capacity fixture: sequential awaits.
        bool restoreReturned = false;
        var requestId = Guid.NewGuid();
        fake.AfterFetchAsync = async () =>
        {
            await Assert.That(db.Database.CurrentTransaction).IsNull();
            var pending = await db.Set<StandalonePosterEvent>().AsNoTracking().SingleAsync();
            await Assert.That(pending.RequestId == requestId && pending.Phase == 1 && pending.Status == "pending").IsTrue();
            using var pendingArchive = new MemoryStream(await ExportBackupAsync(backup), writable: false);
            var restored = await backup.RestoreAsync(pendingArchive, null, null);
            await Assert.That(restored.RestoredRows > 0).IsTrue();
            await Assert.That(gate.RestoreGeneration != generation).IsTrue();
            restoreReturned = true;
        };
        await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(current!, ApprovePoster(current!), requestId, journal, writer)).IsNull();
        fake.AfterFetchAsync = null;
        await Assert.That(restoreReturned && fake.Fetches == 1).IsTrue();
        var events = await db.Set<StandalonePosterEvent>().AsNoTracking().OrderBy(e => e.Phase).ToListAsync();
        await Assert.That(events.Count == 2 && events[1].Status == "superseded" &&
            StandalonePosterEvidenceRules.MatchingTerminal(events[0], events[1]) && events[1].AssetRevision == null).IsTrue();
        await Assert.That(await db.Set<StandalonePosterObject>().AnyAsync()).IsFalse();
        await Assert.That(await db.Set<ResourceGraphReceipt>().AnyAsync(r => r.RequestId == requestId)).IsFalse();
        var again = await pipeline.PrepareAsync(request); await Assert.That(again).IsNotNull();
        describes = fake.Describes;
        await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(current!, ApprovePoster(current!), requestId, journal, writer)).IsNull();
        await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(again!, ApprovePoster(again!), Guid.NewGuid(), journal, writer)).IsNull();
        await Assert.That(fake.Fetches == 1 && fake.Describes == describes).IsTrue();
        await PosterOnlyObjectState(db, ids.Item, receiptCount);
    }

    // Test assembly only: actual Kestrel path with the existing real JWT
    // authentication handler. No production endpoint registration or
    // manufactured user/claims; the internal candidate validates JWT again.
    private sealed class PosterAdminReadFixture(Func<StandalonePosterAdminReadRuntime> read,
        StandalonePosterRuntime poster, Func<StandaloneProviderHostStamp?> host) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(nextDelegate => async ctx =>
            {
                var p = (ctx.Request.Path.Value ?? "").Split('/');
                if (p.Length != 13 || p[0] != "" || p[1] != "api" || p[2] != "media" || p[3] != "manage" ||
                    p[4] != "standalone-works" || p[5] != "libraries" || p[7] != "works" ||
                    p[9] != "metadata" || p[10] != "assets")
                {
                    await nextDelegate(ctx);
                    return;
                }
                _ = long.TryParse(p[6], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long lib);
                _ = long.TryParse(p[8], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long item);
                _ = long.TryParse(p[11], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long revision);
                var authenticated = await ctx.AuthenticateAsync();
                if (authenticated.Succeeded && authenticated.Principal != null) ctx.User = authenticated.Principal;
                var services = ctx.RequestServices;
                await StandaloneWorkEndpoints.ReadIsolatedStandalonePosterAdminAsync(read(), poster, ctx,
                    services.GetRequiredService<OpenListDbContext>(), services.GetRequiredService<MountService>(),
                    services.GetRequiredService<BackupMaintenanceGate>(), host, lib, item, revision, p[12]);
            });
            next(app);
        };
    }

    [Test]
    public async Task Poster_admin_read_real_isolated_http_same_session_epoch_exact_bytes_and_no_fallback()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        var read = new StandalonePosterAdminReadRuntime(true, 1);
        var runtime = new StandalonePosterRuntime(true, 1);
        var host = Host();
        await using var factory = Factory(readerFixture: true, extra: s =>
            s.AddSingleton<IStartupFilter>(new PosterAdminReadFixture(() => read, runtime, () => host)));
        var isolatedPort = StandaloneHighPortFixture.ProbePort();
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, isolatedPort));
        using var admin = factory.CreateClient();
        StandaloneHighPortFixture.RequireClientOrigin(factory.Services, admin, isolatedPort);
        await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var db = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token);
        var mount = services.GetRequiredService<MountService>(); var gate = services.GetRequiredService<BackupMaintenanceGate>();
        var clock = services.GetRequiredService<TimeProvider>();
        await SeedFirstPosterText(db, http, mount, gate, host, clock, ids.Library, ids.Item);
        var receiptCount = await db.Set<ResourceGraphReceipt>().CountAsync();
        var capture = new StandalonePosterAuthorityCapture(runtime, http, db, mount, gate, () => host);
        var journal = new StandalonePosterIntentJournal(new(true, 1), runtime, http, db, mount, gate, () => host, clock);
        var writer = new StandalonePosterAtomicApply(new(true, 1), runtime, http, db, mount, gate, () => host, clock);
        var fake = new PosterFake(); var pipeline = new StandalonePosterPipeline(runtime, capture, fake, clock);
        var request = new StandalonePosterRequest(ids.Library, ids.Item, 3, 1, "tmdb", "poster");
        var plan = await pipeline.PrepareAsync(request); await Assert.That(plan).IsNotNull();
        await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(plan!, ApprovePoster(plan!), Guid.NewGuid(), journal, writer)).IsNotNull();
        var prior = await db.Set<StandalonePosterObject>().AsNoTracking().SingleAsync();
        var events = await db.Set<StandalonePosterEvent>().AsNoTracking().OrderBy(e => e.Phase).ToListAsync();
        string Path(long libraryId, long itemId, long assetRev = 1, string kind = "poster", long textRev = 3) =>
            $"/api/media/manage/standalone-works/libraries/{libraryId}/works/{itemId}/metadata/assets/{assetRev}/{kind}?expectedTextRevision={textRev}";
        var path = Path(ids.Library, ids.Item);
        // The explicit options overload defaults to http://localhost, unlike
        // the factory's dynamically bound Kestrel client. Preserve the actual
        // already verified isolated origin and keep redirects disabled.
        var origin = admin.BaseAddress;
        if (origin is not { Scheme: "http", Host: "127.0.0.1", Port: >= 49152 and <= 65535 } ||
            origin.Port != isolatedPort)
            throw new InvalidOperationException("Expected the fixture's actual high-port IPv4 loopback origin.");
        using var browser = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        { BaseAddress = origin, AllowAutoRedirect = false }); // no inherited auth
        await Assert.That(browser.BaseAddress).IsEqualTo(origin);
        Console.WriteLine("Synthetic isolated poster HTTP origin=" + origin.GetLeftPart(UriPartial.Authority));
        async Task Request(string? token, string route, bool expect, HttpMethod? method = null,
            string? header = null, string? value = null)
        {
            using var req = new HttpRequestMessage(method ?? HttpMethod.Get, route);
            if (token != null) req.Headers.TryAddWithoutValidation("Authorization", token);
            if (header != null) req.Headers.TryAddWithoutValidation(header, value);
            using var response = await browser.SendAsync(req);
            var content = await response.Content.ReadAsByteArrayAsync();
            await Assert.That(response.Headers.CacheControl?.NoStore == true &&
                response.Headers.TryGetValues("X-Content-Type-Options", out var types) && types.Single() == "nosniff" &&
                response.Headers.TryGetValues("Cross-Origin-Resource-Policy", out var corp) && corp.Single() == "same-origin" &&
                response.Headers.TryGetValues("Referrer-Policy", out var refer) && refer.Single() == "no-referrer").IsTrue();
            await Assert.That(response.Headers.Location == null && !response.Headers.Contains("Access-Control-Allow-Origin") &&
                !response.Headers.Contains("ETag") && !response.Headers.Contains("Accept-Ranges") &&
                response.Content.Headers.ContentRange == null && response.Content.Headers.ContentDisposition == null).IsTrue();
            if (expect)
                await Assert.That(response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentType?.MediaType == "image/png" &&
                    response.Content.Headers.ContentLength == prior.Bytes.Length && content.AsSpan().SequenceEqual(prior.Bytes)).IsTrue();
            else await Assert.That(response.StatusCode == HttpStatusCode.NotFound && content.Length == 0).IsTrue();
        }
        await Request(ids.Token, path, true);
        await Request(null, path, false);
        await Request("invalid-synthetic-token", path, false);
        await Request(ids.Token, path, false, HttpMethod.Head);
        await Request(ids.Token, path, false, HttpMethod.Get, "Range", "bytes=0-1");
        await Request(ids.Token, path, false, HttpMethod.Get, "If-Range", "\"synthetic\"");
        await Request(ids.Token, path + "&access_token=not-valid", false);
        await Request(ids.Token, path, false, HttpMethod.Get, "Origin", "https://example.invalid");
        await Request(ids.Token, path, false, HttpMethod.Get, "Sec-Fetch-Site", "same-site");
        await Request(ids.Token, Path(ids.Library + 1, ids.Item), false);
        await Request(ids.Token, Path(ids.Library, ids.Item + 1), false);
        await Request(ids.Token, Path(ids.Library, ids.Item, assetRev: 2), false);
        await Request(ids.Token, Path(ids.Library, ids.Item, kind: "backdrop"), false);
        await Request(ids.Token, Path(ids.Library, ids.Item, textRev: 2), false);
        read = new(); await Request(ids.Token, path, false); read = new(true, 1);
        await factory.SeedUserAsync("synthetic-poster-viewer", "synthetic-viewer-pass");
        using var other = factory.CreateClient();
        var login = await Api(other, "auth/login", new { username = "synthetic-poster-viewer", password = "synthetic-viewer-pass" });
        await Request(login.GetProperty("token").GetString()!, path, false);
        using var relogin = factory.CreateClient();
        var newSession = (await Api(relogin, "auth/login", new { username = "admin", password = "admin" })).GetProperty("token").GetString()!;
        await Assert.That(newSession != ids.Token).IsTrue();
        await Request(newSession, path, false);
        await Request(ids.Token, path, true);

        // The real application has not mapped this route. Only the test
        // startup filter above intercepts the precise path in this fixture.
        await Assert.That(services.GetServices<Microsoft.AspNetCore.Routing.EndpointDataSource>()
            .SelectMany(x => x.Endpoints).OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .Any(x => x.RoutePattern.RawText?.Contains("standalone-works", StringComparison.Ordinal) == true &&
                x.RoutePattern.RawText.Contains("/metadata/assets", StringComparison.Ordinal))).IsFalse();
        await db.Set<LibraryProfile>().Where(p => p.LibraryId == ids.Library).ExecuteUpdateAsync(x => x.SetProperty(p => p.Offline, true));
        await Request(ids.Token, path, false);
        await db.Set<LibraryProfile>().Where(p => p.LibraryId == ids.Library).ExecuteUpdateAsync(x => x.SetProperty(p => p.Offline, false));
        var policy = await db.Set<PrimaryMetadataPolicy>().AsNoTracking().SingleAsync(p => p.LibraryId == ids.Library);
        await db.Set<PrimaryMetadataPolicy>().Where(p => p.LibraryId == ids.Library).ExecuteUpdateAsync(x => x.SetProperty(p => p.SourcesJson, "[]"));
        await Request(ids.Token, path, false);
        await db.Set<PrimaryMetadataPolicy>().Where(p => p.LibraryId == ids.Library).ExecuteUpdateAsync(x => x.SetProperty(p => p.SourcesJson, policy.SourcesJson));
        var lib = await db.MediaLibraries.AsNoTracking().SingleAsync(l => l.Id == ids.Library);
        await db.MediaLibraries.Where(l => l.Id == ids.Library).ExecuteUpdateAsync(x => x.SetProperty(l => l.RootVersion, lib.RootVersion + 1));
        await Request(ids.Token, path, false);
        await db.MediaLibraries.Where(l => l.Id == ids.Library).ExecuteUpdateAsync(x => x.SetProperty(l => l.RootVersion, lib.RootVersion));
        await Request(ids.Token, path, true);
        var oldHost = host; host = host with { ConfigurationRevision = host.ConfigurationRevision + 1 };
        await Request(ids.Token, path, false); host = oldHost;
        var old = events[0].ChainDigest;
        var wrong = new string('A', 64); if (old == wrong) wrong = new string('B', 64);
        await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "x_standalone_poster_events" SET "ChainDigest"={wrong} WHERE "ItemId"={ids.Item}""");
        await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "x_standalone_poster_objects" SET "ChainDigest"={wrong} WHERE "ItemId"={ids.Item}""");
        await Request(ids.Token, path, false);
        await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "x_standalone_poster_events" SET "ChainDigest"={old} WHERE "ItemId"={ids.Item}""");
        await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "x_standalone_poster_objects" SET "ChainDigest"={old} WHERE "ItemId"={ids.Item}""");
        var corrupted = prior.Bytes.ToArray(); corrupted[0] ^= 1;
        await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "x_standalone_poster_objects" SET "Bytes"={corrupted} WHERE "ItemId"={ids.Item}""");
        await Request(ids.Token, path, false);
        await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "x_standalone_poster_objects" SET "Bytes"={prior.Bytes} WHERE "ItemId"={ids.Item}""");
        await Request(ids.Token, path, true);
        var backup = Backup(db, services); var archive = await ExportBackupAsync(backup);
        var generation = gate.RestoreGeneration;
        using (var invalid = new MemoryStream([1, 2, 3], writable: false))
            await Assert.ThrowsAsync<BackupException>(() => backup.RestoreAsync(invalid, null, null));
        await Assert.That(gate.RestoreGeneration != generation).IsTrue();
        await Request(ids.Token, path, false);
        generation = gate.RestoreGeneration;
        using (var valid = new MemoryStream(archive, writable: false))
            await Assert.That((await backup.RestoreAsync(valid, null, null)).RestoredRows > 0).IsTrue();
        await Assert.That(gate.RestoreGeneration != generation).IsTrue();
        await Request(ids.Token, path, false);
        var currentEvents = await db.Set<StandalonePosterEvent>().AsNoTracking().OrderBy(e => e.Phase).ToListAsync();
        await Assert.That(JsonSerializer.Serialize(currentEvents)).IsEqualTo(JsonSerializer.Serialize(events));
        var valueAfter = await db.Set<StandalonePosterObject>().AsNoTracking().SingleAsync();
        await Assert.That(StandalonePosterEvidenceRules.MatchingObject(currentEvents[1], valueAfter) &&
            valueAfter.Bytes.AsSpan().SequenceEqual(prior.Bytes)).IsTrue();
        await Assert.That(fake.Fetches).IsEqualTo(1);
        await PosterOnlyObjectState(db, ids.Item, receiptCount);
    }

    private sealed class PosterPrepareMetadataSqlProbe : DbCommandInterceptor
    {
        internal int LengthReaders, RawBytesReaders;
        public override ValueTask<InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, CommandEventData eventData, InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            var sql = command.CommandText;
            if (sql.Contains("standalone_poster_objects", StringComparison.OrdinalIgnoreCase) && sql.Contains("\"Bytes\"", StringComparison.Ordinal))
            {
                var remainder = System.Text.RegularExpressions.Regex.Replace(sql, @"(?:octet_)?length\s*\([^)]*?""Bytes""\s*\)", "",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (remainder != sql) LengthReaders++;
                if (remainder.Contains("\"Bytes\"", StringComparison.Ordinal)) RawBytesReaders++;
            }
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [Test]
    public async Task Poster_new_read_approval_prepare_is_bounded_metadata_only_and_epoch_session_specific()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory(); factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var db = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token); var host = Host();
        var mount = services.GetRequiredService<MountService>(); var gate = services.GetRequiredService<BackupMaintenanceGate>();
        var clock = services.GetRequiredService<TimeProvider>();
        await SeedFirstPosterText(db, http, mount, gate, host, clock, ids.Library, ids.Item);
        var receiptCount = await db.Set<ResourceGraphReceipt>().CountAsync();
        var runtime = new StandalonePosterRuntime(true, 1);
        var capture = new StandalonePosterAuthorityCapture(runtime, http, db, mount, gate, () => host);
        var journal = new StandalonePosterIntentJournal(new(true, 1), runtime, http, db, mount, gate, () => host, clock);
        var writer = new StandalonePosterAtomicApply(new(true, 1), runtime, http, db, mount, gate, () => host, clock);
        var fake = new PosterFake(); var pipeline = new StandalonePosterPipeline(runtime, capture, fake, clock);
        var request = new StandalonePosterRequest(ids.Library, ids.Item, 3, 1, "tmdb", "poster");
        var plan = await pipeline.PrepareAsync(request); await Assert.That(plan).IsNotNull();
        await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(plan!, ApprovePoster(plan!), Guid.NewGuid(), journal, writer)).IsNotNull();
        var prior = await db.Set<StandalonePosterObject>().AsNoTracking().SingleAsync();
        var events = await db.Set<StandalonePosterEvent>().AsNoTracking().OrderBy(e => e.Phase).ToListAsync();
        var backup = Backup(db, services); var archive = await ExportBackupAsync(backup);
        var probe = new PosterPrepareMetadataSqlProbe();
        await using var sibling = await database.CreateSiblingWithInterceptorAsync(db, probe, gate);
        var approval = new StandalonePosterReadApprovalRuntime(true, 1);
        var time = new PosterClock(clock.GetUtcNow());
        var store = new StandalonePosterReadApprovalStore(time);
        using var relogin = factory.CreateClient();
        var token = (await Api(relogin, "auth/login", new { username = "admin", password = "admin" })).GetProperty("token").GetString()!;
        await Assert.That(token != ids.Token).IsTrue();
        var currentHttp = Context(services, admin, token); currentHttp.Request.Method = HttpMethods.Post;
        http.Request.Method = HttpMethods.Post;
        Task<StandalonePosterReadPreview?> Prepare(HttpContext ctx, long? lib = null, long? item = null,
            long text = 3, long asset = 1, string kind = "poster", StandalonePosterReadApprovalRuntime? gateOverride = null)
            => StandaloneWorkEndpoints.PrepareStandalonePosterReadApprovalAsync(gateOverride ?? approval, runtime, ctx, sibling,
                mount, gate, () => host, store, lib ?? ids.Library, item ?? ids.Item, text, asset, kind);
        Task<bool> Inspect(HttpContext ctx, Guid nonce, StandalonePosterReadApprovalStore? selectedStore = null)
            => StandaloneWorkEndpoints.InspectStandalonePosterReadApprovalAsync(approval, runtime, ctx, sibling,
                mount, gate, () => host, selectedStore ?? store, nonce);
        await Assert.That(await Prepare(currentHttp, gateOverride: new())).IsNull();
        await Assert.That(await Prepare(currentHttp, lib: ids.Library + 1)).IsNull();
        await Assert.That(await Prepare(currentHttp, item: ids.Item + 1)).IsNull();
        await Assert.That(await Prepare(currentHttp, text: 2)).IsNull();
        await Assert.That(await Prepare(currentHttp, asset: 2)).IsNull();
        await Assert.That(await Prepare(currentHttp, kind: "backdrop")).IsNull();
        currentHttp.Request.Method = HttpMethods.Get; await Assert.That(await Prepare(currentHttp)).IsNull(); currentHttp.Request.Method = HttpMethods.Post;
        currentHttp.Request.Headers.Origin = "https://example.invalid";
        await Assert.That(await Prepare(currentHttp)).IsNull(); currentHttp.Request.Headers.Remove("Origin");
        currentHttp.Request.Headers.Authorization = "invalid-token";
        await Assert.That(await Prepare(currentHttp)).IsNull(); currentHttp.Request.Headers.Authorization = token;
        await Assert.That(store.Count).IsEqualTo(0);
        await factory.SeedUserAsync("synthetic-poster-prepare-viewer", "synthetic-viewer-pass");
        using var viewer = factory.CreateClient();
        var otherToken = (await Api(viewer, "auth/login", new { username = "synthetic-poster-prepare-viewer", password = "synthetic-viewer-pass" })).GetProperty("token").GetString()!;
        var wrongActor = Context(services, admin, otherToken); wrongActor.Request.Method = HttpMethods.Post;
        var viewerId = await db.Users.AsNoTracking().Where(u => u.Username == "synthetic-poster-prepare-viewer").Select(u => u.Id).SingleAsync();
        wrongActor.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier,
            viewerId.ToString(System.Globalization.CultureInfo.InvariantCulture))], "Synthetic actual viewer token"));
        await Assert.That(await Prepare(wrongActor)).IsNull();
        var first = await Prepare(currentHttp); await Assert.That(first).IsNotNull();
        await Assert.That(first!.Nonce != Guid.Empty && first.LibraryId == ids.Library && first.ItemId == ids.Item &&
            first.TextRevision == 3 && first.AssetRevision == 1 && first.Kind == "poster" &&
            first.ExpiresAt - time.GetUtcNow() == TimeSpan.FromSeconds(60)).IsTrue();
        var dto = JsonSerializer.Serialize(first);
        foreach (var forbidden in new[] { "SourceAlias", "ExternalId", "ScopeDigest", "HostDigest", "Bytes", "Token", "Path", "Url" })
            await Assert.That(dto.Contains(forbidden, StringComparison.Ordinal)).IsFalse();
        await Assert.That(await Prepare(currentHttp)).IsNull(); // duplicate live plan
        await Assert.That(await Inspect(currentHttp, first.Nonce)).IsTrue();
        await Assert.That(await Inspect(http, first.Nonce)).IsFalse(); // same actor different JWT
        await Assert.That(await Inspect(wrongActor, first.Nonce)).IsFalse();
        await Assert.That(await Inspect(currentHttp, first.Nonce, new StandalonePosterReadApprovalStore(time))).IsFalse(); // restart/new empty store
        time.Advance(TimeSpan.FromSeconds(60));
        await Assert.That(await Inspect(currentHttp, first.Nonce)).IsFalse();
        await Assert.That(store.Count).IsEqualTo(0);
        var next = await Prepare(currentHttp); await Assert.That(next).IsNotNull();
        var previousHost = host; host = host with { ConfigurationRevision = host.ConfigurationRevision + 1 };
        await Assert.That(await Inspect(currentHttp, next!.Nonce)).IsFalse();
        host = previousHost; await Assert.That(await Inspect(currentHttp, next.Nonce)).IsFalse(); // discarded, never revives
        var oldEpoch = await Prepare(currentHttp); await Assert.That(oldEpoch).IsNotNull();
        var generation = gate.RestoreGeneration;
        using (var input = new MemoryStream(archive, writable: false))
            await Assert.That((await backup.RestoreAsync(input, null, null)).RestoredRows > 0).IsTrue();
        await Assert.That(gate.RestoreGeneration != generation).IsTrue();
        await Assert.That(await Inspect(currentHttp, oldEpoch!.Nonce)).IsFalse();
        // A new explicit metadata-only proposal after a current login is not
        // a restored read permission, nor does it return or read image bytes.
        var freshToken = (await Api(relogin, "auth/login", new { username = "admin", password = "admin" })).GetProperty("token").GetString()!;
        var freshHttp = Context(services, admin, freshToken); freshHttp.Request.Method = HttpMethods.Post;
        var afterRestore = await Prepare(freshHttp); await Assert.That(afterRestore).IsNotNull();
        await Assert.That(await Inspect(freshHttp, afterRestore!.Nonce)).IsTrue();
        await Assert.That(afterRestore.Nonce != oldEpoch.Nonce && probe.LengthReaders > 0 && probe.RawBytesReaders == 0).IsTrue();
        // Pure memory-only guard capacity check. These deliberately distinct
        // synthetic digests cannot match a real current historical pair and
        // are never used to read, dispatch, or authorize anything.
        var freshCapture = new StandalonePosterAuthorityCapture(runtime, freshHttp, sibling, mount, gate, () => host);
        var live = await freshCapture.CaptureAsync(request); await Assert.That(live).IsNotNull();
        var binding = store.Inspect(afterRestore.Nonce, live!.ActorId, live.Auth);
        await Assert.That(binding).IsNotNull();
        var bounded = new StandalonePosterReadApprovalStore(time);
        for (int n = 0; n < StandalonePosterReadApprovalStore.MaxEntries; n++)
        {
            var syntheticDigest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(BitConverter.GetBytes(n)));
            await Assert.That(bounded.Issue(binding! with { HistoricalPairDigest = syntheticDigest })).IsNotNull();
        }
        await Assert.That(bounded.Count).IsEqualTo(64);
        await Assert.That(bounded.Issue(binding! with { HistoricalPairDigest = new string('A', 64) })).IsNull();
        time.Advance(TimeSpan.FromSeconds(60));
        await Assert.That(bounded.Count).IsEqualTo(0);
        await Assert.That(fake.Fetches).IsEqualTo(1);
        var remaining = await db.Set<StandalonePosterEvent>().AsNoTracking().OrderBy(e => e.Phase).ToListAsync();
        await Assert.That(JsonSerializer.Serialize(remaining)).IsEqualTo(JsonSerializer.Serialize(events));
        var currentObject = await db.Set<StandalonePosterObject>().AsNoTracking().SingleAsync();
        await Assert.That(currentObject.Bytes.AsSpan().SequenceEqual(prior.Bytes)).IsTrue();
        await PosterOnlyObjectState(db, ids.Item, receiptCount);
    }

    private sealed record PosterReadConfirmInput(Guid Nonce, bool Approved, long LibraryId, long ItemId,
        long TextRevision, long AssetRevision, string Kind);

    // Test-only real Kestrel entry. This is not a shipping route or DI binding.
    private sealed class PosterReadConfirmFixture(Func<StandalonePosterReadConfirmRuntime> read,
        StandalonePosterReadApprovalRuntime approval, StandalonePosterRuntime poster,
        Func<StandaloneProviderHostStamp?> host, StandalonePosterReadApprovalStore store) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(nextDelegate => async ctx =>
            {
                if (ctx.Request.Path != "/qa/isolated-poster-confirm") { await nextDelegate(ctx); return; }
                var authenticated = await ctx.AuthenticateAsync();
                if (authenticated.Succeeded && authenticated.Principal != null) ctx.User = authenticated.Principal;
                var input = await ctx.Request.ReadFromJsonAsync<PosterReadConfirmInput>();
                if (input == null) { ctx.Response.StatusCode = 404; return; }
                var services = ctx.RequestServices;
                await StandaloneWorkEndpoints.ConfirmIsolatedStandalonePosterReadAsync(read(), approval, poster, ctx,
                    services.GetRequiredService<OpenListDbContext>(), services.GetRequiredService<MountService>(),
                    services.GetRequiredService<BackupMaintenanceGate>(), host, store, input.Nonce, input.Approved,
                    input.LibraryId, input.ItemId, input.TextRevision, input.AssetRevision, input.Kind);
            });
            next(app);
        };
    }
    [Test]
    public async Task Poster_new_read_confirm_real_http_consumes_once_and_rechecks_current_scope()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        var approval = new StandalonePosterReadApprovalRuntime(true, 1);
        var read = new StandalonePosterReadConfirmRuntime(true, 1);
        var posterRuntime = new StandalonePosterRuntime(true, 1);
        var host = Host();
        var time = new PosterClock(DateTimeOffset.UtcNow);
        var store = new StandalonePosterReadApprovalStore(time);
        await using var factory = Factory(readerFixture: true, extra: s =>
            s.AddSingleton<IStartupFilter>(new PosterReadConfirmFixture(() => read, approval, posterRuntime, () => host, store)));
        var isolatedPort = StandaloneHighPortFixture.ProbePort();
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, isolatedPort));
        using var admin = factory.CreateClient();
        StandaloneHighPortFixture.RequireClientOrigin(factory.Services, admin, isolatedPort);
        await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var db = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token);
        var mount = services.GetRequiredService<MountService>(); var gate = services.GetRequiredService<BackupMaintenanceGate>();
        var clock = services.GetRequiredService<TimeProvider>();
        await SeedFirstPosterText(db, http, mount, gate, host, clock, ids.Library, ids.Item);
        var receiptCount = await db.Set<ResourceGraphReceipt>().CountAsync();
        var runtime = posterRuntime;
        var capture = new StandalonePosterAuthorityCapture(runtime, http, db, mount, gate, () => host);
        var journal = new StandalonePosterIntentJournal(new(true, 1), runtime, http, db, mount, gate, () => host, clock);
        var writer = new StandalonePosterAtomicApply(new(true, 1), runtime, http, db, mount, gate, () => host, clock);
        var fake = new PosterFake(); var pipeline = new StandalonePosterPipeline(runtime, capture, fake, clock);
        var request = new StandalonePosterRequest(ids.Library, ids.Item, 3, 1, "tmdb", "poster");
        var plan = await pipeline.PrepareAsync(request); await Assert.That(plan).IsNotNull();
        await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(plan!, ApprovePoster(plan!), Guid.NewGuid(), journal, writer)).IsNotNull();
        var prior = await db.Set<StandalonePosterObject>().AsNoTracking().SingleAsync();
        var events = await db.Set<StandalonePosterEvent>().AsNoTracking().OrderBy(e => e.Phase).ToListAsync();
        var backup = Backup(db, services); var archive = await ExportBackupAsync(backup);
        var origin = admin.BaseAddress;
        if (origin is not { Scheme: "http", Host: "127.0.0.1", Port: >= 49152 and <= 65535 } ||
            origin.Port != isolatedPort)
            throw new InvalidOperationException("Expected actual isolated high-port IPv4 origin.");
        using var browser = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        { BaseAddress = origin, AllowAutoRedirect = false });
        using var relogin = factory.CreateClient();
        async Task<string> Login() => (await Api(relogin, "auth/login", new { username = "admin", password = "admin" })).GetProperty("token").GetString()!;
        var token = await Login(); await Assert.That(token != ids.Token).IsTrue();
        async Task<PosterReadConfirmInput> Prepare(string current)
        {
            var ctx = Context(services, admin, current); ctx.Request.Method = HttpMethods.Post;
            var proposed = await StandaloneWorkEndpoints.PrepareStandalonePosterReadApprovalAsync(approval, runtime, ctx, db,
                mount, gate, () => host, store, ids.Library, ids.Item, 3, 1, "poster");
            await Assert.That(proposed).IsNotNull();
            return new(proposed!.Nonce, true, proposed.LibraryId, proposed.ItemId, proposed.TextRevision, proposed.AssetRevision, proposed.Kind);
        }
        async Task Confirm(string? jwt, PosterReadConfirmInput input, bool expected, HttpMethod? method = null,
            string? header = null, string? value = null, string suffix = "")
        {
            using var req = new HttpRequestMessage(method ?? HttpMethod.Post, "/qa/isolated-poster-confirm" + suffix)
            { Content = JsonContent.Create(input) };
            if (jwt != null) req.Headers.TryAddWithoutValidation("Authorization", jwt);
            if (header != null) req.Headers.TryAddWithoutValidation(header, value);
            using var result = await browser.SendAsync(req);
            var bytes = await result.Content.ReadAsByteArrayAsync();
            await Assert.That(result.Headers.CacheControl?.NoStore == true &&
                result.Headers.TryGetValues("X-Content-Type-Options", out var types) && types.Single() == "nosniff" &&
                result.Headers.TryGetValues("Cross-Origin-Resource-Policy", out var corp) && corp.Single() == "same-origin" &&
                result.Headers.TryGetValues("Referrer-Policy", out var refer) && refer.Single() == "no-referrer").IsTrue();
            await Assert.That(result.Headers.Location == null && !result.Headers.Contains("Access-Control-Allow-Origin") &&
                !result.Headers.Contains("ETag") && !result.Headers.Contains("Accept-Ranges") &&
                result.Content.Headers.ContentRange == null && result.Content.Headers.ContentDisposition == null).IsTrue();
            if (expected) await Assert.That(result.StatusCode == HttpStatusCode.OK &&
                result.Content.Headers.ContentType?.MediaType == "image/png" && result.Content.Headers.ContentLength == prior.Bytes.Length &&
                bytes.AsSpan().SequenceEqual(prior.Bytes)).IsTrue();
            else await Assert.That(result.StatusCode == HttpStatusCode.NotFound && bytes.Length == 0).IsTrue();
        }
        var first = await Prepare(token);
        await Confirm(null, first, false);
        await Confirm("invalid-synthetic-token", first, false);
        await Confirm(ids.Token, first, false); // mismatched session cannot burn an explicit current proposal
        await Confirm(token, first, false, HttpMethod.Head);
        await Confirm(token, first, false, header: "Range", value: "bytes=0-1");
        await Confirm(token, first, false, header: "If-Range", value: "\"synthetic\"");
        await Confirm(token, first, false, header: "Origin", value: "https://example.invalid");
        await Confirm(token, first, false, header: "Sec-Fetch-Site", value: "same-site");
        await Confirm(token, first, false, suffix: "?access_token=invalid");
        read = new(); await Confirm(token, first, false); read = new(true, 1);
        await factory.SeedUserAsync("synthetic-poster-confirm-viewer", "synthetic-viewer-pass");
        using var other = factory.CreateClient();
        var otherToken = (await Api(other, "auth/login", new { username = "synthetic-poster-confirm-viewer", password = "synthetic-viewer-pass" })).GetProperty("token").GetString()!;
        await Confirm(otherToken, first, false);
        await Confirm(token, first, true);
        await Confirm(token, first, false);
        var denied = await Prepare(token); await Confirm(token, denied with { Approved = false }, false); await Confirm(token, denied, false);
        var wrong = await Prepare(token); await Confirm(token, wrong with { AssetRevision = 2 }, false); await Confirm(token, wrong, false);
        var expired = await Prepare(token); time.Advance(TimeSpan.FromSeconds(60)); await Confirm(token, expired, false);
        var changedHost = await Prepare(token); var originalHost = host; host = host with { ConfigurationRevision = host.ConfigurationRevision + 1 };
        await Confirm(token, changedHost, false); host = originalHost; await Confirm(token, changedHost, false);
        var changedRoot = await Prepare(token); var lib = await db.MediaLibraries.AsNoTracking().SingleAsync(l => l.Id == ids.Library);
        await db.MediaLibraries.Where(l => l.Id == ids.Library).ExecuteUpdateAsync(x => x.SetProperty(l => l.RootVersion, lib.RootVersion + 1));
        await Confirm(token, changedRoot, false);
        await db.MediaLibraries.Where(l => l.Id == ids.Library).ExecuteUpdateAsync(x => x.SetProperty(l => l.RootVersion, lib.RootVersion));
        await Confirm(token, changedRoot, false);
        var corrupt = await Prepare(token); var broken = prior.Bytes.ToArray(); broken[0] ^= 1;
        await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "x_standalone_poster_objects" SET "Bytes"={broken} WHERE "ItemId"={ids.Item}""");
        await Confirm(token, corrupt, false);
        await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "x_standalone_poster_objects" SET "Bytes"={prior.Bytes} WHERE "ItemId"={ids.Item}""");
        await Confirm(token, corrupt, false);
        var beforeFailure = await Prepare(token); var gen = gate.RestoreGeneration;
        using (var invalid = new MemoryStream([1, 2, 3], writable: false))
            await Assert.ThrowsAsync<BackupException>(() => backup.RestoreAsync(invalid, null, null));
        await Assert.That(gate.RestoreGeneration != gen).IsTrue(); await Confirm(token, beforeFailure, false);
        var beforeRestore = await Prepare(token); gen = gate.RestoreGeneration;
        using (var input = new MemoryStream(archive, writable: false))
            await Assert.That((await backup.RestoreAsync(input, null, null)).RestoredRows > 0).IsTrue();
        await Assert.That(gate.RestoreGeneration != gen).IsTrue(); await Confirm(token, beforeRestore, false);
        var newToken = await Login(); var fresh = await Prepare(newToken); await Confirm(token, fresh, false);
        await Confirm(newToken, fresh, true); await Confirm(newToken, fresh, false);
        await Assert.That(store.Count).IsEqualTo(0);
        await Assert.That(fake.Fetches).IsEqualTo(1);
        await Assert.That(JsonSerializer.Serialize(await db.Set<StandalonePosterEvent>().AsNoTracking().OrderBy(e => e.Phase).ToListAsync()))
            .IsEqualTo(JsonSerializer.Serialize(events));
        await Assert.That((await db.Set<StandalonePosterObject>().AsNoTracking().SingleAsync()).Bytes.AsSpan().SequenceEqual(prior.Bytes)).IsTrue();
        await PosterOnlyObjectState(db, ids.Item, receiptCount);
        await Assert.That(services.GetServices<Microsoft.AspNetCore.Routing.EndpointDataSource>().SelectMany(x => x.Endpoints)
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>().Any(x => x.RoutePattern.RawText?.Contains("isolated-poster-confirm") == true)).IsFalse();
    }

    [Test]
    public async Task Poster_registered_read_routes_are_default_off_and_keep_outer_admin_policy()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory(); // old create/manual gates only; new poster gates retain production defaults
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        var p = "/api/media/manage/standalone-works";
        using var scope = factory.Services.CreateScope(); var services = scope.ServiceProvider;
        await Assert.That(!services.GetRequiredService<StandalonePosterRuntime>().IsolatedEnabled &&
            !services.GetRequiredService<StandalonePosterReadApprovalRuntime>().IsolatedEnabled &&
            !services.GetRequiredService<StandalonePosterReadConfirmRuntime>().IsolatedEnabled &&
            services.GetRequiredService<StandalonePosterReadHost>().Current() == null).IsTrue();
        var routes = services.GetServices<Microsoft.AspNetCore.Routing.EndpointDataSource>().SelectMany(x => x.Endpoints)
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>().Where(x => x.RoutePattern.RawText?.Contains("/poster-read/") == true).ToList();
        await Assert.That(routes.Count).IsEqualTo(3);
        await Assert.That(routes.All(r => r.Metadata.GetOrderedMetadata<Microsoft.AspNetCore.Authorization.IAuthorizeData>().Any(m => m.Policy == "admin") &&
            r.Metadata.GetMetadata<Microsoft.AspNetCore.Authorization.IAllowAnonymous>() == null &&
            r.Metadata.GetMetadata<Microsoft.AspNetCore.Cors.DisableCorsAttribute>() != null)).IsTrue();
        using var capReq = new HttpRequestMessage(HttpMethod.Get, p + "/poster-read/capability");
        capReq.Headers.TryAddWithoutValidation("Authorization", ids.Token);
        using var capRes = await admin.SendAsync(capReq);
        await Assert.That(capRes.StatusCode == HttpStatusCode.OK && !(await capRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("enabled").GetBoolean()).IsTrue();
        var action = p + $"/libraries/{ids.Library}/works/{ids.Item}/metadata/poster-read/prepare";
        using var actionReq = new HttpRequestMessage(HttpMethod.Post, action)
        { Content = JsonContent.Create(new { textRevision = 3, assetRevision = 1, kind = "poster" }) };
        actionReq.Headers.TryAddWithoutValidation("Authorization", ids.Token);
        using var actionRes = await admin.SendAsync(actionReq);
        await Assert.That(actionRes.StatusCode == HttpStatusCode.NotFound && (await actionRes.Content.ReadAsByteArrayAsync()).Length == 0).IsTrue();
        using var unauth = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        { BaseAddress = admin.BaseAddress, AllowAutoRedirect = false });
        using var unauthReq = new HttpRequestMessage(HttpMethod.Post, action) { Content = JsonContent.Create(new { }) };
        using var unauthRes = await unauth.SendAsync(unauthReq);
        await Assert.That(unauthRes.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden).IsTrue();
        await Assert.That(services.GetRequiredService<StandalonePosterReadApprovalStore>().Count).IsEqualTo(0);
    }
    [Test]
    public async Task Poster_registered_read_routes_require_exact_body_gate_and_current_scope()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        var approval = new StandalonePosterReadApprovalRuntime(true, 1);
        var read = new StandalonePosterReadConfirmRuntime(true, 1);
        var posterRuntime = new StandalonePosterRuntime(true, 1);
        var host = Host();
        var time = new PosterClock(DateTimeOffset.UtcNow);
        var store = new StandalonePosterReadApprovalStore(time);
        await using var factory = Factory(readerFixture: true, extra: s =>
        {
            s.Replace(ServiceDescriptor.Singleton(posterRuntime));
            s.Replace(ServiceDescriptor.Singleton(approval));
            s.Replace(ServiceDescriptor.Singleton(read));
            s.Replace(ServiceDescriptor.Singleton(new StandalonePosterReadHost(() => host)));
            s.Replace(ServiceDescriptor.Singleton(store));
        });
        var isolatedPort = StandaloneHighPortFixture.ProbePort();
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, isolatedPort));
        using var admin = factory.CreateClient();
        StandaloneHighPortFixture.RequireClientOrigin(factory.Services, admin, isolatedPort);
        await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var db = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token);
        var mount = services.GetRequiredService<MountService>(); var gate = services.GetRequiredService<BackupMaintenanceGate>();
        var clock = services.GetRequiredService<TimeProvider>();
        await SeedFirstPosterText(db, http, mount, gate, host, clock, ids.Library, ids.Item);
        var receiptCount = await db.Set<ResourceGraphReceipt>().CountAsync();
        var runtime = posterRuntime;
        var capture = new StandalonePosterAuthorityCapture(runtime, http, db, mount, gate, () => host);
        var journal = new StandalonePosterIntentJournal(new(true, 1), runtime, http, db, mount, gate, () => host, clock);
        var writer = new StandalonePosterAtomicApply(new(true, 1), runtime, http, db, mount, gate, () => host, clock);
        var fake = new PosterFake(); var pipeline = new StandalonePosterPipeline(runtime, capture, fake, clock);
        var request = new StandalonePosterRequest(ids.Library, ids.Item, 3, 1, "tmdb", "poster");
        var plan = await pipeline.PrepareAsync(request); await Assert.That(plan).IsNotNull();
        await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(plan!, ApprovePoster(plan!), Guid.NewGuid(), journal, writer)).IsNotNull();
        var prior = await db.Set<StandalonePosterObject>().AsNoTracking().SingleAsync();
        var events = await db.Set<StandalonePosterEvent>().AsNoTracking().OrderBy(e => e.Phase).ToListAsync();
        var backup = Backup(db, services); var archive = await ExportBackupAsync(backup);
        var origin = admin.BaseAddress;
        if (origin is not { Scheme: "http", Host: "127.0.0.1", Port: >= 49152 and <= 65535 } ||
            origin.Port != isolatedPort)
            throw new InvalidOperationException("Expected actual isolated high-port IPv4 origin.");
        using var browser = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        { BaseAddress = origin, AllowAutoRedirect = false });
        var p = "/api/media/manage/standalone-works";
        var target = p + $"/libraries/{ids.Library}/works/{ids.Item}/metadata/poster-read";
        using var relogin = factory.CreateClient();
        var token = (await Api(relogin, "auth/login", new { username = "admin", password = "admin" })).GetProperty("token").GetString()!;
        await Assert.That(token != ids.Token).IsTrue();
        async Task<HttpResponseMessage> Send(string? jwt, string path, HttpMethod method, string? json = null, string? header = null,
            string? value = null, string contentType = "application/json", bool chunked = false)
        {
            using var req = new HttpRequestMessage(method, path);
            if (json != null) req.Content = new StringContent(json, System.Text.Encoding.UTF8, contentType);
            if (chunked) req.Headers.TransferEncodingChunked = true;
            if (jwt != null) req.Headers.TryAddWithoutValidation("Authorization", jwt);
            if (header != null) req.Headers.TryAddWithoutValidation(header, value);
            return await browser.SendAsync(req);
        }
        async Task Refused(string? jwt, string path, string json, string? header = null, string? value = null,
            string contentType = "application/json", bool chunked = false)
        {
            using var res = await Send(jwt, path, HttpMethod.Post, json, header, value, contentType, chunked);
            if (jwt == token || jwt == ids.Token)
                await Assert.That(res.StatusCode == HttpStatusCode.NotFound && (await res.Content.ReadAsByteArrayAsync()).Length == 0).IsTrue();
            else await Assert.That(res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound).IsTrue();
            await Assert.That(res.Headers.Location == null && !res.Headers.Contains("Access-Control-Allow-Origin")).IsTrue();
        }
        const string body = "{\"textRevision\":3,\"assetRevision\":1,\"kind\":\"poster\"}";
        async Task<Guid> Prepare()
        {
            using var res = await Send(token, target + "/prepare", HttpMethod.Post, body);
            await Assert.That(res.StatusCode == HttpStatusCode.OK && res.Headers.CacheControl?.NoStore == true).IsTrue();
            var dto = await res.Content.ReadFromJsonAsync<JsonElement>();
            await Assert.That(dto.EnumerateObject().Select(x => x.Name).Order().SequenceEqual(new[] { "assetRevision", "expiresAt", "itemId", "kind", "libraryId", "nonce", "textRevision" })).IsTrue();
            await Assert.That(dto.GetProperty("libraryId").GetInt64() == ids.Library && dto.GetProperty("itemId").GetInt64() == ids.Item &&
                dto.GetProperty("textRevision").GetInt64() == 3 && dto.GetProperty("assetRevision").GetInt64() == 1 && dto.GetProperty("kind").GetString() == "poster").IsTrue();
            return dto.GetProperty("nonce").GetGuid();
        }
        string ConfirmBody(Guid nonce, bool approved = true) => JsonSerializer.Serialize(new { textRevision = 3, assetRevision = 1, kind = "poster", nonce, approved });
        using (var cap = await Send(token, p + "/poster-read/capability", HttpMethod.Get))
            await Assert.That(cap.StatusCode == HttpStatusCode.OK && (await cap.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("enabled").GetBoolean()).IsTrue();
        var originalHost = host; host = null!;
        using (var cap = await Send(token, p + "/poster-read/capability", HttpMethod.Get))
            await Assert.That(cap.StatusCode == HttpStatusCode.OK && !(await cap.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("enabled").GetBoolean()).IsTrue();
        await Refused(token, target + "/prepare", body); host = originalHost;
        await Refused(null, target + "/prepare", body);
        await Refused(token, target + "/prepare", body, "Origin", "https://example.invalid");
        await Refused(token, target + "/prepare", body, "Sec-Fetch-Site", "same-site");
        await Refused(token, target + "/prepare", body, "Range", "bytes=0-1");
        await Refused(token, target + "/prepare?access_token=bad", body);
        await Refused(token, target + "/prepare", body, contentType: "text/plain");
        await Refused(token, target + "/prepare", body.Insert(body.Length - 1, ",\"kind\":\"poster\""));
        await Refused(token, target + "/prepare", body.Insert(body.Length - 1, ",\"unknown\":0"));
        await Refused(token, target + "/prepare", body.Insert(body.Length - 1, ",\"nonce\":\"00000000-0000-0000-0000-000000000001\""));
        await Refused(token, target + "/prepare", body + new string(' ', 1024));
        await Refused(token, target + "/prepare", body + new string(' ', 1024), chunked: true);
        await Refused(token, target + "/prepare", "{\"textRevision\":3,\"assetRevision\":1}");
        await Refused(token, target + "/prepare", "{\"TextRevision\":3,\"assetRevision\":1,\"kind\":\"poster\"}");
        await Assert.That(store.Count).IsEqualTo(0);
        var nonce = await Prepare(); var confirm = ConfirmBody(nonce);
        await Refused(token, target + "/confirm", confirm.Insert(confirm.Length - 1, ",\"approved\":true"));
        await Refused(token, target + "/confirm", confirm.Insert(confirm.Length - 1, ",\"extra\":0"));
        await Refused(ids.Token, target + "/confirm", confirm);
        using (var res = await Send(token, target + "/confirm", HttpMethod.Post, confirm))
        {
            var bytes = await res.Content.ReadAsByteArrayAsync();
            await Assert.That(res.StatusCode == HttpStatusCode.OK && res.Content.Headers.ContentType?.MediaType == "image/png" &&
                res.Content.Headers.ContentLength == prior.Bytes.Length && bytes.AsSpan().SequenceEqual(prior.Bytes)).IsTrue();
            await Assert.That(res.Headers.CacheControl?.NoStore == true && res.Headers.GetValues("X-Content-Type-Options").Single() == "nosniff" &&
                res.Headers.GetValues("Cross-Origin-Resource-Policy").Single() == "same-origin" && res.Headers.GetValues("Referrer-Policy").Single() == "no-referrer" &&
                !res.Headers.Contains("Access-Control-Allow-Origin") && res.Headers.Location == null).IsTrue();
        }
        await Refused(token, target + "/confirm", confirm);
        var rejected = await Prepare(); await Refused(token, target + "/confirm", ConfirmBody(rejected, false)); await Refused(token, target + "/confirm", ConfirmBody(rejected));
        using (var old = await Send(token, p + $"/libraries/{ids.Library}/works/{ids.Item}/metadata/assets/1/poster?expectedTextRevision=3", HttpMethod.Get))
            await Assert.That(old.Content.Headers.ContentType?.MediaType != "image/png").IsTrue();
        await Assert.That(store.Count).IsEqualTo(0);
        await Assert.That(fake.Fetches).IsEqualTo(1);
        await Assert.That(JsonSerializer.Serialize(await db.Set<StandalonePosterEvent>().AsNoTracking().OrderBy(e => e.Phase).ToListAsync())).IsEqualTo(JsonSerializer.Serialize(events));
        await Assert.That((await db.Set<StandalonePosterObject>().AsNoTracking().SingleAsync()).Bytes.AsSpan().SequenceEqual(prior.Bytes)).IsTrue();
        await PosterOnlyObjectState(db, ids.Item, receiptCount);
    }
}