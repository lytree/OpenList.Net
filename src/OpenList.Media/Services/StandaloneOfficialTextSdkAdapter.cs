using OpenList.Media.Domain;
using OpenList.Media.Endpoints;
using OpenList.Media.Providers;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Hosting;
using OpenList.Plugin.Scraper;

namespace OpenList.Media.Services;

// The independent source wire never carries MediaMetadata, credentials, paths,
// images, links, hints, people, arbitrary fields or an artwork method.
internal sealed record StandaloneOfficialTextSourceScope(long LibraryId,long ItemId,long ItemRevision,long PolicyRevision,string Source);
internal sealed record StandaloneOfficialTextSourceQuery(StandaloneOfficialTextSourceScope Scope,string Title,int? Year,string MediaType,string Language);
internal sealed record StandaloneOfficialTextSourceDetailQuery(StandaloneOfficialTextSourceScope Scope,string Id,string MediaType,string Language);
internal sealed record StandaloneOfficialTextSourceRow(string Source,string Id,string Title,string? OriginalTitle,int? Year,string? Overview);
internal sealed record StandaloneOfficialTextSourceSearch(IReadOnlyList<StandaloneOfficialTextSourceRow> Rows);
internal sealed record StandaloneOfficialTextSourceConfiguration(bool Configured,StandaloneOfficialTextOutcome Outcome);
internal sealed record StandaloneOfficialTextSourceResult<T>(StandaloneOfficialTextOutcome Outcome,T? Value) where T:class;
internal interface IStandaloneOfficialTextSource
{
    // Actual provider configuration is an independent explicit probe. An epoch
    // change proof, known plugin descriptor or source name is NOT configured.
    Task<StandaloneOfficialTextSourceConfiguration?> ConfiguredAsync(StandaloneOfficialTextSourceScope scope,CancellationToken ct);
    Task<StandaloneOfficialTextSourceResult<StandaloneOfficialTextSourceSearch>?> SearchAsync(StandaloneOfficialTextSourceQuery query,CancellationToken ct);
    Task<StandaloneOfficialTextSourceResult<StandaloneOfficialTextSourceRow>?> DetailAsync(StandaloneOfficialTextSourceDetailQuery query,CancellationToken ct);
}

// Fixed internal boundary-only failures not represented by PluginErrorKind.
// No arbitrary source exception or source message is attached.
internal sealed class StandaloneOfficialTextFault(StandaloneOfficialTextOutcome outcome):Exception("Independent text SDK operation rejected.")
{
    internal StandaloneOfficialTextOutcome Outcome{get;}=outcome is StandaloneOfficialTextOutcome.InvalidResult or StandaloneOfficialTextOutcome.ContextChanged or StandaloneOfficialTextOutcome.Unknown ? outcome : StandaloneOfficialTextOutcome.InvalidResult;
}

