using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
public sealed class StandaloneProviderContinuationIntentTests
{
    private static readonly StandaloneContinuationConfirmationRuntime Enabled = new(true, 1);
    private static readonly StandaloneProviderTextRow Candidate = new("43", "Synthetic second title", "Second original", 2026, "Second overview");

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
        var events = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().Where(e => e.ItemId == itemId && e.ExpectedItemRevision == 2)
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

    private sealed class InspectingDetail(Func<CancellationToken,Task> inspect, StandaloneProviderTextRow row,
        CancellationTokenSource? cancel = null) : IStandaloneContinuationSyntheticDetail
    {
        internal int Calls;
        public async Task<StandaloneProviderTextRow?> FreshAsync(StandaloneProviderHostStamp host, string externalId,
            MediaLibraryType type, string language, CancellationToken ct)
        {
            Calls++;
            await inspect(ct);
            cancel?.Cancel();
            ct.ThrowIfCancellationRequested();
            return row;
        }
    }

    private static async Task<StandaloneProviderTextEvent> ActualPending(TestWebAppFactory factory, OpenListDbContext caller,
        long item, Guid operation, Guid request)
    {
        // Independent scoped context proves the exact pending is committed
        // before the fake detail is ever invoked. No transaction-local trust.
        await using var scope = factory.Services.CreateAsyncScope();
        var sibling = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        await Assert.That(StandaloneProviderContinuationIntentJournal.SameStore(caller, sibling)).IsTrue();
        var rows = await sibling.Set<StandaloneProviderTextEvent>().AsNoTracking().Where(e => e.ItemId == item).ToListAsync();
        await Assert.That(rows.Count).IsEqualTo(3);
        var pending = rows.Single(e => e.OperationId == operation && e.RequestId == request);
        await Assert.That(StandaloneProviderTextEventRules.Valid(pending)).IsTrue();
        await Assert.That(pending.Phase).IsEqualTo(1);
        await Assert.That(pending.Status).IsEqualTo("pending");
        await Assert.That(pending.ExpectedItemRevision).IsEqualTo(4);
        await Assert.That(pending.ExpectedHistoryRevision).IsEqualTo(3);
        await Assert.That(await sibling.Set<ResourceGraphReceipt>().AnyAsync(r => r.RequestId == request || r.RequestId == operation)).IsFalse();
        await Assert.That(await sibling.Set<StandaloneProviderTextEvent>().AnyAsync(e => e.OperationId == operation && e.Phase == 2)).IsFalse();
        return pending;
    }

    [Test]
    public async Task Continuation_intent_real_pending_commit_readback_once_and_exact_frozen_prefix()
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
        await Manual(db, http, mount, gate, clock, ids.Library, ids.Item, new(3, "Human corrected", null, null, "Human override", ["overview"]));
        var request = new StandaloneProviderTextRequest(ids.Library, ids.Item, 4, 1, "tmdb");
        var frozen = await Evidence(db, ids.Item);
        using var confirmation = new StandaloneProviderContinuationConfirmation(Enabled, http, db, mount, gate, () => host, clock);
        using var closed = new StandaloneProviderContinuationConfirmation(new(), http, db, mount, gate, () => host, clock);
        await Assert.That(await closed.PrepareSyntheticReviewAsync(request, [Candidate], "43", Candidate, ["year"])).IsNull();
        await Assert.That(await confirmation.PrepareSyntheticReviewAsync(request, [Candidate], "43", Candidate, ["overview"])).IsNull();
        await Assert.That(await confirmation.PrepareSyntheticReviewAsync(request, [Candidate], "43", Candidate with { Year = 2027 }, ["year"])).IsNull();

        var unexpected = new InspectingDetail(_ => throw new InvalidOperationException("Unexpected synthetic dispatch"), Candidate);
        var collision = await confirmation.PrepareSyntheticReviewAsync(request, [Candidate], "43", Candidate, ["year"]);
        await Assert.That(collision).IsNotNull();
        var firstTerminal = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().SingleAsync(e => e.ItemId == ids.Item && e.Phase == 2);
        await Assert.That(await confirmation.ConfirmSyntheticIntentAsync(collision!.ConfirmationNonce, request,
            firstTerminal.OperationId, ["year"], unexpected)).IsNull();
        await Assert.That(await confirmation.ConfirmSyntheticIntentAsync(collision.ConfirmationNonce, request,
            Guid.NewGuid(), ["year"], unexpected)).IsNull();
        var changed = await confirmation.PrepareSyntheticReviewAsync(request, [Candidate], "43", Candidate, ["year"]);
        await Assert.That(changed).IsNotNull();
        var oldHost = host; host = host with { ConfigurationRevision = host.ConfigurationRevision + 1 };
        await Assert.That(await confirmation.ConfirmSyntheticIntentAsync(changed!.ConfirmationNonce, request,
            Guid.NewGuid(), ["year"], unexpected)).IsNull();
        host = oldHost;
        await Assert.That(await confirmation.ConfirmSyntheticIntentAsync(changed.ConfirmationNonce, request,
            Guid.NewGuid(), ["year"], unexpected)).IsNull();

