using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OpenList.Core.Configuration;
using OpenList.Core.Models;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Endpoints;
using OpenList.Media.Providers;
using OpenList.Media.Services;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Hosting;
using OpenList.Plugin.Scraper;
using static OpenList.Tests.StandaloneWorkOriginFoundationTests;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class StandaloneOfficialTextSdkEpochHostTests
{
    private const string PluginId="official.legacy-scraper-tmdb";
    private const string ProviderId="legacy-scraper-tmdb";
    private static readonly StandaloneProviderTextRuntime Runtime=new(true,1);
    private static readonly StandaloneProviderTextRequest Request=new(7,9,4,3,"tmdb");
    private static string Digest<T>(T value)=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    private static string Migration(OpenListDbContext db,string suffix)=>db.Database.GetMigrations().Single(x=>x.EndsWith(suffix,StringComparison.Ordinal));
    private static async Task Mutate(OpenListDbContext db)=>await db.Database.ExecuteSqlRawAsync("""UPDATE "x_settings" SET "Value"="Value" WHERE "Key"='site_title';""");
    private static async Task Seed(OpenListDbContext db)
    {
        db.Users.Add(new User{Username="synthetic-admin",PasswordHash="fixture-only",CreatedAt=DateTimeOffset.UtcNow,UpdatedAt=DateTimeOffset.UtcNow});
        db.Settings.AddRange(new SettingItem{Key="site_title",Value="fixture-only",Group=1,Flag=SettingFlag.Public,Type=SettingValueType.String},
            new SettingItem{Key="p2c1_fixture",Value="fixture-only",Group=1,Flag=SettingFlag.Public,Type=SettingValueType.String});
        await db.SaveChangesAsync();db.ChangeTracker.Clear();
    }

    private sealed class LocalHost:IAsyncDisposable
    {
        private readonly string root=Path.GetFullPath(Path.Combine(Path.GetTempPath(),"ol-p2c1-host-"+Guid.NewGuid().ToString("N")));
        private readonly PluginHostOptions options;
        private readonly PluginStateStore state;
        internal PluginHost Host{get;private set;}
        private LocalHost()
        {
            options=new(){DataDirectory=Path.Combine(root,"data"),PreinstalledDirectory=Path.Combine(root,"empty-packages"),SkipExternal=true,
                TrustedBuiltInManifests=OfficialScraperSdkCatalog.Manifests().Where(x=>x.Id==PluginId).ToArray()};
            Directory.CreateDirectory(options.PreinstalledDirectory);state=new(options);Host=MakeHost();
        }
        private PluginHost MakeHost()=>new(options,state,new PluginSettingsStore(options));
        internal static async Task<LocalHost> StartAsync(){var h=new LocalHost();try{await h.Host.LoadAsync();return h;}catch{await h.DisposeAsync();throw;}}
        internal void SetEnabled(bool on)
        {
            var installer=new PluginInstaller(Host,state,new PluginReceiptStore(options));var action=on?"enable":"disable";
            var preview=installer.PreviewAction(PluginId,action);installer.ConfirmAction(preview.PreviewId,"p2c1-fixture-"+Guid.NewGuid().ToString("N"));
        }
        internal async Task RestartAsync(){await Host.DisposeAsync();Host=MakeHost();await Host.LoadAsync();}
        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();var temp=Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            if(Path.GetDirectoryName(root)==temp&&Path.GetFileName(root).StartsWith("ol-p2c1-host-",StringComparison.Ordinal)&&Directory.Exists(root))Directory.Delete(root,true);
        }
    }

    // Synthetic authority only: actual DB epoch/real host descriptor are independently
    // recaptured, but this does not simulate an actual account or claim an ACL grant.
    private sealed class SyntheticAuthority(StandaloneOfficialTextHostEpochCapture stamp,BackupMaintenanceGate gate):IStandaloneProviderAuthorityCapture
    {
        private readonly DateTimeOffset at=DateTimeOffset.UtcNow;
        public async Task<StandaloneProviderAuthorityStamp?> CaptureCurrentAsync(StandaloneProviderTextRequest request,CancellationToken ct)
        {
            var h=await stamp.CaptureAsync(request,ct);if(h==null)return null;
            var policy=new StandaloneProviderPolicySnapshot(7,"confirm_first","[\"tmdb\"]","zh-CN",3);
            var owners=MediaFieldOwners.Serialize(new Dictionary<string,string>{{"title","manual"},{"year","manual"},{"original_title","manual"}});
            var current=new StandaloneManualStamp(new(7,"Synthetic library",MediaLibraryType.Movie,1,"11111111111141118111111111111111",2,at,1),
                new(9,7,4,"Manual title",MediaLibraryType.Movie,null,2024,null,at),owners,2,5,3,Digest(policy.ToPolicy()),3);
            return new(1,new(new string('A',64),new string('B',64),at.UtcDateTime.AddMinutes(-1),at.UtcDateTime.AddHours(1)),current,policy,
                new string('C',64),new string('D',64),new string('7',64),new string('E',64),h.Stamp,new(true,true,true,true,true,true,true,true),
                gate.RestoreGeneration);
        }
    }
    private sealed class FakeWire(PluginHost host,StandaloneOfficialTextHostEpochCapture epoch,BackupMaintenanceGate gate):IStandaloneOfficialTextSdkFixture
    {
        internal int Bindings,Searches,Details,Artwork;
        internal Func<Task>? DuringSearch,DuringDetail;
        internal StandaloneOfficialTextSdkBoundary Boundary()=>new(Runtime,new SyntheticAuthority(epoch,gate),this,TimeProvider.System);
        public Task<StandaloneOfficialTextFixtureHost?> CaptureAsync(StandaloneProviderTextRequest r,CancellationToken ct)=>epoch.CaptureAsync(r,ct);
        private async Task<IScraperPlugin> Bind(PluginInvocationContext context,CancellationToken ct)
        {
            var proof=await epoch.CaptureAsync(Request,ct);
            if(proof==null||context.InstanceId!=proof.Stamp.InstanceId||context.ConfigurationRevision!=proof.Stamp.ConfigurationRevision||context.Settings.Count!=0)
                throw PluginErrors.Conflict("Synthetic epoch binding changed");
            return await host.BindTrustedScraperAsync(ProviderId,()=>{Bindings++;return new PureSdk(this);},context,ct);
        }
        public async Task<ScraperSearchResult?> SearchAsync(ScraperSearchRequest r,CancellationToken ct)=>await (await Bind(r.Context,ct)).SearchAsync(r,ct);
        public async Task<ScraperDetails?> DetailAsync(ScraperDetailsRequest r,CancellationToken ct)=>await (await Bind(r.Context,ct)).GetDetailsAsync(r,ct);
        private sealed class PureSdk(FakeWire wire):IScraperPlugin
        {
            public void Initialize(IPluginEnvironment env){if(env.PluginId!=PluginId||env.PluginVersion!="1.0.0")throw new InvalidOperationException("Wrong test host");}
            public async Task<ScraperSearchResult> SearchAsync(ScraperSearchRequest r,CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();wire.Searches++;if(wire.DuringSearch!=null)await wire.DuringSearch();
                return new(){Candidates=[new(){Source="tmdb",SourceId="42",Title="Candidate title",Overview="Synthetic overview"}]};
            }
            public async Task<ScraperDetails> GetDetailsAsync(ScraperDetailsRequest r,CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();wire.Details++;if(wire.DuringDetail!=null)await wire.DuringDetail();
                return new(){Source="tmdb",SourceId="42",Fields=new Dictionary<string,ScraperFieldValue>{{"title",ScraperFieldValue.FromText("Candidate title")},
                    {"overview",ScraperFieldValue.FromText("Synthetic overview")},{"year",ScraperFieldValue.FromInteger(2026)}}};
            }
            public Task<ScraperArtworkContent> OpenArtworkAsync(ScraperArtworkRequest r,CancellationToken ct){wire.Artwork++;throw PluginErrors.NotSupported("No artifact in fixture");}
        }
    }
    private static StandaloneOfficialTextHostEpochCapture Epoch(PluginHost host,OpenListDbContext db,BackupMaintenanceGate gate)=>new(Runtime,Request,MediaLibraryType.Movie,host,db,gate);

    [Test]
    public async Task Actual_host_config_epoch_current_scope_and_guarded_inflight_results_fail_closed()
    {
        await WithFixture(async(open,pg)=>
        {
            await using var db=open("__EFMigrationsHistory");await db.Database.MigrateAsync();await Seed(db);
            await using var other=open("__EFMigrationsHistory");var gate=new BackupMaintenanceGate();await using var host=await LocalHost.StartAsync();
            var epoch=Epoch(host.Host,db,gate);var wire=new FakeWire(host.Host,epoch,gate);var boundary=wire.Boundary();
            var closed=new StandaloneOfficialTextHostEpochCapture(new(false,0),Request,MediaLibraryType.Movie,host.Host,db,gate);
            await Assert.That(await closed.CaptureAsync(Request)).IsNull();await Assert.That(await epoch.CaptureAsync(Request with{ItemId=99})).IsNull();
            var first=await epoch.CaptureAsync(Request);await Assert.That(first).IsNotNull();await Assert.That((await epoch.CaptureAsync(Request))!.Stamp).IsEqualTo(first!.Stamp);
            await using(var tx=await db.Database.BeginTransactionAsync()){await Assert.That(await epoch.CaptureAsync(Request)).IsNull();await tx.RollbackAsync();}
            using(var drain=await host.Host.TryBeginDispatchDrainAsync(TimeSpan.FromSeconds(1))){await Assert.That(drain).IsNotNull();await Assert.That(await epoch.CaptureAsync(Request)).IsNull();}
            var search=await boundary.SearchAsync(Request);await Assert.That(search.Value).IsNotNull();
            await using(var tx=await other.Database.BeginTransactionAsync()){await Mutate(other);await tx.RollbackAsync();}
            await Assert.That((await epoch.CaptureAsync(Request))!.Stamp).IsEqualTo(first.Stamp);
            await Mutate(other);var changed=await epoch.CaptureAsync(Request);await Assert.That(changed!.Stamp.InstanceId==first.Stamp.InstanceId&&changed.Stamp.ConfigurationRevision==first.Stamp.ConfigurationRevision+1&&changed.Stamp.ConfigurationDigest!=first.Stamp.ConfigurationDigest).IsTrue();
            await Assert.That((await boundary.CompareAsync(search.Value!,"42")).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.ContextChanged);await Assert.That(wire.Details).IsEqualTo(0);
            wire.DuringSearch=()=>Mutate(other);var discarded=await boundary.SearchAsync(Request);await Assert.That(discarded.Outcome==StandaloneOfficialTextOutcome.ContextChanged&&discarded.Value==null&&wire.Searches==2).IsTrue();
            wire.DuringSearch=null;search=await boundary.SearchAsync(Request);wire.DuringDetail=()=>Mutate(other);
            var compare=await boundary.CompareAsync(search.Value!,"42");await Assert.That(compare.Outcome==StandaloneOfficialTextOutcome.ContextChanged&&compare.Value==null&&wire.Details==1).IsTrue();
            wire.DuringDetail=null;search=await boundary.SearchAsync(Request);compare=await boundary.CompareAsync(search.Value!,"42");
            var result=await boundary.ConfirmFieldsAsync(compare.Value!,["overview"]);await Assert.That(result.Outcome==StandaloneOfficialTextOutcome.Success&&result.Value!.Fields.Title=="Manual title"&&result.Value.Fields.Year==2024&&result.Value.Fields.Overview=="Synthetic overview").IsTrue();
            await Assert.That((await boundary.ConfirmFieldsAsync(compare.Value!,["overview"])).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.InvalidSelection);
            await Assert.That(wire.Searches==4&&wire.Details==3&&wire.Bindings==7&&wire.Artwork==0&&host.Host.Find(PluginId)!.CompletedDispatchCount==14L&&host.Host.DispatchActivity.ActiveCalls==0&&host.Host.DispatchActivity.HeldResources==0).IsTrue();
        });
    }

    [Test]
    public async Task Actual_full_restore_busy_failure_success_and_fresh_host_invalidate_only_old_stamp()
    {
        await WithFixture(async(open,pg)=>
        {
            await using var db=open("__EFMigrationsHistory");await db.Database.MigrateAsync();await DbInitializer.MigrateSchemaAsync(db,pg,default);await Seed(db);
            var gate=new BackupMaintenanceGate();await using var host=await LocalHost.StartAsync();var epoch=Epoch(host.Host,db,gate);var wire=new FakeWire(host.Host,epoch,gate);var boundary=wire.Boundary();
            var backup=new FullBackupService(db,new DatabaseConfig{Type=pg?"postgres":"sqlite"},gate);byte[] archive;
            using(var stream=new MemoryStream()){await backup.ExportAsync(stream,null);archive=stream.ToArray();}
            var first=await epoch.CaptureAsync(Request);var plan=await boundary.SearchAsync(Request);await Assert.That(first!=null&&plan.Value!=null).IsTrue();
            using(var held=gate.EnterBackgroundOperation())
            {
                bool busy=false;using var stream=new MemoryStream(archive,false);try{await backup.RestoreAsync(stream,null,null);}catch(BackupException e)when(e.StatusCode==409){busy=true;}
                await Assert.That(busy).IsTrue();await Assert.That((await epoch.CaptureAsync(Request))!.Stamp).IsEqualTo(first!.Stamp);
            }
            // Failure occurs after settings delete/insert; actual transaction rollback
            // preserves config revision but accepted restore still changes generation.
            int fault=0;backup.BeforeRowInsertAsync=(table,n)=>{if(table=="x_settings"&&n==1){fault++;throw new InvalidOperationException("synthetic insert fault");}return Task.CompletedTask;};
            bool failed=false;using(var stream=new MemoryStream(archive,false)){try{await backup.RestoreAsync(stream,null,null);}catch(Exception){failed=true;}}
            await Assert.That(failed&&fault==1).IsTrue();db.ChangeTracker.Clear();var afterFail=await epoch.CaptureAsync(Request);
            await Assert.That(afterFail!.Stamp.ConfigurationRevision==first!.Stamp.ConfigurationRevision&&afterFail.Stamp.ConfigurationDigest!=first.Stamp.ConfigurationDigest).IsTrue();
            await Assert.That((await boundary.CompareAsync(plan.Value!,"42")).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.ContextChanged);await Assert.That(wire.Details).IsEqualTo(0);
            backup.BeforeRowInsertAsync=null;plan=await boundary.SearchAsync(Request);
            using(var stream=new MemoryStream(archive,false)){await backup.RestoreAsync(stream,null,null);}db.ChangeTracker.Clear();
            var afterSuccess=await epoch.CaptureAsync(Request);await Assert.That(afterSuccess!.Stamp.ConfigurationRevision>afterFail.Stamp.ConfigurationRevision&&afterSuccess.Stamp.ConfigurationDigest!=afterFail.Stamp.ConfigurationDigest).IsTrue();
            await Assert.That((await boundary.CompareAsync(plan.Value!,"42")).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.ContextChanged);await Assert.That(wire.Details).IsEqualTo(0);
            host.SetEnabled(false);await Assert.That(await epoch.CaptureAsync(Request)).IsNull();host.SetEnabled(true);await Assert.That(await epoch.CaptureAsync(Request)).IsNull();
            await host.RestartAsync();await Assert.That(await epoch.CaptureAsync(Request)).IsNull();var next=Epoch(host.Host,db,gate);var fresh=await next.CaptureAsync(Request);
            await Assert.That(fresh!.Stamp.InstanceId!=afterSuccess.Stamp.InstanceId&&fresh.Stamp.ConfigurationDigest!=afterSuccess.Stamp.ConfigurationDigest).IsTrue();
            var freshWire=new FakeWire(host.Host,next,gate);await Assert.That((await freshWire.Boundary().SearchAsync(Request)).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.Success);
            await Assert.That(wire.Details==0&&wire.Artwork==0&&freshWire.Artwork==0&&host.Host.DispatchActivity.ActiveCalls==0&&host.Host.DispatchActivity.HeldResources==0).IsTrue();
        });
    }

    [Test]
    public async Task Changed_store_generation_or_regressed_revision_latches_old_capture_and_missing_epoch_is_closed()
    {
        await WithFixture(async(open,pg)=>
        {
            await using var db=open("__EFMigrationsHistory");await db.GetService<IMigrator>().MigrateAsync(Migration(db,"_StandalonePosterEvidence"));
            var gate=new BackupMaintenanceGate();await using var host=await LocalHost.StartAsync();var epoch=Epoch(host.Host,db,gate);
            await Assert.That(await epoch.CaptureAsync(Request)).IsNull();await db.Database.MigrateAsync();await Seed(db);
            var first=await epoch.CaptureAsync(Request);await Assert.That(first).IsNotNull();await Mutate(db);var newest=await epoch.CaptureAsync(Request);await Assert.That(newest).IsNotNull();
            // Synthetic fixture injects a rollback of the local revision, not a
            // supported configuration operation. A previously pinned capture never revives.
            await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "x_standalone_provider_config_epoch" SET "Revision"={first!.Stamp.ConfigurationRevision} WHERE "Id"=1;""");
            await Assert.That(await epoch.CaptureAsync(Request)).IsNull();await Mutate(db);await Mutate(db);await Assert.That(await epoch.CaptureAsync(Request)).IsNull();
            var replacement=Epoch(host.Host,db,gate);var beforeDown=await replacement.CaptureAsync(Request);await Assert.That(beforeDown).IsNotNull();
            await db.GetService<IMigrator>().MigrateAsync(Migration(db,"_StandalonePosterEvidence"));await Assert.That(await replacement.CaptureAsync(Request)).IsNull();
            await db.Database.MigrateAsync();await Assert.That(await replacement.CaptureAsync(Request)).IsNull();
            var fresh=await Epoch(host.Host,db,gate).CaptureAsync(Request);await Assert.That(fresh!.Stamp.ConfigurationRevision==1&&fresh.Stamp.InstanceId!=beforeDown!.Stamp.InstanceId&&fresh.Stamp.ConfigurationDigest!=beforeDown.Stamp.ConfigurationDigest).IsTrue();
            await Assert.That(host.Host.Find(PluginId)!.CompletedDispatchCount).IsEqualTo(0L);
        });
    }
}
