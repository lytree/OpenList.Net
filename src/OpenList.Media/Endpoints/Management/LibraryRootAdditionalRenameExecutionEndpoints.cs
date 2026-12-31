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

// This stage ends after durable quarantine. It has no native executor,
// delegate, worker or recovery path that can move a file.
internal sealed record AdditionalRootRenameExecutionRuntime(bool IsolatedEnabled);

internal static partial class LibraryRootDraftEndpoints
{
    private static readonly MemoryCache RenameExecutionPlans=new(new MemoryCacheOptions{SizeLimit=32});
    private sealed record RenameExecutionInput(string IntentRequestId);
    private sealed record RenameExecutionConfirm(string IntentRequestId,string PreviewId,string RequestId);
    private sealed record RenameExecutionPreparation(MediaDecision Row,AdditionalRenameIntent Intent,AdditionalRenameProof Proof,PilotContext Context);
    private sealed record RenameExecutionPlan(long OwnerId,long LibraryId,long DraftId,long ItemId,long FileId,Guid IntentRequest,
        long PreparedRowId,string PreparedInputDigest,string PreparedResultDigest,string ProofDigest,
        ContentPlaybackAuthProof Auth,long MonotonicStart,DateTimeOffset ExpiresAt);

    private static void MapAdditionalRootRenameExecution(this RouteGroupBuilder root)
    {
        var group=root.MapGroup("/libraries/{id:long}/roots/{draftId:long}/canonical/items/{itemId:long}/files/{fileId:long}/rename/execution")
            .WithMetadata(new DisableCorsAttribute());
        group.MapPost("/preview",(long id,long draftId,long itemId,long fileId,HttpContext http)=>RenameExecutionPreviewAsync(id,draftId,itemId,fileId,http));
        group.MapPost("/confirm",(long id,long draftId,long itemId,long fileId,HttpContext http)=>RenameExecutionConfirmAsync(id,draftId,itemId,fileId,http));
        group.MapGet("/{intentRequestId:guid}",(long id,long draftId,long itemId,long fileId,Guid intentRequestId,HttpContext http)=>
            RenameExecutionHistoryAsync(id,draftId,itemId,fileId,intentRequestId,http));
    }

    private static bool RenameExecutionEnabled(HttpContext http,bool mutation)
    {
        http.Response.Headers.CacheControl="no-store";http.Response.Headers.XContentTypeOptions="nosniff";http.Response.Headers["Referrer-Policy"]="no-referrer";
        return http.RequestServices.GetRequiredService<AdditionalRootRenameExecutionRuntime>().IsolatedEnabled&&
            (!mutation||http.RequestServices.GetRequiredService<AdditionalRootRenameRuntime>().IsolatedEnabled)&&ContentPlaybackGrantEndpoints.Local(http);
    }

    private static async Task<RenameExecutionPreparation?> CaptureRenameExecutionAsync(long id,long draftId,long itemId,long fileId,Guid intentRequest,
        long owner,OpenListDbContext db,MountService mount,CancellationToken ct)
    {
        if(id<=0||draftId<=0||itemId<=0||fileId<=0||owner<=0||intentRequest==Guid.Empty||
            await AdditionalRenameExecutionLedger.BlocksRootAsync(db,id,draftId,ct))return null;
        var key=RenameRequestKey(id,draftId,itemId,fileId,intentRequest);
        var row=await db.Set<MediaDecision>().AsNoTracking().SingleOrDefaultAsync(r=>r.UserId==owner&&r.RequestId==key&&
            r.Input.Length<=AdditionalRenameExecutionLedger.MaxRecordChars&&r.Result.Length<=AdditionalRenameExecutionLedger.MaxRecordChars,ct);
        var intent=row==null?null:ReadRenameIntent(row,id,draftId,itemId,fileId,owner);
        var receipt=intent==null?null:ReadRenameReceipt(row!,intent,intentRequest);
        if(intent==null||receipt==null||NormalizeAdditionalRename(intent.Command)==null||intent.Proof==null||
            JsonSerializer.Serialize(intent)!=row!.Input||JsonSerializer.Serialize(receipt)!=row.Result)return null;
        var proof=await CaptureAdditionalRenameAsync(id,draftId,itemId,fileId,owner,intent.Command,db,mount,ct);
        if(proof==null||AdditionalRenameExecutionLedger.Digest(JsonSerializer.Serialize(proof))!=
            AdditionalRenameExecutionLedger.Digest(JsonSerializer.Serialize(intent.Proof)))return null;
        var valid=await ResolvePilot(id,draftId,intent.Command.Generation,owner,db,mount,ct);
        if(valid==null||valid.Value.Grant.CanonicalGeneration!=intent.Command.Generation)return null;
        return new(row,intent,proof,valid.Value.Context);
    }

