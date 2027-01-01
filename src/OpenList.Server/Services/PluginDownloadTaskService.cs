using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Download;
using OpenList.Plugin.Hosting;

namespace OpenList.Server.Services;

public sealed record PluginDownloadSubmission(string TaskId,string OperationId);

/// <summary>Existing durable task consumer. The plugin can stage, not register or transfer media. An encrypted snapshot
/// links the original reviewed request to the host's idempotency journal across process restarts.</summary>
public sealed class PluginDownloadTaskService(ITaskService tasks,PluginHost host,IServiceScopeFactory scopes,IConfiguration config)
{
    private readonly PluginDownloadVault _vault=new(host.Options);
    private readonly PluginWorkflowRuntime _runtime=new(host);
    private static readonly JsonSerializerOptions Json=new() {PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
    private string? Setting(string key)=>config["OpenList:Plugins:Consumers:Download:"+key];
    private (PluginDownloadProvider Provider,string Instance,long Revision)? Current()
    {
        var id=Setting("ProviderId");
        if(!string.Equals(Setting("Enabled"),"true",StringComparison.OrdinalIgnoreCase)||string.IsNullOrWhiteSpace(id)||
            !host.TryGetDownloadProvider(id,out var provider))return null;
        var instance=PluginSettingsStore.NormalizeInstanceId(Setting("InstanceId"));
        return(provider,instance,host.SettingsStore.GetRevision(provider.PluginId,instance));
    }
    public bool Enabled()
    {try{return Current() is not null;}catch(PluginHostException){return false;}}
    private static bool Same((PluginDownloadProvider Provider,string Instance,long Revision) current,PluginDownloadBinding b)=>
        current.Provider.ProviderId==b.ProviderId&&current.Provider.PluginId==b.PluginId&&current.Provider.PluginVersion==b.Version&&
        current.Instance==b.InstanceId&&current.Revision==b.ConfigurationRevision;
    private async Task<bool> OwnerActive(long id,CancellationToken ct)
    {
        if(id<=0)return false;
        using var scope=scopes.CreateScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        return await db.Users.AsNoTracking().AnyAsync(x=>x.Id==id&&!x.Disabled,ct);
    }
    private static bool ValidSource(string source,string pluginId)
    {
        if(string.IsNullOrWhiteSpace(source)||source.Length>4096||source.Any(char.IsControl))return false;
        if(source.StartsWith("synthetic:",StringComparison.Ordinal))return pluginId=="sample.offline-capabilities";
        if(!Uri.TryCreate(source,UriKind.Absolute,out var uri))return false;
        return uri.Scheme=="magnet" || uri.Scheme is "http" or "https" && uri.Host.Length>0 && string.IsNullOrEmpty(uri.UserInfo);
    }
    public async Task<Resp<PluginDownloadSubmission>> SubmitAsync(string source,User actor,CancellationToken ct=default)
    {
        try
        {
            if(!await OwnerActive(actor.Id,ct))return Resp<PluginDownloadSubmission>.Fail("download unavailable",RespCodes.NotFound);
            if(Current() is not { } current)return Resp<PluginDownloadSubmission>.Fail("download plugin unavailable",RespCodes.NotFound);
            source=source?.Trim()??"";
            if(!ValidSource(source,current.Provider.PluginId))return Resp<PluginDownloadSubmission>.Fail("download source unsupported",RespCodes.BadRequest);
            // Stable identity deliberately excludes the mutable provider version/config revision:
            // a change cannot silently issue a second download of the same source.
            var digest=PluginDownloadVault.SourceDigest(source);
            var operation=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new{actor.Id,provider=current.Provider.ProviderId,instance=current.Instance,digest},Json)));
            var binding=new PluginDownloadBinding(operation,actor.Id,current.Provider.ProviderId,current.Provider.PluginId,
                current.Provider.PluginVersion,current.Instance,current.Revision,digest);
            var request=new DownloadSubmitRequest(operation,source,"stage-"+operation);
            _vault.StoreSource(binding,request);
            if(_vault.ReadCandidate(binding) is {} existing)return Resp<PluginDownloadSubmission>.Ok(new(existing.TaskId,operation));
            var taskId=await tasks.CreateAsync(TaskType.PluginDownload,new TaskCreateOptions
            {
                Name="Plugin download candidate",OwnerId=actor.Id,DedupeKey="plugin-download:"+operation,
                Payload=JsonSerializer.Serialize(binding,Json)
            },BuildWork(binding),ct);
            return Resp<PluginDownloadSubmission>.Ok(new(taskId,operation));
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
        catch(PluginException){return Resp<PluginDownloadSubmission>.Fail("download authorization or receipt unavailable",RespCodes.Conflict);}
        catch(PluginHostException){return Resp<PluginDownloadSubmission>.Fail("download provider unavailable",503);}
        catch(Exception){return Resp<PluginDownloadSubmission>.Fail("download task unavailable",503);}
    }

    public Func<ITaskContext,CancellationToken,Task> BuildWork(PluginDownloadBinding binding)=>
        (context,token)=>RunAsync(context,binding,token);
    private async Task RunAsync(ITaskContext context,PluginDownloadBinding binding,CancellationToken ct)
    {
        try
        {
            if(!await OwnerActive(binding.OwnerId,ct)||Current() is not {} current||!Same(current,binding))
                throw new InvalidOperationException("download authorization changed; recheck required");
            var request=_vault.ReadSource(binding);
            if(_vault.ReadCandidate(binding) is {} existing)
            {
                if(existing.TaskId!=context.Id||existing.Candidates.Any(x=>!x.Verified))throw new InvalidOperationException("download candidate receipt conflict");
                await PersistCandidates(context,existing.Candidates,ct);
                return;
            }
            await context.CheckpointAsync(checkpoint:Stage("Submitting"));
            var submit=await _runtime.SubmitDownloadAsync(binding.ProviderId,binding.InstanceId,request,ct,binding);
            if(submit.Receipt is {} receipt)await context.CheckpointAsync(externalId:receipt.ExternalTaskId,checkpoint:Stage("Submitted"));
            // Unknown submission is never retried/reissued; recover only by original operation key.
            var deadline=DateTimeOffset.UtcNow.AddMinutes(30);
            while(DateTimeOffset.UtcNow<deadline)
            {
                ct.ThrowIfCancellationRequested();
                if(!await OwnerActive(binding.OwnerId,ct)||Current() is not {} fresh||!Same(fresh,binding))
                    throw new InvalidOperationException("download authorization changed; recheck required");
                var status=await _runtime.RecoverDownloadAsync(binding.ProviderId,binding.InstanceId,request,ct,binding);
                if(status.ExternalTaskId is not null)await context.CheckpointAsync(externalId:status.ExternalTaskId,checkpoint:Stage("Polling"));
                if(status.BytesCompleted is {} completed)context.Report(new TaskProgress{Current=completed,Total=status.TotalBytes??completed});
                if(status.State==DownloadState.Completed)
                {
                    var found=status.Artifacts??[];
                    if(found.Count==0)throw new InvalidOperationException("completed provider exposed no staged candidate");
                    if(found.Any(x=>x.Size>2L*1024*1024*1024)||found.Sum(x=>x.Size)>4L*1024*1024*1024)throw new InvalidOperationException("staging exceeds host bounds");
                    var candidates=new List<PluginDownloadCandidate>();
                    foreach(var artifact in found)
                    {
                        await context.RecordItemAsync(artifact.RelativePath,"CandidateReported",artifact.Size,ct:ct);
                        var verified=false;
                        if(fresh.Provider.CanFetch&&artifact.Sha256 is not null)
                        {
                            await using var stream=await _runtime.OpenDownloadArtifactAsync(binding.ProviderId,binding.InstanceId,request,artifact,0,null,ct,binding);
                            await _vault.StageArtifactAsync(binding,artifact,stream,ct);
                            verified=true;
                            await context.RecordItemAsync(artifact.RelativePath,"CandidateVerified",artifact.Size,ct:ct);
                        }
                        candidates.Add(new(artifact,verified));
                    }
                    if(candidates.Any(x=>!x.Verified))throw new InvalidOperationException("staged candidates need a verified full stream and SHA-256 before review");
                    if(!await OwnerActive(binding.OwnerId,ct)||Current() is not {} final||!Same(final,binding))throw new InvalidOperationException("download authorization changed");
                    _vault.RecordCandidate(new(context.Id,binding,candidates));
                    await PersistCandidates(context,candidates,ct);
                    return;
                }
                if(status.State is DownloadState.Unknown or DownloadState.NotFound or DownloadState.Cancelled or DownloadState.Failed)
                    throw new InvalidOperationException("download outcome unresolved or terminal; inspect provider without re-submission");
                await Task.Delay(TimeSpan.FromSeconds(2),ct);
            }
            throw new InvalidOperationException("download polling suspended; recheck original task");
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
        catch(Exception)
        {
            await context.CheckpointAsync(checkpoint:Stage("ReviewRequired"),recovery:TaskRecoveryState.NeedsConfirmation,
                recoveryMessage:"Plugin download requires reconciliation. No automatic re-submission or library write.");
            throw new InvalidOperationException("Plugin download requires reconciliation; no library write was performed.");
        }
    }
    private static string Stage(string value)=>JsonSerializer.Serialize(new {stage=value},Json);
    private static async Task PersistCandidates(ITaskContext context,IReadOnlyList<PluginDownloadCandidate> candidates,CancellationToken ct)
    {
        foreach(var candidate in candidates)
            await context.RecordItemAsync(candidate.Artifact.RelativePath,"CandidateVerified",candidate.Artifact.Size,ct:ct);
        context.Report(new TaskProgress{Current=candidates.Count,Total=candidates.Count});
        await context.CheckpointAsync(checkpoint:Stage("CandidateVerified"),recovery:TaskRecoveryState.Reconciled,
            recoveryMessage:"Verified staged candidates only; no automatic transfer or library registration.");
    }

    private async Task<PluginDownloadBinding?> ReadTaskBinding(string id,User actor,CancellationToken ct)
    {
        if(!await OwnerActive(actor.Id,ct))return null;
        using var scope=scopes.CreateScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var row=await db.BackgroundTasks.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id&&x.Type==TaskType.PluginDownload&&x.OwnerId==actor.Id,ct);
        if(row?.Payload is null)return null;
        var binding=JsonSerializer.Deserialize<PluginDownloadBinding>(row.Payload,Json);
        return binding?.OwnerId==actor.Id?binding:null;
    }
    public async Task<Resp<PluginDownloadCandidateReceipt>> DetailAsync(string id,User actor,CancellationToken ct)
    {
        try
        {
            var binding=await ReadTaskBinding(id,actor,ct);
            if(binding is null)return Resp<PluginDownloadCandidateReceipt>.Fail("download unavailable",404);
            var receipt=_vault.ReadCandidate(binding);
            return receipt is null?Resp<PluginDownloadCandidateReceipt>.Fail("verified staged candidate not available yet",404):
                Resp<PluginDownloadCandidateReceipt>.Ok(receipt);
        }
        catch{return Resp<PluginDownloadCandidateReceipt>.Fail("candidate evidence unavailable",503);}
    }
    public async Task<Resp> CancelAsync(string id,User actor,CancellationToken ct)
    {
        try
        {
            var binding=await ReadTaskBinding(id,actor,ct);
            if(binding is null)return Resp.Fail("download unavailable",404);
            if(_vault.ReadCandidate(binding) is not null)return Resp.Fail("download candidate already completed",409);
            var info=await tasks.InfoAsync(TaskType.PluginDownload,id,ct);
            if(info.Data is null||info.Data.State is not(TaskState.Pending or TaskState.Running))return Resp.Fail("download not active",409);
            if(Current() is not {} current||!Same(current,binding))return Resp.Fail("download authorization changed",409);
            var request=_vault.ReadSource(binding);
            var outcome=await _runtime.CancelDownloadAsync(binding.ProviderId,binding.InstanceId,request,"cancel-"+binding.OperationId,ct,binding);
            if(outcome.State!=PluginOperationState.Completed||outcome.Receipt?.State!=DownloadState.Cancelled)
                return Resp.Fail("cancellation unresolved; inspect the original provider task",409);
            return await tasks.CancelAsync(TaskType.PluginDownload,id,ct);
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
        catch{return Resp.Fail("cancellation unavailable; no new attempt issued",409);}
    }
    internal async Task<TaskRecoveryOutcome> ReconcileAsync(TaskRecoveryContext context,CancellationToken ct)
    {
        try
        {
            var binding=context.Payload is null?null:JsonSerializer.Deserialize<PluginDownloadBinding>(context.Payload,Json);
            if(binding is null||binding.OwnerId!=context.OwnerId)return TaskRecoveryOutcome.Unrecoverable("download authorization snapshot invalid");
            if(!await OwnerActive(binding.OwnerId,ct)||Current() is not {} current||!Same(current,binding))
                return TaskRecoveryOutcome.RetryLater("download provider or owner authorization unavailable");
            _vault.ReadSource(binding);
            var existing=_vault.ReadCandidate(binding);
            if(existing is not null&&existing.TaskId!=context.TaskId)return TaskRecoveryOutcome.NeedsConfirmation("candidate receipt belongs to a different retained task");
            return TaskRecoveryOutcome.Retry(BuildWork(binding),"reconcile the original plugin download idempotency key and verified candidate receipt");
        }
        catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
        catch{return TaskRecoveryOutcome.NeedsConfirmation("download authorization evidence unavailable; do not submit again");}
    }
}

public sealed class PluginDownloadRecoveryHandler(PluginDownloadTaskService service):ITaskRecoveryHandler
{
    public bool CanHandle(TaskType type)=>type==TaskType.PluginDownload;
    public Task<TaskRecoveryOutcome> ReconcileAsync(TaskRecoveryContext context,CancellationToken ct=default)=>service.ReconcileAsync(context,ct);
}