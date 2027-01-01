using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Win32.SafeHandles;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Media.Endpoints;

internal sealed record GraphDirectoryIdentityInput(string NewDirectory);
internal sealed record GraphDirectoryIdentityRow(long FileId,Guid ResourceId,long ResourceRevision,string EvidenceDigest);
internal sealed record GraphDirectoryIdentityResult(long ItemId,string Status,GraphDirectoryIdentityRow[] Rows);

internal static partial class ResourceGraphManagementEndpoints
{
    private const int DirectoryIdentityMaxFiles=16;
    private static readonly MemoryCache DirectoryIdentityPlans=new(new MemoryCacheOptions {SizeLimit=16});
    private sealed record DirectoryIdentitySnapshot(long ItemId,long ItemRevision,long LibraryId,string OldDirectory,string NewDirectory,IdentitySnapshot[] Files);
    private sealed record DirectoryIdentityPlan(DirectoryIdentitySnapshot Snapshot,ContentPlaybackAuthProof Auth,long Actor,DateTimeOffset ExpiresAt,long StartStamp);
    private static bool SameDirectoryIdentity(DirectoryIdentitySnapshot? a,DirectoryIdentitySnapshot? b)=>a!=null&&b!=null&&a.ItemId==b.ItemId&&a.ItemRevision==b.ItemRevision&&a.LibraryId==b.LibraryId&&a.OldDirectory==b.OldDirectory&&a.NewDirectory==b.NewDirectory&&a.Files.SequenceEqual(b.Files);
    private static void MapDirectoryIdentity(RouteGroupBuilder group)
    {
        group.MapPost("/identity/directory-rebind/preview",DirectoryIdentityPreviewAsync);
        group.MapPost("/identity/directory-rebind/confirm",DirectoryIdentityConfirmAsync);
    }
    private static async Task<DirectoryIdentitySnapshot?> CaptureDirectoryIdentityAsync(long id,string newDirectory,OpenListDbContext db,MountService mount,CancellationToken ct)
    {
        var item=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
        if(item==null||!DirectoryWork.IsDirectory(item)||item.AdditionalReadOnly||item.Folded||!IntakePathValid(item.DirectoryPath)||!IntakePathValid(newDirectory))return null;
        var ctx=await CaptureIntakeContextAsync(item.LibraryId,null,db,mount,ct);if(ctx==null)return null;
        if(item.DirectoryPath.Equals(ctx.Target.Root,StringComparison.OrdinalIgnoreCase)||newDirectory.Equals(ctx.Target.Root,StringComparison.OrdinalIgnoreCase)||
            MediaActiveRootResolver.ContainsIgnoringCase(item.DirectoryPath,newDirectory)||MediaActiveRootResolver.ContainsIgnoringCase(newDirectory,item.DirectoryPath)||
            !OldPathDefinitelyAbsent(mount,item.DirectoryPath)||!IntakeLocal(mount,newDirectory)||!mount.Root.DirectoryExists(new UPath(newDirectory))||
            await MediaRootReservations.OverlapsAsync(db,newDirectory,ct,mount)||await db.MediaItems.IgnoreQueryFilters().AnyAsync(x=>x.LibraryId==item.LibraryId&&x.Id!=item.Id&&x.DirectoryPath.ToUpper()==newDirectory.ToUpperInvariant(),ct))return null;
        var roots=await MediaActiveRootResolver.CaptureAsync(db,ct);if(!roots.OwnsForMutation(item.LibraryId,item.DirectoryPath)||!roots.OwnsForMutation(item.LibraryId,newDirectory))return null;
        var files=await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().Where(x=>x.ItemId==id).OrderBy(x=>x.Id).Take(DirectoryIdentityMaxFiles+1).ToArrayAsync(ct);
        if(files.Length is 0 or >DirectoryIdentityMaxFiles||files.Any(x=>x.SourceRootDraftId!=null||x.Size<=0||x.Size>BoundedNativeSourceHash.MaxBytes||!x.Path.StartsWith(item.DirectoryPath+"/",StringComparison.OrdinalIgnoreCase))||
            files.Sum(x=>x.Size)>BoundedNativeSourceHash.MaxBytes)return null;
        var mapped=new HashSet<string>(StringComparer.OrdinalIgnoreCase);var verified=new List<IdentitySnapshot>();
        foreach(var file in files)
        {
            var target=newDirectory+file.Path[item.DirectoryPath.Length..];if(!mapped.Add(target))return null;
            var proof=await CaptureIdentityAsync(id,new GraphIdentityInput(file.Id,target),"rebind",db,mount,ct,newDirectory);
            if(proof==null||proof.Context!=ctx||proof.ItemRevision!=item.Revision)return null;verified.Add(proof);
        }
        return new DirectoryIdentitySnapshot(id,item.Revision,item.LibraryId,item.DirectoryPath,newDirectory,verified.ToArray());
    }
    private static async Task<Resp<object>> DirectoryIdentityPreviewAsync(long id,GraphDirectoryIdentityInput input,HttpContext http,OpenListDbContext db,MountService mount,IOperationMaintenanceGate gate,TimeProvider clock)
    {
        NoCache(http);if(!Enabled(http)||!OperatingSystem.IsWindows())return Fail("resource_graph_writes_closed",403);if(id<=0||!IntakePathValid(input.NewDirectory))return Fail("resource_graph_invalid",400);
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);if(auth==null||auth.Value.Actor.Id<=0)return Fail("resource_graph_unauthorized",403);
        using var permit=gate.TryEnterBackgroundOperation();using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db);using var timeout=CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);timeout.CancelAfter(TimeSpan.FromSeconds(45));var ct=timeout.Token;
        var lib=await db.MediaItems.IgnoreQueryFilters().Where(x=>x.Id==id).Select(x=>(long?)x.LibraryId).SingleOrDefaultAsync(ct);using var lease=roots==null||lib==null?null:MediaLibraryLease.TryAcquire(db,lib.Value);if(lease==null)return Fail("resource_graph_busy",503);
        try
        {
            var snapshot=await CaptureDirectoryIdentityAsync(id,input.NewDirectory,db,mount,ct);
            if(snapshot==null||(await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db))?.Proof!=auth.Value.Proof)return Fail("resource_identity_review_required");
            var pid=Guid.NewGuid();var expires=clock.GetUtcNow().Add(Lifetime);DirectoryIdentityPlans.Set(pid,new DirectoryIdentityPlan(snapshot,auth.Value.Proof,auth.Value.Actor.Id,expires,clock.GetTimestamp()),new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(Lifetime));
            return Success(new {previewId=pid,expiresAt=expires,action="directory-rebind",itemId=id,oldPath=snapshot.OldDirectory,newPath=snapshot.NewDirectory,
                rows=snapshot.Files.Select(x=>new {x.FileId,x.ResourceId,x.OldPath,x.NewPath}),isolatedOnly=true,physicalWrite=false,playbackGrant=false});
        }
        catch(OperationCanceledException)when(!http.RequestAborted.IsCancellationRequested){return Fail("resource_intake_limit");}
        catch(Exception ex)when(ex is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException){return Fail("resource_identity_review_required");}
    }
    private static object DirectoryIdentityPublicResult(GraphDirectoryIdentityResult x)=>new {result=new {x.ItemId,x.Status,rows=x.Rows.Select(r=>new {r.FileId,r.ResourceId,r.ResourceRevision})},isolatedOnly=true,physicalWrite=false,playbackGrant=false};
    private static async Task<Resp<object>> DirectoryIdentityConfirmAsync(long id,GraphIdentityConfirm input,HttpContext http,OpenListDbContext db,MountService mount,IOperationMaintenanceGate gate,TimeProvider clock)
    {
        NoCache(http);if(!Enabled(http)||!OperatingSystem.IsWindows())return Fail("resource_graph_writes_closed",403);if(id<=0||input.PreviewId==Guid.Empty||input.RequestId==Guid.Empty)return Fail("resource_graph_invalid",400);
        var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);if(auth==null||auth.Value.Actor.Id<=0)return Fail("resource_graph_unauthorized",403);var binding=new GraphReceiptBinding(input.PreviewId,auth.Value.Proof.TokenDigest,auth.Value.Proof.ActorDigest,"identity_directory_rebind",id);
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);timeout.CancelAfter(TimeSpan.FromSeconds(60));var ct=timeout.Token;
        try
        {
            if(await new ResourceGraphFoundation(db).ReplayApiReceiptAsync<GraphDirectoryIdentityResult>(input.RequestId,auth.Value.Actor.Id,binding,ct)is {} replay)
            {
                var item=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
                if(item==null||await CaptureIntakeContextAsync(item.LibraryId,null,db,mount,ct)==null||replay.Rows.Any(x=>x.FileId<=0)||await db.MediaSuppressions.AnyAsync(x=>x.ItemId==id,ct))return Fail("resource_graph_receipt_review_required");
                return Success(DirectoryIdentityPublicResult(replay));
            }
        }
        catch(Exception ex)when(ex is InvalidOperationException or JsonException){return Fail("resource_graph_request_conflict");}
        if(!DirectoryIdentityPlans.TryGetValue(input.PreviewId,out DirectoryIdentityPlan? plan)||plan==null||plan.Snapshot.ItemId!=id||plan.Actor!=auth.Value.Actor.Id||plan.Auth!=auth.Value.Proof||clock.GetUtcNow()>=plan.ExpiresAt||clock.GetTimestamp()<plan.StartStamp||clock.GetElapsedTime(plan.StartStamp)>=Lifetime)return Fail("resource_graph_preview_changed");
        using var permit=gate.TryEnterBackgroundOperation();using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db);using var lease=roots==null?null:MediaLibraryLease.TryAcquire(db,plan.Snapshot.LibraryId);if(lease==null)return Fail("resource_graph_busy",503);
        var handles=new List<SafeFileHandle>();
        try
        {
            var snapshot=await CaptureDirectoryIdentityAsync(id,plan.Snapshot.NewDirectory,db,mount,ct);if(!SameDirectoryIdentity(snapshot,plan.Snapshot))return Fail("resource_identity_review_required");
            foreach(var file in snapshot!.Files){var handle=HoldIntakeObservation(mount,file.Source);if(handle==null)return Fail("resource_identity_review_required");handles.Add(handle);}
            if((await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db))?.Proof!=auth.Value.Proof)return Fail("resource_graph_session_changed",403);
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            if(!SameDirectoryIdentity(snapshot,await CaptureDirectoryIdentityAsync(id,snapshot.NewDirectory,db,mount,ct)))return Fail("resource_identity_review_required");
            var item=await db.MediaItems.IgnoreQueryFilters().SingleAsync(x=>x.Id==id,ct);item.DirectoryPath=snapshot.NewDirectory;item.Revision++;item.UpdatedAt=clock.GetUtcNow();
            foreach(var s in snapshot.Files)
            {
                var resource=await db.Set<ResourceCatalogEntry>().SingleAsync(x=>x.Id==s.ResourceId,ct);var file=await db.MediaFiles.IgnoreQueryFilters().SingleAsync(x=>x.ItemId==id&&x.Id==s.FileId,ct);var link=await db.Set<MediaFileResourceLink>().SingleAsync(x=>x.FileId==file.Id,ct);
                if(file.Path!=s.OldPath||resource.CurrentPath!=s.OldPath||resource.Revision!=s.ResourceRevision||file.Revision!=s.FileRevision||link.Revision!=s.LinkRevision)return Fail("resource_identity_review_required");
                file.Path=s.NewPath;file.Availability=MediaAvailability.Available;file.MissingSince=null;file.Revision++;link.Revision++;
                resource.CurrentPath=s.NewPath;resource.ActivePathDigest=IntakePathDigest(s.NewPath);resource.Availability="observed";resource.Revision++;
            }
            await db.SaveChangesAsync(ct);
            if(!OldPathDefinitelyAbsent(mount,snapshot.OldDirectory))return Fail("resource_identity_review_required");
            var rows=new List<GraphDirectoryIdentityRow>();
            foreach(var s in snapshot.Files)
            {
                var actual=await CaptureAsync(id,s.FileId,db,mount,ct);if(actual==null||actual.Native!=s.Source.Native||actual.Path!=s.NewPath||actual.StorageIdentity!=s.Source.StorageIdentity)return Fail("resource_identity_review_required");
                rows.Add(new GraphDirectoryIdentityRow(s.FileId,s.ResourceId,s.ResourceRevision+1,ObservationDigest(actual)));
                db.Add(new ResourceLocationHistory{ResourceId=s.ResourceId,OperationId=input.RequestId,PreviousPath=s.OldPath,CurrentPath=s.NewPath,Result="resource-rebound",RecordedAt=clock.GetUtcNow()});
            }
            if(!OldPathDefinitelyAbsent(mount,snapshot.OldDirectory))return Fail("resource_identity_review_required");
            var result=new GraphDirectoryIdentityResult(id,"directory_rebound",rows.ToArray());db.Add(new ResourceGraphReceipt{RequestId=input.RequestId,ActorId=auth.Value.Actor.Id,Fingerprint=IntakeDigest(new {binding,snapshot}),ResultJson=JsonSerializer.Serialize(new GraphReceiptEnvelope<GraphDirectoryIdentityResult>(binding,result)),RecordedAt=clock.GetUtcNow()});
            await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);DirectoryIdentityPlans.Remove(input.PreviewId);return Success(DirectoryIdentityPublicResult(result));
        }
        catch(OperationCanceledException)when(!http.RequestAborted.IsCancellationRequested){return Fail("resource_graph_outcome_unknown",503);}
        catch(DbUpdateConcurrencyException){return Fail("resource_graph_confirmation_changed");}
        catch(Exception ex)when(ex is InvalidOperationException or DbUpdateException or IOException or UnauthorizedAccessException or TimeoutException){return Fail("resource_graph_outcome_unknown",503);}
        finally{foreach(var h in handles)h.Dispose();}
    }
}