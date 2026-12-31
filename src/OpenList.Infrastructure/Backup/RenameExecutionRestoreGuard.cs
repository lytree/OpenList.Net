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
        if(await rows.AnyAsync(r=>r.Input.Length>AdditionalRenameExecutionLedger.MaxRecordChars||r.Result.Length>AdditionalRenameExecutionLedger.MaxRecordChars,ct))
            throw Rejected("Execution audit exceeds limits.");
        var found=await rows.OrderBy(r=>r.Id).Take(AdditionalRenameExecutionLedger.MaxRows+1).ToArrayAsync(ct);
        if(found.Length>AdditionalRenameExecutionLedger.MaxRows)throw Rejected("Execution audit exceeds limits.");
        var roots=new HashSet<(long,long)>();var evidence=new Dictionary<string,Evidence>(StringComparer.Ordinal);
        foreach(var row in found)
        {
            var parsed=AdditionalRenameExecutionLedger.Read(row);
            if(parsed==null||!roots.Add((parsed.Value.Header.LibraryId,parsed.Value.Header.DraftId))||
                !await AdditionalRenameExecutionLedger.QuarantineRetainedAsync(db,parsed.Value.Header,false,ct))
                throw Rejected("Invalid or missing execution quarantine or prepared evidence.");
            if(!evidence.TryAdd(row.RequestId,new Evidence(row.Id,row.UserId,row.RequestId,
                AdditionalRenameExecutionLedger.Digest(row.Input),AdditionalRenameExecutionLedger.Digest(row.Result),row.CreatedAt)))
                throw Rejected("Duplicate execution audit.");
        }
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
