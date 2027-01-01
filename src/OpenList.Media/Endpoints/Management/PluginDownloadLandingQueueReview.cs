using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Hosting;

namespace OpenList.Media.Endpoints;

internal static partial class ResourceGraphManagementEndpoints
{
    // A second explicitly confirmed review advances only to an isolated pending candidate.
    // No general queue/decision/scan can read or consume this origin. No HTTP/worker binding yet.
    private const string LandingReviewOrigin="plugin_landing_review";
    internal sealed record LandingReviewProof(Guid AttemptId,long ActorId,long LibraryId,string OutcomeDigest,string TargetPath,long Size,string Sha256,
        NativeSourceVersion Native,string ContextDigest,string ObservationDigest);
    internal sealed record LandingReviewPreview(string Kind,Guid PreviewId,Guid Epoch,string SessionDigest,LandingReviewProof Proof,DateTimeOffset ExpiresAt);
    internal sealed record LandingReviewResult(string Kind,Guid RequestId,Guid PreviewId,Guid AttemptId,long ActorId,long LibraryId,string SessionDigest,
        long QueueId,long Revision,string State,string ObservationDigest);
    private sealed record LandingReviewRead(LandingTransferAttempt Attempt,LandingReviewProof Proof,IntakeContext Context,IntakeObservation Observation,
        FileStream Source,FileStream Target) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync(){await Target.DisposeAsync();await Source.DisposeAsync();}
    }
    private static Guid LandingReviewKey(Guid attempt)=>new(Convert.FromHexString(IntakeDigest(new{kind="plugin-landing-review-claim-v1",attempt}))[..16]);
    private static string LandingReviewDigest(string kind,LandingReviewResult result)=>IntakeDigest(new{kind,result});
    private static string LandingReviewPreviewDigest(LandingReviewPreview p)=>IntakeDigest(new{kind="plugin-landing-review-preview-v1",p});
    private static bool ValidReviewSession(string digest)=>digest.Length==64&&digest.All(Uri.IsHexDigit);

    private static async Task<LandingTransferAttempt?> ReadReviewAttemptAsync(OpenListDbContext db,long libraryId,long actor,Guid attemptId,string session,CancellationToken ct)
    {
        var row=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r=>r.RequestId==attemptId,ct);
        var a=row==null?null:JsonSerializer.Deserialize<LandingTransferAttempt>(row.ResultJson);
        if(a==null||row!.ActorId!=actor||a.ActorId!=actor||a.Evidence.LibraryId!=libraryId||a.AttemptId!=attemptId||a.AttemptId!=LandingAttemptKey(actor,a.AuthorizationId)||
            a.Kind!="plugin-landing-transfer-intent-v1"||a.SessionDigest!=session||row.Fingerprint!=LandingAttemptDigest("attempt",a))return null;
        var request=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r=>r.RequestId==a.RequestId,ct);
        if(request==null||request.ActorId!=actor||request.ResultJson!=row.ResultJson||request.Fingerprint!=LandingAttemptDigest("request",a)||
            !await PluginLandingQuarantine.MatchesAsync(db,PathClaim(a),ct))return null;
        var authorizationRow=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r=>r.RequestId==a.AuthorizationId,ct);
        var authorization=authorizationRow==null?null:JsonSerializer.Deserialize<LandingAuthorization>(authorizationRow.ResultJson);
        if(authorization==null||authorizationRow!.ActorId!=actor||authorization.Kind!="plugin-landing-authorized-v1"||authorization.State!="authorized_not_transferred"||
            authorization.ActorId!=actor||authorization.RequestId!=a.AuthorizationId||authorization.SessionDigest!=session||authorization.Evidence!=a.Evidence||
            authorizationRow.Fingerprint!=LandingFingerprint(new{kind="plugin-landing-confirm-v1",Id=actor,session,input=new PluginLandingConfirmInput(a.AuthorizationId,authorization.PreviewId),authorization.Evidence}))return null;
        var planRow=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r=>r.RequestId==authorization.PreviewId,ct);
        var plan=planRow==null?null:JsonSerializer.Deserialize<LandingPlan>(planRow.ResultJson);
        if(plan==null||planRow!.ActorId!=actor||plan.Kind!="plugin-landing-preview-v1"||plan.PreviewId!=authorization.PreviewId||plan.ActorId!=actor||
            plan.SessionDigest!=session||plan.Evidence!=a.Evidence||planRow.Fingerprint!=LandingFingerprint(new{kind="plugin-landing-preview-v1",Id=actor,session,RequestId=plan.PreviewId,plan.Evidence}))return null;
        var grant=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r=>r.RequestId==ArtifactClaim(a.Evidence,actor),ct);
        if(grant==null||grant.ActorId!=actor||grant.ResultJson!=authorizationRow.ResultJson||grant.Fingerprint!=LandingFingerprint(new{kind="plugin-landing-unique-claim",result=authorization}))return null;
        return a;
    }
    private static async Task<LandingReviewRead?> ReadVerifiedReviewAsync(long libraryId,long actor,Guid attemptId,string session,
        OpenListDbContext db,MountService mount,PluginHost host,CancellationToken ct)
    {
        var a=await ReadReviewAttemptAsync(db,libraryId,actor,attemptId,session,ct);if(a==null)return null;
        var outcome=await ReadLandingOutcomeAsync(db,a,ct);var e=a.Evidence;
        if(outcome is not {State:"landed_verified_review_required",Native:not null,ObservationDigest:not null,CreateAttempted:true,RenameAttempted:true,NativeAttemptResult:"LandedAndVerified"}||
            outcome.Native!=outcome.NativeAttemptVersion||!string.Equals(outcome.NativeAttemptSha,e.Sha256,StringComparison.OrdinalIgnoreCase)||
            await CaptureLandingTargetAsync(libraryId,actor,e.TargetDirectory,e.TargetPath,db,mount,ct,expectAbsent:false)!=e.TargetFingerprint)return null;
        var vault=new PluginDownloadVault(host.Options);var original=await ReadLandingSourceAsync(actor,e.TaskId,e.Artifact,vault,db,ct);
        if(original==null||original.Value.Fingerprint!=e.SourceFingerprint)return null;
        FileStream? source=null,target=null;try
        {
            source=await vault.OpenVerifiedArtifactAsync(original.Value.Binding,e.TaskId,original.Value.Artifact,ct);
            var context=await CaptureIntakeContextAsync(libraryId,null,db,mount,ct);
            var observation=context==null?null:await ObserveIntakeAsync(libraryId,e.TargetPath,db,mount,context,ct,PathClaim(a));
            if(observation is not {State:"unindexed_review"}||observation.Native!=outcome.Native||observation.Size!=e.Size||
                IntakePersistentObservation(observation)!=outcome.ObservationDigest||HoldIntakeObservation(mount,observation)is not {} held)return null;
            target=new FileStream(held,FileAccess.Read);
            if(!string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(target,ct)),e.Sha256,StringComparison.OrdinalIgnoreCase)||
                NativeSourceVersionReader.Capture(target.SafeFileHandle)!=observation.Native)return null;
            var proof=new LandingReviewProof(attemptId,actor,libraryId,LandingOutcomeDigest(outcome),e.TargetPath,e.Size,e.Sha256,
                observation.Native,IntakePersistentContext(context!),IntakePersistentObservation(observation));
            var read=new LandingReviewRead(a,proof,context!,observation,source,target);source=null;target=null;return read;
        }
        finally{if(target!=null)await target.DisposeAsync();if(source!=null)await source.DisposeAsync();}
    }
    private static async Task<bool> VerifyReviewCurrentAsync(LandingReviewRead read,OpenListDbContext db,MountService mount,PluginHost host,CancellationToken ct)
    {
        var a=read.Attempt;var e=a.Evidence;
        return NativeSourceVersionReader.Capture(read.Target.SafeFileHandle)==read.Proof.Native&&
            await CaptureLandingTargetAsync(e.LibraryId,a.ActorId,e.TargetDirectory,e.TargetPath,db,mount,ct,expectAbsent:false)==e.TargetFingerprint&&
            (await ReadLandingSourceAsync(a.ActorId,e.TaskId,e.Artifact,new PluginDownloadVault(host.Options),db,ct))?.Fingerprint==e.SourceFingerprint&&
            await ReadReviewAttemptAsync(db,e.LibraryId,a.ActorId,a.AttemptId,a.SessionDigest,ct)==a&&
            await ReadLandingOutcomeAsync(db,a,ct)is {} outcome&&LandingOutcomeDigest(outcome)==read.Proof.OutcomeDigest&&
            await CaptureIntakeContextAsync(e.LibraryId,null,db,mount,ct)==read.Context&&
            await ObserveIntakeAsync(e.LibraryId,e.TargetPath,db,mount,read.Context,ct,PathClaim(a))==read.Observation;
    }
    internal static async Task<LandingReviewPreview?> PreviewLandingQueueReviewAsync(long id,Guid attemptId,Guid previewId,long actor,string session,
        OpenListDbContext db,MountService mount,IOperationMaintenanceGate maintenance,PluginHost host,PluginLandingRuntime runtime,TimeProvider clock,CancellationToken ct)
    {
        if(!runtime.IsolatedEnabled||!OperatingSystem.IsWindows()||id<=0||actor<=0||attemptId==Guid.Empty||previewId==Guid.Empty||!ValidReviewSession(session))return null;
        using var permit=maintenance.TryEnterBackgroundOperation();using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        using var library=roots==null?null:MediaLibraryLease.TryAcquire(db,id);if(library==null)return null;
        try
        {
            await using var current=await ReadVerifiedReviewAsync(id,actor,attemptId,session,db,mount,host,ct);if(current==null)return null;
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            if(!await VerifyReviewCurrentAsync(current,db,mount,host,ct)||await db.Set<ResourceGraphReceipt>().AnyAsync(r=>r.RequestId==LandingReviewKey(attemptId),ct))return null;
            var prior=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r=>r.RequestId==previewId,ct);
            if(prior!=null)
            {
                var old=JsonSerializer.Deserialize<LandingReviewPreview>(prior.ResultJson);
                return old!=null&&prior.ActorId==actor&&old.Kind=="plugin-landing-review-preview-v1"&&old.PreviewId==previewId&&old.SessionDigest==session&&old.Epoch==PluginLandingEpoch&&
                    old.ExpiresAt>clock.GetUtcNow()&&old.Proof==current.Proof&&prior.Fingerprint==LandingReviewPreviewDigest(old)?old:null;
            }
            if(await db.Set<ResourceGraphReceipt>().CountAsync(ct)>9997)return null;
            var preview=new LandingReviewPreview("plugin-landing-review-preview-v1",previewId,PluginLandingEpoch,session,current.Proof,clock.GetUtcNow().AddMinutes(5));
            var json=JsonSerializer.Serialize(preview);if(json.Length>8192)return null;
            db.Add(new ResourceGraphReceipt{RequestId=previewId,ActorId=actor,Fingerprint=LandingReviewPreviewDigest(preview),ResultJson=json,RecordedAt=clock.GetUtcNow()});
            await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);return preview;
        }
        catch(Exception ex)when(ex is PluginException or IOException or UnauthorizedAccessException or InvalidOperationException or JsonException or DbUpdateException or System.Data.Common.DbException){return null;}
    }
    internal static async Task<LandingReviewResult?> ConfirmLandingQueueReviewAsync(long id,Guid previewId,Guid requestId,long actor,string session,
        OpenListDbContext db,MountService mount,IOperationMaintenanceGate maintenance,PluginHost host,PluginLandingRuntime runtime,TimeProvider clock,CancellationToken ct)
    {
        if(!runtime.IsolatedEnabled||!OperatingSystem.IsWindows()||id<=0||actor<=0||previewId==Guid.Empty||requestId==Guid.Empty||previewId==requestId||!ValidReviewSession(session))return null;
        using var permit=maintenance.TryEnterBackgroundOperation();using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        using var library=roots==null?null:MediaLibraryLease.TryAcquire(db,id);if(library==null)return null;
        try
        {
            var pr=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r=>r.RequestId==previewId,ct);
            var p=pr==null?null:JsonSerializer.Deserialize<LandingReviewPreview>(pr.ResultJson);
            if(p==null||pr!.ActorId!=actor||p.Kind!="plugin-landing-review-preview-v1"||p.PreviewId!=previewId||p.SessionDigest!=session||
                p.Proof.ActorId!=actor||p.Proof.LibraryId!=id||pr.Fingerprint!=LandingReviewPreviewDigest(p))return null;
            var claimKey=LandingReviewKey(p.Proof.AttemptId);
            var prior=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r=>r.RequestId==requestId,ct);
            if(prior!=null)
            {
                var old=JsonSerializer.Deserialize<LandingReviewResult>(prior.ResultJson);var claim=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r=>r.RequestId==claimKey,ct);
                if(old==null||old.Kind!="plugin-landing-review-queued-v1"||old.RequestId!=requestId||old.PreviewId!=previewId||old.AttemptId!=p.Proof.AttemptId||
                    old.ActorId!=actor||old.LibraryId!=id||old.SessionDigest!=session||old.ObservationDigest!=p.Proof.ObservationDigest||prior.ActorId!=actor||
                    prior.Fingerprint!=LandingReviewDigest("request",old)||claim==null||claim.ActorId!=actor||claim.ResultJson!=prior.ResultJson||claim.Fingerprint!=LandingReviewDigest("claim",old))return null;
                var queued=await db.Set<ResourceIntakeQueueEntry>().AsNoTracking().SingleOrDefaultAsync(x=>x.Id==old.QueueId,ct);
                return queued!=null&&queued.LibraryId==id&&queued.Origin==LandingReviewOrigin&&queued.VirtualPath==p.Proof.TargetPath&&queued.ObservationDigest==old.ObservationDigest&&
                    queued.LastRequestId==requestId&&queued.Status=="pending"&&queued.Revision==old.Revision?old:null;
            }
            if(p.Epoch!=PluginLandingEpoch||p.ExpiresAt<=clock.GetUtcNow())return null;
            await using var current=await ReadVerifiedReviewAsync(id,actor,p.Proof.AttemptId,session,db,mount,host,ct);
            if(current==null||current.Proof!=p.Proof)return null;
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            if(p.ExpiresAt<=clock.GetUtcNow()||!await VerifyReviewCurrentAsync(current,db,mount,host,ct)||
                await db.Set<ResourceGraphReceipt>().AnyAsync(r=>r.RequestId==requestId||r.RequestId==claimKey,ct)||await db.Set<ResourceGraphReceipt>().CountAsync(ct)>9998)return null;
            var paths=await db.Set<ResourceIntakeQueueEntry>().AsNoTracking().Select(x=>x.VirtualPath).Take(10001).ToArrayAsync(ct);
            if(paths.Length>=10000||paths.Any(x=>string.Equals(x,p.Proof.TargetPath,StringComparison.OrdinalIgnoreCase))||MediaRootReservations.LocalOverlap(mount,p.Proof.TargetPath,paths))return null;
            var o=current.Observation;
            var queuedRow=new ResourceIntakeQueueEntry{LibraryId=id,StorageId=o.StorageId,StorageIdentity=o.StorageIdentity,PathDigest=IntakePathDigest(o.Path),
                VirtualPath=o.Path,ObservationDigest=p.Proof.ObservationDigest,ContextDigest=p.Proof.ContextDigest,Origin=LandingReviewOrigin,Size=o.Size,
                ObservationState=o.State,Status="pending",Revision=1,ObservedAt=clock.GetUtcNow(),LastRequestId=requestId};
            db.Add(queuedRow);await db.SaveChangesAsync(ct);
            var result=new LandingReviewResult("plugin-landing-review-queued-v1",requestId,previewId,p.Proof.AttemptId,actor,id,session,queuedRow.Id,queuedRow.Revision,"isolated_pending_review",p.Proof.ObservationDigest);
            var json=JsonSerializer.Serialize(result);db.AddRange(new ResourceGraphReceipt{RequestId=requestId,ActorId=actor,Fingerprint=LandingReviewDigest("request",result),ResultJson=json,RecordedAt=clock.GetUtcNow()},
                new ResourceGraphReceipt{RequestId=claimKey,ActorId=actor,Fingerprint=LandingReviewDigest("claim",result),ResultJson=json,RecordedAt=clock.GetUtcNow()});
            await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);return result;
        }
        catch(Exception ex)when(ex is PluginException or IOException or UnauthorizedAccessException or InvalidOperationException or JsonException or DbUpdateException or System.Data.Common.DbException){return null;}
    }
}