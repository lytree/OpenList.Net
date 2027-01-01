using System.Runtime.CompilerServices;
using System.Text.Json;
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
using OpenList.Plugin.Event;
using OpenList.Plugin.Hosting;

namespace OpenList.Media.Endpoints;

internal static partial class ResourceGraphManagementEndpoints
{
    private const string ResourceProposalPrefix="OpenList:Plugins:Consumers:ResourceAdmissionProposal:";
    // A new host instance cannot consume evidence created by an older host. This
    // is deliberately test-only; process restart never revives historical review.
    private sealed record ProposalHostIdentity(Guid Id);
    private static readonly ConditionalWeakTable<PluginHost,ProposalHostIdentity> ProposalHostIds=new();
    private sealed record ResourceProposalEvidence(Guid HostIdentity,Guid PolicyEpoch,ResourceEventProposalBinding Binding);
    internal sealed record ResourceProposalPreviewInput(Guid ReviewPreviewId,Guid ReviewRequestId,string EventId);
    internal sealed record ResourceProposalConfirmInput(Guid PreviewId,Guid RequestId,string EventId);
    private sealed record ProposalPlan(long Library,long Queue,long Owner,ContentPlaybackAuthProof Auth,
        Guid ReviewPreviewId,Guid ReviewRequestId,string ReviewFingerprint,AdmissionReviewEvidence Evidence,
        AdmissionReviewTarget ReviewTarget,ResourceProposalEvidence Target,DateTimeOffset ExpiresAt);
    private sealed record ProposalIntent(string Kind,Guid PreviewId,Guid RequestId,ProposalPlan Plan,DateTimeOffset RecordedAt);
    private static readonly MemoryCache ProposalPreviews=new(new MemoryCacheOptions{SizeLimit=32});
    private static readonly object ProposalConsume=new();

    private static void MapResourceProposalReview(RouteGroupBuilder group)
    {
        group.MapPost("/libraries/{id:long}/queue/{queueId:long}/event-proposal/preview",ProposalPreview);
        group.MapPost("/libraries/{id:long}/queue/{queueId:long}/event-proposal/confirm",ProposalConfirm);
        group.MapPost("/libraries/{id:long}/queue/{queueId:long}/event-proposal/history",ProposalHistory);
    }
    private static bool ProposalGate(HttpContext http,long owner)
    {
        var cfg=http.RequestServices.GetRequiredService<IConfiguration>();
        return AdmissionReviewEnabled(http,owner)&&http.RequestServices.GetRequiredService<ResourceGraphRuntime>().ResourceProposalTestEnabled&&
            cfg.GetValue<bool>(ResourceProposalPrefix+"Enabled")&&cfg.GetValue<long?>(ResourceProposalPrefix+"OwnerId")==owner;
    }
    private static ResourceProposalEvidence? OptionalResourceProposalEvidence(HttpContext http,long owner,PluginHost host,PluginWorkflowRuntime runtime,AdmissionReviewTarget reviewTarget)
    {
        try
        {
            var cfg=http.RequestServices.GetRequiredService<IConfiguration>();
            if(!ProposalGate(http,owner)||!Guid.TryParse(cfg[ResourceProposalPrefix+"PolicyEpoch"],out var epoch)||epoch==Guid.Empty||
                cfg[ResourceProposalPrefix+"ProviderId"]!="offline"||cfg[ResourceProposalPrefix+"InstanceId"] is not ("default" or "qa-unknown" or "qa-retry" or "qa-wrong-subject" or "qa-hold"))return null;
            var strong=runtime.CaptureResourceEventProposalBinding("offline",cfg[ResourceProposalPrefix+"InstanceId"]!);
            // Only the actual explicitly installed offline fixture, not any registered provider.
            if(strong.Target!=reviewTarget.Binding||strong.Target.PluginId!="sample.offline-capabilities"||strong.Target.Version!="1.0.0"||
                host.Find(strong.Target.PluginId) is not {Source:"preinstalled",Status:PluginRuntimeStatus.Loaded})return null;
            return new(ProposalHostIds.GetValue(host,_=>new(Guid.NewGuid())).Id,epoch,strong);
        }
        catch{return null;}
    }
    private static Guid ProposalKey(string eventId,long owner)=>new(Convert.FromHexString(IntakeDigest(new{kind="resource-event-proposal-intent-v1",eventId,owner}))[..16]);
    private static object ProposalView(Guid previewId,ProposalPlan plan,string state,PluginOperationOutcome<EventHandlerResult>? outcome=null,bool includeActions=false)
        =>new{previewId,eventId=plan.Evidence.Event.EventId,correlationId=plan.Evidence.Event.CorrelationId,
            causationId=plan.Evidence.Event.CausationId,target=plan.Target.Binding.Target,state,plan.ExpiresAt,
            attempts=outcome?.Attempts??0,proposalCount=outcome?.Receipt?.Actions.Count??0,
            proposals=includeActions?outcome?.Receipt?.Actions.Select(a=>new{kind=a.Kind.ToString(),subjectId=a.SubjectId}).ToArray():null,
            isolatedFixtureOnly=true,executionAllowed=false,externalDispatchAllowed=false};

