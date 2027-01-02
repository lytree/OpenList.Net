using System.Globalization;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Endpoints;
using OpenList.Media.Providers;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Hosting;
using OpenList.Plugin.Scraper;

namespace OpenList.Media.Services;

// P2a only: an isolated synthetic SDK wire boundary. Not registered, not an
// IStandaloneProviderTextTransport or production resolver. It cannot bind an
// official plugin, access settings, obtain a stream or mutate a work. The
// fixture-only configuration stamp is NOT a credential/configuration authority.
internal enum StandaloneOfficialTextOutcome
{
    Success, Closed, ContextChanged, InvalidSelection, InvalidResult, NotConfigured,
    AuthExpired, RateLimited, TemporarilyUnavailable, NotFound, Conflict, NotSupported,
    Cancelled, InvalidRequest, Unknown
}
internal sealed record StandaloneOfficialTextResult<T>(StandaloneOfficialTextOutcome Outcome, T? Value) where T : class;
internal sealed record StandaloneOfficialTextFixtureHost(StandaloneProviderHostStamp Stamp, PluginDescriptor Descriptor);
internal interface IStandaloneOfficialTextSdkFixture
{
    Task<StandaloneOfficialTextFixtureHost?> CaptureAsync(StandaloneProviderTextRequest request, CancellationToken ct);
    Task<ScraperSearchResult?> SearchAsync(ScraperSearchRequest request, CancellationToken ct);
    Task<ScraperDetails?> DetailAsync(ScraperDetailsRequest request, CancellationToken ct);
}

