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

// Explicit owner reconciliation of a durable, known no-native-call observation.
internal sealed record AdditionalRootRejectedReconciliationRuntime(bool IsolatedEnabled);

internal static partial class LibraryRootDraftEndpoints
{
    private static readonly MemoryCache RejectedReconciliationPlans=new(new MemoryCacheOptions{SizeLimit=32});
    private sealed record RejectedReconciliationInput(string IntentRequestId);
    private sealed record RejectedReconciliationConfirm(string IntentRequestId,string PreviewId,string RequestId);
    private sealed record RejectedReconciliationSnapshot(RenameResolutionSnapshot Review,AdditionalRenameExecutionLedger.RejectedEvidence Evidence,string Fingerprint);
    private sealed record RejectedReconciliationPlan(long Owner,long LibraryId,long DraftId,long ItemId,long FileId,Guid Intent,
        long AuditRowId,string AuditInput,string AuditResult,string Generation,string Review,
        ContentPlaybackAuthProof Auth,long MonotonicStart,DateTimeOffset ExpiresAt);

    private static void MapAdditionalRootRejectedReconciliation(this RouteGroupBuilder root)
    {
        var group=root.MapGroup("/libraries/{id:long}/roots/{draftId:long}/canonical/items/{itemId:long}/files/{fileId:long}/rename/execution/rejected-reconciliation")
            .WithMetadata(new DisableCorsAttribute());
        group.MapPost("/preview",(long id,long draftId,long itemId,long fileId,HttpContext http)=>RejectedReconciliationPreviewAsync(id,draftId,itemId,fileId,http));
        group.MapPost("/confirm",(long id,long draftId,long itemId,long fileId,HttpContext http)=>RejectedReconciliationConfirmAsync(id,draftId,itemId,fileId,http));
        group.MapGet("/{intentRequestId:guid}",(long id,long draftId,long itemId,long fileId,Guid intentRequestId,HttpContext http)=>
            RejectedReconciliationHistoryAsync(id,draftId,itemId,fileId,intentRequestId,http));
    }
    private static bool RejectedReconciliationEnabled(HttpContext http,bool mutation)
    {
        http.Response.Headers.CacheControl="no-store";http.Response.Headers.XContentTypeOptions="nosniff";http.Response.Headers["Referrer-Policy"]="no-referrer";
        return http.RequestServices.GetRequiredService<AdditionalRootRejectedReconciliationRuntime>().IsolatedEnabled&&
            (!mutation||http.RequestServices.GetRequiredService<AdditionalRootRenameExecutionRuntime>().IsolatedEnabled&&
                http.RequestServices.GetRequiredService<AdditionalRootRenameRuntime>().IsolatedEnabled)&&ContentPlaybackGrantEndpoints.Local(http);
    }

    private static async Task<RejectedReconciliationSnapshot?> CaptureRejectedReconciliationAsync(long id,long draftId,long itemId,long fileId,
        Guid intent,long actor,OpenListDbContext db,MountService mount,bool pending,CancellationToken ct)
    {
        var audit=await RenameResolutionAuditAsync(db,id,draftId,itemId,fileId,intent,actor,ct);
        var a=audit==null?null:AdditionalRenameExecutionLedger.Read(audit);
        if(a==null||pending&&!await AdditionalRenameExecutionLedger.SoleRejectedPendingAsync(db,a.Value.Header,ct))return null;
        var evidence=await AdditionalRenameExecutionLedger.RejectedEvidenceAsync(db,audit!,ct);
        if(evidence==null)return null;
        var review=await CaptureRenameResolutionAsync(id,draftId,itemId,fileId,intent,actor,db,mount,false,ct);
        if(review==null||review.Audit.Id!=audit!.Id||review.Audit.Input!=audit.Input||review.Audit.Result!=audit.Result)return null;
        return new(review,evidence,Digest(JsonSerializer.Serialize(new{review.Fingerprint,
            attempt=evidence.Attempt.Id,attemptInput=Digest(evidence.Attempt.Input),attemptResult=Digest(evidence.Attempt.Result),
            outcome=evidence.Outcome.Id,outcomeInput=Digest(evidence.Outcome.Input),outcomeResult=Digest(evidence.Outcome.Result)})));
    }
    private static bool RejectedReconciliationMatches(RejectedReconciliationSnapshot p,RejectedReconciliationPlan plan,string generation)=>
        p.Review.Audit.Id==plan.AuditRowId&&Digest(p.Review.Audit.Input)==plan.AuditInput&&Digest(p.Review.Audit.Result)==plan.AuditResult&&
        p.Review.Generation==generation&&p.Fingerprint==plan.Review;

