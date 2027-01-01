using System.Data;
using System.Security.Cryptography;
using System.Text;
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
using OpenList.Plugin.Download;
using OpenList.Plugin.Hosting;
using OpenList.Vfs;

namespace OpenList.Media.Endpoints;

internal sealed record PluginLandingRuntime(bool IsolatedEnabled = false, bool CandidateAdmissionEnabled = false);
internal sealed record PluginLandingPreviewInput(Guid RequestId,string TaskId,string Artifact,string TargetDirectory);
internal sealed record PluginLandingConfirmInput(Guid RequestId,Guid PreviewId);

internal static partial class ResourceGraphManagementEndpoints
{
    private static readonly Guid PluginLandingEpoch=Guid.NewGuid();
    private static readonly JsonSerializerOptions LandingJson=new(JsonSerializerDefaults.Web);
    internal sealed record LandingEvidence(long LibraryId,string TaskId,string OperationId,string Artifact,long Size,string Sha256,
        string TargetDirectory,string TargetPath,string SourceFingerprint,string TargetFingerprint);
    internal sealed record LandingPlan(string Kind,Guid PreviewId,Guid Epoch,long ActorId,string SessionDigest,
        DateTimeOffset ExpiresAt,LandingEvidence Evidence);
    internal sealed record LandingAuthorization(string Kind,Guid RequestId,Guid PreviewId,long ActorId,string SessionDigest,
        LandingEvidence Evidence,string State);
    private sealed record LandingRead(LandingEvidence Evidence,FileStream Source) : IAsyncDisposable
    {public ValueTask DisposeAsync()=>Source.DisposeAsync();}

    private static bool LandingEnabled(HttpContext http)=>Enabled(http)&&OperatingSystem.IsWindows()&&
        http.RequestServices.GetRequiredService<PluginLandingRuntime>().IsolatedEnabled;

    private static void MapPluginLanding(RouteGroupBuilder group)
    {
        group.MapGet("/plugin-download/status",PluginLandingStatusAsync);
        group.MapGet("/plugin-download/review-status",PluginLandingReviewStatusAsync);
        group.MapPost("/libraries/{id:long}/plugin-download/preview",PluginLandingPreviewAsync);
        group.MapPost("/libraries/{id:long}/plugin-download/confirm",PluginLandingConfirmAsync);
        group.MapPost("/libraries/{id:long}/plugin-download/admission/preview",PluginLandingAdmissionPreviewAsync);
        group.MapPost("/libraries/{id:long}/plugin-download/admission/confirm",PluginLandingAdmissionConfirmAsync);
    }

