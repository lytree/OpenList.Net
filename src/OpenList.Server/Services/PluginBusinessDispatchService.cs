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

public sealed record PluginBusinessDispatchAvailability(bool Notification,bool Event);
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

    private async Task<Prepared?> PrepareAsync(string taskId,string kind,User actor,CancellationToken ct)
    {
        if(actor.Id<=0||string.IsNullOrWhiteSpace(taskId)||taskId.Length>128||Target(kind) is not {} target)return null;
        using var scope=scopes.CreateScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        if(!await db.Users.AsNoTracking().AnyAsync(x=>x.Id==actor.Id&&!x.Disabled,ct))return null;
        var row=await db.BackgroundTasks.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==taskId&&x.OwnerId==actor.Id
            &&x.Type==TaskType.PluginDownload&&x.State==TaskState.Succeeded&&x.RecoveryState==TaskRecoveryState.Reconciled,ct);
        if(row?.Payload is null||row.Checkpoint is null||row.EndTime is null)return null;
        using var checkpoint=JsonDocument.Parse(row.Checkpoint);
        if(!checkpoint.RootElement.TryGetProperty("stage",out var stage)||stage.GetString()!="CandidateVerified")return null;
        var binding=JsonSerializer.Deserialize<PluginDownloadBinding>(row.Payload,Json);
        if(binding is null||binding.OwnerId!=actor.Id)return null;
        var receipt=_vault.ReadCandidate(binding);
        if(receipt is null||receipt.TaskId!=taskId||receipt.Candidates.Count is <1 or >100||
           receipt.Candidates.Any(c=>!c.Verified||c.Artifact.Sha256 is not{Length:64}||!c.Artifact.Sha256.All(char.IsAsciiHexDigit)))return null;
        var digest=PluginDownloadVault.CandidateDigest(receipt);
        var completion=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new{kind="download-completed-v1",binding.OperationId,row.Id,row.OwnerId},Json)));
        var review=new PluginBusinessDispatchReview(taskId,completion,digest,receipt.Candidates.Count,row.EndTime.Value.ToUniversalTime(),target);
        var prior=_vault.ReadBusinessReview(binding,kind);
        if(prior is not null&&prior!=review)throw PluginErrors.Conflict("Previously reviewed delivery cannot be rebound.");
        return new(binding,review);
    }

    public async Task<Resp<PluginBusinessDispatchAvailability>> AvailabilityAsync(string taskId,User actor,CancellationToken ct)
    {
        async Task<bool> Available(string kind)
        {
            try{return await PrepareAsync(taskId,kind,actor,ct) is not null;}
            catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
            catch{return false;}
        }
        return Resp<PluginBusinessDispatchAvailability>.Ok(new(await Available("notification"),await Available("event")));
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