    private static async Task<(AdmissionReviewReceipt Review,string Fingerprint)?> ReadProposalReviewAsync(long id,long queueId,long owner,
        string eventId,Guid reviewPreview,Guid reviewRequest,ContentPlaybackAuthProof auth,OpenListDbContext db,CancellationToken ct)
    {
        var prior=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(x=>x.RequestId==AdmissionReviewKey(eventId,owner),ct);
        if(prior is null||prior.ActorId!=owner||prior.ResultJson.Length>64*1024)return null;
        var review=JsonSerializer.Deserialize<AdmissionReviewReceipt>(prior.ResultJson);
        if(review is null||review.Kind!="resource-event-manual-review-v1"||review.PreviewId!=reviewPreview||review.RequestId!=reviewRequest||
            review.Plan.Library!=id||review.Plan.Queue!=queueId||review.Plan.Owner!=owner||review.Plan.Auth!=auth||
            review.Plan.Evidence.Event.EventId!=eventId||review.Plan.ProposalEvidence is null||prior.Fingerprint!=IntakeDigest(review))return null;
        return (review,prior.Fingerprint);
    }
    private static async Task<Resp<object>> ProposalPreview(long id,long queueId,ResourceProposalPreviewInput input,HttpContext http,OpenListDbContext db,MountService mounts)
    {
        NoCache(http);var ct=http.RequestAborted;
        try
        {
            var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(auth is null||!ProposalGate(http,auth.Value.Actor.Id)||http.RequestServices.GetService<PluginHost>() is not {} host)return Fail("proposal unavailable",403);
            if(input.ReviewPreviewId==Guid.Empty||input.ReviewRequestId==Guid.Empty||!AdmissionDigest(input.EventId))return Fail("invalid proposal review",400);
            var owner=auth.Value.Actor.Id;var clock=http.RequestServices.GetRequiredService<TimeProvider>();var runtime=new PluginWorkflowRuntime(host,clock);
            var prior=await ReadProposalReviewAsync(id,queueId,owner,input.EventId,input.ReviewPreviewId,input.ReviewRequestId,auth.Value.Proof,db,ct);
            if(prior is null)return Fail("original strong review unavailable",409);
            var original=prior.Value.Review.Plan;var target=original.ProposalEvidence!;
            bool Current()=>AdmissionTarget(http,owner,host,runtime)==original.Target&&OptionalResourceProposalEvidence(http,owner,host,runtime,original.Target)==target;
            Resp<object> response=Fail("proposal review changed");
            if(!Current())return response;
            await VerifyAdmittedResourceEventAsync(queueId,id,owner,db,mounts,http.RequestServices.GetRequiredService<IOperationMaintenanceGate>(),
                http.RequestServices.GetRequiredService<RevokedTokenRegistry>(),runtime,Current,ct,async(evidence,token)=>
                {
                    if(evidence!=original.Evidence||await db.Set<ResourceGraphReceipt>().AsNoTracking().AnyAsync(x=>x.RequestId==ProposalKey(input.EventId,owner),token))return false;
                    var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
                    if(fresh?.Proof!=auth.Value.Proof||fresh?.Actor.Id!=owner||!Current())return false;
                    var plan=new ProposalPlan(id,queueId,owner,auth.Value.Proof,input.ReviewPreviewId,input.ReviewRequestId,prior.Value.Fingerprint,evidence,original.Target,target,clock.GetUtcNow().AddMinutes(5));
                    var previewId=Guid.NewGuid();ProposalPreviews.Set(previewId,plan,new MemoryCacheEntryOptions{Size=1,AbsoluteExpirationRelativeToNow=TimeSpan.FromMinutes(5)});
                    response=Success(ProposalView(previewId,plan,"proposal-preview-only"));return true;
                });
            return response;
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
        catch{return Fail("proposal unavailable or changed",409);}
    }

    private static async Task<ProposalIntent?> ReadProposalIntentAsync(long id,long queueId,long owner,ResourceProposalConfirmInput input,
        ContentPlaybackAuthProof auth,OpenListDbContext db,CancellationToken ct)
    {
        var row=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(x=>x.RequestId==ProposalKey(input.EventId,owner),ct);
        if(row is null)return null;
        if(row.ActorId!=owner||row.ResultJson.Length>64*1024)throw new InvalidOperationException("proposal intent conflict");
        var intent=JsonSerializer.Deserialize<ProposalIntent>(row.ResultJson);
        if(intent is null||intent.Kind!="resource-event-proposal-intent-v1"||intent.PreviewId!=input.PreviewId||intent.RequestId!=input.RequestId||
            intent.Plan.Library!=id||intent.Plan.Queue!=queueId||intent.Plan.Owner!=owner||intent.Plan.Auth!=auth||
            intent.Plan.Evidence.Event.EventId!=input.EventId||row.Fingerprint!=IntakeDigest(intent))throw new InvalidOperationException("proposal intent conflict");
        return intent;
    }
    private static Resp<object> ProposalHistorical(ProposalIntent intent,PluginWorkflowRuntime runtime)
    {
        // Intent without a matching SDK claim is unresolved, not permission to
        // perform a first call. No proposal bodies leave the historical endpoint.
        PluginOperationOutcome<EventHandlerResult>? outcome=null;
        try{outcome=runtime.ReadResourceEventProposalOnce(intent.Plan.Evidence.Event.EventId,intent.Plan.Target.Binding,IntakeDigest(intent));}
        catch{ /* missing/inconsistent journal remains unknown; never execute */ }
        return Success(ProposalView(intent.PreviewId,intent.Plan,outcome?.State==PluginOperationState.Completed?"historical-proposal-only":"proposal-unknown",outcome));
    }
    private static async Task<Resp<object>> ProposalHistory(long id,long queueId,ResourceProposalConfirmInput input,HttpContext http,OpenListDbContext db)
    {
        NoCache(http);var ct=http.RequestAborted;
        try
        {
            var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(auth is null||!ProposalGate(http,auth.Value.Actor.Id)||http.RequestServices.GetService<PluginHost>() is not {} host)return Fail("proposal unavailable",403);
            if(input.PreviewId==Guid.Empty||input.RequestId==Guid.Empty||!AdmissionDigest(input.EventId))return Fail("invalid proposal request",400);
            var intent=await ReadProposalIntentAsync(id,queueId,auth.Value.Actor.Id,input,auth.Value.Proof,db,ct);
            return intent is null?Fail("proposal history not recorded",404):ProposalHistorical(intent,new PluginWorkflowRuntime(host,http.RequestServices.GetRequiredService<TimeProvider>()));
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
        catch{return Fail("proposal history unavailable",409);}
    }
    private static async Task<Resp<object>> ProposalConfirm(long id,long queueId,ResourceProposalConfirmInput input,HttpContext http,OpenListDbContext db,MountService mounts)
    {
        NoCache(http);var ct=http.RequestAborted;
        try
        {
            var auth=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
            if(auth is null||http.RequestServices.GetService<PluginHost>() is not {} host)return Fail("proposal unavailable",403);
            if(input.PreviewId==Guid.Empty||input.RequestId==Guid.Empty||!AdmissionDigest(input.EventId))return Fail("invalid proposal request",400);
            var owner=auth.Value.Actor.Id;var clock=http.RequestServices.GetRequiredService<TimeProvider>();var runtime=new PluginWorkflowRuntime(host,clock);
            var gateEnabled=ProposalGate(http,owner);
            if(gateEnabled&&await ReadProposalIntentAsync(id,queueId,owner,input,auth.Value.Proof,db,ct) is {} historical)
                return ProposalGate(http,owner)?ProposalHistorical(historical,runtime):Fail("proposal unavailable",403);
            ProposalPlan? plan;
            lock(ProposalConsume)
            {
                if(!ProposalPreviews.TryGetValue<ProposalPlan>(input.PreviewId,out plan)||plan is null||plan.Library!=id||plan.Queue!=queueId||
                    plan.Owner!=owner||plan.Auth!=auth.Value.Proof||plan.Evidence.Event.EventId!=input.EventId)return gateEnabled?Fail("proposal review changed"):Fail("proposal unavailable",403);
                // Same authenticated principal consumes the matching ticket even if the gate has closed.
                ProposalPreviews.Remove(input.PreviewId);
            }
            bool Current()=>AdmissionTarget(http,owner,host,runtime)==plan.ReviewTarget&&OptionalResourceProposalEvidence(http,owner,host,runtime,plan.ReviewTarget)==plan.Target;
            if(!ProposalGate(http,owner))return Fail("proposal unavailable",403);
            if(plan.ExpiresAt<=clock.GetUtcNow()||!Current())return Fail("proposal review changed");
            Resp<object> response=Fail("proposal review changed");
            await VerifyAdmittedResourceEventAsync(queueId,id,owner,db,mounts,http.RequestServices.GetRequiredService<IOperationMaintenanceGate>(),
                http.RequestServices.GetRequiredService<RevokedTokenRegistry>(),runtime,Current,ct,async(evidence,token)=>
                {
                    if(evidence!=plan.Evidence||plan.ExpiresAt<=clock.GetUtcNow())return false;
                    async Task<bool> StillAuthorized(CancellationToken t)
                    {
                        var fresh=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db);
                        if(fresh?.Proof!=plan.Auth||fresh?.Actor.Id!=owner||!Current())return false;
                        var prior=await ReadProposalReviewAsync(id,queueId,owner,input.EventId,plan.ReviewPreviewId,plan.ReviewRequestId,plan.Auth,db,t);
                        return prior?.Fingerprint==plan.ReviewFingerprint&&prior?.Review.Plan.Evidence==plan.Evidence&&prior?.Review.Plan.ProposalEvidence==plan.Target;
                    }
                    if(!await StillAuthorized(token))return false;
                    var intent=new ProposalIntent("resource-event-proposal-intent-v1",input.PreviewId,input.RequestId,plan,clock.GetUtcNow());
                    // Persist an exact, immutable intent before any provider claim. If the
                    // process stops in either gap, history is unknown and cannot start again.
                    db.Add(new ResourceGraphReceipt{RequestId=ProposalKey(input.EventId,owner),ActorId=owner,
                        Fingerprint=IntakeDigest(intent),ResultJson=JsonSerializer.Serialize(intent),RecordedAt=intent.RecordedAt});
                    await db.SaveChangesAsync(token);
                    response=Success(ProposalView(input.PreviewId,plan,"proposal-unknown"));
                    async Task<bool> Authorized(CancellationToken t)
                    {
                        var current=await ReadProposalIntentAsync(id,queueId,owner,input,plan.Auth,db,t);
                        return current==intent&&await StillAuthorized(t);
                    }
                    var outcome=await runtime.DeliverResourceEventProposalOnceAsync(input.EventId,plan.Target.Binding,IntakeDigest(intent),Authorized,token);
                    response=Success(ProposalView(input.PreviewId,plan,outcome.State==PluginOperationState.Completed?"proposal-recorded-only":"proposal-unknown",outcome,
                        includeActions:outcome.State==PluginOperationState.Completed&&await Authorized(token)));
                    return true;
                });
            return response;
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
        catch{return Fail("proposal unavailable or changed; check original history only",409);}
    }
}
