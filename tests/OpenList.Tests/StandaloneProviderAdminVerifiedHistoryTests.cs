using System.Net;
using System.Net.Http.Json;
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

// Independent tests reuse already validated synthetic writer fixtures only for
// seeding. The actual HTTP history route never calls them or grants a reader.
public sealed partial class StandaloneProviderContinuationAtomicApplyTests
{
    private sealed class AdminHistoryNoDispatch(StandaloneProviderHostStamp stamp) : IStandaloneProviderAdminSyntheticSource
    {
        internal int Calls;
        public StandaloneProviderHostStamp? Current(string source) => source == "tmdb" ? stamp : null;
        public bool Configured(StandaloneProviderTextRequest request) => false;
        public Task<IReadOnlyList<StandaloneProviderTextRow>?> SearchAsync(StandaloneProviderTextRequest request,
            StandaloneProviderTextQuery query, CancellationToken ct) { Calls++; throw new InvalidOperationException("Read-only fixture"); }
        public Task<StandaloneProviderTextRow?> DetailAsync(StandaloneProviderTextRequest request,
            string syntheticId, MediaLibraryType type, string language, CancellationToken ct) { Calls++; throw new InvalidOperationException("Read-only fixture"); }
    }

    [Test] public Task Provider_admin_history_first_without_reader_grant() => AdminHistoryShape("first");
    [Test] public Task Provider_admin_history_mixed_manual_without_reader_grant() => AdminHistoryShape("manual");
    [Test] public Task Provider_admin_history_second_without_reader_grant() => AdminHistoryShape("second");
    [Test] public Task Provider_admin_history_pending_remains_closed() => AdminHistoryShape("pending");
    [Test] public Task Provider_admin_history_third_attempt_remains_closed() => AdminHistoryShape("third");

