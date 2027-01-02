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
public sealed class StandaloneProviderMixedManualTests
{
    private const string Mixed = "standalone_provider_manual_v1";
    private static readonly StandaloneMixedManualRuntime Enabled = new(true, 1);
    private sealed class TextFake : IStandaloneProviderTextTransport
    {
        internal int Searches, Details;
        public Task<IReadOnlyList<StandaloneProviderTextRow>?> SearchAsync(StandaloneProviderHostStamp host,
            StandaloneProviderTextQuery query, CancellationToken ct)
        {
            Searches++;
            return Task.FromResult<IReadOnlyList<StandaloneProviderTextRow>?>([new("42", "Fake candidate", "Provider original", 2026, "Provider overview")]);
        }
        public Task<StandaloneProviderTextRow?> DetailAsync(StandaloneProviderHostStamp host, string id,
            MediaLibraryType type, string language, CancellationToken ct)
        {
            Details++;
            return Task.FromResult<StandaloneProviderTextRow?>(new("42", "Fake candidate", "Provider original", 2026, "Provider overview"));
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
        await factory.WriteFileAsync("mixed-manual/ordinary.txt", [1, 2, 3]);
        var login = await Api(admin, "auth/login", new { username = "admin", password = "admin" });
        var token = login.GetProperty("token").GetString()!;
        admin.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", token);
        var library = await Api(admin, "media/manage/library/libraries", new { name = "Synthetic mixed", path = "/test/mixed-manual",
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

    private static async Task<TextFake> ApplyFirst(OpenListDbContext db, HttpContext http, MountService mount,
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
        await Assert.That(fake.Searches).IsEqualTo(1);
        await Assert.That(fake.Details).IsEqualTo(2);
        return fake;
    }

    private static async Task<string> TextEvidence(OpenListDbContext db, long itemId, int take = int.MaxValue)
    {
        var history = await db.Set<WorkMetadataRevision>().AsNoTracking().Where(r => r.ItemId == itemId).OrderBy(r => r.Revision).Take(take).ToListAsync();
        var events = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().Where(e => e.ItemId == itemId).OrderBy(e => e.Phase).ToListAsync();
        var requests = events.Select(e => e.RequestId).ToArray();
        var receipts = await db.Set<ResourceGraphReceipt>().AsNoTracking().Where(r => requests.Contains(r.RequestId))
            .OrderBy(r => r.RequestId).ToListAsync();
        return JsonSerializer.Serialize(new { history, events, receipts });
    }
    private static async Task AssertCurrent(OpenListDbContext db, long itemId, long rev, string? overview)
    {
        var current = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == itemId);
        await Assert.That(current.Revision).IsEqualTo(rev);
        await Assert.That(current.Overview).IsEqualTo(overview);
        await Assert.That(current.Title).IsEqualTo("Human corrected");
        await Assert.That(current.OriginalTitle).IsNull();
        await Assert.That(current.Year).IsEqualTo(2025);
        await Assert.That(current.WorkOrigin).IsEqualTo(MediaWorkOrigin.Standalone);
        await Assert.That(current.DirectoryPath).IsNull();
        await Assert.That(current.PosterPath).IsNull();
        await Assert.That(current.TmdbId).IsNull();
        await Assert.That(await db.Set<WorkMetadataRevision>().CountAsync(r => r.ItemId == itemId)).IsEqualTo((int)(rev - 1));
        await Assert.That(await db.Set<StandaloneProviderTextEvent>().CountAsync(r => r.ItemId == itemId)).IsEqualTo(2);
        await Assert.That(await db.Set<MediaGraphConsumerGrant>().AnyAsync(r => r.ItemId == itemId)).IsFalse();
        await Assert.That(await db.Set<StandalonePosterObject>().AnyAsync(r => r.ItemId == itemId)).IsFalse();
        await Assert.That(await db.MediaFiles.IgnoreQueryFilters().AnyAsync(r => r.ItemId == itemId)).IsFalse();
        await Assert.That(await db.Set<MediaPlaybackUnit>().AnyAsync(r => r.ItemId == itemId)).IsFalse();
        await Assert.That(await db.Set<WorkMetadataAsset>().AnyAsync(r => r.ItemId == itemId)).IsFalse();
        await Assert.That(MediaFieldOwners.Parse(current.FieldOwnersJson)["overview"])
            .IsEqualTo(rev == 3 ? "standalone-provider:tmdb" : MediaFieldOwners.Manual);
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
    public async Task Mixed_manual_actual_override_clear_replay_and_current_authority()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory(); factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var db = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token);
        var mount = services.GetRequiredService<MountService>();
        var gate = services.GetRequiredService<BackupMaintenanceGate>();
        var clock = services.GetRequiredService<TimeProvider>();
        var fake = await ApplyFirst(db, http, mount, gate, Host(), clock, ids.Library, ids.Item);
        await AssertCurrent(db, ids.Item, 3, "Provider overview");
        var evidence = await TextEvidence(db, ids.Item, 2);
        using var plans = new StandaloneMixedManualPlanStore();
        var input = new StandaloneMixedManualInput(3, "Human corrected", null, 2025, "Human override", ["overview"]);
        Task<StandaloneMixedManualPreview?> Preview(StandaloneMixedManualInput value, StandaloneMixedManualRuntime? runtime = null,
            long? library = null, long? item = null) =>
            StandaloneWorkEndpoints.PreviewMixedManualIsolatedAsync(runtime ?? Enabled, http, db, mount, gate, plans, clock,
                library ?? ids.Library, item ?? ids.Item, value);
        Task<StandaloneMixedManualResult?> Confirm(StandaloneMixedManualPreview p, Guid request) =>
            StandaloneWorkEndpoints.ConfirmMixedManualIsolatedAsync(Enabled, http, db, mount, gate, plans, clock, ids.Library, ids.Item, new(p.PreviewId, request));

        await Assert.That(await Preview(input, new())).IsNull();
        await Assert.That(await Preview(input, library: long.MaxValue)).IsNull();
        await Assert.That(await Preview(input, item: long.MaxValue)).IsNull();
        await Assert.That(await Preview(input with { ExpectedRevision = 2 })).IsNull();
        await Assert.That(await Preview(input with { ChangedFields = ["title"] })).IsNull();
        await Assert.That(await Preview(input with { ChangedFields = ["overview", "overview"] })).IsNull();
        await Assert.That(await Preview(input with { Overview = "Provider overview" })).IsNull();
        http.Request.Headers.Authorization = "invalid-synthetic-token";
        await Assert.That(await Preview(input)).IsNull();
        http.Request.Headers.Authorization = ids.Token;
        http.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1");
        await Assert.That(await Preview(input)).IsNull();
        http.Connection.RemoteIpAddress = IPAddress.Loopback;
        var blockedPlan = await Preview(input);
        await Assert.That(blockedPlan).IsNotNull();
        await db.Set<LibraryProfile>().Where(p => p.LibraryId == ids.Library).ExecuteUpdateAsync(s => s.SetProperty(p => p.Offline, true));
        await Assert.That(await Confirm(blockedPlan!, Guid.NewGuid())).IsNull();
        await Assert.That(await Preview(input)).IsNull();
        await db.Set<LibraryProfile>().Where(p => p.LibraryId == ids.Library).ExecuteUpdateAsync(s => s.SetProperty(p => p.Offline, false));
        await db.Set<MediaWorkOwnership>().Where(o => o.ItemId == ids.Item).ExecuteUpdateAsync(s => s.SetProperty(o => o.Revision, o => o.Revision + 1));
        await Assert.That(await Preview(input)).IsNull();
        await db.Set<MediaWorkOwnership>().Where(o => o.ItemId == ids.Item).ExecuteUpdateAsync(s => s.SetProperty(o => o.Revision, o => o.Revision - 1));
        await db.Set<PrimaryMetadataPolicy>().Where(p => p.LibraryId == ids.Library).ExecuteUpdateAsync(s => s.SetProperty(p => p.Revision, 2));
        await Assert.That(await Preview(input)).IsNull();
        await db.Set<PrimaryMetadataPolicy>().Where(p => p.LibraryId == ids.Library).ExecuteUpdateAsync(s => s.SetProperty(p => p.Revision, 1));

        var expiringClock = new MovingClock(clock.GetUtcNow());
        var expiring = await StandaloneWorkEndpoints.PreviewMixedManualIsolatedAsync(Enabled, http, db, mount, gate, plans,
            expiringClock, ids.Library, ids.Item, input);
        await Assert.That(expiring).IsNotNull();
        expiringClock.Advance(TimeSpan.FromMinutes(5));
        await Assert.That(await StandaloneWorkEndpoints.ConfirmMixedManualIsolatedAsync(Enabled, http, db, mount, gate,
            plans, expiringClock, ids.Library, ids.Item, new(expiring!.PreviewId, Guid.NewGuid()))).IsNull();
        await AssertCurrent(db, ids.Item, 3, "Provider overview");

        var p = await Preview(input);
        var parallelPlan = await Preview(input);
        await Assert.That(p).IsNotNull();
        await Assert.That(parallelPlan).IsNotNull();
        var req = Guid.NewGuid();
        // An existing text operation ID is not a valid new manual request.
        var text = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().SingleAsync(e => e.ItemId == ids.Item && e.Phase == 2);
        await Assert.That(await Confirm(parallelPlan!, text.OperationId)).IsNull();
        var first = await Confirm(p!, req);
        await Assert.That(first).IsNotNull();
        await Assert.That(first!.Replayed).IsFalse();
        await AssertCurrent(db, ids.Item, 4, "Human override");
        await Assert.That(await TextEvidence(db, ids.Item, 2)).IsEqualTo(evidence);
        var repeated = await Confirm(p!, req);
        await Assert.That(repeated).IsNotNull();
        await Assert.That(repeated!.Replayed).IsTrue();
        await Assert.That(await Confirm(p!, Guid.NewGuid())).IsNull();
        var clear = await Preview(input with { ExpectedRevision = 4, Overview = null });
        await Assert.That(clear).IsNotNull();
        await Assert.That(await Confirm(clear!, Guid.NewGuid())).IsNotNull();
        await AssertCurrent(db, ids.Item, 5, null);
        await Assert.That(await Confirm(p!, req)).IsNull();
        await Assert.That(await TextEvidence(db, ids.Item, 2)).IsEqualTo(evidence);
        await Assert.That(fake.Searches).IsEqualTo(1); await Assert.That(fake.Details).IsEqualTo(2);
        var rows = await db.Set<WorkMetadataRevision>().AsNoTracking().Where(r => r.ItemId == ids.Item && r.Provider == Mixed).ToListAsync();
        await Assert.That(rows.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Mixed_manual_actual_refuses_pending_poster_append_only()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory(); factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var db = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token);
        var mount = services.GetRequiredService<MountService>();
        var gate = services.GetRequiredService<BackupMaintenanceGate>();
        var clock = services.GetRequiredService<TimeProvider>();
        await ApplyFirst(db, http, mount, gate, Host(), clock, ids.Library, ids.Item);
        await AssertCurrent(db, ids.Item, 3, "Provider overview");
        using var plans = new StandaloneMixedManualPlanStore();
        var input = new StandaloneMixedManualInput(3, "Human corrected", null, 2025, "Human override", ["overview"]);
        await Assert.That(await StandaloneWorkEndpoints.PreviewMixedManualIsolatedAsync(Enabled, http, db, mount, gate, plans,
            clock, ids.Library, ids.Item, input)).IsNotNull();
        // QA-only shape-valid pending poster evidence from the real text pair.
        // No approval/asset is created; this tests refusal based on any row.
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
        await Assert.That(await StandaloneWorkEndpoints.PreviewMixedManualIsolatedAsync(Enabled, http, db, mount, gate, plans,
            clock, ids.Library, ids.Item, input)).IsNull();
        await Assert.That(await db.Set<StandalonePosterEvent>().AsNoTracking().CountAsync(e => e.ItemId == ids.Item)).IsEqualTo(1);
        await AssertCurrent(db, ids.Item, 3, "Provider overview");
    }

    private sealed class FailMixedSave : SaveChangesInterceptor
    {
        private bool armed;
        internal bool ObservedThreeSqlWrites;
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            armed = data.Context!.ChangeTracker.Entries<WorkMetadataRevision>().Any(e =>
                e.State == EntityState.Added && e.Entity.Provider == Mixed);
            return base.SavingChangesAsync(data, result, cancellationToken);
        }
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data, int result,
            CancellationToken cancellationToken = default)
        {
            if (armed)
            {
                ObservedThreeSqlWrites = result >= 3 && data.Context!.Database.CurrentTransaction != null;
                throw new InvalidOperationException("Synthetic three writes completed; deliberately fail before commit.");
            }
            return base.SavedChangesAsync(data, result, cancellationToken);
        }
    }