    private static bool RenameExecutionMatches(RenameExecutionPreparation p,RenameExecutionPlan plan)=>
        p.Row.Id==plan.PreparedRowId&&AdditionalRenameExecutionLedger.Digest(p.Row.Input)==plan.PreparedInputDigest&&
        AdditionalRenameExecutionLedger.Digest(p.Row.Result)==plan.PreparedResultDigest&&
        AdditionalRenameExecutionLedger.Digest(JsonSerializer.Serialize(p.Proof))==plan.ProofDigest;

    private static async Task<IResult> RenameExecutionPreviewAsync(long id,long draftId,long itemId,long fileId,HttpContext http)
    {
        if(!RenameExecutionEnabled(http,true))return Results.NotFound();
        var command=await LifecycleInputAsync<RenameExecutionInput>(http,["intentRequestId"]);
        if(command==null||!Guid.TryParseExact(command.IntentRequestId,"N",out var intent)||intent==Guid.Empty)
            return LifecycleFailure("invalid execution review request",400);
        var services=http.RequestServices;var db=services.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
        if(auth==null)return Results.Unauthorized();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        if(roots==null)return LifecycleFailure("library roots busy",409);
        using var lease=MediaLibraryLease.TryAcquire(db,id);
        if(lease==null)return LifecycleFailure("library busy",409);
        try
        {
            var prepared=await CaptureRenameExecutionAsync(id,draftId,itemId,fileId,intent,auth.Value.Actor.Id,db,services.GetRequiredService<MountService>(),ct);
            if(prepared==null)return LifecycleFailure("prepared intent is unavailable, stale, or quarantined",409);
            var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
            var clock=services.GetRequiredService<TimeProvider>();var token=Guid.NewGuid().ToString("N");var expiry=clock.GetUtcNow()+PublicationLifecycleLifetime;
            var plan=new RenameExecutionPlan(auth.Value.Actor.Id,id,draftId,itemId,fileId,intent,prepared.Row.Id,
                AdditionalRenameExecutionLedger.Digest(prepared.Row.Input),AdditionalRenameExecutionLedger.Digest(prepared.Row.Result),
                AdditionalRenameExecutionLedger.Digest(JsonSerializer.Serialize(prepared.Proof)),auth.Value.Proof,clock.GetTimestamp(),expiry);
            RenameExecutionPlans.Set(token,plan,new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(PublicationLifecycleLifetime));
            return LifecycleSuccess(new{previewId=token,expiresAt=expiry,intentRequestId=intent.ToString("N"),willQuarantine=true,
                before=prepared.Proof.OldPath,after=prepared.Proof.NewPath,nativeExecutionEnabled=false,writeGrant=false,
                sourceFilesUnchanged=true,requiresManualReview=true});
        }
        catch(Exception ex) when(ex is GradeFault or IOException or UnauthorizedAccessException or DbException or InvalidOperationException)
        {return LifecycleFailure("execution review unavailable",409);}
    }

