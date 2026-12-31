using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Backup;

// Full restore may disable/re-epoch pilots, but may not silently erase or
// replace a pre-execution quarantine ledger or its original prepared proof.
internal sealed class RenameExecutionRestoreGuard
{
    private sealed record Evidence(long Id,long OwnerId,string Key,string InputHash,string ResultHash,DateTimeOffset CreatedAt);
    private readonly Dictionary<string,Evidence> before;
    private RenameExecutionRestoreGuard(Dictionary<string,Evidence> before)=>this.before=before;
    internal static async Task<RenameExecutionRestoreGuard> CaptureAsync(OpenListDbContext db,CancellationToken ct)=>
        new(await CaptureEvidenceAsync(db,ct));
    private static BackupException Rejected(string detail)=>new("Rename execution restore refused: "+detail,409);

    private static async Task<Dictionary<string,Evidence>> CaptureEvidenceAsync(OpenListDbContext db,CancellationToken ct)
    {
        var rows=AdditionalRenameExecutionLedger.ReservedRows(db);
        var resolutions=AdditionalRenameExecutionLedger.ResolutionRows(db);
        var attempts=AdditionalRenameExecutionLedger.NativeAttemptRows(db);var outcomes=AdditionalRenameExecutionLedger.NativeOutcomeRows(db);
        var reconciliations=AdditionalRenameExecutionLedger.RejectedReconciliationRows(db);
        var successes=AdditionalRenameExecutionLedger.SuccessfulReconciliationRows(db);
        int max=AdditionalRenameExecutionLedger.MaxRows, chars=AdditionalRenameExecutionLedger.MaxRecordChars;
        if(await rows.AnyAsync(r=>r.Input.Length>chars||r.Result.Length>chars,ct)||
            await resolutions.AnyAsync(r=>r.Input.Length>chars||r.Result.Length>chars,ct)||
            await attempts.AnyAsync(r=>r.Input.Length>chars||r.Result.Length>chars,ct)||
            await outcomes.AnyAsync(r=>r.Input.Length>chars||r.Result.Length>chars,ct)||
            await reconciliations.AnyAsync(r=>r.Input.Length>chars||r.Result.Length>chars,ct)||
            await successes.AnyAsync(r=>r.Input.Length>chars||r.Result.Length>chars,ct))
            throw Rejected("Execution audit exceeds limits.");
        var found=await rows.OrderBy(r=>r.Id).Take(max+1).ToArrayAsync(ct);
        var resolved=await resolutions.OrderBy(r=>r.Id).Take(max+1).ToArrayAsync(ct);
        var attempted=await attempts.OrderBy(r=>r.Id).Take(max+1).ToArrayAsync(ct);
        var observed=await outcomes.OrderBy(r=>r.Id).Take(max+1).ToArrayAsync(ct);
        var reconciled=await reconciliations.OrderBy(r=>r.Id).Take(max+1).ToArrayAsync(ct);
        var succeeded=await successes.OrderBy(r=>r.Id).Take(max+1).ToArrayAsync(ct);
        if(found.Length>max||resolved.Length>max||attempted.Length>max||observed.Length>max||reconciled.Length>max||succeeded.Length>max)throw Rejected("Execution audit exceeds limits.");
        var pendingRoots=new HashSet<(long,long)>();var evidence=new Dictionary<string,Evidence>(StringComparer.Ordinal);
        var paired=new HashSet<long>();var pairedAttempts=new HashSet<long>();var pairedOutcomes=new HashSet<long>();var pairedReconciliations=new HashSet<long>();var pairedSuccesses=new HashSet<long>();
        void Remember(MediaDecision row)
        {
            if(!evidence.TryAdd(row.RequestId,new Evidence(row.Id,row.UserId,row.RequestId,
                AdditionalRenameExecutionLedger.Digest(row.Input),AdditionalRenameExecutionLedger.Digest(row.Result),row.CreatedAt)))
                throw Rejected("Duplicate execution evidence.");
        }
        foreach(var row in found)
        {
            var parsed=AdditionalRenameExecutionLedger.Read(row);
            if(parsed==null)throw Rejected("Invalid execution quarantine.");
            var h=parsed.Value.Header;
            var prep=await AdditionalRenameExecutionLedger.PreparationAsync(db,h,ct);
            if(prep==null)throw Rejected("Missing prepared evidence.");
            var key=AdditionalRenameExecutionLedger.ResolutionKey(h.LibraryId,h.DraftId,h.ItemId,h.FileId,Guid.ParseExact(h.IntentRequestId,"N"));
            var matching=resolved.Where(r=>r.RequestId==key).ToArray();
            if(matching.Length!=0)
            {
                if(matching.Length!=1||!paired.Add(matching[0].Id)||
                    AdditionalRenameExecutionLedger.ReadResolution(matching[0],row)==null)
                    throw Rejected("Invalid resolution evidence.");
                Remember(matching[0]);
            }
            var possible=attempted.Where(r=>r.RequestId==AdditionalRenameExecutionLedger.NativeAttemptKey(h)).ToArray();
            var result=observed.Where(r=>r.RequestId==AdditionalRenameExecutionLedger.NativeOutcomeKey(h)).ToArray();
            if(possible.Length!=0||result.Length!=0)
            {
                if(matching.Length!=0||possible.Length!=1||!pairedAttempts.Add(possible[0].Id)||
                    AdditionalRenameExecutionLedger.ReadNativeAttempt(possible[0],row)==null)
                    throw Rejected("Invalid or resolved native attempt.");
                Remember(possible[0]);
                if(result.Length!=0)
                {
                    if(result.Length!=1||!pairedOutcomes.Add(result[0].Id)||
                        AdditionalRenameExecutionLedger.ReadNativeOutcome(result[0],possible[0],row)==null)
                        throw Rejected("Invalid native outcome.");
                    Remember(result[0]);
                }
            }
            var rejection=reconciled.Where(r=>r.RequestId==AdditionalRenameExecutionLedger.RejectedReconciliationKey(h)).ToArray();
            if(rejection.Length!=0)
            {
                if(matching.Length!=0||possible.Length!=1||result.Length!=1||rejection.Length!=1||
                    !pairedReconciliations.Add(rejection[0].Id)||
                    AdditionalRenameExecutionLedger.ReadRejectedReconciliation(rejection[0],result[0],possible[0],row)==null)
                    throw Rejected("Invalid rejection reconciliation.");
                Remember(rejection[0]);
            }
            var success=succeeded.Where(r=>r.RequestId==AdditionalRenameExecutionLedger.SuccessfulReconciliationKey(h)).ToArray();
            if(success.Length!=0)
            {
                if(matching.Length!=0||rejection.Length!=0||possible.Length!=1||result.Length!=1||success.Length!=1||
                    !pairedSuccesses.Add(success[0].Id)||
                    AdditionalRenameExecutionLedger.ReadSuccessfulReconciliation(success[0],result[0],possible[0],row)?.Header is not { } bound||
                    !await AdditionalRenameExecutionLedger.SuccessfulRebindRetainedAsync(db,bound,h,prep,ct))
                    throw Rejected("Invalid successful reconciliation.");
                Remember(success[0]);
            }
            if(matching.Length==0&&rejection.Length==0&&success.Length==0&&(!pendingRoots.Add((h.LibraryId,h.DraftId))||
                !await AdditionalRenameExecutionLedger.QuarantineRetainedAsync(db,h,false,ct)))
                throw Rejected("Invalid or missing unresolved quarantine.");
            Remember(row);Remember(prep);
        }
        if(paired.Count!=resolved.Length||pairedAttempts.Count!=attempted.Length||pairedOutcomes.Count!=observed.Length||pairedReconciliations.Count!=reconciled.Length||pairedSuccesses.Count!=succeeded.Length)
            throw Rejected("Orphaned resolution or native attempt evidence.");
        return evidence;
    }

    internal async Task<bool> VerifyCompletedAsync(OpenListDbContext db,CancellationToken ct)
    {
        // Called in the same transaction, after all replacement rows have
        // been inserted but before the sequence reset and commit.
        var restored=await CaptureEvidenceAsync(db,ct);
        if(before.Any(e=>!restored.TryGetValue(e.Key,out var current)||current!=e.Value))
            throw Rejected("Backup would remove or alter an existing execution audit.");
        return restored.Count!=0;
    }
}
