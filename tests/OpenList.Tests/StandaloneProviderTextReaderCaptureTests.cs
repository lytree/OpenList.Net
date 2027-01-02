using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Models;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Endpoints;

namespace OpenList.Tests;

public sealed partial class StandaloneProviderContinuationAtomicApplyTests
{
    private static readonly StandaloneProviderTextReaderRuntime TextReaderEnabled = new(true, 1);
    private static DefaultHttpContext ReaderHttp(IServiceProvider services, HttpClient client, string token, long id)
    {
        var http = new DefaultHttpContext { RequestServices = services };
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        http.Request.Scheme = "http"; http.Request.Host = new HostString(client.BaseAddress!.Authority);
        http.Request.Headers.Authorization = token;
        http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id.ToString())], "Synthetic fixture"));
        return http;
    }
    private static async Task<(long Id, string Token)> ReaderLogin(TestWebAppFactory factory, HttpClient client, OpenListDbContext db, string name)
    {
        await factory.SeedUserAsync(name, "synthetic-reader-password");
        var login = await Api(client, "auth/login", new { username = name, password = "synthetic-reader-password" });
        var token = login.GetProperty("token").GetString()!;
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", token);
        var id = await db.Users.AsNoTracking().Where(u => u.Username == name).Select(u => u.Id).SingleAsync();
        return (id, token);
    }
    private static async Task<Guid> LibraryReaderGrant(HttpClient admin, long reader, long library, bool allowed = true, long? expected = null)
    {
        var request = Guid.NewGuid();
        await Api(admin, "media/manage/resource-graph/reader-grants", new { requestId = request, userId = reader,
            libraryId = library, itemId = 0L, unitId = Guid.Empty, fileId = 0L, allowed, expectedRevision = expected });
        return request;
    }
    private static DateTimeOffset ReaderTime(TimeProvider clock)
    {
        var at = clock.GetUtcNow().ToUniversalTime();
        return at.AddTicks(-(at.UtcTicks % 10));
    }
    // Independent synthetic row fixture only; not a grant writer or API.
    // Actual read context has already been captured from real reader JWT,
    // current library ACL and canonical historical item in this isolated host.
    private static async Task<StandaloneProviderTextReaderGrantEvent> SeedReaderEvidence(OpenListDbContext db,
        StandaloneProviderTextReaderScope scope, TimeProvider clock, Guid? request = null, Guid? staleEpoch = null)
    {
        var epoch = await db.Set<StandaloneProviderTextReaderEpoch>().AsNoTracking().SingleOrDefaultAsync();
        if (epoch == null)
        {
            epoch = new() { Epoch = Guid.NewGuid(), UpdatedAt = ReaderTime(clock) };
            db.Add(epoch); await db.SaveChangesAsync();
        }
        var row = new StandaloneProviderTextReaderGrantEvent { ReaderId = scope.ReaderId, LibraryId = scope.LibraryId,
            ItemId = scope.ItemId, Sequence = 1, RequestId = request ?? Guid.NewGuid(), Action = "allow", ActorId = 1,
            Epoch = staleEpoch ?? epoch.Epoch, EpochRevision = epoch.Revision, RecordedAt = ReaderTime(clock),
            ScopeJson = JsonSerializer.Serialize(scope), ScopeDigest = StandaloneProviderTextReaderEvidenceRules.ScopeFingerprint(scope) };
        row.EventDigest = StandaloneProviderTextReaderEvidenceRules.EventFingerprint(row);
        await Assert.That(StandaloneProviderTextReaderEvidenceRules.Valid(row)).IsTrue();
        db.Add(row); await db.SaveChangesAsync(); db.ChangeTracker.Clear(); return row;
    }

    [Test]
    public async Task Provider_reader_real_first_history_requires_actual_both_grants_and_exact_poster_anchor()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory(); factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); using var reader = factory.CreateClient(); using var other = factory.CreateClient();
        await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin); await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var db = services.GetRequiredService<OpenListDbContext>();
        var mount = services.GetRequiredService<MountService>(); var gate = services.GetRequiredService<BackupMaintenanceGate>();
        var clock = services.GetRequiredService<TimeProvider>(); var host = Host(); var adminHttp = Context(services, admin, ids.Token);
        var first = await ApplyFirst(db, adminHttp, mount, gate, host, clock, ids.Library, ids.Item);
        var who = await ReaderLogin(factory, reader, db, "provider-reader-first");
        var somebody = await ReaderLogin(factory, other, db, "provider-reader-other");
        var http = ReaderHttp(services, reader, who.Token, who.Id);
        var otherHttp = ReaderHttp(services, other, somebody.Token, somebody.Id);
        StandaloneProviderTextReaderCapture Capture(HttpContext actor, StandaloneProviderTextReaderRuntime? runtime = null) =>
            new(runtime ?? TextReaderEnabled, actor, db, mount, gate);
        var access = Capture(http);
        await Assert.That(await Capture(http, new()).ReadIsolatedAsync(ids.Library, ids.Item)).IsNull();
        await Assert.That(await Capture(adminHttp).ReadIsolatedAsync(ids.Library, ids.Item)).IsNull();
        await Assert.That(await access.CaptureReviewScopeIsolatedAsync(ids.Library, ids.Item)).IsNull();
        await Assert.That(await access.ReadIsolatedAsync(ids.Library, ids.Item)).IsNull();
        var receipt = await LibraryReaderGrant(admin, who.Id, ids.Library);
        var otherReceipt = await LibraryReaderGrant(admin, somebody.Id, ids.Library);
        await Assert.That(await access.ReadIsolatedAsync(ids.Library, ids.Item)).IsNull();
        // Existing old item grant is not new evidence and cannot grant provider text.
        db.Add(new MediaGraphConsumerGrant { UserId = who.Id, LibraryId = ids.Library, ItemId = ids.Item,
            UnitId = Guid.Empty, FileId = 0, Allowed = true, Revision = 1, ChangedBy = 1, ChangedAt = ReaderTime(clock) });
        await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        await Assert.That(await access.ReadIsolatedAsync(ids.Library, ids.Item)).IsNull();
        var review = await access.CaptureReviewScopeIsolatedAsync(ids.Library, ids.Item);
        await Assert.That(review).IsNotNull();
        var recorded = await SeedReaderEvidence(db, review!, clock);
        var actual = await access.ReadIsolatedAsync(ids.Library, ids.Item);
        await Assert.That(actual).IsNotNull();
        await Assert.That(actual!.Work.Overview).IsEqualTo("First overview");
        await Assert.That(actual.Work.FileCount == 0 && !actual.Work.SourceGrant).IsTrue();
        await Assert.That(actual.Proof.GrantRequestId).IsEqualTo(recorded.RequestId);
        await Assert.That(actual.Proof.History.Shape).IsEqualTo("first");
        var poster = new StandalonePosterAuthorityCapture(new(true, 1), adminHttp, db, mount, gate, () => host);
        var anchor = await poster.CaptureAsync(new(ids.Library, ids.Item, 3, 1, "tmdb", "poster"));
        await Assert.That(anchor).IsNotNull();
        await Assert.That(actual.Proof.History.FirstPosterAnchor).IsNotNull();
        await Assert.That(actual.Proof.History.FirstPosterAnchor!.ChainDigest).IsEqualTo(anchor!.ChainDigest);
        await Assert.That(actual.Proof.History.TextHistoryDigest).IsNotEqualTo(anchor.ChainDigest);
        await Assert.That(actual.Proof.History.FirstPosterAnchor.OperationId).IsEqualTo(anchor.TextOperationId);
        await Assert.That(JsonSerializer.Serialize(actual).Contains("Proof") || JsonSerializer.Serialize(actual).Contains("TokenDigest") ||
            JsonSerializer.Serialize(actual).Contains("/test/")).IsFalse();
        await Assert.That(await Capture(otherHttp).ReadIsolatedAsync(ids.Library, ids.Item)).IsNull();
        await Assert.That(await access.ReadIsolatedAsync(ids.Library + 100, ids.Item)).IsNull();
        await Assert.That(await access.ReadIsolatedAsync(ids.Library, ids.Item + 100)).IsNull();
        using (var old = await reader.GetAsync("/api/media/standalone-metadata/libraries/" + ids.Library + "/works/" + ids.Item))
        {
            var result = await old.Content.ReadFromJsonAsync<JsonElement>();
            await Assert.That(result.GetProperty("code").GetInt32()).IsEqualTo(404);
        }
        // An exact request collision with unrelated real graph receipt cannot
        // become a new authorization, even with otherwise correct scope.
        var otherAccess = Capture(otherHttp);
        var otherReview = await otherAccess.CaptureReviewScopeIsolatedAsync(ids.Library, ids.Item);
        await Assert.That(otherReview).IsNotNull();
        await SeedReaderEvidence(db, otherReview!, clock, otherReceipt);
        await Assert.That(await otherAccess.ReadIsolatedAsync(ids.Library, ids.Item)).IsNull();
        await LibraryReaderGrant(admin, who.Id, ids.Library, false, 1);
        await Assert.That(await access.ReadIsolatedAsync(ids.Library, ids.Item)).IsNull();
        await LibraryReaderGrant(admin, who.Id, ids.Library, true, 2);
        await Assert.That(await access.ReadIsolatedAsync(ids.Library, ids.Item)).IsNull();
        await Assert.That(first.Searches == 1 && first.Details == 2 && receipt != Guid.Empty).IsTrue();
    }

    [Test]
    public Task Provider_reader_real_mixed_manual_exact_history_and_no_old_poster() =>
        ProviderReaderMixedCompletedOrPending("manual");

    [Test]
    public Task Provider_reader_real_mixed_second_exact_history_and_no_old_poster() =>
        ProviderReaderMixedCompletedOrPending("second");

    [Test]
    public Task Provider_reader_real_mixed_pending_exact_history_is_denied() =>
        ProviderReaderMixedCompletedOrPending("pending");

    private async Task ProviderReaderMixedCompletedOrPending(string shape)
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory(); factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); using var reader = factory.CreateClient();
        await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin); await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var db = services.GetRequiredService<OpenListDbContext>();
        var mount = services.GetRequiredService<MountService>(); var gate = services.GetRequiredService<BackupMaintenanceGate>();
        var clock = services.GetRequiredService<TimeProvider>(); var host = Host(); var adminHttp = Context(services, admin, ids.Token);
        await ApplyFirst(db, adminHttp, mount, gate, host, clock, ids.Library, ids.Item);
        await Manual(db, adminHttp, mount, gate, clock, ids.Library, ids.Item,
            new(3, "Human corrected", null, null, "Human override", ["overview"]));
        if (shape is "second" or "pending")
        {
            var request = new StandaloneProviderTextRequest(ids.Library, ids.Item, 4, 1, "tmdb");
            using var confirmation = new StandaloneProviderContinuationConfirmation(ConfirmEnabled, adminHttp, db, mount, gate, () => host, clock);
            var fake = new SecondDetail(); var proof = await Issue(confirmation, request, ["year"], fake);
            if (shape == "second")
            {
                var writer = new StandaloneProviderContinuationAtomicApply(ApplyEnabled, ConfirmEnabled, adminHttp, db, mount, gate, () => host, clock);
                await Assert.That(await writer.ApplyAsync(proof)).IsNotNull();
            }
        }
        var who = await ReaderLogin(factory, reader, db, "provider-reader-mixed");
        await LibraryReaderGrant(admin, who.Id, ids.Library);
        var http = ReaderHttp(services, reader, who.Token, who.Id);
        var access = new StandaloneProviderTextReaderCapture(TextReaderEnabled, http, db, mount, gate);
        var review = await access.CaptureReviewScopeIsolatedAsync(ids.Library, ids.Item);
        if (shape == "pending")
        {
            await Assert.That(review).IsNull();
            await Assert.That(await access.ReadIsolatedAsync(ids.Library, ids.Item)).IsNull();
            await Assert.That(await db.Set<StandaloneProviderTextReaderGrantEvent>().CountAsync()).IsEqualTo(0);
            return;
        }
        await Assert.That(review).IsNotNull();
        await SeedReaderEvidence(db, review!, clock);
        var actual = await access.ReadIsolatedAsync(ids.Library, ids.Item);
        await Assert.That(actual).IsNotNull();
        await Assert.That(actual!.Work.Overview).IsEqualTo("Human override");
        await Assert.That(actual.Work.Revision).IsEqualTo(shape == "manual" ? 4L : 5L);
        await Assert.That(actual.Proof.History.Shape).IsEqualTo(shape == "manual" ? "mixed_manual" : "second");
        await Assert.That(actual.Proof.History.FirstPosterAnchor).IsNull();
        await Assert.That(actual.Work.FileCount == 0 && !actual.Work.SourceGrant).IsTrue();
        await Assert.That(actual.Proof.History.LastProviderResultItemRevision).IsEqualTo(shape == "manual" ? 3L : 5L);
        var currentItem = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == ids.Item);
        var history = await db.Set<WorkMetadataRevision>().AsNoTracking().Where(r => r.ItemId == ids.Item).ToListAsync();
        var ledger = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().Where(e => e.ItemId == ids.Item).ToListAsync();
        var receipts = await Receipts(db, ids.Item);
        var currentOwner = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleAsync(x => x.ItemId == ids.Item);
        var currentMember = await db.Set<MediaLibraryItemLink>().AsNoTracking().SingleAsync(x => x.ItemId == ids.Item);
        var pure = StandaloneProviderReaderHistoryValidation.Verify(currentItem, 1, history, receipts, ledger, currentOwner, currentMember, 1);
        await Assert.That(pure).IsEqualTo(actual.Proof.History);
        // A theoretical third pair is deliberately unsupported, even before
        // full history verification. No additional actual event is written.
        var third = ledger.Concat(ledger.Take(2)).ToArray();
        if (shape == "manual") third = third.Concat(ledger.Take(2)).ToArray();
        await Assert.That(StandaloneProviderReaderHistoryValidation.Verify(currentItem, 1, history, receipts, third,
            currentOwner, currentMember, 1)).IsNull();
        // Runtime epoch is process-local audit evidence, not the persistent
        // stable authority. This pure assertion is NOT a real restart test.
        var freshRuntime = review! with { RootRuntimeDigest = new string('C', 64) };
        await Assert.That(StandaloneProviderReaderHistoryValidation.SamePersistentScope(review!, freshRuntime)).IsTrue();
        await Assert.That(StandaloneProviderReaderHistoryValidation.SamePersistentScope(review!, freshRuntime with
            { RootConfigurationDigest = new string('D', 64) })).IsFalse();
        var p = await db.Set<PrimaryMetadataPolicy>().AsNoTracking().SingleAsync(x => x.LibraryId == ids.Library);
        await db.Set<PrimaryMetadataPolicy>().Where(x => x.LibraryId == ids.Library).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revision, p.Revision + 1));
        await Assert.That(await access.ReadIsolatedAsync(ids.Library, ids.Item)).IsNull();
        await db.Set<PrimaryMetadataPolicy>().Where(x => x.LibraryId == ids.Library).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revision, p.Revision));
        var profile = await db.Set<LibraryProfile>().AsNoTracking().SingleAsync(x => x.LibraryId == ids.Library);
        await db.Set<LibraryProfile>().Where(x => x.LibraryId == ids.Library).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revision, profile.Revision + 1));
        await Assert.That(await access.ReadIsolatedAsync(ids.Library, ids.Item)).IsNull();
        await db.Set<LibraryProfile>().Where(x => x.LibraryId == ids.Library).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revision, profile.Revision));
        var owner = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleAsync(x => x.ItemId == ids.Item);
        await db.Set<MediaWorkOwnership>().Where(x => x.ItemId == ids.Item).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revision, owner.Revision + 1));
        await Assert.That(await access.ReadIsolatedAsync(ids.Library, ids.Item)).IsNull();
        await db.Set<MediaWorkOwnership>().Where(x => x.ItemId == ids.Item).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revision, owner.Revision));
        var member = await db.Set<MediaLibraryItemLink>().AsNoTracking().SingleAsync(x => x.ItemId == ids.Item);
        await db.Set<MediaLibraryItemLink>().Where(x => x.ItemId == ids.Item).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revision, member.Revision + 1));
        await Assert.That(await access.ReadIsolatedAsync(ids.Library, ids.Item)).IsNull();
        await db.Set<MediaLibraryItemLink>().Where(x => x.ItemId == ids.Item).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revision, member.Revision));
        var library = await db.MediaLibraries.AsNoTracking().SingleAsync(x => x.Id == ids.Library);
        await db.MediaLibraries.Where(x => x.Id == ids.Library).ExecuteUpdateAsync(s => s.SetProperty(x => x.RootVersion, library.RootVersion + 1));
        await Assert.That(await access.ReadIsolatedAsync(ids.Library, ids.Item)).IsNull();
        await db.MediaLibraries.Where(x => x.Id == ids.Library).ExecuteUpdateAsync(s => s.SetProperty(x => x.RootVersion, library.RootVersion));
        await Assert.That(await access.ReadIsolatedAsync(ids.Library, ids.Item)).IsNotNull();
        await db.Users.Where(x => x.Id == who.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Disabled, true));
        await Assert.That(await access.ReadIsolatedAsync(ids.Library, ids.Item)).IsNull();
    }

    [Test]
    public async Task Provider_reader_real_stale_durable_epoch_and_forged_actor_do_not_authorize()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory(); factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); using var reader = factory.CreateClient();
        await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin); await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var db = services.GetRequiredService<OpenListDbContext>();
        var mount = services.GetRequiredService<MountService>(); var gate = services.GetRequiredService<BackupMaintenanceGate>();
        var clock = services.GetRequiredService<TimeProvider>(); var host = Host(); var adminHttp = Context(services, admin, ids.Token);
        await ApplyFirst(db, adminHttp, mount, gate, host, clock, ids.Library, ids.Item);
        var who = await ReaderLogin(factory, reader, db, "provider-reader-stale");
        await LibraryReaderGrant(admin, who.Id, ids.Library);
        var http = ReaderHttp(services, reader, who.Token, who.Id);
        var capture = new StandaloneProviderTextReaderCapture(TextReaderEnabled, http, db, mount, gate);
        var actual = await capture.CaptureReviewScopeIsolatedAsync(ids.Library, ids.Item);
        await Assert.That(actual).IsNotNull();
        // No actual restore or epoch rotation is being claimed here. Seed a
        // historical/non-current epoch row only in isolated test evidence.
        await SeedReaderEvidence(db, actual!, clock, staleEpoch: Guid.NewGuid());
        await Assert.That(await capture.ReadIsolatedAsync(ids.Library, ids.Item)).IsNull();
        var forged = ReaderHttp(services, reader, who.Token, 1);
        var wrong = new StandaloneProviderTextReaderCapture(TextReaderEnabled, forged, db, mount, gate);
        await Assert.That(await wrong.CaptureReviewScopeIsolatedAsync(ids.Library, ids.Item)).IsNull();
        await Assert.That(await wrong.ReadIsolatedAsync(ids.Library, ids.Item)).IsNull();
    }
}
