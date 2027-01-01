using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Event;
using OpenList.Plugin.Hosting;
using OpenList.Plugin.Notification;

namespace OpenList.Server.Services;

public sealed record PluginBusinessDispatchAvailability(bool Notification,bool Event,bool ReviewEventRecorded=false);
public sealed record PluginBusinessDispatchRequest(PluginBusinessDispatchReview Review);
public sealed record PluginBusinessDispatchResult(string State,int Attempts,DateTimeOffset? NextAttemptAt,int ProposalCount);

/// <summary>
/// Explicit owner review of a completed, verified plugin-download event. A preview never calls
/// a subscriber. Only a confirmed immutable business review may dispatch a bounded summary to
/// a configured provider. Event proposals are retained as receipts and never executed.
/// </summary>
public sealed class PluginBusinessDispatchService(PluginHost host,IServiceScopeFactory scopes,IConfiguration config)
{
    private readonly PluginDownloadVault _vault=new(host.Options);
    private readonly PluginWorkflowRuntime _runtime=new(host);
    private static readonly JsonSerializerOptions Json=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
    private sealed record Prepared(PluginDownloadBinding Binding,PluginBusinessDispatchReview Review);
    private sealed record CompletedSource(PluginDownloadBinding Binding,string TaskId,string CompletionId,string CandidateDigest,int Count,DateTimeOffset OccurredAt)
    {
        public PluginEvent Event()=>new(CompletionId,PluginEventType.DownloadCompleted,1,OccurredAt,null,null,1,CompletionId,null);
        public PluginBusinessDispatchReview Review(PluginDispatchBinding target)=>new(TaskId,CompletionId,CandidateDigest,Count,OccurredAt,target);
    }
    private bool CaptureEnabled=>config.GetValue<bool>("OpenList:Plugins:Consumers:EventCapture:Enabled");

    private PluginDispatchBinding? Target(string kind)
    {
        var name=kind switch{"notification"=>"Notification","event"=>"Event",_=>null};
        if(name is null)return null;
        var prefix="OpenList:Plugins:Consumers:"+name+":";
        var provider=config[prefix+"ProviderId"];
        if(!config.GetValue<bool>(prefix+"Enabled")||string.IsNullOrWhiteSpace(provider))return null;
        var instance=PluginSettingsStore.NormalizeInstanceId(config[prefix+"InstanceId"]);
        return kind=="notification"?_runtime.CaptureNotificationBinding(provider,instance):_runtime.CaptureEventBinding(provider,instance);
    }

