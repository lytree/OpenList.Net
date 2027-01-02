using System.Security.Cryptography;
using System.Text.Json;
using OpenList.Media.Domain;
using OpenList.Media.Endpoints;
using OpenList.Media.Providers;
using OpenList.Media.Services;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Hosting;
using OpenList.Plugin.Scraper;

namespace OpenList.Tests;

/// <summary>Actual host, compiled official manifest, guarded SDK dispatch; ONLY synthetic
/// server authority/configuration and a private offline SDK implementation. No production
/// adapter, credentials, external settings, registration, provider, database or artwork.</summary>
public sealed class StandaloneOfficialTextSdkHostTests
{
    private const string PluginId = "official.legacy-scraper-tmdb";
    private const string ProviderId = "legacy-scraper-tmdb";
    private const string Diagnostic = "private synthetic diagnostic";
    private static readonly StandaloneProviderTextRequest Request = new(7,9,4,3,"tmdb");
    private static string Digest<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    // Entirely synthetic, independent of any real media setting, plugin key, or credential.
    private sealed class SyntheticScope : IStandaloneProviderAuthorityCapture
    {
        private readonly Guid nonce = Guid.NewGuid();
        private Guid hostGeneration = Guid.NewGuid();
        private long revision = 1;
        private readonly StandaloneProviderAuthorityStamp baseline;
        internal bool Allowed = true;
        internal SyntheticScope()
        {
            var now=DateTimeOffset.UtcNow;
            var policy=new StandaloneProviderPolicySnapshot(7,"confirm_first","[\"tmdb\"]","zh-CN",3);
            var owners=MediaFieldOwners.Serialize(new Dictionary<string,string>{{"title","manual"},{"year","manual"},{"original_title","manual"}});
            var current=new StandaloneManualStamp(new(7,"Synthetic library",MediaLibraryType.Movie,1,"11111111111141118111111111111111",2,now,1),
                new(9,7,4,"Manual title",MediaLibraryType.Movie,null,2024,null,now),owners,2,5,3,Digest(policy.ToPolicy()),3);
            baseline=new(1,new(new string('A',64),new string('B',64),now.UtcDateTime.AddMinutes(-1),now.UtcDateTime.AddHours(1)),
                current,policy,new string('C',64),new string('D',64),new string('7',64),new string('E',64),Stamp(),
                new(true,true,true,true,true,true,true,true),Guid.NewGuid());
        }
        internal StandaloneProviderHostStamp Stamp() => new("tmdb",PluginId,"standalone:"+hostGeneration.ToString("N"),"1.0.0",revision,
            Digest(new { purpose="p2b-synthetic-config",nonce,hostGeneration,revision }));
        internal void AdvanceConfig()=>revision++;
        internal void FreshHost(){hostGeneration=Guid.NewGuid();revision++;}
        public Task<StandaloneProviderAuthorityStamp?> CaptureCurrentAsync(StandaloneProviderTextRequest request,CancellationToken ct)
        {ct.ThrowIfCancellationRequested();return Task.FromResult<StandaloneProviderAuthorityStamp?>(Allowed&&request==Request?baseline with {Host=Stamp()}:null);}
    }

