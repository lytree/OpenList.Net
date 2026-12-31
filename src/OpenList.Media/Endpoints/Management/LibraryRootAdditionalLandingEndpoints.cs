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
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// Separate execution-free observation gate. The fixture places the file
// outside the service. This workflow never copies or downloads anything.
internal sealed record AdditionalRootLandingRuntime(bool IsolatedEnabled);

internal static partial class LibraryRootDraftEndpoints
{
    private const string LandingPrefix="openlist.media.internal.additional-root.synthetic-intake.observed-landing-reconciliation.v1:";
    private const string LandingMarker="additional-root-observed-intake-landing-v1";
    private static readonly MemoryCache LandingPlans=new(new MemoryCacheOptions{SizeLimit=32});
    private sealed record LandingCommand(string ReviewRequestId);
    private sealed record LandingReview(IntakeAudit Header,long RowId,string InputDigest,string ResultDigest);
    private sealed record LandingPlan(long Owner,long LibraryId,long DraftId,LandingReview Review,IntakeProof Proof,
        ContentPlaybackAuthProof Auth,long MonotonicStart,DateTimeOffset ExpiresAt);
    private sealed record LandingAudit(string Marker,long Owner,long LibraryId,long DraftId,string RequestId,string TicketDigest,
        string ReviewRequestId,long ReviewRowId,string ReviewInputDigest,string ReviewResultDigest,string OldGeneration,string RetiredGeneration,
        string TargetName,string TargetDigest,string SourceSha256,long Size,string TargetNativeDigest,string StableRootDigest,
        string InventoryDigest,int ExistingCount,DateTimeOffset RecordedAt);
    private sealed record LandingReceipt(long LibraryId,long DraftId,string RequestId,string ReviewRequestId,string OldGeneration,
        string RetiredGeneration,string TargetName,long Size,string ContentSha256,string State,bool HistoricalOnly,
        bool TargetObserved,bool RequiresFreshIndex,bool WriteGrant,bool TransferQueued,bool CatalogCreated,bool PlaybackGrant,DateTimeOffset RecordedAt);

    private static void MapAdditionalRootLanding(this RouteGroupBuilder root)
    {
        var group=root.MapGroup("/libraries/{id:long}/roots/{draftId:long}/intake/landing").WithMetadata(new DisableCorsAttribute());
        group.MapPost("/preview",(long id,long draftId,HttpContext http)=>LandingPreviewAsync(id,draftId,http));
        group.MapPost("/confirm",(long id,long draftId,HttpContext http)=>LandingConfirmAsync(id,draftId,http));
        group.MapGet("/{requestId}",(long id,long draftId,string requestId,HttpContext http)=>LandingStatusAsync(id,draftId,requestId,http));
    }
    private static bool LandingEnabled(HttpContext http)=>IntakeEnabled(http)&&
        http.RequestServices.GetRequiredService<AdditionalRootLandingRuntime>().IsolatedEnabled;
    private static string LandingRootKey(long id,long draft)=>FormattableString.Invariant($"{LandingPrefix}{id}:{draft}:");
    private static string LandingKey(long id,long draft,string req)=>LandingRootKey(id,draft)+req;

