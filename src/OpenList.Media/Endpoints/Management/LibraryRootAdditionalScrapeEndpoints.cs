using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.AspNetCore.Cors;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// Explicit isolated candidate source, not the normal provider registry.
// Production has neither a configured fixture nor a path to enable it.
internal interface IAdditionalRootScrapeFixture : IMetadataProvider
{
    // Opaque test fixture epoch, changed for every configuration change;
    // null means unavailable. No network call is required to read it.
    string? ConfigurationRevision { get; }
}
internal sealed record AdditionalRootScrapeRuntime(bool IsolatedEnabled,IAdditionalRootScrapeFixture? SyntheticProvider);
internal static partial class LibraryRootDraftEndpoints
{
    private const string AdditionalScrapeProvider="synthetic";
    private const string AdditionalScrapePrefix="openlist.media.internal.additional-root.scrape-reviewed-metadata.audit.v1:";
    private const string AdditionalScrapeMarker="additional-root-synthetic-scrape-review-v1";
    private const int AdditionalScrapeMaxCandidates=8;
    private static readonly MemoryCache AdditionalScrapePlans=new(new MemoryCacheOptions{SizeLimit=32});
    private sealed record AdditionalScrapeCommand(string Generation,long ExpectedRevision,string Provider,string Query,int? Year,string Language);
    private sealed record AdditionalScrapeConfirmation(string PreviewId,string RequestId,string CandidateToken,bool ApplyTitle,bool ApplyOverview);
    private sealed record AdditionalScrapeCandidate(string Token,string ProviderId,string Title,string? Overview);
    private sealed record AdditionalScrapePlan(long Owner,long LibraryId,long DraftId,long ItemId,AdditionalScrapeCommand Command,
        AdditionalScrapeCandidate[] Candidates,string ConfigurationRevision,string Root,string Source,string Publication,string Meta,string Item,string Invariants,
        ContentPlaybackAuthProof Auth,long MonotonicStart,DateTimeOffset ExpiresAt);
    private sealed record AdditionalScrapeAudit(string Marker,long Owner,long LibraryId,long DraftId,long ItemId,string RequestId,
        string TicketDigest,string CandidateTokenDigest,string CandidateDigest,string Provider,string ProviderId,string QueryDigest,string ConfigurationDigest,
        string Generation,long ExpectedRevision,long Revision,bool ApplyTitle,bool ApplyOverview,string RootDigest,string SourceDigest,
        string PublicationDigest,string MetaDigest,string ItemDigest,string InvariantsDigest,DateTimeOffset RecordedAt);
    private sealed record AdditionalScrapeReceipt(long LibraryId,long DraftId,long ItemId,string RequestId,string Provider,long Revision,
        string Generation,bool TitleApplied,bool OverviewApplied,bool MetadataOnly,bool HistoricalOnly,bool WriteGrant,bool SourceFilesUnchanged,
        DateTimeOffset RecordedAt);

