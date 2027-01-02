using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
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
public sealed class StandaloneOfficialTextSdkAdapterTests
{
    private const string PluginId="official.legacy-scraper-tmdb";
    private const string SecretDiagnostic="fixture-only private diagnostic";
    private static readonly StandaloneProviderTextRequest Request=new(7,9,4,3,"tmdb");
    private static readonly StandaloneProviderTextRuntime Runtime=new(true,1);
    private static string Digest<T>(T value)=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    private static StandaloneOfficialTextSourceRow Row(string id="42",string source="tmdb",string? overview="Synthetic overview")=>new(source,id,"Candidate title","Candidate original",2026,overview);
    private static StandaloneOfficialTextSourceResult<StandaloneOfficialTextSourceSearch> Search(params StandaloneOfficialTextSourceRow[] rows)=>new(StandaloneOfficialTextOutcome.Success,new(rows));
    private static StandaloneOfficialTextSourceResult<StandaloneOfficialTextSourceRow> Detail(StandaloneOfficialTextSourceRow row)=>new(StandaloneOfficialTextOutcome.Success,row);
    private static async Task Seed(OpenListDbContext db)
    {await db.Database.MigrateAsync();db.Settings.Add(new SettingItem{Key="site_title",Value="fixture-only",Flag=SettingFlag.Public,Type=SettingValueType.String});await db.SaveChangesAsync();db.ChangeTracker.Clear();}
    private static async Task Mutate(OpenListDbContext db)=>await db.Database.ExecuteSqlRawAsync("""UPDATE "x_settings" SET "Value"="Value" WHERE "Key"='site_title';""");