    private async Task AdminHistoryShape(string shape)
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        if (database.IsPostgres) throw new InvalidOperationException("Initial S1b only SQLite");
        var host = Host(); var fake = new AdminHistoryNoDispatch(host);
        await using var factory = new TestWebAppFactory(false, s =>
        {
            s.Replace(ServiceDescriptor.Singleton(new StandaloneWorkRuntime(true,1)));
            s.Replace(ServiceDescriptor.Singleton(new PrimaryMetadataRuntime(true)));
            s.AddSingleton(new GlobalTokenEpoch(null));
            s.Replace(ServiceDescriptor.Singleton(new StandaloneMetadataRuntime(true)));
            s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true)));
            s.Replace(ServiceDescriptor.Singleton(new MediaGraphConsumerRuntime(true,1)));
            s.AddSingleton(new StandaloneProviderAdminInteractionRuntime(true,1));
            s.AddSingleton(new StandaloneProviderAdminSyntheticSupplier(fake));
            s.AddSingleton(sp => new StandaloneProviderAdminInteractionStore(sp.GetRequiredService<TimeProvider>()));
        });
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback,0));
        using var admin = factory.CreateClient(); using var outsider = factory.CreateClient();
        await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var db = services.GetRequiredService<OpenListDbContext>();
        var mount = services.GetRequiredService<MountService>(); var gate = services.GetRequiredService<BackupMaintenanceGate>();
        var time = services.GetRequiredService<TimeProvider>(); var http = Context(services, admin, ids.Token);
        var first = await ApplyFirst(db, http, mount, gate, host, time, ids.Library, ids.Item);
        var revision = 3;
        if (shape != "first")
        {
            await Manual(db, http, mount, gate, time, ids.Library, ids.Item,
                new(3, "Human corrected", null, null, "Human override", ["overview"]));
            revision = 4;
        }
        if (shape is "second" or "pending" or "third")
        {
            using var confirmation = new StandaloneProviderContinuationConfirmation(ConfirmEnabled, http, db, mount, gate, () => host, time);
            var detail = new SecondDetail();
            var prepared = await Issue(confirmation, new(ids.Library, ids.Item, 4, 1,"tmdb"), ["year"], detail);
            if (shape is "second" or "third")
            {
                var writer = new StandaloneProviderContinuationAtomicApply(ApplyEnabled, ConfirmEnabled, http, db, mount, gate, () => host, time);
                await Assert.That(await writer.ApplyAsync(prepared)).IsNotNull(); revision = 5;
            }
        }
        if (shape == "third")
        {
            var at = time.GetUtcNow().ToUniversalTime();
            db.Add(new StandaloneProviderTextEvent { OperationId = Guid.NewGuid(), RequestId = Guid.NewGuid(), Phase = 1,
                ActorId = 1, LibraryId = ids.Library, ItemId = ids.Item, ExpectedItemRevision = 5, ExpectedHistoryRevision = 4,
                SourceAlias = "tmdb", ScopeDigest = new string('A',64), CandidateDigest = new string('B',64),
                SelectionDigest = new string('C',64), Status = "pending", RecordedAt = at.AddTicks(-(at.UtcTicks % 10)) });
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        }
        var other = await ReaderLogin(factory, outsider, db, "admin-history-outsider");
        async Task<string> Fingerprint()
        {
            await using var read = factory.Services.CreateAsyncScope();
            var local = read.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var work = await local.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == ids.Item);
            return JsonSerializer.Serialize(new { work = new { work.Id, work.Revision, work.Title, work.Overview, work.Year, work.FieldOwnersJson },
                history = await local.Set<WorkMetadataRevision>().AsNoTracking().Where(x => x.ItemId == ids.Item).OrderBy(x=>x.Revision).ToArrayAsync(),
                events = await local.Set<StandaloneProviderTextEvent>().AsNoTracking().OrderBy(x=>x.OperationId).ThenBy(x=>x.Phase).ToArrayAsync(),
                receipts = await local.Set<ResourceGraphReceipt>().AsNoTracking().OrderBy(x=>x.RequestId).ToArrayAsync(),
                readerGrants = await local.Set<StandaloneProviderTextReaderGrantEvent>().CountAsync(),
                graphGrants = await local.Set<MediaGraphConsumerGrant>().CountAsync(),
                posterEvents = await local.Set<StandalonePosterEvent>().CountAsync(),
                files = await local.MediaFiles.IgnoreQueryFilters().CountAsync() });
        }
        var before = await Fingerprint();
        await Assert.That(await db.Set<StandaloneProviderTextReaderGrantEvent>().CountAsync()).IsEqualTo(0);
        await Assert.That(await db.Set<MediaGraphConsumerGrant>().CountAsync()).IsEqualTo(0);
        var builder = WebApplication.CreateSlimBuilder();
        var isolatedPort = StandaloneHighPortFixture.ProbePort();
        builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, isolatedPort)); builder.Services.AddCors();
        await using var app = builder.Build(); app.UseCors();
        app.Use(async (ctx,next) =>
        {
            await using var request = factory.Services.CreateAsyncScope();
            var original = ctx.RequestServices; ctx.RequestServices = request.ServiceProvider;
            try
            {
                var signed = await ctx.AuthenticateAsync();
                if (signed.Succeeded && signed.Principal != null) ctx.User = signed.Principal;
                await next(ctx);
            }
            finally {ctx.RequestServices = original;}
        });
        StandaloneWorkEndpoints.MapStandaloneProviderAdminInteractionIsolated(app.MapGroup("/api/media/manage/standalone-works"));
        await app.StartAsync();
        try
        {
            var origin = StandaloneHighPortFixture.RequireOrigin(app.Services, isolatedPort);
            using var client = new HttpClient { BaseAddress = origin };
            using var reader = new HttpClient { BaseAddress = client.BaseAddress };
            if (client.BaseAddress is not { Scheme: "http", Host: "127.0.0.1", Port: >= 49152 and <= 65535 } ||
                client.BaseAddress.Port != isolatedPort) throw new InvalidOperationException("Isolated address required");
            client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",ids.Token);
            reader.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",other.Token);
            var path = $"/api/media/manage/standalone-works/libraries/{ids.Library}/works/{ids.Item}/metadata/provider";
            var query = $"?itemRevision={revision}&policyRevision=1";
            using var result = await client.GetAsync(path + "/history" + query);
            var payload = await result.Content.ReadFromJsonAsync<JsonElement>();
            await Assert.That((int)result.StatusCode).IsEqualTo(shape is "pending" or "third" ? 404 : 200);
            await Assert.That(result.Headers.CacheControl?.NoStore == true).IsTrue();
            if (shape is not ("pending" or "third"))
            {
                var data = payload.GetProperty("data"); var rows = data.GetProperty("rows").EnumerateArray().ToArray();
                await Assert.That(rows.Length).IsEqualTo(revision - 1);
                await Assert.That(rows[0].GetProperty("kind").GetString()).IsEqualTo("manual");
                await Assert.That(rows[1].GetProperty("kind").GetString()).IsEqualTo("provider");
                await Assert.That(rows[1].GetProperty("source").GetString()).IsEqualTo("tmdb");
                if (revision >= 4) await Assert.That(rows[2].GetProperty("kind").GetString()).IsEqualTo("manual");
                if (revision == 5) await Assert.That(rows[3].GetProperty("kind").GetString()).IsEqualTo("provider");
                await Assert.That(data.GetProperty("fileCount").GetInt32()).IsEqualTo(0);
                await Assert.That(data.GetProperty("sourceGrant").GetBoolean()).IsFalse();
                await Assert.That(rows.All(x => x.EnumerateObject().Count()==6)).IsTrue();
                var raw = data.GetRawText();
                await Assert.That(raw.Contains("First overview") || raw.Contains("Human override") || raw.Contains("/test/") ||
                    raw.Contains("Digest") || raw.Contains("ExternalId") || raw.Contains("OperationId")).IsFalse();
                using var page = await client.GetAsync(path + "/history" + query + "&afterRevision=1");
                var next = (await page.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("rows");
                await Assert.That(next.GetArrayLength()).IsEqualTo(rows.Length-1);
            }
            using var wrongAdmin = await reader.GetAsync(path + "/history" + query);
            await Assert.That((int)wrongAdmin.StatusCode).IsEqualTo(403);
            using var wrongScope = await client.GetAsync(path + "/history" + query.Replace("policyRevision=1","policyRevision=2"));
            await Assert.That((int)wrongScope.StatusCode).IsEqualTo(404);
            using var wrongItem = await client.GetAsync(path.Replace($"/works/{ids.Item}/",$"/works/{ids.Item+1000}/") + "/history" + query);
            await Assert.That((int)wrongItem.StatusCode).IsEqualTo(404);
            using var search = await client.PostAsJsonAsync(path + "/search",new { expectedItemRevision = revision, expectedPolicyRevision = 1, source = "tmdb" });
            await Assert.That((int)search.StatusCode).IsEqualTo(404);
            await Assert.That(fake.Calls).IsEqualTo(0);
            await Assert.That(first.Searches == 1 && first.Details == 2).IsTrue();
            await Assert.That(await Fingerprint()).IsEqualTo(before);
        }
        finally { await app.StopAsync(); }
    }
}
