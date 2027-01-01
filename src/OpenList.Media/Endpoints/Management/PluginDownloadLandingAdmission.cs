using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Hosting;

namespace OpenList.Media.Endpoints;

internal sealed record PluginLandingAdmissionPreviewInput(Guid RequestId,Guid AttemptId);

internal static partial class ResourceGraphManagementEndpoints
{
    // This dedicated final decision records a resource candidate, not a playable legacy media file.
    // The path claim is permanent. There is no physical write, implicit work association or ACL grant.
    private const string CandidateAdmissionState="isolated_resource_candidate";
    private const string CandidateAvailability="isolated_candidate";
    private const string CandidateStatus="isolated_pending";
    private sealed record FinalReviewLedger(LandingReviewResult Review,LandingReviewPreview Preview,string Digest);
    private sealed record FinalAdmissionProof(Guid AttemptId,long QueueId,long QueueRevision,string QueueDigest,string ReviewDigest,
        string ContextDigest,string ObservationDigest,string OutcomeDigest,string SourceFingerprint,string TargetFingerprint,
        string NativeScope,string NativeObject,long StorageId,string StorageIdentity,string PathDigest,long Size,string Sha256);
    private sealed record FinalAdmissionPlan(string Kind,Guid PreviewId,Guid Epoch,long ActorId,long LibraryId,string SessionDigest,
        FinalAdmissionProof Proof,DateTimeOffset ExpiresAt,long StartStamp);
    private sealed record FinalAdmissionResult(string Kind,Guid RequestId,Guid PreviewId,Guid AttemptId,long ActorId,long LibraryId,string SessionDigest,
        long QueueId,long QueueRevision,Guid ResourceId,long ResourceRevision,string State,string ProofDigest);
    private static bool CandidateAdmissionEnabled(HttpContext http)=>LandingEnabled(http)&&http.RequestServices.GetRequiredService<PluginLandingRuntime>().CandidateAdmissionEnabled;
    private static Guid AdmissionKey(Guid attempt)=>new(Convert.FromHexString(IntakeDigest(new{kind="plugin-landing-candidate-admission-claim-v1",attempt}))[..16]);
    private static bool AdmissionPlanCurrent(FinalAdmissionPlan p,TimeProvider clock)=>p.Epoch==PluginLandingEpoch&&p.ExpiresAt>clock.GetUtcNow()&&
        clock.GetTimestamp()>=p.StartStamp&&clock.GetElapsedTime(p.StartStamp)<TimeSpan.FromMinutes(5);
    private static string AdmissionPlanDigest(FinalAdmissionPlan p)=>IntakeDigest(new{kind="plugin-landing-candidate-admission-preview-v1",p});
    private static string AdmissionResultDigest(string kind,FinalAdmissionResult r)=>IntakeDigest(new{kind,result=r});
    private static string QueueDigest(ResourceIntakeQueueEntry q)=>IntakeDigest(new{q.Id,q.LibraryId,q.StorageId,q.StorageIdentity,q.PathDigest,q.VirtualPath,
        q.ObservationDigest,q.ContextDigest,q.Origin,q.DownloadId,q.Size,q.ObservationState,q.Status,q.Revision,ObservedAt=q.ObservedAt.UtcDateTime,q.LastRequestId});

