using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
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
public sealed partial class StandaloneProviderContinuationAtomicApplyTests
{
    private static readonly StandaloneContinuationConfirmationRuntime ConfirmEnabled = new(true, 1);
    private static readonly StandaloneContinuationApplyRuntime ApplyEnabled = new(true, 1);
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

    private sealed class MovingClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset current = now;
        private long stamp;
        public override DateTimeOffset GetUtcNow() => current;
        public override long GetTimestamp() => stamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        internal void Advance(TimeSpan distance) { current += distance; stamp += distance.Ticks; }
    }

    private sealed class SecondDetail : IStandaloneContinuationSyntheticDetail
    {
        internal int Calls;
        public Task<StandaloneProviderTextRow?> FreshAsync(StandaloneProviderHostStamp host, string externalId,
            MediaLibraryType type, string language, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult<StandaloneProviderTextRow?>(Candidate);
        }
    }

    private static async Task<StandaloneProviderContinuationConfirmation.PreparedContinuation> Issue(
        StandaloneProviderContinuationConfirmation confirmation, StandaloneProviderTextRequest request,
        IReadOnlyList<string> selected, SecondDetail fake)
    {
        var review = await confirmation.PrepareSyntheticReviewAsync(request, [Candidate], "43", Candidate, selected);
        await Assert.That(review).IsNotNull();
        var proof = await confirmation.ConfirmSyntheticIntentAsync(review!.ConfirmationNonce, request, Guid.NewGuid(), selected, fake);
        await Assert.That(proof).IsNotNull();
        await Assert.That(fake.Calls).IsEqualTo(1);
        return proof!;
    }

    private static async Task<List<ResourceGraphReceipt>> Receipts(OpenListDbContext db, long itemId)
    {
        var rows = await db.Set<ResourceGraphReceipt>().AsNoTracking().OrderBy(r => r.RequestId).ToListAsync();
        var own = new List<ResourceGraphReceipt>();
        foreach (var r in rows)
        {
            using var json = JsonDocument.Parse(r.ResultJson);
            if (json.RootElement.TryGetProperty("Binding", out var binding) &&
                binding.TryGetProperty("Action", out var kind) && kind.GetString() is { } action &&
                (action == "standalone_metadata_create" || action == "standalone_manual_metadata_v1" ||
                 action.StartsWith("standalone_provider", StringComparison.Ordinal)) &&
                json.RootElement.TryGetProperty("Result", out var result) &&
                result.TryGetProperty("ItemId", out var id) && id.GetInt64() == itemId) own.Add(r);
        }
        return own;
    }
    private static async Task<string> FrozenPrefix(OpenListDbContext db, long itemId, long originalHistoryRevision, Guid newRequestId)
    {
        var history = await db.Set<WorkMetadataRevision>().AsNoTracking().Where(r => r.ItemId == itemId && r.Revision <= originalHistoryRevision)
            .OrderBy(r => r.Revision).ToListAsync();
        var events = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().Where(e => e.ItemId == itemId && e.RequestId != newRequestId)
            .OrderBy(e => e.OperationId).ThenBy(e => e.Phase).ToListAsync();
        var receipts = (await Receipts(db, itemId)).Where(r => r.RequestId != newRequestId).ToList();
        return JsonSerializer.Serialize(new { history, events, receipts });
    }
    private static async Task AssertNoRelations(OpenListDbContext db, long itemId)
    {
        await Assert.That(await db.Set<MediaGraphConsumerGrant>().AnyAsync(r => r.ItemId == itemId)).IsFalse();
        await Assert.That(await db.Set<StandalonePosterEvent>().AnyAsync(r => r.ItemId == itemId)).IsFalse();
        await Assert.That(await db.Set<StandalonePosterObject>().AnyAsync(r => r.ItemId == itemId)).IsFalse();
        await Assert.That(await db.Set<WorkMetadataAsset>().AnyAsync(r => r.ItemId == itemId)).IsFalse();
        await Assert.That(await db.MediaFiles.IgnoreQueryFilters().AnyAsync(r => r.ItemId == itemId)).IsFalse();
        await Assert.That(await db.Set<MediaPlaybackUnit>().AnyAsync(r => r.ItemId == itemId)).IsFalse();
        await Assert.That(await db.Set<MediaFileResourceLink>().AnyAsync(r => r.ItemId == itemId)).IsFalse();
        await Assert.That(await db.Set<MediaLibrarySourceLink>().AnyAsync(r => r.ItemId == itemId)).IsFalse();
    }
    private static async Task AssertPending(OpenListDbContext db, StandaloneProviderContinuationConfirmation.PreparedContinuation proof, string frozen)
    {
        var binding = proof.Binding;
        var current = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == binding.Request.ItemId);
        await Assert.That(current.Revision).IsEqualTo(binding.Request.ItemRevision);
        await Assert.That(current.Title).IsEqualTo(binding.Authority.Current.Work.Title);
        await Assert.That(current.OriginalTitle).IsEqualTo(binding.Authority.Current.Work.OriginalTitle);
        await Assert.That(current.Year).IsEqualTo(binding.Authority.Current.Work.Year);
        await Assert.That(current.Overview).IsEqualTo(binding.Authority.Current.Work.Overview);
        await Assert.That(current.FieldOwnersJson).IsEqualTo(binding.Authority.Current.OwnersJson);
        var events = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().Where(e => e.ItemId == current.Id).ToListAsync();
        await Assert.That(events.Count).IsEqualTo(3);
        var pending = events.Single(e => e.OperationId == binding.OperationId);
        await Assert.That(StandaloneWorkEndpoints.ContinuationPendingStamp(pending)).IsEqualTo(proof.Pending);
        await Assert.That(pending.Phase).IsEqualTo(1);
        await Assert.That(await db.Set<ResourceGraphReceipt>().AnyAsync(r => r.RequestId == binding.RequestId)).IsFalse();
        await Assert.That(await db.Set<WorkMetadataRevision>().CountAsync(r => r.ItemId == current.Id)).IsEqualTo((int)binding.Authority.Current.HistoryRevision);
        await Assert.That(await FrozenPrefix(db, current.Id, binding.Authority.Current.HistoryRevision, binding.RequestId)).IsEqualTo(frozen);
        await AssertNoRelations(db, current.Id);
    }
    private static async Task AssertApplied(OpenListDbContext db, StandaloneProviderContinuationConfirmation.PreparedContinuation proof, string frozen)
    {
        var binding = proof.Binding;
        var current = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == binding.Request.ItemId);
        await Assert.That(current.Revision).IsEqualTo(binding.Request.ItemRevision + 1);
        await Assert.That(current.Title).IsEqualTo(binding.Authority.Current.Work.Title);
        await Assert.That(current.OriginalTitle).IsEqualTo(binding.Selection.Proposed.OriginalTitle);
        await Assert.That(current.Year).IsEqualTo(binding.Selection.Proposed.Year);
        await Assert.That(current.Overview).IsEqualTo(binding.Selection.Proposed.Overview);
        var owners = MediaFieldOwners.Parse(current.FieldOwnersJson);
        foreach (var field in binding.Selection.ChangedFields)
            await Assert.That(owners[field]).IsEqualTo("standalone-provider:tmdb");
        foreach (var field in MediaFieldOwners.Parse(binding.Authority.Current.OwnersJson))
            await Assert.That(owners[field.Key]).IsEqualTo(field.Value);
        var events = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().Where(e => e.ItemId == current.Id).ToListAsync();
        await Assert.That(events.Count).IsEqualTo(4);
        var pending = events.Single(e => e.OperationId == binding.OperationId && e.Phase == 1);
        var terminal = events.Single(e => e.OperationId == binding.OperationId && e.Phase == 2);
        await Assert.That(StandaloneWorkEndpoints.ContinuationPendingStamp(pending)).IsEqualTo(proof.Pending);
        await Assert.That(StandaloneProviderTextEventRules.MatchingTerminal(pending, terminal)).IsTrue();
        await Assert.That(terminal.Status).IsEqualTo("applied");
        var history = await db.Set<WorkMetadataRevision>().AsNoTracking().Where(r => r.ItemId == current.Id).OrderBy(r => r.Revision).ToListAsync();
        await Assert.That(history.Count).IsEqualTo((int)(binding.Authority.Current.HistoryRevision + 1));
        await Assert.That(history.Count(r => r.Provider == "standalone_provider_text_v1")).IsEqualTo(2);
        using var snapshot = JsonDocument.Parse(history[^1].MetadataJson);
        await Assert.That(snapshot.RootElement.GetProperty("PriorHistoryDigest").GetString()).IsEqualTo(binding.Authority.Current.HistoryDigest);
        await Assert.That(snapshot.RootElement.GetProperty("ScopeDigest").GetString()).IsEqualTo(pending.ScopeDigest);
        await Assert.That(snapshot.RootElement.GetProperty("CandidateDigest").GetString()).IsEqualTo(pending.CandidateDigest);
        await Assert.That(snapshot.RootElement.GetProperty("SelectionDigest").GetString()).IsEqualTo(pending.SelectionDigest);
        await Assert.That(history[^1].CreatedAt.EqualsExact(terminal.RecordedAt)).IsTrue();
        var receipts = await Receipts(db, current.Id);
        await Assert.That(receipts.Count(r => r.RequestId == binding.RequestId)).IsEqualTo(1);
        await Assert.That(StandaloneProviderHistoryValidation.CompletedMixedHistoryDigest(current, 1, history, receipts, events)).IsNotNull();
        await Assert.That(await FrozenPrefix(db, current.Id, binding.Authority.Current.HistoryRevision, binding.RequestId)).IsEqualTo(frozen);
        await AssertNoRelations(db, current.Id);
    }

    [Test]
    public async Task Continuation_apply_real_second_provider_exact_four_rows_manual_clear_and_no_third()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory(); factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var db = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token); var mount = services.GetRequiredService<MountService>();
        var gate = services.GetRequiredService<BackupMaintenanceGate>(); var clock = services.GetRequiredService<TimeProvider>();
        var host = Host(); var first = await ApplyFirst(db, http, mount, gate, host, clock, ids.Library, ids.Item);
        await Manual(db, http, mount, gate, clock, ids.Library, ids.Item, new(3, "Human corrected", null, null, "Human override", ["overview"]));
        await Manual(db, http, mount, gate, clock, ids.Library, ids.Item, new(4, "Human corrected", "Human original", null, "Human override", ["original_title"]));
        await Manual(db, http, mount, gate, clock, ids.Library, ids.Item, new(5, "Human corrected", null, null, "Human override", ["original_title"]));
        var request = new StandaloneProviderTextRequest(ids.Library, ids.Item, 6, 1, "tmdb");
        using var confirmation = new StandaloneProviderContinuationConfirmation(ConfirmEnabled, http, db, mount, gate, () => host, clock);
        await Assert.That(await confirmation.PrepareSyntheticReviewAsync(request, [Candidate], "43", Candidate, ["original_title"])).IsNull();
        var fake = new SecondDetail();
        var proof = await Issue(confirmation, request, ["year"], fake);
        var frozen = await FrozenPrefix(db, ids.Item, 5, proof.Binding.RequestId);
        var closed = new StandaloneProviderContinuationAtomicApply(new(), ConfirmEnabled, http, db, mount, gate, () => host, clock);
        await Assert.That(await closed.ApplyAsync(proof)).IsNull();
        await AssertPending(db, proof, frozen);
        var writer = new StandaloneProviderContinuationAtomicApply(ApplyEnabled, ConfirmEnabled, http, db, mount, gate, () => host, clock);
        var result = await writer.ApplyAsync(proof);
        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Work.Revision).IsEqualTo(7);
        await Assert.That(result.Work.OriginalTitle).IsNull();
        await Assert.That(result.Work.Year).IsEqualTo(2026);
        await Assert.That(await writer.ApplyAsync(proof)).IsNull();
        await AssertApplied(db, proof, frozen);
        await Assert.That(first.Searches).IsEqualTo(1);
        await Assert.That(first.Details).IsEqualTo(2);
        await Assert.That(fake.Calls).IsEqualTo(1);
        using var planner = new StandaloneProviderContinuationPlanner(new(true, 1), http, db, mount, gate, () => host, clock);
        await Assert.That(await planner.PlanFromSyntheticRowsAsync(request with { ItemRevision = 7 }, [Candidate])).IsNull();
        using var old = new StandaloneMixedManualPlanStore();
        await Assert.That(await StandaloneWorkEndpoints.PreviewMixedManualIsolatedAsync(new(true, 1), http, db, mount, gate, old, clock,
            ids.Library, ids.Item, new(7, "Human corrected", null, 2026, "Refuse unsupported third manual", ["overview"]))).IsNull();

        // C2c explicitly enables only exact completed second-provider
        // restoration. The prior C2b standalone build refused this archive.
        var backup = new FullBackupService(db, services.GetRequiredService<OpenList.Core.Configuration.DatabaseConfig>(), gate, clock);
        using var archive = new MemoryStream(); await backup.ExportAsync(archive, null);
        var generation = gate.RestoreGeneration;
        using var input = new MemoryStream(archive.ToArray(), false);
        await Assert.That((await backup.RestoreAsync(input, null, null)).RestoredRows).IsGreaterThan(0);
        await Assert.That(gate.RestoreGeneration).IsNotEqualTo(generation);
        await Assert.That(await writer.ApplyAsync(proof)).IsNull();
        await AssertApplied(db, proof, frozen);
    }

    [Test]
    public async Task Continuation_apply_real_copied_sqlite_store_cannot_borrow_private_proof()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await Assert.That(database.IsPostgres).IsFalse(); // intentionally SQLite-only copy proof
        await using var factory = Factory(); factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var db = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token); var mount = services.GetRequiredService<MountService>();
        var gate = services.GetRequiredService<BackupMaintenanceGate>(); var clock = services.GetRequiredService<TimeProvider>();
        var host = Host(); await ApplyFirst(db, http, mount, gate, host, clock, ids.Library, ids.Item);
        await Manual(db, http, mount, gate, clock, ids.Library, ids.Item, new(3, "Human corrected", null, null, "Human override", ["overview"]));
        var request = new StandaloneProviderTextRequest(ids.Library, ids.Item, 4, 1, "tmdb");
        using var confirmation = new StandaloneProviderContinuationConfirmation(ConfirmEnabled, http, db, mount, gate, () => host, clock);
        var fake = new SecondDetail();
        var proof = await Issue(confirmation, request, ["original_title", "year"], fake);
        var frozen = await FrozenPrefix(db, ids.Item, 3, proof.Binding.RequestId);
        var origin = (SqliteConnection)db.Database.GetDbConnection();
        var tmp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
        var originPath = Path.GetFullPath(new SqliteConnectionStringBuilder(db.Database.GetConnectionString()!).DataSource);
        await Assert.That(originPath.StartsWith(tmp, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)).IsTrue();
        await Assert.That(Path.GetFileName(originPath).StartsWith("OpenListTest_", StringComparison.Ordinal)).IsTrue();
        var copiedPath = Path.Combine(tmp, "OpenListTest_" + Guid.NewGuid().ToString("N") + ".db");
        await Assert.That(File.Exists(copiedPath)).IsFalse();
        var copiedConnection = new SqliteConnectionStringBuilder { DataSource = copiedPath }.ConnectionString;
        await using (var copy = new SqliteConnection(copiedConnection))
        {
            var wasClosed = origin.State == System.Data.ConnectionState.Closed;
            if (wasClosed) await origin.OpenAsync();
            try { await copy.OpenAsync(); origin.BackupDatabase(copy); }
            finally { if (wasClosed) await origin.CloseAsync(); }
        }
        var options = new DbContextOptionsBuilder<OpenListDbContext>().UseSqlite(copiedConnection).Options;
        var clone = new OpenListDbContext(options, new OpenList.Core.Configuration.DatabaseConfig { Type = "sqlite" }, gate);
        await using (clone)
        {
            // The copied synthetic data is indistinguishable at the row
            // level, but the actual originating store identity is different.
            await AssertPending(clone, proof, frozen);
            await Assert.That(proof.BelongsToStore(clone)).IsFalse();
            var wrong = new StandaloneProviderContinuationAtomicApply(ApplyEnabled, ConfirmEnabled, http, clone, mount, gate, () => host, clock);
            await Assert.That(await wrong.ApplyAsync(proof)).IsNull();
            await AssertPending(clone, proof, frozen);
        }
        await Assert.That(proof.BelongsToStore(clone)).IsFalse();
        await Assert.That(proof.BelongsToStore(db)).IsTrue();
        var correct = new StandaloneProviderContinuationAtomicApply(ApplyEnabled, ConfirmEnabled, http, db, mount, gate, () => host, clock);
        var applied = await correct.ApplyAsync(proof);
        await Assert.That(applied).IsNotNull();
        await Assert.That(applied!.Work.OriginalTitle).IsEqualTo("Second original");
        await Assert.That(applied.Work.Year).IsEqualTo(2026);
        await Assert.That(await correct.ApplyAsync(proof)).IsNull();
        await AssertApplied(db, proof, frozen);
        await Assert.That(fake.Calls).IsEqualTo(1);
    }

    private sealed class FailAfterFourSqlWrites : SaveChangesInterceptor
    {
        internal Guid OperationId;
        private bool armed;
        internal bool ObservedFourWrites;
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            armed = data.Context!.ChangeTracker.Entries<StandaloneProviderTextEvent>().Any(e =>
                e.State == EntityState.Added && e.Entity.OperationId == OperationId && e.Entity.Phase == 2);
            return base.SavingChangesAsync(data, result, cancellationToken);
        }
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data, int result, CancellationToken cancellationToken = default)
        {
            if (armed)
            {
                ObservedFourWrites = result >= 4 && data.Context!.Database.CurrentTransaction != null &&
                    data.Context.ChangeTracker.Entries<WorkMetadataRevision>().Any(e => e.Entity.ExternalId == "standalone_provider_text_v1:" + OperationId.ToString("N")) &&
                    data.Context.ChangeTracker.Entries<StandaloneProviderTextEvent>().Any(e => e.Entity.OperationId == OperationId && e.Entity.Phase == 2);
                throw new InvalidOperationException("Synthetic failure after actual four SQL writes, before commit.");
            }
            return base.SavedChangesAsync(data, result, cancellationToken);
        }
    }
    private sealed class PostCommitObservation(bool throwAfter, Action? change = null) : DbTransactionInterceptor
    {
        internal Guid OperationId;
        internal bool ObservedActualCommit;
        public override Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction,
            TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<StandaloneProviderTextEvent>().Any(e => e.Entity.OperationId == OperationId && e.Entity.Phase == 2))
            {
                ObservedActualCommit = true;
                change?.Invoke();
                if (throwAfter) throw new InvalidOperationException("Synthetic unknown actual second-provider commit.");
            }
            return base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
        }
    }

    [Test]
    public Task Continuation_apply_real_four_sql_rollback_stays_pending_no_reapplication() => ApplyFailure("rollback");
    [Test]
    public Task Continuation_apply_real_unknown_commit_never_reports_or_reapplies() => ApplyFailure("unknown");
    [Test]
    public Task Continuation_apply_real_postcommit_scope_readback_refuses_success_no_reapplication() => ApplyFailure("readback");

    private async Task ApplyFailure(string mode)
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory(); factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var original = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token); var mount = services.GetRequiredService<MountService>();
        var gate = services.GetRequiredService<BackupMaintenanceGate>(); var clock = services.GetRequiredService<TimeProvider>();
        var host = Host(); await ApplyFirst(original, http, mount, gate, host, clock, ids.Library, ids.Item);
        await Manual(original, http, mount, gate, clock, ids.Library, ids.Item, new(3, "Human corrected", null, null, "Human override", ["overview"]));
        var request = new StandaloneProviderTextRequest(ids.Library, ids.Item, 4, 1, "tmdb");
        using var confirmation = new StandaloneProviderContinuationConfirmation(ConfirmEnabled, http, original, mount, gate, () => host, clock);
        var fake = new SecondDetail();
        var proof = await Issue(confirmation, request, ["year"], fake);
        var frozen = await FrozenPrefix(original, ids.Item, 3, proof.Binding.RequestId);
        var oldHost = host;
        var rollback = new FailAfterFourSqlWrites { OperationId = proof.Binding.OperationId };
        var commit = new PostCommitObservation(mode == "unknown", mode == "readback"
            ? () => host = host with { ConfigurationRevision = 2 } : null) { OperationId = proof.Binding.OperationId };
        IInterceptor fault = mode == "rollback" ? rollback : commit;
        await using var intercepted = await database.CreateSiblingWithInterceptorAsync(original, fault, gate);
        await Assert.That(proof.BelongsToStore(intercepted)).IsTrue();
        var writer = new StandaloneProviderContinuationAtomicApply(ApplyEnabled, ConfirmEnabled, http, intercepted, mount, gate, () => host, clock);
        await Assert.That(await writer.ApplyAsync(proof)).IsNull();
        if (mode == "rollback")
        {
            await Assert.That(rollback.ObservedFourWrites).IsTrue();
            await AssertPending(original, proof, frozen);
        }
        else
        {
            await Assert.That(commit.ObservedActualCommit).IsTrue();
            await AssertApplied(original, proof, frozen);
        }
        // Restoring the host and returning to the healthy actual DbContext
        // cannot resurrect the consumed private proof or redispatch anything.
        host = oldHost;
        var healthy = new StandaloneProviderContinuationAtomicApply(ApplyEnabled, ConfirmEnabled, http, original, mount, gate, () => host, clock);
        await Assert.That(await healthy.ApplyAsync(proof)).IsNull();
        if (mode == "rollback") await AssertPending(original, proof, frozen);
        else await AssertApplied(original, proof, frozen);
        await Assert.That(fake.Calls).IsEqualTo(1);
    }
}