    private sealed class ActualHost:IAsyncDisposable
    {
        private readonly string root=Path.GetFullPath(Path.Combine(Path.GetTempPath(),"ol-p2c2-host-"+Guid.NewGuid().ToString("N")));
        internal PluginHost Host{get;}
        private ActualHost()
        {
            var options=new PluginHostOptions{DataDirectory=Path.Combine(root,"data"),PreinstalledDirectory=Path.Combine(root,"empty-packages"),SkipExternal=true,
                TrustedBuiltInManifests=OfficialScraperSdkCatalog.Manifests().Where(x=>x.Id==PluginId).ToArray()};
            Directory.CreateDirectory(options.PreinstalledDirectory);Host=new(options,new PluginStateStore(options),new PluginSettingsStore(options));
        }
        internal static async Task<ActualHost> OpenAsync(){var h=new ActualHost();try{await h.Host.LoadAsync();return h;}catch{await h.DisposeAsync();throw;}}
        public async ValueTask DisposeAsync(){await Host.DisposeAsync();var temp=Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));if(Path.GetDirectoryName(root)==temp&&Path.GetFileName(root).StartsWith("ol-p2c2-host-",StringComparison.Ordinal)&&Directory.Exists(root))Directory.Delete(root,true);}
    }
    private sealed class Authority(StandaloneOfficialTextHostEpochCapture capture,BackupMaintenanceGate gate):IStandaloneProviderAuthorityCapture
    {
        private readonly DateTimeOffset at=DateTimeOffset.UtcNow;
        internal bool Allowed=true;
        public async Task<StandaloneProviderAuthorityStamp?> CaptureCurrentAsync(StandaloneProviderTextRequest r,CancellationToken ct)
        {
            if(!Allowed)return null;var h=await capture.CaptureAsync(r,ct);if(h==null)return null;
            var policy=new StandaloneProviderPolicySnapshot(7,"confirm_first","[\"tmdb\"]","zh-CN",3);
            var owners=MediaFieldOwners.Serialize(new Dictionary<string,string>{{"title","manual"},{"year","manual"},{"original_title","manual"}});
            var current=new StandaloneManualStamp(new(7,"Synthetic library",MediaLibraryType.Movie,1,"11111111111141118111111111111111",2,at,1),
                new(9,7,4,"Manual title",MediaLibraryType.Movie,null,2024,null,at),owners,2,5,3,Digest(policy.ToPolicy()),3);
            return new(1,new(new string('A',64),new string('B',64),at.UtcDateTime.AddMinutes(-1),at.UtcDateTime.AddHours(1)),current,policy,
                new string('C',64),new string('D',64),new string('7',64),new string('E',64),h.Stamp,new(true,true,true,true,true,true,true,true),gate.RestoreGeneration);
        }
    }
    private sealed class OfflineSource:IStandaloneOfficialTextSource
    {
        internal int Probes,Searches,Details;
        internal StandaloneOfficialTextSourceConfiguration? Configuration=new(true,StandaloneOfficialTextOutcome.Success);
        internal StandaloneOfficialTextSourceResult<StandaloneOfficialTextSourceSearch>? SearchReply=Search(Row());
        internal StandaloneOfficialTextSourceResult<StandaloneOfficialTextSourceRow>? DetailReply=Detail(Row());
        internal Func<Task>? DuringProbe,DuringSearch,DuringDetail;
        internal Exception? SearchException,DetailException;
        private static void Validate(StandaloneOfficialTextSourceScope scope)
        {if(scope!=new StandaloneOfficialTextSourceScope(7,9,4,3,"tmdb"))throw new InvalidOperationException("Unexpected synthetic scope");}
        public async Task<StandaloneOfficialTextSourceConfiguration?> ConfiguredAsync(StandaloneOfficialTextSourceScope scope,CancellationToken ct)
        {ct.ThrowIfCancellationRequested();Validate(scope);Probes++;if(DuringProbe!=null)await DuringProbe();return Configuration;}
        public async Task<StandaloneOfficialTextSourceResult<StandaloneOfficialTextSourceSearch>?> SearchAsync(StandaloneOfficialTextSourceQuery q,CancellationToken ct)
        {ct.ThrowIfCancellationRequested();Validate(q.Scope);if(q.Title!="Manual title"||q.Year!=2024||q.MediaType!="movie"||q.Language!="zh-CN")throw new InvalidOperationException("Wrong synthetic text query");Searches++;if(DuringSearch!=null)await DuringSearch();if(SearchException!=null)throw SearchException;return SearchReply;}
        public async Task<StandaloneOfficialTextSourceResult<StandaloneOfficialTextSourceRow>?> DetailAsync(StandaloneOfficialTextSourceDetailQuery q,CancellationToken ct)
        {ct.ThrowIfCancellationRequested();Validate(q.Scope);if(q.Id!="42"||q.MediaType!="movie"||q.Language!="zh-CN")throw new InvalidOperationException("Wrong synthetic detail query");Details++;if(DuringDetail!=null)await DuringDetail();if(DetailException!=null)throw DetailException;return DetailReply;}
    }
    private sealed record Fixture(StandaloneOfficialTextHostEpochCapture Epoch,Authority Auth,StandaloneOfficialTextSdkTransport Wire,StandaloneOfficialTextSdkBoundary Boundary);
    private static Fixture Setup(PluginHost host,OpenListDbContext db,BackupMaintenanceGate gate,OfflineSource? fake)
    {
        var epoch=new StandaloneOfficialTextHostEpochCapture(Runtime,Request,MediaLibraryType.Movie,host,db,gate);var auth=new Authority(epoch,gate);
        var wire=new StandaloneOfficialTextSdkTransport(Runtime,Request,host,epoch,auth,fake,TimeProvider.System);
        return new(epoch,auth,wire,new(Runtime,auth,wire,TimeProvider.System));
    }

    [Test]
    public async Task Exact_typed_adapter_explicit_configured_then_real_host_text_only_manual_proposal()
    {
        await WithFixture(async(open,pg)=>
        {
            await using var db=open("__EFMigrationsHistory");await Seed(db);var gate=new BackupMaintenanceGate();await using var host=await ActualHost.OpenAsync();
            var none=Setup(host.Host,db,gate,null);await Assert.That((await none.Boundary.SearchAsync(Request)).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.NotConfigured);
            await Assert.That(host.Host.Find(PluginId)!.CompletedDispatchCount).IsEqualTo(0L);
            var fake=new OfflineSource();var f=Setup(host.Host,db,gate,fake);
            foreach(var value in new StandaloneOfficialTextSourceConfiguration?[]{new(false,StandaloneOfficialTextOutcome.NotConfigured),null,new(false,StandaloneOfficialTextOutcome.Success),new(true,StandaloneOfficialTextOutcome.AuthExpired)})
            {
                fake.Configuration=value;var r=await f.Boundary.SearchAsync(Request);
                await Assert.That(r.Outcome==(value?.Outcome==StandaloneOfficialTextOutcome.NotConfigured?StandaloneOfficialTextOutcome.NotConfigured:StandaloneOfficialTextOutcome.InvalidResult)&&r.Value==null).IsTrue();
            }
            await Assert.That(fake.Probes==4&&fake.Searches==0&&fake.Details==0).IsTrue();
            fake.Configuration=new(true,StandaloneOfficialTextOutcome.Success);var s=await f.Boundary.SearchAsync(Request);await Assert.That(s.Value).IsNotNull();
            await Assert.That((await f.Boundary.CompareAsync(s.Value!,"43")).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.InvalidSelection);
            var c=await f.Boundary.CompareAsync(s.Value!,"42");await Assert.That(c.Value).IsNotNull();
            await Assert.That((await f.Boundary.ConfirmFieldsAsync(c.Value!,["title"])).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.InvalidSelection);
            var proposal=await f.Boundary.ConfirmFieldsAsync(c.Value!,["overview"]);
            await Assert.That(proposal.Outcome==StandaloneOfficialTextOutcome.Success&&proposal.Value!.Fields.Title=="Manual title"&&proposal.Value.Fields.Year==2024&&proposal.Value.Fields.OriginalTitle==null&&proposal.Value.Fields.Overview=="Synthetic overview"&&proposal.Value.ChangedFields.SequenceEqual(new[]{"overview"})).IsTrue();
            await Assert.That((await f.Boundary.ConfirmFieldsAsync(c.Value!,["overview"])).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.InvalidSelection);
            await Assert.That(fake.Probes==7&&fake.Searches==1&&fake.Details==2).IsTrue();
            await Assert.That(host.Host.Find(PluginId)!.CompletedDispatchCount==10L&&host.Host.Find(PluginId)!.FailedDispatchCount==4L).IsTrue();
            await Assert.That(typeof(IStandaloneOfficialTextSource).GetMethods().Select(x=>x.Name).Order().SequenceEqual(new[]{"ConfiguredAsync","DetailAsync","SearchAsync"})).IsTrue();
            await Assert.That((await f.Auth.CaptureCurrentAsync(Request,default))!.Current.Work.Overview).IsNull();
            await Assert.That(host.Host.DispatchActivity.ActiveCalls==0&&host.Host.DispatchActivity.HeldResources==0).IsTrue();
        });
    }

    [Test]
    public async Task Exact_typed_fixed_failures_and_invalid_source_rows_never_leak_or_retry()
    {
        await WithFixture(async(open,pg)=>
        {
            await using var db=open("__EFMigrationsHistory");await Seed(db);var gate=new BackupMaintenanceGate();await using var host=await ActualHost.OpenAsync();
            var fake=new OfflineSource();var f=Setup(host.Host,db,gate,fake);
            foreach(var status in new[]{StandaloneOfficialTextOutcome.NotConfigured,StandaloneOfficialTextOutcome.AuthExpired,StandaloneOfficialTextOutcome.RateLimited,
                StandaloneOfficialTextOutcome.TemporarilyUnavailable,StandaloneOfficialTextOutcome.NotFound,StandaloneOfficialTextOutcome.Conflict,StandaloneOfficialTextOutcome.Cancelled,StandaloneOfficialTextOutcome.Unknown})
            {
                var before=fake.Searches;fake.SearchReply=new(status,null);var r=await f.Boundary.SearchAsync(Request);
                await Assert.That(r.Outcome==status&&r.Value==null&&fake.Searches==before+1).IsTrue();
            }
            fake.SearchException=new InvalidOperationException(SecretDiagnostic);var unknown=await f.Boundary.SearchAsync(Request);
            await Assert.That(unknown.Outcome==StandaloneOfficialTextOutcome.Unknown&&unknown.Value==null&&!JsonSerializer.Serialize(unknown).Contains(SecretDiagnostic,StringComparison.Ordinal)).IsTrue();fake.SearchException=null;
            foreach(var malformed in new StandaloneOfficialTextSourceResult<StandaloneOfficialTextSourceSearch>?[]{null,new(StandaloneOfficialTextOutcome.Success,null),
                new(StandaloneOfficialTextOutcome.NotFound,new([Row()])),Search(Row(),Row()),Search(Row(source:"foreign")),Search(Row("https://bad.invalid")),
                Search(Row(overview:"https://bad.invalid/path")),Search(Enumerable.Range(1,51).Select(x=>Row(x.ToString())).ToArray())})
            {fake.SearchReply=malformed;var before=fake.Searches;await Assert.That((await f.Boundary.SearchAsync(Request)).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.InvalidResult);await Assert.That(fake.Searches).IsEqualTo(before+1);}
            fake.SearchReply=Search();var empty=await f.Boundary.SearchAsync(Request);await Assert.That(empty.Outcome==StandaloneOfficialTextOutcome.Success&&empty.Value!.Fields.Candidates.Count==0).IsTrue();
            fake.SearchReply=Search(Row());
            foreach(var malformed in new StandaloneOfficialTextSourceResult<StandaloneOfficialTextSourceRow>?[]{null,Detail(Row("43")),Detail(Row(source:"foreign")),Detail(Row(overview:"file:bad"))})
            {var s=await f.Boundary.SearchAsync(Request);fake.DetailReply=malformed;var before=fake.Details;await Assert.That((await f.Boundary.CompareAsync(s.Value!,"42")).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.InvalidResult);await Assert.That(fake.Details).IsEqualTo(before+1);await Assert.That((await f.Boundary.CompareAsync(s.Value!,"42")).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.ContextChanged);await Assert.That(fake.Details).IsEqualTo(before+1);}
            var search=await f.Boundary.SearchAsync(Request);fake.DetailException=new InvalidOperationException(SecretDiagnostic);var failed=await f.Boundary.CompareAsync(search.Value!,"42");
            await Assert.That(failed.Outcome==StandaloneOfficialTextOutcome.Unknown&&failed.Value==null&&!JsonSerializer.Serialize(failed).Contains(SecretDiagnostic,StringComparison.Ordinal)).IsTrue();
            await Assert.That(fake.Details==5&&host.Host.DispatchActivity.ActiveCalls==0&&host.Host.DispatchActivity.HeldResources==0).IsTrue();
        });
    }

    [Test]
    public async Task Actual_epoch_and_authority_recapture_discard_after_probe_or_admitted_call_and_reject_unsearched_detail()
    {
        await WithFixture(async(open,pg)=>
        {
            await using var db=open("__EFMigrationsHistory");await Seed(db);await using var other=open("__EFMigrationsHistory");var gate=new BackupMaintenanceGate();await using var host=await ActualHost.OpenAsync();
            var fake=new OfflineSource();var f=Setup(host.Host,db,gate,fake);
            var stamp=(await f.Epoch.CaptureAsync(Request))!.Stamp;var context=new PluginInvocationContext{InstanceId=stamp.InstanceId,ConfigurationRevision=stamp.ConfigurationRevision};
            await Assert.ThrowsAsync<StandaloneOfficialTextFault>(async()=>{await f.Wire.DetailAsync(new(){Context=context,Source="tmdb",SourceId="42",MediaType="movie",Language="zh-CN"},default);});
            await Assert.That(fake.Probes==0&&fake.Details==0).IsTrue();
            // Explicit configured probe itself is an admitted SDK call, but an
            // epoch change before actual search prevents even the fake search.
            fake.DuringProbe=()=>Mutate(other);var r=await f.Boundary.SearchAsync(Request);
            await Assert.That(r.Outcome==StandaloneOfficialTextOutcome.ContextChanged&&r.Value==null&&fake.Probes==1&&fake.Searches==0).IsTrue();fake.DuringProbe=null;
            fake.DuringSearch=()=>Mutate(other);r=await f.Boundary.SearchAsync(Request);await Assert.That(r.Outcome==StandaloneOfficialTextOutcome.ContextChanged&&r.Value==null&&fake.Searches==1).IsTrue();fake.DuringSearch=null;
            r=await f.Boundary.SearchAsync(Request);await Assert.That(r.Value).IsNotNull();fake.DuringDetail=()=>{f.Auth.Allowed=false;return Task.CompletedTask;};
            var c=await f.Boundary.CompareAsync(r.Value!,"42");await Assert.That(c.Outcome==StandaloneOfficialTextOutcome.ContextChanged&&c.Value==null&&fake.Details==1).IsTrue();
            f.Auth.Allowed=true;fake.DuringDetail=null;await Assert.That((await f.Boundary.CompareAsync(r.Value!,"42")).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.ContextChanged);await Assert.That(fake.Details).IsEqualTo(1);
            r=await f.Boundary.SearchAsync(Request);stamp=(await f.Epoch.CaptureAsync(Request))!.Stamp;context=new(){InstanceId=stamp.InstanceId,ConfigurationRevision=stamp.ConfigurationRevision};
            await Assert.ThrowsAsync<PluginException>(async()=>{await f.Wire.DetailAsync(new(){Context=context,Source="tmdb",SourceId="43",MediaType="movie",Language="zh-CN"},default);});
            await Assert.That(fake.Details).IsEqualTo(1);
            await Assert.That((await f.Boundary.CompareAsync(r.Value!,"42")).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.ContextChanged);
            await Assert.That(fake.Details==1&&host.Host.DispatchActivity.ActiveCalls==0&&host.Host.DispatchActivity.HeldResources==0).IsTrue();
        });
    }
}