    private static async Task<FinalReviewLedger?> ReadFinalReviewLedgerAsync(OpenListDbContext db,LandingTransferAttempt a,CancellationToken ct)
    {
        var claim=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(x=>x.RequestId==LandingReviewKey(a.AttemptId),ct);
        var r=claim==null?null:JsonSerializer.Deserialize<LandingReviewResult>(claim.ResultJson);
        if(r==null||claim!.ActorId!=a.ActorId||r.Kind!="plugin-landing-review-queued-v1"||r.State!="isolated_pending_review"||
            r.AttemptId!=a.AttemptId||r.ActorId!=a.ActorId||r.LibraryId!=a.Evidence.LibraryId||r.SessionDigest!=a.SessionDigest||r.Revision!=1||r.QueueId<=0||
            claim.Fingerprint!=LandingReviewDigest("claim",r))return null;
        var req=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(x=>x.RequestId==r.RequestId,ct);
        if(req==null||req.ActorId!=a.ActorId||req.ResultJson!=claim.ResultJson||req.Fingerprint!=LandingReviewDigest("request",r))return null;
        var pr=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(x=>x.RequestId==r.PreviewId,ct);
        var p=pr==null?null:JsonSerializer.Deserialize<LandingReviewPreview>(pr.ResultJson);
        if(p==null||pr!.ActorId!=a.ActorId||p.Kind!="plugin-landing-review-preview-v1"||p.PreviewId!=r.PreviewId||p.SessionDigest!=a.SessionDigest||
            p.Proof.AttemptId!=a.AttemptId||p.Proof.ActorId!=a.ActorId||p.Proof.LibraryId!=a.Evidence.LibraryId||p.Proof.TargetPath!=a.Evidence.TargetPath||
            p.Proof.Sha256!=a.Evidence.Sha256||p.Proof.Size!=a.Evidence.Size||p.Proof.ObservationDigest!=r.ObservationDigest||pr.Fingerprint!=LandingReviewPreviewDigest(p))return null;
        return new(r,p,IntakeDigest(new{claim=claim.Fingerprint,request=req.Fingerprint,preview=pr.Fingerprint}));
    }

    private static async Task<FinalAdmissionProof?> CaptureFinalAdmissionProofAsync(LandingReviewRead read,OpenListDbContext db,MountService mount,PluginHost host,CancellationToken ct)
    {
        var a=read.Attempt;var o=read.Observation;
        if(!await PluginLandingQuarantine.MatchesExclusiveAsync(db,mount,PathClaim(a),ct)||!await VerifyReviewCurrentAsync(read,db,mount,host,ct))return null;
        var ledger=await ReadFinalReviewLedgerAsync(db,a,ct);
        if(ledger==null||ledger.Preview.Proof!=read.Proof)return null;
        var q=await db.Set<ResourceIntakeQueueEntry>().AsNoTracking().SingleOrDefaultAsync(x=>x.Id==ledger.Review.QueueId,ct);
        if(q==null||q.LibraryId!=a.Evidence.LibraryId||q.Origin!=LandingReviewOrigin||q.Status!="pending"||q.Revision!=ledger.Review.Revision||
            q.LastRequestId!=ledger.Review.RequestId||q.DownloadId!=null||q.VirtualPath!=o.Path||q.Size!=o.Size||q.StorageId!=o.StorageId||q.StorageIdentity!=o.StorageIdentity||
            q.PathDigest!=IntakePathDigest(o.Path)||q.ContextDigest!=read.Proof.ContextDigest||q.ObservationDigest!=read.Proof.ObservationDigest||q.ObservationState!=o.State)return null;
        var native=GraphNativeIdentity(o.StorageIdentity,o.Native,a.Evidence.Sha256);
        if(await db.Set<ResourceNativeIdentity>().AsNoTracking().AnyAsync(x=>x.Driver==native.Driver&&x.NativeObjectDigest==native.ObjectDigest,ct))return null;
        // A path alias in an old, currently missing index is still an occupied scope. Bound the snapshot; never guess.
        var paths=await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().Select(x=>x.Path).Take(10001).ToArrayAsync(ct);
        var catalog=await db.Set<ResourceCatalogEntry>().AsNoTracking().Select(x=>x.CurrentPath).Take(10001).ToArrayAsync(ct);
        if(paths.Length>10000||catalog.Length>10000||MediaRootReservations.LocalOverlap(mount,o.Path,paths.Concat(catalog)))return null;
        return new(a.AttemptId,q.Id,q.Revision,QueueDigest(q),ledger.Digest,read.Proof.ContextDigest,read.Proof.ObservationDigest,read.Proof.OutcomeDigest,
            a.Evidence.SourceFingerprint,a.Evidence.TargetFingerprint,native.ScopeDigest,native.ObjectDigest,o.StorageId,o.StorageIdentity,IntakePathDigest(o.Path),o.Size,a.Evidence.Sha256);
    }