    private static async Task<(AdditionalRenameExecutionLedger.RejectedReconciliationHeader Header,
        AdditionalRenameExecutionLedger.RejectedReconciliationReceipt Receipt)?> ReadRejectedReconciliationHistoryAsync(
        OpenListDbContext db,long id,long draftId,long itemId,long fileId,Guid intent,long actor,CancellationToken ct)
    {
        var audit=await RenameResolutionAuditAsync(db,id,draftId,itemId,fileId,intent,actor,ct);
        var original=audit==null?null:AdditionalRenameExecutionLedger.Read(audit);
        if(original==null||await AdditionalRenameExecutionLedger.PreparationAsync(db,original.Value.Header,ct)==null)return null;
        var h=original.Value.Header;
        var evidence=await AdditionalRenameExecutionLedger.RejectedEvidenceAsync(db,audit!,ct);
        if(evidence==null||await AdditionalRenameExecutionLedger.ResolutionRows(db).AnyAsync(r=>r.RequestId==
            AdditionalRenameExecutionLedger.ResolutionKey(id,draftId,itemId,fileId,intent),ct))return null;
        var q=AdditionalRenameExecutionLedger.RejectedReconciliationRows(db).Where(r=>r.RequestId==AdditionalRenameExecutionLedger.RejectedReconciliationKey(h));
        if(await q.AnyAsync(r=>r.Input.Length>AdditionalRenameExecutionLedger.MaxRecordChars||r.Result.Length>AdditionalRenameExecutionLedger.MaxRecordChars,ct))return null;
        var rows=await q.Take(2).ToArrayAsync(ct);
        return rows.Length==1?AdditionalRenameExecutionLedger.ReadRejectedReconciliation(rows[0],evidence.Outcome,evidence.Attempt,audit!):null;
    }

