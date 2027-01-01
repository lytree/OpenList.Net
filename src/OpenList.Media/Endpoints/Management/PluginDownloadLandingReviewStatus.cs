using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Hosting;

namespace OpenList.Media.Endpoints;

internal static partial class ResourceGraphManagementEndpoints
{
    // Admin-only task-centric historical status. No paths, digests, native identifiers, raw provider
    // results, queue IDs or mutation links are disclosed. A living JWT and currently explicit private
    // library grant are required in addition to the plugin landing capability and owner identity.
    private sealed record LandingReviewStatusRow(Guid AttemptId,long LibraryId,string LibraryName,string State,
        bool CurrentVerified,bool IsolatedPending,DateTimeOffset RecordedAt);
    private static async Task<bool> ReviewStatusScopeAsync(OpenListDbContext db,long actor,long libraryId,CancellationToken ct)=>
        !await db.Set<LibraryProfile>().AnyAsync(p=>p.LibraryId==libraryId&&p.Offline,ct)&&
        await db.Set<MediaGraphConsumerGrant>().AnyAsync(g=>g.UserId==actor&&g.LibraryId==libraryId&&g.Allowed&&g.Revision>0&&
            g.ItemId==0&&g.UnitId==Guid.Empty&&g.FileId==0,ct);
    private static async Task<bool> HistoricalPendingAsync(OpenListDbContext db,LandingTransferAttempt a,CancellationToken ct)
    {
        var claim=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r=>r.RequestId==LandingReviewKey(a.AttemptId),ct);
        var result=claim==null?null:JsonSerializer.Deserialize<LandingReviewResult>(claim.ResultJson);
        if(result==null||claim!.ActorId!=a.ActorId||result.Kind!="plugin-landing-review-queued-v1"||result.State!="isolated_pending_review"||
            result.ActorId!=a.ActorId||result.LibraryId!=a.Evidence.LibraryId||result.AttemptId!=a.AttemptId||result.SessionDigest!=a.SessionDigest||
            claim.Fingerprint!=LandingReviewDigest("claim",result))return false;
        var request=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r=>r.RequestId==result.RequestId,ct);
        if(request==null||request.ActorId!=a.ActorId||request.ResultJson!=claim.ResultJson||request.Fingerprint!=LandingReviewDigest("request",result))return false;
        return await db.Set<ResourceIntakeQueueEntry>().AnyAsync(q=>q.Id==result.QueueId&&q.LibraryId==a.Evidence.LibraryId&&q.Origin==LandingReviewOrigin&&
            q.VirtualPath==a.Evidence.TargetPath&&q.Status=="pending"&&q.Revision==result.Revision&&q.LastRequestId==result.RequestId&&q.ObservationDigest==result.ObservationDigest,ct);
    }
    private static async Task<Resp<object>> PluginLandingReviewStatusAsync(string taskId,HttpContext http,OpenListDbContext db,
        MountService mount,IOperationMaintenanceGate maintenance,PluginHost host)
    {
        NoCache(http);
        if(!LandingEnabled(http))return Success(new{enabled=false,readOnly=true,transferEnabled=false,reviewEnabled=false,candidateAdmissionEnabled=false,rows=Array.Empty<object>()});
        if(string.IsNullOrWhiteSpace(taskId)||taskId.Length>64||taskId.Any(char.IsControl))return Fail("resource_graph_invalid",400);
        if(await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db) is not {} auth||auth.Actor.Id<=0)return Fail("resource_graph_unauthorized",403);
        var actor=auth.Actor.Id;var session=SessionDigest(auth.Proof);
        using var permit=maintenance.TryEnterBackgroundOperation();using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        if(roots==null)return Fail("resource_graph_busy",503);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);deadline.CancelAfter(TimeSpan.FromSeconds(25));var ct=deadline.Token;
        try
        {
            // The current task must still belong to the current operator. Deleted task or a separate owner exposes no historical rows.
            if(!await db.BackgroundTasks.AsNoTracking().AnyAsync(t=>t.Id==taskId&&t.OwnerId==actor&&t.Type==OpenList.Core.Interfaces.TaskType.PluginDownload,ct))
                return Fail("plugin_landing_status_unavailable",404);
            var ledger=await db.Set<ResourceGraphReceipt>().AsNoTracking().Where(r=>r.ActorId==actor&&r.ResultJson.Contains("\"Kind\":\"plugin-landing-transfer-intent-v1\"")).Take(10001).ToArrayAsync(ct);
            if(ledger.Length>10000)return Fail("resource_intake_limit",409);
            var matching=new List<LandingTransferAttempt>();
            foreach(var row in ledger)
            {
                var a=JsonSerializer.Deserialize<LandingTransferAttempt>(row.ResultJson);
                if(a!=null&&a.ActorId==actor&&a.SessionDigest==session&&a.Evidence.TaskId==taskId&&a.AttemptId==row.RequestId&&row.Fingerprint==LandingAttemptDigest("attempt",a))matching.Add(a);
            }
            if(matching.Count>8)return Fail("resource_intake_limit",409);
            var statuses=new List<LandingReviewStatusRow>();
            foreach(var a in matching.OrderByDescending(x=>x.RecordedAt).ThenBy(x=>x.AttemptId))
            {
                var id=a.Evidence.LibraryId;
                if(!await ReviewStatusScopeAsync(db,actor,id,ct))continue;
                using var lease=MediaLibraryLease.TryAcquire(db,id);if(lease==null)return Fail("resource_graph_busy",503);
                var context=await CaptureIntakeContextAsync(id,null,db,mount,ct);if(context?.Target.Private!=true)continue;
                if(await ReadReviewAttemptAsync(db,id,actor,a.AttemptId,session,ct)!=a)continue;
                var outcome=await ReadLandingOutcomeAsync(db,a,ct);var pending=await HistoricalPendingAsync(db,a,ct);
                var state=outcome?.State??"attempt_recorded_review_required";bool verified=false;
                var admitted=await HistoricalFinalAdmissionAsync(db,a,ct);
                if(admitted!=null)
                {
                    // Historical result only; no current byte/access assertion is made here.
                    state=await CaptureLandingTargetAsync(id,actor,a.Evidence.TargetDirectory,a.Evidence.TargetPath,db,mount,ct,false,admitted.ResourceId)==a.Evidence.TargetFingerprint?
                        CandidateAdmissionState:"evidence_changed_review_required";pending=false;
                }
                else if(outcome is {State:"landed_verified_review_required"})
                {
                    await using var current=await ReadVerifiedReviewAsync(id,actor,a.AttemptId,session,db,mount,host,ct);
                    verified=current!=null&&await VerifyReviewCurrentAsync(current,db,mount,host,ct);
                    state=verified?(pending?"isolated_pending_review":"landed_verified_review_required"):"evidence_changed_review_required";
                }
                else if(await CaptureLandingTargetAsync(id,actor,a.Evidence.TargetDirectory,a.Evidence.TargetPath,db,mount,ct)!=a.Evidence.TargetFingerprint&&
                    await CaptureLandingTargetAsync(id,actor,a.Evidence.TargetDirectory,a.Evidence.TargetPath,db,mount,ct,expectAbsent:false)!=a.Evidence.TargetFingerprint)
                    state="evidence_changed_review_required";
                if(!await ReviewStatusScopeAsync(db,actor,id,ct)||(await CaptureIntakeContextAsync(id,null,db,mount,ct))?.Target.Private!=true)continue;
                statuses.Add(new(a.AttemptId,id,context.Target.Name,state,verified,pending,a.RecordedAt));
            }
            if(!LandingEnabled(http)||(await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db))?.Proof!=auth.Proof||
                !await db.BackgroundTasks.AsNoTracking().AnyAsync(t=>t.Id==taskId&&t.OwnerId==actor&&t.Type==OpenList.Core.Interfaces.TaskType.PluginDownload,ct))return Fail("resource_graph_unauthorized",403);
            foreach(var status in statuses)if(!await ReviewStatusScopeAsync(db,actor,status.LibraryId,ct)||(await CaptureIntakeContextAsync(status.LibraryId,null,db,mount,ct))?.Target.Private!=true)return Fail("plugin_landing_status_unavailable",409);
            return Success(new{enabled=true,readOnly=true,transferEnabled=false,reviewEnabled=false,candidateAdmissionEnabled=CandidateAdmissionEnabled(http),rows=statuses});
        }
        catch(OperationCanceledException)when(!http.RequestAborted.IsCancellationRequested){return Fail("resource_intake_limit",409);}
        catch(Exception ex)when(ex is PluginException or IOException or UnauthorizedAccessException or InvalidOperationException or JsonException or System.Data.Common.DbException){return Fail("plugin_landing_status_unavailable",409);}
    }
}