using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Media.Endpoints;

internal sealed record IntakeDecisionInput(long QueueId, long ExpectedRevision, string Action,
    long? ItemId = null, string? Title = null, MediaLibraryType? Type = null, Guid? UnitId = null,
    string? VersionLabel = null, int? Season = null, int? Episode = null, int? Segment = null, string? Reason = null);
internal sealed record IntakeDecisionConfirm(Guid PreviewId, Guid RequestId);
internal sealed record IntakeDecisionResult(long LibraryId, long QueueId, long Revision, string Status,
    long? ItemId, long? FileId, Guid? ResourceId, Guid? UnitId, string? Reason);

internal static partial class ResourceGraphManagementEndpoints
{
    private static readonly MemoryCache IntakeDecisionPlans = new(new MemoryCacheOptions { SizeLimit = 32 });
    private sealed record DecisionSource(long Id, long Revision, IntakeContext Context, IntakeObservation Observation);
    private sealed record DecisionTarget(long? ItemId, long? ItemRevision, long? OwnershipRevision,
        string Directory, string Title, MediaLibraryType Type, Guid? UnitId, long? UnitRevision, GraphNewUnitSpec? NewUnit);
    private sealed record DecisionPlan(long LibraryId, IntakeDecisionInput Input, DecisionSource Source, DecisionTarget? Target,
        ContentPlaybackAuthProof Auth, long Actor, DateTimeOffset ExpiresAt, long StartStamp);

    internal static void MapIntakeDecisions(RouteGroupBuilder group)
    {
        group.MapGet("/libraries/{id:long}/queue/{queueId:long}/targets", IntakeDecisionTargetsAsync);
        group.MapPost("/libraries/{id:long}/queue/decision/preview", IntakeDecisionPreviewAsync);
        group.MapPost("/libraries/{id:long}/queue/decision/confirm", IntakeDecisionConfirmAsync);
    }

    private static async Task<DecisionSource?> DecisionSourceAsync(long id, long queueId, OpenListDbContext db, MountService mount, CancellationToken ct)
    {
        var row=await db.Set<ResourceIntakeQueueEntry>().AsNoTracking().SingleOrDefaultAsync(x=>x.Id==queueId&&x.LibraryId==id,ct);
        if(row==null||row.Status!="pending"||row.Origin==LandingReviewOrigin)return null;
        var context=await CaptureIntakeContextAsync(id,row.DownloadId,db,mount,ct);
        var observed=context==null?null:await ObserveIntakeAsync(id,row.VirtualPath,db,mount,context,ct);
        return context!=null&&observed!=null&&row.ContextDigest==IntakePersistentContext(context)&&row.ObservationDigest==IntakePersistentObservation(observed)
            ? new DecisionSource(row.Id,row.Revision,context,observed):null;
    }

    private static bool ValidDecision(IntakeDecisionInput input)
    {
        if(input.QueueId<=0||input.ExpectedRevision<=0||input.ItemId is <=0||input.UnitId==Guid.Empty||input.Title?.Length>160||input.VersionLabel?.Length>256||
            input.Season is <0 or >999||input.Episode is <1 or >10000||input.Segment is <1 or >10000 ||
            input.Title?.Any(char.IsControl)==true||input.VersionLabel?.Any(char.IsControl)==true)return false;
        if(input.Action=="reject")return input.Reason is "not_media" or "duplicate" or "wrong_work" or "manual" &&
            input.ItemId==null&&input.Title==null&&input.Type==null&&input.UnitId==null&&input.VersionLabel==null&&input.Season==null&&input.Episode==null&&input.Segment==null;
        if(input.Reason!=null||input.UnitId!=null&&(input.VersionLabel!=null||input.Season!=null||input.Episode!=null||input.Segment!=null))return false;
        return input.Action switch
        {
            "create"=>input.ItemId==null&&input.UnitId==null&&!string.IsNullOrWhiteSpace(input.Title)&&input.Type is MediaLibraryType.Movie or MediaLibraryType.TvShow or MediaLibraryType.Code,
            "attach"=>input.ItemId!=null&&input.Title==null&&input.Type==null,
            "acknowledge"=>input.ItemId!=null&&input.Title==null&&input.Type==null&&input.UnitId==null&&input.VersionLabel==null&&input.Season==null&&input.Episode==null&&input.Segment==null,
            _=>false
        };
    }