internal sealed class StandaloneOfficialTextSdkBoundary(StandaloneProviderTextRuntime runtime,
    IStandaloneProviderAuthorityCapture capture, IStandaloneOfficialTextSdkFixture fixture, TimeProvider clock)
{
    private readonly object owner = new();
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private sealed record Current(StandaloneProviderAuthorityStamp Authority);
    internal sealed class SearchPlan(object marker, StandaloneProviderTextRequest request, StandaloneProviderAuthorityStamp authority,
        StandaloneProviderFieldSearch fields, DateTimeOffset expiry, long started)
    {
        private int invalid;
        internal StandaloneProviderTextRequest Request { get; } = request;
        internal StandaloneProviderAuthorityStamp Authority { get; } = authority;
        internal StandaloneProviderFieldSearch Fields { get; } = fields;
        internal DateTimeOffset Expiry { get; } = expiry;
        internal long Started { get; } = started;
        internal bool Belongs(object candidate) => ReferenceEquals(marker, candidate);
        internal bool Active => Volatile.Read(ref invalid) == 0;
        internal void Invalidate() => Interlocked.Exchange(ref invalid, 1);
    }
    internal sealed class ComparisonPlan(object marker, SearchPlan search, StandaloneProviderFieldPreview fields)
    {
        private int consumed;
        internal SearchPlan Search { get; } = search;
        internal StandaloneProviderFieldPreview Fields { get; } = fields;
        internal bool Belongs(object candidate) => ReferenceEquals(marker, candidate);
        internal bool TryConsume() => Interlocked.Exchange(ref consumed, 1) == 0;
    }
    private bool Enabled => runtime.IsolatedEnabled && runtime.AdminUserId > 0;
    private static StandaloneOfficialTextResult<T> Fail<T>(StandaloneOfficialTextOutcome status) where T : class => new(status, null);
    private static StandaloneOfficialTextResult<T> Ok<T>(T value) where T : class => new(StandaloneOfficialTextOutcome.Success,value);
    private static bool Digest(string? value) => MediaRootCoverageProof.ValidDigest(value);

    // Match the exact host-compiled manifest shape. A descriptor or fake
    // configuration stamp is never sufficient without independently recaptured
    // current standalone authority; nothing here confers a production binding.
    internal static bool MatchesOfficialDescriptor(string source, MediaLibraryType workType, StandaloneOfficialTextFixtureHost? evidence)
    {
        if (evidence == null || !StandaloneProviderTextPipeline.HostMatches(source, workType, evidence.Stamp)) return false;
        var manifest = OfficialScraperSdkCatalog.Manifests().SingleOrDefault(m => m.Id == evidence.Stamp.PluginId);
        var d = evidence.Descriptor;
        if (manifest == null || manifest.Capabilities.Count != 1 || d == null || d.Id != manifest.Id ||
            !d.Official || d.Source != "builtin" || d.Version != manifest.Version || d.ActiveVersion != manifest.Version ||
            d.Status != PluginRuntimeStatus.Loaded || !d.Enabled || !d.DispatchAvailable || d.DispatchQuiesced || d.RequiresRestart ||
            d.PendingVersion != null || d.DesiredVersion != null && d.DesiredVersion != manifest.Version ||
            d.ErrorCode != null || d.ErrorMessage != null || d.SdkRange != manifest.SdkRange || d.TargetFramework != manifest.TargetFramework ||
            manifest.RuntimeIds == null || manifest.LegacyAliases == null || d.RuntimeIds == null || !d.RuntimeIds.SequenceEqual(manifest.RuntimeIds) || !d.LegacyAliases.SequenceEqual(manifest.LegacyAliases) ||
            d.Settings.Count != 0 || manifest.Settings is { Count: > 0 } || d.Capabilities.Count != 1) return false;
        var actual = d.Capabilities[0]; var expected = manifest.Capabilities[0];
        return actual.Type == PluginSdk.ScraperCapability && actual.Type == expected.Type && actual.ProviderId == expected.ProviderId &&
            actual.ContractVersion == expected.ContractVersion && actual.ConfigSchemaVersion == expected.ConfigSchemaVersion &&
            actual.Implemented && actual.DispatchAvailable;
    }

    // Shared unchanged authority predicates for the independent typed SDK adapter.
    // The caller supplies the actual freshly captured authority, not request data.
    internal static bool ValidCurrentAuthority(StandaloneProviderTextRuntime runtime,StandaloneProviderTextRequest request,
        StandaloneProviderAuthorityStamp? a,TimeProvider clock)
    {
        if (!runtime.IsolatedEnabled||runtime.AdminUserId<=0||request.LibraryId<=0||request.ItemId<=0||request.ItemRevision<=0||request.PolicyRevision<=0||
            !OfficialScraperSdkAdapter.SupportedSources.Contains(request.Source,StringComparer.Ordinal))return false;
        var now=clock.GetUtcNow().UtcDateTime;
        return a!=null&&a.ActorId==runtime.AdminUserId&&a.Current.Library.CreatedBy==a.ActorId&&a.Current.Library.Id==request.LibraryId&&
            a.Current.Work.ItemId==request.ItemId&&a.Current.Work.LibraryId==request.LibraryId&&a.Current.Work.Revision==request.ItemRevision&&
            a.Current.HistoryRevision==request.ItemRevision-1&&a.Policy.Revision==request.PolicyRevision&&a.Current.PolicyRevision==request.PolicyRevision&&
            a.RestoreGeneration!=Guid.Empty&&a.Current.Work.CreatedAt!=default&&!(a.Current.Library.ProfileRevision is <=0)&&
            MediaRootPath.HasValidIdentity(a.Current.Library.RootIdentity,a.Current.Library.RootVersion)&&
            Digest(a.RootConfigurationDigest)&&Digest(a.RootRuntimeDigest)&&Digest(a.ProfileDigest)&&Digest(a.HistoryDigest)&&
            Digest(a.Auth.TokenDigest)&&Digest(a.Auth.ActorDigest)&&a.Auth.ValidFromUtc.Kind==DateTimeKind.Utc&&a.Auth.ValidToUtc.Kind==DateTimeKind.Utc&&
            a.Auth.ValidFromUtc<=now&&a.Auth.ValidToUtc>now&&a.Evidence is { StandaloneGate:true, PrimaryGate:true, LocalAuthenticatedAdmin:true,
                PrivateUnprotectedOwner:true, ExactRootCurrent:true, CreationAndFullHistoryVerified:true, NoFileUnitSourceAsset:true, ConfiguredTrustedOfficialHost:true }&&
            StandaloneWorkEndpoints.ProjectStandaloneProviderSearch(a.Current,a.Policy.ToPolicy(),request.Source,[])!=null;
    }

    private async Task<Current?> CurrentAsync(StandaloneProviderTextRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Enabled || request.LibraryId <= 0 || request.ItemId <= 0 || request.ItemRevision <= 0 || request.PolicyRevision <= 0 ||
            !OfficialScraperSdkAdapter.SupportedSources.Contains(request.Source, StringComparer.Ordinal)) return null;
        var a = await capture.CaptureCurrentAsync(request, ct);
        if(!ValidCurrentAuthority(runtime,request,a,clock))return null;
        var h = await fixture.CaptureAsync(request, ct);
        if (!MatchesOfficialDescriptor(request.Source, a!.Current.Work.Type, h) || h!.Stamp != a.Host) return null;
        ct.ThrowIfCancellationRequested();
        return new(a);
    }
    private static PluginInvocationContext Context(StandaloneProviderHostStamp stamp, CancellationToken ct) => new()
    { InstanceId = stamp.InstanceId, ConfigurationRevision = stamp.ConfigurationRevision, CancellationToken = ct };
    private static string MediaType(MediaLibraryType type) => type == MediaLibraryType.TvShow ? "tv" : "movie";
    internal static bool AllowedId(string source, string? id) => id is { Length: > 0 and <= 128 } &&
        (source == "tmdb" ? id.All(char.IsAsciiDigit) && long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 :
            id.Any(char.IsAsciiLetterOrDigit) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'));
    // Reject clear URL/absolute-path/ticket-like text even if a faulty SDK
    // puts it into a nominally textual field; ordinary punctuation is allowed.
    internal static bool SafeText(string? value, int limit, bool multiline = false) => value == null || value.Length <= limit &&
        !value.Any(c => char.IsControl(c) && (!multiline || c is not ('\r' or '\n' or '\t'))) &&
        !value.Contains("://",StringComparison.Ordinal) && !value.Contains('\\') && !value.TrimStart().StartsWith('/') &&
        !value.Contains("data:",StringComparison.OrdinalIgnoreCase) && !value.Contains("blob:",StringComparison.OrdinalIgnoreCase) &&
        !value.Contains("file:",StringComparison.OrdinalIgnoreCase);
    internal static bool Year(int? value) => value == null || value is >= 1800 and <= 2100;
    internal static bool ValidTitle(string? value) => !string.IsNullOrWhiteSpace(value) && SafeText(value,200);
    private static MetadataSearchResult? Project(ScraperCandidate? row, string source) => row != null && row.Source == source &&
        AllowedId(source,row.SourceId) && ValidTitle(row.Title) && SafeText(row.OriginalTitle,200) && SafeText(row.Overview,4000,true) && Year(row.Year)
        ? new() { Id=row.SourceId, Title=row.Title, OriginalTitle=row.OriginalTitle, Year=row.Year, Overview=row.Overview } : null;

    // Only inspect the exact four text fields. Extra scalar data is ignored;
    // any image/people/genre inventory is rejected, not forwarded or opened.
    private static MediaMetadata? Project(ScraperDetails? row, string source, string id)
    {
        if (row == null || row.Source != source || row.SourceId != id || !AllowedId(source,id) || row.Fields == null ||
            row.Fields.Count > 32 || row.Artworks is { Count: > 0 } || row.People is { Count: > 0 } || row.Genres is { Count: > 0 }) return null;
        var fields = new Dictionary<string,ScraperFieldValue>(StringComparer.Ordinal);
        foreach (var pair in row.Fields)
        {
            if (pair.Key.Length > 64) return null;
            if (pair.Key is "title" or "originalTitle" or "year" or "overview")
            {
                if (pair.Value == null || !fields.TryAdd(pair.Key,pair.Value)) return null;
            }
            else if (pair.Key.Equals("title",StringComparison.OrdinalIgnoreCase) || pair.Key.Equals("originalTitle",StringComparison.OrdinalIgnoreCase) ||
                pair.Key.Equals("year",StringComparison.OrdinalIgnoreCase) || pair.Key.Equals("overview",StringComparison.OrdinalIgnoreCase)) return null;
        }
        bool Text(string key, int max, bool multiple, out string? text)
        {
            text = null; if (!fields.TryGetValue(key,out var v)) return true;
            if (v.Integer != null || v.Number != null || !SafeText(v.Text,max,multiple)) return false;
            text=v.Text; return true;
        }
        if (!Text("title",200,false,out var title) || !ValidTitle(title) || !Text("originalTitle",200,false,out var original) ||
            !Text("overview",4000,true,out var overview)) return null;
        int? year=null;
        if (fields.TryGetValue("year",out var y))
        {
            if (y.Text != null || y.Number != null || !Year(y.Integer)) return null;
            year=y.Integer;
        }
        return new() { Id=id, Title=title!, OriginalTitle=original, Year=year, Overview=overview };
    }
    private static StandaloneOfficialTextOutcome Classify(Exception e) => e switch
    {
        StandaloneOfficialTextFault fault => fault.Outcome,
        OperationCanceledException => StandaloneOfficialTextOutcome.Cancelled,
        PluginException p => p.Kind switch
        {
            PluginErrorKind.NotConfigured => StandaloneOfficialTextOutcome.NotConfigured,
            PluginErrorKind.AuthExpired => StandaloneOfficialTextOutcome.AuthExpired,
            PluginErrorKind.RateLimited => StandaloneOfficialTextOutcome.RateLimited,
            PluginErrorKind.TemporarilyUnavailable => StandaloneOfficialTextOutcome.TemporarilyUnavailable,
            PluginErrorKind.NotFound => StandaloneOfficialTextOutcome.NotFound,
            PluginErrorKind.Conflict => StandaloneOfficialTextOutcome.Conflict,
            PluginErrorKind.NotSupported => StandaloneOfficialTextOutcome.NotSupported,
            PluginErrorKind.Cancelled => StandaloneOfficialTextOutcome.Cancelled,
            PluginErrorKind.InvalidRequest => StandaloneOfficialTextOutcome.InvalidRequest,
            _ => StandaloneOfficialTextOutcome.Unknown
        },
        _ => StandaloneOfficialTextOutcome.Unknown
    };
    private bool Alive(SearchPlan plan) => plan.Belongs(owner) && plan.Active && clock.GetUtcNow() < plan.Expiry &&
        clock.GetTimestamp() >= plan.Started && clock.GetElapsedTime(plan.Started) < Lifetime;
    private async Task<bool> FreshAsync(SearchPlan plan, CancellationToken ct) => Alive(plan) &&
        (await CurrentAsync(plan.Request,ct))?.Authority == plan.Authority && Alive(plan);

    internal async Task<StandaloneOfficialTextResult<SearchPlan>> SearchAsync(StandaloneProviderTextRequest request, CancellationToken ct = default)
    {
        if(!Enabled)return Fail<SearchPlan>(StandaloneOfficialTextOutcome.Closed);
        try
        {
            var current=await CurrentAsync(request,ct); if(current == null)return Fail<SearchPlan>(StandaloneOfficialTextOutcome.ContextChanged);
            var a=current.Authority;var started=clock.GetTimestamp();var expiry=clock.GetUtcNow().Add(Lifetime);
            ScraperSearchResult? result=null;StandaloneOfficialTextOutcome failure=StandaloneOfficialTextOutcome.Success;
            try { result=await fixture.SearchAsync(new() { Context=Context(a.Host,ct), Title=a.Current.Work.Title,
                Year=a.Current.Work.Year, MediaType=MediaType(a.Current.Work.Type), Language=a.Policy.Language },ct); }
            catch(Exception e) when(e is not OutOfMemoryException){failure=Classify(e);}
            if(ct.IsCancellationRequested)return Fail<SearchPlan>(StandaloneOfficialTextOutcome.Cancelled);
            if((await CurrentAsync(request,ct))?.Authority != a || clock.GetUtcNow()>=expiry || clock.GetTimestamp()<started ||
                clock.GetElapsedTime(started)>=Lifetime)return Fail<SearchPlan>(StandaloneOfficialTextOutcome.ContextChanged);
            if(failure!=StandaloneOfficialTextOutcome.Success)return Fail<SearchPlan>(failure);
            if(result?.Candidates==null || result.Candidates.Count>50)return Fail<SearchPlan>(StandaloneOfficialTextOutcome.InvalidResult);
            var rows=new List<MetadataSearchResult>();var ids=new HashSet<string>(StringComparer.Ordinal);
            foreach(var candidate in result.Candidates)
            {
                var row=Project(candidate,request.Source);if(row==null || !ids.Add(row.Id))return Fail<SearchPlan>(StandaloneOfficialTextOutcome.InvalidResult);
                rows.Add(row);
            }
            var fields=StandaloneWorkEndpoints.ProjectStandaloneProviderSearch(a.Current,a.Policy.ToPolicy(),request.Source,rows);
            return fields==null?Fail<SearchPlan>(StandaloneOfficialTextOutcome.InvalidResult):Ok(new SearchPlan(owner,request,a,fields,expiry,started));
        }
        catch(Exception e) when(e is not OutOfMemoryException){return Fail<SearchPlan>(Classify(e));}
    }

    private async Task<StandaloneOfficialTextResult<MediaMetadata>> DetailAsync(SearchPlan plan, string id, CancellationToken ct)
    {
        try
        {
            if(!plan.Belongs(owner) || !AllowedId(plan.Request.Source,id) || plan.Fields.Candidates.Count(x=>x.Id==id)!=1)
                return Fail<MediaMetadata>(StandaloneOfficialTextOutcome.InvalidSelection);
            if(!await FreshAsync(plan,ct)){plan.Invalidate();return Fail<MediaMetadata>(StandaloneOfficialTextOutcome.ContextChanged);}
            var a=plan.Authority;ScraperDetails? result=null;StandaloneOfficialTextOutcome failure=StandaloneOfficialTextOutcome.Success;
            try { result=await fixture.DetailAsync(new() { Context=Context(a.Host,ct), Source=plan.Request.Source, SourceId=id,
                MediaType=MediaType(a.Current.Work.Type), Language=a.Policy.Language },ct); }
            catch(Exception e) when(e is not OutOfMemoryException){failure=Classify(e);}
            if(ct.IsCancellationRequested){plan.Invalidate();return Fail<MediaMetadata>(StandaloneOfficialTextOutcome.Cancelled);}
            if(!await FreshAsync(plan,ct)){plan.Invalidate();return Fail<MediaMetadata>(StandaloneOfficialTextOutcome.ContextChanged);}
            if(failure!=StandaloneOfficialTextOutcome.Success){plan.Invalidate();return Fail<MediaMetadata>(failure);}
            var row=Project(result,plan.Request.Source,id);
            if(row==null){plan.Invalidate();return Fail<MediaMetadata>(StandaloneOfficialTextOutcome.InvalidResult);}
            return Ok(row);
        }
        catch(Exception e) when(e is not OutOfMemoryException){if(plan.Belongs(owner))plan.Invalidate();return Fail<MediaMetadata>(Classify(e));}
    }
    internal async Task<StandaloneOfficialTextResult<ComparisonPlan>> CompareAsync(SearchPlan plan,string selectedId,CancellationToken ct=default)
    {
        var result=await DetailAsync(plan,selectedId,ct);if(result.Value==null)return Fail<ComparisonPlan>(result.Outcome);
        var a=plan.Authority;var comparison=StandaloneWorkEndpoints.CompareStandaloneProviderCandidate(plan.Fields,a.Current,a.Policy.ToPolicy(),selectedId,result.Value);
        if(comparison==null){plan.Invalidate();return Fail<ComparisonPlan>(StandaloneOfficialTextOutcome.InvalidResult);}
        return Ok(new ComparisonPlan(owner,plan,comparison));
    }
    internal async Task<StandaloneOfficialTextResult<StandaloneProviderFieldProposal>> ConfirmFieldsAsync(ComparisonPlan plan,
        IReadOnlyList<string> selected,CancellationToken ct=default)
    {
        if(!plan.Belongs(owner) || selected.Count is <1 or >3 || selected.Distinct(StringComparer.Ordinal).Count()!=selected.Count ||
            !selected.All(f=>plan.Fields.AvailableFields.Contains(f,StringComparer.Ordinal)) || !plan.TryConsume())
            return Fail<StandaloneProviderFieldProposal>(StandaloneOfficialTextOutcome.InvalidSelection);
        var result=await DetailAsync(plan.Search,plan.Fields.Candidate.Id,ct);
        if(result.Value==null)return Fail<StandaloneProviderFieldProposal>(result.Outcome);
        var a=plan.Search.Authority;var proposal=StandaloneWorkEndpoints.ConfirmStandaloneProviderFields(plan.Fields,a.Current,a.Policy.ToPolicy(),result.Value,selected);
        if(proposal==null){plan.Search.Invalidate();return Fail<StandaloneProviderFieldProposal>(StandaloneOfficialTextOutcome.ContextChanged);}
        plan.Search.Invalidate();
        // Pure proposal only; no durable intent, write, receipt or provider access.
        return Ok(proposal);
    }
}
