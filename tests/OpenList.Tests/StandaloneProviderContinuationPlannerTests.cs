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
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Endpoints;
using OpenList.Media.Services;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class StandaloneProviderContinuationPlannerTests
{
    private static readonly StandaloneContinuationRuntime Enabled = new(true, 1);
    private static readonly StandaloneProviderTextRow Candidate = new("43", "Synthetic second title", "Second original", 2026, "Second overview");

    [Test]
    public async Task Continuation_pure_selection_protects_existing_and_cleared_fields()
    {
        var work = new StandaloneWorkResult(10, 20, 5, "Manual title", MediaLibraryType.Movie, null, null,
            "Previously supplied", DateTimeOffset.UnixEpoch.AddDays(1));
        var owners = MediaFieldOwners.Serialize(new Dictionary<string,string>(StringComparer.Ordinal) {
            ["title"] = MediaFieldOwners.Manual, ["original_title"] = MediaFieldOwners.Manual,
            ["overview"] = "standalone-provider:tmdb" });
        var row = StandaloneWorkEndpoints.ProjectContinuationCandidate(work.Type, "tmdb", Candidate);
        await Assert.That(row).IsNotNull();
        var choice = StandaloneWorkEndpoints.SelectContinuationFields(work, owners, row!, ["year"]);
        await Assert.That(choice).IsNotNull();
        await Assert.That(choice!.Proposed.Title).IsEqualTo(work.Title);
        await Assert.That(choice.Proposed.OriginalTitle).IsNull();
        await Assert.That(choice.Proposed.Year).IsEqualTo(2026);
        await Assert.That(choice.Proposed.Overview).IsEqualTo(work.Overview);
        await Assert.That(string.Join(",", choice.AvailableFields)).IsEqualTo("year");
        await Assert.That(string.Join(",", choice.ProtectedFields)).IsEqualTo("title,original_title,overview");
        foreach (var selected in new[] { new[] { "title" }, new[] { "overview" }, new[] { "original_title" },
                     new[] { "year", "year" }, new[] { "year", "original_title" }, new[] { "poster" }, Array.Empty<string>() })
            await Assert.That(StandaloneWorkEndpoints.SelectContinuationFields(work, owners, row!, selected)).IsNull();
        foreach (var wrong in new[] { null, "{", "{\"title\":\"manual\",\"title\":\"manual\",\"overview\":\"standalone-provider:tmdb\"}",
                     "{\"title\":\"manual\",\"overview\":\"nfo\"}", "{\"title\":\"manual\"}",
                     "{\"title\":\"manual\",\"overview\":\"standalone-provider:code\"}",
                     "{\"title\":\"manual\",\"year\":\"standalone-provider:tmdb\",\"overview\":\"standalone-provider:tmdb\"}" })
            await Assert.That(StandaloneWorkEndpoints.ContinuationAvailableFields(work, wrong, row!)).IsNull();
        foreach (var id in new[] { "", "0", "-1", "a", "https://fake", "1/2", "9999999999999999999999" })
            await Assert.That(StandaloneWorkEndpoints.ProjectContinuationCandidate(work.Type, "tmdb", Candidate with { Id = id })).IsNull();
        await Assert.That(StandaloneWorkEndpoints.ProjectContinuationCandidate(work.Type, "code", Candidate)).IsNull();
        await Assert.That(StandaloneWorkEndpoints.ProjectContinuationCandidate(work.Type, "tmdb", Candidate with { Year = 1799 })).IsNull();
        var free = work with { OriginalTitle = null, Overview = null };
        var titleOnly = MediaFieldOwners.Serialize(new Dictionary<string,string> { ["title"] = MediaFieldOwners.Manual });
        var both = StandaloneWorkEndpoints.SelectContinuationFields(free, titleOnly, row!, ["original_title", "year"]);
        await Assert.That(both).IsNotNull();
        await Assert.That(both!.Proposed.OriginalTitle).IsEqualTo("Second original");
        await Assert.That(both.Proposed.Overview).IsNull();
        await Assert.That(StandaloneWorkEndpoints.SelectContinuationFields(free, titleOnly, row!, ["year", "original_title"])).IsNull();
    }

    private sealed class FirstTextFake : IStandaloneProviderTextTransport
    {
        internal int Searches, Details;
        public Task<IReadOnlyList<StandaloneProviderTextRow>?> SearchAsync(StandaloneProviderHostStamp host,
            StandaloneProviderTextQuery query, CancellationToken ct)
        {
            Searches++;
            return Task.FromResult<IReadOnlyList<StandaloneProviderTextRow>?>([new("42", "First candidate", "First original", 2026, "First overview")]);
        }
        public Task<StandaloneProviderTextRow?> DetailAsync(StandaloneProviderHostStamp host, string id,
            MediaLibraryType type, string language, CancellationToken ct)
        {
            Details++;
            return Task.FromResult<StandaloneProviderTextRow?>(new("42", "First candidate", "First original", 2026, "First overview"));
        }
    }
    private static TestWebAppFactory Factory() => new(false, s =>
    {
        s.Replace(ServiceDescriptor.Singleton(new StandaloneWorkRuntime(true, 1)));
        s.Replace(ServiceDescriptor.Singleton(new PrimaryMetadataRuntime(true)));
        s.AddSingleton(new GlobalTokenEpoch(null));
        s.Replace(ServiceDescriptor.Singleton(new StandaloneMetadataRuntime(true)));
        s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true)));
        s.Replace(ServiceDescriptor.Singleton(new MediaGraphConsumerRuntime(true, 1)));
    });
    private static async Task<JsonElement> Api(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync("/api/" + path, body);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        if (!response.IsSuccessStatusCode || json.GetProperty("code").GetInt32() != 200)
            throw new InvalidOperationException("Synthetic existing API failed: " + path);
        return json.GetProperty("data");
    }
    private static async Task<(string Token, long Library, long Item)> Seed(TestWebAppFactory factory, HttpClient admin)
    {
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("continuation/ordinary.txt", [1, 2, 3]);
        var login = await Api(admin, "auth/login", new { username = "admin", password = "admin" });
        var token = login.GetProperty("token").GetString()!;
        admin.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", token);
        var library = await Api(admin, "media/manage/library/libraries", new { name = "Synthetic continuation", path = "/test/continuation",
            type = 2, auto_scan = false, @private = true });
        var libraryId = library.GetProperty("id").GetInt64();
        var path = "media/manage/standalone-works/libraries/" + libraryId;
        // Both original title and year start empty with no owner.
        var preview = await Api(admin, path + "/preview", new { title = "Human title", type = 0 });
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
        var edited = await Api(admin, edit + "/preview", new { expectedRevision = 1, title = "Human corrected" });
        await Api(admin, edit + "/confirm", new { previewId = edited.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() });
        return (token, libraryId, itemId);
    }
    private static DefaultHttpContext Context(IServiceProvider services, HttpClient client, string token)
    {
        var http = new DefaultHttpContext { RequestServices = services };
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        http.Request.Host = new HostString(client.BaseAddress!.Authority);
        http.Request.Scheme = "http";
        http.Request.Headers.Authorization = token;
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "1")], "Synthetic fixture"));
        return http;
    }

    private static StandaloneProviderHostStamp Host() => new("tmdb", "official.legacy-scraper-tmdb",
        "standalone:" + Guid.NewGuid().ToString("N"), "1.0.0", 1, new string('A', 64));

    private static async Task<FirstTextFake> ApplyFirst(OpenListDbContext db, HttpContext http, MountService mount,
        BackupMaintenanceGate gate, StandaloneProviderHostStamp host, TimeProvider clock, long library, long item)
    {
        var text = new StandaloneProviderTextRuntime(true, 1);
        var intent = new StandaloneProviderIntentRuntime(true, 1);
        var capture = new StandaloneProviderAuthorityCapture(text, http, db, mount, gate, () => host);
        var journal = new StandaloneProviderIntentJournal(intent, text, http, db, mount, gate, () => host, clock);
        var writer = new StandaloneProviderAtomicApply(new(true, 1), intent, text, http, db, mount, gate, () => host, clock);
        var fake = new FirstTextFake();
        var pipeline = new StandaloneProviderTextPipeline(text, capture, fake, clock);
        var search = await pipeline.SearchAsync(new(library, item, 2, 1, "tmdb"));
        await Assert.That(search).IsNotNull();
        var compare = await pipeline.PreviewAsync(search!, "42");
        await Assert.That(compare).IsNotNull();
        await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(compare!, Guid.NewGuid(), ["overview"], journal, writer)).IsNotNull();
        await Assert.That(fake.Searches).IsEqualTo(1);
        await Assert.That(fake.Details).IsEqualTo(2);
        return fake;
    }
    private static async Task Manual(OpenListDbContext db, HttpContext http, MountService mount, BackupMaintenanceGate gate,
        TimeProvider clock, long library, long item, StandaloneMixedManualInput input)
    {
        using var plans = new StandaloneMixedManualPlanStore();
        var p = await StandaloneWorkEndpoints.PreviewMixedManualIsolatedAsync(new(true, 1), http, db, mount, gate,
            plans, clock, library, item, input);
        await Assert.That(p).IsNotNull();
        await Assert.That(await StandaloneWorkEndpoints.ConfirmMixedManualIsolatedAsync(new(true, 1), http, db, mount, gate,
            plans, clock, library, item, new(p!.PreviewId, Guid.NewGuid()))).IsNotNull();
    }

    private static async Task<string> Evidence(OpenListDbContext db, long itemId)
    {
        var current = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == itemId);
        var history = await db.Set<WorkMetadataRevision>().AsNoTracking().Where(r => r.ItemId == itemId).OrderBy(r => r.Revision).ToListAsync();
        var events = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().Where(e => e.ItemId == itemId)
            .OrderBy(e => e.OperationId).ThenBy(e => e.Phase).ToListAsync();
        var receipts = await db.Set<ResourceGraphReceipt>().AsNoTracking().OrderBy(r => r.RequestId).ToListAsync();
        var assets = await db.Set<WorkMetadataAsset>().AsNoTracking().Where(a => a.ItemId == itemId).ToListAsync();
        var grants = await db.Set<MediaGraphConsumerGrant>().AsNoTracking().Where(a => a.ItemId == itemId).ToListAsync();
        return JsonSerializer.Serialize(new { current, history, events, receipts, assets, grants });
    }
    private sealed class MovingClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset current = now;
        private long stamp;
        public override DateTimeOffset GetUtcNow() => current;
        public override long GetTimestamp() => stamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        internal void Advance(TimeSpan distance) { current += distance; stamp += distance.Ticks; }
    }

    [Test]
    public async Task Continuation_real_completed_mixed_authority_and_readonly_nonce_provenance()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory(); factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var db = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token); var mount = services.GetRequiredService<MountService>();
        var gate = services.GetRequiredService<BackupMaintenanceGate>(); var clock = services.GetRequiredService<TimeProvider>();
        var host = Host();
        var first = await ApplyFirst(db, http, mount, gate, host, clock, ids.Library, ids.Item);
        using var plan = new StandaloneProviderContinuationPlanner(Enabled, http, db, mount, gate, () => host, clock);
        var request = new StandaloneProviderTextRequest(ids.Library, ids.Item, 3, 1, "tmdb");
        await Assert.That(await plan.PlanFromSyntheticRowsAsync(request, [Candidate])).IsNull(); // no typed mixed manual yet
        await Manual(db, http, mount, gate, clock, ids.Library, ids.Item, new(3, "Human corrected", null, null, "Human override", ["overview"]));
        request = request with { ItemRevision = 4 };
        var oldEvidence = await Evidence(db, ids.Item);
        var capture = await StandaloneWorkEndpoints.CaptureContinuationIsolatedAsync(Enabled, http, db, mount, gate, () => host, request);
        await Assert.That(capture).IsNotNull();
        await Assert.That(capture!.LastManualRequestId).IsNotEqualTo(Guid.Empty);
        await Assert.That(capture.Current.HistoryRevision).IsEqualTo(3);
        await Assert.That(capture.Current.RestoreGeneration).IsEqualTo(gate.RestoreGeneration);
        await Assert.That(capture.Host).IsEqualTo(host);
        await Assert.That(capture.FirstProviderOperationId).IsNotEqualTo(Guid.Empty);
        using var closed = new StandaloneProviderContinuationPlanner(new(), http, db, mount, gate, () => host, clock);
        await Assert.That(await closed.PlanFromSyntheticRowsAsync(request, [Candidate])).IsNull();
        await Assert.That(await plan.PlanFromSyntheticRowsAsync(request with { ItemId = long.MaxValue }, [Candidate])).IsNull();
        await Assert.That(await plan.PlanFromSyntheticRowsAsync(request with { LibraryId = long.MaxValue }, [Candidate])).IsNull();
        await Assert.That(await plan.PlanFromSyntheticRowsAsync(request with { ItemRevision = 3 }, [Candidate])).IsNull();
        await Assert.That(await plan.PlanFromSyntheticRowsAsync(request with { PolicyRevision = 2 }, [Candidate])).IsNull();
        await Assert.That(await plan.PlanFromSyntheticRowsAsync(request with { Source = "code" }, [Candidate])).IsNull();
        await Assert.That(await plan.PlanFromSyntheticRowsAsync(request, [Candidate, Candidate])).IsNull();
        await Assert.That(await plan.PlanFromSyntheticRowsAsync(request, [Candidate with { Id = "https://fake" }])).IsNull();
        http.Request.Headers.Authorization = "synthetic-invalid";
        await Assert.That(await plan.PlanFromSyntheticRowsAsync(request, [Candidate])).IsNull();
        http.Request.Headers.Authorization = ids.Token;
        http.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1");
        await Assert.That(await plan.PlanFromSyntheticRowsAsync(request, [Candidate])).IsNull();
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        var one = await plan.PlanFromSyntheticRowsAsync(request, [Candidate]);
        await Assert.That(one).IsNotNull();
        using var other = new StandaloneProviderContinuationPlanner(Enabled, http, db, mount, gate, () => host, clock);
        await Assert.That(await other.PreviewFromSyntheticDetailAsync(one!.Nonce, request, "43", Candidate, ["year"])).IsNull();
        var preview = await plan.PreviewFromSyntheticDetailAsync(one!.Nonce, request, "43", Candidate, ["original_title", "year"]);
        await Assert.That(preview).IsNotNull();
        await Assert.That(preview!.Selection.Proposed.Title).IsEqualTo("Human corrected");
        await Assert.That(preview.Selection.Proposed.OriginalTitle).IsEqualTo("Second original");
        await Assert.That(preview.Selection.Proposed.Year).IsEqualTo(2026);
        await Assert.That(preview.Selection.Proposed.Overview).IsEqualTo("Human override");
        await Assert.That(preview.PreviewDigest.Length).IsEqualTo(64);
        await Assert.That(await plan.PreviewFromSyntheticDetailAsync(one.Nonce, request, "43", Candidate, ["year"])).IsNull();

        var mismatch = await plan.PlanFromSyntheticRowsAsync(request, [Candidate]);
        await Assert.That(mismatch).IsNotNull();
        await Assert.That(await plan.PreviewFromSyntheticDetailAsync(mismatch!.Nonce, request, "43", Candidate with { Year = 2027 }, ["year"])).IsNull();
        await Assert.That(await plan.PreviewFromSyntheticDetailAsync(mismatch.Nonce, request, "43", Candidate, ["year"])).IsNull();
        var protectedPlan = await plan.PlanFromSyntheticRowsAsync(request, [Candidate]);
        await Assert.That(protectedPlan).IsNotNull();
        await Assert.That(await plan.PreviewFromSyntheticDetailAsync(protectedPlan!.Nonce, request, "43", Candidate, ["overview"])).IsNull();
        var changedHost = await plan.PlanFromSyntheticRowsAsync(request, [Candidate]);
        await Assert.That(changedHost).IsNotNull();
        var beforeHost = host;
        host = host with { ConfigurationRevision = 2 };
        await Assert.That(await plan.PreviewFromSyntheticDetailAsync(changedHost!.Nonce, request, "43", Candidate, ["year"])).IsNull();
        host = beforeHost;
        await Assert.That(await plan.PreviewFromSyntheticDetailAsync(changedHost.Nonce, request, "43", Candidate, ["year"])).IsNull();
        var changedProfile = await plan.PlanFromSyntheticRowsAsync(request, [Candidate]);
        await Assert.That(changedProfile).IsNotNull();
        await db.Set<LibraryProfile>().Where(p => p.LibraryId == ids.Library).ExecuteUpdateAsync(s => s.SetProperty(p => p.Offline, true));
        await Assert.That(await plan.PreviewFromSyntheticDetailAsync(changedProfile!.Nonce, request, "43", Candidate, ["year"])).IsNull();
        await db.Set<LibraryProfile>().Where(p => p.LibraryId == ids.Library).ExecuteUpdateAsync(s => s.SetProperty(p => p.Offline, false));
        await Assert.That(await plan.PreviewFromSyntheticDetailAsync(changedProfile.Nonce, request, "43", Candidate, ["year"])).IsNull();
        await db.Set<MediaWorkOwnership>().Where(p => p.ItemId == ids.Item).ExecuteUpdateAsync(s => s.SetProperty(p => p.Revision, p => p.Revision + 1));
        await Assert.That(await plan.PlanFromSyntheticRowsAsync(request, [Candidate])).IsNull();
        await db.Set<MediaWorkOwnership>().Where(p => p.ItemId == ids.Item).ExecuteUpdateAsync(s => s.SetProperty(p => p.Revision, p => p.Revision - 1));
        await db.Set<PrimaryMetadataPolicy>().Where(p => p.LibraryId == ids.Library).ExecuteUpdateAsync(s => s.SetProperty(p => p.Revision, 2));
        await Assert.That(await plan.PlanFromSyntheticRowsAsync(request, [Candidate])).IsNull();
        await db.Set<PrimaryMetadataPolicy>().Where(p => p.LibraryId == ids.Library).ExecuteUpdateAsync(s => s.SetProperty(p => p.Revision, 1));
        var moving = new MovingClock(clock.GetUtcNow());
        using var expiring = new StandaloneProviderContinuationPlanner(Enabled, http, db, mount, gate, () => host, moving);
        var exp = await expiring.PlanFromSyntheticRowsAsync(request, [Candidate]);
        await Assert.That(exp).IsNotNull();
        moving.Advance(TimeSpan.FromMinutes(5));
        await Assert.That(await expiring.PreviewFromSyntheticDetailAsync(exp!.Nonce, request, "43", Candidate, ["year"])).IsNull();
        await Assert.That(await Evidence(db, ids.Item)).IsEqualTo(oldEvidence);

        // Actual P4b human set+clear protects a blank original-title field.
        var stale = await plan.PlanFromSyntheticRowsAsync(request, [Candidate]);
        await Assert.That(stale).IsNotNull();
        await Manual(db, http, mount, gate, clock, ids.Library, ids.Item, new(4, "Human corrected", "Human original", null, "Human override", ["original_title"]));
        await Manual(db, http, mount, gate, clock, ids.Library, ids.Item, new(5, "Human corrected", null, null, "Human override", ["original_title"]));
        await Assert.That(await plan.PreviewFromSyntheticDetailAsync(stale!.Nonce, request, "43", Candidate, ["year"])).IsNull();
        request = request with { ItemRevision = 6 };
        var clearedEvidence = await Evidence(db, ids.Item);
        var refuseClear = await plan.PlanFromSyntheticRowsAsync(request, [Candidate]);
        await Assert.That(refuseClear).IsNotNull();
        await Assert.That(await plan.PreviewFromSyntheticDetailAsync(refuseClear!.Nonce, request, "43", Candidate, ["original_title"])).IsNull();
        var year = await plan.PlanFromSyntheticRowsAsync(request, [Candidate]);
        await Assert.That(year).IsNotNull();
        var yearPreview = await plan.PreviewFromSyntheticDetailAsync(year!.Nonce, request, "43", Candidate, ["year"]);
        await Assert.That(yearPreview).IsNotNull();
        await Assert.That(string.Join(",", yearPreview!.Selection.AvailableFields)).IsEqualTo("year");
        await Assert.That(yearPreview.Selection.Proposed.OriginalTitle).IsNull();
        await Assert.That(yearPreview.Selection.Proposed.Year).IsEqualTo(2026);
        await Assert.That(await Evidence(db, ids.Item)).IsEqualTo(clearedEvidence);
        await Assert.That(first.Searches).IsEqualTo(1);
        await Assert.That(first.Details).IsEqualTo(2);

        // A disabled historical ACL row is still evidence of a graph relation;
        // it cannot be ignored by the continuation planning boundary.
        db.Add(new MediaGraphConsumerGrant { UserId = 1, LibraryId = ids.Library, ItemId = ids.Item,
            UnitId = Guid.Empty, FileId = 0, Allowed = false, Revision = 1, ChangedBy = 1, ChangedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        await Assert.That(await plan.PlanFromSyntheticRowsAsync(request, [Candidate])).IsNull();
    }

    [Test]
    public async Task Continuation_real_pending_poster_evidence_blocks_without_mutation()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory(); factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var db = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token); var mount = services.GetRequiredService<MountService>();
        var gate = services.GetRequiredService<BackupMaintenanceGate>(); var clock = services.GetRequiredService<TimeProvider>();
        var host = Host();
        await ApplyFirst(db, http, mount, gate, host, clock, ids.Library, ids.Item);
        await Manual(db, http, mount, gate, clock, ids.Library, ids.Item, new(3, "Human corrected", null, null, "Human override", ["overview"]));
        using var planner = new StandaloneProviderContinuationPlanner(Enabled, http, db, mount, gate, () => host, clock);
        var request = new StandaloneProviderTextRequest(ids.Library, ids.Item, 4, 1, "tmdb");
        var plan = await planner.PlanFromSyntheticRowsAsync(request, [Candidate]);
        await Assert.That(plan).IsNotNull();
        var text = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().SingleAsync(e => e.ItemId == ids.Item && e.Phase == 2);
        var owner = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleAsync(e => e.ItemId == ids.Item);
        var member = await db.Set<MediaLibraryItemLink>().AsNoTracking().SingleAsync(e => e.ItemId == ids.Item);
        var digest = new string('A', 64);
        var pending = new StandalonePosterEvent { OperationId = Guid.NewGuid(), RequestId = Guid.NewGuid(), ActorId = 1,
            LibraryId = ids.Library, ItemId = ids.Item, TextRevision = 3, TextHistoryRevision = 2,
            OwnershipRevision = owner.Revision, MembershipRevision = member.Revision, PolicyRevision = 1,
            SourceAlias = "tmdb", ExternalId = "42", TextOperationId = text.OperationId, TextRequestId = text.RequestId,
            ChainDigest = digest, SnapshotDigest = text.SnapshotDigest!, ScopeDigest = digest, HostDigest = digest,
            DescriptorDigest = digest, ApprovalDigest = digest, Phase = 1, RecordedAt = text.RecordedAt };
        await Assert.That(StandalonePosterEvidenceRules.Valid(pending)).IsTrue();
        db.Add(pending); await db.SaveChangesAsync();
        var evidence = await Evidence(db, ids.Item);
        await Assert.That(await planner.PlanFromSyntheticRowsAsync(request, [Candidate])).IsNull();
        await Assert.That(await planner.PreviewFromSyntheticDetailAsync(plan!.Nonce, request, "43", Candidate, ["year"])).IsNull();
        await Assert.That(await Evidence(db, ids.Item)).IsEqualTo(evidence);
        await Assert.That(await db.Set<StandalonePosterEvent>().CountAsync(e => e.ItemId == ids.Item)).IsEqualTo(1);
    }

    [Test]
    public async Task Continuation_real_restore_epoch_and_pending_text_block_private_plan()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory(); factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var db = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token); var mount = services.GetRequiredService<MountService>();
        var gate = services.GetRequiredService<BackupMaintenanceGate>(); var clock = services.GetRequiredService<TimeProvider>();
        var host = Host();
        await ApplyFirst(db, http, mount, gate, host, clock, ids.Library, ids.Item);
        await Manual(db, http, mount, gate, clock, ids.Library, ids.Item, new(3, "Human corrected", null, null, "Human override", ["overview"]));
        using var planner = new StandaloneProviderContinuationPlanner(Enabled, http, db, mount, gate, () => host, clock);
        var request = new StandaloneProviderTextRequest(ids.Library, ids.Item, 4, 1, "tmdb");
        var plan = await planner.PlanFromSyntheticRowsAsync(request, [Candidate]);
        await Assert.That(plan).IsNotNull();
        var backup = new FullBackupService(db, services.GetRequiredService<OpenList.Core.Configuration.DatabaseConfig>(), gate, clock);
        using var archive = new MemoryStream();
        await backup.ExportAsync(archive, null);
        var generation = gate.RestoreGeneration;
        using (var input = new MemoryStream(archive.ToArray(), false))
            await Assert.That((await backup.RestoreAsync(input, null, null)).RestoredRows).IsGreaterThan(0);
        await Assert.That(gate.RestoreGeneration).IsNotEqualTo(generation);
        await Assert.That(await planner.PreviewFromSyntheticDetailAsync(plan!.Nonce, request, "43", Candidate, ["year"])).IsNull();
        // Actual session may need reauthentication after restoration; use a
        // real new admin login, not a caller-fabricated authority stamp.
        admin.DefaultRequestHeaders.Remove("Authorization");
        var login = await Api(admin, "auth/login", new { username = "admin", password = "admin" });
        http.Request.Headers.Authorization = login.GetProperty("token").GetString()!;
        var next = await planner.PlanFromSyntheticRowsAsync(request, [Candidate]);
        await Assert.That(next).IsNotNull();
        var digest = new string('A', 64);
        var pending = new StandaloneProviderTextEvent { OperationId = Guid.NewGuid(), RequestId = Guid.NewGuid(), ActorId = 1,
            LibraryId = ids.Library, ItemId = ids.Item, ExpectedItemRevision = 4, ExpectedHistoryRevision = 3,
            SourceAlias = "tmdb", ScopeDigest = digest, CandidateDigest = digest, SelectionDigest = digest,
            Phase = 1, RecordedAt = DateTimeOffset.UtcNow };
        await Assert.That(StandaloneProviderTextEventRules.Valid(pending)).IsTrue();
        db.Add(pending); await db.SaveChangesAsync();
        var evidence = await Evidence(db, ids.Item);
        await Assert.That(await planner.PlanFromSyntheticRowsAsync(request, [Candidate])).IsNull();
        await Assert.That(await planner.PreviewFromSyntheticDetailAsync(next!.Nonce, request, "43", Candidate, ["year"])).IsNull();
        await Assert.That(await Evidence(db, ids.Item)).IsEqualTo(evidence);
        await Assert.That(await db.Set<StandaloneProviderTextEvent>().CountAsync(e => e.ItemId == ids.Item)).IsEqualTo(3);
    }
}