    private sealed class OfflineSdkFixture(PluginHost host,SyntheticScope scope) : IStandaloneOfficialTextSdkFixture
    {
        internal PluginHost Host=host;
        internal int Factories,Initializations,Searches,Details,ArtworkCalls;
        internal Exception? SearchError,DetailError;
        internal bool NullSearch,EmptySearch,NullDetail;
        internal Action? AfterSearch,AfterDetail;
        internal PluginInvocationContext? LastSearch,LastDetail;
        internal StandaloneOfficialTextFixtureHost? Evidence()
        {
            var descriptor=Host.Find(PluginId);
            return descriptor==null?null:new(scope.Stamp(),descriptor);
        }
        public Task<StandaloneOfficialTextFixtureHost?> CaptureAsync(StandaloneProviderTextRequest request,CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(scope.Allowed&&request==Request?Evidence():null);
        }
        private void Validate(PluginInvocationContext context,CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();var e=Evidence();
            if(!scope.Allowed||e==null||!StandaloneOfficialTextSdkBoundary.MatchesOfficialDescriptor("tmdb",MediaLibraryType.Movie,e)||
                context.InstanceId!=e.Stamp.InstanceId||context.ConfigurationRevision!=e.Stamp.ConfigurationRevision||context.Settings.Count!=0)
                throw PluginErrors.InvalidRequest("Synthetic scope or context changed.");
        }
        private Task<IScraperPlugin> BindAsync(PluginInvocationContext context,CancellationToken ct)
        {
            Validate(context,ct);
            // No catalog.Bind, legacy adapter, network client, or provider service.
            return Host.BindTrustedScraperAsync(ProviderId,()=>{Factories++;return new OfflineScraper(this);},context,ct);
        }
        public async Task<ScraperSearchResult?> SearchAsync(ScraperSearchRequest request,CancellationToken ct)
        {
            var sdk=await BindAsync(request.Context,ct);Validate(request.Context,ct);
            return await sdk.SearchAsync(request,ct);
        }
        public async Task<ScraperDetails?> DetailAsync(ScraperDetailsRequest request,CancellationToken ct)
        {
            var sdk=await BindAsync(request.Context,ct);Validate(request.Context,ct);
            if(request.Source!="tmdb"||request.SourceId!="42")throw PluginErrors.InvalidRequest("Synthetic source changed.");
            return await sdk.GetDetailsAsync(request,ct);
        }
        private sealed class OfflineScraper(OfflineSdkFixture fixture):IScraperPlugin
        {
            public void Initialize(IPluginEnvironment env)
            {
                if(env.PluginId!=PluginId||env.PluginVersion!="1.0.0")throw new InvalidOperationException("Wrong synthetic host binding");
                fixture.Initializations++;
            }
            public Task<ScraperSearchResult> SearchAsync(ScraperSearchRequest request,CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();fixture.Searches++;fixture.LastSearch=request.Context;
                if(request.Title!="Manual title"||request.Year!=2024||request.MediaType!="movie"||request.Language!="zh-CN"||
                    request.Season!=null||request.Episode!=null||request.ExternalIds!=null)throw PluginErrors.InvalidRequest("Wrong synthetic query");
                fixture.AfterSearch?.Invoke();if(fixture.SearchError!=null)throw fixture.SearchError;
                if(fixture.NullSearch)return Task.FromResult<ScraperSearchResult>(null!);
                return Task.FromResult(new ScraperSearchResult{Candidates=fixture.EmptySearch?[]:[new(){Source="tmdb",SourceId="42",Title="Candidate title",Overview="Synthetic overview",MatchReason=Diagnostic}]});
            }
            public Task<ScraperDetails> GetDetailsAsync(ScraperDetailsRequest request,CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();fixture.Details++;fixture.LastDetail=request.Context;
                fixture.AfterDetail?.Invoke();if(fixture.DetailError!=null)throw fixture.DetailError;
                if(fixture.NullDetail)return Task.FromResult<ScraperDetails>(null!);
                return Task.FromResult(new ScraperDetails{Source="tmdb",SourceId="42",Fields=new Dictionary<string,ScraperFieldValue>
                { ["title"]=ScraperFieldValue.FromText("Candidate title"),["originalTitle"]=ScraperFieldValue.FromText("Candidate original"),
                  ["year"]=ScraperFieldValue.FromInteger(2026),["overview"]=ScraperFieldValue.FromText("Synthetic overview"),["other"]=ScraperFieldValue.FromText(Diagnostic)}});
            }
            public Task<ScraperArtworkContent> OpenArtworkAsync(ScraperArtworkRequest request,CancellationToken ct)
            { fixture.ArtworkCalls++;throw PluginErrors.NotSupported("Artwork forbidden in P2b synthetic test."); }
        }
    }

