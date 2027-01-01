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
public sealed class PluginBusinessDispatchService(PluginHost host,IServiceScopeFactory scopes,IConfiguration config,TimeProvider clock,IOperationMaintenanceGate maintenance)
{
    private readonly PluginDownloadVault _vault=new(host.Options);
    private readonly PluginWorkflowRuntime _runtime=new(host,clock);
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
        var prior=_vault.ReadBusinessReview(source.Binding,kind);
        var policy=prior is null?await OptionalRetryAuthorityAsync(actor.Id,target,ct):null;
        var review=source.Review(target) with {RetryPolicyEpoch=prior?.RetryPolicyEpoch??policy?.Epoch};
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
    private sealed record RetryAuthority(string Epoch,string OwnerStamp,string LifecycleDigest);
    private async Task<RetryAuthority?> RetryAuthorityAsync(long owner,PluginDispatchBinding target,CancellationToken ct)
    {
        const string prefix="OpenList:Plugins:Consumers:Retry:";
        var kind=target.Kind=="notification"?"Notification":target.Kind=="event"?"Event":"";
        if(kind.Length==0||!config.GetValue<bool>(prefix+"Enabled")||!config.GetValue<bool>(prefix+kind)||
            config.GetValue<long?>(prefix+"OwnerId")!=owner||
            !Guid.TryParse(config[prefix+"PolicyEpoch"],out var epoch)||epoch==Guid.Empty||Target(target.Kind)!=target)return null;
        using var scope=scopes.CreateScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var identity=await db.Users.AsNoTracking().Where(x=>x.Id==owner&&!x.Disabled).Select(x=>new{x.Id,x.CreatedAt,x.UpdatedAt,x.Username,x.PasswordHash,x.TwoFactorEnabled}).SingleOrDefaultAsync(ct);
        if(identity is null)return null;
        var state=host.StateStore.Load();
        if(state.PendingInstall is not null||state.PendingRemovals.Contains(target.PluginId)||
            state.Plugins.TryGetValue(target.PluginId,out var entry)&&(!entry.Enabled||entry.PendingVersion is not null))return null;
        // Lifecycle receipt set is durable across ordinary process restart. Changes anywhere are deliberately conservative:
        // do not revive a grant after disable/enable or another installation, even if a binding looks identical again.
        var lifecycle=Digest(new {state.SchemaVersion,Receipts=state.LifecycleReceipts.OrderBy(x=>x.Key,StringComparer.Ordinal)
            .Select(x=>new{x.Key,x.Value.Fingerprint,x.Value.ResultJson}).ToArray(),
            Plugin=entry is null?null:new{entry.Enabled,entry.DesiredVersion,entry.PendingVersion,entry.PreviousVersion}});
        return new(epoch.ToString("N"),Digest(identity),lifecycle);
    }
    private async Task<RetryAuthority?> OptionalRetryAuthorityAsync(long owner,PluginDispatchBinding target,CancellationToken ct)
    {
        try{return await RetryAuthorityAsync(owner,target,ct);}
        catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
        catch{return null;} // Optional automation cannot obstruct an explicitly reviewed first call.
    }
    private static string Digest<T>(T value)=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value,Json)));

    private async Task GrantIfFirstAsync(Prepared prepared,RetryAuthority? approved,DateTimeOffset approvedAt,PluginBusinessDispatchResult result,CancellationToken ct)
    {
        if(approved is null||prepared.Review.RetryPolicyEpoch!=approved.Epoch||result.State!=nameof(PluginOperationState.RetryLater)||result.Attempts!=1||result.NextAttemptAt is null)return;
        var now=clock.GetUtcNow();var expires=approvedAt.AddMinutes(15);
        if(now<approvedAt||now>=expires||result.NextAttemptAt>expires||await OptionalRetryAuthorityAsync(prepared.Binding.OwnerId,prepared.Review.Target,ct)!=approved)return;
        try{_vault.GrantRetry(prepared.Binding,new(prepared.Review,approved.Epoch,approved.OwnerStamp,approved.LifecycleDigest,approvedAt,expires));}
        catch(PluginException){/* Preserve the original delivery result; an unavailable grant means no retry. */}
    }
    private async Task<bool> RetryStillAuthorizedAsync(PluginDownloadBinding binding,string kind,PluginBusinessRetryGrant grant,CancellationToken ct)
    {
        var now=clock.GetUtcNow();if(now<grant.CreatedAt||now>=grant.ExpiresAt||_vault.ReadRetryGrant(binding,kind)!=grant)return false;
        var source=await FindCompletedAsync(grant.Review.TaskId,binding.OwnerId,ct);
        if(source?.Binding!=binding||(source.Review(grant.Review.Target) with {RetryPolicyEpoch=grant.PolicyEpoch})!=grant.Review||
            _vault.ReadBusinessReview(binding,kind)!=grant.Review)return false;
        var actual=await OptionalRetryAuthorityAsync(binding.OwnerId,grant.Review.Target,ct);
        return actual==new RetryAuthority(grant.PolicyEpoch,grant.OwnerStamp,grant.LifecycleDigest);
    }
    /// <summary>A bounded pass over retained completed tasks. Even with the gate off, observe and permanently
    /// revoke a grant; neither an absent journal claim nor a completed/unknown delivery may start another attempt.</summary>
    public async Task<int> RetryPageAsync(int offset,CancellationToken ct)
    {
        using var permit=maintenance.TryEnterBackgroundOperation();if(permit is null)return 0;
        offset=Math.Max(0,offset);const int size=20;
        using var scope=scopes.CreateScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var rows=await db.BackgroundTasks.AsNoTracking().Where(x=>x.Type==TaskType.PluginDownload&&x.OwnerId>0&&x.Payload!=null)
            .OrderBy(x=>x.Id).Skip(offset).Take(size).Select(x=>new{x.Id,x.OwnerId,x.Payload}).ToListAsync(ct);
        foreach(var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            PluginDownloadBinding? binding;
            try{binding=JsonSerializer.Deserialize<PluginDownloadBinding>(row.Payload!,Json);}catch(JsonException){continue;}
            if(binding is null||binding.OwnerId!=row.OwnerId)continue;
            foreach(var kind in new[]{"notification","event"})
            {
                try
                {
                    if(_vault.ReadRetryGrant(binding,kind)is not {} grant)continue;
                    if(grant.Review.TaskId!=row.Id||!await RetryStillAuthorizedAsync(binding,kind,grant,ct))
                    {_vault.RevokeRetry(binding,kind);continue;}
                    var review=grant.Review;
                    using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(10));
                    async Task<bool> Authorized(CancellationToken token)
                    {
                        try{return await RetryStillAuthorizedAsync(binding,kind,grant,token);}
                        catch(OperationCanceledException)when(token.IsCancellationRequested){throw;}
                        catch{return false;}
                    }
                    PluginOperationState state;
                    if(kind=="notification")
                        state=(await _runtime.DeliverNotificationAsync(review.Target.ProviderId,review.Target.InstanceId,
                            new(review.CompletionId,NotificationTopic.DownloadCompleted,review.Count),deadline.Token,review.Target,true,Authorized)).State;
                    else
                        state=(await _runtime.DeliverEventAsync(review.Target.ProviderId,review.Target.InstanceId,
                            review.CompletionId,deadline.Token,review.Target,true,Authorized)).State;
                    if(state!=PluginOperationState.RetryLater)_vault.RevokeRetry(binding,kind);
                }
                catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
                catch(PluginException ex)when(ex.Kind==PluginErrorKind.RateLimited&&ex.Retryable){/* Journal not acquired (rate limit); keep the same expiring authorization. */}
                catch(Exception)
                {
                    // Unknown/malformed claims may not automatically reappear. Prefer a durable denial over guessing.
                    try{_vault.RevokeRetry(binding,kind);}catch{/* no further dispatch if evidence cannot be read */}
                }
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
            var original=_vault.ReadBusinessReview(prepared.Binding,kind);
            var permission=original is null?await OptionalRetryAuthorityAsync(prepared.Binding.OwnerId,review.Target,ct):null;
            if(review.RetryPolicyEpoch is not null&&original is null&&permission?.Epoch!=review.RetryPolicyEpoch)return Resp<PluginBusinessDispatchResult>.Fail("retry policy changed",409);
            var approvedAt=clock.GetUtcNow();
            var first=_vault.RecordBusinessReview(prepared.Binding,review);
            // Recheck the persisted task, current owner and configured subscriber before the call.
            var current=await PrepareAsync(review.TaskId,kind,actor,ct);
            if(current?.Review!=review)return Resp<PluginBusinessDispatchResult>.Fail("review changed",409);
            if(!first)
            {
                // Recheck is a read of the original delivery only, never a new attempt or a way to revive a revoked grant.
                if(kind=="notification")
                {
                    var read=_runtime.ReadReviewedNotification(new(review.CompletionId,NotificationTopic.DownloadCompleted,review.Count),review.Target);
                    return Resp<PluginBusinessDispatchResult>.Ok(new(read.State.ToString(),read.Attempts,read.NextAttemptAt,0));
                }
                var existing=_runtime.ReadReviewedEvent(review.CompletionId,review.Target);
                return Resp<PluginBusinessDispatchResult>.Ok(new(existing.State.ToString(),existing.Attempts,existing.NextAttemptAt,existing.Receipt?.Actions.Count??0));
            }
            // Task identity is an opaque digest. No actual source URLs, relative paths, account IDs,
            // media subjects, storage paths or credentials enter the plugin event/notification envelope.
            var evt=new PluginEvent(review.CompletionId,PluginEventType.DownloadCompleted,1,review.OccurredAt,
                null,null,1,review.CompletionId,null);
            _runtime.RecordEvent(evt);
            if(kind=="notification")
            {
                var outcome=await _runtime.DeliverNotificationAsync(review.Target.ProviderId,review.Target.InstanceId,
                    new NotificationRequest(review.CompletionId,NotificationTopic.DownloadCompleted,review.Count),ct,review.Target);
                var result=new PluginBusinessDispatchResult(outcome.State.ToString(),outcome.Attempts,outcome.NextAttemptAt,0);
                await GrantIfFirstAsync(prepared,permission,approvedAt,result,ct);
                return Resp<PluginBusinessDispatchResult>.Ok(result);
            }
            var handled=await _runtime.DeliverEventAsync(review.Target.ProviderId,review.Target.InstanceId,evt.EventId,ct,review.Target);
            var eventResult=new PluginBusinessDispatchResult(handled.State.ToString(),handled.Attempts,handled.NextAttemptAt,handled.Receipt?.Actions.Count??0);
            await GrantIfFirstAsync(prepared,permission,approvedAt,eventResult,ct);
            return Resp<PluginBusinessDispatchResult>.Ok(eventResult);
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
        catch(PluginException){return Resp<PluginBusinessDispatchResult>.Fail("review changed or delivery unavailable; do not rebind",409);}
        catch{return Resp<PluginBusinessDispatchResult>.Fail("delivery requires review of original attempt",503);}
    }
}