    private static async Task<LandingReview?> ReadLandingReviewAsync(long id,long draft,long owner,string request,OpenListDbContext db,CancellationToken ct)
    {
        if(id<=0||draft<=0||owner<=0||!AdditionalScrapeGuid(request))return null;
        var key=IntakeKey(id,draft,request);
        var rows=await db.Set<MediaDecision>().AsNoTracking().Where(r=>r.RequestId==key).Take(2).ToArrayAsync(ct);
        var proof=rows.Length==1?ReadIntakeReceipt(rows[0]):null;
        return proof!=null&&proof.Value.Header.Owner==owner?new(proof.Value.Header,rows[0].Id,Digest(rows[0].Input),Digest(rows[0].Result)):null;
    }
    private static IntakeCommand LandingIntakeCommand(LandingReview review,AdditionalRootIntakeFixture fixture,string? generation=null)=>
        new(generation??review.Header.Generation,fixture.CandidateId,review.Header.TargetName);
    private static bool LandingBaseMatches(LandingReview review,IntakeProof p,AdditionalRootIntakeFixture fixture)
    {
        var h=review.Header;
        return p.Root==h.RootDigest&&p.Index==h.IndexDigest&&LandingCommonMatches(review,p,fixture);
    }
    private static bool LandingCommonMatches(LandingReview review,IntakeProof p,AdditionalRootIntakeFixture fixture)
    {
        var h=review.Header;
        return p.TargetSeal!=null&&p.Directory==h.DirectoryDigest&&p.Publication==h.PublicationDigest&&p.Meta==h.MetaDigest&&
            p.Configuration==h.ConfigurationDigest&&p.SourceIdentity==h.SourceIdentity&&p.SourceSha256==h.SourceSha256&&p.Size==h.Size&&
            Digest(p.TargetPath.ToUpperInvariant())==h.TargetDigest&&Digest(fixture.CandidateId)==h.CandidateDigest&&
            p.TargetSeal.Sha256==h.SourceSha256&&p.TargetSeal.Version.Size==h.Size;
    }
    private static LandingReceipt MakeLandingReceipt(LandingAudit h)=>new(h.LibraryId,h.DraftId,h.RequestId,h.ReviewRequestId,
        h.OldGeneration,h.RetiredGeneration,h.TargetName,h.Size,h.SourceSha256,"observed_requires_reindex",true,true,true,false,false,false,false,h.RecordedAt);
    private static (LandingAudit Header,LandingReceipt Receipt)? ReadLandingReceipt(MediaDecision row)
    {
        if(row.Id<=0||row.RequestId.Length<=100||row.Input is not {Length:>0 and <=8192}||row.Result is not {Length:>0 and <=8192})return null;
        try
        {
            var h=JsonSerializer.Deserialize<LandingAudit>(row.Input);
            if(h==null||h.Marker!=LandingMarker||h.Owner<=0||h.Owner!=row.UserId||h.LibraryId<=0||h.DraftId<=0||
                !AdditionalScrapeGuid(h.RequestId)||!AdditionalScrapeGuid(h.ReviewRequestId)||h.ReviewRowId<=0||
                !AdditionalScrapeGuid(h.OldGeneration)||!AdditionalScrapeGuid(h.RetiredGeneration)||h.OldGeneration==h.RetiredGeneration||
                !IntakeNameValid(h.TargetName)||h.Size is <=0 or >IntakeMaxSize||h.ExistingCount is <0 or >IntakeMaxIndexed||
                !AdditionalScrapeDigest(h.TicketDigest)||!AdditionalScrapeDigest(h.ReviewInputDigest)||!AdditionalScrapeDigest(h.ReviewResultDigest)||
                !AdditionalScrapeDigest(h.TargetDigest)||!AdditionalScrapeDigest(h.SourceSha256)||!AdditionalScrapeDigest(h.TargetNativeDigest)||
                !AdditionalScrapeDigest(h.StableRootDigest)||!AdditionalScrapeDigest(h.InventoryDigest)||
                h.RecordedAt<=DateTimeOffset.UnixEpoch||h.RecordedAt.Offset!=TimeSpan.Zero||
                row.RequestId!=LandingKey(h.LibraryId,h.DraftId,h.RequestId)||JsonSerializer.Serialize(h)!=row.Input)return null;
            var receipt=MakeLandingReceipt(h);
            return JsonSerializer.Serialize(receipt)==row.Result?(h,receipt):null;
        }
        catch(JsonException){return null;}
    }
    private static async Task<LandingReview?> VerifyLandingLinkAsync(LandingAudit h,OpenListDbContext db,CancellationToken ct)
    {
        var review=await ReadLandingReviewAsync(h.LibraryId,h.DraftId,h.Owner,h.ReviewRequestId,db,ct);
        return review!=null&&review.RowId==h.ReviewRowId&&review.InputDigest==h.ReviewInputDigest&&review.ResultDigest==h.ReviewResultDigest&&
            review.Header.Generation==h.OldGeneration&&review.Header.TargetName==h.TargetName&&review.Header.TargetDigest==h.TargetDigest&&
            review.Header.SourceSha256==h.SourceSha256&&review.Header.Size==h.Size?review:null;
    }