/// <summary>Not registered. The only source supplier is explicit and optional;
/// production must leave it null until a separate real-provider design. A
/// current host and config epoch do not imply authorization or configuration.
/// The actual SDK host initializes and guards the private text-only adapter.</summary>
internal sealed class StandaloneOfficialTextSdkTransport(StandaloneProviderTextRuntime runtime,StandaloneProviderTextRequest scope,
    PluginHost host,StandaloneOfficialTextHostEpochCapture epoch,IStandaloneProviderAuthorityCapture authority,
    IStandaloneOfficialTextSource? source,TimeProvider clock):IStandaloneOfficialTextSdkFixture
{
    private StandaloneProviderTextRequest Scope=>scope;
    private readonly SemaphoreSlim dispatch=new(1,1);
    private StandaloneProviderHostStamp? candidateHost;
    private StandaloneProviderAuthorityStamp? candidateAuthority;
    private HashSet<string>? candidateIds;
    private DateTimeOffset candidateExpiry;
    private long candidateStarted;
    private static readonly TimeSpan CandidateLifetime=TimeSpan.FromMinutes(5);

    public Task<StandaloneOfficialTextFixtureHost?> CaptureAsync(StandaloneProviderTextRequest request,CancellationToken ct)
        => epoch.CaptureAsync(request,ct);

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void Fail(StandaloneOfficialTextOutcome outcome)
    {
        var kind=outcome switch
        {
            StandaloneOfficialTextOutcome.NotConfigured=>PluginErrorKind.NotConfigured,
            StandaloneOfficialTextOutcome.AuthExpired=>PluginErrorKind.AuthExpired,
            StandaloneOfficialTextOutcome.RateLimited=>PluginErrorKind.RateLimited,
            StandaloneOfficialTextOutcome.TemporarilyUnavailable=>PluginErrorKind.TemporarilyUnavailable,
            StandaloneOfficialTextOutcome.NotFound=>PluginErrorKind.NotFound,
            StandaloneOfficialTextOutcome.Conflict=>PluginErrorKind.Conflict,
            StandaloneOfficialTextOutcome.NotSupported=>PluginErrorKind.NotSupported,
            StandaloneOfficialTextOutcome.Cancelled=>PluginErrorKind.Cancelled,
            StandaloneOfficialTextOutcome.InvalidRequest=>PluginErrorKind.InvalidRequest,
            _=>(PluginErrorKind?)null
        };
        if(kind is not null)throw new PluginException(kind.Value,"Independent text SDK operation rejected.",retryable:false);
        throw new StandaloneOfficialTextFault(outcome is StandaloneOfficialTextOutcome.InvalidResult or StandaloneOfficialTextOutcome.ContextChanged or StandaloneOfficialTextOutcome.Unknown
            ?outcome:StandaloneOfficialTextOutcome.InvalidResult);
    }
    private static bool SameContext(PluginInvocationContext context,StandaloneProviderHostStamp stamp)=>
        context.InstanceId==stamp.InstanceId&&context.ConfigurationRevision==stamp.ConfigurationRevision&&context.Settings.Count==0;
    private async Task<StandaloneProviderAuthorityStamp> CurrentAsync(PluginInvocationContext context,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();context.CancellationToken.ThrowIfCancellationRequested();
        // No caller-supplied authority. Independently capture, validate, then
        // exact current actual host proof must agree. No lease across source calls.
        var a=await authority.CaptureCurrentAsync(scope,ct);
        if(!StandaloneOfficialTextSdkBoundary.ValidCurrentAuthority(runtime,scope,a,clock)||a!.Current.Library.ProfileRevision is not >0)Fail(StandaloneOfficialTextOutcome.ContextChanged);
        var h=await epoch.CaptureAsync(scope,ct);
        if(h==null||h.Stamp!=a!.Host||!SameContext(context,h.Stamp)||
            !StandaloneOfficialTextSdkBoundary.MatchesOfficialDescriptor(scope.Source,a.Current.Work.Type,h))Fail(StandaloneOfficialTextOutcome.ContextChanged);
        return a!;
    }
    private async Task<IScraperPlugin> BindAsync(StandaloneProviderAuthorityStamp expected,PluginInvocationContext context,CancellationToken ct)
    {
        if(source==null)Fail(StandaloneOfficialTextOutcome.NotConfigured);
        if(await CurrentAsync(context,ct)!=expected)Fail(StandaloneOfficialTextOutcome.ContextChanged);
        // Trusted host's exact compiled descriptor plus private factory only.
        // Never the original catalog.Bind or full legacy metadata adapter.
        return await host.BindTrustedScraperAsync(OfficialScraperSdkCatalog.ProviderIdFor(scope.Source),
            ()=>new TypedAdapter(this,expected,source!),context,ct);
    }
    private void ClearCandidates(){candidateHost=null;candidateAuthority=null;candidateIds=null;}
    private bool Alive(StandaloneProviderAuthorityStamp current)=>candidateIds!=null&&candidateHost==current.Host&&candidateAuthority==current&&
        clock.GetUtcNow()<candidateExpiry&&clock.GetTimestamp()>=candidateStarted&&clock.GetElapsedTime(candidateStarted)<CandidateLifetime;

    public async Task<ScraperSearchResult?> SearchAsync(ScraperSearchRequest request,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,request.Context.CancellationToken);ct=linked.Token;
        if(!await dispatch.WaitAsync(0,ct))Fail(StandaloneOfficialTextOutcome.ContextChanged);
        try
        {
            ClearCandidates();var a=await CurrentAsync(request.Context,ct);
            var started=clock.GetTimestamp();var expiry=clock.GetUtcNow().Add(CandidateLifetime);
            var sdk=await BindAsync(a,request.Context,ct);var result=await sdk.SearchAsync(request,ct);
            if(await CurrentAsync(request.Context,ct)!=a||clock.GetUtcNow()>=expiry||clock.GetTimestamp()<started||clock.GetElapsedTime(started)>=CandidateLifetime)
                Fail(StandaloneOfficialTextOutcome.ContextChanged);
            candidateIds=result.Candidates.Select(x=>x.SourceId).ToHashSet(StringComparer.Ordinal);candidateHost=a.Host;candidateAuthority=a;candidateExpiry=expiry;candidateStarted=started;
            return result;
        }
        catch{ClearCandidates();throw;}
        finally{dispatch.Release();}
    }
    public async Task<ScraperDetails?> DetailAsync(ScraperDetailsRequest request,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,request.Context.CancellationToken);ct=linked.Token;
        if(!await dispatch.WaitAsync(0,ct))Fail(StandaloneOfficialTextOutcome.ContextChanged);
        try
        {
            var a=await CurrentAsync(request.Context,ct);
            if(!Alive(a))Fail(StandaloneOfficialTextOutcome.ContextChanged);
            if(request.Source!=scope.Source||!candidateIds!.Contains(request.SourceId))Fail(StandaloneOfficialTextOutcome.InvalidRequest);
            var sdk=await BindAsync(a,request.Context,ct);var result=await sdk.GetDetailsAsync(request,ct);
            if(await CurrentAsync(request.Context,ct)!=a||!Alive(a))Fail(StandaloneOfficialTextOutcome.ContextChanged);
            return result;
        }
        catch{ClearCandidates();throw;}
        finally{dispatch.Release();}
    }

    // This SDK implementation cannot exist outside the server-side private
    // trusted binding, and never holds or creates an artwork access object.
    private sealed class TypedAdapter(StandaloneOfficialTextSdkTransport transport,StandaloneProviderAuthorityStamp expected,
        IStandaloneOfficialTextSource source):IScraperPlugin
    {
        private bool initialized;
        private StandaloneOfficialTextSourceScope SourceScope=>new(transport.Scope.LibraryId,transport.Scope.ItemId,
            transport.Scope.ItemRevision,transport.Scope.PolicyRevision,transport.Scope.Source);
        private string Type=>expected.Current.Work.Type==MediaLibraryType.TvShow?"tv":"movie";
        public void Initialize(IPluginEnvironment environment)
        {
            if(initialized||environment.PluginId!=expected.Host.PluginId||environment.PluginVersion!=expected.Host.Version)
                Fail(StandaloneOfficialTextOutcome.ContextChanged);
            initialized=true;
        }
        private async Task CheckAsync(PluginInvocationContext context,CancellationToken ct)
        {
            if(!initialized||await transport.CurrentAsync(context,ct)!=expected)Fail(StandaloneOfficialTextOutcome.ContextChanged);
        }
        private static async Task<T> TypedCall<T>(Func<Task<T>> run)
        {
            try {return await run();}
            catch(OperationCanceledException){Fail(StandaloneOfficialTextOutcome.Cancelled);throw;}
            catch(Exception e) when(e is not OutOfMemoryException){Fail(StandaloneOfficialTextOutcome.Unknown);throw;}
        }
        private async Task ConfigureAsync(PluginInvocationContext context,CancellationToken ct)
        {
            await CheckAsync(context,ct);
            var configured=await TypedCall(()=>source.ConfiguredAsync(SourceScope,ct));
            await CheckAsync(context,ct);
            if(configured==null||configured.Configured!=(configured.Outcome==StandaloneOfficialTextOutcome.Success))Fail(StandaloneOfficialTextOutcome.InvalidResult);
            if(!configured.Configured)Fail(configured.Outcome);
        }
        private static T Unwrap<T>(StandaloneOfficialTextSourceResult<T>? result) where T:class
        {
            if(result==null||result.Outcome==StandaloneOfficialTextOutcome.Success&&result.Value==null||
                result.Outcome!=StandaloneOfficialTextOutcome.Success&&result.Value!=null)Fail(StandaloneOfficialTextOutcome.InvalidResult);
            if(result!.Outcome!=StandaloneOfficialTextOutcome.Success)Fail(result.Outcome);
            return result.Value!;
        }
        private bool Valid(StandaloneOfficialTextSourceRow? row)=>row!=null&&row.Source==expected.Host.Source&&
            StandaloneOfficialTextSdkBoundary.AllowedId(row.Source,row.Id)&&StandaloneOfficialTextSdkBoundary.ValidTitle(row.Title)&&
            StandaloneOfficialTextSdkBoundary.SafeText(row.OriginalTitle,200)&&StandaloneOfficialTextSdkBoundary.Year(row.Year)&&
            StandaloneOfficialTextSdkBoundary.SafeText(row.Overview,4000,true);
        public async Task<ScraperSearchResult> SearchAsync(ScraperSearchRequest request,CancellationToken ct)
        {
            await CheckAsync(request.Context,ct);
            if(request.Title!=expected.Current.Work.Title||request.Year!=expected.Current.Work.Year||request.MediaType!=Type||request.Language!=expected.Policy.Language||
                request.ExternalIds!=null||request.Season!=null||request.Episode!=null)Fail(StandaloneOfficialTextOutcome.InvalidRequest);
            await ConfigureAsync(request.Context,ct);
            var response=await TypedCall(()=>source.SearchAsync(new(SourceScope,request.Title,request.Year,Type,expected.Policy.Language),ct));
            await CheckAsync(request.Context,ct);var rows=Unwrap(response).Rows;
            if(rows==null||rows.Count>50)Fail(StandaloneOfficialTextOutcome.InvalidResult);
            var ids=new HashSet<string>(StringComparer.Ordinal);var output=new List<ScraperCandidate>();
            foreach(var row in rows!)
            {
                if(!Valid(row)||!ids.Add(row.Id))Fail(StandaloneOfficialTextOutcome.InvalidResult);
                output.Add(new(){Source=row.Source,SourceId=row.Id,Title=row.Title,OriginalTitle=row.OriginalTitle,Year=row.Year,Overview=row.Overview});
            }
            return new(){Candidates=output};
        }
        public async Task<ScraperDetails> GetDetailsAsync(ScraperDetailsRequest request,CancellationToken ct)
        {
            await CheckAsync(request.Context,ct);
            if(request.Source!=expected.Host.Source||request.MediaType!=Type||request.Language!=expected.Policy.Language||
                !StandaloneOfficialTextSdkBoundary.AllowedId(request.Source,request.SourceId))Fail(StandaloneOfficialTextOutcome.InvalidRequest);
            await ConfigureAsync(request.Context,ct);
            var response=await TypedCall(()=>source.DetailAsync(new(SourceScope,request.SourceId,Type,expected.Policy.Language),ct));
            await CheckAsync(request.Context,ct);var row=Unwrap(response);
            if(!Valid(row)||row.Id!=request.SourceId)Fail(StandaloneOfficialTextOutcome.InvalidResult);
            var fields=new Dictionary<string,ScraperFieldValue>(StringComparer.Ordinal){["title"]=ScraperFieldValue.FromText(row.Title)};
            if(row.OriginalTitle!=null)fields["originalTitle"]=ScraperFieldValue.FromText(row.OriginalTitle);
            if(row.Year!=null)fields["year"]=ScraperFieldValue.FromInteger(row.Year);
            if(row.Overview!=null)fields["overview"]=ScraperFieldValue.FromText(row.Overview);
            return new(){Source=row.Source,SourceId=row.Id,Fields=fields};
        }
        public Task<ScraperArtworkContent> OpenArtworkAsync(ScraperArtworkRequest request,CancellationToken ct)
        {throw new PluginException(PluginErrorKind.NotSupported,"Independent text adapter has no artwork capability.",retryable:false);}
    }
}
