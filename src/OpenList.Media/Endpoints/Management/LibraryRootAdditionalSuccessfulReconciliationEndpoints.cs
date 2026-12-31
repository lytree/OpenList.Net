using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.AspNetCore.Cors;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Core.Drivers;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// Explicit catalog-only reconciliation of a durable, known synthetic NTFS success.
internal sealed record AdditionalRootSuccessfulReconciliationRuntime(bool IsolatedEnabled);

internal static partial class LibraryRootDraftEndpoints
{
    private static readonly MemoryCache SuccessfulReconciliationPlans=new(new MemoryCacheOptions{SizeLimit=32});
    private sealed record SuccessfulReconciliationInput(string IntentRequestId);
    private sealed record SuccessfulReconciliationConfirm(string IntentRequestId,string PreviewId,string RequestId);
    private sealed record SuccessfulReconciliationSnapshot(RenameResolutionSnapshot Review,AdditionalRenameExecutionLedger.SuccessfulEvidence Evidence,
        string Fingerprint,string OldRelative,string NewRelative,int Ordinal,string TargetNativeDigest);
    private sealed record SuccessfulReconciliationPlan(long Owner,long LibraryId,long DraftId,long ItemId,long FileId,Guid Intent,
        long AuditRowId,string AuditInput,string AuditResult,string Generation,string Review,
        ContentPlaybackAuthProof Auth,long MonotonicStart,DateTimeOffset ExpiresAt);

    private static void MapAdditionalRootSuccessfulReconciliation(this RouteGroupBuilder root)
    {
        var group=root.MapGroup("/libraries/{id:long}/roots/{draftId:long}/canonical/items/{itemId:long}/files/{fileId:long}/rename/execution/successful-reconciliation")
            .WithMetadata(new DisableCorsAttribute());
        group.MapPost("/preview",(long id,long draftId,long itemId,long fileId,HttpContext http)=>SuccessfulReconciliationPreviewAsync(id,draftId,itemId,fileId,http));
        group.MapPost("/confirm",(long id,long draftId,long itemId,long fileId,HttpContext http)=>SuccessfulReconciliationConfirmAsync(id,draftId,itemId,fileId,http));
        group.MapGet("/{intentRequestId:guid}",(long id,long draftId,long itemId,long fileId,Guid intentRequestId,HttpContext http)=>
            SuccessfulReconciliationHistoryAsync(id,draftId,itemId,fileId,intentRequestId,http));
    }
    private static bool SuccessfulReconciliationEnabled(HttpContext http,bool mutation)
    {
        http.Response.Headers.CacheControl="no-store";http.Response.Headers.XContentTypeOptions="nosniff";http.Response.Headers["Referrer-Policy"]="no-referrer";
        return http.RequestServices.GetRequiredService<AdditionalRootSuccessfulReconciliationRuntime>().IsolatedEnabled&&
            (!mutation||OperatingSystem.IsWindows()&&http.RequestServices.GetRequiredService<AdditionalRootRenameExecutionRuntime>().IsolatedEnabled&&
                http.RequestServices.GetRequiredService<AdditionalRootRenameRuntime>().IsolatedEnabled)&&ContentPlaybackGrantEndpoints.Local(http);
    }

