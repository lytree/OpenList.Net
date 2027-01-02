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

public sealed class StandaloneOfficialTextSdkBoundaryTests
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = new(2027,1,2,0,0,0,TimeSpan.Zero);
        internal long Stamp;
        public override DateTimeOffset GetUtcNow()=>Now;
        public override long GetTimestamp()=>Stamp;
        public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
        internal void Advance(TimeSpan by){Now+=by;Stamp+=by.Ticks;}
    }
    private sealed class Capture(StandaloneProviderAuthorityStamp a) : IStandaloneProviderAuthorityCapture
    {
        internal StandaloneProviderAuthorityStamp? Current=a;
        internal int Calls;
        public Task<StandaloneProviderAuthorityStamp?> CaptureCurrentAsync(StandaloneProviderTextRequest request,CancellationToken ct)
        {ct.ThrowIfCancellationRequested();Calls++;return Task.FromResult(Current);}
    }
    private sealed class Fixture(StandaloneOfficialTextFixtureHost h) : IStandaloneOfficialTextSdkFixture
    {
        internal StandaloneOfficialTextFixtureHost? Host=h;
        internal int Captures, Searches, Details;
        internal ScraperSearchRequest? LastSearch;
        internal ScraperDetailsRequest? LastDetail;
        internal Action? AfterSearch,AfterDetail;
        internal Exception? SearchError,DetailError;
        internal ScraperSearchResult? SearchResult=new(){Candidates=[Candidate("42"),Candidate("43")]};
        internal ScraperDetails? DetailResult=Detail();
        public Task<StandaloneOfficialTextFixtureHost?> CaptureAsync(StandaloneProviderTextRequest request,CancellationToken ct)
        {ct.ThrowIfCancellationRequested();Captures++;return Task.FromResult(Host);}
        public Task<ScraperSearchResult?> SearchAsync(ScraperSearchRequest request,CancellationToken ct)
        {ct.ThrowIfCancellationRequested();Searches++;LastSearch=request;AfterSearch?.Invoke();if(SearchError!=null)throw SearchError;return Task.FromResult(SearchResult);}
        public Task<ScraperDetails?> DetailAsync(ScraperDetailsRequest request,CancellationToken ct)
        {ct.ThrowIfCancellationRequested();Details++;LastDetail=request;AfterDetail?.Invoke();if(DetailError!=null)throw DetailError;return Task.FromResult(DetailResult);}
    }
    private static string Digest<T>(T value)=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    private static StandaloneProviderAuthorityStamp Authority(Clock clock)
    {
        var policy=new StandaloneProviderPolicySnapshot(7,"confirm_first","[\"tmdb\"]","zh-CN",3);
        var owners=MediaFieldOwners.Serialize(new Dictionary<string,string>{{"title","manual"},{"year","manual"},{"original_title","manual"}});
        var current=new StandaloneManualStamp(new(7,"Synthetic library",MediaLibraryType.Movie,1,"11111111111141118111111111111111",2,clock.Now,1),
            new(9,7,4,"Manual title",MediaLibraryType.Movie,null,2024,null,clock.Now),owners,2,5,3,Digest(policy.ToPolicy()),3);
        return new(1,new(new string('A',64),new string('B',64),clock.Now.UtcDateTime.AddMinutes(-1),clock.Now.UtcDateTime.AddHours(1)),
            current,policy,new string('C',64),new string('D',64),new string('7',64),new string('E',64),
            new("tmdb","official.legacy-scraper-tmdb","standalone:22222222222242228222222222222222","1.0.0",8,new string('F',64)),
            new(true,true,true,true,true,true,true,true),Guid.Parse("33333333-3333-4333-8333-333333333333"));
    }
    // Exact real compiled manifest shape, but descriptor/config state only
    // synthetic values. No PluginHost, credentials, real provider or network.
    private static PluginDescriptor Descriptor(bool official=true,bool enabled=true,bool dispatch=true,
        string active="1.0.0",string source="builtin",PluginRuntimeStatus state=PluginRuntimeStatus.Loaded,
        bool quiesced=false,string? pending=null,string? provider=null,bool capabilityDispatch=true,bool capabilityImplemented=true)
    {
        var m=OfficialScraperSdkCatalog.Manifests().Single(x=>x.Id=="official.legacy-scraper-tmdb");var c=m.Capabilities.Single();
        return new(){Id=m.Id,Official=official,Source=source,Version=m.Version,ActiveVersion=active,Enabled=enabled,Status=state,
            DispatchAvailable=dispatch,DispatchQuiesced=quiesced,PendingVersion=pending,SdkRange=m.SdkRange,TargetFramework=m.TargetFramework,
            RuntimeIds=m.RuntimeIds,LegacyAliases=m.LegacyAliases??[],Settings=[],Capabilities=[new(){Type=c.Type,ProviderId=provider??c.ProviderId,
                ContractVersion=c.ContractVersion,ConfigSchemaVersion=c.ConfigSchemaVersion,Implemented=capabilityImplemented,DispatchAvailable=capabilityDispatch}]};
    }
    private static ScraperCandidate Candidate(string id,string source="tmdb")=>new(){Source=source,SourceId=id,Title="Candidate title",
        OriginalTitle="Candidate original",Year=2026,Overview="Synthetic overview",MatchReason="not-projected",Confidence=.8};
    private static ScraperDetails Detail(string id="42",string source="tmdb",IReadOnlyDictionary<string,ScraperFieldValue>? fields=null,
        IReadOnlyList<ScraperArtworkDescriptor>? artwork=null)=>new(){Source=source,SourceId=id,Fields=fields??new Dictionary<string,ScraperFieldValue>
        { ["title"]=ScraperFieldValue.FromText("Candidate title"), ["originalTitle"]=ScraperFieldValue.FromText("Candidate original"),
          ["year"]=ScraperFieldValue.FromInteger(2026),["overview"]=ScraperFieldValue.FromText("Synthetic overview"),
          ["other"]=ScraperFieldValue.FromText("not-projected") },Artworks=artwork};
    private static readonly StandaloneProviderTextRequest Request=new(7,9,4,3,"tmdb");
    private static (Clock Clock,Capture Capture,Fixture Fixture,StandaloneOfficialTextSdkBoundary Boundary) Setup(bool enabled=true)
    {
        var clock=new Clock();var a=Authority(clock);var cap=new Capture(a);var fixture=new Fixture(new(a.Host,Descriptor()));
        return (clock,cap,fixture,new(new(enabled,enabled?1:0),cap,fixture,clock));
    }

    [Test]
    public async Task Official_fake_wire_search_compare_confirm_projects_only_safe_fields_and_preserves_manual_clear()
    {
        var (clock,cap,fixture,boundary)=Setup();
        var search=await boundary.SearchAsync(Request);await Assert.That(search.Outcome).IsEqualTo(StandaloneOfficialTextOutcome.Success);
        await Assert.That(search.Value).IsNotNull();await Assert.That(fixture.Searches).IsEqualTo(1);
        var sent=fixture.LastSearch!;
        await Assert.That(sent.Context.InstanceId==cap.Current!.Host.InstanceId && sent.Context.ConfigurationRevision==cap.Current.Host.ConfigurationRevision &&
            sent.Context.Settings.Count==0 && sent.Title=="Manual title" && sent.Year==2024 && sent.MediaType=="movie" && sent.Language=="zh-CN" &&
            sent.ExternalIds==null && sent.Season==null && sent.Episode==null).IsTrue();
        await Assert.That(search.Value!.Fields.Candidates.Count).IsEqualTo(2);
        await Assert.That(await boundary.CompareAsync(search.Value,"../outside")).IsEqualTo(new StandaloneOfficialTextResult<StandaloneOfficialTextSdkBoundary.ComparisonPlan>(StandaloneOfficialTextOutcome.InvalidSelection,null));
        await Assert.That(fixture.Details).IsEqualTo(0);
        var compare=await boundary.CompareAsync(search.Value,"42");await Assert.That(compare.Value).IsNotNull();
        await Assert.That(string.Join(",",compare.Value!.Fields.AvailableFields)).IsEqualTo("overview");
        await Assert.That(string.Join(",",compare.Value.Fields.ProtectedFields)).IsEqualTo("title,original_title,year");
        await Assert.That(fixture.LastDetail!.Context.Settings.Count==0 && fixture.LastDetail.Source=="tmdb" && fixture.LastDetail.SourceId=="42").IsTrue();
        var forbidden=await boundary.ConfirmFieldsAsync(compare.Value,["title"]);await Assert.That(forbidden.Outcome).IsEqualTo(StandaloneOfficialTextOutcome.InvalidSelection);
        await Assert.That((await boundary.ConfirmFieldsAsync(compare.Value,["overview","overview"])).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.InvalidSelection);
        await Assert.That(fixture.Details).IsEqualTo(1);
        var result=await boundary.ConfirmFieldsAsync(compare.Value,["overview"]);await Assert.That(result.Outcome).IsEqualTo(StandaloneOfficialTextOutcome.Success);
        await Assert.That(result.Value!.Fields.Title=="Manual title" && result.Value.Fields.Year==2024 && result.Value.Fields.OriginalTitle==null &&
            result.Value.Fields.Overview=="Synthetic overview" && result.Value.ChangedFields.SequenceEqual(new[]{"overview"})).IsTrue();
        await Assert.That(JsonSerializer.Serialize(result.Value).Contains("not-projected",StringComparison.Ordinal)).IsFalse();
        await Assert.That((await boundary.ConfirmFieldsAsync(compare.Value,["overview"])).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.InvalidSelection);
        await Assert.That((await boundary.CompareAsync(search.Value!,"43")).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.ContextChanged);
        await Assert.That(fixture.Details).IsEqualTo(2);await Assert.That(cap.Current!.Current.Work.Overview).IsNull();
        await Assert.That(typeof(IStandaloneOfficialTextSdkFixture).GetMethods().Select(x=>x.Name).Order().SequenceEqual(new[]{"CaptureAsync","DetailAsync","SearchAsync"})).IsTrue();
    }

    [Test]
    public async Task Exact_manifest_descriptor_and_closed_or_stale_scope_fail_before_fake_dispatch()
    {
        var (_,closed,fake,disabled)=Setup(false);await Assert.That((await disabled.SearchAsync(Request)).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.Closed);
        await Assert.That(closed.Calls+fake.Captures+fake.Searches).IsEqualTo(0);
        var (_,cap,fixture,boundary)=Setup();var good=fixture.Host!;
        foreach(var d in new[]{Descriptor(official:false),Descriptor(enabled:false),Descriptor(dispatch:false),Descriptor(active:"2.0.0"),
            Descriptor(source:"external"),Descriptor(state:PluginRuntimeStatus.PendingRestart),Descriptor(quiesced:true),Descriptor(pending:"2.0.0"),
            Descriptor(provider:"foreign"),Descriptor(capabilityDispatch:false),Descriptor(capabilityImplemented:false)})
        {
            fixture.Host=good with {Descriptor=d};await Assert.That((await boundary.SearchAsync(Request)).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.ContextChanged);
        }
        fixture.Host=good with {Stamp=good.Stamp with {ConfigurationRevision=9}};
        await Assert.That((await boundary.SearchAsync(Request)).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.ContextChanged);
        fixture.Host=good;var auth=cap.Current!;cap.Current=auth with {Evidence=auth.Evidence with {PrivateUnprotectedOwner=false}};
        await Assert.That((await boundary.SearchAsync(Request)).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.ContextChanged);
        cap.Current=auth;await Assert.That((await boundary.SearchAsync(Request with {ItemRevision=3})).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.ContextChanged);
        await Assert.That(fixture.Searches+fixture.Details).IsEqualTo(0);
    }

    [Test]
    public async Task Reject_duplicates_foreign_ids_and_malformed_sdk_details_never_open_artwork()
    {
        var (_,cap,fixture,boundary)=Setup();
        foreach(var rows in new[]{new[]{Candidate("42"),Candidate("42")},new[]{Candidate("42","code")},new[]{Candidate("https://bad.invalid")},
            Enumerable.Range(1,51).Select(x=>Candidate(x.ToString())).ToArray()})
        {
            fixture.SearchResult=new(){Candidates=rows};await Assert.That((await boundary.SearchAsync(Request)).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.InvalidResult);
        }
        fixture.SearchResult=new(){Candidates=[Candidate("42")]};
        var bad=new ScraperDetails?[]{null,Detail("43"),Detail(source:"code"),Detail(artwork:[new(){Id="synthetic-ticket",Kind="poster"}]),
            Detail(fields:new Dictionary<string,ScraperFieldValue>{{"title",ScraperFieldValue.FromText("Candidate title")},{"year",ScraperFieldValue.FromNumber(2026)}}),
            Detail(fields:new Dictionary<string,ScraperFieldValue>{{"Title",ScraperFieldValue.FromText("Candidate title")}}),
            Detail(fields:new Dictionary<string,ScraperFieldValue>{{"title",ScraperFieldValue.FromText("Candidate title")},{"overview",ScraperFieldValue.FromText("https://synthetic.invalid/opaque")}})};
        foreach(var row in bad)
        {
            var search=await boundary.SearchAsync(Request);await Assert.That(search.Value).IsNotNull();fixture.DetailResult=row;
            await Assert.That((await boundary.CompareAsync(search.Value!,"42")).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.InvalidResult);
        }
        await Assert.That(fixture.Details).IsEqualTo(bad.Length);await Assert.That(cap.Current!.Current.Work.Overview).IsNull();
    }

    [Test]
    public async Task Distinct_typed_failures_and_null_are_never_relabelled_or_retried()
    {
        var (_,_,fixture,boundary)=Setup();
        var failures=new (Exception Error,StandaloneOfficialTextOutcome Expected)[]{
            (PluginErrors.NotConfigured("synthetic"),StandaloneOfficialTextOutcome.NotConfigured),
            (PluginErrors.AuthExpired("synthetic"),StandaloneOfficialTextOutcome.AuthExpired),
            (PluginErrors.RateLimited("synthetic"),StandaloneOfficialTextOutcome.RateLimited),
            (PluginErrors.Unavailable("synthetic"),StandaloneOfficialTextOutcome.TemporarilyUnavailable),
            (PluginErrors.NotFound("synthetic"),StandaloneOfficialTextOutcome.NotFound),
            (PluginErrors.Conflict("synthetic"),StandaloneOfficialTextOutcome.Conflict),
            (PluginErrors.InvalidRequest("synthetic"),StandaloneOfficialTextOutcome.InvalidRequest),
            (PluginErrors.NotSupported("synthetic"),StandaloneOfficialTextOutcome.NotSupported),
            (PluginErrors.Cancelled(),StandaloneOfficialTextOutcome.Cancelled),
            (new InvalidOperationException("synthetic diagnostic must not leak"),StandaloneOfficialTextOutcome.Unknown)};
        foreach(var f in failures)
        {
            int calls=fixture.Searches;fixture.SearchError=f.Error;var r=await boundary.SearchAsync(Request);
            await Assert.That(r.Outcome==f.Expected && r.Value==null && fixture.Searches==calls+1).IsTrue();
        }
        fixture.SearchError=null;fixture.SearchResult=null;await Assert.That((await boundary.SearchAsync(Request)).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.InvalidResult);
        fixture.SearchResult=new(){Candidates=[]};var empty=await boundary.SearchAsync(Request);await Assert.That(empty.Outcome).IsEqualTo(StandaloneOfficialTextOutcome.Success);
        await Assert.That(empty.Value!.Fields.Candidates.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Recapture_changes_and_expiry_discard_fake_results_without_revival_or_second_confirm()
    {
        var (clock,cap,fixture,boundary)=Setup();var a=cap.Current!;var host=fixture.Host!;
        fixture.AfterSearch=()=>fixture.Host=host with {Descriptor=Descriptor(dispatch:false)};
        await Assert.That((await boundary.SearchAsync(Request)).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.ContextChanged);
        fixture.AfterSearch=null;fixture.Host=host;var search=await boundary.SearchAsync(Request);await Assert.That(search.Value).IsNotNull();
        fixture.AfterDetail=()=>cap.Current=a with {RestoreGeneration=Guid.NewGuid()};
        await Assert.That((await boundary.CompareAsync(search.Value!,"42")).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.ContextChanged);
        cap.Current=a;fixture.AfterDetail=null;var details=fixture.Details;
        await Assert.That((await boundary.CompareAsync(search.Value!,"42")).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.ContextChanged);
        await Assert.That(fixture.Details).IsEqualTo(details);
        var fresh=await boundary.SearchAsync(Request);var comparison=await boundary.CompareAsync(fresh.Value!,"42");await Assert.That(comparison.Value).IsNotNull();
        clock.Advance(TimeSpan.FromMinutes(5));details=fixture.Details;
        await Assert.That((await boundary.ConfirmFieldsAsync(comparison.Value!,["overview"])).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.ContextChanged);
        await Assert.That(fixture.Details).IsEqualTo(details);await Assert.That((await boundary.ConfirmFieldsAsync(comparison.Value!,["overview"])).Outcome).IsEqualTo(StandaloneOfficialTextOutcome.InvalidSelection);
    }
}
