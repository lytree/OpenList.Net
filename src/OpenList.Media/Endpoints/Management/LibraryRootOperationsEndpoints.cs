using Microsoft.AspNetCore.Cors;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

internal static partial class LibraryRootDraftEndpoints
{
    private const int ManagementHistoryPageSize=50;
    private sealed record ManagementOperationHistory(string Kind,string HistoricalState,DateTimeOffset RecordedAt,bool HistoricalOnly);
    private static string ManagementGate(bool isolated)=>isolated?"test_only":"closed";

    private static void MapRootOperations(this RouteGroupBuilder group)=>
        group.MapGet("/libraries/{id:long}/roots/{draftId:long}/operations",RootOperationsAsync)
            .WithMetadata(new DisableCorsAttribute());

    // Admin-only status/reporting. Test-runtime availability is never a
    // production permission. Do not expose raw audit payloads, paths, IDs,
    // tokens, digests or history belonging to another root owner.
    private static async Task<IResult> RootOperationsAsync(long id,long draftId,HttpContext http)
    {
        http.Response.Headers.CacheControl="no-store";http.Response.Headers.XContentTypeOptions="nosniff";
        http.Response.Headers["Referrer-Policy"]="no-referrer";
        if(id<=0||draftId<=0||http.Request.Query.Count!=0)return LifecycleFailure("invalid root operations query",400);
        var services=http.RequestServices;var db=services.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);if(auth==null)return Results.Unauthorized();
        using var maintenance=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var roots=maintenance==null?null:MediaRootOwnershipLease.TryRead(db);
        if(roots==null)return LifecycleFailure("library roots busy",409);
        using var lease=MediaLibraryLease.TryAcquire(db,id);if(lease==null)return LifecycleFailure("library busy",409);
        var owner=auth.Value.Actor.Id;
        try
        {
            var draft=await db.MediaLibraryRootDrafts.AsNoTracking().SingleOrDefaultAsync(d=>d.LibraryId==id&&d.Id==draftId,ct);
            if(draft==null)return LifecycleFailure("root draft not found",404);
            var pilot=await db.MediaRootPilots.AsNoTracking().SingleOrDefaultAsync(p=>p.LibraryId==id&&p.DraftId==draftId,ct);
            var owned=pilot!=null?pilot.OwnerId==owner:draft.ReservedBy==owner;
            var gates=new{
                metadata=ManagementGate(services.GetRequiredService<AdditionalRootMetadataRuntime>().IsolatedEnabled),
                rename=ManagementGate(services.GetRequiredService<AdditionalRootRenameRuntime>().IsolatedEnabled),
                physicalWrite=ManagementGate(services.GetRequiredService<AdditionalRootNativeAttemptRuntime>().IsolatedEnabled),
                scrape=ManagementGate(services.GetRequiredService<AdditionalRootScrapeRuntime>().IsolatedEnabled),
                download="closed",
                intake=ManagementGate(services.GetRequiredService<AdditionalRootIntakeRuntime>().IsolatedEnabled),
                landing=ManagementGate(services.GetRequiredService<AdditionalRootLandingRuntime>().IsolatedEnabled),
                publication=ManagementGate(services.GetRequiredService<ContentPublicationRuntime>().IsolatedEnabled)
            };
            if(!owned)return LifecycleSuccess(new{access="restricted",readOnly=true,formalWriteGrant=false,gates,
                currentReviewRequired=false,history=Array.Empty<ManagementOperationHistory>(),historyTruncated=false,invalidHistory=false});
            var blocked=await AdditionalRenameExecutionLedger.BlocksRootAsync(db,id,draftId,ct);
            var intake=IntakeRootKey(id,draftId);var landing=LandingRootKey(id,draftId);
            var scrape=FormattableString.Invariant($"{AdditionalScrapePrefix}{id}:{draftId}:");
            // Limit both row count and transferred payloads at the SQL boundary.
            // Oversized/corrupt rows are flagged, never deserialized or shown.
            var rows=await db.Set<MediaDecision>().AsNoTracking().Where(r=>r.UserId==owner&&r.RequestId.Length>100&&
                (r.RequestId.StartsWith(intake)||r.RequestId.StartsWith(landing)||r.RequestId.StartsWith(scrape)))
                .OrderByDescending(r=>r.Id).Take(ManagementHistoryPageSize+1)
                .Select(r=>new{r.Id,r.UserId,r.CreatedAt,RequestId=r.RequestId.Length<=512?r.RequestId:"",
                    Input=r.Input.Length<=8192?r.Input:"",Result=r.Result.Length<=8192?r.Result:""}).ToArrayAsync(ct);
            var history=new List<ManagementOperationHistory>();var invalid=false;
            var keys=new HashSet<string>(StringComparer.Ordinal);
            var candidates=rows.Take(ManagementHistoryPageSize).Select(r=>r.RequestId).Where(k=>k.Length>100).Distinct().ToArray();
            var counts=await db.Set<MediaDecision>().AsNoTracking().Where(r=>candidates.Contains(r.RequestId)).GroupBy(r=>r.RequestId)
                .Select(g=>new{Key=g.Key,Count=g.Count()}).ToDictionaryAsync(g=>g.Key,g=>g.Count,StringComparer.Ordinal,ct);
            foreach(var r in rows.Take(ManagementHistoryPageSize))
            {
                if(!keys.Add(r.RequestId)){invalid=true;continue;}
                // Reject duplicate keys even if a duplicate would fall past the page.
                if(!counts.TryGetValue(r.RequestId,out var count)||count!=1){invalid=true;continue;}
                var row=new MediaDecision{Id=r.Id,UserId=r.UserId,RequestId=r.RequestId,Input=r.Input,Result=r.Result,CreatedAt=r.CreatedAt};
                if(row.RequestId.StartsWith(intake,StringComparison.Ordinal)&&ReadIntakeReceipt(row) is { } reviewed&&
                    reviewed.Header.LibraryId==id&&reviewed.Header.DraftId==draftId)
                    history.Add(new("intake","reviewed_not_imported",reviewed.Header.RecordedAt,true));
                else if(row.RequestId.StartsWith(landing,StringComparison.Ordinal)&&ReadLandingReceipt(row) is { } observed&&
                    observed.Header.LibraryId==id&&observed.Header.DraftId==draftId)
                {
                    var reviewKey=IntakeKey(id,draftId,observed.Header.ReviewRequestId);
                    if(await db.Set<MediaDecision>().AnyAsync(x=>x.RequestId==reviewKey&&(x.Input.Length>8192||x.Result.Length>8192),ct)||
                        await VerifyLandingLinkAsync(observed.Header,db,ct)==null){invalid=true;continue;}
                    // Historical observation is not a statement about current
                    // catalog readiness, which the separate pilot status reports.
                    history.Add(new("landing","observed_requires_reindex",observed.Header.RecordedAt,true));
                }
                else if(row.RequestId.StartsWith(scrape,StringComparison.Ordinal)&&ReadAdditionalScrapeReceipt(row) is { } metadata&&
                    metadata.Header.LibraryId==id&&metadata.Header.DraftId==draftId)
                    history.Add(new("scrape","reviewed_metadata_only",metadata.Header.RecordedAt,true));
                else invalid=true;
            }
            var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
            return LifecycleSuccess(new{access="owner",readOnly=true,formalWriteGrant=false,gates,
                currentReviewRequired=blocked,history,historyTruncated=rows.Length>ManagementHistoryPageSize,invalidHistory=invalid});
        }
        catch(Exception ex) when(ex is not OutOfMemoryException and not StackOverflowException)
        {return LifecycleFailure("root operation history unavailable",409);}
    }
}
