using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Endpoints;
using OpenList.Media.Services;

namespace OpenList.Tests;

public sealed partial class StandaloneProviderContinuationAtomicApplyTests
{
    private static readonly StandaloneProviderTextReaderWriterRuntime ReaderWriterEnabled = new(true, 1);

    private sealed class ReaderWriterFixture : IAsyncDisposable
    {
        internal StandaloneApiTestDatabase Database = null!;
        internal TestWebAppFactory Factory = null!;
        internal HttpClient Admin = null!, Reader = null!;
        internal AsyncServiceScope Scope;
        internal IServiceProvider Services => Scope.ServiceProvider;
        internal OpenListDbContext Db => Services.GetRequiredService<OpenListDbContext>();
        internal MountService Mount => Services.GetRequiredService<MountService>();
        internal BackupMaintenanceGate Gate => Services.GetRequiredService<BackupMaintenanceGate>();
        internal TimeProvider Clock => Services.GetRequiredService<TimeProvider>();
        internal (string Token, long Library, long Item) Ids;
        internal (long Id, string Token) Who;
        internal StandaloneProviderTextReaderTarget Target => new(Who.Id, Ids.Library, Ids.Item);
        internal DefaultHttpContext AdminHttp => Context(Services, Admin, Ids.Token);
        internal DefaultHttpContext ReaderContext => ReaderHttp(Services, Reader, Who.Token, Who.Id);
        internal StandaloneProviderTextReaderCapture Capture() => new(TextReaderEnabled, ReaderContext, Db, Mount, Gate);
        internal StandaloneProviderTextReaderCapture.GrantWriter Writer(TimeProvider? clock = null) =>
            new(ReaderWriterEnabled, AdminHttp, Db, Mount, Gate, clock ?? Clock);
        private bool scopeReady;

