using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using OpenList.Core.Drivers;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Media.Endpoints;

internal sealed record GraphIdentityInput(long FileId,string? NewPath=null);
internal sealed record GraphIdentityConfirm(Guid PreviewId,Guid RequestId);
internal sealed record GraphIdentityResult(long ItemId,long FileId,Guid ResourceId,long ResourceRevision,string Status);

internal static partial class ResourceGraphManagementEndpoints
{
    private static readonly MemoryCache IdentityPlans=new(new MemoryCacheOptions {SizeLimit=32});
    private sealed record IdentitySnapshot(long ItemId,long ItemRevision,long FileId,long FileRevision,Guid ResourceId,long ResourceRevision,
        Guid UnitId,long LinkRevision,long LibraryId,long OwnershipRevision,string Directory,string OldPath,string NewPath,
        IntakeContext Context,IntakeObservation Source,GraphNativeIdentitySpec Native,string? PreviousSeal);
    private sealed record IdentityPlan(string Action,IdentitySnapshot Snapshot,ContentPlaybackAuthProof Auth,long Actor,DateTimeOffset ExpiresAt,long StartStamp);

    private static string NativeScope(string storage,NativeSourceVersion native)=>IntakeDigest(new {StorageIdentity=storage,native.Platform,native.Volume});
    private static string NativeObject(NativeSourceVersion native)=>IntakeDigest(new {native.Platform,native.Volume,native.FileId});
    private static GraphNativeIdentitySpec GraphNativeIdentity(string storage,NativeSourceVersion native,string? content)=>new("Local:NTFS",NativeScope(storage,native),NativeObject(native),content);
    private static async Task<GraphNativeIdentitySpec> CaptureGraphNativeIdentityAsync(SourceSnapshot source,CancellationToken ct)
    {
        string? digest=null;
        if(source.Size<=BoundedNativeSourceHash.MaxBytes)
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(20));
            try{var seal=await BoundedNativeSourceHash.CaptureAsync(source.PhysicalPath,BoundedNativeSourceHash.MaxBytes,timeout.Token);if(seal?.Version==source.Native)digest=seal.Sha256;}
            catch(OperationCanceledException) when(!ct.IsCancellationRequested){/* identity does not itself prove content continuity */}
        }
        return GraphNativeIdentity(source.StorageIdentity,source.Native,digest);
    }

    private static void MapResourceIdentity(RouteGroupBuilder group)
    {
        group.MapPost("/identity/seal/preview",(long id,GraphIdentityInput x,HttpContext http,OpenListDbContext db,MountService mount,IOperationMaintenanceGate gate,TimeProvider clock)=>IdentityPreviewAsync(id,x,"seal",http,db,mount,gate,clock));
        group.MapPost("/identity/seal/confirm",(long id,GraphIdentityConfirm x,HttpContext http,OpenListDbContext db,MountService mount,IOperationMaintenanceGate gate,TimeProvider clock)=>IdentityConfirmAsync(id,x,"seal",http,db,mount,gate,clock));
        group.MapPost("/identity/rebind/preview",(long id,GraphIdentityInput x,HttpContext http,OpenListDbContext db,MountService mount,IOperationMaintenanceGate gate,TimeProvider clock)=>IdentityPreviewAsync(id,x,"rebind",http,db,mount,gate,clock));
        group.MapPost("/identity/rebind/confirm",(long id,GraphIdentityConfirm x,HttpContext http,OpenListDbContext db,MountService mount,IOperationMaintenanceGate gate,TimeProvider clock)=>IdentityConfirmAsync(id,x,"rebind",http,db,mount,gate,clock));
        MapDirectoryIdentity(group);
    }

    private static bool OldPathDefinitelyAbsent(MountService mount,string oldPath)
    {
        try
        {
            if(mount.FindDriverForPath(oldPath)?.GetType().FullName!="OpenList.Drivers.Local.LocalDriver"||!MediaCleanupService.NoLocalLink(mount,oldPath,false)||mount.Root.FileExists(new UPath(oldPath))||mount.Root.DirectoryExists(new UPath(oldPath))||
                mount.FindDriverForPath(oldPath) is not IFileSystemLocalPath local||!local.TryMapLocalPath(mount.ToDriverRelativePath(oldPath),out var physical)||
                !Directory.Exists(Path.GetDirectoryName(physical)))return false;
            try{File.GetAttributes(physical);return false;}catch(FileNotFoundException){return true;}catch(DirectoryNotFoundException){return true;}
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException){return false;}
    }

    private static async Task<string?> ReadNativeContentSealAsync(OpenListDbContext db,long itemId,long fileId,Guid resourceId,CancellationToken ct)
    {
        // The exact initial (or independently confirmed later seal) is immutable.
        // A path, mtime, or native object ID alone cannot prove unchanged content.
        var rows=await db.Set<ResourceLocationHistory>().AsNoTracking().Where(x=>x.ResourceId==resourceId&&(x.Result=="initial-observation"||x.Result=="identity-sealed"))
            .Take(3).ToArrayAsync(ct);
        if(rows.Length is 0 or >2)return null;
        foreach(var row in rows.OrderByDescending(x=>x.RecordedAt))
        {
            var receipt=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(x=>x.RequestId==row.OperationId,ct);
            if(receipt==null)return null;
            try
            {
                if(row.Result=="initial-observation")
                {
                    var e=JsonSerializer.Deserialize<GraphReceiptEnvelope<AssociationResult>>(receipt.ResultJson);
                    if(e==null||e.Binding?.Action!="association"||e.Binding.ItemId!=itemId||e.Result?.ItemId!=itemId||e.Result.FileId!=fileId||e.Result.ResourceId!=resourceId)return null;
                    if(e.NativeContentDigest is {Length:64} d&&d.All(Uri.IsHexDigit))return d;
                }
                else
                {
                    var e=JsonSerializer.Deserialize<GraphReceiptEnvelope<GraphIdentityResult>>(receipt.ResultJson);
                    if(e==null||e.Binding?.Action!="identity_seal"||e.Binding.ItemId!=itemId||e.Result?.ItemId!=itemId||e.Result.FileId!=fileId||e.Result.ResourceId!=resourceId)return null;
                    if(e.NativeContentDigest is {Length:64} d&&d.All(Uri.IsHexDigit))return d;
                }
            }
            catch(JsonException){return null;}
        }
        return null;
    }

    private static async Task<IdentitySnapshot?> CaptureIdentityAsync(long id,GraphIdentityInput input,string action,OpenListDbContext db,MountService mount,CancellationToken ct,string? movedDirectory=null)
    {
        var item=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
        var file=await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(x=>x.Id==input.FileId&&x.ItemId==id,ct);
        var link=await db.Set<MediaFileResourceLink>().AsNoTracking().SingleOrDefaultAsync(x=>x.FileId==input.FileId&&x.ItemId==id,ct);
        if(item==null||!DirectoryWork.IsDirectory(item)||file==null||link==null||item.AdditionalReadOnly||item.Folded||file.SourceRootDraftId!=null||
            await db.MediaSuppressions.AnyAsync(x=>x.FileId==file.Id,ct))return null;
        var owner=await db.Set<MediaWorkOwnership>().AsNoTracking().SingleOrDefaultAsync(x=>x.ItemId==id,ct);
        var resource=await db.Set<ResourceCatalogEntry>().AsNoTracking().SingleOrDefaultAsync(x=>x.Id==link.ResourceId,ct);
        if(owner==null||owner.Archived||owner.PrimaryLibraryId!=item.LibraryId||resource==null||resource.CurrentPath!=file.Path||resource.Size!=file.Size||resource.ActivePathDigest!=IntakePathDigest(file.Path)||
            !await db.Set<MediaLibrarySourceLink>().AnyAsync(x=>x.ItemId==id&&x.LibraryId==item.LibraryId&&x.FileId==file.Id&&x.Status=="included",ct))return null;
        var context=await CaptureIntakeContextAsync(item.LibraryId,null,db,mount,ct);
        if(context==null||!IntakePathValid(item.DirectoryPath))return null;
        if(movedDirectory==null&&(!IntakeLocal(mount,item.DirectoryPath)||!mount.Root.DirectoryExists(new UPath(item.DirectoryPath)))||movedDirectory!=null&&(!IntakePathValid(movedDirectory)||!IntakeLocal(mount,movedDirectory)||!mount.Root.DirectoryExists(new UPath(movedDirectory))||!OldPathDefinitelyAbsent(mount,item.DirectoryPath)))return null;
        var paths=await MediaActiveRootResolver.CaptureAsync(db,ct);
        if(!paths.OwnsForMutation(item.LibraryId,item.DirectoryPath)||!paths.OwnsForMutation(item.LibraryId,file.Path)||movedDirectory!=null&&!paths.OwnsForMutation(item.LibraryId,movedDirectory))return null;
        var nativeRow=await db.Set<ResourceNativeIdentity>().AsNoTracking().SingleOrDefaultAsync(x=>x.ResourceId==resource.Id,ct);
        var previousSeal=await ReadNativeContentSealAsync(db,id,file.Id,resource.Id,ct);
        var newPath=input.NewPath??file.Path;
        if(action=="seal")
        {
            if(input.NewPath!=null||previousSeal!=null)return null;
        }
        else
        {
            if(!IntakePathValid(newPath)||!MediaNaming.IsVideoFile(newPath)||newPath.Equals(file.Path,StringComparison.OrdinalIgnoreCase)||
                nativeRow==null||previousSeal==null||
                (movedDirectory==null?(!MediaActiveRootResolver.ContainsIgnoringCase(item.DirectoryPath,newPath)||!OldPathDefinitelyAbsent(mount,file.Path)):(!file.Path.StartsWith(item.DirectoryPath+"/",StringComparison.OrdinalIgnoreCase)||newPath!=movedDirectory+file.Path[item.DirectoryPath.Length..]||!OldPathDefinitelyAbsent(mount,item.DirectoryPath)))||
                await db.MediaFiles.IgnoreQueryFilters().AnyAsync(x=>x.Path.ToUpper()==newPath.ToUpperInvariant(),ct))return null;
        }
        var observed=await ObserveIntakeAsync(item.LibraryId,newPath,db,mount,context,ct);
        if(observed==null||observed.StorageId!=resource.StorageId||observed.StorageIdentity!=resource.StorageIdentity||observed.Size!=resource.Size||observed.Size>BoundedNativeSourceHash.MaxBytes)return null;
        if(action=="seal")
        {
            var current=await CaptureAsync(id,file.Id,db,mount,ct);
            if(current==null||current.Native!=observed.Native||await new ResourceGraphFoundation(db).ReadConfirmedSourceEvidenceAsync(id,file.Id,resource.Id,ct)!=ObservationDigest(current))return null;
        }
        else if(observed.CatalogPathId.HasValue||observed.FileId.HasValue)return null;
        if(mount.FindDriverForPath(newPath) is not IFileSystemLocalPath local||!local.TryMapLocalPath(mount.ToDriverRelativePath(newPath),out var physical))return null;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(20));
        NativeSourceSeal? seal;
        try {seal=await BoundedNativeSourceHash.CaptureAsync(physical,BoundedNativeSourceHash.MaxBytes,timeout.Token);}
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){return null;}
        if(seal==null||seal.Version!=observed.Native||previousSeal!=null&&seal.Sha256!=previousSeal)return null;
        var native=GraphNativeIdentity(observed.StorageIdentity,observed.Native,seal.Sha256);
        if(nativeRow!=null&&(nativeRow.Driver!=native.Driver||nativeRow.ScopeDigest!=native.ScopeDigest||nativeRow.NativeObjectDigest!=native.ObjectDigest))return null;
        if(nativeRow==null&&await db.Set<ResourceNativeIdentity>().AnyAsync(x=>x.Driver==native.Driver&&x.ScopeDigest==native.ScopeDigest&&x.NativeObjectDigest==native.ObjectDigest,ct))return null;
        return new IdentitySnapshot(id,item.Revision,file.Id,file.Revision,resource.Id,resource.Revision,link.UnitId,link.Revision,item.LibraryId,owner.Revision,item.DirectoryPath,file.Path,newPath,context,observed,native,previousSeal);
    }

    private static async Task<Resp<object>> IdentityPreviewAsync(long id,GraphIdentityInput input,string action,HttpContext http,OpenListDbContext db,MountService mount,IOperationMaintenanceGate gate,TimeProvider clock)
    {
        NoCache(http);if(!Enabled(http)||!OperatingSystem.IsWindows())return Fail("resource_graph_writes_closed",403);
        if(id<=0||input.FileId<=0||action=="seal"&&input.NewPath!=null||action=="rebind"&&!IntakePathValid(input.NewPath))return Fail("resource_graph_invalid",400);
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);if(auth==null||auth.Value.Actor.Id<=0)return Fail("resource_graph_unauthorized",403);var ct=http.RequestAborted;
        using var permit=gate.TryEnterBackgroundOperation();using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        var lib=await db.MediaItems.IgnoreQueryFilters().Where(x=>x.Id==id).Select(x=>(long?)x.LibraryId).SingleOrDefaultAsync(ct);
        using var lease=roots==null||lib==null?null:MediaLibraryLease.TryAcquire(db,lib.Value);if(lease==null)return Fail("resource_graph_busy",503);
        var proof=await CaptureIdentityAsync(id,input,action,db,mount,ct);
        if(proof==null||(await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db))?.Proof!=auth.Value.Proof)return Fail("resource_identity_review_required");
        var pid=Guid.NewGuid();var expiry=clock.GetUtcNow().Add(Lifetime);IdentityPlans.Set(pid,new IdentityPlan(action,proof,auth.Value.Proof,auth.Value.Actor.Id,expiry,clock.GetTimestamp()),new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(Lifetime));
        return Success(new {previewId=pid,expiresAt=expiry,action,itemId=id,fileId=proof.FileId,resourceId=proof.ResourceId,oldPath=proof.OldPath,newPath=proof.NewPath,isolatedOnly=true,physicalWrite=false,playbackGrant=false});
    }

    private static async Task<Resp<object>> IdentityConfirmAsync(long id,GraphIdentityConfirm input,string action,HttpContext http,OpenListDbContext db,MountService mount,IOperationMaintenanceGate gate,TimeProvider clock)
    {
        NoCache(http);if(!Enabled(http)||!OperatingSystem.IsWindows())return Fail("resource_graph_writes_closed",403);
        if(id<=0||input.PreviewId==Guid.Empty||input.RequestId==Guid.Empty)return Fail("resource_graph_invalid",400);
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);if(auth==null||auth.Value.Actor.Id<=0)return Fail("resource_graph_unauthorized",403);var ct=http.RequestAborted;
        var graph=new ResourceGraphFoundation(db);var binding=new GraphReceiptBinding(input.PreviewId,auth.Value.Proof.TokenDigest,auth.Value.Proof.ActorDigest,"identity_"+action,id);
        try
        {
            if(await graph.ReplayApiReceiptAsync<GraphIdentityResult>(input.RequestId,auth.Value.Actor.Id,binding,ct)is {} existing)
            {
                var item=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
                if(item==null||await CaptureIntakeContextAsync(item.LibraryId,null,db,mount,ct)==null||await db.MediaSuppressions.AnyAsync(x=>x.FileId==existing.FileId,ct))return Fail("resource_graph_receipt_review_required");
                return Success(new {result=existing,isolatedOnly=true,physicalWrite=false,playbackGrant=false});
            }
        }
        catch(Exception ex)when(ex is InvalidOperationException or JsonException){return Fail("resource_graph_request_conflict");}
        if(!IdentityPlans.TryGetValue(input.PreviewId,out IdentityPlan? plan)||plan==null||plan.Action!=action||plan.Snapshot.ItemId!=id||plan.Auth!=auth.Value.Proof||plan.Actor!=auth.Value.Actor.Id||clock.GetUtcNow()>=plan.ExpiresAt||clock.GetTimestamp()<plan.StartStamp||clock.GetElapsedTime(plan.StartStamp)>=Lifetime)return Fail("resource_graph_preview_changed");
        using var permit=gate.TryEnterBackgroundOperation();using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db);using var lease=roots==null?null:MediaLibraryLease.TryAcquire(db,plan.Snapshot.LibraryId);if(lease==null)return Fail("resource_graph_busy",503);
        try
        {
            var request=new GraphIdentityInput(plan.Snapshot.FileId,action=="rebind"?plan.Snapshot.NewPath:null);
            var current=await CaptureIdentityAsync(id,request,action,db,mount,ct);if(current==null||current!=plan.Snapshot)return Fail("resource_identity_review_required");
            using var handle=HoldIntakeObservation(mount,current.Source);if(handle==null||(await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db))?.Proof!=auth.Value.Proof)return Fail("resource_intake_scope_changed");
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            if(await CaptureIdentityAsync(id,request,action,db,mount,ct)!=current)return Fail("resource_identity_review_required");
            var resource=await db.Set<ResourceCatalogEntry>().SingleAsync(x=>x.Id==current.ResourceId,ct);
            var file=await db.MediaFiles.IgnoreQueryFilters().SingleAsync(x=>x.Id==current.FileId&&x.ItemId==id,ct);
            string? evidence=null;var status="sealed";
            if(action=="seal")
            {
                if(!await db.Set<ResourceNativeIdentity>().AnyAsync(x=>x.ResourceId==resource.Id,ct))db.Add(new ResourceNativeIdentity {ResourceId=resource.Id,Driver=current.Native.Driver,ScopeDigest=current.Native.ScopeDigest,NativeObjectDigest=current.Native.ObjectDigest});
            }
            else
            {
                var item=await db.MediaItems.IgnoreQueryFilters().SingleAsync(x=>x.Id==id,ct);var link=await db.Set<MediaFileResourceLink>().SingleAsync(x=>x.FileId==file.Id,ct);
                if(!OldPathDefinitelyAbsent(mount,current.OldPath))return Fail("resource_identity_review_required");
                file.Path=current.NewPath;file.Availability=MediaAvailability.Available;file.MissingSince=null;file.Revision++;item.Revision++;item.UpdatedAt=clock.GetUtcNow();link.Revision++;
                resource.CurrentPath=current.NewPath;resource.ActivePathDigest=IntakePathDigest(current.NewPath);resource.Availability="observed";resource.Revision++;
                await db.SaveChangesAsync(ct);
                var source=await CaptureAsync(id,file.Id,db,mount,ct);
                if(source==null||source.Native!=current.Source.Native||source.StorageIdentity!=current.Source.StorageIdentity||!OldPathDefinitelyAbsent(mount,current.OldPath))return Fail("resource_identity_review_required");
                evidence=ObservationDigest(source);status="rebound";
            }
            db.Add(new ResourceLocationHistory {OperationId=input.RequestId,ResourceId=resource.Id,PreviousPath=action=="rebind"?current.OldPath:null,CurrentPath=current.NewPath,Result=action=="rebind"?"resource-rebound":"identity-sealed",RecordedAt=clock.GetUtcNow()});
            var result=new GraphIdentityResult(id,file.Id,resource.Id,resource.Revision,status);
            db.Add(new ResourceGraphReceipt {RequestId=input.RequestId,ActorId=auth.Value.Actor.Id,Fingerprint=IntakeDigest(new {binding,current}),ResultJson=JsonSerializer.Serialize(new GraphReceiptEnvelope<GraphIdentityResult>(binding,result,evidence,current.Native.ContentDigest)),RecordedAt=clock.GetUtcNow()});
            await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);IdentityPlans.Remove(input.PreviewId);return Success(new {result,isolatedOnly=true,physicalWrite=false,playbackGrant=false});
        }
        catch(DbUpdateConcurrencyException){return Fail("resource_graph_confirmation_changed");}
        catch(Exception ex)when(ex is InvalidOperationException or DbUpdateException or IOException or UnauthorizedAccessException or TimeoutException){return Fail("resource_graph_outcome_unknown",503);}
    }
}