    // Deliberately narrower than the general rename intent: one Local
    // root, one direct child directory, exactly one plain video. A loose
    // file, series grouping, sidecar or any ambiguous reference stays held.
    private static bool SuccessfulReconciliationShape(string root,string directory,string target,MountService mount,CancellationToken ct)
    {
        if(directory.Length<=root.Length+1||directory.LastIndexOf('/')!=root.Length||
            !MediaCleanupService.NoLocalLink(mount,root,true)||!MediaCleanupService.NoLocalLink(mount,directory,true)||
            !PilotLocal(mount,target)||mount.FindDriverForPath(root) is not IFileSystemLocalPath driver||
            !ReferenceEquals(driver,mount.FindDriverForPath(directory))||!ReferenceEquals(driver,mount.FindDriverForPath(target))||
            !driver.TryMapLocalPath(mount.ToDriverRelativePath(root),out var basePath)||
            !driver.TryMapLocalPath(mount.ToDriverRelativePath(directory),out var parent)||
            !driver.TryMapLocalPath(mount.ToDriverRelativePath(target),out var physical))return false;
        try
        {
            basePath=Path.TrimEndingDirectorySeparator(Path.GetFullPath(basePath));parent=Path.GetFullPath(parent);physical=Path.GetFullPath(physical);
            if(Path.GetDirectoryName(parent)!=basePath||Path.GetDirectoryName(physical)!=parent||
                Path.GetFileName(parent)!=directory[(directory.LastIndexOf('/')+1)..]||
                Path.GetFileName(physical)!=target[(target.LastIndexOf('/')+1)..])return false;
            ct.ThrowIfCancellationRequested();
            var dirs=Directory.EnumerateFileSystemEntries(basePath).Take(2).ToArray();
            if(dirs.Length!=1||Path.GetFullPath(dirs[0])!=parent||!Directory.Exists(parent))return false;
            var entries=Directory.EnumerateFileSystemEntries(parent).Take(2).ToArray();
            return entries.Length==1&&Path.GetFullPath(entries[0])==physical&&File.Exists(physical)&&
                MediaCleanupService.NoLocalLink(mount,root,true)&&MediaCleanupService.NoLocalLink(mount,directory,true)&&
                MediaCleanupService.NoLocalLink(mount,target,false);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException){return false;}
    }

    private static async Task<bool> SuccessfulReconciliationHasReferencesAsync(OpenListDbContext db,long id,long itemId,long fileId,
        string old,string target,CancellationToken ct)
    {
        // No rewrite of policy, publish/sidecar evidence or external task
        // history. This first isolated experiment deliberately refuses them
        // even when a more precise future rebind could be possible.
        var a=old.ToUpperInvariant();var b=target.ToUpperInvariant();
        return await db.MediaContentDrafts.AnyAsync(r=>r.LibraryId==id,ct)||
            await db.MediaContentDraftRules.AnyAsync(r=>r.LibraryId==id||r.FileId==fileId,ct)||
            await db.MediaContentProjections.AnyAsync(r=>r.LibraryId==id,ct)||
            await db.MediaContentProjectionRows.AnyAsync(r=>r.LibraryId==id||r.ItemId==itemId||r.FileId==fileId,ct)||
            await db.MediaContentPublications.AnyAsync(r=>r.LibraryId==id,ct)||
            await db.MediaContentPublicationStates.AnyAsync(r=>r.LibraryId==id,ct)||
            await db.MediaContentPublicationHistories.AnyAsync(r=>r.LibraryId==id,ct)||
            await db.MediaContentPublishedRows.AnyAsync(r=>r.LibraryId==id||r.ItemId==itemId||r.FileId==fileId,ct)||
            await db.MediaContentArtworkManifests.AnyAsync(r=>r.LibraryId==id,ct)||
            await db.MediaContentPersonArtworkManifests.AnyAsync(r=>r.LibraryId==id,ct)||
            await db.MediaContentSpriteManifests.AnyAsync(r=>r.LibraryId==id,ct)||
            await db.MediaContentTransportManifests.AnyAsync(r=>r.LibraryId==id,ct)||
            await db.MediaContentLargePlaybackManifests.AnyAsync(r=>r.LibraryId==id,ct)||
            await db.MediaContentSidecarManifests.AnyAsync(r=>r.LibraryId==id,ct)||
            await db.Set<MediaOperation>().AnyAsync(r=>r.LibraryId==id&&!(r.Kind=="scan"&&r.State=="completed"&&r.FileId==null&&r.Source==null&&r.Target==null)||r.FileId==fileId||r.Source!=null&&(r.Source.ToUpper()==a||r.Source.ToUpper()==b)||
                r.Target!=null&&(r.Target.ToUpper()==a||r.Target.ToUpper()==b),ct)||
            await db.Set<MediaOrganizeBatch>().AnyAsync(r=>r.LibraryId==id,ct)||
            await db.Set<MediaOrganizeItem>().AnyAsync(r=>r.FileId==fileId||r.Source.ToUpper()==a||r.Source.ToUpper()==b||
                r.Target.ToUpper()==a||r.Target.ToUpper()==b,ct)||
            await db.Set<EpisodeDownload>().AnyAsync(r=>r.LibraryId==id||r.ItemId==itemId||r.TargetPath.ToUpper()==a||r.TargetPath.ToUpper()==b,ct)||
            await db.MediaDownloads.AnyAsync(r=>r.LibraryId==id||r.ItemId==itemId,ct)||
            await db.MediaRssCandidates.AnyAsync(r=>r.LibraryId==id||r.ItemId==itemId,ct)||
            await db.MediaWants.AnyAsync(r=>r.ItemId==itemId||r.PosterPath!=null&&(r.PosterPath.ToUpper()==a||r.PosterPath.ToUpper()==b),ct)||
            await db.Set<MediaMaintenanceEvidence>().AnyAsync(r=>r.ItemId==itemId,ct)||
            await db.Set<ExtractionIssue>().AnyAsync(r=>r.ItemId==itemId,ct)||
            await db.MediaItems.IgnoreQueryFilters().AnyAsync(r=>r.PosterPath!=null&&(r.PosterPath.ToUpper()==a||r.PosterPath.ToUpper()==b)||
                r.BackdropPath!=null&&(r.BackdropPath.ToUpper()==a||r.BackdropPath.ToUpper()==b),ct)||
            await db.MediaPersons.AnyAsync(r=>r.ProfilePath!=null&&(r.ProfilePath.ToUpper()==a||r.ProfilePath.ToUpper()==b),ct)||
            await db.MediaFollowEntries.AnyAsync(r=>r.PosterPath!=null&&(r.PosterPath.ToUpper()==a||r.PosterPath.ToUpper()==b),ct)||
            await db.BackgroundTasks.AnyAsync(r=>r.State==TaskState.Pending||r.State==TaskState.Running||r.State==TaskState.Canceling||
                r.Payload!=null&&(r.Payload.ToUpper().Contains(a)||r.Payload.ToUpper().Contains(b))||
                r.Checkpoint!=null&&(r.Checkpoint.ToUpper().Contains(a)||r.Checkpoint.ToUpper().Contains(b)),ct);
    }

