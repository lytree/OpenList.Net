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

// Explicit cancellation of an exact unexecuted quarantine only. No physical
// action, catalog rebind, automatic retry or activation is performed.
internal sealed record AdditionalRootRenameResolutionRuntime(bool IsolatedEnabled);

internal static partial class LibraryRootDraftEndpoints
{
    private static readonly MemoryCache RenameResolutionPlans=new(new MemoryCacheOptions{SizeLimit=32});
    private sealed record RenameResolutionInput(string IntentRequestId);
    private sealed record RenameResolutionConfirm(string IntentRequestId,string PreviewId,string RequestId);
    private sealed record RenameResolutionSnapshot(MediaDecision Audit,AdditionalRenameExecutionLedger.Header Header,
        string Generation,string Fingerprint,AdditionalRenameProof Source);
    private sealed record RenameResolutionPlan(long Owner,long LibraryId,long DraftId,long ItemId,long FileId,Guid Intent,
        long AuditRowId,string AuditInput,string AuditResult,string Generation,string Review,
        ContentPlaybackAuthProof Auth,long MonotonicStart,DateTimeOffset ExpiresAt);

    private static void MapAdditionalRootRenameResolution(this RouteGroupBuilder root)
    {
        var group=root.MapGroup("/libraries/{id:long}/roots/{draftId:long}/canonical/items/{itemId:long}/files/{fileId:long}/rename/execution/resolution")
            .WithMetadata(new DisableCorsAttribute());
        group.MapPost("/preview",(long id,long draftId,long itemId,long fileId,HttpContext http)=>RenameResolutionPreviewAsync(id,draftId,itemId,fileId,http));
        group.MapPost("/confirm",(long id,long draftId,long itemId,long fileId,HttpContext http)=>RenameResolutionConfirmAsync(id,draftId,itemId,fileId,http));
        group.MapGet("/{intentRequestId:guid}",(long id,long draftId,long itemId,long fileId,Guid intentRequestId,HttpContext http)=>
            RenameResolutionHistoryAsync(id,draftId,itemId,fileId,intentRequestId,http));
    }
    private static bool RenameResolutionEnabled(HttpContext http,bool mutation)
    {
        http.Response.Headers.CacheControl="no-store";http.Response.Headers.XContentTypeOptions="nosniff";http.Response.Headers["Referrer-Policy"]="no-referrer";
        return http.RequestServices.GetRequiredService<AdditionalRootRenameResolutionRuntime>().IsolatedEnabled&&
            (!mutation||http.RequestServices.GetRequiredService<AdditionalRootRenameExecutionRuntime>().IsolatedEnabled&&
                http.RequestServices.GetRequiredService<AdditionalRootRenameRuntime>().IsolatedEnabled)&&ContentPlaybackGrantEndpoints.Local(http);
    }

    private static async Task<MediaDecision?> RenameResolutionAuditAsync(OpenListDbContext db,long id,long draftId,long itemId,long fileId,Guid intent,long owner,CancellationToken ct)
    {
        var key=AdditionalRenameExecutionLedger.Key(id,draftId,itemId,fileId,intent);
        return await AdditionalRenameExecutionLedger.ReservedRows(db).SingleOrDefaultAsync(r=>r.UserId==owner&&r.RequestId==key&&
            r.Input.Length<=AdditionalRenameExecutionLedger.MaxRecordChars&&r.Result.Length<=AdditionalRenameExecutionLedger.MaxRecordChars,ct);
    }

