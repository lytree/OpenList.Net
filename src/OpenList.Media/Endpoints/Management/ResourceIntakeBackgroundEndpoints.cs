using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Win32.SafeHandles;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Infrastructure.TaskRecovery;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

internal sealed record AutomaticIntakeResult(bool Completed,int Observed,int Added,int Reobserved,int Existing,int Skipped,string? FailureCode=null);
internal sealed record AutomaticIntakeReceipt(long LibraryId,long? DownloadId,string Origin,string ContextDigest,string ObservationSet,int Observed,int Added,int Reobserved,int Existing,int Skipped,long[] QueueIds);

internal static partial class ResourceGraphManagementEndpoints
{
    // Internal jobs have no user JWT and can only persist candidate observations.
    // The system receipt has an explicitly distinct schema and actor 0: it cannot
    // replay a manual command or convert discovery into a resource or ACL grant.
    internal static async Task<AutomaticIntakeResult> RunAutomaticIntakeAsync(long libraryId,long? downloadId,OpenListDbContext db,MountService mount,
        MediaLibraryScanner scanner,TimeProvider clock,CancellationToken request,IOfflineMediaTargetLease? transferLease=null)
    {
        var failed=new AutomaticIntakeResult(false,0,0,0,0,0,"resource_intake_scope_unverified");
        if(!OperatingSystem.IsWindows()||libraryId<=0||downloadId is <=0)return failed;
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(request);deadline.CancelAfter(TimeSpan.FromSeconds(45));var ct=deadline.Token;
        var handles=new List<SafeFileHandle>();
        try
        {
            var context=await CaptureIntakeContextAsync(libraryId,downloadId,db,mount,ct);if(context==null)return failed;
            var origin=downloadId.HasValue?"completed_download":"scan_preview";
            // A completed flag or a directory listing alone is not a transfer proof. Scope a
            // callback only to the exact successful, checkpointed video files; exclude unrelated
            // files in the same target directory. The caller holds the current grant lease.
            async Task<(string Digest,Dictionary<string,long> Files)?> TransferAsync()
            {
                if(!downloadId.HasValue||transferLease==null)return null;
                await transferLease.ValidateAsync(ct);
                var download=await db.MediaDownloads.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==downloadId&&x.LibraryId==libraryId,ct);
                if(download==null||await MediaDownloadEvidence.CompletedTransferAsync(db,download,ct) is not {} transfer||transfer.Payload.MediaTarget!=transferLease.Authorization)return null;
                var files=transfer.Payload.Files.Where(f=>MediaNaming.IsVideoFile(f.Relative)&&f.Size>0)
                    .ToDictionary(f=>download.TargetDirectory.TrimEnd('/')+"/"+f.Relative,f=>f.Size,StringComparer.Ordinal);
                if(files.Count==0||files.Count>IntakeMaxCandidates||files.Keys.Any(path=>!IntakePathValid(path)))return null;
                return (IntakeDigest(new {transfer.Task.Id,transfer.Task.EndTime,transfer.Task.Payload,files}), files);
            }
            var evidence=downloadId.HasValue?await TransferAsync():null;
            if(downloadId.HasValue&&evidence==null)return failed;
            var paths=evidence.HasValue?evidence.Value.Files.Keys.OrderBy(x=>x,StringComparer.Ordinal).ToArray():
                await FindIntakePathsAsync(libraryId,[context.Target.Root],db,mount,scanner,context,ct);
            var observations=new List<IntakeRow>();var skipped=0;
            foreach(var path in paths)
            {
                var o=await ObserveIntakeAsync(libraryId,path,db,mount,context,ct);
                if(o==null||evidence.HasValue&&evidence.Value.Files[path]!=o.Size){if(evidence.HasValue)return failed;skipped++;continue;} // unavailable/hidden is not classified missing
                if(o.CatalogPathId.HasValue&&o.FileId.HasValue&&o.ItemId.HasValue)
                {
                    var current=await CaptureAsync(o.ItemId.Value,o.FileId.Value,db,mount,ct);
                    if(current!=null&&await new ResourceGraphFoundation(db).ReadConfirmedSourceEvidenceAsync(o.ItemId.Value,o.FileId.Value,o.CatalogPathId.Value,ct)==ObservationDigest(current)){skipped++;continue;}
                }
                // Include detected native alias/replacement as a manual-review candidate,
                // never automatically bind or reopen a prior admitted/rejected row.
                var digest=IntakePersistentObservation(o);var key=IntakeDigest(new {libraryId,origin,digest});
                observations.Add(new IntakeRow(new Guid(Convert.FromHexString(key)[..16]),o));
            }
            if(await CaptureIntakeContextAsync(libraryId,downloadId,db,mount,ct)!=context)return failed;
            if(observations.Count==0)return new AutomaticIntakeResult(true,paths.Length,0,0,0,skipped);
            var selected=observations.OrderBy(x=>x.CandidateId).ToArray();
            foreach(var row in selected)
            {
                var current=await ObserveIntakeAsync(libraryId,row.Observation.Path,db,mount,context,ct);
                if(current!=row.Observation||HoldIntakeObservation(mount,row.Observation)is not {} handle)return failed;
                handles.Add(handle);
            }
            if(await CaptureIntakeContextAsync(libraryId,downloadId,db,mount,ct)!=context)return failed;
            if(evidence.HasValue&&(await TransferAsync())?.Digest!=evidence.Value.Digest)return failed;
            var contextDigest=IntakePersistentContext(context);
            var observationSet=IntakeDigest(selected.Select(x=>IntakePersistentObservation(x.Observation)));
            var fingerprint=IntakeDigest(new {Action="automatic-intake-v1",libraryId,downloadId,origin,contextDigest,observationSet,transfer=evidence?.Digest});
            var requestId=new Guid(Convert.FromHexString(fingerprint)[..16]);
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var prior=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(x=>x.RequestId==requestId,ct);
            // An exact previously observed set does not re-open or re-insert candidates.
            if(prior!=null)
            {
                if(prior.ActorId!=0||prior.Fingerprint!=fingerprint)return failed with {FailureCode="resource_graph_request_conflict"};
                var r=JsonSerializer.Deserialize<AutomaticIntakeReceipt>(prior.ResultJson);
                if(r==null||r.LibraryId!=libraryId||r.DownloadId!=downloadId||r.Origin!=origin||r.ContextDigest!=contextDigest||r.ObservationSet!=observationSet)return failed with {FailureCode="resource_graph_request_conflict"};
                await tx.CommitAsync(ct);return new AutomaticIntakeResult(true,paths.Length,0,0,observations.Count,skipped);
            }
            // Do not exceed the existing full-backup evidence budget with background work.
            if(await db.Set<ResourceGraphReceipt>().CountAsync(ct)>=10000||await db.Set<ResourceIntakeQueueEntry>().CountAsync(ct)>10000-selected.Length)return failed with {FailureCode="resource_intake_limit"};
            var rows=await UpsertIntakeQueueAsync(db,libraryId,origin,context,selected,requestId,clock.GetUtcNow(),ct);
            var added=rows.Count(x=>x.Disposition=="added");var reobserved=rows.Count(x=>x.Disposition=="reobserved");var existing=rows.Count-added-reobserved;
            if(added+reobserved>0)
            {
                var receipt=new AutomaticIntakeReceipt(libraryId,downloadId,origin,contextDigest,observationSet,paths.Length,added,reobserved,existing,skipped,rows.Select(x=>x.Entry.Id).ToArray());
                db.Add(new ResourceGraphReceipt{RequestId=requestId,ActorId=0,Fingerprint=fingerprint,ResultJson=JsonSerializer.Serialize(receipt),RecordedAt=clock.GetUtcNow()});await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);return new AutomaticIntakeResult(true,paths.Length,added,reobserved,existing,skipped);
        }
        catch(OfflineMediaTargetConflictException){return failed;}
        catch(IntakeCandidateFault ex){return failed with {FailureCode=ex.Message};}
        catch(OperationCanceledException)when(!request.IsCancellationRequested){return failed with {FailureCode="resource_intake_limit"};}
        catch(Exception ex)when(ex is InvalidOperationException or IOException or UnauthorizedAccessException or DbUpdateException or JsonException){return failed;}
        finally{foreach(var handle in handles)handle.Dispose();}
    }
}