    private static async Task<IResult> RejectedReconciliationPreviewAsync(long id,long draftId,long itemId,long fileId,HttpContext http)
    {
        if(!RejectedReconciliationEnabled(http,true))return Results.NotFound();
        var input=await LifecycleInputAsync<RejectedReconciliationInput>(http,["intentRequestId"]);
        if(input==null||!Guid.TryParseExact(input.IntentRequestId,"N",out var intent)||intent==Guid.Empty)return LifecycleFailure("invalid reconciliation request",400);
        var services=http.RequestServices;var db=services.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);if(auth==null)return Results.Unauthorized();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        if(roots==null)return LifecycleFailure("library roots busy",409);
        using var lease=MediaLibraryLease.TryAcquire(db,id);
        if(lease==null)return LifecycleFailure("library busy",409);
        try
        {
            var snapshot=await CaptureRejectedReconciliationAsync(id,draftId,itemId,fileId,intent,auth.Value.Actor.Id,db,services.GetRequiredService<MountService>(),true,ct);
            if(snapshot==null)return LifecycleFailure("only a known pre-native rejection can be reconciled",409);
            var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
            var clock=services.GetRequiredService<TimeProvider>();var token=Guid.NewGuid().ToString("N");var expiry=clock.GetUtcNow()+PublicationLifecycleLifetime;
            var review=snapshot.Review;
            var plan=new RejectedReconciliationPlan(auth.Value.Actor.Id,id,draftId,itemId,fileId,intent,review.Audit.Id,
                Digest(review.Audit.Input),Digest(review.Audit.Result),review.Generation,snapshot.Fingerprint,auth.Value.Proof,clock.GetTimestamp(),expiry);
            RejectedReconciliationPlans.Set(token,plan,new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(PublicationLifecycleLifetime));
            return LifecycleSuccess(new{previewId=token,expiresAt=expiry,intentRequestId=intent.ToString("N"),willReconcileRejected=true,
                historicalAttemptRecorded=true,nativeCalled=false,writeGrant=false,pilotEnabled=false,requiresFreshIndex=true,sourceFilesUnchanged=true});
        }
        catch(Exception ex) when(ex is GradeFault or IOException or UnauthorizedAccessException or DbException or InvalidOperationException)
        {return LifecycleFailure("reconciliation review unavailable",409);}
    }

    private static async Task<IResult> RejectedReconciliationHistoryAsync(long id,long draftId,long itemId,long fileId,Guid intent,HttpContext http)
    {
        if(!RejectedReconciliationEnabled(http,false))return Results.NotFound();
        if(http.Request.Query.Count!=0||intent==Guid.Empty)return LifecycleFailure("invalid reconciliation history request",400);
        var db=http.RequestServices.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);if(auth==null)return Results.Unauthorized();
        var parsed=await ReadRejectedReconciliationHistoryAsync(db,id,draftId,itemId,fileId,intent,auth.Value.Actor.Id,ct);
        var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
        if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
        return parsed==null?Results.NotFound():LifecycleSuccess(new{receipt=parsed.Value.Receipt,historicalOnly=true});
    }

    private static async Task<IResult> RejectedReconciliationConfirmAsync(long id,long draftId,long itemId,long fileId,HttpContext http)
    {
        if(!RejectedReconciliationEnabled(http,true))return Results.NotFound();
        var input=await LifecycleInputAsync<RejectedReconciliationConfirm>(http,["intentRequestId","previewId","requestId"]);
        if(input==null||!Guid.TryParseExact(input.IntentRequestId,"N",out var intent)||intent==Guid.Empty||
            !Guid.TryParseExact(input.PreviewId,"N",out _)||!Guid.TryParseExact(input.RequestId,"N",out var request)||request==Guid.Empty)
            return LifecycleFailure("invalid reconciliation confirmation",400);
        var services=http.RequestServices;var db=services.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);if(auth==null)return Results.Unauthorized();
        var actor=auth.Value.Actor.Id;var clock=services.GetRequiredService<TimeProvider>();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        if(permit==null)return LifecycleFailure("maintenance",409);
        await Gate.WaitAsync(ct);
        try
        {
            using var roots=MediaRootOwnershipLease.TryWrite(db);
            if(roots==null)return LifecycleFailure("library roots busy",409);
            using var lease=MediaLibraryLease.TryAcquire(db,id);
            if(lease==null)return LifecycleFailure("library busy",409);
            var ticketDigest=Digest(input.PreviewId);
            var audit=await RenameResolutionAuditAsync(db,id,draftId,itemId,fileId,intent,actor,ct);
            var original=audit==null?null:AdditionalRenameExecutionLedger.Read(audit);
            if(original==null)return LifecycleFailure("quarantine unavailable",409);
            var key=AdditionalRenameExecutionLedger.RejectedReconciliationKey(original.Value.Header);
            if(await AdditionalRenameExecutionLedger.RejectedReconciliationRows(db).AnyAsync(r=>r.RequestId==key,ct))
            {
                var parsed=await ReadRejectedReconciliationHistoryAsync(db,id,draftId,itemId,fileId,intent,actor,ct);
                var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
                if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
                return parsed!=null&&parsed.Value.Header.TicketDigest==ticketDigest&&parsed.Value.Header.RequestId==request.ToString("N")?
                    LifecycleSuccess(new{receipt=parsed.Value.Receipt,replayed=true,historicalOnly=true}):
                    LifecycleFailure("reconciliation request conflicts with history",409);
            }
            if(!RejectedReconciliationPlans.TryGetValue<RejectedReconciliationPlan>(input.PreviewId,out var plan)||plan==null||plan.Owner!=actor||
                plan.LibraryId!=id||plan.DraftId!=draftId||plan.ItemId!=itemId||plan.FileId!=fileId||plan.Intent!=intent||
                plan.Auth!=auth.Value.Proof||!LifecycleTicketCurrent(plan.MonotonicStart,plan.ExpiresAt,clock))
                return LifecycleFailure("reconciliation review expired or changed",409);
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            if(await AdditionalRenameExecutionLedger.RejectedReconciliationRows(db).CountAsync(ct)>=AdditionalRenameExecutionLedger.MaxRows)
                return LifecycleFailure("reconciliation audit limit reached",409);
            var mount=services.GetRequiredService<MountService>();
            var snapshot=await CaptureRejectedReconciliationAsync(id,draftId,itemId,fileId,intent,actor,db,mount,true,ct);
            if(snapshot==null||!RejectedReconciliationMatches(snapshot,plan,plan.Generation))return LifecycleFailure("quarantine proof changed; preview again",409);
            var grant=await db.MediaRootPilots.SingleOrDefaultAsync(p=>p.LibraryId==id&&p.DraftId==draftId&&p.OwnerId==actor,ct);
            if(grant==null||grant.Enabled||grant.Generation!=plan.Generation)return LifecycleFailure("quarantine changed",409);
            var a=snapshot.Review.Header;var e=snapshot.Evidence;
            var h=new AdditionalRenameExecutionLedger.RejectedReconciliationHeader(AdditionalRenameExecutionLedger.RejectedReconciliationMarker,
                actor,id,draftId,itemId,fileId,intent.ToString("N"),request.ToString("N"),ticketDigest,snapshot.Review.Audit.Id,plan.AuditInput,plan.AuditResult,
                e.Attempt.Id,Digest(e.Attempt.Input),Digest(e.Attempt.Result),e.Outcome.Id,Digest(e.Outcome.Input),Digest(e.Outcome.Result),
                a.PreparedInputDigest,a.PreparedResultDigest,a.ProofDigest,plan.Review,grant.Generation,Guid.NewGuid().ToString("N"),clock.GetUtcNow());
            var receipt=AdditionalRenameExecutionLedger.CreateRejectedReconciliationReceipt(h);
            // No catalog rebind or native operation. Preserve old paths and
            // IDs and require a separate explicit fresh index for access.
            grant.Generation=h.DisabledGeneration;
            var row=new MediaDecision{UserId=actor,RequestId=key,Input=JsonSerializer.Serialize(h),
                Result=JsonSerializer.Serialize(receipt),CreatedAt=h.RecordedAt};
            db.Add(row);await db.SaveChangesAsync(ct);
            var saved=await ReadRejectedReconciliationHistoryAsync(db,id,draftId,itemId,fileId,intent,actor,ct);
            if(saved==null||saved.Value.Header!=h||await AdditionalRenameExecutionLedger.BlocksRootAsync(db,id,draftId,ct))
                return LifecycleFailure("reconciliation audit changed; confirm again",409);
            var post=await CaptureRejectedReconciliationAsync(id,draftId,itemId,fileId,intent,actor,db,mount,false,ct);
            if(post==null||!RejectedReconciliationMatches(post,plan,h.DisabledGeneration))return LifecycleFailure("reconciliation evidence changed; confirm again",409);
            var current=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(current==null||current.Value.Proof!=plan.Auth||!LifecycleTicketCurrent(plan.MonotonicStart,plan.ExpiresAt,clock))
                return LifecycleFailure("authorization changed",409);
            await tx.CommitAsync(ct);RejectedReconciliationPlans.Remove(input.PreviewId);
            return LifecycleSuccess(new{receipt,replayed=false,historicalOnly=true});
        }
        catch(Exception ex) when(ex is GradeFault or IOException or UnauthorizedAccessException or DbException or DbUpdateException or InvalidOperationException)
        {return LifecycleFailure("reconciliation unavailable",409);}
        finally{Gate.Release();}
    }
}