    private static async Task<DecisionTarget?> DecisionTargetAsync(long id, IntakeDecisionInput input, DecisionSource source, OpenListDbContext db, MountService mount, CancellationToken ct)
    {
        if(input.Action=="reject")return null;
        var o=source.Observation;
        var library=await db.MediaLibraries.AsNoTracking().SingleAsync(x=>x.Id==id,ct);
        if(input.Action!="acknowledge"&&(o.CatalogPathId.HasValue||o.State=="native_alias_review"))return null;
        MediaItem? item=null; MediaWorkOwnership? ownership=null; MediaPlaybackUnit? unit=null;
        if(input.ItemId.HasValue)
        {
            item=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(x=>x.Id==input.ItemId.Value&&x.LibraryId==id,ct);
            if(item==null||!DirectoryWork.IsDirectory(item)||item.AdditionalReadOnly||item.Folded||o.ItemId.HasValue&&o.ItemId!=item.Id)return null;
            ownership=await db.Set<MediaWorkOwnership>().AsNoTracking().SingleOrDefaultAsync(x=>x.ItemId==item.Id,ct);
            if(ownership!=null&&(ownership.Archived||ownership.PrimaryLibraryId!=id||!await db.Set<MediaLibraryItemLink>().AnyAsync(x=>x.ItemId==item.Id&&x.LibraryId==id&&x.Status=="included",ct)))return null;
            if(input.UnitId.HasValue)
            {
                unit=await db.Set<MediaPlaybackUnit>().AsNoTracking().SingleOrDefaultAsync(x=>x.Id==input.UnitId&&x.ItemId==item.Id,ct);
                if(unit==null||ownership==null||o.FileId.HasValue&&await db.UserMediaFileStates.AnyAsync(x=>x.FileId==o.FileId.Value,ct))return null;
            }
        }
        else if(o.ItemId.HasValue||o.FileId.HasValue)return null;
        // Only a genuinely new directory work derives its directory from the observed file.
        // An existing unsupported origin must never fall through to this creation rule.
        var directory=DirectoryWork.IntakeDirectory(item,o.Path);
        if(directory==null)return null;
        var type=item?.Type??input.Type!.Value;
        if(type==MediaLibraryType.Mixed||library.Type!=MediaLibraryType.Mixed&&library.Type!=type)return null;
        var roots=await MediaActiveRootResolver.CaptureAsync(db,ct);
        if(!IntakePathValid(directory)||!roots.OwnsForMutation(id,directory)||!IntakeLocal(mount,directory)||
            !mount.Root.DirectoryExists(new UPath(directory))||await MediaRootReservations.OverlapsAsync(db,directory,ct,mount))return null;
        // The legacy work index still owns one real directory per library. A new work
        // may not claim an existing directory or invent a path; a human must select the matching work.
        if(item==null&&await db.MediaItems.IgnoreQueryFilters().AnyAsync(x=>x.LibraryId==id&&x.DirectoryPath.ToUpper()==directory.ToUpperInvariant(),ct))return null;
        if(input.Action=="acknowledge")
        {
            if(!o.FileId.HasValue||!o.CatalogPathId.HasValue||item==null)return null;
            var link=await db.Set<MediaFileResourceLink>().AsNoTracking().SingleOrDefaultAsync(x=>x.ItemId==item.Id&&x.FileId==o.FileId.Value&&x.ResourceId==o.CatalogPathId.Value,ct);
            var native=await CaptureAsync(item.Id,o.FileId.Value,db,mount,ct);
            if(link==null||native==null||await new ResourceGraphFoundation(db).ReadConfirmedSourceEvidenceAsync(item.Id,o.FileId.Value,link.ResourceId,ct)!=ObservationDigest(native))return null;
            unit=await db.Set<MediaPlaybackUnit>().AsNoTracking().SingleOrDefaultAsync(x=>x.Id==link.UnitId&&x.ItemId==item.Id,ct);
            if(unit==null)return null;
        }
        else if(o.FileId.HasValue&&await db.Set<MediaFileResourceLink>().AnyAsync(x=>x.FileId==o.FileId.Value,ct))return null;
        GraphNewUnitSpec? spec=null;
        if(unit==null)
        {
            if(type==MediaLibraryType.TvShow&&(input.Season==null||input.Episode==null)||type!=MediaLibraryType.TvShow&&(input.Season.HasValue||input.Episode.HasValue))return null;
            spec=new GraphNewUnitSpec(input.VersionLabel?.Trim()??"",input.Season,input.Episode,input.Segment);
            // A second identical semantic unit must be explicitly selected, never silently merged.
            if(item!=null&&await db.Set<MediaPlaybackUnit>().AnyAsync(x=>x.ItemId==item.Id&&x.VersionLabel==spec.Label&&x.Season==spec.Season&&x.Episode==spec.Episode&&x.Segment==spec.Segment,ct))return null;
        }
        return new DecisionTarget(item?.Id,item?.Revision,ownership?.Revision,directory,item?.Title??input.Title!.Trim(),type,unit?.Id,unit?.Revision,spec);
    }