    [Test]
    public async Task Mixed_manual_real_three_sql_writes_rollback_and_no_reapplication()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory(); factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var original = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token); var mount = services.GetRequiredService<MountService>();
        var gate = services.GetRequiredService<BackupMaintenanceGate>(); var clock = services.GetRequiredService<TimeProvider>();
        await ApplyFirst(original, http, mount, gate, Host(), clock, ids.Library, ids.Item);
        var evidence = await TextEvidence(original, ids.Item);
        var fault = new FailMixedSave();
        await using var db = await database.CreateSiblingWithInterceptorAsync(original, fault, gate);
        using var plans = new StandaloneMixedManualPlanStore();
        var preview = await StandaloneWorkEndpoints.PreviewMixedManualIsolatedAsync(Enabled, http, db, mount, gate, plans,
            clock, ids.Library, ids.Item, new(3, "Human corrected", null, 2025, "Human no commit", ["overview"]));
        await Assert.That(preview).IsNotNull();
        var request = new StandaloneWorkConfirm(preview!.PreviewId, Guid.NewGuid());
        await Assert.That(await StandaloneWorkEndpoints.ConfirmMixedManualIsolatedAsync(Enabled, http, db, mount, gate,
            plans, clock, ids.Library, ids.Item, request)).IsNull();
        await Assert.That(fault.ObservedThreeSqlWrites).IsTrue();
        await AssertCurrent(original, ids.Item, 3, "Provider overview");
        await Assert.That(await TextEvidence(original, ids.Item)).IsEqualTo(evidence);
        await Assert.That(await original.Set<ResourceGraphReceipt>().AnyAsync(r => r.RequestId == request.RequestId)).IsFalse();
        // Even using the healthy original context cannot retry the consumed plan.
        await Assert.That(await StandaloneWorkEndpoints.ConfirmMixedManualIsolatedAsync(Enabled, http, original, mount, gate,
            plans, clock, ids.Library, ids.Item, request)).IsNull();
        await AssertCurrent(original, ids.Item, 3, "Provider overview");
    }

    private static async Task<byte[]> Archive(FullBackupService backup)
    {
        using var stream = new MemoryStream(); await backup.ExportAsync(stream, null); return stream.ToArray();
    }

    [Test]
    public async Task Mixed_manual_actual_restore_exact_history_old_archive_and_bad_receipt_rollback_epoch()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory(); factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var db = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token); var mount = services.GetRequiredService<MountService>();
        var gate = services.GetRequiredService<BackupMaintenanceGate>(); var clock = services.GetRequiredService<TimeProvider>();
        await ApplyFirst(db, http, mount, gate, Host(), clock, ids.Library, ids.Item);
        var backup = new FullBackupService(db, services.GetRequiredService<OpenList.Core.Configuration.DatabaseConfig>(), gate, clock);
        var old = await Archive(backup);
        using var plans = new StandaloneMixedManualPlanStore();
        var applied = await StandaloneWorkEndpoints.PreviewMixedManualIsolatedAsync(Enabled, http, db, mount, gate, plans,
            clock, ids.Library, ids.Item, new(3, "Human corrected", null, 2025, "Human persisted", ["overview"]));
        await Assert.That(applied).IsNotNull();
        var req = new StandaloneWorkConfirm(applied!.PreviewId, Guid.NewGuid());
        await Assert.That(await StandaloneWorkEndpoints.ConfirmMixedManualIsolatedAsync(Enabled, http, db, mount, gate,
            plans, clock, ids.Library, ids.Item, req)).IsNotNull();
        var pending = await StandaloneWorkEndpoints.PreviewMixedManualIsolatedAsync(Enabled, http, db, mount, gate, plans,
            clock, ids.Library, ids.Item, new(4, "Human corrected", null, 2025, null, ["overview"]));
        await Assert.That(pending).IsNotNull();
        var evidence = await TextEvidence(db, ids.Item);
        var receipt = await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleAsync(r => r.RequestId == req.RequestId);
        var good = await Archive(backup);
        var generation = gate.RestoreGeneration;
        using (var input = new MemoryStream(good, false))
            await Assert.That((await backup.RestoreAsync(input, null, null)).RestoredRows).IsGreaterThan(0);
        await Assert.That(gate.RestoreGeneration).IsNotEqualTo(generation);
        await Assert.That(await StandaloneWorkEndpoints.ConfirmMixedManualIsolatedAsync(Enabled, http, db, mount, gate,
            plans, clock, ids.Library, ids.Item, req)).IsNull();
        await Assert.That(await StandaloneWorkEndpoints.ConfirmMixedManualIsolatedAsync(Enabled, http, db, mount, gate,
            plans, clock, ids.Library, ids.Item, new(pending!.PreviewId, Guid.NewGuid()))).IsNull();

        async Task Reject(byte[] archive)
        {
            var inserted = false;
            backup.BeforeRowInsertAsync = (_, _) => { inserted = true; return Task.CompletedTask; };
            try
            {
                using var input = new MemoryStream(archive, false);
                var error = await Assert.ThrowsAsync<BackupException>(() => backup.RestoreAsync(input, null, null));
                await Assert.That(error).IsNotNull();
                await Assert.That(error!.StatusCode).IsEqualTo(409);
                await Assert.That(inserted).IsTrue();
            }
            finally { backup.BeforeRowInsertAsync = null; }
            await AssertCurrent(db, ids.Item, 4, "Human persisted");
            await Assert.That(await TextEvidence(db, ids.Item)).IsEqualTo(evidence);
            var actual = await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleAsync(r => r.RequestId == req.RequestId);
            await Assert.That(JsonSerializer.Serialize(actual)).IsEqualTo(JsonSerializer.Serialize(receipt));
        }
        await Reject(old);
        byte[] bad;
        await db.Set<ResourceGraphReceipt>().Where(r => r.RequestId == req.RequestId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Fingerprint, new string('C', 64)));
        try { bad = await Archive(backup); }
        finally { await db.Set<ResourceGraphReceipt>().Where(r => r.RequestId == req.RequestId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Fingerprint, receipt.Fingerprint)); db.ChangeTracker.Clear(); }
        await Reject(bad);
        await AssertCurrent(db, ids.Item, 4, "Human persisted");
        await Assert.That(await TextEvidence(db, ids.Item)).IsEqualTo(evidence);
    }
}
