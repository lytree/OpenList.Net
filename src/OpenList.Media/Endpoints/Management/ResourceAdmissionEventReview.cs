using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;
using OpenList.Plugin.Hosting;

namespace OpenList.Media.Endpoints;

internal static partial class ResourceGraphManagementEndpoints
{
    private const string AdmissionReviewPrefix="OpenList:Plugins:Consumers:ResourceAdmissionReview:";
    private static readonly MemoryCache AdmissionReviews=new(new MemoryCacheOptions{SizeLimit=32});
    private static readonly object AdmissionReviewConsume=new();
    private static readonly MemoryCache AdmissionReviewCursors=new(new MemoryCacheOptions{SizeLimit=64});
    private sealed record AdmissionReviewCursor(long Library,long Owner,ContentPlaybackAuthProof Auth,long After);
    internal sealed record AdmissionReviewConfirm(Guid PreviewId,Guid RequestId,string EventId);
    private sealed record AdmissionReviewTarget(Guid Epoch,PluginDispatchBinding Binding,string LifecycleDigest);
    private sealed record AdmissionReviewPlan(long Library,long Queue,long Owner,ContentPlaybackAuthProof Auth,
        AdmissionReviewEvidence Evidence,AdmissionReviewTarget Target,DateTimeOffset ExpiresAt,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] ResourceProposalEvidence? ProposalEvidence=null);
    private sealed record AdmissionReviewReceipt(string Kind,Guid PreviewId,Guid RequestId,AdmissionReviewPlan Plan,DateTimeOffset RecordedAt);

    private static void MapResourceAdmissionReview(RouteGroupBuilder group)
    {
        group.MapGet("/libraries/{id:long}/event-reviews",AdmissionReviewListAsync);
        group.MapPost("/libraries/{id:long}/queue/{queueId:long}/event-review/history",AdmissionReviewHistoryAsync);
        group.MapPost("/libraries/{id:long}/queue/{queueId:long}/event-review/preview",AdmissionReviewPreview);
        group.MapPost("/libraries/{id:long}/queue/{queueId:long}/event-review/confirm",AdmissionReviewConfirmAsync);
        MapResourceProposalReview(group);
    }
    private static async Task<Resp<object>> AdmissionReviewListAsync(long id,string? cursor,HttpContext http,OpenListDbContext db,MountService mounts)
    {
        NoCache(http);var ct=http.RequestAborted;
        try
        {
            var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(auth is null)return Fail("review unavailable",403);
            object Closed()=>new{enabled=false,rows=Array.Empty<object>(),next=(string?)null,dispatchAllowed=false};
            if(!AdmissionReviewEnabled(http,auth.Value.Actor.Id)||http.RequestServices.GetService<PluginHost>() is not {} host)return Success(Closed());
            if(id<=0)return Fail("invalid cursor",400);
            long after=0;
            if(cursor is not null)
            {
                if(!Guid.TryParseExact(cursor,"N",out var token)||!AdmissionReviewCursors.TryGetValue<AdmissionReviewCursor>(token,out var page)||page is null||
                    page.Library!=id||page.Owner!=auth.Value.Actor.Id||page.Auth!=auth.Value.Proof)return Fail("invalid cursor",400);
                after=page.After;
            }
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(20));ct=deadline.Token;
            var owner=auth.Value.Actor.Id;var runtime=new PluginWorkflowRuntime(host,http.RequestServices.GetRequiredService<TimeProvider>());
            var target=AdmissionTarget(http,owner,host,runtime);if(target is null)return Success(Closed());
            const int size=5;
            var rows=await (from q in db.Set<ResourceIntakeQueueEntry>().AsNoTracking()
                join r in db.Set<ResourceGraphReceipt>().AsNoTracking() on q.LastRequestId equals r.RequestId
                where q.LibraryId==id&&q.Id>after&&q.Status=="admitted"&&r.ActorId==owner&&
                    (q.Origin=="manual_selection"||q.Origin=="scan_preview")
                orderby q.Id select q.Id).Take(size+1).ToListAsync(ct);
            var result=new List<object>();
            foreach(var row in rows.Take(size))
            {
                ct.ThrowIfCancellationRequested();
                await VerifyAdmittedResourceEventAsync(row,id,owner,db,mounts,http.RequestServices.GetRequiredService<IOperationMaintenanceGate>(),
                    http.RequestServices.GetRequiredService<RevokedTokenRegistry>(),runtime,()=>AdmissionTarget(http,owner,host,runtime)==target,ct,
                    async(evidence,token)=>
                    {
                        var recorded=await db.Set<ResourceGraphReceipt>().AsNoTracking().AnyAsync(x=>x.RequestId==AdmissionReviewKey(evidence.Event.EventId,owner),token);
                        var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
                        if(fresh?.Proof!=auth.Value.Proof||fresh?.Actor.Id!=owner||AdmissionTarget(http,owner,host,runtime)!=target)return false;
                        result.Add(new{queueId=row,eventId=evidence.Event.EventId,occurredAt=evidence.Event.OccurredAt,reviewable=!recorded});
                        return true;
                    });
            }
            if((await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db))?.Proof!=auth.Value.Proof||AdmissionTarget(http,owner,host,runtime)!=target)return Success(Closed());
            string? next=null;
            if(rows.Count>size)
            {
                var key=Guid.NewGuid();AdmissionReviewCursors.Set(key,new AdmissionReviewCursor(id,owner,auth.Value.Proof,rows[size-1]),
                    new MemoryCacheEntryOptions{Size=1,AbsoluteExpirationRelativeToNow=TimeSpan.FromMinutes(5)});next=key.ToString("N");
            }
            return Success(new{enabled=true,rows=result,next,dispatchAllowed=false});
        }
        catch(OperationCanceledException)when(http.RequestAborted.IsCancellationRequested){throw;}
        catch{return Fail("review unavailable",409);}
    }

    private static async Task<Resp<object>> AdmissionReviewHistoryAsync(long id,long queueId,AdmissionReviewConfirm request,HttpContext http,OpenListDbContext db)
    {
        NoCache(http);var ct=http.RequestAborted;
        try
        {
            var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(auth is null||!AdmissionReviewEnabled(http,auth.Value.Actor.Id))return Fail("review unavailable",403);
            if(request.PreviewId==Guid.Empty||request.RequestId==Guid.Empty||!AdmissionDigest(request.EventId))return Fail("invalid review",400);
            var owner=auth.Value.Actor.Id;var key=AdmissionReviewKey(request.EventId,owner);
            var prior=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(x=>x.RequestId==key,ct);
            // Read-only: an absent receipt must not consume a preview or execute a first confirmation.
            if(prior is null)return Fail("historical review not recorded",404);
            if(prior.ActorId!=owner||prior.ResultJson.Length>64*1024)return Fail("review conflict");
            var historic=JsonSerializer.Deserialize<AdmissionReviewReceipt>(prior.ResultJson);
            if(historic is null||historic.Kind!="resource-event-manual-review-v1"||historic.PreviewId!=request.PreviewId||
                historic.RequestId!=request.RequestId||historic.Plan.Library!=id||historic.Plan.Queue!=queueId||historic.Plan.Owner!=owner||
                historic.Plan.Auth!=auth.Value.Proof||historic.Plan.Evidence.Event.EventId!=request.EventId||prior.Fingerprint!=IntakeDigest(historic))
                return Fail("review conflict");
            return Success(AdmissionReviewView(historic.PreviewId,historic.Plan,"historical-review-only"));
        }
        catch(OperationCanceledException)when(http.RequestAborted.IsCancellationRequested){throw;}
        catch{return Fail("review unavailable",409);}
    }
    private static bool AdmissionReviewEnabled(HttpContext http,long owner)
    {
        var config=http.RequestServices.GetRequiredService<IConfiguration>();
        return OperatingSystem.IsWindows()&&Enabled(http)&&http.RequestServices.GetRequiredService<MediaGraphConsumerRuntime>().IsolatedEnabled&&
            config.GetValue<bool>(AdmissionReviewPrefix+"Enabled")&&config.GetValue<long?>(AdmissionReviewPrefix+"OwnerId")==owner;
    }
    private static AdmissionReviewTarget? AdmissionTarget(HttpContext http,long owner,PluginHost host,PluginWorkflowRuntime runtime)
    {
        var config=http.RequestServices.GetRequiredService<IConfiguration>();
        if(!AdmissionReviewEnabled(http,owner)||!Guid.TryParse(config[AdmissionReviewPrefix+"PolicyEpoch"],out var epoch)||epoch==Guid.Empty||
            string.IsNullOrWhiteSpace(config[AdmissionReviewPrefix+"ProviderId"]))return null;
        var target=runtime.CaptureEventBinding(config[AdmissionReviewPrefix+"ProviderId"]!,PluginSettingsStore.NormalizeInstanceId(config[AdmissionReviewPrefix+"InstanceId"]));
        var state=host.StateStore.Load();
        if(state.PendingInstall is not null||state.PendingRemovals.Contains(target.PluginId)||
            state.Plugins.TryGetValue(target.PluginId,out var entry)&&(!entry.Enabled||entry.PendingVersion is not null))return null;
        return new(epoch,target,IntakeDigest(new{state.SchemaVersion,Receipts=state.LifecycleReceipts.OrderBy(x=>x.Key,StringComparer.Ordinal)
            .Select(x=>new{x.Key,x.Value.Fingerprint,x.Value.ResultJson}).ToArray(),
            Plugin=entry is null?null:new{entry.Enabled,entry.DesiredVersion,entry.PendingVersion,entry.PreviousVersion}}));
    }
    private static Guid AdmissionReviewKey(string evt,long owner)
        =>new(Convert.FromHexString(IntakeDigest(new{kind="resource-event-manual-review-v1",evt,owner}))[..16]);
    private static object AdmissionReviewView(Guid previewId,AdmissionReviewPlan plan,string state)
        =>new {previewId,eventId=plan.Evidence.Event.EventId,resourceId=plan.Evidence.Event.ResourceId,
            workId=plan.Evidence.Event.WorkId,plan.Evidence.Acl.Library,plan.Evidence.Acl.Work,plan.Evidence.Acl.Unit,plan.Evidence.Acl.File,
            target=plan.Target.Binding,state,plan.ExpiresAt,correlationId=plan.Evidence.Event.CorrelationId,
            proposalCount=0,executionAllowed=false,dispatchAllowed=false};

    private static async Task<Resp<object>> AdmissionReviewPreview(long id,long queueId,HttpContext http,OpenListDbContext db,MountService mounts)
    {
        NoCache(http);
        var ct=http.RequestAborted;
        try
        {
            var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(auth is null||!AdmissionReviewEnabled(http,auth.Value.Actor.Id)||http.RequestServices.GetService<PluginHost>() is not {} host)
                return Fail("review unavailable",403);
            var owner=auth.Value.Actor.Id;
            var clock=http.RequestServices.GetRequiredService<TimeProvider>();var runtime=new PluginWorkflowRuntime(host,clock);
            var target=AdmissionTarget(http,owner,host,runtime);if(target is null)return Fail("review unavailable",403);
            Resp<object> response=Fail("review unavailable",409);
            await VerifyAdmittedResourceEventAsync(queueId,id,owner,db,mounts,http.RequestServices.GetRequiredService<IOperationMaintenanceGate>(),
                http.RequestServices.GetRequiredService<RevokedTokenRegistry>(),runtime,()=>AdmissionTarget(http,owner,host,runtime)==target,ct,
                async (evidence,token)=>
                {
                    if(await db.Set<ResourceGraphReceipt>().AsNoTracking().AnyAsync(x=>x.RequestId==AdmissionReviewKey(evidence.Event.EventId,owner),token))return false;
                    var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
                    if(fresh?.Proof!=auth.Value.Proof||fresh?.Actor.Id!=owner||AdmissionTarget(http,owner,host,runtime)!=target)return false;
                    var previewId=Guid.NewGuid();var plan=new AdmissionReviewPlan(id,queueId,owner,auth.Value.Proof,evidence,target,clock.GetUtcNow().AddMinutes(5),OptionalResourceProposalEvidence(http,owner,host,runtime,target));
                    AdmissionReviews.Set(previewId,plan,new MemoryCacheEntryOptions{Size=1,AbsoluteExpirationRelativeToNow=TimeSpan.FromMinutes(5)});
                    response=Success(AdmissionReviewView(previewId,plan,"preview-only"));return true;
                });
            return response;
        }
        catch(OperationCanceledException)when(http.RequestAborted.IsCancellationRequested){throw;}
        catch{return Fail("review unavailable",409);}
    }

    private static async Task<Resp<object>> AdmissionReviewConfirmAsync(long id,long queueId,AdmissionReviewConfirm request,HttpContext http,OpenListDbContext db,MountService mounts)
    {
        NoCache(http);
        var ct=http.RequestAborted;
        try
        {
            var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(auth is null||http.RequestServices.GetService<PluginHost>() is not {} host)
                return Fail("review unavailable",403);
            if(request.PreviewId==Guid.Empty||request.RequestId==Guid.Empty||!AdmissionDigest(request.EventId))return Fail("invalid review",400);
            var owner=auth.Value.Actor.Id;var key=AdmissionReviewKey(request.EventId,owner);
            var prior=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(x=>x.RequestId==key,ct);
            if(prior is not null)
            {
                // Even after invalidation this response only describes a historical observation, never permission.
                if(!AdmissionReviewEnabled(http,owner)||prior.ActorId!=owner||prior.ResultJson.Length>64*1024)return Fail("review conflict");
                var historic=JsonSerializer.Deserialize<AdmissionReviewReceipt>(prior.ResultJson);
                if(historic is null||historic.Kind!="resource-event-manual-review-v1"||historic.PreviewId!=request.PreviewId||
                    historic.RequestId!=request.RequestId||historic.Plan.Library!=id||historic.Plan.Queue!=queueId||historic.Plan.Owner!=owner||
                    historic.Plan.Auth!=auth.Value.Proof||historic.Plan.Evidence.Event.EventId!=request.EventId||prior.Fingerprint!=IntakeDigest(historic))
                    return Fail("review conflict");
                return Success(AdmissionReviewView(historic.PreviewId,historic.Plan,"historical-review-only"));
            }
            var clock=http.RequestServices.GetRequiredService<TimeProvider>();var runtime=new PluginWorkflowRuntime(host,clock);
            AdmissionReviewPlan? plan;
            lock(AdmissionReviewConsume)
            {
                if(!AdmissionReviews.TryGetValue<AdmissionReviewPlan>(request.PreviewId,out plan)||plan is null||
                    plan.Library!=id||plan.Queue!=queueId||plan.Owner!=owner||plan.Auth!=auth.Value.Proof||
                    plan.Evidence.Event.EventId!=request.EventId)
                    return Fail("review changed");
                // A matching authenticated confirm consumes the preview even when later checks deny it.
                AdmissionReviews.Remove(request.PreviewId);
            }
            if(plan.ExpiresAt<=clock.GetUtcNow()||AdmissionTarget(http,owner,host,runtime)!=plan.Target)return Fail("review changed");
            Resp<object> response=Fail("review changed");
            await VerifyAdmittedResourceEventAsync(queueId,id,owner,db,mounts,http.RequestServices.GetRequiredService<IOperationMaintenanceGate>(),
                http.RequestServices.GetRequiredService<RevokedTokenRegistry>(),runtime,()=>AdmissionTarget(http,owner,host,runtime)==plan.Target,ct,
                async(evidence,token)=>
                {
                    if(evidence!=plan.Evidence||plan.ExpiresAt<=clock.GetUtcNow()||plan.ProposalEvidence is not null&&OptionalResourceProposalEvidence(http,owner,host,runtime,plan.Target)!=plan.ProposalEvidence)return false;
                    var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
                    if(fresh?.Proof!=plan.Auth||fresh?.Actor.Id!=owner||AdmissionTarget(http,owner,host,runtime)!=plan.Target)return false;
                    // A single immutable receipt per real observed event + owner. No dispatch or side effects follow this record.
                    var record=new AdmissionReviewReceipt("resource-event-manual-review-v1",request.PreviewId,request.RequestId,plan,clock.GetUtcNow());
                    db.Add(new ResourceGraphReceipt{RequestId=key,ActorId=owner,Fingerprint=IntakeDigest(record),ResultJson=JsonSerializer.Serialize(record),RecordedAt=record.RecordedAt});
                    await db.SaveChangesAsync(token);
                    AdmissionReviews.Remove(request.PreviewId);
                    response=Success(AdmissionReviewView(request.PreviewId,plan,"recorded-review-only"));return true;
                });
            return response;
        }
        catch(OperationCanceledException)when(http.RequestAborted.IsCancellationRequested){throw;}
        catch{return Fail("review unavailable or changed",409);}
    }
}