    private static async Task<IResult> RenameExecutionHistoryAsync(long id,long draftId,long itemId,long fileId,Guid intent,HttpContext http)
    {
        if(!RenameExecutionEnabled(http,false))return Results.NotFound();
        if(http.Request.Query.Count!=0||intent==Guid.Empty)return LifecycleFailure("invalid execution history request",400);
        var db=http.RequestServices.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
        if(auth==null)return Results.Unauthorized();
        var actor=auth.Value.Actor.Id;var key=AdditionalRenameExecutionLedger.Key(id,draftId,itemId,fileId,intent);
        var row=await db.Set<MediaDecision>().AsNoTracking().SingleOrDefaultAsync(r=>r.UserId==actor&&r.RequestId==key&&
            r.Input.Length<=AdditionalRenameExecutionLedger.MaxRecordChars&&r.Result.Length<=AdditionalRenameExecutionLedger.MaxRecordChars,ct);
        var parsed=row==null?null:AdditionalRenameExecutionLedger.Read(row);
        var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
        if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
        var nativeBoundaryPresentForRoot=await AdditionalRenameExecutionLedger.NativeBoundaryExistsAsync(db,id,draftId,ct);
        return parsed==null?Results.NotFound():LifecycleSuccess(new{receipt=parsed.Value.Receipt,historicalOnly=true,nativeExecutionEnabled=false,nativeBoundaryPresentForRoot});
    }

    private static async Task<bool> RenameExecutionContextCurrentAsync(RenameExecutionPreparation preparation,OpenListDbContext db,MountService mount,CancellationToken ct)
    {
        // This deliberately does not resolve a quarantined pilot. Check the
        // reservation and configuration observation without granting access.
        var state=await ReadAsync(db,ct);
        if(Digest(JsonSerializer.Serialize(state))!=Digest(JsonSerializer.Serialize(preparation.Context.State)))return false;
        var draft=state.Drafts.SingleOrDefault(d=>d.Id==preparation.Intent.DraftId&&d.LibraryId==preparation.Intent.LibraryId);
        var primary=state.Primary.SingleOrDefault(r=>r.Id==preparation.Intent.LibraryId);
        var library=await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(l=>l.Id==preparation.Intent.LibraryId,ct);
        if(draft==null||primary==null||library is not {Private:true})return false;
        var scope=await GetReservationProofAsync(state,draft,db,mount,ct);
        return scope!=null&&scope==preparation.Context.Scope&&
            PilotContract(new PilotContext(state,draft,primary,library,scope))==PilotContract(preparation.Context)&&
            await AdditionalMetadataPublicationAsync(db,preparation.Intent.LibraryId,preparation.Intent.OwnerId,ct)==preparation.Proof.Publication&&
            await PublicationMetaFingerprintAsync(db,ct)==preparation.Proof.Meta;
    }