    private static async Task<SuccessfulReconciliationSnapshot?> CaptureSuccessfulReconciliationAsync(long id,long draftId,long itemId,long fileId,
        Guid intentId,long actor,OpenListDbContext db,MountService mount,bool pending,bool rebound,CancellationToken ct)
    {
        if(!OperatingSystem.IsWindows()||id<=0||draftId<=0||itemId<=0||fileId<=0||intentId==Guid.Empty||actor<=0)return null;
        var audit=await RenameResolutionAuditAsync(db,id,draftId,itemId,fileId,intentId,actor,ct);
        var a=audit==null?null:AdditionalRenameExecutionLedger.Read(audit);
        if(a==null)return null;var h=a.Value.Header;
        if(h.ExpectedFileRevision==long.MaxValue||pending&&!await AdditionalRenameExecutionLedger.SoleSuccessfulPendingAsync(db,h,ct)||
            !rebound&&!await AdditionalRenameExecutionLedger.QuarantineRetainedAsync(db,h,false,ct))return null;
        var evidence=await AdditionalRenameExecutionLedger.SuccessfulEvidenceAsync(db,audit!,ct);
        var outcome=evidence==null?null:AdditionalRenameExecutionLedger.ReadNativeOutcome(evidence.Outcome,evidence.Attempt,audit!);
        if(evidence==null||outcome==null||outcome.Value.Header.NativeVersionDigest is not { } targetDigest)return null;
        var prep=await AdditionalRenameExecutionLedger.PreparationAsync(db,h,ct);
        var intent=prep==null?null:ReadRenameIntent(prep,id,draftId,itemId,fileId,actor);
        var receipt=intent==null?null:ReadRenameReceipt(prep!,intent,intentId);
        if(intent==null||receipt==null||NormalizeAdditionalRename(intent.Command)==null||intent.Proof==null||
            JsonSerializer.Serialize(intent)!=prep!.Input||JsonSerializer.Serialize(receipt)!=prep.Result)return null;
        var original=intent.Proof;
        var state=await ReadAsync(db,ct);
        var primary=state.Primary.SingleOrDefault(r=>r.Id==id);
        var draft=state.Drafts.SingleOrDefault(r=>r.Id==draftId&&r.LibraryId==id);
        var lib=await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(l=>l.Id==id,ct);
        var grant=await db.MediaRootPilots.AsNoTracking().SingleOrDefaultAsync(p=>p.DraftId==draftId&&p.LibraryId==id,ct);
        if(primary==null||draft==null||grant==null||grant.Enabled||grant.OwnerId!=actor||lib is not {Private:true}||
            !Guid.TryParseExact(grant.Generation,"N",out var disabled)||disabled==Guid.Empty||grant.Generation==h.PreviousGeneration||
            grant.CanonicalGeneration!=h.PreviousGeneration||grant.ReservationIdentity!=h.ReservationIdentity||grant.ReservationVersion!=h.ReservationVersion||
            draft.ReservationIdentity!=h.ReservationIdentity||draft.ReservationVersion!=h.ReservationVersion||
            !ValidReservedSource(draft,primary)||!PilotLocal(mount,draft.Path)||!MediaRootPath.HasValidIdentity(primary.Identity,primary.Version)||
            lib.RootIdentity!=primary.Identity||lib.RootVersion!=primary.Version||lib.Path!=primary.Path||
            grant.PrimaryIdentity!=primary.Identity||grant.PrimaryVersion!=primary.Version||
            grant.FileCount!=1||grant.Bytes!=original.Size)return null;
        var scope=await GetReservationProofAsync(state,draft,db,mount,ct);
        if(scope==null||scope.Configuration!=draft.ReservationConfigurationDigest||scope.Configuration!=grant.ConfigurationDigest)return null;
        var contract=PilotContract(new PilotContext(state,draft,primary,lib,scope));
        if(contract!=grant.ContractDigest)return null;
        var root=draft.Path;var old=original.OldPath;var target=original.NewPath;
        var slash=old.LastIndexOf('/');
        if(slash<=0||target!=old[..(slash+1)]+intent.Command.NewName||!MediaScanRootPlan.IsCanonicalPath(old)||
            !MediaScanRootPlan.IsCanonicalPath(target)||!MediaScanRootPlan.Contains(root,old)||!MediaScanRootPlan.Contains(root,target)||
            old.Length<=root.Length+1||target.Length<=root.Length+1||
            !string.Equals(Path.GetExtension(old),Path.GetExtension(target),StringComparison.OrdinalIgnoreCase))return null;
        var parent=old[..slash];var oldRelative=old[(root.Length+1)..];var targetRelative=target[(root.Length+1)..];
        if(!ValidPilotRelativePath(oldRelative)||!ValidPilotRelativePath(targetRelative)||
            !SuccessfulReconciliationShape(root,parent,target,mount,ct)||!AdditionalRenameTargetAbsent(target,old,mount,ct))return null;
        var native=AdditionalMetadataNativeProof(target,original.Size,original.Stamp,mount);
        if(native==null||native.Platform!=original.Native.Platform||native.FileId!=original.Native.FileId||native.Volume!=original.Native.Volume||
            native.Size!=original.Native.Size||native.Write!=original.Native.Write||native.WriteFraction!=original.Native.WriteFraction||
            Digest(JsonSerializer.Serialize(native))!=targetDigest)return null;
        // Only unchanged directory grouping. No item-path/title/type
        // mutation, loose file, or series episode reinterpretation here.
        var group=new SeriesFolders(root,lib.SeriesFoldersJson);
        if(group.Resolve(old)!=parent||group.Resolve(target)!=parent||group.Paths.Count!=0)return null;
        var item=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(i=>i.Id==itemId&&i.LibraryId==id,ct);
        if(item==null||item.Folded||item.Revision!=h.ExpectedRevision||item.DirectoryPath!=parent||
            item.SourceRootDraftId!=draftId||item.SourceRootGeneration!=h.PreviousGeneration||item.SourceRootIdentity!=grant.ReservationIdentity||
            item.SourceRootVersion!=grant.ReservationVersion||item.Type!=MediaLibraryType.Movie||
            item.Status!=MediaItemStatus.Ignored||item.MetadataProvider!=null||item.CandidateJson!=null||
            item.PosterPath!=null||item.BackdropPath!=null)return null;
        var itemFingerprint=Digest(JsonSerializer.Serialize(new{item.Id,item.LibraryId,item.Revision,item.DirectoryPath,item.Title,item.Overview,
            item.FieldOwnersJson,item.Provenance,item.UpdatedAt,item.Folded,item.SourceRootDraftId,item.SourceRootIdentity,
            item.SourceRootVersion,item.SourceRootGeneration}));
        if(itemFingerprint!=original.Item)return null;
        var files=await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().Where(f=>f.ItemId==itemId||f.SourceRootDraftId==draftId).Take(2).ToArrayAsync(ct);
        if(files.Length!=1||files[0].Id!=fileId)return null;var f=files[0];
        var expectedPath=rebound?target:old;var expectedRevision=h.ExpectedFileRevision+(rebound?1:0);var relative=rebound?targetRelative:oldRelative;
        if(f.ItemId!=itemId||f.Path!=expectedPath||f.Revision!=expectedRevision||f.SourceRootDraftId!=draftId||
            f.SourceRootIdentity!=grant.ReservationIdentity||f.SourceRootVersion!=grant.ReservationVersion||f.SourceRootGeneration!=h.PreviousGeneration||
            f.Availability!=MediaAvailability.Available||f.Size!=original.Size||f.Size<=0||f.ScrapeEnabled||
            await db.MediaSuppressions.AnyAsync(s=>s.FileId==fileId,ct))return null;
        var pilotEntries=await db.MediaRootPilotFiles.AsNoTracking().Where(e=>e.DraftId==draftId).Take(2).ToArrayAsync(ct);
        if(pilotEntries.Length!=1)return null;var entry=pilotEntries[0];
        if(entry.Ordinal!=1||entry.RelativePath!=relative||entry.Size!=f.Size||entry.ModifiedUtcTicks!=original.Stamp)return null;
        var source=new List<AdditionalMetadataFileProof>{new(fileId,h.ExpectedFileRevision,old,entry.Size,entry.ModifiedUtcTicks,original.Native)};
        if(Digest(JsonSerializer.Serialize(source))!=original.Source)return null;
        var oldKey=old.ToUpperInvariant();var newKey=target.ToUpperInvariant();var parentKey=parent.ToUpperInvariant();
        if(await db.MediaFiles.IgnoreQueryFilters().AnyAsync(x=>x.Id!=fileId&&(x.Path.ToUpper()==oldKey||x.Path.ToUpper()==newKey),ct)||
            await db.MediaItems.IgnoreQueryFilters().AnyAsync(x=>x.Id!=itemId&&(x.DirectoryPath.ToUpper()==oldKey||
                x.DirectoryPath.ToUpper()==newKey||x.DirectoryPath.ToUpper()==parentKey),ct)||
            await SuccessfulReconciliationHasReferencesAsync(db,id,itemId,fileId,old,target,ct))return null;
        var publication=await AdditionalMetadataPublicationAsync(db,id,actor,ct);
        var meta=await PublicationMetaFingerprintAsync(db,ct);
        if(publication!="unpublished"||meta==null)return null;
        // Same fingerprint before and after: normalize just the expected
        // path/revision and generation; bind unchanged catalog fields and
        // exact observed target version, not the vanished old native path.
        var fingerprint=Digest(JsonSerializer.Serialize(new{state,scope,contract,publication,meta,itemFingerprint,original.Source,
            item=JsonSerializer.Serialize(item),file=new{f.Id,f.ItemId,f.Size,f.DurationSeconds,f.Resolution,f.Availability,f.MissingSince,
                f.LastVerifiedRunId,f.Disposition,f.RetentionReasons,f.ScrapeEnabled,f.CreatedAt,f.SourceRootDraftId,f.SourceRootIdentity,
                f.SourceRootVersion,f.SourceRootGeneration},entry.Ordinal,entry.Size,entry.ModifiedUtcTicks,oldRelative,targetRelative,targetDigest,
            grant.LibraryId,grant.DraftId,grant.OwnerId,grant.Enabled,grant.CanonicalGeneration,grant.ReservationIdentity,grant.ReservationVersion,
            grant.PrimaryIdentity,grant.PrimaryVersion,grant.ConfigurationDigest,grant.RuntimeDigest,grant.ContractDigest,grant.FileCount,grant.Bytes,grant.IndexedAt,
            attempt=evidence.Attempt.Id,attemptInput=Digest(evidence.Attempt.Input),attemptResult=Digest(evidence.Attempt.Result),
            outcome=evidence.Outcome.Id,outcomeInput=Digest(evidence.Outcome.Input),outcomeResult=Digest(evidence.Outcome.Result)}));
        return new(new(audit!,h,grant.Generation,fingerprint,original),evidence,fingerprint,oldRelative,targetRelative,entry.Ordinal,targetDigest);
    }
    private static bool SuccessfulReconciliationMatches(SuccessfulReconciliationSnapshot p,SuccessfulReconciliationPlan plan,string generation)=>
        p.Review.Audit.Id==plan.AuditRowId&&Digest(p.Review.Audit.Input)==plan.AuditInput&&Digest(p.Review.Audit.Result)==plan.AuditResult&&
        p.Review.Generation==generation&&p.Fingerprint==plan.Review;