    // Deliberately does not resolve a disabled pilot or grant a read token.
    // The existing reservation and all original item file proofs are checked
    // only inside the owner review; current ACL/publication is re-proven.
    private static async Task<RenameResolutionSnapshot?> CaptureRenameResolutionAsync(long id,long draftId,long itemId,long fileId,Guid request,
        long actor,OpenListDbContext db,MountService mount,bool pending,CancellationToken ct)
    {
        if(id<=0||draftId<=0||itemId<=0||fileId<=0||actor<=0||request==Guid.Empty)return null;
        var audit=await RenameResolutionAuditAsync(db,id,draftId,itemId,fileId,request,actor,ct);
        var parsed=audit==null?null:AdditionalRenameExecutionLedger.Read(audit);
        if(parsed==null||parsed.Value.Receipt.NativeAttempted||parsed.Value.Receipt.WriteGrant)return null;
        var h=parsed.Value.Header;
        if(pending&&!await AdditionalRenameExecutionLedger.SolePendingAsync(db,h,ct))return null;
        if(!await AdditionalRenameExecutionLedger.QuarantineRetainedAsync(db,h,false,ct))return null;
        var prep=await AdditionalRenameExecutionLedger.PreparationAsync(db,h,ct);
        var intent=prep==null?null:ReadRenameIntent(prep,id,draftId,itemId,fileId,actor);
        var receipt=intent==null?null:ReadRenameReceipt(prep!,intent,request);
        if(intent==null||receipt==null||NormalizeAdditionalRename(intent.Command)==null||intent.Proof==null||
            JsonSerializer.Serialize(intent)!=prep!.Input||JsonSerializer.Serialize(receipt)!=prep.Result)return null;
        var original=intent.Proof;
        var state=await ReadAsync(db,ct);
        var primary=state.Primary.SingleOrDefault(r=>r.Id==id);
        var draft=state.Drafts.SingleOrDefault(r=>r.Id==draftId&&r.LibraryId==id);
        var lib=await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(l=>l.Id==id,ct);
        var grant=await db.MediaRootPilots.AsNoTracking().SingleOrDefaultAsync(p=>p.DraftId==draftId&&p.LibraryId==id,ct);
        if(primary==null||draft==null||grant==null||grant.Enabled||grant.OwnerId!=actor||lib is not {Private:true}||
            !ValidReservedSource(draft,primary)||!PilotLocal(mount,draft.Path)||!MediaRootPath.HasValidIdentity(primary.Identity,primary.Version)||
            lib.RootIdentity!=primary.Identity||lib.RootVersion!=primary.Version||lib.Path!=primary.Path||
            grant.PrimaryIdentity!=primary.Identity||grant.PrimaryVersion!=primary.Version||
            grant.FileCount is <0 or >PilotMaxFiles||grant.Bytes<0)return null;
        var scope=await GetReservationProofAsync(state,draft,db,mount,ct);
        if(scope==null||scope.Configuration!=draft.ReservationConfigurationDigest||scope.Configuration!=grant.ConfigurationDigest)return null;
        var contract=PilotContract(new PilotContext(state,draft,primary,lib,scope));
        if(contract!=grant.ContractDigest)return null;
        var root=draft.Path;
        var item=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(i=>i.Id==itemId&&i.LibraryId==id,ct);
        if(item==null||item.Folded||item.Revision!=h.ExpectedRevision||!MediaScanRootPlan.IsCanonicalPath(item.DirectoryPath)||
            !MediaScanRootPlan.Contains(root,item.DirectoryPath))return null;
        var itemFingerprint=Digest(JsonSerializer.Serialize(new{item.Id,item.LibraryId,item.Revision,item.DirectoryPath,item.Title,item.Overview,
            item.FieldOwnersJson,item.Provenance,item.UpdatedAt,item.Folded,item.SourceRootDraftId,item.SourceRootIdentity,
            item.SourceRootVersion,item.SourceRootGeneration}));
        if(itemFingerprint!=original.Item)return null;
        var files=await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().Where(f=>f.ItemId==itemId).OrderBy(f=>f.Id)
            .Take(AdditionalMetadataMaxFiles+1).ToArrayAsync(ct);
        if(files.Length is <1 or >AdditionalMetadataMaxFiles||files.Select(f=>f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=files.Length||
            files.Any(f=>f.SourceRootDraftId!=draftId||f.SourceRootIdentity!=grant.ReservationIdentity||
                f.SourceRootVersion!=grant.ReservationVersion||f.SourceRootGeneration!=h.PreviousGeneration||f.Revision<0||
                f.Availability!=MediaAvailability.Available||f.Size<=0||!MediaScanRootPlan.IsCanonicalPath(f.Path)||
                !MediaScanRootPlan.Contains(root,f.Path)||!MediaScanRootPlan.Contains(item.DirectoryPath,f.Path)||
                f.Path.Length<=root.Length+1||!MediaNaming.IsVideoFile(Path.GetFileName(f.Path))))return null;
        var selected=files.SingleOrDefault(f=>f.Id==fileId);
        if(selected==null||selected.Revision!=h.ExpectedFileRevision||selected.Path!=original.OldPath||selected.Size!=original.Size)return null;
        var ids=files.Select(f=>f.Id).ToArray();
        if(await db.MediaSuppressions.AsNoTracking().AnyAsync(s=>ids.Contains(s.FileId),ct))return null;
        var relatives=files.Select(f=>f.Path[(root.Length+1)..]).ToArray();
        var entries=await db.MediaRootPilotFiles.AsNoTracking().Where(f=>f.DraftId==draftId&&relatives.Contains(f.RelativePath))
            .Take(AdditionalMetadataMaxFiles+1).ToArrayAsync(ct);
        if(entries.Length!=files.Length||entries.Any(e=>e.Ordinal<=0||e.Ordinal>grant.FileCount||!ValidPilotRelativePath(e.RelativePath))||
            entries.Select(e=>e.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=entries.Length)return null;
        var byPath=entries.ToDictionary(e=>e.RelativePath,StringComparer.Ordinal);
        var proof=new List<AdditionalMetadataFileProof>(files.Length);
        foreach(var f in files)
        {
            ct.ThrowIfCancellationRequested();
            if(!byPath.TryGetValue(f.Path[(root.Length+1)..],out var entry)||entry.Size!=f.Size||
                entry.ModifiedUtcTicks<DateTime.MinValue.Ticks||entry.ModifiedUtcTicks>DateTime.MaxValue.Ticks)return null;
            var native=AdditionalMetadataNativeProof(f.Path,entry.Size,entry.ModifiedUtcTicks,mount);
            if(native==null||f.Id==fileId&&(native!=original.Native||entry.ModifiedUtcTicks!=original.Stamp))return null;
            proof.Add(new(f.Id,f.Revision,f.Path,entry.Size,entry.ModifiedUtcTicks,native));
        }
        if(proof.Select(f=>(f.Version.Platform,f.Version.Volume,f.Version.FileId)).Distinct().Count()!=proof.Count||
            Digest(JsonSerializer.Serialize(proof))!=original.Source)return null;
        var slash=original.OldPath.LastIndexOf('/');
        if(slash<=0||original.NewPath!=original.OldPath[..(slash+1)]+intent.Command.NewName||
            !MediaScanRootPlan.IsCanonicalPath(original.NewPath)||!MediaScanRootPlan.Contains(root,original.NewPath)||
            original.NewPath.Length<=root.Length+1||!string.Equals(Path.GetExtension(original.OldPath),Path.GetExtension(original.NewPath),StringComparison.OrdinalIgnoreCase)||
            !ValidPilotRelativePath(original.NewPath[(root.Length+1)..])||
            item.DirectoryPath==original.OldPath&&files.Length!=1||
            item.DirectoryPath!=original.OldPath&&!MediaScanRootPlan.Contains(item.DirectoryPath,original.NewPath))return null;
        var target=original.NewPath.ToUpperInvariant();var relative=original.NewPath[(root.Length+1)..].ToUpperInvariant();
        if(await db.MediaFiles.IgnoreQueryFilters().AnyAsync(f=>f.Path.ToUpper()==target,ct)||
            await db.MediaItems.IgnoreQueryFilters().AnyAsync(i=>i.DirectoryPath.ToUpper()==target,ct)||
            await db.MediaRootPilotFiles.AsNoTracking().AnyAsync(f=>f.DraftId==draftId&&f.RelativePath.ToUpper()==relative,ct)||
            !AdditionalRenameTargetAbsent(original.OldPath,original.NewPath,mount,ct))return null;
        var publication=await AdditionalMetadataPublicationAsync(db,id,actor,ct);
        var meta=await PublicationMetaFingerprintAsync(db,ct);
        if(publication==null||meta==null)return null;
        // Current runtime and metadata are bound to the fresh review, not
        // assumed equal to the now-expired pre-quarantine mount epoch. Only
        // the disabled generation is separately replaced by confirmation.
        var fingerprint=Digest(JsonSerializer.Serialize(new{state,scope,contract,publication,meta,itemFingerprint,original.Source,
            grant.LibraryId,grant.DraftId,grant.OwnerId,grant.Enabled,grant.CanonicalGeneration,grant.ReservationIdentity,
            grant.ReservationVersion,grant.PrimaryIdentity,grant.PrimaryVersion,grant.ConfigurationDigest,grant.RuntimeDigest,
            grant.ContractDigest,grant.FileCount,grant.Bytes,grant.IndexedAt}));
        return new(audit!,h,grant.Generation,fingerprint,original);
    }

    private static bool ResolutionMatches(RenameResolutionSnapshot p,RenameResolutionPlan plan,string generation)=>
        p.Audit.Id==plan.AuditRowId&&Digest(p.Audit.Input)==plan.AuditInput&&Digest(p.Audit.Result)==plan.AuditResult&&
        p.Generation==generation&&p.Fingerprint==plan.Review;

    private static async Task<IResult> RenameResolutionPreviewAsync(long id,long draftId,long itemId,long fileId,HttpContext http)
    {
        if(!RenameResolutionEnabled(http,true))return Results.NotFound();
        var input=await LifecycleInputAsync<RenameResolutionInput>(http,["intentRequestId"]);
        if(input==null||!Guid.TryParseExact(input.IntentRequestId,"N",out var intent)||intent==Guid.Empty)return LifecycleFailure("invalid resolution request",400);
        var services=http.RequestServices;var db=services.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);if(auth==null)return Results.Unauthorized();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        if(roots==null)return LifecycleFailure("library roots busy",409);
        using var lease=MediaLibraryLease.TryAcquire(db,id);
        if(lease==null)return LifecycleFailure("library busy",409);
        try
        {
            var snapshot=await CaptureRenameResolutionAsync(id,draftId,itemId,fileId,intent,auth.Value.Actor.Id,db,services.GetRequiredService<MountService>(),true,ct);
            if(snapshot==null)return LifecycleFailure("unexecuted quarantine cannot safely be resolved",409);
            var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
            var clock=services.GetRequiredService<TimeProvider>();var token=Guid.NewGuid().ToString("N");var expiry=clock.GetUtcNow()+PublicationLifecycleLifetime;
            var plan=new RenameResolutionPlan(auth.Value.Actor.Id,id,draftId,itemId,fileId,intent,snapshot.Audit.Id,
                Digest(snapshot.Audit.Input),Digest(snapshot.Audit.Result),snapshot.Generation,snapshot.Fingerprint,auth.Value.Proof,clock.GetTimestamp(),expiry);
            RenameResolutionPlans.Set(token,plan,new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(PublicationLifecycleLifetime));
            return LifecycleSuccess(new{previewId=token,expiresAt=expiry,intentRequestId=intent.ToString("N"),willResolveUnexecuted=true,
                nativeAttempted=false,writeGrant=false,pilotEnabled=false,requiresFreshIndex=true,sourceFilesUnchanged=true});
        }
        catch(Exception ex) when(ex is GradeFault or IOException or UnauthorizedAccessException or DbException or InvalidOperationException)
        {return LifecycleFailure("resolution review unavailable",409);}
    }

    private static async Task<IResult> RenameResolutionHistoryAsync(long id,long draftId,long itemId,long fileId,Guid intent,HttpContext http)
    {
        if(!RenameResolutionEnabled(http,false))return Results.NotFound();
        if(http.Request.Query.Count!=0||intent==Guid.Empty)return LifecycleFailure("invalid resolution history request",400);
        var db=http.RequestServices.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);if(auth==null)return Results.Unauthorized();
        var actor=auth.Value.Actor.Id;var audit=await RenameResolutionAuditAsync(db,id,draftId,itemId,fileId,intent,actor,ct);
        var key=AdditionalRenameExecutionLedger.ResolutionKey(id,draftId,itemId,fileId,intent);
        var row=await AdditionalRenameExecutionLedger.ResolutionRows(db).SingleOrDefaultAsync(r=>r.UserId==actor&&r.RequestId==key&&
            r.Input.Length<=AdditionalRenameExecutionLedger.MaxRecordChars&&r.Result.Length<=AdditionalRenameExecutionLedger.MaxRecordChars,ct);
        var parsed=row==null||audit==null?null:AdditionalRenameExecutionLedger.ReadResolution(row,audit);
        var original=audit==null?null:AdditionalRenameExecutionLedger.Read(audit);
        if(parsed!=null&&(original==null||await AdditionalRenameExecutionLedger.PreparationAsync(db,original.Value.Header,ct)==null))parsed=null;
        var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
        if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
        return parsed==null?Results.NotFound():LifecycleSuccess(new{receipt=parsed.Value.Receipt,historicalOnly=true});
    }

