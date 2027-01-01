using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Drivers;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;
using OpenList.Plugin.Hosting;
using OpenList.Plugin.Abstractions;

namespace OpenList.Media.Endpoints;

internal static partial class ResourceGraphManagementEndpoints
{
    internal sealed record LandingTransferOutcome(string Kind,Guid AttemptId,Guid AuthorizationId,long ActorId,string State,
        bool CreateAttempted,bool RenameAttempted,int? NativeStatus,string? NativeAttemptResult,NativeSourceVersion? NativeAttemptVersion,string? NativeAttemptSha,
        NativeSourceVersion? Native,string? Sha256,string? ObservationDigest);
    private static Guid LandingOutcomeKey(Guid attempt)=>new(Convert.FromHexString(IntakeDigest(new{kind="plugin-landing-transfer-outcome-v1",attempt}))[..16]);
    private static string LandingOutcomeDigest(LandingTransferOutcome outcome)=>IntakeDigest(new{kind="plugin-landing-outcome",outcome});
    private static async Task<LandingTransferOutcome?> ReadLandingOutcomeAsync(OpenListDbContext db,LandingTransferAttempt a,CancellationToken ct)
    {
        var row=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r=>r.RequestId==LandingOutcomeKey(a.AttemptId),ct);
        if(row==null)return null;
        var outcome=JsonSerializer.Deserialize<LandingTransferOutcome>(row.ResultJson);
        return outcome!=null&&outcome.Kind=="plugin-landing-transfer-outcome-v1"&&outcome.AttemptId==a.AttemptId&&outcome.AuthorizationId==a.AuthorizationId&&
            outcome.ActorId==a.ActorId&&row.ActorId==a.ActorId&&row.Fingerprint==LandingOutcomeDigest(outcome)&&
            (outcome.State=="transfer_review_required"||outcome.State=="landed_verified_review_required"&&outcome.Native!=null&&outcome.Sha256==a.Evidence.Sha256&&outcome.ObservationDigest!=null)
            ?outcome:null;
    }
    // Only invoked in the same internal fresh-intent call, with source read and root/library/maintenance leases still held.
    // No HTTP, worker, production config, or replay branch reaches this function. Review-only outcome, never a queue mutation.
    private static async Task<LandingTransferBegin> ExecuteFreshLandingFixtureAsync(LandingTransferAttempt a,LandingRead read,
        OpenListDbContext db,MountService mount,PluginHost host,TimeProvider clock,CancellationToken ct,Action? fixtureRace)
    {
        var e=a.Evidence;var claim=PathClaim(a);NtfsLandingResult? native=null;NativeSourceVersion? proof=null;string? observationDigest=null;
        FileStream? observedStream=null;
        try
        {
            if(!ct.IsCancellationRequested&&await PluginLandingQuarantine.MatchesAsync(db,claim,ct)&&
                await CaptureLandingTargetAsync(e.LibraryId,a.ActorId,e.TargetDirectory,e.TargetPath,db,mount,ct)==e.TargetFingerprint&&
                (await ReadLandingSourceAsync(a.ActorId,e.TaskId,e.Artifact,new PluginDownloadVault(host.Options),db,ct))?.Fingerprint==e.SourceFingerprint&&
                mount.FindDriverForPath(e.TargetDirectory) is IFileSystemLocalPath local&&ReferenceEquals(mount.FindDriverForPath(e.TargetPath),local)&&
                local.TryMapLocalPath(mount.ToDriverRelativePath(e.TargetDirectory),out var physicalDir)&&
                local.TryMapLocalPath(mount.ToDriverRelativePath(e.TargetPath),out var physicalTarget)&&
                physicalTarget==Path.Combine(physicalDir,e.Artifact))
            {
                using var lease=NtfsRenameLease.LandingLease.TryAcquire(physicalDir,e.Artifact,a.AttemptId);
                if(lease!=null)native=lease.Execute(read.Source,e.Size,e.Sha256,ct,fixtureRace);
            }
            if(native is {Outcome:NtfsLandingOutcome.LandedAndVerified,Native:not null}&&string.Equals(native.Sha256,e.Sha256,StringComparison.OrdinalIgnoreCase)&&
                await CaptureLandingTargetAsync(e.LibraryId,a.ActorId,e.TargetDirectory,e.TargetPath,db,mount,ct,expectAbsent:false)==e.TargetFingerprint&&
                (await ReadLandingSourceAsync(a.ActorId,e.TaskId,e.Artifact,new PluginDownloadVault(host.Options),db,ct))?.Fingerprint==e.SourceFingerprint)
            {
                var context=await CaptureIntakeContextAsync(e.LibraryId,null,db,mount,ct);
                var observation=context==null?null:await ObserveIntakeAsync(e.LibraryId,e.TargetPath,db,mount,context,ct,claim);
                if(observation is {State:"unindexed_review"}&&observation.Native==native.Native&&observation.Size==e.Size&&HoldIntakeObservation(mount,observation)is {} held)
                {
                    observedStream=new FileStream(held,FileAccess.Read);
                    var sha=Convert.ToHexString(await SHA256.HashDataAsync(observedStream,ct));
                    if(string.Equals(sha,e.Sha256,StringComparison.OrdinalIgnoreCase)&&NativeSourceVersionReader.Capture(observedStream.SafeFileHandle)==observation.Native&&
                        await ObserveIntakeAsync(e.LibraryId,e.TargetPath,db,mount,context!,ct,claim)==observation&&
                        await CaptureLandingTargetAsync(e.LibraryId,a.ActorId,e.TargetDirectory,e.TargetPath,db,mount,ct,expectAbsent:false)==e.TargetFingerprint)
                    {proof=observation.Native;observationDigest=IntakePersistentObservation(observation);}
                }
            }
        }
        catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or PluginException or JsonException or OperationCanceledException or System.Data.Common.DbException)
        {proof=null;observationDigest=null;}
        try
        {
            // If the caller disconnected or the native result is uncertain, retain the already committed intent;
            // a missing outcome is deliberately indistinguishable from a crash and never permits native replay.
            if(ct.IsCancellationRequested)return new(a,true,"attempt_recorded_review_required");
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            if(!await PluginLandingQuarantine.MatchesAsync(db,claim,ct)||await db.Set<ResourceGraphReceipt>().AnyAsync(r=>r.RequestId==LandingOutcomeKey(a.AttemptId),ct)||
                await db.Set<ResourceGraphReceipt>().CountAsync(ct)>=10000)return new(a,true,"attempt_recorded_review_required");
            if(proof!=null&&(observedStream==null||NativeSourceVersionReader.Capture(observedStream.SafeFileHandle)!=proof||
                await CaptureLandingTargetAsync(e.LibraryId,a.ActorId,e.TargetDirectory,e.TargetPath,db,mount,ct,expectAbsent:false)!=e.TargetFingerprint||
                (await ReadLandingSourceAsync(a.ActorId,e.TaskId,e.Artifact,new PluginDownloadVault(host.Options),db,ct))?.Fingerprint!=e.SourceFingerprint))
            {proof=null;observationDigest=null;}
            var outcome=new LandingTransferOutcome("plugin-landing-transfer-outcome-v1",a.AttemptId,a.AuthorizationId,a.ActorId,
                proof!=null?"landed_verified_review_required":"transfer_review_required",native?.CreateAttempted??false,native?.RenameAttempted??false,
                native?.NativeStatus,native?.Outcome.ToString(),native?.Native,native?.Sha256,proof,proof!=null?e.Sha256:null,observationDigest);
            var json=JsonSerializer.Serialize(outcome);db.Add(new ResourceGraphReceipt{RequestId=LandingOutcomeKey(a.AttemptId),ActorId=a.ActorId,
                Fingerprint=LandingOutcomeDigest(outcome),ResultJson=json,RecordedAt=clock.GetUtcNow()});
            await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);return new(a,true,outcome.State);
        }
        catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or InvalidOperationException or DbUpdateException or PluginException or JsonException or System.Data.Common.DbException or OperationCanceledException)
        {return new(a,true,"attempt_recorded_review_required");}
        finally{if(observedStream!=null)await observedStream.DisposeAsync();}
    }
}