    private static async Task<(AdditionalRenameExecutionLedger.SuccessfulReconciliationHeader Header,
        AdditionalRenameExecutionLedger.SuccessfulReconciliationReceipt Receipt)?> ReadSuccessfulReconciliationHistoryAsync(
        OpenListDbContext db,long id,long draftId,long itemId,long fileId,Guid intent,long actor,CancellationToken ct)
    {
        var audit=await RenameResolutionAuditAsync(db,id,draftId,itemId,fileId,intent,actor,ct);
        var original=audit==null?null:AdditionalRenameExecutionLedger.Read(audit);
        if(original==null)return null;var prep=await AdditionalRenameExecutionLedger.PreparationAsync(db,original.Value.Header,ct);if(prep==null)return null;
        var h=original.Value.Header;
        var evidence=await AdditionalRenameExecutionLedger.SuccessfulEvidenceAsync(db,audit!,ct);
        if(evidence==null||await AdditionalRenameExecutionLedger.ResolutionRows(db).AnyAsync(r=>r.RequestId==
            AdditionalRenameExecutionLedger.ResolutionKey(id,draftId,itemId,fileId,intent),ct)||
            await AdditionalRenameExecutionLedger.RejectedReconciliationRows(db).AnyAsync(r=>r.RequestId==AdditionalRenameExecutionLedger.RejectedReconciliationKey(h),ct))return null;
        var q=AdditionalRenameExecutionLedger.SuccessfulReconciliationRows(db).Where(r=>r.RequestId==AdditionalRenameExecutionLedger.SuccessfulReconciliationKey(h));
        if(await q.AnyAsync(r=>r.Input.Length>AdditionalRenameExecutionLedger.MaxRecordChars||r.Result.Length>AdditionalRenameExecutionLedger.MaxRecordChars,ct))return null;
        var rows=await q.Take(2).ToArrayAsync(ct);
        var parsed=rows.Length==1?AdditionalRenameExecutionLedger.ReadSuccessfulReconciliation(rows[0],evidence.Outcome,evidence.Attempt,audit!):null;
        return parsed!=null&&AdditionalRenameExecutionLedger.SuccessfulReconciliationBindsPreparation(parsed.Value.Header,prep)?parsed:null;
    }