    private static void MapAdditionalRootScrape(this RouteGroupBuilder root)
    {
        var group=root.MapGroup("/libraries/{id:long}/roots/{draftId:long}/canonical/items/{itemId:long}/scrape")
            .WithMetadata(new DisableCorsAttribute());
        group.MapPost("/preview",(long id,long draftId,long itemId,HttpContext http)=>AdditionalScrapePreviewAsync(id,draftId,itemId,http));
        group.MapPost("/confirm",(long id,long draftId,long itemId,HttpContext http)=>AdditionalScrapeConfirmAsync(id,draftId,itemId,http));
    }
    private static bool AdditionalScrapeEnabled(HttpContext http)
    {
        http.Response.Headers.CacheControl="no-store";http.Response.Headers.XContentTypeOptions="nosniff";http.Response.Headers["Referrer-Policy"]="no-referrer";
        var runtime=http.RequestServices.GetRequiredService<AdditionalRootScrapeRuntime>();
        return runtime.IsolatedEnabled&&runtime.SyntheticProvider is {Name:AdditionalScrapeProvider}&&ContentPlaybackGrantEndpoints.Local(http);
    }
    private static bool AdditionalScrapeGuid(string? value)=>Guid.TryParseExact(value,"N",out var id)&&id!=Guid.Empty&&value==id.ToString("N");
    private static bool AdditionalScrapeDigest(string? value)=>value is {Length:64}&&value.All(Uri.IsHexDigit)&&value==value.ToUpperInvariant();
    private static bool AdditionalScrapeId(string? value)=>value is {Length:>0 and <=64}&&value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '_' or '-' or '.');
    private static bool AdditionalScrapeText(string? value,int max)=>value is {Length:>0}&&value.Length<=max&&value==value.Trim()&&
        !value.Any(c=>char.IsControl(c)||c is '<' or '>'||char.GetUnicodeCategory(c)==System.Globalization.UnicodeCategory.Format)&&
        !value.Contains("http:",StringComparison.OrdinalIgnoreCase)&&!value.Contains("https:",StringComparison.OrdinalIgnoreCase)&&
        !value.Contains("www.",StringComparison.OrdinalIgnoreCase);
    private static AdditionalScrapeCommand? NormalizeAdditionalScrape(AdditionalScrapeCommand? command)
    {
        if(command==null||!AdditionalScrapeGuid(command.Generation)||command.ExpectedRevision is <0 or long.MaxValue||
            command.Provider!=AdditionalScrapeProvider||command.Language is not ("zh-CN" or "en-US")||
            command.Year is <1888 or >2100||!AdditionalScrapeText(command.Query,100)||
            command.Query.Any(c=>!(char.IsLetterOrDigit(c)||c is ' ' or '-' or '_' or '\'' or '’' or '(' or ')' or '（' or '）')))
            return null;
        return command;
    }
    private static Dictionary<string,string>? ScrapeFieldOwners(string? json)
    {
        var result=new Dictionary<string,string>(StringComparer.Ordinal);
        if(json==null)return result;
        if(json.Length is <2 or >16384)return null;
        try
        {
            using var document=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=4});
            if(document.RootElement.ValueKind!=JsonValueKind.Object)return null;
            var keys=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var prop in document.RootElement.EnumerateObject())
            {
                if(keys.Count>=128||!keys.Add(prop.Name)||prop.Name.Length is <1 or >64||
                    prop.Value.ValueKind!=JsonValueKind.String||prop.Value.GetString() is not {Length:>0 and <=128} ownership||
                    string.IsNullOrWhiteSpace(ownership)||ownership.Any(char.IsControl)||
                    (prop.Name.Equals("title",StringComparison.OrdinalIgnoreCase)&&prop.Name!="title")||
                    (prop.Name.Equals("overview",StringComparison.OrdinalIgnoreCase)&&prop.Name!="overview"))return null;
                result.Add(prop.Name,ownership);
            }
            return result;
        }
        catch(JsonException){return null;}
    }
    private static bool CanScrapeField(MediaItem item,Dictionary<string,string> owners,string field)=>
        owners.TryGetValue(field,out var owner)?owner==AdditionalScrapeProvider:
        item.Provenance==MediaProvenance.Automatic&&item.MetadataProvider==null;
    private static string AdditionalScrapeInvariants(MediaItem i)=>Digest(JsonSerializer.Serialize(new
    {
        i.Id,i.LibraryId,i.DirectoryPath,i.Type,i.Status,i.Folded,i.MetadataProvider,i.OriginalTitle,i.Year,i.Code,i.TmdbId,
        i.PosterPath,i.BackdropPath,i.Rating,i.GenresJson,i.StudioId,i.SeriesId,i.MatchConfidence,i.CandidateJson,i.ScrapeIssue,
        i.TypeBeforeGrouping,i.CreatedAt,i.SourceRootDraftId,i.SourceRootIdentity,i.SourceRootVersion,i.SourceRootGeneration
    }));
    private static bool AdditionalScrapeItem(MediaItem i)=>i.Type is MediaLibraryType.Movie or MediaLibraryType.TvShow&&
        i.Status==MediaItemStatus.Ignored&&i.CandidateJson==null&&i.Revision<long.MaxValue;
    private static bool AdditionalScrapeSame(AdditionalMetadataSnapshot s,AdditionalScrapePlan p,bool before)=>
        s.RootFingerprint==p.Root&&s.SourceFingerprint==p.Source&&s.PublicationFingerprint==p.Publication&&
        s.MetaFingerprint==p.Meta&&AdditionalScrapeInvariants(s.Item)==p.Invariants&&
        (!before||s.ItemFingerprint==p.Item&&s.Item.Revision==p.Command.ExpectedRevision);
    private static bool AdditionalScrapeSnapshotSame(AdditionalMetadataSnapshot a,AdditionalMetadataSnapshot b)=>
        a.RootFingerprint==b.RootFingerprint&&a.SourceFingerprint==b.SourceFingerprint&&a.PublicationFingerprint==b.PublicationFingerprint&&
        a.MetaFingerprint==b.MetaFingerprint&&a.ItemFingerprint==b.ItemFingerprint&&AdditionalScrapeInvariants(a.Item)==AdditionalScrapeInvariants(b.Item);
    private static string AdditionalScrapeKey(long id,long draft,long item,string req)=>
        FormattableString.Invariant($"{AdditionalScrapePrefix}{id}:{draft}:{item}:{req}");
    private static AdditionalScrapeReceipt MakeAdditionalScrapeReceipt(AdditionalScrapeAudit h)=>
        new(h.LibraryId,h.DraftId,h.ItemId,h.RequestId,h.Provider,h.Revision,h.Generation,h.ApplyTitle,h.ApplyOverview,true,true,false,true,h.RecordedAt);
    private static (AdditionalScrapeAudit Header,AdditionalScrapeReceipt Receipt)? ReadAdditionalScrapeReceipt(MediaDecision row)
    {
        if(row.Id<=0||row.RequestId.Length<=100||row.Input is not {Length:>0 and <=8192}||row.Result is not {Length:>0 and <=8192})return null;
        try
        {
            var h=JsonSerializer.Deserialize<AdditionalScrapeAudit>(row.Input);
            if(h==null||h.Marker!=AdditionalScrapeMarker||h.Owner!=row.UserId||h.Owner<=0||h.LibraryId<=0||h.DraftId<=0||h.ItemId<=0||
                !AdditionalScrapeGuid(h.RequestId)||!AdditionalScrapeGuid(h.Generation)||!AdditionalScrapeDigest(h.TicketDigest)||
                !AdditionalScrapeDigest(h.CandidateTokenDigest)||!AdditionalScrapeDigest(h.CandidateDigest)||!AdditionalScrapeDigest(h.QueryDigest)||!AdditionalScrapeDigest(h.ConfigurationDigest)||
                !AdditionalScrapeDigest(h.RootDigest)||!AdditionalScrapeDigest(h.SourceDigest)||
                !(h.PublicationDigest=="unpublished"||AdditionalScrapeDigest(h.PublicationDigest))||
                !AdditionalScrapeDigest(h.MetaDigest)||!AdditionalScrapeDigest(h.ItemDigest)||!AdditionalScrapeDigest(h.InvariantsDigest)||
                h.Provider!=AdditionalScrapeProvider||!AdditionalScrapeId(h.ProviderId)||h.ExpectedRevision is <0 or long.MaxValue||
                h.Revision!=h.ExpectedRevision+1||!h.ApplyTitle&&!h.ApplyOverview||h.RecordedAt<=DateTimeOffset.UnixEpoch||
                h.RecordedAt.Offset!=TimeSpan.Zero||row.RequestId!=AdditionalScrapeKey(h.LibraryId,h.DraftId,h.ItemId,h.RequestId)||
                JsonSerializer.Serialize(h)!=row.Input)return null;
            var receipt=MakeAdditionalScrapeReceipt(h);
            return JsonSerializer.Serialize(receipt)==row.Result?(h,receipt):null;
        }
        catch(JsonException){return null;}
    }

    private static async Task<IResult> AdditionalScrapePreviewAsync(long id,long draftId,long itemId,HttpContext http)
    {
        if(!AdditionalScrapeEnabled(http))return Results.NotFound();
        var command=NormalizeAdditionalScrape(await LifecycleInputAsync<AdditionalScrapeCommand>(http,
            ["generation","expectedRevision","provider","query","year","language"]));
        if(command==null)return LifecycleFailure("invalid scrape query",400);
        var services=http.RequestServices;var db=services.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);if(auth==null)return Results.Unauthorized();
        using var maintenance=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var roots=maintenance==null?null:MediaRootOwnershipLease.TryRead(db);
        if(roots==null)return LifecycleFailure("library roots busy",409);
        using var lease=MediaLibraryLease.TryAcquire(db,id);
        if(lease==null)return LifecycleFailure("library busy",409);
        try
        {
            var mount=services.GetRequiredService<MountService>();
            var before=await CaptureAdditionalMetadataAsync(id,draftId,itemId,auth.Value.Actor.Id,command.Generation,db,mount,ct);
            if(before==null||!AdditionalScrapeItem(before.Item)||before.Item.Revision!=command.ExpectedRevision||
                await db.MediaFiles.IgnoreQueryFilters().AnyAsync(f=>f.ItemId==itemId&&f.ScrapeEnabled,ct)||
                ScrapeFieldOwners(before.Item.FieldOwnersJson) is not { } owners||
                !CanScrapeField(before.Item,owners,"title")&&!CanScrapeField(before.Item,owners,"overview"))return LifecycleFailure("current candidate source unavailable",409);
            var provider=services.GetRequiredService<AdditionalRootScrapeRuntime>().SyntheticProvider!;
            var config=provider.ConfigurationRevision;if(!AdditionalScrapeGuid(config))return LifecycleFailure("synthetic provider configuration unavailable",409);
            // The fixture receives only the explicit validated query, year,
            // type and language. No VFS path, user identity or hints.
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(5));
            if(!await provider.IsConfiguredAsync(timeout.Token).WaitAsync(timeout.Token))return LifecycleFailure("synthetic provider unavailable",409);
            var rows=await provider.SearchAsync(command.Query,command.Year,before.Item.Type,command.Language,timeout.Token).WaitAsync(timeout.Token);
            if(rows==null||rows.Count is <1 or >AdditionalScrapeMaxCandidates)return LifecycleFailure("synthetic candidate unavailable or over limit",409);
            var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var candidates=new List<AdditionalScrapeCandidate>(rows.Count);
            foreach(var row in rows)
            {
                if(row==null||!AdditionalScrapeId(row.Id)||!seen.Add(row.Id)||!AdditionalScrapeText(row.Title,256)||
                    row.Overview!=null&&!AdditionalScrapeText(row.Overview,2000))return LifecycleFailure("invalid candidate evidence",409);
                // Deliberately ignore untrusted artwork, URLs, other
                // provider metadata and scores. Only immutable plain text.
                candidates.Add(new(Guid.NewGuid().ToString("N"),row.Id,row.Title,row.Overview));
            }
            var latest=await CaptureAdditionalMetadataAsync(id,draftId,itemId,auth.Value.Actor.Id,command.Generation,db,mount,ct);
            var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(latest==null||!AdditionalScrapeSnapshotSame(before,latest)||fresh==null||fresh.Value.Proof!=auth.Value.Proof||provider.ConfigurationRevision!=config)
                return LifecycleFailure("source or authorization changed",409);
            var clock=services.GetRequiredService<TimeProvider>();var token=Guid.NewGuid().ToString("N");var expires=clock.GetUtcNow()+PublicationLifecycleLifetime;
            var plan=new AdditionalScrapePlan(auth.Value.Actor.Id,id,draftId,itemId,command,candidates.ToArray(),config!,before.RootFingerprint,
                before.SourceFingerprint,before.PublicationFingerprint,before.MetaFingerprint,before.ItemFingerprint,
                AdditionalScrapeInvariants(before.Item),auth.Value.Proof,clock.GetTimestamp(),expires);
            AdditionalScrapePlans.Set(token,plan,new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(PublicationLifecycleLifetime));
            return LifecycleSuccess(new{previewId=token,expiresAt=expires,revision=before.Item.Revision,provider=AdditionalScrapeProvider,
                before=new{before.Item.Title,before.Item.Overview},candidates=plan.Candidates.Select(c=>new{candidateToken=c.Token,c.Title,c.Overview,
                    canApplyTitle=CanScrapeField(before.Item,owners,"title")&&c.Title!=before.Item.Title,
                    canApplyOverview=CanScrapeField(before.Item,owners,"overview")&&c.Overview!=null&&c.Overview!=before.Item.Overview}),
                syntheticFixtureOnly=true,metadataOnly=true,writeGrant=false,requiresRepublish=before.PublicationFingerprint!="unpublished"});
        }
        catch(Exception ex) when(ex is not OutOfMemoryException and not StackOverflowException)
        {return LifecycleFailure("synthetic candidate review unavailable",409);}
    }

    private static async Task<IResult> AdditionalScrapeConfirmAsync(long id,long draftId,long itemId,HttpContext http)
    {
        if(!AdditionalScrapeEnabled(http))return Results.NotFound();
        var input=await LifecycleInputAsync<AdditionalScrapeConfirmation>(http,["previewId","requestId","candidateToken","applyTitle","applyOverview"]);
        if(input==null||!AdditionalScrapeGuid(input.PreviewId)||!AdditionalScrapeGuid(input.RequestId)||
            !AdditionalScrapeGuid(input.CandidateToken)||!input.ApplyTitle&&!input.ApplyOverview)return LifecycleFailure("invalid scrape confirmation",400);
        var services=http.RequestServices;var db=services.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);if(auth==null)return Results.Unauthorized();
        var actor=auth.Value.Actor.Id;var clock=services.GetRequiredService<TimeProvider>();
        using var maintenance=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        if(maintenance==null)return LifecycleFailure("maintenance",409);
        await Gate.WaitAsync(ct);
        try
        {
            using var roots=MediaRootOwnershipLease.TryWrite(db);
            if(roots==null)return LifecycleFailure("library roots busy",409);
            using var lease=MediaLibraryLease.TryAcquire(db,id);
            if(lease==null)return LifecycleFailure("library busy",409);
            var key=AdditionalScrapeKey(id,draftId,itemId,input.RequestId);var ticket=Digest(input.PreviewId);var candidateDigest=Digest(input.CandidateToken);
            var existing=await db.Set<MediaDecision>().AsNoTracking().Where(r=>r.RequestId==key).Take(2).ToArrayAsync(ct);
            if(existing.Length!=0)
            {
                var old=existing.Length==1?ReadAdditionalScrapeReceipt(existing[0]):null;
                var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
                if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
                return old!=null&&old.Value.Header.Owner==actor&&old.Value.Header.TicketDigest==ticket&&
                    old.Value.Header.CandidateTokenDigest==candidateDigest&&old.Value.Header.ApplyTitle==input.ApplyTitle&&old.Value.Header.ApplyOverview==input.ApplyOverview?
                    LifecycleSuccess(new{receipt=old.Value.Receipt,replayed=true,historicalOnly=true}):LifecycleFailure("scrape history conflict",409);
            }
            if(!AdditionalScrapePlans.TryGetValue<AdditionalScrapePlan>(input.PreviewId,out var plan)||plan==null||plan.Owner!=actor||
                plan.LibraryId!=id||plan.DraftId!=draftId||plan.ItemId!=itemId||plan.Auth!=auth.Value.Proof||
                !LifecycleTicketCurrent(plan.MonotonicStart,plan.ExpiresAt,clock))return LifecycleFailure("scrape review expired or changed",409);
            var provider=services.GetRequiredService<AdditionalRootScrapeRuntime>().SyntheticProvider!;
            if(provider.ConfigurationRevision!=plan.ConfigurationRevision)return LifecycleFailure("synthetic configuration changed; preview again",409);
            var candidate=plan.Candidates.SingleOrDefault(c=>c.Token==input.CandidateToken);
            if(candidate==null||input.ApplyOverview&&candidate.Overview==null)return LifecycleFailure("invalid selected candidate",409);
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            if(await db.Set<MediaDecision>().CountAsync(r=>r.RequestId.Length>100&&r.RequestId.StartsWith(AdditionalScrapePrefix),ct)>=4096)
                return LifecycleFailure("scrape review audit limit",409);
            var mount=services.GetRequiredService<MountService>();var before=await CaptureAdditionalMetadataAsync(id,draftId,itemId,actor,plan.Command.Generation,db,mount,ct);
            if(before==null||!AdditionalScrapeItem(before.Item)||!AdditionalScrapeSame(before,plan,true)||
                await db.MediaFiles.IgnoreQueryFilters().AnyAsync(f=>f.ItemId==itemId&&f.ScrapeEnabled,ct)||
                ScrapeFieldOwners(before.Item.FieldOwnersJson) is not { } owners||
                input.ApplyTitle&&(!CanScrapeField(before.Item,owners,"title")||candidate.Title==before.Item.Title)||
                input.ApplyOverview&&(!CanScrapeField(before.Item,owners,"overview")||candidate.Overview==before.Item.Overview))
                return LifecycleFailure("source or field ownership changed",409);
            var item=await db.MediaItems.IgnoreQueryFilters().SingleOrDefaultAsync(i=>i.Id==itemId&&i.LibraryId==id,ct);
            if(item==null||item.Revision!=plan.Command.ExpectedRevision)return LifecycleFailure("item changed",409);
            var now=clock.GetUtcNow();
            if(input.ApplyTitle)
            {
                item.Title=candidate.Title;owners["title"]=AdditionalScrapeProvider;
                db.Add(new MediaMaintenanceEvidence{ItemId=item.Id,Kind="scrape_review",FieldKey="title",RecordedAt=now});
            }
            if(input.ApplyOverview)
            {
                item.Overview=candidate.Overview;owners["overview"]=AdditionalScrapeProvider;
                db.Add(new MediaMaintenanceEvidence{ItemId=item.Id,Kind="scrape_review",FieldKey="overview",RecordedAt=now});
            }
            // Only these explicitly reviewed fields change. Keep central
            // provider/IDs, ignored status and other metadata unchanged.
            item.FieldOwnersJson=MediaFieldOwners.Serialize(owners);item.Provenance=MediaProvenance.Manual;item.Revision++;item.UpdatedAt=now;
            var audit=new AdditionalScrapeAudit(AdditionalScrapeMarker,actor,id,draftId,itemId,input.RequestId,ticket,candidateDigest,
                Digest(JsonSerializer.Serialize(new{candidate.ProviderId,candidate.Title,candidate.Overview})),AdditionalScrapeProvider,candidate.ProviderId,
                Digest(JsonSerializer.Serialize(plan.Command)),Digest(plan.ConfigurationRevision),plan.Command.Generation,plan.Command.ExpectedRevision,item.Revision,
                input.ApplyTitle,input.ApplyOverview,plan.Root,plan.Source,plan.Publication,plan.Meta,plan.Item,plan.Invariants,now);
            var receipt=MakeAdditionalScrapeReceipt(audit);
            var row=new MediaDecision{UserId=actor,RequestId=key,Input=JsonSerializer.Serialize(audit),Result=JsonSerializer.Serialize(receipt),CreatedAt=now};
            db.Add(row);await db.SaveChangesAsync(ct);
            var saved=await db.Set<MediaDecision>().AsNoTracking().SingleOrDefaultAsync(r=>r.Id==row.Id,ct);
            var post=await CaptureAdditionalMetadataAsync(id,draftId,itemId,actor,plan.Command.Generation,db,mount,ct);
            if(saved==null||ReadAdditionalScrapeReceipt(saved)?.Header!=audit||post==null||!AdditionalScrapeSame(post,plan,false)||
                post.Item.Revision!=receipt.Revision||post.Item.Title!=(input.ApplyTitle?candidate.Title:before.Item.Title)||
                post.Item.Overview!=(input.ApplyOverview?candidate.Overview:before.Item.Overview)||
                post.Item.FieldOwnersJson!=item.FieldOwnersJson||post.Item.Provenance!=MediaProvenance.Manual)
                return LifecycleFailure("source or metadata changed; preview again",409);
            var current=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(current==null||current.Value.Proof!=plan.Auth||provider.ConfigurationRevision!=plan.ConfigurationRevision||!LifecycleTicketCurrent(plan.MonotonicStart,plan.ExpiresAt,clock))
                return LifecycleFailure("authorization changed",409);
            await tx.CommitAsync(ct);AdditionalScrapePlans.Remove(input.PreviewId);
            return LifecycleSuccess(new{receipt,replayed=false,historicalOnly=true});
        }
        catch(Exception ex) when(ex is GradeFault or IOException or UnauthorizedAccessException or DbException or DbUpdateException or InvalidOperationException)
        {return LifecycleFailure("scrape review unavailable",409);}
        finally{Gate.Release();}
    }
}