    private static async Task<IResult> RenameResolutionConfirmAsync(long id,long draftId,long itemId,long fileId,HttpContext http)
    {
        if(!RenameResolutionEnabled(http,true))return Results.NotFound();
        var input=await LifecycleInputAsync<RenameResolutionConfirm>(http,["intentRequestId","previewId","requestId"]);
        if(input==null||!Guid.TryParseExact(input.IntentRequestId,"N",out var intent)||intent==Guid.Empty||
            !Guid.TryParseExact(input.PreviewId,"N",out _)||!Guid.TryParseExact(input.RequestId,"N",out var request)||request==Guid.Empty)
            return LifecycleFailure("invalid resolution confirmation",400);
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
            var key=AdditionalRenameExecutionLedger.ResolutionKey(id,draftId,itemId,fileId,intent);
            var ticketDigest=Digest(input.PreviewId);
            var existing=await AdditionalRenameExecutionLedger.ResolutionRows(db).SingleOrDefaultAsync(r=>r.UserId==actor&&r.RequestId==key&&
                r.Input.Length<=AdditionalRenameExecutionLedger.MaxRecordChars&&r.Result.Length<=AdditionalRenameExecutionLedger.MaxRecordChars,ct);
            if(existing!=null)
            {
                var audit=await RenameResolutionAuditAsync(db,id,draftId,itemId,fileId,intent,actor,ct);
                var parsed=audit==null?null:AdditionalRenameExecutionLedger.ReadResolution(existing,audit);
                var original=audit==null?null:AdditionalRenameExecutionLedger.Read(audit);
                if(parsed!=null&&(original==null||await AdditionalRenameExecutionLedger.PreparationAsync(db,original.Value.Header,ct)==null))parsed=null;
                var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
                if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
                return parsed!=null&&parsed.Value.Header.TicketDigest==ticketDigest&&parsed.Value.Header.RequestId==request.ToString("N")?
                    LifecycleSuccess(new{receipt=parsed.Value.Receipt,replayed=true,historicalOnly=true}):
                    LifecycleFailure("resolution request conflicts with history",409);
            }
            if(!RenameResolutionPlans.TryGetValue<RenameResolutionPlan>(input.PreviewId,out var plan)||plan==null||plan.Owner!=actor||
                plan.LibraryId!=id||plan.DraftId!=draftId||plan.ItemId!=itemId||plan.FileId!=fileId||plan.Intent!=intent||
                plan.Auth!=auth.Value.Proof||!LifecycleTicketCurrent(plan.MonotonicStart,plan.ExpiresAt,clock))
                return LifecycleFailure("resolution review expired or changed",409);
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            if(await AdditionalRenameExecutionLedger.ResolutionRows(db).CountAsync(ct)>=AdditionalRenameExecutionLedger.MaxRows)
                return LifecycleFailure("resolution audit limit reached",409);
            var mount=services.GetRequiredService<MountService>();
            var snapshot=await CaptureRenameResolutionAsync(id,draftId,itemId,fileId,intent,actor,db,mount,true,ct);
            if(snapshot==null||!ResolutionMatches(snapshot,plan,plan.Generation))return LifecycleFailure("quarantine proof changed; preview again",409);
            var grant=await db.MediaRootPilots.SingleOrDefaultAsync(p=>p.LibraryId==id&&p.DraftId==draftId&&p.OwnerId==actor,ct);
            if(grant==null||grant.Enabled||grant.Generation!=plan.Generation)return LifecycleFailure("quarantine changed",409);
            var a=snapshot.Header;
            var h=new AdditionalRenameExecutionLedger.ResolutionHeader(AdditionalRenameExecutionLedger.ResolutionMarker,actor,id,draftId,itemId,fileId,
                intent.ToString("N"),request.ToString("N"),ticketDigest,snapshot.Audit.Id,plan.AuditInput,plan.AuditResult,
                a.PreparedInputDigest,a.PreparedResultDigest,a.ProofDigest,plan.Review,grant.Generation,Guid.NewGuid().ToString("N"),clock.GetUtcNow());
            var receipt=AdditionalRenameExecutionLedger.CreateResolutionReceipt(h);
            // Keep disabled and preserve original canonical generation/IDs.
            // No worker consumes this receipt and it grants no permission.
            grant.Generation=h.DisabledGeneration;
            var resolution=new MediaDecision{UserId=actor,RequestId=key,Input=JsonSerializer.Serialize(h),
                Result=JsonSerializer.Serialize(receipt),CreatedAt=h.RecordedAt};
            db.Add(resolution);await db.SaveChangesAsync(ct);
            var saved=await AdditionalRenameExecutionLedger.ResolutionRows(db).SingleOrDefaultAsync(r=>r.Id==resolution.Id,ct);
            if(saved==null||AdditionalRenameExecutionLedger.ReadResolution(saved,snapshot.Audit)?.Header!=h||
                await AdditionalRenameExecutionLedger.BlocksRootAsync(db,id,draftId,ct))return LifecycleFailure("resolution audit changed; confirm again",409);
            var post=await CaptureRenameResolutionAsync(id,draftId,itemId,fileId,intent,actor,db,mount,false,ct);
            if(post==null||!ResolutionMatches(post,plan,h.DisabledGeneration))return LifecycleFailure("resolution evidence changed; confirm again",409);
            var current=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(current==null||current.Value.Proof!=plan.Auth||!LifecycleTicketCurrent(plan.MonotonicStart,plan.ExpiresAt,clock))
                return LifecycleFailure("authorization changed",409);
            await tx.CommitAsync(ct);RenameResolutionPlans.Remove(input.PreviewId);
            return LifecycleSuccess(new{receipt,replayed=false,historicalOnly=true});
        }
        catch(Exception ex) when(ex is GradeFault or IOException or UnauthorizedAccessException or DbException or DbUpdateException or InvalidOperationException)
        {return LifecycleFailure("resolution unavailable",409);}
        finally{Gate.Release();}
    }
}