    private async Task<CompletedSource?> FindCompletedAsync(string taskId,long ownerId,CancellationToken ct)
    {
        if(ownerId<=0||string.IsNullOrWhiteSpace(taskId)||taskId.Length>128)return null;
        using var scope=scopes.CreateScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        if(!await db.Users.AsNoTracking().AnyAsync(x=>x.Id==ownerId&&!x.Disabled,ct))return null;
        var row=await db.BackgroundTasks.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==taskId&&x.OwnerId==ownerId
            &&x.Type==TaskType.PluginDownload&&x.State==TaskState.Succeeded&&x.RecoveryState==TaskRecoveryState.Reconciled,ct);
        if(row?.Payload is null||row.Checkpoint is null||row.EndTime is null)return null;
        using var checkpoint=JsonDocument.Parse(row.Checkpoint);
        if(!checkpoint.RootElement.TryGetProperty("stage",out var stage)||stage.GetString()!="CandidateVerified")return null;
        var binding=JsonSerializer.Deserialize<PluginDownloadBinding>(row.Payload,Json);
        if(binding is null||binding.OwnerId!=ownerId)return null;
        var receipt=_vault.ReadCandidate(binding);
        if(receipt is null||receipt.TaskId!=taskId||receipt.Candidates.Count is <1 or >100||
           receipt.Candidates.Any(c=>!c.Verified||c.Artifact.Sha256 is not{Length:64}||!c.Artifact.Sha256.All(char.IsAsciiHexDigit)))return null;
        var digest=PluginDownloadVault.CandidateDigest(receipt);
        var completion=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new{kind="download-completed-v1",binding.OperationId,row.Id,row.OwnerId},Json)));
        return new(binding,taskId,completion,digest,receipt.Candidates.Count,row.EndTime.Value.ToUniversalTime());
    }

    private async Task<Prepared?> PrepareAsync(string taskId,string kind,User actor,CancellationToken ct)
    {
        if(Target(kind) is not {} target)return null;
        var source=await FindCompletedAsync(taskId,actor.Id,ct);
        if(source is null)return null;
        var review=source.Review(target);
        var prior=_vault.ReadBusinessReview(source.Binding,kind);
        if(prior is not null&&prior!=review)throw PluginErrors.Conflict("Previously reviewed delivery cannot be rebound.");
        return new(source.Binding,review);
    }

    // Review-event capture is bounded and idempotent through the existing journal. It only
    // observes completed application-owned tasks, never invokes a subscriber or writes a resource.
    // Each pass uses a bounded offset; restarting or new/deleted rows may repeat observations,
    // but the page cycle returns to the start and the stable event ID prevents duplicates.
    public async Task<int> CapturePageAsync(int offset,CancellationToken ct)
    {
        if(!CaptureEnabled)return 0;
        offset=Math.Max(0,offset);
        const int size=100;
        using var scope=scopes.CreateScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var rows=await db.BackgroundTasks.AsNoTracking().Where(x=>x.Type==TaskType.PluginDownload&&x.State==TaskState.Succeeded&&
            x.RecoveryState==TaskRecoveryState.Reconciled&&x.OwnerId>0).OrderBy(x=>x.Id).Skip(offset).Take(size)
            .Select(x=>new{x.Id,x.OwnerId}).ToListAsync(ct);
        foreach(var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if(!CaptureEnabled)return 0;
            try{var source=await FindCompletedAsync(row.Id,row.OwnerId,ct);if(source is not null)_runtime.RecordEvent(source.Event());}
            catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
            catch(Exception ex)when(ex is PluginException or IOException or JsonException or InvalidOperationException or UnauthorizedAccessException)
            {
                // Invalid/unavailable immutable evidence remains visible in its owning task;
                // this event observer must not fail the successful download or repair it.
            }
        }
        return rows.Count==size?checked(offset+size):0;
    }
    public async Task<Resp<PluginBusinessDispatchAvailability>> AvailabilityAsync(string taskId,User actor,CancellationToken ct)
    {
        async Task<bool> Available(string kind)
        {
            try{return await PrepareAsync(taskId,kind,actor,ct) is not null;}
            catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
            catch{return false;}
        }
        var recorded=false;
        if(CaptureEnabled)
        {
            try{var source=await FindCompletedAsync(taskId,actor.Id,ct);recorded=source is not null&&_runtime.FindEvent(source.CompletionId) is not null;}
            catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
            catch{/* fail closed */}
        }
        return Resp<PluginBusinessDispatchAvailability>.Ok(new(await Available("notification"),await Available("event"),recorded));
    }
    public async Task<Resp<PluginBusinessDispatchReview>> PreviewAsync(string taskId,string kind,User actor,CancellationToken ct)
    {
        try
        {
            var prepared=await PrepareAsync(taskId,kind,actor,ct);
            return prepared is null?Resp<PluginBusinessDispatchReview>.Fail("review unavailable",404):
                Resp<PluginBusinessDispatchReview>.Ok(prepared.Review);
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
        catch(PluginException){return Resp<PluginBusinessDispatchReview>.Fail("review unavailable or changed",409);}
        catch{return Resp<PluginBusinessDispatchReview>.Fail("review unavailable",503);}
    }

    public async Task<Resp<PluginBusinessDispatchResult>> ConfirmAsync(PluginBusinessDispatchReview review,User actor,CancellationToken ct)
    {
        try
        {
            if(review?.Target is null)return Resp<PluginBusinessDispatchResult>.Fail("invalid review",400);
            var kind=review.Target.Kind;
            var prepared=await PrepareAsync(review.TaskId,kind,actor,ct);
            if(prepared is null)return Resp<PluginBusinessDispatchResult>.Fail("review unavailable",404);
            if(prepared.Review!=review)return Resp<PluginBusinessDispatchResult>.Fail("review changed",409);
            _vault.RecordBusinessReview(prepared.Binding,review);
            // Recheck the persisted task, current owner and configured subscriber before the call.
            var current=await PrepareAsync(review.TaskId,kind,actor,ct);
            if(current?.Review!=review)return Resp<PluginBusinessDispatchResult>.Fail("review changed",409);
            // Task identity is an opaque digest. No actual source URLs, relative paths, account IDs,
            // media subjects, storage paths or credentials enter the plugin event/notification envelope.
            var evt=new PluginEvent(review.CompletionId,PluginEventType.DownloadCompleted,1,review.OccurredAt,
                null,null,1,review.CompletionId,null);
            _runtime.RecordEvent(evt);
            if(kind=="notification")
            {
                var outcome=await _runtime.DeliverNotificationAsync(review.Target.ProviderId,review.Target.InstanceId,
                    new NotificationRequest(review.CompletionId,NotificationTopic.DownloadCompleted,review.Count),ct,review.Target);
                return Resp<PluginBusinessDispatchResult>.Ok(new(outcome.State.ToString(),outcome.Attempts,outcome.NextAttemptAt,0));
            }
            var handled=await _runtime.DeliverEventAsync(review.Target.ProviderId,review.Target.InstanceId,evt.EventId,ct,review.Target);
            return Resp<PluginBusinessDispatchResult>.Ok(new(handled.State.ToString(),handled.Attempts,handled.NextAttemptAt,handled.Receipt?.Actions.Count??0));
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
        catch(PluginException){return Resp<PluginBusinessDispatchResult>.Fail("review changed or delivery unavailable; do not rebind",409);}
        catch{return Resp<PluginBusinessDispatchResult>.Fail("delivery requires review of original attempt",503);}
    }
}