    private static async Task<Resp<object>> PluginLandingStatusAsync(HttpContext http,OpenListDbContext db,MountService mount)
    {
        NoCache(http);
        if(!LandingEnabled(http))return Success(new{enabled=false,targets=Array.Empty<object>(),transferEnabled=false});
        var ct=http.RequestAborted;
        if(await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db) is not {} auth||auth.Actor.Id<=0)return Fail("resource_graph_unauthorized",403);
        var ids=await db.Set<MediaGraphConsumerGrant>().AsNoTracking().Where(g=>g.UserId==auth.Actor.Id&&g.Allowed&&
            g.ItemId==0&&g.UnitId==Guid.Empty&&g.FileId==0).Select(g=>g.LibraryId).Distinct().OrderBy(id=>id).Take(21).ToArrayAsync(ct);
        if(ids.Length>20)return Fail("resource_intake_limit",409);
        var choices=new List<object>();
        foreach(var id in ids)
        {
            var context=await CaptureIntakeContextAsync(id,null,db,mount,ct);
            if(context?.Target.Private==true&&!await db.Set<LibraryProfile>().AnyAsync(p=>p.LibraryId==id&&p.Offline,ct)&&
                await db.Set<MediaGraphConsumerGrant>().AnyAsync(g=>g.UserId==auth.Actor.Id&&g.LibraryId==id&&g.ItemId==0&&g.UnitId==Guid.Empty&&g.FileId==0&&g.Allowed&&g.Revision>0,ct))
                choices.Add(new{libraryId=id,name=context.Target.Name,root=context.Target.Root});
        }
        if((await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db))?.Proof!=auth.Proof)return Fail("resource_graph_unauthorized",403);
        return Success(new{enabled=true,targets=choices,transferEnabled=false});
    }

    private static string SessionDigest(ContentPlaybackAuthProof proof)=>IntakeDigest(proof);
    private static Guid ArtifactClaim(LandingEvidence e,long owner)=>
        new(Convert.FromHexString(IntakeDigest(new{kind="plugin-landing-artifact-v1",owner,e.TaskId,e.OperationId,e.Artifact}))[..16]);
    private static string LandingFingerprint<T>(T value)=>IntakeDigest(value);
    private static bool SafeLandingName(string? name)
    {
        if(name is not {Length:>0 and <=240}||name!=name.Trim()||name.EndsWith('.')||name.Any(char.IsControl)||
            name.IndexOfAny(['/', '\\', ':', '<', '>', '"', '|', '?', '*'])>=0||!MediaNaming.IsVideoFile(name))return false;
        var stem=name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$")&&
            !(stem.Length==4&&(stem.StartsWith("COM")||stem.StartsWith("LPT"))&&stem[3] is >='0' and <='9');
    }

    private static async Task<string?> CaptureLandingTargetAsync(long id,long actor,string directory,string target,
        OpenListDbContext db,MountService mount,CancellationToken ct,bool expectAbsent=true,Guid? admittedResourceId=null)
    {
        // First tranche is private, active, expressly granted local storage only.
        // The ordinary resource candidate pipeline still owns all canonical association.
        var context=await CaptureIntakeContextAsync(id,null,db,mount,ct);
        if(context==null||!context.Target.Private||!IntakePathValid(directory)||!IntakePathValid(target)||
            !MediaRootPath.Contains(context.Target.Root,directory)||
            await db.Set<LibraryProfile>().AnyAsync(p=>p.LibraryId==id&&p.Offline,ct))return null;
        var grant=await db.Set<MediaGraphConsumerGrant>().AsNoTracking().SingleOrDefaultAsync(g=>g.UserId==actor&&
            g.LibraryId==id&&g.ItemId==0&&g.UnitId==Guid.Empty&&g.FileId==0,ct);
        if(grant is not {Allowed:true,Revision:>0})return null;
        var ownership=await MediaActiveRootResolver.CaptureAsync(db,ct);
        var library=await db.MediaLibraries.AsNoTracking().SingleAsync(x=>x.Id==id,ct);
        if(!ownership.OwnsForMutation(id,directory)||!ownership.OwnsForMutation(id,target)||
            !MediaLibraryFilter.Create(library.IncludeRegexes,library.ExcludeRegexes,library.Path).IsIncluded(target)||
            !IntakeLocal(mount,directory)||!mount.Root.DirectoryExists(new UPath(directory))||
            (expectAbsent?mount.Root.FileExists(new UPath(target))||mount.Root.DirectoryExists(new UPath(target)):
            !mount.Root.FileExists(new UPath(target))||mount.Root.DirectoryExists(new UPath(target))||!IntakeLocal(mount,target))||
            await MediaRootReservations.OverlapsAsync(db,directory,ct,mount)||await MediaRootReservations.OverlapsAsync(db,target,ct,mount))return null;
        var catalog=await MediaRootMountCatalog.LoadAsync(db,ct);
        if(catalog.DisabledBoundary(directory)!=null||catalog.DisabledBoundary(target)!=null)return null;
        var scope=mount.CaptureScope(directory,catalog.Enabled);
        var pathScope=mount.CaptureScope(target,catalog.Enabled);
        if(scope.State!=MountScopeStates.Ok||pathScope.State!=MountScopeStates.Ok||
            !MediaRootCoverageProof.ValidDigest(scope.ConfigurationDigest)||!MediaRootCoverageProof.ValidDigest(scope.RuntimeDigest)||
            !MediaRootCoverageProof.ValidDigest(pathScope.ConfigurationDigest)||!MediaRootCoverageProof.ValidDigest(pathScope.RuntimeDigest))return null;
        // Never authorise a path that is already claimed in either the legacy or graph index.
        var upper=target.ToUpperInvariant();var digest=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(upper)));
        if(await db.MediaFiles.IgnoreQueryFilters().AnyAsync(f=>f.Path.ToUpper()==upper,ct))return null;
        var indexed=await db.Set<ResourceCatalogEntry>().AsNoTracking().Where(r=>r.ActivePathDigest==digest).Take(2).ToArrayAsync(ct);
        if(admittedResourceId==null?indexed.Length!=0:expectAbsent||indexed.Length!=1||indexed[0].Id!=admittedResourceId||indexed[0].CurrentPath!=target||indexed[0].Availability!="isolated_candidate"||indexed[0].Revision!=1)return null;
        return LandingFingerprint(new{context,grant.Revision,grant.ChangedBy,grant.ChangedAt,
            directory,target,configuration=scope.ConfigurationDigest,runtime=scope.RuntimeDigest,
            targetConfiguration=pathScope.ConfigurationDigest,targetRuntime=pathScope.RuntimeDigest});
    }

    private static async Task<(PluginDownloadBinding Binding,DownloadArtifact Artifact,string Fingerprint)?> ReadLandingSourceAsync(
        long owner,string taskId,string name,PluginDownloadVault vault,OpenListDbContext db,CancellationToken ct)
    {
        if(taskId is not {Length:>0 and <=64}||taskId.Any(char.IsControl)||!SafeLandingName(name))return null;
        var task=await db.BackgroundTasks.AsNoTracking().SingleOrDefaultAsync(t=>t.Id==taskId&&t.OwnerId==owner&&
            t.Type==TaskType.PluginDownload,ct);
        if(task is not {State:TaskState.Succeeded,RecoveryState:TaskRecoveryState.Reconciled,EndTime:not null}||
            task.Payload is not {Length:>0 and <=8192}||task.Checkpoint is not {Length:>0 and <=2048})return null;
        using var checkpoint=JsonDocument.Parse(task.Checkpoint);
        if(!checkpoint.RootElement.TryGetProperty("stage",out var stage)||stage.GetString()!="CandidateVerified")return null;
        var binding=JsonSerializer.Deserialize<PluginDownloadBinding>(task.Payload,LandingJson);
        if(binding==null||binding.OwnerId!=owner||task.DedupeKey!="plugin-download:"+binding.OperationId)return null;
        var receipt=vault.ReadCandidate(binding);
        if(receipt==null||receipt.TaskId!=task.Id||receipt.Candidates.Any(c=>!c.Verified)||
            receipt.Candidates.Select(c=>c.Artifact.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=receipt.Candidates.Count||
            task.Progress!=receipt.Candidates.Count||task.Total!=receipt.Candidates.Count)return null;
        var artifact=receipt.Candidates.SingleOrDefault(c=>c.Artifact.RelativePath==name)?.Artifact;
        if(artifact==null||artifact.Size is <=0 or >512L*1024*1024)return null;
        var fingerprint=LandingFingerprint(new{task.Id,task.OwnerId,task.State,task.RecoveryState,task.DedupeKey,
            end=task.EndTime.Value.UtcDateTime,task.Checkpoint,task.Payload,receipt});
        return (binding,artifact,fingerprint);
    }

    private static async Task<LandingRead?> CaptureLandingAsync(long actor,long lib,string taskId,string artifactName,
        string directory,PluginHost host,OpenListDbContext db,MountService mount,CancellationToken ct)
    {
        if(!SafeLandingName(artifactName)||!IntakePathValid(directory))return null;
        var target=directory.TrimEnd('/')+"/"+artifactName;
        if(await PluginLandingQuarantine.BlocksPathAsync(db,mount,target,ct))return null;
        var targetFingerprint=await CaptureLandingTargetAsync(lib,actor,directory,target,db,mount,ct);
        if(targetFingerprint==null)return null;
        var vault=new PluginDownloadVault(host.Options);
        var source=await ReadLandingSourceAsync(actor,taskId,artifactName,vault,db,ct);
        if(source==null)return null;
        FileStream? read=null;
        try
        {
            read=await vault.OpenVerifiedArtifactAsync(source.Value.Binding,taskId,source.Value.Artifact,ct);
            // Repeat business/target evidence after the potentially long digest read.
            if(await ReadLandingSourceAsync(actor,taskId,artifactName,vault,db,ct)!=source||
                await CaptureLandingTargetAsync(lib,actor,directory,target,db,mount,ct)!=targetFingerprint)return null;
            var e=new LandingEvidence(lib,taskId,source.Value.Binding.OperationId,artifactName,read.Length,
                source.Value.Artifact.Sha256!,directory,target,source.Value.Fingerprint,targetFingerprint);
            var result=new LandingRead(e,read);read=null;return result;
        }
        finally{if(read!=null)await read.DisposeAsync();}
    }

    private static async Task<Resp<object>> PluginLandingPreviewAsync(long id,PluginLandingPreviewInput input,HttpContext http,
        OpenListDbContext db,MountService mount,IOperationMaintenanceGate gate,PluginHost host,TimeProvider clock)
    {
        NoCache(http);
        if(!LandingEnabled(http))return Fail("plugin_landing_closed",403);
        if(id<=0||input.RequestId==Guid.Empty||!SafeLandingName(input.Artifact))return Fail("plugin_landing_invalid",400);
        var ct=http.RequestAborted;
        if(await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db) is not {} auth||auth.Actor.Id<=0)return Fail("resource_graph_unauthorized",403);
        using var permit=gate.TryEnterBackgroundOperation();using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        using var lease=roots==null?null:MediaLibraryLease.TryAcquire(db,id);
        if(lease==null)return Fail("resource_graph_busy");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(45));var token=deadline.Token;
        try
        {
            await using var read=await CaptureLandingAsync(auth.Actor.Id,id,input.TaskId,input.Artifact,input.TargetDirectory,host,db,mount,token);
            if(read==null||(await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db))?.Proof!=auth.Proof)return Fail("plugin_landing_evidence_unavailable",409);
            var session=SessionDigest(auth.Proof);
            var fingerprint=LandingFingerprint(new{kind="plugin-landing-preview-v1",auth.Actor.Id,session,input.RequestId,read.Evidence});
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,token);
            var freshSource=await ReadLandingSourceAsync(auth.Actor.Id,read.Evidence.TaskId,read.Evidence.Artifact,new PluginDownloadVault(host.Options),db,token);
            if(await PluginLandingQuarantine.BlocksPathAsync(db,mount,read.Evidence.TargetPath,token)||freshSource?.Fingerprint!=read.Evidence.SourceFingerprint||
                await CaptureLandingTargetAsync(id,auth.Actor.Id,read.Evidence.TargetDirectory,read.Evidence.TargetPath,db,mount,token)!=read.Evidence.TargetFingerprint||
                (await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db))?.Proof!=auth.Proof)return Fail("plugin_landing_evidence_changed",409);
            var existing=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r=>r.RequestId==input.RequestId,token);
            var claim=ArtifactClaim(read.Evidence,auth.Actor.Id);
            if(await db.Set<ResourceGraphReceipt>().AnyAsync(r=>r.RequestId==claim,token))return Fail("plugin_landing_already_authorized",409);
            if(existing!=null)
            {
                if(existing.ActorId!=auth.Actor.Id||existing.Fingerprint!=fingerprint)return Fail("resource_graph_request_conflict",409);
                var original=JsonSerializer.Deserialize<LandingPlan>(existing.ResultJson);
                if(original==null||original.Kind!="plugin-landing-preview-v1"||original.Epoch!=PluginLandingEpoch||
                    original.ExpiresAt<=clock.GetUtcNow())return Fail("plugin_landing_preview_expired",409);
                await tx.CommitAsync(token);return Success(PreviewView(original));
            }
            if(await db.Set<ResourceGraphReceipt>().CountAsync(token)>=9997)return Fail("resource_intake_limit");
            var plan=new LandingPlan("plugin-landing-preview-v1",input.RequestId,PluginLandingEpoch,auth.Actor.Id,session,
                clock.GetUtcNow().AddMinutes(5),read.Evidence);
            var json=JsonSerializer.Serialize(plan);if(json.Length>8192)return Fail("resource_intake_limit");
            db.Add(new ResourceGraphReceipt{RequestId=input.RequestId,ActorId=auth.Actor.Id,Fingerprint=fingerprint,ResultJson=json,RecordedAt=clock.GetUtcNow()});
            await db.SaveChangesAsync(token);await tx.CommitAsync(token);return Success(PreviewView(plan));
        }
        catch(Exception e) when(e is PluginException or InvalidOperationException or IOException or UnauthorizedAccessException or DbUpdateException or JsonException or System.Data.Common.DbException)
        {return Fail("plugin_landing_evidence_unavailable",409);}
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){return Fail("resource_intake_limit");}
    }

    private static object PreviewView(LandingPlan plan)=>new{plan.PreviewId,plan.ExpiresAt,plan.Evidence.LibraryId,plan.Evidence.TaskId,
        plan.Evidence.Artifact,plan.Evidence.Size,plan.Evidence.Sha256,plan.Evidence.TargetPath,state="awaiting_authorization",transfer=false};

    private static async Task<Resp<object>> PluginLandingConfirmAsync(long id,PluginLandingConfirmInput input,HttpContext http,
        OpenListDbContext db,MountService mount,IOperationMaintenanceGate gate,PluginHost host,TimeProvider clock)
    {
        NoCache(http);
        if(!LandingEnabled(http))return Fail("plugin_landing_closed",403);
        if(id<=0||input.RequestId==Guid.Empty||input.PreviewId==Guid.Empty||input.RequestId==input.PreviewId)return Fail("plugin_landing_invalid",400);
        var ct=http.RequestAborted;
        if(await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db) is not {} auth||auth.Actor.Id<=0)return Fail("resource_graph_unauthorized",403);
        using var permit=gate.TryEnterBackgroundOperation();using var roots=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        using var lease=roots==null?null:MediaLibraryLease.TryAcquire(db,id);
        if(lease==null)return Fail("resource_graph_busy");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(45));var token=deadline.Token;
        try
        {
            var row=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r=>r.RequestId==input.PreviewId,token);
            if(row==null||row.ActorId!=auth.Actor.Id)return Fail("plugin_landing_preview_unavailable",404);
            var plan=JsonSerializer.Deserialize<LandingPlan>(row.ResultJson);
            var session=SessionDigest(auth.Proof);
            if(plan==null||plan.Kind!="plugin-landing-preview-v1"||plan.ActorId!=auth.Actor.Id||plan.PreviewId!=input.PreviewId||
                plan.Evidence.LibraryId!=id||plan.SessionDigest!=session)return Fail("plugin_landing_preview_unavailable",404);
            var fingerprint=LandingFingerprint(new{kind="plugin-landing-confirm-v1",auth.Actor.Id,session,input,plan.Evidence});
            var prior=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r=>r.RequestId==input.RequestId,token);
            if(prior!=null)
            {
                if(prior.ActorId!=auth.Actor.Id||prior.Fingerprint!=fingerprint)return Fail("resource_graph_request_conflict",409);
                var recorded=JsonSerializer.Deserialize<LandingAuthorization>(prior.ResultJson);
                if(recorded==null||recorded.Kind!="plugin-landing-authorized-v1"||recorded.RequestId!=input.RequestId||
                    recorded.PreviewId!=plan.PreviewId||recorded.SessionDigest!=session)return Fail("resource_graph_request_conflict",409);
                var stable=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r=>r.RequestId==ArtifactClaim(recorded.Evidence,auth.Actor.Id),token);
                if(stable==null||stable.ActorId!=auth.Actor.Id||stable.ResultJson!=prior.ResultJson||stable.Fingerprint!=LandingFingerprint(new{kind="plugin-landing-unique-claim",result=recorded}))return Fail("plugin_landing_evidence_unavailable",409);
                return Success(AuthorizationView(recorded,true));
            }
            if(plan.Epoch!=PluginLandingEpoch||plan.ExpiresAt<=clock.GetUtcNow())return Fail("plugin_landing_preview_expired",409);
            await using var read=await CaptureLandingAsync(auth.Actor.Id,id,plan.Evidence.TaskId,plan.Evidence.Artifact,plan.Evidence.TargetDirectory,host,db,mount,token);
            if(read==null||read.Evidence!=plan.Evidence||(await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db))?.Proof!=auth.Proof)return Fail("plugin_landing_evidence_changed",409);
            var claim=ArtifactClaim(read.Evidence,auth.Actor.Id);
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,token);
            var freshSource=await ReadLandingSourceAsync(auth.Actor.Id,read.Evidence.TaskId,read.Evidence.Artifact,new PluginDownloadVault(host.Options),db,token);
            if(await PluginLandingQuarantine.BlocksPathAsync(db,mount,read.Evidence.TargetPath,token)||freshSource?.Fingerprint!=read.Evidence.SourceFingerprint||
                await CaptureLandingTargetAsync(id,auth.Actor.Id,read.Evidence.TargetDirectory,read.Evidence.TargetPath,db,mount,token)!=read.Evidence.TargetFingerprint||
                (await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http,db))?.Proof!=auth.Proof)return Fail("plugin_landing_evidence_changed",409);
            if(await db.Set<ResourceGraphReceipt>().AnyAsync(r=>r.RequestId==claim||r.RequestId==input.RequestId,token))
                return Fail("plugin_landing_already_authorized",409);
            if(await db.Set<ResourceGraphReceipt>().CountAsync(token)>=9997)return Fail("resource_intake_limit");
            var result=new LandingAuthorization("plugin-landing-authorized-v1",input.RequestId,plan.PreviewId,auth.Actor.Id,session,read.Evidence,"authorized_not_transferred");
            var resultJson=JsonSerializer.Serialize(result);if(resultJson.Length>8192)return Fail("resource_intake_limit");
            var now=clock.GetUtcNow();
            db.AddRange(
                new ResourceGraphReceipt{RequestId=input.RequestId,ActorId=auth.Actor.Id,Fingerprint=fingerprint,ResultJson=resultJson,RecordedAt=now},
                new ResourceGraphReceipt{RequestId=claim,ActorId=auth.Actor.Id,Fingerprint=LandingFingerprint(new{kind="plugin-landing-unique-claim",result}),ResultJson=resultJson,RecordedAt=now});
            await db.SaveChangesAsync(token);await tx.CommitAsync(token);
            return Success(AuthorizationView(result,false));
        }
        catch(Exception e) when(e is PluginException or InvalidOperationException or IOException or UnauthorizedAccessException or DbUpdateException or JsonException or System.Data.Common.DbException)
        {return Fail("plugin_landing_evidence_unavailable",409);}
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){return Fail("resource_intake_limit");}
    }

    private static object AuthorizationView(LandingAuthorization r,bool replay)=>new{r.RequestId,r.PreviewId,r.Evidence.LibraryId,
        r.Evidence.TaskId,r.Evidence.Artifact,r.Evidence.TargetPath,r.State,replay,transfer=false,candidateCreated=false};
}