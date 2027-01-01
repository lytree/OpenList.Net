using System.Data;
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
    // Internal durable transfer-intent orchestration, not registered as an HTTP route.
    // A future authenticated handler must independently obtain current actor/session proof,
    // require explicit second confirmation, and repeat the exact native/VFS checks immediately
    // before I/O. A persisted intent is NEVER a retry permission, even when no native result exists.
    internal sealed record LandingTransferAttempt(string Kind,Guid AttemptId,Guid RequestId,Guid AuthorizationId,
        long ActorId,string SessionDigest,LandingEvidence Evidence,DateTimeOffset RecordedAt);
    internal sealed record LandingTransferBegin(LandingTransferAttempt Attempt,bool Fresh,string State);
    private static Guid LandingAttemptKey(long actor,Guid authorization)=>new(Convert.FromHexString(
        IntakeDigest(new{kind="plugin-landing-transfer-attempt-v1",actor,authorization}))[..16]);
    private static string LandingAttemptDigest(string kind,LandingTransferAttempt intent)=>IntakeDigest(new{kind,intent});
    private static PluginLandingQuarantine.Claim PathClaim(LandingTransferAttempt a)=>new(a.ActorId,a.Evidence.LibraryId,a.AuthorizationId,a.AttemptId,a.Evidence.TargetPath,a.Evidence.Sha256);

    internal static async Task<LandingTransferBegin?> BeginLandingTransferIntentAsync(long id,Guid authorizationId,Guid requestId,
        long actor,string sessionDigest,OpenListDbContext db,MountService mount,IOperationMaintenanceGate maintenance,PluginHost host,
        TimeProvider clock,CancellationToken ct,bool executeFixture=false,PluginLandingRuntime? fixtureRuntime=null,Action? fixtureRace=null)
    {
        if(executeFixture&&fixtureRuntime is not {IsolatedEnabled:true}||fixtureRace!=null&&!executeFixture)return null;
        if(!OperatingSystem.IsWindows()||id<=0||actor<=0||authorizationId==Guid.Empty||requestId==Guid.Empty||authorizationId==requestId||
            sessionDigest.Length!=64||!sessionDigest.All(Uri.IsHexDigit))return null;
        using var permit=maintenance.TryEnterBackgroundOperation();using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        using var library=roots==null?null:MediaLibraryLease.TryAcquire(db,id);if(library==null)return null;
        try
        {
            var row=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r=>r.RequestId==authorizationId,ct);
            var a=row==null?null:JsonSerializer.Deserialize<LandingAuthorization>(row.ResultJson);
            if(a==null||row!.ActorId!=actor||a.Kind!="plugin-landing-authorized-v1"||a.State!="authorized_not_transferred"||a.RequestId!=authorizationId||
                a.ActorId!=actor||a.SessionDigest!=sessionDigest||a.Evidence.LibraryId!=id)return null;
            var authorizedClaim=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r=>r.RequestId==ArtifactClaim(a.Evidence,actor),ct);
            if(authorizedClaim==null||authorizedClaim.ActorId!=actor||authorizedClaim.ResultJson!=row.ResultJson||
                authorizedClaim.Fingerprint!=LandingFingerprint(new{kind="plugin-landing-unique-claim",result=a}))return null;
            var planRow=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r=>r.RequestId==a.PreviewId,ct);
            var plan=planRow==null?null:JsonSerializer.Deserialize<LandingPlan>(planRow.ResultJson);
            if(plan==null||planRow!.ActorId!=actor||plan.ActorId!=actor||plan.Kind!="plugin-landing-preview-v1"||plan.PreviewId!=a.PreviewId||
                plan.SessionDigest!=sessionDigest||plan.Evidence!=a.Evidence)return null;
            if(planRow.Fingerprint!=LandingFingerprint(new{kind="plugin-landing-preview-v1",Id=actor,session=sessionDigest,RequestId=plan.PreviewId,plan.Evidence})||
                row.Fingerprint!=LandingFingerprint(new{kind="plugin-landing-confirm-v1",Id=actor,session=sessionDigest,input=new PluginLandingConfirmInput(authorizationId,a.PreviewId),plan.Evidence}))return null;
            var attemptId=LandingAttemptKey(actor,authorizationId);
            var existing=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r=>r.RequestId==attemptId,ct);
            if(existing!=null)
            {
                var old=JsonSerializer.Deserialize<LandingTransferAttempt>(existing.ResultJson);
                if(old==null||old.Kind!="plugin-landing-transfer-intent-v1"||old.AttemptId!=attemptId||old.AuthorizationId!=authorizationId||old.RequestId!=requestId||
                    old.ActorId!=actor||old.SessionDigest!=sessionDigest||old.Evidence!=a.Evidence||existing.ActorId!=actor||
                    existing.Fingerprint!=LandingAttemptDigest("attempt",old))return null;
                var req=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r=>r.RequestId==requestId,ct);
                var claim=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r=>r.RequestId==PluginLandingQuarantine.Key(old.Evidence.TargetPath),ct);
                var expectedClaim=PluginLandingQuarantine.Seal(PathClaim(old),old.RecordedAt);
                if(req==null||req.ActorId!=actor||req.ResultJson!=existing.ResultJson||req.Fingerprint!=LandingAttemptDigest("request",old)||
                    claim==null||claim.ActorId!=actor||claim.ResultJson!=expectedClaim.ResultJson||claim.Fingerprint!=expectedClaim.Fingerprint)return null;
                var outcome=await ReadLandingOutcomeAsync(db,old,ct);
                return new(old,false,outcome?.State??"attempt_recorded_review_required");
            }
            // Only the same live authorization/JWT epoch, currently unchanged source and target,
            // may create a new durable attempt. Expiry never reopens an existing claim.
            if(plan.Epoch!=PluginLandingEpoch||plan.ExpiresAt<=clock.GetUtcNow()||
                await PluginLandingQuarantine.BlocksPathAsync(db,mount,a.Evidence.TargetPath,ct))return null;
            await using var read=await CaptureLandingAsync(actor,id,a.Evidence.TaskId,a.Evidence.Artifact,a.Evidence.TargetDirectory,host,db,mount,ct);
            if(read==null||read.Evidence!=a.Evidence)return null;
            var intent=new LandingTransferAttempt("plugin-landing-transfer-intent-v1",attemptId,requestId,authorizationId,actor,sessionDigest,a.Evidence,clock.GetUtcNow());
            var json=JsonSerializer.Serialize(intent);if(json.Length>8192)return null;
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            if(plan.ExpiresAt<=clock.GetUtcNow()||await PluginLandingQuarantine.BlocksPathAsync(db,mount,a.Evidence.TargetPath,ct)||
                await db.Set<ResourceGraphReceipt>().AnyAsync(r=>r.RequestId==attemptId||r.RequestId==requestId,ct)||
                await db.Set<ResourceGraphReceipt>().CountAsync(ct)>9996||
                (await ReadLandingSourceAsync(actor,a.Evidence.TaskId,a.Evidence.Artifact,new PluginDownloadVault(host.Options),db,ct))?.Fingerprint!=a.Evidence.SourceFingerprint||
                await CaptureLandingTargetAsync(id,actor,a.Evidence.TargetDirectory,a.Evidence.TargetPath,db,mount,ct)!=a.Evidence.TargetFingerprint)return null;
            db.AddRange(new ResourceGraphReceipt{RequestId=requestId,ActorId=actor,Fingerprint=LandingAttemptDigest("request",intent),ResultJson=json,RecordedAt=intent.RecordedAt},
                new ResourceGraphReceipt{RequestId=attemptId,ActorId=actor,Fingerprint=LandingAttemptDigest("attempt",intent),ResultJson=json,RecordedAt=intent.RecordedAt},
                PluginLandingQuarantine.Seal(PathClaim(intent),intent.RecordedAt));
            await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);await tx.DisposeAsync();
            if(executeFixture)return await ExecuteFreshLandingFixtureAsync(intent,read,db,mount,host,clock,ct,fixtureRace);
            return new(intent,true,"attempt_recorded_not_executed");
        }
        catch(Exception ex)when(ex is PluginException or JsonException or IOException or UnauthorizedAccessException or InvalidOperationException or DbUpdateException or System.Data.Common.DbException){return null;}
    }
}