        internal static async Task<ReaderWriterFixture> Open(params IInterceptor[] interceptors)
        {
            var f = new ReaderWriterFixture();
            try
            {
                f.Database = await StandaloneApiTestDatabase.BeforeHostAsync();
                f.Factory = new(false, s =>
                {
                    s.Replace(ServiceDescriptor.Singleton(new StandaloneWorkRuntime(true, 1)));
                    s.Replace(ServiceDescriptor.Singleton(new PrimaryMetadataRuntime(true)));
                    s.AddSingleton(new GlobalTokenEpoch(null));
                    s.Replace(ServiceDescriptor.Singleton(new StandaloneMetadataRuntime(true)));
                    s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true)));
                    s.Replace(ServiceDescriptor.Singleton(new MediaGraphConsumerRuntime(true, 1)));
                    if (interceptors.Length != 0)
                        s.AddDbContext<OpenListDbContext>(o => o.AddInterceptors(interceptors));
                });
                f.Factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
                f.Admin = f.Factory.CreateClient(); f.Reader = f.Factory.CreateClient();
                await f.Database.VerifyHostAsync(f.Factory, f.Admin);
                f.Ids = await Seed(f.Factory, f.Admin);
                f.Scope = f.Factory.Services.CreateAsyncScope(); f.scopeReady = true;
                await ApplyFirst(f.Db, f.AdminHttp, f.Mount, f.Gate, Host(), f.Clock, f.Ids.Library, f.Ids.Item);
                f.Who = await ReaderLogin(f.Factory, f.Reader, f.Db, "provider-reader-writer");
                return f;
            }
            catch { await f.DisposeAsync(); throw; }
        }

        // Actually stop this isolated host and use a new one with the same
        // temporary DB and storage config; no DB copy or synthetic runtime.
        internal async Task Restart()
        {
            await Scope.DisposeAsync(); scopeReady = false;
            Admin.Dispose(); Reader.Dispose();
            Factory = await Factory.RestartFixtureAsync();
            Factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
            Admin = Factory.CreateClient(); Reader = Factory.CreateClient();
            await Database.VerifyHostAsync(Factory, Admin);
            Scope = Factory.Services.CreateAsyncScope(); scopeReady = true;
            var login = await Api(Admin, "auth/login", new { username = "admin", password = "admin" });
            var token = login.GetProperty("token").GetString()!;
            Admin.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", token);
            Ids = (token, Ids.Library, Ids.Item);
            Who = await ReaderLogin(Factory, Reader, Db, "provider-reader-writer");
        }

        public async ValueTask DisposeAsync()
        {
            if (scopeReady) { scopeReady = false; await Scope.DisposeAsync(); }
            Admin?.Dispose(); Reader?.Dispose();
            if (Factory != null) await Factory.DisposeAsync();
            Database?.Dispose();
        }
    }

    private static StandaloneProviderTextReaderGrantCommand Command(StandaloneProviderTextReaderGrantReview review, Guid? id = null) =>
        new(review.Nonce, id ?? Guid.NewGuid(), review.Target, review.Action, review.ExpectedSequence);
    private static async Task<List<StandaloneProviderTextReaderGrantEvent>> ReaderEvents(ReaderWriterFixture f) =>
        await f.Db.Set<StandaloneProviderTextReaderGrantEvent>().AsNoTracking().Where(r =>
            r.ReaderId == f.Target.ReaderId && r.LibraryId == f.Target.LibraryId && r.ItemId == f.Target.ItemId)
            .OrderBy(r => r.Sequence).ToListAsync();
    private static async Task<StandaloneProviderTextReaderGrantResult> Allow(ReaderWriterFixture f, long sequence = 0)
    {
        using var writer = f.Writer();
        var review = await writer.PreviewAsync(f.Target, "allow", sequence);
        await Assert.That(review).IsNotNull();
        var result = await writer.ConfirmAsync(Command(review!));
        await Assert.That(result).IsNotNull(); return result!;
    }
    private static async Task AssertNoNewReaderEvidence(ReaderWriterFixture f, long expectedEvents = 0)
    {
        await Assert.That(await f.Db.Set<StandaloneProviderTextReaderGrantEvent>().CountAsync()).IsEqualTo((int)expectedEvents);
        await Assert.That(await f.Db.Set<StandaloneProviderTextReaderEpoch>().CountAsync()).IsEqualTo(expectedEvents == 0 ? 0 : 1);
    }

    [Test]
    public async Task Provider_reader_writer_real_allow_independent_admin_target_and_restart_persistence()
    {
        await using var f = await ReaderWriterFixture.Open();
        var target = f.Target;
        using var writer = f.Writer();
        using var disabled = new StandaloneProviderTextReaderCapture.GrantWriter(new(), f.AdminHttp, f.Db, f.Mount, f.Gate, f.Clock);
        using var readerActor = new StandaloneProviderTextReaderCapture.GrantWriter(ReaderWriterEnabled,
            f.ReaderContext, f.Db, f.Mount, f.Gate, f.Clock);
        await Assert.That(await disabled.PreviewAsync(target, "allow", 0)).IsNull();
        await Assert.That(await readerActor.PreviewAsync(target, "allow", 0)).IsNull();
        await Assert.That(await writer.PreviewAsync(target, "allow", 0)).IsNull();
        await AssertNoNewReaderEvidence(f);
        var libraryRequest = await LibraryReaderGrant(f.Admin, f.Who.Id, f.Ids.Library);
        await Assert.That(await f.Capture().ReadIsolatedAsync(target.LibraryId, target.ItemId)).IsNull();
        var first = await writer.PreviewAsync(target, "allow", 0);
        await Assert.That(first).IsNotNull();
        // Existing real library grant request ID is an independent namespace.
        await Assert.That(await writer.ConfirmAsync(Command(first!, libraryRequest))).IsNull();
        await Assert.That(await writer.ConfirmAsync(Command(first!))).IsNull();
        await AssertNoNewReaderEvidence(f);
        var review = await writer.PreviewAsync(target, "allow", 0);
        await Assert.That(review).IsNotNull();
        var command = Command(review!);
        var accepted = await writer.ConfirmAsync(command);
        await Assert.That(accepted).IsNotNull();
        await Assert.That(accepted!.Sequence).IsEqualTo(1L);
        await Assert.That(await writer.ConfirmAsync(command)).IsNull();
        await Assert.That(await writer.PreviewAsync(target, "allow", 1)).IsNull();
        await AssertNoNewReaderEvidence(f, 1);
        var reader = await f.Capture().ReadIsolatedAsync(target.LibraryId, target.ItemId);
        await Assert.That(reader).IsNotNull();
        await Assert.That(reader!.Proof.GrantRequestId).IsEqualTo(accepted.RequestId);
        await Assert.That(reader.Work.FileCount == 0 && !reader.Work.SourceGrant).IsTrue();
        await Assert.That(await f.Db.Set<MediaGraphConsumerGrant>().AnyAsync(g => g.ItemId == target.ItemId)).IsFalse();
        using (var legacy = await f.Reader.GetAsync("/api/media/standalone-metadata/libraries/" + target.LibraryId + "/works/" + target.ItemId))
        {
            var denied = await legacy.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
            await Assert.That(denied.GetProperty("code").GetInt32()).IsEqualTo(404);
        }
        var grant = (await ReaderEvents(f)).Single();
        var epoch = await f.Db.Set<StandaloneProviderTextReaderEpoch>().AsNoTracking().SingleAsync();
        var oldLive = reader.Proof.LiveRestoreGeneration; var oldRootRuntime = reader.Proof.CurrentScope.RootRuntimeDigest;
        var persistedDigest = grant.EventDigest;
        // Actual same isolated DB/storage restart and fresh actual login,
        // not an in-memory change of a process-generation variable.
        await f.Restart();
        await Assert.That((await ReaderEvents(f)).Count).IsEqualTo(1);
        var next = await f.Capture().ReadIsolatedAsync(target.LibraryId, target.ItemId);
        await Assert.That(next).IsNotNull();
        await Assert.That(next!.Proof.DurableEpoch).IsEqualTo(epoch.Epoch);
        await Assert.That(next.Proof.GrantEventDigest).IsEqualTo(persistedDigest);
        await Assert.That(next.Proof.LiveRestoreGeneration).IsNotEqualTo(oldLive);
        await Assert.That(next.Proof.CurrentScope.RootRuntimeDigest).IsNotEqualTo(oldRootRuntime);
        await Assert.That(next.Work.Title).IsEqualTo(reader.Work.Title);
    }

    private sealed class ReaderRevokeSqlProbe : DbCommandInterceptor
    {
        internal bool Armed, SawIdentity, SawText;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            var sql = command.CommandText;
            if (Armed && sql.Contains("x_media_items", StringComparison.OrdinalIgnoreCase) && sql.Contains("SELECT", StringComparison.OrdinalIgnoreCase))
            {
                SawIdentity = true;
                SawText |= sql.Contains("\"Title\"", StringComparison.Ordinal) || sql.Contains("\"Overview\"", StringComparison.Ordinal) ||
                    sql.Contains("\"OriginalTitle\"", StringComparison.Ordinal) || sql.Contains("\"Year\"", StringComparison.Ordinal);
            }
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [Test]
    public async Task Provider_reader_writer_real_revoke_stale_account_and_library_then_explicit_regrant()
    {
        var probe = new ReaderRevokeSqlProbe();
        await using var f = await ReaderWriterFixture.Open(probe);
        await LibraryReaderGrant(f.Admin, f.Who.Id, f.Ids.Library);
        var first = await Allow(f);
        var old = (await ReaderEvents(f)).Single();
        await LibraryReaderGrant(f.Admin, f.Who.Id, f.Ids.Library, false, 1);
        await f.Db.Users.Where(u => u.Id == f.Who.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Disabled, true));
        await Assert.That(await f.Capture().ReadIsolatedAsync(f.Target.LibraryId, f.Target.ItemId)).IsNull();
        using var writer = f.Writer();
        await Assert.That(await writer.PreviewAsync(f.Target, "revoke", 0)).IsNull();
        probe.Armed = true;
        var review = await writer.PreviewAsync(f.Target, "revoke", 1);
        await Assert.That(review).IsNotNull();
        var result = await writer.ConfirmAsync(Command(review!));
        probe.Armed = false;
        await Assert.That(result).IsNotNull();
        await Assert.That(probe.SawIdentity && !probe.SawText).IsTrue();
        var chain = await ReaderEvents(f);
        await Assert.That(chain.Count).IsEqualTo(2);
        await Assert.That(chain[1].ScopeJson).IsEqualTo(old.ScopeJson);
        await Assert.That(chain[1].ScopeDigest).IsEqualTo(old.ScopeDigest);
        await Assert.That(chain[1].PreviousDigest).IsEqualTo(first.EventDigest);
        await Assert.That(chain[1].Action).IsEqualTo("revoke");
        await Assert.That(await writer.PreviewAsync(f.Target, "allow", 2)).IsNull();
        await Assert.That(await writer.PreviewAsync(f.Target, "revoke", 2)).IsNull();
        await Assert.That(await writer.PreviewAsync(f.Target with { LibraryId = f.Target.LibraryId + 100 }, "revoke", 2)).IsNull();
        await f.Db.Users.Where(u => u.Id == f.Who.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Disabled, false));
        await LibraryReaderGrant(f.Admin, f.Who.Id, f.Ids.Library, true, 2);
        f.Reader.DefaultRequestHeaders.Remove("Authorization");
        f.Who = await ReaderLogin(f.Factory, f.Reader, f.Db, "provider-reader-writer");
        // Fresh review + explicit approval are required even if the old
        // user and library rights are again valid. Never inherit the allow.
        await Assert.That(await f.Capture().ReadIsolatedAsync(f.Target.LibraryId, f.Target.ItemId)).IsNull();
        var again = await writer.PreviewAsync(f.Target, "allow", 2);
        await Assert.That(again).IsNotNull();
        await Assert.That(await writer.ConfirmAsync(Command(again!))).IsNotNull();
        chain = await ReaderEvents(f);
        await Assert.That(chain.Count).IsEqualTo(3);
        await Assert.That(StandaloneProviderTextReaderEvidenceRules.ValidChain(chain)).IsTrue();
        await Assert.That(chain[2].PreviousDigest).IsEqualTo(chain[1].EventDigest);
        await Assert.That(await f.Capture().ReadIsolatedAsync(f.Target.LibraryId, f.Target.ItemId)).IsNotNull();
    }

    [Test]
    public async Task Provider_reader_writer_real_nonce_cancel_scope_stale_and_foreign_store_refused()
    {
        await using var f = await ReaderWriterFixture.Open();
        await LibraryReaderGrant(f.Admin, f.Who.Id, f.Ids.Library);
        var clock = new MovingClock(f.Clock.GetUtcNow());
        using var expiring = f.Writer(clock);
        var expired = await expiring.PreviewAsync(f.Target, "allow", 0);
        await Assert.That(expired).IsNotNull();
        clock.Advance(TimeSpan.FromMinutes(6));
        await Assert.That(await expiring.ConfirmAsync(Command(expired!))).IsNull();
        using var writer = f.Writer();
        var cancelled = await writer.PreviewAsync(f.Target, "allow", 0);
        await Assert.That(cancelled).IsNotNull();
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            await Assert.That(await writer.ConfirmAsync(Command(cancelled!), cts.Token)).IsNull();
        }
        await Assert.That(await writer.ConfirmAsync(Command(cancelled!))).IsNull();
        var stale = await writer.PreviewAsync(f.Target, "allow", 0);
        await Assert.That(stale).IsNotNull();
        await LibraryReaderGrant(f.Admin, f.Who.Id, f.Ids.Library, false, 1);
        await Assert.That(await writer.ConfirmAsync(Command(stale!))).IsNull();
        await AssertNoNewReaderEvidence(f);
        await LibraryReaderGrant(f.Admin, f.Who.Id, f.Ids.Library, true, 2);
        // A live maintenance generation change invalidates a reviewed nonce.
        // This is NOT an actual full restore or durable rotation.
        var gatePlan = await writer.PreviewAsync(f.Target, "allow", 0);
        await Assert.That(gatePlan).IsNotNull();
        using (f.Gate.BeginRestore()) { }
        await Assert.That(await writer.ConfirmAsync(Command(gatePlan!))).IsNull();
        var actualAdmin = f.AdminHttp;
        using (var reauth = new StandaloneProviderTextReaderCapture.GrantWriter(ReaderWriterEnabled,
            actualAdmin, f.Db, f.Mount, f.Gate, f.Clock))
        {
            var authPlan = await reauth.PreviewAsync(f.Target, "allow", 0);
            await Assert.That(authPlan).IsNotNull();
            await Task.Delay(1100); // JWT issuance timestamps are second-granular
            var login = await Api(f.Admin, "auth/login", new { username = "admin", password = "admin" });
            var newToken = login.GetProperty("token").GetString()!;
            await Assert.That(newToken).IsNotEqualTo(f.Ids.Token);
            actualAdmin.Request.Headers.Authorization = newToken;
            await Assert.That(await reauth.ConfirmAsync(Command(authPlan!))).IsNull();
            await Assert.That(await reauth.ConfirmAsync(Command(authPlan!))).IsNull();
        }
        var valid = await writer.PreviewAsync(f.Target, "allow", 0);
        await Assert.That(valid).IsNotNull();
        var command = Command(valid!);
        using var otherInstance = f.Writer();
        await Assert.That(await otherInstance.ConfirmAsync(command)).IsNull();
        if (!f.Database.IsPostgres)
        {
            // Actual copied synthetic SQLite: exact same rows but distinct
            // physical store and not the origin request DbContext.
            var conn = (SqliteConnection)f.Db.Database.GetDbConnection();
            var tmp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
            var sourcePath = Path.GetFullPath(new SqliteConnectionStringBuilder(f.Db.Database.GetConnectionString()!).DataSource);
            await Assert.That(sourcePath.StartsWith(tmp, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)).IsTrue();
            await Assert.That(Path.GetFileName(sourcePath).StartsWith("OpenListTest_", StringComparison.Ordinal)).IsTrue();
            var copied = Path.Combine(tmp, "OpenListTest_" + Guid.NewGuid().ToString("N") + ".db");
            await Assert.That(File.Exists(copied)).IsFalse();
            var cs = new SqliteConnectionStringBuilder { DataSource = copied }.ConnectionString;
            await using (var dst = new SqliteConnection(cs))
            {
                var closed = conn.State == System.Data.ConnectionState.Closed;
                if (closed) await conn.OpenAsync();
                try { await dst.OpenAsync(); conn.BackupDatabase(dst); }
                finally { if (closed) await conn.CloseAsync(); }
            }
            await using var clone = new OpenListDbContext(new DbContextOptionsBuilder<OpenListDbContext>().UseSqlite(cs).Options,
                new OpenList.Core.Configuration.DatabaseConfig { Type = "sqlite" }, f.Gate);
            using var wrong = new StandaloneProviderTextReaderCapture.GrantWriter(ReaderWriterEnabled, f.AdminHttp,
                clone, f.Mount, f.Gate, f.Clock);
            await Assert.That(await wrong.PreviewAsync(f.Target, "allow", 0)).IsNull();
            await Assert.That(await wrong.ConfirmAsync(command)).IsNull();
            await Assert.That(await clone.Set<StandaloneProviderTextReaderGrantEvent>().CountAsync()).IsEqualTo(0);
        }
        await AssertNoNewReaderEvidence(f);
        await Assert.That(await writer.ConfirmAsync(command)).IsNotNull();
        await AssertNoNewReaderEvidence(f, 1);
    }

    private sealed class ReaderGrantFaultState
    {
        internal Guid Request;
        internal int MinimumWrites = 2;
        internal string Mode = "";
        internal bool ObservedWrites, ObservedCommit, Armed;
        internal Func<Task>? AfterCommit;
    }
    private sealed class ReaderGrantSaveFault(ReaderGrantFaultState state) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            state.Armed = state.Request != Guid.Empty && data.Context!.ChangeTracker.Entries<StandaloneProviderTextReaderGrantEvent>().Any(e =>
                e.State == EntityState.Added && e.Entity.RequestId == state.Request);
            return base.SavingChangesAsync(data, result, cancellationToken);
        }
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data, int result,
            CancellationToken cancellationToken = default)
        {
            if (state.Armed)
            {
                state.ObservedWrites = result >= state.MinimumWrites && data.Context!.Database.CurrentTransaction != null;
                if (state.Mode == "rollback") throw new InvalidOperationException("Synthetic reader event before commit failure.");
            }
            return base.SavedChangesAsync(data, result, cancellationToken);
        }
    }
    private sealed class ReaderGrantCommitFault(ReaderGrantFaultState state) : DbTransactionInterceptor
    {
        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (state.Armed && eventData.Context!.ChangeTracker.Entries<StandaloneProviderTextReaderGrantEvent>()
                    .Any(e => e.Entity.RequestId == state.Request))
            {
                state.ObservedCommit = true; state.Armed = false;
                if (state.AfterCommit != null) await state.AfterCommit();
                if (state.Mode == "unknown") throw new InvalidOperationException("Synthetic unknown actual reader grant commit.");
            }
            await base.TransactionCommittedAsync(transaction, eventData, cancellationToken);
        }
    }

    [Test]
    public Task Provider_reader_writer_real_atomic_initial_rollback_no_reapply() => ReaderGrantFailure("rollback", false);
    [Test]
    public Task Provider_reader_writer_real_atomic_revoke_rollback_prior_allow_preserved() => ReaderGrantFailure("rollback", true);
    [Test]
    public Task Provider_reader_writer_real_cancel_after_actual_commit_no_reapply() => ReaderGrantFailure("cancel", false);
    [Test]
    public Task Provider_reader_writer_real_unknown_allow_commit_no_reapply() => ReaderGrantFailure("unknown", false);
    [Test]
    public Task Provider_reader_writer_real_unknown_revoke_commit_no_reapply() => ReaderGrantFailure("unknown", true);
    [Test]
    public Task Provider_reader_writer_real_postcommit_changed_target_readback_refuses_success() => ReaderGrantFailure("readback", false);

    private async Task ReaderGrantFailure(string mode, bool revoke)
    {
        var state = new ReaderGrantFaultState { Mode = mode, MinimumWrites = revoke ? 1 : 2 };
        await using var f = await ReaderWriterFixture.Open(new ReaderGrantSaveFault(state), new ReaderGrantCommitFault(state));
        await LibraryReaderGrant(f.Admin, f.Who.Id, f.Ids.Library);
        if (revoke) await Allow(f);
        using var writer = f.Writer();
        var review = await writer.PreviewAsync(f.Target, revoke ? "revoke" : "allow", revoke ? 1 : 0);
        await Assert.That(review).IsNotNull();
        var cmd = Command(review!); state.Request = cmd.RequestId;
        if (mode == "readback")
        {
            state.AfterCommit = async () =>
            {
                await using var siblingScope = f.Factory.Services.CreateAsyncScope();
                var sibling = siblingScope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await Assert.That(StandaloneProviderContinuationIntentJournal.SameStore(sibling, f.Db)).IsTrue();
                await sibling.Users.Where(u => u.Id == f.Who.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Disabled, true));
            };
        }
        using var cancellation = new CancellationTokenSource();
        if (mode == "cancel") state.AfterCommit = () => { cancellation.Cancel(); return Task.CompletedTask; };
        await Assert.That(await writer.ConfirmAsync(cmd, cancellation.Token)).IsNull();
        await Assert.That(state.ObservedWrites).IsTrue();
        if (mode == "rollback")
        {
            await Assert.That(state.ObservedCommit).IsFalse();
            await AssertNoNewReaderEvidence(f, revoke ? 1 : 0);
            if (revoke) await Assert.That(await f.Capture().ReadIsolatedAsync(f.Target.LibraryId, f.Target.ItemId)).IsNotNull();
        }
        else
        {
            await Assert.That(state.ObservedCommit).IsTrue();
            var rows = await ReaderEvents(f);
            await Assert.That(rows.Count).IsEqualTo(revoke ? 2 : 1);
            await Assert.That(rows[^1].RequestId).IsEqualTo(cmd.RequestId);
            await Assert.That(rows[^1].Action).IsEqualTo(revoke ? "revoke" : "allow");
            await Assert.That(StandaloneProviderTextReaderEvidenceRules.ValidChain(rows)).IsTrue();
            if ((mode is "unknown" or "cancel") && !revoke)
                await Assert.That(await f.Capture().ReadIsolatedAsync(f.Target.LibraryId, f.Target.ItemId)).IsNotNull();
            else await Assert.That(await f.Capture().ReadIsolatedAsync(f.Target.LibraryId, f.Target.ItemId)).IsNull();
        }
        state.Request = Guid.Empty;
        await Assert.That(await writer.ConfirmAsync(cmd)).IsNull();
        using var fresh = f.Writer();
        await Assert.That(await fresh.ConfirmAsync(cmd)).IsNull();
        await AssertNoNewReaderEvidence(f, mode == "rollback" ? (revoke ? 1 : 0) : revoke ? 2 : 1);
    }
}