        var moving = new MovingClock(clock.GetUtcNow());
        using var expiring = new StandaloneProviderContinuationConfirmation(Enabled, http, db, mount, gate, () => host, moving);
        var expired = await expiring.PrepareSyntheticReviewAsync(request, [Candidate], "43", Candidate, ["year"]);
        await Assert.That(expired).IsNotNull();
        moving.Advance(TimeSpan.FromMinutes(5));
        await Assert.That(await expiring.ConfirmSyntheticIntentAsync(expired!.ConfirmationNonce, request,
            Guid.NewGuid(), ["year"], unexpected)).IsNull();

        var epochPlan = await confirmation.PrepareSyntheticReviewAsync(request, [Candidate], "43", Candidate, ["year"]);
        await Assert.That(epochPlan).IsNotNull();
        var backup = new FullBackupService(db, services.GetRequiredService<OpenList.Core.Configuration.DatabaseConfig>(), gate, clock);
        using var archive = new MemoryStream(); await backup.ExportAsync(archive, null);
        var epoch = gate.RestoreGeneration;
        using (var input = new MemoryStream(archive.ToArray(), false))
            await Assert.That((await backup.RestoreAsync(input, null, null)).RestoredRows).IsGreaterThan(0);
        await Assert.That(gate.RestoreGeneration).IsNotEqualTo(epoch);
        await Assert.That(await confirmation.ConfirmSyntheticIntentAsync(epochPlan!.ConfirmationNonce, request,
            Guid.NewGuid(), ["year"], unexpected)).IsNull();
        admin.DefaultRequestHeaders.Remove("Authorization");
        var login = await Api(admin, "auth/login", new { username = "admin", password = "admin" });
        http.Request.Headers.Authorization = login.GetProperty("token").GetString()!;

        var review = await confirmation.PrepareSyntheticReviewAsync(request, [Candidate], "43", Candidate, ["year"]);
        await Assert.That(review).IsNotNull();
        using var another = new StandaloneProviderContinuationConfirmation(Enabled, http, db, mount, gate, () => host, clock);
        await Assert.That(await another.ConfirmSyntheticIntentAsync(review!.ConfirmationNonce, request,
            Guid.NewGuid(), ["year"], unexpected)).IsNull();
        // C1's displayed nonce/digest is not the private confirmation nonce.
        await Assert.That(await confirmation.ConfirmSyntheticIntentAsync(review.Review.Nonce, request,
            Guid.NewGuid(), ["year"], unexpected)).IsNull();
        await Assert.That(unexpected.Calls).IsEqualTo(0);
        await Assert.That(await db.Set<StandaloneProviderTextEvent>().CountAsync(e => e.ItemId == ids.Item)).IsEqualTo(2);
        await Assert.That(await Evidence(db, ids.Item)).IsEqualTo(frozen);