    private static async Task<bool> FinalAdmissionCurrentAsync(LandingReviewRead read,FinalAdmissionProof p,Guid resourceId,OpenListDbContext db,
        MountService mount,PluginHost host,CancellationToken ct)
    {
        var a=read.Attempt;var e=a.Evidence;
        if(!await PluginLandingQuarantine.MatchesExclusiveAsync(db,mount,PathClaim(a),ct)||
            await ReadReviewAttemptAsync(db,e.LibraryId,a.ActorId,a.AttemptId,a.SessionDigest,ct)!=a||
            await ReadLandingOutcomeAsync(db,a,ct)is not {} outcome||LandingOutcomeDigest(outcome)!=p.OutcomeDigest||
            (await ReadFinalReviewLedgerAsync(db,a,ct))?.Digest!=p.ReviewDigest||
            await CaptureLandingTargetAsync(e.LibraryId,a.ActorId,e.TargetDirectory,e.TargetPath,db,mount,ct,false,resourceId)!=p.TargetFingerprint||
            (await ReadLandingSourceAsync(a.ActorId,e.TaskId,e.Artifact,new PluginDownloadVault(host.Options),db,ct))?.Fingerprint!=p.SourceFingerprint||
            await CaptureIntakeContextAsync(e.LibraryId,null,db,mount,ct)!=read.Context)return false;
        var observed=await ObserveIntakeAsync(e.LibraryId,e.TargetPath,db,mount,read.Context,ct,PathClaim(a));
        if(observed is not {State:"catalog_path_review",CatalogRevision:1}||observed.CatalogPathId!=resourceId||
            (observed with {CatalogPathId=null,CatalogRevision=null,State="unindexed_review"})!=read.Observation)return false;
        // Both handles are held from the original full hash read until commit. Recheck the full
        // bytes plus NTFS identity after all DB rows have been saved inside the transaction.
        read.Source.Position=0;read.Target.Position=0;
        return NativeSourceVersionReader.Capture(read.Target.SafeFileHandle)==read.Proof.Native&&
            string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(read.Source,ct)),p.Sha256,StringComparison.OrdinalIgnoreCase)&&
            string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(read.Target,ct)),p.Sha256,StringComparison.OrdinalIgnoreCase)&&
            NativeSourceVersionReader.Capture(read.Target.SafeFileHandle)==read.Proof.Native&&
            await CaptureLandingTargetAsync(e.LibraryId,a.ActorId,e.TargetDirectory,e.TargetPath,db,mount,ct,false,resourceId)==p.TargetFingerprint&&
            await CaptureIntakeContextAsync(e.LibraryId,null,db,mount,ct)==read.Context&&
            (await ReadLandingSourceAsync(a.ActorId,e.TaskId,e.Artifact,new PluginDownloadVault(host.Options),db,ct))?.Fingerprint==p.SourceFingerprint&&
            await PluginLandingQuarantine.MatchesExclusiveAsync(db,mount,PathClaim(a),ct);
    }

    private static async Task<FinalAdmissionResult?> HistoricalFinalAdmissionAsync(OpenListDbContext db,LandingTransferAttempt a,CancellationToken ct)
    {
        var claim=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(x=>x.RequestId==AdmissionKey(a.AttemptId),ct);
        var r=claim==null?null:JsonSerializer.Deserialize<FinalAdmissionResult>(claim.ResultJson);
        if(r==null||claim!.ActorId!=a.ActorId||r.Kind!="plugin-landing-candidate-admitted-v1"||r.State!=CandidateAdmissionState||
            r.ActorId!=a.ActorId||r.LibraryId!=a.Evidence.LibraryId||r.SessionDigest!=a.SessionDigest||r.AttemptId!=a.AttemptId||r.ResourceId==Guid.Empty||r.ResourceRevision!=1||
            claim.Fingerprint!=AdmissionResultDigest("claim",r))return null;
        var req=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(x=>x.RequestId==r.RequestId,ct);
        var pr=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(x=>x.RequestId==r.PreviewId,ct);
        var p=pr==null?null:JsonSerializer.Deserialize<FinalAdmissionPlan>(pr.ResultJson);
        if(req==null||req.ActorId!=a.ActorId||req.ResultJson!=claim.ResultJson||req.Fingerprint!=AdmissionResultDigest("request",r)||
            p==null||pr!.ActorId!=a.ActorId||p.Kind!="plugin-landing-candidate-admission-preview-v1"||p.PreviewId!=r.PreviewId||p.ActorId!=a.ActorId||p.LibraryId!=r.LibraryId||
            p.SessionDigest!=a.SessionDigest||p.Proof.AttemptId!=a.AttemptId||p.Proof.QueueId!=r.QueueId||r.QueueRevision!=p.Proof.QueueRevision+1||
            pr.Fingerprint!=AdmissionPlanDigest(p)||r.ProofDigest!=IntakeDigest(p.Proof))return null;
        var ledger=await ReadFinalReviewLedgerAsync(db,a,ct);if(ledger==null||ledger.Digest!=p.Proof.ReviewDigest||await ReadLandingOutcomeAsync(db,a,ct)is not {} outcome||LandingOutcomeDigest(outcome)!=p.Proof.OutcomeDigest)return null;
        if(!await db.Set<ResourceIntakeQueueEntry>().AsNoTracking().AnyAsync(x=>x.Id==r.QueueId&&x.LibraryId==r.LibraryId&&x.Origin==LandingReviewOrigin&&
            x.Status=="admitted"&&x.Revision==r.QueueRevision&&x.LastRequestId==r.RequestId&&x.VirtualPath==a.Evidence.TargetPath&&x.ObservationDigest==p.Proof.ObservationDigest&&x.ContextDigest==p.Proof.ContextDigest&&x.StorageId==p.Proof.StorageId&&x.StorageIdentity==p.Proof.StorageIdentity&&x.PathDigest==p.Proof.PathDigest&&x.Size==p.Proof.Size&&x.DownloadId==null&&x.ObservationState=="unindexed_review",ct)||
            !await db.Set<ResourceCatalogEntry>().AsNoTracking().AnyAsync(x=>x.Id==r.ResourceId&&x.CurrentPath==a.Evidence.TargetPath&&x.Size==p.Proof.Size&&x.Revision==1&&x.Availability==CandidateAvailability&&x.StorageId==p.Proof.StorageId&&x.StorageIdentity==p.Proof.StorageIdentity&&x.ActivePathDigest==p.Proof.PathDigest,ct)||
            !await db.Set<ResourceNativeIdentity>().AsNoTracking().AnyAsync(x=>x.ResourceId==r.ResourceId&&x.Driver=="Local:NTFS"&&x.ScopeDigest==p.Proof.NativeScope&&x.NativeObjectDigest==p.Proof.NativeObject,ct)||
            !await db.Set<ResourceLocationHistory>().AsNoTracking().AnyAsync(x=>x.ResourceId==r.ResourceId&&x.OperationId==r.RequestId&&x.PreviousPath==null&&x.CurrentPath==a.Evidence.TargetPath&&x.Result=="plugin-candidate-admitted",ct)||
            !await db.Set<ResourceDiscoveryCandidate>().AsNoTracking().AnyAsync(x=>x.ResourceId==r.ResourceId&&x.LibraryId==r.LibraryId&&x.Status==CandidateStatus&&x.ScopeDigest==p.Proof.ContextDigest&&x.ObservedRevision==1&&x.Revision==1,ct)||
            await db.Set<MediaFileResourceLink>().AsNoTracking().AnyAsync(x=>x.ResourceId==r.ResourceId,ct))return null;
        return r;
    }

    private static object AdmissionView(FinalAdmissionResult result,bool replay)=>new{result.RequestId,result.PreviewId,result.AttemptId,result.LibraryId,result.ResourceId,
        result.State,replay,createdNow=!replay,currentVerified=!replay,workAssociated=false,playbackGrant=false,transfer=false};
    private static object AdmissionPreviewView(FinalAdmissionPlan p)=>new{p.PreviewId,p.ExpiresAt,p.LibraryId,p.Proof.AttemptId,p.Proof.Size,
        state="isolated_candidate_admission_review",workAssociated=false,playbackGrant=false,transfer=false};

    private static async Task<Resp<object>> PluginLandingAdmissionPreviewAsync(long id,PluginLandingAdmissionPreviewInput input,HttpContext http,
        OpenListDbContext db,MountService mount,IOperationMaintenanceGate maintenance,PluginHost host,TimeProvider clock)
    {
        NoCache(http);if(!CandidateAdmissionEnabled(http))return Fail("plugin_landing_admission_closed",403);
        if(id<=0||input.RequestId==Guid.Empty||input.AttemptId==Guid.Empty)return Fail("resource_graph_invalid",400);
        if(await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db) is not {} auth||auth.Actor.Id<=0)return Fail("resource_graph_unauthorized",403);
        var actor=auth.Actor.Id;var session=SessionDigest(auth.Proof);
        using var permit=maintenance.TryEnterBackgroundOperation();using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        using var library=roots==null?null:MediaLibraryLease.TryAcquire(db,id);if(library==null)return Fail("resource_graph_busy",503);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);deadline.CancelAfter(TimeSpan.FromSeconds(60));var ct=deadline.Token;
        try
        {
            if(await ReadReviewAttemptAsync(db,id,actor,input.AttemptId,session,ct)==null)return Fail("plugin_landing_admission_unavailable",404);
            if(await db.Set<ResourceGraphReceipt>().AnyAsync(x=>x.RequestId==AdmissionKey(input.AttemptId),ct))return Fail("plugin_landing_already_admitted",409);
            await using var read=await ReadVerifiedReviewAsync(id,actor,input.AttemptId,session,db,mount,host,ct);
            if(read==null)return Fail("plugin_landing_admission_evidence_changed",409);
            var proof=await CaptureFinalAdmissionProofAsync(read,db,mount,host,ct);if(proof==null)return Fail("plugin_landing_admission_evidence_changed",409);
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            if(!CandidateAdmissionEnabled(http)||(await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db))?.Proof!=auth.Proof||
                await CaptureFinalAdmissionProofAsync(read,db,mount,host,ct)!=proof||await db.Set<ResourceGraphReceipt>().AnyAsync(x=>x.RequestId==AdmissionKey(input.AttemptId),ct))return Fail("plugin_landing_admission_evidence_changed",409);
            var old=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(x=>x.RequestId==input.RequestId,ct);
            if(old!=null)
            {
                var p=JsonSerializer.Deserialize<FinalAdmissionPlan>(old.ResultJson);
                return p!=null&&old.ActorId==actor&&p.Kind=="plugin-landing-candidate-admission-preview-v1"&&p.PreviewId==input.RequestId&&p.ActorId==actor&&p.LibraryId==id&&
                    p.SessionDigest==session&&AdmissionPlanCurrent(p,clock)&&p.Proof==proof&&old.Fingerprint==AdmissionPlanDigest(p)?Success(AdmissionPreviewView(p)):Fail("resource_graph_request_conflict",409);
            }
            if(await db.Set<ResourceGraphReceipt>().CountAsync(ct)>9997)return Fail("resource_intake_limit",409);
            var plan=new FinalAdmissionPlan("plugin-landing-candidate-admission-preview-v1",input.RequestId,PluginLandingEpoch,actor,id,session,proof,clock.GetUtcNow().AddMinutes(5),clock.GetTimestamp());
            var json=JsonSerializer.Serialize(plan);if(json.Length>8192)return Fail("resource_intake_limit",409);
            db.Add(new ResourceGraphReceipt{RequestId=plan.PreviewId,ActorId=actor,Fingerprint=AdmissionPlanDigest(plan),ResultJson=json,RecordedAt=clock.GetUtcNow()});
            await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);return Success(AdmissionPreviewView(plan));
        }
        catch(OperationCanceledException)when(!http.RequestAborted.IsCancellationRequested){return Fail("plugin_landing_admission_evidence_changed",409);}
        catch(Exception ex)when(ex is PluginException or IOException or UnauthorizedAccessException or InvalidOperationException or JsonException or DbUpdateException or System.Data.Common.DbException){return Fail("plugin_landing_admission_evidence_changed",409);}
    }

    private static async Task<Resp<object>> PluginLandingAdmissionConfirmAsync(long id,PluginLandingConfirmInput input,HttpContext http,
        OpenListDbContext db,MountService mount,IOperationMaintenanceGate maintenance,PluginHost host,TimeProvider clock)
    {
        NoCache(http);if(!CandidateAdmissionEnabled(http))return Fail("plugin_landing_admission_closed",403);
        if(id<=0||input.RequestId==Guid.Empty||input.PreviewId==Guid.Empty||input.RequestId==input.PreviewId)return Fail("resource_graph_invalid",400);
        if(await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db) is not {} auth||auth.Actor.Id<=0)return Fail("resource_graph_unauthorized",403);
        var actor=auth.Actor.Id;var session=SessionDigest(auth.Proof);
        using var permit=maintenance.TryEnterBackgroundOperation();using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        using var library=roots==null?null:MediaLibraryLease.TryAcquire(db,id);if(library==null)return Fail("resource_graph_busy",503);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);deadline.CancelAfter(TimeSpan.FromSeconds(60));var ct=deadline.Token;
        try
        {
            var pr=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(x=>x.RequestId==input.PreviewId,ct);
            var plan=pr==null?null:JsonSerializer.Deserialize<FinalAdmissionPlan>(pr.ResultJson);
            if(plan==null||pr!.ActorId!=actor||plan.Kind!="plugin-landing-candidate-admission-preview-v1"||plan.PreviewId!=input.PreviewId||plan.ActorId!=actor||
                plan.LibraryId!=id||plan.SessionDigest!=session||pr.Fingerprint!=AdmissionPlanDigest(plan))return Fail("plugin_landing_admission_unavailable",404);
            var a=await ReadReviewAttemptAsync(db,id,actor,plan.Proof.AttemptId,session,ct);if(a==null)return Fail("plugin_landing_admission_unavailable",404);
            if(await db.Set<ResourceGraphReceipt>().AnyAsync(x=>x.RequestId==AdmissionKey(a.AttemptId),ct))
            {
                var historical=await HistoricalFinalAdmissionAsync(db,a,ct);
                if(historical==null||historical.RequestId!=input.RequestId||historical.PreviewId!=input.PreviewId||
                    !await ReviewStatusScopeAsync(db,actor,id,ct)||(await ReadLandingSourceAsync(actor,a.Evidence.TaskId,a.Evidence.Artifact,new PluginDownloadVault(host.Options),db,ct))?.Fingerprint!=plan.Proof.SourceFingerprint||await CaptureLandingTargetAsync(id,actor,a.Evidence.TargetDirectory,a.Evidence.TargetPath,db,mount,ct,false,historical.ResourceId)!=plan.Proof.TargetFingerprint||
                    !CandidateAdmissionEnabled(http)||(await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db))?.Proof!=auth.Proof)return Fail("resource_graph_request_conflict",409);
                return Success(AdmissionView(historical,true));
            }
            if(!AdmissionPlanCurrent(plan,clock))return Fail("plugin_landing_preview_expired",409);
            await using var read=await ReadVerifiedReviewAsync(id,actor,a.AttemptId,session,db,mount,host,ct);
            if(read==null||await CaptureFinalAdmissionProofAsync(read,db,mount,host,ct)!=plan.Proof)return Fail("plugin_landing_admission_evidence_changed",409);
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            if(!AdmissionPlanCurrent(plan,clock)||!CandidateAdmissionEnabled(http)||(await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db))?.Proof!=auth.Proof||
                await CaptureFinalAdmissionProofAsync(read,db,mount,host,ct)!=plan.Proof||await db.Set<ResourceGraphReceipt>().AnyAsync(x=>x.RequestId==input.RequestId||x.RequestId==AdmissionKey(a.AttemptId),ct)||
                await db.Set<ResourceGraphReceipt>().CountAsync(ct)>9998)return Fail("plugin_landing_admission_evidence_changed",409);
            var q=await db.Set<ResourceIntakeQueueEntry>().SingleAsync(x=>x.Id==plan.Proof.QueueId,ct);
            if(QueueDigest(q)!=plan.Proof.QueueDigest)return Fail("plugin_landing_admission_evidence_changed",409);
            var o=read.Observation;var now=clock.GetUtcNow();var resource=new ResourceCatalogEntry{Id=Guid.NewGuid(),StorageId=o.StorageId,StorageIdentity=o.StorageIdentity,
                CurrentPath=o.Path,ActivePathDigest=IntakePathDigest(o.Path),Size=o.Size,Availability=CandidateAvailability,Revision=1};
            db.AddRange(resource,new ResourceNativeIdentity{ResourceId=resource.Id,Driver="Local:NTFS",ScopeDigest=plan.Proof.NativeScope,NativeObjectDigest=plan.Proof.NativeObject},
                new ResourceLocationHistory{ResourceId=resource.Id,OperationId=input.RequestId,CurrentPath=o.Path,Result="plugin-candidate-admitted",RecordedAt=now},
                new ResourceDiscoveryCandidate{LibraryId=id,ResourceId=resource.Id,ScopeDigest=plan.Proof.ContextDigest,ObservedRevision=1,Status=CandidateStatus,Revision=1});
            q.Status="admitted";q.Revision++;q.LastRequestId=input.RequestId;
            var result=new FinalAdmissionResult("plugin-landing-candidate-admitted-v1",input.RequestId,input.PreviewId,a.AttemptId,actor,id,session,q.Id,q.Revision,resource.Id,1,
                CandidateAdmissionState,IntakeDigest(plan.Proof));
            var json=JsonSerializer.Serialize(result);db.AddRange(new ResourceGraphReceipt{RequestId=input.RequestId,ActorId=actor,Fingerprint=AdmissionResultDigest("request",result),ResultJson=json,RecordedAt=now},
                new ResourceGraphReceipt{RequestId=AdmissionKey(a.AttemptId),ActorId=actor,Fingerprint=AdmissionResultDigest("claim",result),ResultJson=json,RecordedAt=now});
            await db.SaveChangesAsync(ct);
            if(!await FinalAdmissionCurrentAsync(read,plan.Proof,resource.Id,db,mount,host,ct)||
                await HistoricalFinalAdmissionAsync(db,a,ct)!=result||!CandidateAdmissionEnabled(http)||(await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db))?.Proof!=auth.Proof||!AdmissionPlanCurrent(plan,clock))return Fail("plugin_landing_admission_evidence_changed",409);
            await tx.CommitAsync(ct);return Success(AdmissionView(result,false));
        }
        catch(OperationCanceledException)when(!http.RequestAborted.IsCancellationRequested){return Fail("plugin_landing_admission_review_required",409);}
        catch(Exception ex)when(ex is PluginException or IOException or UnauthorizedAccessException or InvalidOperationException or JsonException or DbUpdateException or System.Data.Common.DbException){return Fail("plugin_landing_admission_review_required",409);}
    }
}