    private static async Task<IResult> SuccessfulReconciliationPreviewAsync(long id,long draftId,long itemId,long fileId,HttpContext http)
    {
        if(!SuccessfulReconciliationEnabled(http,true))return Results.NotFound();
        var input=await LifecycleInputAsync<SuccessfulReconciliationInput>(http,["intentRequestId"]);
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
            var snapshot=await CaptureSuccessfulReconciliationAsync(id,draftId,itemId,fileId,intent,auth.Value.Actor.Id,db,services.GetRequiredService<MountService>(),true,false,ct);
            if(snapshot==null)return LifecycleFailure("only a known synthetic NTFS success with an exact isolated catalog can be reconciled",409);
            var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
            var clock=services.GetRequiredService<TimeProvider>();var token=Guid.NewGuid().ToString("N");var expiry=clock.GetUtcNow()+PublicationLifecycleLifetime;
            var review=snapshot.Review;
            var plan=new SuccessfulReconciliationPlan(auth.Value.Actor.Id,id,draftId,itemId,fileId,intent,review.Audit.Id,
                Digest(review.Audit.Input),Digest(review.Audit.Result),review.Generation,snapshot.Fingerprint,auth.Value.Proof,clock.GetTimestamp(),expiry);
            SuccessfulReconciliationPlans.Set(token,plan,new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(PublicationLifecycleLifetime));
            return LifecycleSuccess(new{previewId=token,expiresAt=expiry,intentRequestId=intent.ToString("N"),willReconcileRenamed=true,
                historicalAttemptRecorded=true,nativeCalled=true,catalogRebindOnly=true,writeGrant=false,pilotEnabled=false,requiresFreshIndex=true});
        }
        catch(Exception ex) when(ex is GradeFault or IOException or UnauthorizedAccessException or DbException or InvalidOperationException)
        {return LifecycleFailure("reconciliation review unavailable",409);}
    }

    private static async Task<IResult> SuccessfulReconciliationHistoryAsync(long id,long draftId,long itemId,long fileId,Guid intent,HttpContext http)
    {
        if(!SuccessfulReconciliationEnabled(http,false))return Results.NotFound();
        if(http.Request.Query.Count!=0||intent==Guid.Empty)return LifecycleFailure("invalid reconciliation history request",400);
        var db=http.RequestServices.GetRequiredService<OpenListDbContext>();var ct=http.RequestAborted;
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);if(auth==null)return Results.Unauthorized();
        var parsed=await ReadSuccessfulReconciliationHistoryAsync(db,id,draftId,itemId,fileId,intent,auth.Value.Actor.Id,ct);
        var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
        if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
        return parsed==null?Results.NotFound():LifecycleSuccess(new{receipt=parsed.Value.Receipt,historicalOnly=true});
    }

    private static async Task<IResult> SuccessfulReconciliationConfirmAsync(long id,long draftId,long itemId,long fileId,HttpContext http)
    {
        if(!SuccessfulReconciliationEnabled(http,true))return Results.NotFound();
        var input=await LifecycleInputAsync<SuccessfulReconciliationConfirm>(http,["intentRequestId","previewId","requestId"]);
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
            var key=AdditionalRenameExecutionLedger.SuccessfulReconciliationKey(original.Value.Header);
            if(await AdditionalRenameExecutionLedger.SuccessfulReconciliationRows(db).AnyAsync(r=>r.RequestId==key,ct))
            {
                var parsed=await ReadSuccessfulReconciliationHistoryAsync(db,id,draftId,itemId,fileId,intent,actor,ct);
                var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
                if(fresh==null||fresh.Value.Proof!=auth.Value.Proof)return Results.Unauthorized();
                return parsed!=null&&parsed.Value.Header.TicketDigest==ticketDigest&&parsed.Value.Header.RequestId==request.ToString("N")?
                    LifecycleSuccess(new{receipt=parsed.Value.Receipt,replayed=true,historicalOnly=true}):
                    LifecycleFailure("reconciliation request conflicts with history",409);
            }
            if(!SuccessfulReconciliationPlans.TryGetValue<SuccessfulReconciliationPlan>(input.PreviewId,out var plan)||plan==null||plan.Owner!=actor||
                plan.LibraryId!=id||plan.DraftId!=draftId||plan.ItemId!=itemId||plan.FileId!=fileId||plan.Intent!=intent||
                plan.Auth!=auth.Value.Proof||!LifecycleTicketCurrent(plan.MonotonicStart,plan.ExpiresAt,clock))
                return LifecycleFailure("reconciliation review expired or changed",409);
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            if(await AdditionalRenameExecutionLedger.SuccessfulReconciliationRows(db).CountAsync(ct)>=AdditionalRenameExecutionLedger.MaxRows)
                return LifecycleFailure("reconciliation audit limit reached",409);
            var mount=services.GetRequiredService<MountService>();
            var snapshot=await CaptureSuccessfulReconciliationAsync(id,draftId,itemId,fileId,intent,actor,db,mount,true,false,ct);
            if(snapshot==null||!SuccessfulReconciliationMatches(snapshot,plan,plan.Generation))return LifecycleFailure("quarantine proof changed; preview again",409);
            var grant=await db.MediaRootPilots.SingleOrDefaultAsync(p=>p.LibraryId==id&&p.DraftId==draftId&&p.OwnerId==actor,ct);
            if(grant==null||grant.Enabled||grant.Generation!=plan.Generation)return LifecycleFailure("quarantine changed",409);
            var a=snapshot.Review.Header;var e=snapshot.Evidence;
            var h=new AdditionalRenameExecutionLedger.SuccessfulReconciliationHeader(AdditionalRenameExecutionLedger.SuccessfulReconciliationMarker,
                actor,id,draftId,itemId,fileId,intent.ToString("N"),request.ToString("N"),ticketDigest,snapshot.Review.Audit.Id,plan.AuditInput,plan.AuditResult,
                e.Attempt.Id,Digest(e.Attempt.Input),Digest(e.Attempt.Result),e.Outcome.Id,Digest(e.Outcome.Input),Digest(e.Outcome.Result),
                a.PreparedInputDigest,a.PreparedResultDigest,a.ProofDigest,plan.Review,grant.Generation,Guid.NewGuid().ToString("N"),
                a.ExpectedFileRevision,a.ExpectedFileRevision+1,snapshot.TargetNativeDigest,Digest(snapshot.Review.Source.OldPath),Digest(snapshot.Review.Source.NewPath),clock.GetUtcNow());
            var receipt=AdditionalRenameExecutionLedger.CreateSuccessfulReconciliationReceipt(h);
            // A catalog-only rebind. Never dispatch native I/O. Updating
            // the existing file and ordinal preserves their stable identity.
            var file=await db.MediaFiles.IgnoreQueryFilters().SingleOrDefaultAsync(f=>f.Id==fileId&&f.ItemId==itemId,ct);
            var pilotFile=await db.MediaRootPilotFiles.SingleOrDefaultAsync(e=>e.DraftId==draftId&&e.Ordinal==snapshot.Ordinal,ct);
            if(file==null||file.Path!=snapshot.Review.Source.OldPath||file.Revision!=h.PreviousFileRevision||
                pilotFile==null||pilotFile.RelativePath!=snapshot.OldRelative)return LifecycleFailure("catalog changed",409);
            file.Path=snapshot.Review.Source.NewPath;file.Revision=h.ReboundFileRevision;
            pilotFile.RelativePath=snapshot.NewRelative;
            grant.Generation=h.DisabledGeneration;
            var row=new MediaDecision{UserId=actor,RequestId=key,Input=JsonSerializer.Serialize(h),
                Result=JsonSerializer.Serialize(receipt),CreatedAt=h.RecordedAt};
            db.Add(row);await db.SaveChangesAsync(ct);
            var saved=await ReadSuccessfulReconciliationHistoryAsync(db,id,draftId,itemId,fileId,intent,actor,ct);
            if(saved==null||saved.Value.Header!=h||await AdditionalRenameExecutionLedger.BlocksRootAsync(db,id,draftId,ct))
                return LifecycleFailure("reconciliation audit changed; confirm again",409);
            var post=await CaptureSuccessfulReconciliationAsync(id,draftId,itemId,fileId,intent,actor,db,mount,false,true,ct);
            if(post==null||!SuccessfulReconciliationMatches(post,plan,h.DisabledGeneration))return LifecycleFailure("reconciliation evidence changed; confirm again",409);
            var current=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(current==null||current.Value.Proof!=plan.Auth||!LifecycleTicketCurrent(plan.MonotonicStart,plan.ExpiresAt,clock))
                return LifecycleFailure("authorization changed",409);
            await tx.CommitAsync(ct);SuccessfulReconciliationPlans.Remove(input.PreviewId);
            return LifecycleSuccess(new{receipt,replayed=false,historicalOnly=true});
        }
        catch(Exception ex) when(ex is GradeFault or IOException or UnauthorizedAccessException or DbException or DbUpdateException or InvalidOperationException)
        {return LifecycleFailure("reconciliation unavailable",409);}
        finally{Gate.Release();}
    }
}