    private static async Task<Resp<object>> IntakeDecisionTargetsAsync(long id,long queueId,string? title,long? after,HttpContext http, OpenListDbContext db, MountService mount,IOperationMaintenanceGate gate)
    {
        NoCache(http);
        if(!Enabled(http)||!OperatingSystem.IsWindows())return Fail("resource_graph_writes_closed",403);
        if(queueId<=0||id<=0||after<0||title?.Length>120)return Fail("resource_graph_invalid",400);
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
        if(auth==null||auth.Value.Actor.Id<=0)return Fail("resource_graph_unauthorized",403);
        using var permit=gate.TryEnterBackgroundOperation(); using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db); using var lease=roots==null?null:MediaLibraryLease.TryAcquire(db,id);
        if(lease==null)return Fail("resource_graph_busy",503);
        var ct=http.RequestAborted;
        var source=await DecisionSourceAsync(id,queueId,db,mount,ct);
        if(source==null)return Fail("resource_intake_candidate_changed");
        var query=DirectoryWork.Query(db.MediaItems.AsNoTracking()).Where(x=>x.LibraryId==id&&x.SourceRootDraftId==null&&!x.Folded&&x.Id>(after??0));
        if(source.Observation.ItemId.HasValue)query=query.Where(x=>x.Id==source.Observation.ItemId.Value);
        if(!string.IsNullOrWhiteSpace(title))query=query.Where(x=>x.Title.Contains(title));
        var rows=await query.OrderBy(x=>x.Id).Take(21).ToArrayAsync(ct);
        var options=new List<object>();
        var activeRoots=await MediaActiveRootResolver.CaptureAsync(db,ct);
        foreach(var item in rows.Take(20))
        {
            if(!DirectoryWork.IsDirectory(item))continue;
            var owner=await db.Set<MediaWorkOwnership>().AsNoTracking().SingleOrDefaultAsync(x=>x.ItemId==item.Id,ct);
            if(owner!=null&&(owner.Archived||owner.PrimaryLibraryId!=id)||!IntakePathValid(item.DirectoryPath)||!activeRoots.OwnsForMutation(id,item.DirectoryPath)||!IntakeLocal(mount,item.DirectoryPath)||!mount.Root.DirectoryExists(new UPath(item.DirectoryPath))||await MediaRootReservations.OverlapsAsync(db,item.DirectoryPath,ct,mount))continue;
            var units=await db.Set<MediaPlaybackUnit>().AsNoTracking().Where(x=>x.ItemId==item.Id).OrderBy(x=>x.Id).Take(101).ToArrayAsync(ct);
            if(units.Length>100)continue;
            options.Add(new {itemId=item.Id,item.Title,item.Type,units=units.Select(u=>new {unitId=u.Id,u.VersionLabel,u.Season,u.Episode,u.Segment})});
        }
        if(await DecisionSourceAsync(id,queueId,db,mount,ct)!=source||(await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db))?.Proof!=auth.Value.Proof)return Fail("resource_intake_scope_changed");
        var directory=source.Observation.Path[..source.Observation.Path.LastIndexOf('/')];
        var availableDirectory=!await db.MediaItems.IgnoreQueryFilters().AnyAsync(x=>x.LibraryId==id&&x.DirectoryPath.ToUpper()==directory.ToUpperInvariant(),ct);
        return Success(new {libraryId=id,queueId,source.Revision,targets=options,next=rows.Length>20?(long?)rows[19].Id:null,
            createAllowed=availableDirectory&&!source.Observation.ItemId.HasValue&&!source.Observation.CatalogPathId.HasValue,
            acknowledgeAllowed=source.Observation.CatalogPathId.HasValue&&source.Observation.FileId.HasValue,legacyItemId=source.Observation.ItemId,playbackGrant=false});
    }

    private static async Task<Resp<object>> IntakeDecisionPreviewAsync(long id,IntakeDecisionInput input,HttpContext http,OpenListDbContext db,MountService mount,IOperationMaintenanceGate gate,TimeProvider clock)
    {
        NoCache(http);
        if(!Enabled(http)||!OperatingSystem.IsWindows())return Fail("resource_graph_writes_closed",403);
        if(id<=0||!ValidDecision(input))return Fail("resource_graph_invalid",400);
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
        if(auth==null||auth.Value.Actor.Id<=0)return Fail("resource_graph_unauthorized",403);
        using var permit=gate.TryEnterBackgroundOperation(); using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db); using var lease=roots==null?null:MediaLibraryLease.TryAcquire(db,id);
        if(lease==null)return Fail("resource_graph_busy",503);
        var ct=http.RequestAborted;
        var source=await DecisionSourceAsync(id,input.QueueId,db,mount,ct);
        if(source==null||source.Revision!=input.ExpectedRevision)return Fail("resource_intake_candidate_changed");
        var target=await DecisionTargetAsync(id,input,source,db,mount,ct);
        if(target==null&&input.Action!="reject")return Fail("resource_intake_target_review_required");
        if(await DecisionSourceAsync(id,input.QueueId,db,mount,ct)!=source||(await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db))?.Proof!=auth.Value.Proof)return Fail("resource_intake_scope_changed");
        var previewId=Guid.NewGuid(); var expires=clock.GetUtcNow().Add(Lifetime);
        IntakeDecisionPlans.Set(previewId,new DecisionPlan(id,input,source,target,auth.Value.Proof,auth.Value.Actor.Id,expires,clock.GetTimestamp()),new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(Lifetime));
        return Success(new {previewId,expiresAt=expires,libraryId=id,queueId=input.QueueId,action=input.Action,path=source.Observation.Path,
            size=source.Observation.Size,itemId=target?.ItemId,title=target?.Title,unitId=target?.UnitId,unit=target?.NewUnit,reason=input.Reason,
            isolatedOnly=true,playbackGrant=false});
    }

    private static async Task<Resp<object>> IntakeDecisionConfirmAsync(long id,IntakeDecisionConfirm input,HttpContext http,OpenListDbContext db,MountService mount,IOperationMaintenanceGate gate,TimeProvider clock)
    {
        NoCache(http);
        if(!Enabled(http)||!OperatingSystem.IsWindows())return Fail("resource_graph_writes_closed",403);
        if(id<=0||input.PreviewId==Guid.Empty||input.RequestId==Guid.Empty)return Fail("resource_graph_invalid",400);
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
        if(auth==null||auth.Value.Actor.Id<=0)return Fail("resource_graph_unauthorized",403);
        var ct=http.RequestAborted;
        var binding=new GraphReceiptBinding(input.PreviewId,auth.Value.Proof.TokenDigest,auth.Value.Proof.ActorDigest,"intake_decision",id);
        var graph=new ResourceGraphFoundation(db);
        try
        {
            if(await graph.ReplayApiReceiptAsync<IntakeDecisionResult>(input.RequestId,auth.Value.Actor.Id,binding,ct) is {} replay)
            {
                if(await CaptureIntakeContextAsync(id,null,db,mount,ct)==null)return Fail("resource_graph_receipt_review_required");
                return Success(new {result=replay,playbackGrant=false,isolatedOnly=true});
            }
        }
        catch(Exception ex) when(ex is InvalidOperationException or JsonException){return Fail("resource_graph_request_conflict");}
        if(!IntakeDecisionPlans.TryGetValue(input.PreviewId,out DecisionPlan? plan)||plan==null||plan.LibraryId!=id||plan.Auth!=auth.Value.Proof||plan.Actor!=auth.Value.Actor.Id||
            clock.GetUtcNow()>=plan.ExpiresAt||clock.GetTimestamp()<plan.StartStamp||clock.GetElapsedTime(plan.StartStamp)>=Lifetime)return Fail("resource_graph_preview_changed");
        using var permit=gate.TryEnterBackgroundOperation(); using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db); using var lease=roots==null?null:MediaLibraryLease.TryAcquire(db,id);
        if(lease==null)return Fail("resource_graph_busy",503);
        try
        {
            var source=await DecisionSourceAsync(id,plan.Input.QueueId,db,mount,ct);
            if(source==null||source!=plan.Source||await DecisionTargetAsync(id,plan.Input,source,db,mount,ct)!=plan.Target)return Fail("resource_intake_candidate_changed");
            using var handle=HoldIntakeObservation(mount,source.Observation);
            if(handle==null||(await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db))?.Proof!=auth.Value.Proof)return Fail("resource_intake_scope_changed");
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var row=await db.Set<ResourceIntakeQueueEntry>().SingleAsync(x=>x.Id==source.Id&&x.LibraryId==id,ct);
            if(row.Status!="pending"||row.Revision!=source.Revision||await DecisionSourceAsync(id,row.Id,db,mount,ct)!=source||await DecisionTargetAsync(id,plan.Input,source,db,mount,ct)!=plan.Target)return Fail("resource_intake_candidate_changed");
            AssociationResult? association=null; var outcome="rejected";
            if(plan.Input.Action!="reject"&&plan.Target is {} target)
            {
                if(plan.Input.Action=="acknowledge")
                {
                    association=new AssociationResult(target.ItemId!.Value,source.Observation.FileId!.Value,source.Observation.CatalogPathId!.Value,target.UnitId!.Value);
                    outcome="acknowledged";
                }
                else
                {
                    var now=clock.GetUtcNow(); var o=source.Observation;
                    var item=target.ItemId.HasValue?await db.MediaItems.IgnoreQueryFilters().SingleAsync(x=>x.Id==target.ItemId.Value,ct):
                        new MediaItem {LibraryId=id,DirectoryPath=target.Directory,Title=target.Title,Type=target.Type,Revision=1,Status=MediaItemStatus.Pending,CreatedAt=now,UpdatedAt=now};
                    if(!DirectoryWork.IsDirectory(item)||DirectoryWork.Require(item).Path!=target.Directory)return Fail("resource_intake_candidate_changed");
                    if(!target.ItemId.HasValue){db.Add(item);await db.SaveChangesAsync(ct);}
                    var file=o.FileId.HasValue?await db.MediaFiles.IgnoreQueryFilters().SingleAsync(x=>x.Id==o.FileId.Value,ct):
                        new MediaFile {ItemId=item.Id,Path=o.Path,Size=o.Size,Revision=1,Availability=MediaAvailability.Available,CreatedAt=now};
                    if(!o.FileId.HasValue){db.Add(file); if(target.ItemId.HasValue){item.Revision++;item.UpdatedAt=now;} await db.SaveChangesAsync(ct);}
                    var current=await CaptureAsync(item.Id,file.Id,db,mount,ct);
                    if(current==null||current.Native!=o.Native||current.Path!=o.Path||current.Size!=o.Size||current.StorageIdentity!=o.StorageIdentity||current.ConfigurationDigest!=o.Configuration||current.RuntimeDigest!=o.Runtime)
                        return Fail("resource_intake_candidate_changed");
                    var associateId=Guid.NewGuid();
                    var associationBinding=new GraphReceiptBinding(input.PreviewId,auth.Value.Proof.TokenDigest,auth.Value.Proof.ActorDigest,"association",item.Id);
                    association=await graph.ConfirmLegacyAssociationAsync(new ConfirmLegacyAssociation(associateId,auth.Value.Actor.Id,item.Id,item.Revision,file.Id,file.Revision,id,
                        new LegacyAssociationObservation(o.StorageId,o.StorageIdentity,o.Path,o.Size),target.UnitId,target.UnitRevision,associationBinding,ObservationDigest(current)),ct,joinTransaction:true,newUnit:target.NewUnit,nativeIdentity:await CaptureGraphNativeIdentityAsync(current,ct));
                    outcome="admitted";
                }
            }
            row.Status=outcome; row.Revision++; row.LastRequestId=input.RequestId;
            var result=new IntakeDecisionResult(id,row.Id,row.Revision,outcome,association?.ItemId,association?.FileId,association?.ResourceId,association?.UnitId,plan.Input.Reason);
            db.Add(new ResourceGraphReceipt {RequestId=input.RequestId,ActorId=auth.Value.Actor.Id,Fingerprint=IntakeDigest(new {binding,plan.Input,Source=source.Observation,plan.Target}),
                ResultJson=JsonSerializer.Serialize(new GraphReceiptEnvelope<IntakeDecisionResult>(binding,result,IntakePersistentObservation(source.Observation))),RecordedAt=clock.GetUtcNow()});
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); IntakeDecisionPlans.Remove(input.PreviewId);
            return Success(new {result,isolatedOnly=true,playbackGrant=false});
        }
        catch(DbUpdateConcurrencyException){return Fail("resource_graph_confirmation_changed");}
        catch(Exception ex) when(ex is InvalidOperationException or DbUpdateException or IOException or UnauthorizedAccessException or TimeoutException){return Fail("resource_graph_outcome_unknown",503);}
    }
}