    private static async Task<IResult> RenameExecutionConfirmAsync(long id,long draftId,long itemId,long fileId,HttpContext http)
    {
        if(!RenameExecutionEnabled(http,true))return Results.NotFound();
        var input=await LifecycleInputAsync<RenameExecutionConfirm>(http,["intentRequestId","previewId","requestId"]);
        if(input==null||!Guid.TryParseExact(input.IntentRequestId,"N",out var intent)||intent==Guid.Empty||
            !Guid.TryParseExact(input.PreviewId,"N",out _)||!Guid.TryParseExact(input.RequestId,"N",out var request)||request==Guid.Empty)
            return LifecycleFailure("invalid execution confirmation",400);
        var services=http.RequestServices;var db=services.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
        if(auth==null)return Results.Unauthorized();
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
            var key=AdditionalRenameExecutionLedger.Key(id,draftId,itemId,fileId,intent);
            var ticketDigest=AdditionalRenameExecutionLedger.Digest(input.PreviewId);
            var existing=await db.Set<MediaDecision>().AsNoTracking().SingleOrDefaultAsync(r=>r.UserId==actor&&r.RequestId==key&&
                r.Input.Length<=AdditionalRenameExecutionLedger.MaxRecordChars&&r.Result.Length<=AdditionalRenameExecutionLedger.MaxRecordChars,ct);
            if(existing!=null)
            {
                var parsed=AdditionalRenameExecutionLedger.Read(existing);
                var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
                if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
                var nativeBoundaryPresentForRoot=await AdditionalRenameExecutionLedger.NativeBoundaryExistsAsync(db,id,draftId,ct);
                return parsed!=null&&parsed.Value.Header.TicketDigest==ticketDigest&&parsed.Value.Header.ExecutionRequestId==request.ToString("N")?
                    LifecycleSuccess(new{receipt=parsed.Value.Receipt,replayed=true,historicalOnly=true,nativeExecutionEnabled=false,nativeBoundaryPresentForRoot}):
                    LifecycleFailure("execution request conflicts with retained audit",409);
            }
            if(!RenameExecutionPlans.TryGetValue<RenameExecutionPlan>(input.PreviewId,out var plan)||plan==null||plan.OwnerId!=actor||
                plan.LibraryId!=id||plan.DraftId!=draftId||plan.ItemId!=itemId||plan.FileId!=fileId||plan.IntentRequest!=intent||
                plan.Auth!=auth.Value.Proof||!LifecycleTicketCurrent(plan.MonotonicStart,plan.ExpiresAt,clock))
                return LifecycleFailure("execution review expired or changed",409);
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            if(await AdditionalRenameExecutionLedger.ReservedRows(db).CountAsync(ct)>=AdditionalRenameExecutionLedger.MaxRows)
                return LifecycleFailure("execution audit limit reached",409);
            var mount=services.GetRequiredService<MountService>();
            var prep=await CaptureRenameExecutionAsync(id,draftId,itemId,fileId,intent,actor,db,mount,ct);
            if(prep==null||!RenameExecutionMatches(prep,plan))return LifecycleFailure("prepared intent or source changed; preview again",409);
            var grant=await db.MediaRootPilots.SingleOrDefaultAsync(p=>p.LibraryId==id&&p.DraftId==draftId&&p.OwnerId==actor,ct);
            if(grant==null||!grant.Enabled||grant.Generation!=prep.Intent.Command.Generation||grant.CanonicalGeneration!=grant.Generation)
                return LifecycleFailure("current pilot changed",409);
            var header=new AdditionalRenameExecutionLedger.Header(AdditionalRenameExecutionLedger.Marker,actor,id,draftId,itemId,fileId,
                plan.PreparedRowId,intent.ToString("N"),request.ToString("N"),ticketDigest,plan.PreparedInputDigest,plan.PreparedResultDigest,plan.ProofDigest,
                grant.Generation,Guid.NewGuid().ToString("N"),prep.Intent.Command.ExpectedRevision,prep.Intent.Command.ExpectedFileRevision,
                grant.ReservationIdentity,grant.ReservationVersion,clock.GetUtcNow());
            var receipt=AdditionalRenameExecutionLedger.CreateReceipt(header);
            // No external operation follows this commit in 44C2. Quarantine
            // and one-shot 'attempting' evidence are persisted together;
            // the effective state is review_required even after restart.
            grant.Enabled=false;grant.Generation=header.QuarantineGeneration;
            var audit=new MediaDecision{UserId=actor,RequestId=key,Input=JsonSerializer.Serialize(header),
                Result=JsonSerializer.Serialize(receipt),CreatedAt=header.RecordedAt};
            db.Add(audit);await db.SaveChangesAsync(ct);
            var check=await db.Set<MediaDecision>().AsNoTracking().SingleOrDefaultAsync(r=>r.Id==audit.Id,ct);
            var saved=check==null?null:AdditionalRenameExecutionLedger.Read(check);
            if(saved==null||saved.Value.Header!=header||!await AdditionalRenameExecutionLedger.QuarantineRetainedAsync(db,header,true,ct)||
                !await RenameExecutionContextCurrentAsync(prep,db,mount,ct)||
                AdditionalMetadataNativeProof(prep.Proof.OldPath,prep.Proof.Size,prep.Proof.Stamp,mount)!=prep.Proof.Native||
                !AdditionalRenameTargetAbsent(prep.Proof.OldPath,prep.Proof.NewPath,mount,ct))
                return LifecycleFailure("quarantine evidence changed; confirm again",409);
            var current=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(current==null||current.Value.Proof!=plan.Auth||!LifecycleTicketCurrent(plan.MonotonicStart,plan.ExpiresAt,clock))
                return LifecycleFailure("authorization changed",409);
            await tx.CommitAsync(ct);
            RenameExecutionPlans.Remove(input.PreviewId);
            return LifecycleSuccess(new{receipt,replayed=false,historicalOnly=true,nativeExecutionEnabled=false});
        }
        catch(Exception ex) when(ex is GradeFault or IOException or UnauthorizedAccessException or DbException or DbUpdateException or InvalidOperationException)
        {return LifecycleFailure("execution quarantine unavailable",409);}
        finally{Gate.Release();}
    }
}
