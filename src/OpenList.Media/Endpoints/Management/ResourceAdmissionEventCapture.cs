using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;
using OpenList.Plugin.Event;
using OpenList.Plugin.Hosting;

namespace OpenList.Media.Endpoints;

internal static partial class ResourceGraphManagementEndpoints
{
    internal static Task<bool> CaptureAdmittedResourceEventAsync(long queueId,long libraryId,long ownerId,OpenListDbContext db,MountService mounts,IOperationMaintenanceGate gate,RevokedTokenRegistry revoked,PluginWorkflowRuntime events,Func<bool> policyCurrent,CancellationToken request)
        =>VerifyAdmittedResourceEventAsync(queueId,libraryId,ownerId,db,mounts,gate,revoked,events,policyCurrent,request,null);

    private static bool AdmissionDigest(string? v)=>v is {Length:64}&&v.All(char.IsAsciiHexDigit);

    private sealed record AdmissionAcl(long Library,long Work,long Unit,long File,string Digest);
    private sealed record AdmissionReviewEvidence(PluginEvent Event,Guid AdmissionRequest,Guid AssociationRequest,string ReceiptDigest,string SourceDigest,AdmissionAcl Acl);

    // A source event is a report of an actual committed manual admission, not a grant to
    // read/play the resource or invoke an automation. Both the admission and original
    // association receipts must match, and a current full content/native check is held
    // under the normal maintenance/root/library leases until the journal write completes.
    private static async Task<bool> VerifyAdmittedResourceEventAsync(long queueId,long libraryId,long ownerId,
        OpenListDbContext db,MountService mounts,IOperationMaintenanceGate gate,RevokedTokenRegistry revoked,
        PluginWorkflowRuntime events,Func<bool> policyCurrent,CancellationToken request,Func<AdmissionReviewEvidence,CancellationToken,Task<bool>>? review)
    {
        if(!OperatingSystem.IsWindows()||queueId<=0||libraryId<=0||ownerId<=0||!policyCurrent())return false;
        using var permit=gate.TryEnterBackgroundOperation();
        using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        using var lease=roots==null?null:MediaLibraryLease.TryAcquire(db,libraryId);
        if(lease==null)return false;
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(request);deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var ct=deadline.Token;
        var queue=await db.Set<ResourceIntakeQueueEntry>().AsNoTracking().SingleOrDefaultAsync(x=>x.Id==queueId&&x.LibraryId==libraryId,ct);
        if(queue is null||queue.Status!="admitted"||queue.Origin is not("manual_selection" or "scan_preview")||queue.DownloadId!=null||
            queue.LastRequestId==Guid.Empty||queue.Revision<2||!AdmissionDigest(queue.ObservationDigest)||!AdmissionDigest(queue.ContextDigest))return false;
        var decision=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(x=>x.RequestId==queue.LastRequestId&&x.ActorId==ownerId,ct);
        if(decision is null||!AdmissionDigest(decision.Fingerprint)||decision.ResultJson.Length>64*1024)return false;
        var envelope=JsonSerializer.Deserialize<GraphReceiptEnvelope<IntakeDecisionResult>>(decision.ResultJson);
        var b=envelope?.Binding;var result=envelope?.Result;
        if(b is null||b.Action!="intake_decision"||b.ItemId!=libraryId||b.PreviewId==Guid.Empty||!AdmissionDigest(b.TokenDigest)||!AdmissionDigest(b.ActorDigest)||
            result is null||result.Status!="admitted"||result.LibraryId!=libraryId||result.QueueId!=queue.Id||result.Revision!=queue.Revision||
            result.ItemId is not long itemId||itemId<=0||result.FileId is not long fileId||fileId<=0||result.ResourceId is not Guid resourceId||resourceId==Guid.Empty||
            result.UnitId is not Guid unitId||unitId==Guid.Empty||envelope!.EvidenceDigest!=queue.ObservationDigest)return false;
        async Task<AdmissionAcl?> OwnerCurrent()
        {
            var actor=await db.Users.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==ownerId&&!x.Disabled,ct);
            if(actor==null||ContentPlaybackGrantEndpoints.ActorDigest(actor)!=b.ActorDigest||revoked.IsFingerprintRevoked(b.TokenDigest)||!policyCurrent())return null;
            // The administering actor does not inherit reader access. All four current explicit grants are mandatory.
            var grants=await db.Set<MediaGraphConsumerGrant>().AsNoTracking().Where(x=>x.UserId==ownerId&&x.LibraryId==libraryId&&
                (x.ItemId==0&&x.UnitId==Guid.Empty&&x.FileId==0||x.ItemId==itemId&&
                 (x.UnitId==Guid.Empty&&x.FileId==0||x.UnitId==unitId&&(x.FileId==0||x.FileId==fileId)))).ToListAsync(ct);
            // Admission receipts predate explicit grant snapshots. With no historical four-scope revision proof, conservatively refuse any revoked/regranted scope.
            if(grants.Count!=4||grants.Any(g=>!g.Allowed||g.Revision<1||(review is null&&g.Revision!=1))||
               !MediaGraphConsumerAccess.Allowed(grants,libraryId)||!MediaGraphConsumerAccess.Allowed(grants,libraryId,itemId)||
               !MediaGraphConsumerAccess.Allowed(grants,libraryId,itemId,unitId)||!MediaGraphConsumerAccess.Allowed(grants,libraryId,itemId,unitId,fileId))return null;
            var ordered=grants.OrderBy(g=>g.ItemId).ThenBy(g=>g.UnitId).ThenBy(g=>g.FileId).ToArray();
            return new(ordered[0].Revision,ordered[1].Revision,ordered[2].Revision,ordered[3].Revision,IntakeDigest(ordered));
        }
        var acl=await OwnerCurrent();if(acl is null)return false;
        var context=await CaptureIntakeContextAsync(libraryId,null,db,mounts,ct);
        if(context==null||IntakePersistentContext(context)!=queue.ContextDigest)return false;
        var resource=await db.Set<ResourceCatalogEntry>().AsNoTracking().SingleOrDefaultAsync(x=>x.Id==resourceId,ct);
        if(resource is null||resource.Revision!=1||resource.Availability!="observed"||resource.StorageId!=queue.StorageId||resource.StorageIdentity!=queue.StorageIdentity||
            resource.CurrentPath!=queue.VirtualPath||resource.ActivePathDigest!=queue.PathDigest||resource.Size!=queue.Size)return false;
        if(!await db.Set<MediaWorkOwnership>().AsNoTracking().AnyAsync(x=>x.ItemId==itemId&&!x.Archived&&x.PrimaryLibraryId==libraryId,ct)||
           !await db.Set<MediaLibraryItemLink>().AsNoTracking().AnyAsync(x=>x.ItemId==itemId&&x.LibraryId==libraryId&&x.Status=="included",ct)||
           !await db.Set<MediaLibrarySourceLink>().AsNoTracking().AnyAsync(x=>x.ItemId==itemId&&x.LibraryId==libraryId&&x.FileId==fileId&&x.Status=="included",ct)||
           !await db.Set<MediaFileResourceLink>().AsNoTracking().AnyAsync(x=>x.ItemId==itemId&&x.FileId==fileId&&x.ResourceId==resourceId&&x.UnitId==unitId,ct)||
           !await db.Set<MediaPlaybackUnit>().AsNoTracking().AnyAsync(x=>x.Id==unitId&&x.ItemId==itemId,ct))return false;
        var history=await db.Set<ResourceLocationHistory>().AsNoTracking().Where(x=>x.ResourceId==resourceId).Take(2).ToArrayAsync(ct);
        if(history.Length!=1||history[0].Result!="initial-observation"||history[0].CurrentPath!=queue.VirtualPath)return false;
        var associated=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(x=>x.RequestId==history[0].OperationId&&x.ActorId==ownerId,ct);
        if(associated is null||!AdmissionDigest(associated.Fingerprint)||associated.ResultJson.Length>64*1024)return false;
        var a=JsonSerializer.Deserialize<GraphReceiptEnvelope<AssociationResult>>(associated.ResultJson);
        if(a?.Binding!=new GraphReceiptBinding(b.PreviewId,b.TokenDigest,b.ActorDigest,"association",itemId)||
            a.Result!=new AssociationResult(itemId,fileId,resourceId,unitId)||!AdmissionDigest(a.EvidenceDigest)||!AdmissionDigest(a.NativeContentDigest))return false;
        // Even a stale admission receipt cannot expose an identifier after source replacement,
        // mount/root change, archived ownership, suppression or protected-library transition.
        var current=await CaptureAsync(itemId,fileId,db,mounts,ct);
        if(current==null||current.LibraryId!=libraryId||current.Path!=queue.VirtualPath||current.StorageId!=queue.StorageId||current.StorageIdentity!=queue.StorageIdentity||
            current.Size!=queue.Size||ObservationDigest(current)!=a.EvidenceDigest)return false;
        using var handle=File.OpenHandle(current.PhysicalPath,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(NativeSourceVersionReader.Capture(handle)!=current.Native)return false;
        var native=await CaptureGraphNativeIdentityAsync(current,ct);
        if(!AdmissionDigest(native.ContentDigest)||native.ContentDigest!=a.NativeContentDigest||!await db.Set<ResourceNativeIdentity>().AsNoTracking().AnyAsync(x=>x.ResourceId==resourceId&&
            x.Driver==native.Driver&&x.ScopeDigest==native.ScopeDigest&&x.NativeObjectDigest==native.ObjectDigest,ct))return false;
        if(await CaptureAsync(itemId,fileId,db,mounts,ct)!=current||await CaptureIntakeContextAsync(libraryId,null,db,mounts,ct)!=context||await OwnerCurrent()!=acl)return false;
        var stableId=IntakeDigest(new{kind="manual-resource-admitted-v1",decision.RequestId,decision.ActorId,queue.Id,result.ResourceId});
        // Stable resource UUID plus opaque work ID only. No title, path, metadata, actor ID,
        // underlying token, provider request or file name leaves the source verification.
        var workId=IntakeDigest(new{kind="resource-work-v1",itemId});
        var evt=new PluginEvent(stableId,PluginEventType.ResourceDiscovered,1,decision.RecordedAt.ToUniversalTime(),resourceId.ToString("N"),workId,1,stableId,null);
        if(review is not null)
        {
            if(events.FindEvent(stableId)!=evt)return false;
            return await review(new(evt,decision.RequestId,associated.RequestId,IntakeDigest(new{decision.Fingerprint,decision.ResultJson,AssociationFingerprint=associated.Fingerprint,AssociationJson=associated.ResultJson}),native.ContentDigest!,acl),ct);
        }
        events.RecordEvent(evt);
        return true;
    }
}