    private sealed class HostFixture:IAsyncDisposable
    {
        private readonly string root=Path.GetFullPath(Path.Combine(Path.GetTempPath(),"ol-p2b-sdk-"+Guid.NewGuid().ToString("N")));
        private readonly PluginHostOptions options;
        private readonly PluginStateStore state;
        internal readonly SyntheticScope Scope=new();
        internal PluginHost Host {get;private set;}
        internal OfflineSdkFixture Transport {get;}
        internal StandaloneOfficialTextSdkBoundary Boundary {get;}
        private bool disposed;
        private HostFixture()
        {
            var manifests=OfficialScraperSdkCatalog.Manifests().Where(m=>m.Id==PluginId).ToArray();
            options=new(){DataDirectory=Path.Combine(root,"data"),PreinstalledDirectory=Path.Combine(root,"empty-packages"),SkipExternal=true,TrustedBuiltInManifests=manifests};
            Directory.CreateDirectory(options.PreinstalledDirectory);state=new(options);Host=CreateHost();
            Transport=new(Host,Scope);Boundary=new(new(true,1),Scope,Transport,TimeProvider.System);
        }
        internal static async Task<HostFixture> OpenAsync()
        {
            var f=new HostFixture();try{await f.Host.LoadAsync();return f;}catch{await f.DisposeAsync();throw;}
        }
        private PluginHost CreateHost()=>new(options,state,new PluginSettingsStore(options));
        internal void SetEnabled(bool enabled)
        {
            var installer=new PluginInstaller(Host,state,new PluginReceiptStore(options));
            var preview=installer.PreviewAction(PluginId,enabled?"enable":"disable");
            installer.ConfirmAction(preview.PreviewId,"p2b-synthetic-"+Guid.NewGuid().ToString("N"));
        }
        internal async Task RestartAsync()
        {
            await Host.DisposeAsync();Scope.FreshHost();Host=CreateHost();Transport.Host=Host;await Host.LoadAsync();
        }
        internal long Completed=>Host.Find(PluginId)!.CompletedDispatchCount;
        internal long Failed=>Host.Find(PluginId)!.FailedDispatchCount;
        public async ValueTask DisposeAsync()
        {
            if(disposed)return;disposed=true;await Host.DisposeAsync();
            var temp=Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);
            if(Path.GetDirectoryName(root)==temp&&Path.GetFileName(root).StartsWith("ol-p2b-sdk-",StringComparison.Ordinal)&&Directory.Exists(root))Directory.Delete(root,true);
        }
    }

    [Test]
    public async Task Actual_compiled_host_guard_dispatches_only_explicit_synthetic_text_and_preserves_manual_fields()
    {
        await using var f=await HostFixture.OpenAsync();var t=f.Transport;var d=f.Host.Find(PluginId)!;
        await Assert.That(f.Host.Describe().Count).IsEqualTo(1);await Assert.That(d.Official&&d.Source=="builtin"&&d.Status==PluginRuntimeStatus.Loaded&&d.DispatchAvailable).IsTrue();
        await Assert.That(StandaloneOfficialTextSdkBoundary.MatchesOfficialDescriptor("tmdb",MediaLibraryType.Movie,t.Evidence())).IsTrue();
        var s=await f.Boundary.SearchAsync(Request);await Assert.That(s.Outcome).IsEqualTo(StandaloneOfficialTextOutcome.Success);
        await Assert.That((await f.Boundary.CompareAsync(s.Value!,"43")).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.InvalidSelection);
        var c=await f.Boundary.CompareAsync(s.Value!,"42");await Assert.That(c.Outcome).IsEqualTo(StandaloneOfficialTextOutcome.Success);
        await Assert.That(c.Value!.Fields.AvailableFields.SequenceEqual(new[]{"overview"})).IsTrue();
        await Assert.That((await f.Boundary.ConfirmFieldsAsync(c.Value,["title"])).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.InvalidSelection);
        var r=await f.Boundary.ConfirmFieldsAsync(c.Value,["overview"]);await Assert.That(r.Outcome).IsEqualTo(StandaloneOfficialTextOutcome.Success);
        await Assert.That(r.Value!.Fields.Title=="Manual title"&&r.Value.Fields.Year==2024&&r.Value.Fields.OriginalTitle==null&&r.Value.Fields.Overview=="Synthetic overview"&&r.Value.ChangedFields.SequenceEqual(new[]{"overview"})).IsTrue();
        await Assert.That(JsonSerializer.Serialize(r.Value).Contains(Diagnostic,StringComparison.Ordinal)).IsFalse();
        await Assert.That((await f.Boundary.ConfirmFieldsAsync(c.Value,["overview"])).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.InvalidSelection);
        await Assert.That(t.Factories==3&&t.Initializations==3&&t.Searches==1&&t.Details==2&&t.ArtworkCalls==0).IsTrue();
        await Assert.That(f.Completed).IsEqualTo(6L);await Assert.That(f.Failed).IsEqualTo(0L);
        await Assert.That(t.LastSearch!.Settings.Count==0&&t.LastDetail!.Settings.Count==0&&t.LastSearch.InstanceId==f.Scope.Stamp().InstanceId&&t.LastDetail.ConfigurationRevision==f.Scope.Stamp().ConfigurationRevision).IsTrue();
        await Assert.That((await f.Scope.CaptureCurrentAsync(Request,default))!.Current.Work.Overview).IsNull();
        await Assert.That(f.Host.DispatchActivity.ActiveCalls==0&&f.Host.DispatchActivity.HeldResources==0).IsTrue();
    }

    [Test]
    public async Task Actual_host_disable_drain_and_restart_do_not_reactivate_old_plan_or_dispatch_closed_scope()
    {
        await using var f=await HostFixture.OpenAsync();var t=f.Transport;
        var closed=new StandaloneOfficialTextSdkBoundary(new(false,0),f.Scope,t,TimeProvider.System);
        await Assert.That((await closed.SearchAsync(Request)).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.Closed);
        await Assert.That((await f.Boundary.SearchAsync(Request with {ItemId=99})).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.ContextChanged);
        f.Scope.Allowed=false;await Assert.That((await f.Boundary.SearchAsync(Request)).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.ContextChanged);f.Scope.Allowed=true;
        var invalidFactories=0;
        foreach(var invalidContext in new PluginInvocationContext[]{new(){InstanceId="",ConfigurationRevision=1},new(){InstanceId="synthetic",ConfigurationRevision=0},
            new(){InstanceId="synthetic",ConfigurationRevision=1,Settings=new Dictionary<string,string?>{{"synthetic-forbidden-setting","not-a-secret"}}}})
            await Assert.ThrowsAsync<PluginException>(async()=>{await f.Host.BindTrustedScraperAsync(ProviderId,()=>{invalidFactories++;return new RejectOnInvocationScraper();},invalidContext);});
        await Assert.That(invalidFactories).IsEqualTo(0);
        await Assert.ThrowsAsync<PluginException>(async()=>{await t.SearchAsync(new(){Context=new(){InstanceId="foreign",ConfigurationRevision=1}},default);});
        await Assert.That(t.Factories).IsEqualTo(0);
        using(var drain=await f.Host.TryBeginDispatchDrainAsync(TimeSpan.FromSeconds(1)))
        {
            await Assert.That(drain).IsNotNull();await Assert.That(f.Host.DispatchActivity.AdmissionClosed).IsTrue();
            await Assert.That((await f.Boundary.SearchAsync(Request)).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.ContextChanged);
            await Assert.That(t.Factories).IsEqualTo(0);
        }
        var s=await f.Boundary.SearchAsync(Request);await Assert.That(s.Value).IsNotNull();var old=s.Value!;
        // Retained SDK reference acquired by host only, for verifying the old host's guarded admission.
        var ctx=new PluginInvocationContext{InstanceId=f.Scope.Stamp().InstanceId,ConfigurationRevision=f.Scope.Stamp().ConfigurationRevision};
        var oldSdk=await f.Host.BindTrustedScraperAsync(ProviderId,()=>new RejectOnInvocationScraper(),ctx);
        var before=t.Factories;f.SetEnabled(false);await Assert.That(f.Host.Find(PluginId)!.DispatchAvailable).IsFalse();
        await Assert.ThrowsAsync<PluginException>(async()=>{await oldSdk.SearchAsync(new(){Context=ctx},default);});
        await Assert.That((await f.Boundary.SearchAsync(Request)).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.ContextChanged);
        f.SetEnabled(true);await Assert.That(f.Host.Find(PluginId)!.DispatchAvailable).IsFalse();
        await Assert.That((await f.Boundary.SearchAsync(Request)).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.ContextChanged);
        await Assert.That(t.Factories).IsEqualTo(before);
        await f.RestartAsync();await Assert.That(f.Host.Find(PluginId)!.DispatchAvailable).IsTrue();
        await Assert.ThrowsAsync<PluginException>(async()=>{await oldSdk.SearchAsync(new(){Context=ctx},default);});
        await Assert.That((await f.Boundary.CompareAsync(old,"42")).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.ContextChanged);
        await Assert.That(t.Factories).IsEqualTo(before);await Assert.That((await f.Boundary.SearchAsync(Request)).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.Success);
        await Assert.That(t.ArtworkCalls==0&&f.Host.DispatchActivity.ActiveCalls==0&&f.Host.DispatchActivity.HeldResources==0).IsTrue();
    }
    private sealed class RejectOnInvocationScraper:IScraperPlugin
    {
        public Task<ScraperSearchResult> SearchAsync(ScraperSearchRequest r,CancellationToken ct)=>throw new InvalidOperationException("Old guarded reference must not invoke implementation");
        public Task<ScraperDetails> GetDetailsAsync(ScraperDetailsRequest r,CancellationToken ct)=>throw new InvalidOperationException("Unexpected detail");
        public Task<ScraperArtworkContent> OpenArtworkAsync(ScraperArtworkRequest r,CancellationToken ct)=>throw new InvalidOperationException("Unexpected artwork");
    }

    [Test]
    public async Task Actual_admitted_result_is_discarded_after_config_change_or_disable_without_retry()
    {
        await using var f=await HostFixture.OpenAsync();var t=f.Transport;
        t.AfterSearch=f.Scope.AdvanceConfig;var s=await f.Boundary.SearchAsync(Request);
        await Assert.That(s.Outcome==StandaloneOfficialTextOutcome.ContextChanged&&s.Value==null&&t.Searches==1&&t.Factories==1&&f.Completed==2).IsTrue();
        t.AfterSearch=null;s=await f.Boundary.SearchAsync(Request);await Assert.That(s.Value).IsNotNull();
        t.AfterDetail=f.Scope.AdvanceConfig;var c=await f.Boundary.CompareAsync(s.Value!,"42");
        await Assert.That(c.Outcome==StandaloneOfficialTextOutcome.ContextChanged&&c.Value==null&&t.Details==1&&t.Factories==3).IsTrue();
        t.AfterDetail=null;await Assert.That((await f.Boundary.CompareAsync(s.Value!,"42")).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.ContextChanged);
        await Assert.That(t.Details).IsEqualTo(1);
        // The actual host locks admission, permits an already admitted call to return,
        // then P2a independently rechecks the live descriptor and discards that result.
        s=await f.Boundary.SearchAsync(Request);await Assert.That(s.Value).IsNotNull();
        t.AfterDetail=()=>f.SetEnabled(false);c=await f.Boundary.CompareAsync(s.Value!,"42");
        await Assert.That(c.Outcome==StandaloneOfficialTextOutcome.ContextChanged&&c.Value==null&&t.Details==2).IsTrue();
        await Assert.That(f.Host.Find(PluginId)!.DispatchAvailable).IsFalse();
        await Assert.That((await f.Boundary.CompareAsync(s.Value!,"42")).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.ContextChanged);
        await Assert.That(t.Details==2&&t.Factories==5&&t.ArtworkCalls==0&&f.Completed==10&&f.Host.DispatchActivity.ActiveCalls==0).IsTrue();
    }

    [Test]
    public async Task Actual_guarded_typed_failures_null_and_empty_keep_distinct_fixed_outcomes_and_never_retry()
    {
        await using var f=await HostFixture.OpenAsync();var t=f.Transport;
        var failures=new (Exception Error,StandaloneOfficialTextOutcome Expected)[]{
            (PluginErrors.NotConfigured(Diagnostic),StandaloneOfficialTextOutcome.NotConfigured),
            (PluginErrors.AuthExpired(Diagnostic),StandaloneOfficialTextOutcome.AuthExpired),
            (PluginErrors.RateLimited(Diagnostic),StandaloneOfficialTextOutcome.RateLimited),
            (PluginErrors.Unavailable(Diagnostic),StandaloneOfficialTextOutcome.TemporarilyUnavailable),
            (PluginErrors.NotFound(Diagnostic),StandaloneOfficialTextOutcome.NotFound),
            (PluginErrors.Conflict(Diagnostic),StandaloneOfficialTextOutcome.Conflict),
            (PluginErrors.InvalidRequest(Diagnostic),StandaloneOfficialTextOutcome.InvalidRequest),
            (PluginErrors.NotSupported(Diagnostic),StandaloneOfficialTextOutcome.NotSupported),
            (PluginErrors.Cancelled(Diagnostic),StandaloneOfficialTextOutcome.Cancelled),
            (new InvalidOperationException(Diagnostic),StandaloneOfficialTextOutcome.Unknown)};
        foreach(var failure in failures)
        {
            var calls=t.Searches;var failed=f.Failed;t.SearchError=failure.Error;
            var r=await f.Boundary.SearchAsync(Request);
            await Assert.That(r.Outcome==failure.Expected&&r.Value==null&&t.Searches==calls+1&&f.Failed==failed+1&&!JsonSerializer.Serialize(r).Contains(Diagnostic,StringComparison.Ordinal)).IsTrue();
        }
        t.SearchError=null;t.NullSearch=true;
        await Assert.That((await f.Boundary.SearchAsync(Request)).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.InvalidResult);
        t.NullSearch=false;t.EmptySearch=true;var s=await f.Boundary.SearchAsync(Request);
        await Assert.That(s.Outcome==StandaloneOfficialTextOutcome.Success&&s.Value!.Fields.Candidates.Count==0).IsTrue();
        t.EmptySearch=false;s=await f.Boundary.SearchAsync(Request);t.DetailError=PluginErrors.RateLimited(Diagnostic);
        var c=await f.Boundary.CompareAsync(s.Value!,"42");await Assert.That(c.Outcome==StandaloneOfficialTextOutcome.RateLimited&&c.Value==null&&t.Details==1).IsTrue();
        await Assert.That((await f.Boundary.CompareAsync(s.Value!,"42")).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.ContextChanged);
        t.DetailError=null;t.NullDetail=true;s=await f.Boundary.SearchAsync(Request);
        await Assert.That((await f.Boundary.CompareAsync(s.Value!,"42")).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.InvalidResult);
        await Assert.That(t.Searches==failures.Length+4&&t.Details==2&&f.Failed==failures.Length+1&&t.Factories==t.Searches+t.Details&&t.ArtworkCalls==0&&f.Host.DispatchActivity.ActiveCalls==0&&f.Host.DispatchActivity.HeldResources==0).IsTrue();
    }
}