        var requestId = Guid.NewGuid();
        var detail = new InspectingDetail(async ignored => { _ = await ActualPending(factory, db, ids.Item, review.ConfirmationNonce, requestId); }, Candidate);
        var proof = await confirmation.ConfirmSyntheticIntentAsync(review.ConfirmationNonce, request, requestId, ["year"], detail);
        await Assert.That(proof).IsNotNull();
        await Assert.That(detail.Calls).IsEqualTo(1);
        var pending = await ActualPending(factory, db, ids.Item, review.ConfirmationNonce, requestId);
        await Assert.That(proof!.Pending).IsEqualTo(StandaloneWorkEndpoints.ContinuationPendingStamp(pending));
        await Assert.That(proof.Binding.Selection.Proposed.Year).IsEqualTo(2026);
        await Assert.That(proof.Binding.Selection.Proposed.OriginalTitle).IsNull();
        await Assert.That(proof.Binding.Selection.Proposed.Overview).IsEqualTo("Human override");
        await Assert.That(await Evidence(db, ids.Item)).IsEqualTo(frozen);
        await Assert.That(await confirmation.ConfirmSyntheticIntentAsync(review.ConfirmationNonce, request, requestId, ["year"], detail)).IsNull();
        await Assert.That(await confirmation.PrepareSyntheticReviewAsync(request, [Candidate], "43", Candidate, ["year"])).IsNull();
        await Assert.That(detail.Calls).IsEqualTo(1);
        await Assert.That(first.Searches).IsEqualTo(1);
        await Assert.That(first.Details).IsEqualTo(2);
        using var old = new StandaloneMixedManualPlanStore();
        await Assert.That(await StandaloneWorkEndpoints.PreviewMixedManualIsolatedAsync(new(true, 1), http, db, mount, gate, old, clock,
            ids.Library, ids.Item, new(4, "Human corrected", null, null, "No repeat", ["overview"]))).IsNull();
    }

    private sealed class FailAfterContinuationCommit : DbTransactionInterceptor
    {
        internal Guid OperationId;
        internal bool ObservedActualCommit;
        public override Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction,
            TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<StandaloneProviderTextEvent>()
                .Any(e => e.Entity.OperationId == OperationId && e.Entity.Phase == 1))
            {
                ObservedActualCommit = true;
                throw new InvalidOperationException("Synthetic unknown outcome after actual continuation pending commit.");
            }
            return base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
        }
    }

    [Test]
    public async Task Continuation_intent_real_unknown_commit_never_dispatches_or_reapplies()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory(); factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var original = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token); var mount = services.GetRequiredService<MountService>();
        var gate = services.GetRequiredService<BackupMaintenanceGate>(); var clock = services.GetRequiredService<TimeProvider>();
        var host = Host();
        await ApplyFirst(original, http, mount, gate, host, clock, ids.Library, ids.Item);
        await Manual(original, http, mount, gate, clock, ids.Library, ids.Item, new(3, "Human corrected", null, null, "Human override", ["overview"]));
        var frozen = await Evidence(original, ids.Item);
        var request = new StandaloneProviderTextRequest(ids.Library, ids.Item, 4, 1, "tmdb");
        var fault = new FailAfterContinuationCommit();
        await using var intercepted = await database.CreateSiblingWithInterceptorAsync(original, fault, gate);
        using var confirmation = new StandaloneProviderContinuationConfirmation(Enabled, http, intercepted, mount, gate, () => host, clock);
        var review = await confirmation.PrepareSyntheticReviewAsync(request, [Candidate], "43", Candidate, ["year"]);
        await Assert.That(review).IsNotNull();
        fault.OperationId = review!.ConfirmationNonce;
        var req = Guid.NewGuid();
        var detail = new InspectingDetail(_ => throw new InvalidOperationException("Unexpected synthetic dispatch"), Candidate);
        await Assert.That(await confirmation.ConfirmSyntheticIntentAsync(review.ConfirmationNonce, request, req, ["year"], detail)).IsNull();
        await Assert.That(fault.ObservedActualCommit).IsTrue();
        await Assert.That(detail.Calls).IsEqualTo(0);
        _ = await ActualPending(factory, intercepted, ids.Item, review.ConfirmationNonce, req);
        using var healthy = new StandaloneProviderContinuationConfirmation(Enabled, http, original, mount, gate, () => host, clock);
        await Assert.That(await healthy.PrepareSyntheticReviewAsync(request, [Candidate], "43", Candidate, ["year"])).IsNull();
        await Assert.That(await confirmation.ConfirmSyntheticIntentAsync(review.ConfirmationNonce, request, req, ["year"], detail)).IsNull();
        await Assert.That(detail.Calls).IsEqualTo(0);
        await Assert.That(await Evidence(original, ids.Item)).IsEqualTo(frozen);
    }

    [Test]
    public Task Continuation_intent_real_bad_fresh_detail_stays_pending_without_redispatch() => RefusedDetail(false);

    [Test]
    public Task Continuation_intent_real_cancelled_fresh_detail_stays_pending_without_redispatch() => RefusedDetail(true);

    private async Task RefusedDetail(bool cancel)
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
        var frozen = await Evidence(db, ids.Item);
        var request = new StandaloneProviderTextRequest(ids.Library, ids.Item, 4, 1, "tmdb");
        using var confirmation = new StandaloneProviderContinuationConfirmation(Enabled, http, db, mount, gate, () => host, clock);
        var review = await confirmation.PrepareSyntheticReviewAsync(request, [Candidate], "43", Candidate, ["year"]);
        await Assert.That(review).IsNotNull();
        var req = Guid.NewGuid();
        using var token = new CancellationTokenSource();
        var detail = new InspectingDetail(async ignored => { _ = await ActualPending(factory, db, ids.Item, review!.ConfirmationNonce, req); },
            cancel ? Candidate : Candidate with { Year = 2027 }, cancel ? token : null);
        if (cancel)
        {
            var cancelled = false;
            try { _ = await confirmation.ConfirmSyntheticIntentAsync(review!.ConfirmationNonce, request, req, ["year"], detail, token.Token); }
            catch (OperationCanceledException) { cancelled = true; }
            await Assert.That(cancelled).IsTrue();
        }
        else await Assert.That(await confirmation.ConfirmSyntheticIntentAsync(review!.ConfirmationNonce, request, req, ["year"], detail)).IsNull();
        await Assert.That(detail.Calls).IsEqualTo(1);
        _ = await ActualPending(factory, db, ids.Item, review!.ConfirmationNonce, req);
        await Assert.That(await confirmation.ConfirmSyntheticIntentAsync(review.ConfirmationNonce, request, req, ["year"], detail)).IsNull();
        await Assert.That(await confirmation.PrepareSyntheticReviewAsync(request, [Candidate], "43", Candidate, ["year"])).IsNull();
        await Assert.That(detail.Calls).IsEqualTo(1);
        await Assert.That(await Evidence(db, ids.Item)).IsEqualTo(frozen);
    }
}