    private static async Task<IResult> LandingPreviewAsync(long id,long draftId,HttpContext http)
    {
        if(!LandingEnabled(http))return Results.NotFound();
        var input=await LifecycleInputAsync<LandingCommand>(http,["reviewRequestId"]);
        if(input==null||!AdditionalScrapeGuid(input.ReviewRequestId))return LifecycleFailure("invalid landing review reference",400);
        var services=http.RequestServices;var db=services.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);if(auth==null)return Results.Unauthorized();
        using var maintenance=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var roots=maintenance==null?null:MediaRootOwnershipLease.TryRead(db);
        if(roots==null)return LifecycleFailure("library roots busy",409);
        using var lease=MediaLibraryLease.TryAcquire(db,id);if(lease==null)return LifecycleFailure("library busy",409);
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var token=timeout.Token;var review=await ReadLandingReviewAsync(id,draftId,auth.Value.Actor.Id,input.ReviewRequestId,db,token);
            if(review==null)return LifecycleFailure("landing review unavailable",409);
            var fixture=services.GetRequiredService<AdditionalRootIntakeRuntime>().Fixture!;
            var proof=await CaptureIntakeAsync(id,draftId,auth.Value.Actor.Id,LandingIntakeCommand(review,fixture),fixture,db,
                services.GetRequiredService<MountService>(),token,IntakeTargetState.Observed);
            var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(proof==null||!LandingBaseMatches(review,proof,fixture)||fresh==null||fresh.Value.Proof!=auth.Value.Proof)
                return LifecycleFailure("landed target does not match reviewed evidence",409);
            var clock=services.GetRequiredService<TimeProvider>();var preview=Guid.NewGuid().ToString("N");var expires=clock.GetUtcNow()+PublicationLifecycleLifetime;
            LandingPlans.Set(preview,new LandingPlan(auth.Value.Actor.Id,id,draftId,review,proof,auth.Value.Proof,clock.GetTimestamp(),expires),
                new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(PublicationLifecycleLifetime));
            return LifecycleSuccess(new{previewId=preview,expiresAt=expires,reviewRequestId=input.ReviewRequestId,targetName=review.Header.TargetName,
                size=proof.Size,contentSha256=proof.SourceSha256,targetObserved=true,requiresFreshIndex=true,writeGrant=false,
                transferQueued=false,catalogCreated=false,playbackGrant=false,syntheticFixtureOnly=true});
        }
        catch(Exception ex) when(ex is not OutOfMemoryException and not StackOverflowException)
        {return LifecycleFailure("landing observation unavailable",409);}
    }

    private static async Task<IResult> LandingConfirmAsync(long id,long draftId,HttpContext http)
    {
        if(!LandingEnabled(http))return Results.NotFound();
        var input=await LifecycleInputAsync<Confirmation>(http,["previewId","requestId"]);
        if(input==null||!AdditionalScrapeGuid(input.PreviewId)||!AdditionalScrapeGuid(input.RequestId))
            return LifecycleFailure("invalid landing confirmation",400);
        var services=http.RequestServices;var db=services.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);if(auth==null)return Results.Unauthorized();
        var actor=auth.Value.Actor.Id;var clock=services.GetRequiredService<TimeProvider>();
        using var maintenance=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        if(maintenance==null)return LifecycleFailure("maintenance",409);
        await Gate.WaitAsync(ct);
        try
        {
            using var roots=MediaRootOwnershipLease.TryWrite(db);if(roots==null)return LifecycleFailure("library roots busy",409);
            using var lease=MediaLibraryLease.TryAcquire(db,id);if(lease==null)return LifecycleFailure("library busy",409);
            var key=LandingKey(id,draftId,input.RequestId);var ticket=Digest(input.PreviewId);
            var old=await db.Set<MediaDecision>().AsNoTracking().Where(r=>r.RequestId==key).Take(2).ToArrayAsync(ct);
            if(old.Length!=0)
            {
                var history=old.Length==1?ReadLandingReceipt(old[0]):null;
                var historicalAuth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
                if(historicalAuth==null||historicalAuth.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
                return history!=null&&history.Value.Header.Owner==actor&&history.Value.Header.TicketDigest==ticket&&
                    await VerifyLandingLinkAsync(history.Value.Header,db,ct)!=null?
                    LifecycleSuccess(new{receipt=history.Value.Receipt,replayed=true,historicalOnly=true}):LifecycleFailure("landing history conflict",409);
            }
            if(!LandingPlans.TryGetValue<LandingPlan>(input.PreviewId,out var plan)||plan==null||plan.Owner!=actor||
                plan.LibraryId!=id||plan.DraftId!=draftId||plan.Auth!=auth.Value.Proof||!LifecycleTicketCurrent(plan.MonotonicStart,plan.ExpiresAt,clock))
                return LifecycleFailure("landing preview expired or changed",409);
            var fixture=services.GetRequiredService<AdditionalRootIntakeRuntime>().Fixture!;var mount=services.GetRequiredService<MountService>();
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(30));var token=timeout.Token;
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,token);
            var review=await ReadLandingReviewAsync(id,draftId,actor,plan.Review.Header.RequestId,db,token);
            if(review==null||review!=plan.Review)return LifecycleFailure("original intake evidence changed",409);
            if(await db.Set<MediaDecision>().CountAsync(r=>r.RequestId.Length>100&&r.RequestId.StartsWith(LandingPrefix),token)>=4096)
                return LifecycleFailure("landing audit limit",409);
            var rootKey=LandingRootKey(id,draftId);
            var historyRows=await db.Set<MediaDecision>().AsNoTracking().Where(r=>r.RequestId.Length>100&&r.RequestId.StartsWith(rootKey)).Take(4097).ToArrayAsync(token);
            if(historyRows.Length>4096)return LifecycleFailure("landing history limit",409);
            foreach(var row in historyRows)
            {
                var prior=ReadLandingReceipt(row);
                if(prior==null||prior.Value.Header.ReviewRequestId==review.Header.RequestId||
                    await VerifyLandingLinkAsync(prior.Value.Header,db,token)==null)
                    return LifecycleFailure("landing already reconciled or invalid history",409);
            }
            var command=LandingIntakeCommand(review,fixture);
            var before=await CaptureIntakeAsync(id,draftId,actor,command,fixture,db,mount,token,IntakeTargetState.Observed);
            if(before==null||before!=plan.Proof||!LandingBaseMatches(review,before,fixture)||before.TargetSeal==null)
                return LifecycleFailure("landing evidence changed; preview again",409);
            var grant=await db.MediaRootPilots.SingleOrDefaultAsync(p=>p.LibraryId==id&&p.DraftId==draftId&&
                p.OwnerId==actor&&p.Enabled&&p.Generation==review.Header.Generation&&p.CanonicalGeneration==p.Generation,token);
            if(grant==null)return LifecycleFailure("pilot generation changed",409);
            var retired=Guid.NewGuid().ToString("N");var now=clock.GetUtcNow();
            var audit=new LandingAudit(LandingMarker,actor,id,draftId,input.RequestId,ticket,review.Header.RequestId,review.RowId,
                review.InputDigest,review.ResultDigest,review.Header.Generation,retired,review.Header.TargetName,review.Header.TargetDigest,
                before.SourceSha256,before.Size,Digest(JsonSerializer.Serialize(before.TargetSeal.Version)),before.StableRoot,before.Inventory,
                before.ExistingCount,now);
            var receipt=MakeLandingReceipt(audit);
            var decision=new MediaDecision{UserId=actor,RequestId=key,Input=JsonSerializer.Serialize(audit),Result=JsonSerializer.Serialize(receipt),CreatedAt=now};
            db.Add(decision);
            // The only state change, besides review evidence, is retirement.
            // A fresh ordinary explicit pilot index and canonical projection
            // must be requested independently; no automatic grant is issued.
            grant.Enabled=false;grant.Generation=retired;
            await db.SaveChangesAsync(token);
            var saved=await db.Set<MediaDecision>().AsNoTracking().SingleOrDefaultAsync(r=>r.Id==decision.Id,token);
            var verified=await CaptureIntakeAsync(id,draftId,actor,command,fixture,db,mount,token,IntakeTargetState.Observed,retired);
            var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(saved==null||ReadLandingReceipt(saved)?.Header!=audit||verified!=before||
                await VerifyLandingLinkAsync(audit,db,token)!=review||fresh==null||fresh.Value.Proof!=plan.Auth||
                !LifecycleTicketCurrent(plan.MonotonicStart,plan.ExpiresAt,clock))
                return LifecycleFailure("landing or authorization changed",409);
            await tx.CommitAsync(token);LandingPlans.Remove(input.PreviewId);
            return LifecycleSuccess(new{receipt,replayed=false,historicalOnly=true});
        }
        catch(Exception ex) when(ex is GradeFault or IOException or UnauthorizedAccessException or DbException or DbUpdateException or InvalidOperationException or OperationCanceledException)
        {return LifecycleFailure("landing review unavailable",409);}
        finally{Gate.Release();}
    }

    private static async Task<IResult> LandingStatusAsync(long id,long draftId,string requestId,HttpContext http)
    {
        if(!LandingEnabled(http))return Results.NotFound();
        if(!AdditionalScrapeGuid(requestId)||http.Request.Query.Count!=0)return LifecycleFailure("invalid landing history request",400);
        var services=http.RequestServices;var db=services.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);if(auth==null)return Results.Unauthorized();
        using var maintenance=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var roots=maintenance==null?null:MediaRootOwnershipLease.TryRead(db);
        if(roots==null)return LifecycleFailure("library roots busy",409);
        using var lease=MediaLibraryLease.TryAcquire(db,id);if(lease==null)return LifecycleFailure("library busy",409);
        try
        {
            var key=LandingKey(id,draftId,requestId);
            var rows=await db.Set<MediaDecision>().AsNoTracking().Where(r=>r.RequestId==key).Take(2).ToArrayAsync(ct);
            var historical=rows.Length==1?ReadLandingReceipt(rows[0]):null;
            if(historical==null||historical.Value.Header.Owner!=auth.Value.Actor.Id)return LifecycleFailure("landing receipt unavailable",409);
            var h=historical.Value.Header;var review=await VerifyLandingLinkAsync(h,db,ct);
            if(review==null)return LifecycleFailure("landing review evidence invalid",409);
            var grant=await db.MediaRootPilots.AsNoTracking().SingleOrDefaultAsync(p=>p.LibraryId==id&&p.DraftId==draftId&&p.OwnerId==h.Owner,ct);
            string state="requires_fresh_index";bool verified=false;long? file=null,item=null;string? generation=null;
            if(grant is {Enabled:true}&&grant.Generation!=h.OldGeneration&&grant.Generation!=h.RetiredGeneration)
            {
                state=grant.CanonicalGeneration==grant.Generation?"indexed_not_verified":"requires_canonical";
                if(grant.CanonicalGeneration==grant.Generation)
                {
                    var fixture=services.GetRequiredService<AdditionalRootIntakeRuntime>().Fixture!;
                    using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(15));
                    var proof=await CaptureIntakeAsync(id,draftId,h.Owner,LandingIntakeCommand(review,fixture,grant.Generation),fixture,db,
                        services.GetRequiredService<MountService>(),timeout.Token,IntakeTargetState.Indexed);
                    if(proof!=null&&LandingCommonMatches(review,proof,fixture)&&proof.StableRoot==h.StableRootDigest&&proof.Inventory==h.InventoryDigest&&
                        proof.ExistingCount==h.ExistingCount&&proof.TargetSeal!=null&&Digest(JsonSerializer.Serialize(proof.TargetSeal.Version))==h.TargetNativeDigest&&
                        proof.TargetFileId>0&&proof.TargetItemId>0)
                    {state="verified_indexed";verified=true;file=proof.TargetFileId;item=proof.TargetItemId;generation=grant.Generation;}
                }
            }
            var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
            return LifecycleSuccess(new{receipt=historical.Value.Receipt,state,verifiedIndexed=verified,
                currentGeneration=generation,fileId=file,itemId=item,writeGrant=false,playbackGrant=false,readOnly=true});
        }
        catch(Exception ex) when(ex is not OutOfMemoryException and not StackOverflowException)
        {return LifecycleFailure("landing status unavailable",409);}
    }
}
