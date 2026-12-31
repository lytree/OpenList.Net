using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Services;

// Resolution is possible only for the immutable 44C2 no-I/O record. A
// paired valid receipt removes the review block, not the disabled pilot.
public static partial class AdditionalRenameExecutionLedger
{
    public const string ResolutionPrefix="openlist.media.internal.additional-root.rename-execution-resolution.audit.v1:";
    public const string ResolutionMarker="additional-rename-execution-unexecuted-resolution-v1";
    public static readonly int ResolutionMinimumKeyChars=ResolutionPrefix.Length+8+32;
    public static IQueryable<MediaDecision> ResolutionRows(OpenListDbContext db)=>db.Set<MediaDecision>().AsNoTracking()
        .Where(r=>r.RequestId.Length>=ResolutionMinimumKeyChars&&r.RequestId.StartsWith(ResolutionPrefix));
    public static string ResolutionLibraryPrefix(long id)=>FormattableString.Invariant($"{ResolutionPrefix}{id}:");
    public static string ResolutionRootPrefix(long id,long draftId)=>FormattableString.Invariant($"{ResolutionLibraryPrefix(id)}{draftId}:");
    public static string ResolutionKey(long id,long draftId,long itemId,long fileId,Guid intent)=>
        FormattableString.Invariant($"{ResolutionRootPrefix(id,draftId)}{itemId}:{fileId}:{intent:N}");
    public sealed record ResolutionHeader(string Marker,long OwnerId,long LibraryId,long DraftId,long ItemId,long FileId,
        string IntentRequestId,string RequestId,string TicketDigest,long AuditRowId,string AuditInputDigest,string AuditResultDigest,
        string PreparedInputDigest,string PreparedResultDigest,string ProofDigest,string ReviewDigest,
        string QuarantineGeneration,string DisabledGeneration,DateTimeOffset RecordedAt);
    public sealed record ResolutionReceipt(long LibraryId,long DraftId,long ItemId,long FileId,string IntentRequestId,string RequestId,
        string State,DateTimeOffset RecordedAt,bool NativeAttempted,bool SourceFilesUnchanged,bool WriteGrant,
        bool RequiresManualReview,bool PilotEnabled,bool RequiresFreshIndex);
    public static ResolutionReceipt CreateResolutionReceipt(ResolutionHeader h)=>new(h.LibraryId,h.DraftId,h.ItemId,h.FileId,
        h.IntentRequestId,h.RequestId,"resolved_unexecuted",h.RecordedAt,false,true,false,false,false,true);
    public static (ResolutionHeader Header,ResolutionReceipt Receipt)? ReadResolution(MediaDecision row,MediaDecision audit)
    {
        var original=Read(audit);
        if(original==null||original.Value.Receipt.NativeAttempted||original.Value.Receipt.WriteGrant||
            row.Id<=0||row.RequestId is not {Length:>100}||!Bounded(row.Input)||!Bounded(row.Result))return null;
        var a=original.Value.Header;
        try
        {
            var h=JsonSerializer.Deserialize<ResolutionHeader>(row.Input);
            if(h==null||h.Marker!=ResolutionMarker||h.OwnerId!=a.OwnerId||row.UserId!=a.OwnerId||
                h.LibraryId!=a.LibraryId||h.DraftId!=a.DraftId||h.ItemId!=a.ItemId||h.FileId!=a.FileId||
                h.IntentRequestId!=a.IntentRequestId||!GuidN(h.RequestId)||!DigestValid(h.TicketDigest)||
                h.AuditRowId!=audit.Id||h.AuditInputDigest!=Digest(audit.Input)||h.AuditResultDigest!=Digest(audit.Result)||
                h.PreparedInputDigest!=a.PreparedInputDigest||h.PreparedResultDigest!=a.PreparedResultDigest||h.ProofDigest!=a.ProofDigest||
                !DigestValid(h.ReviewDigest)||!GuidN(h.QuarantineGeneration)||!GuidN(h.DisabledGeneration)||
                h.QuarantineGeneration==a.PreviousGeneration||h.DisabledGeneration==a.PreviousGeneration||
                h.DisabledGeneration==h.QuarantineGeneration||h.RecordedAt<a.RecordedAt||h.RecordedAt.Offset!=TimeSpan.Zero||
                row.RequestId!=ResolutionKey(a.LibraryId,a.DraftId,a.ItemId,a.FileId,Guid.ParseExact(a.IntentRequestId,"N"))||
                JsonSerializer.Serialize(h)!=row.Input)return null;
            var receipt=CreateResolutionReceipt(h);
            return JsonSerializer.Serialize(receipt)==row.Result?(h,receipt):null;
        }
        catch(Exception ex) when(ex is JsonException or ArgumentException){return null;}
    }

    // Every reserved row must pair with exactly one original audit. A
    // completed rejection remains immutable history, not a new permit.
    private enum PendingKind { None, Unattempted, AttemptOnly, Rejected, Succeeded }
    public static Task<bool> SolePendingAsync(OpenListDbContext db,Header h,CancellationToken ct)=>
        SolePendingCoreAsync(db,h,PendingKind.Unattempted,ct);
    public static Task<bool> SoleAttemptPendingAsync(OpenListDbContext db,Header h,CancellationToken ct)=>
        SolePendingCoreAsync(db,h,PendingKind.AttemptOnly,ct);
    public static Task<bool> SoleRejectedPendingAsync(OpenListDbContext db,Header h,CancellationToken ct)=>
        SolePendingCoreAsync(db,h,PendingKind.Rejected,ct);
    public static Task<bool> SoleSuccessfulPendingAsync(OpenListDbContext db,Header h,CancellationToken ct)=>
        SolePendingCoreAsync(db,h,PendingKind.Succeeded,ct);
    private static async Task<bool> SolePendingCoreAsync(OpenListDbContext db,Header h,PendingKind kind,CancellationToken ct)=>
        !await BlocksScopeAsync(db,h.LibraryId,h.DraftId,ct,
            Key(h.LibraryId,h.DraftId,h.ItemId,h.FileId,Guid.ParseExact(h.IntentRequestId,"N")),kind);

    private static async Task<bool> BlocksScopeAsync(OpenListDbContext db,long id,long? draftId,CancellationToken ct,
        string? allowPending=null,PendingKind kind=PendingKind.None)
    {
        string suffix=draftId.HasValue?FormattableString.Invariant($"{id}:{draftId.Value}:"):FormattableString.Invariant($"{id}:");
        var audits=ReservedRows(db).Where(r=>r.RequestId.StartsWith(Prefix+suffix));
        var resolutions=ResolutionRows(db).Where(r=>r.RequestId.StartsWith(ResolutionPrefix+suffix));
        var attempts=NativeAttemptRows(db).Where(r=>r.RequestId.StartsWith(NativeAttemptPrefix+suffix));
        var outcomes=NativeOutcomeRows(db).Where(r=>r.RequestId.StartsWith(NativeOutcomePrefix+suffix));
        var reconciliations=RejectedReconciliationRows(db).Where(r=>r.RequestId.StartsWith(RejectedReconciliationPrefix+suffix));
        var successes=SuccessfulReconciliationRows(db).Where(r=>r.RequestId.StartsWith(SuccessfulReconciliationPrefix+suffix));
        // Normal roots have no quarantine ledger. Check for orphaned
        // reserved rows without materializing historical JSON or proof rows.
        if(!await audits.AnyAsync(ct))
            return allowPending!=null||await resolutions.AnyAsync(ct)||await attempts.AnyAsync(ct)||
                await outcomes.AnyAsync(ct)||await reconciliations.AnyAsync(ct)||await successes.AnyAsync(ct);
        async Task<MediaDecision[]?> ReadRows(IQueryable<MediaDecision> query)
        {
            if(await query.AnyAsync(r=>r.Input.Length>MaxRecordChars||r.Result.Length>MaxRecordChars,ct))return null;
            var rows=await query.Take(MaxRows+1).ToArrayAsync(ct);
            return rows.Length>MaxRows?null:rows;
        }
        var a=await ReadRows(audits);var b=await ReadRows(resolutions);var n=await ReadRows(attempts);
        var o=await ReadRows(outcomes);var c=await ReadRows(reconciliations);var s=await ReadRows(successes);
        if(a==null||b==null||n==null||o==null||c==null||s==null)return true;
        var paired=new HashSet<long>();var keys=new HashSet<string>(StringComparer.Ordinal);bool pendingFound=false;
        foreach(var row in a)
        {
            var parsed=Read(row);
            if(parsed==null||!keys.Add(row.RequestId))return true;
            var h=parsed.Value.Header;
            var prep=await PreparationAsync(db,h,ct);if(prep==null)return true;
            var key=ResolutionKey(h.LibraryId,h.DraftId,h.ItemId,h.FileId,Guid.ParseExact(h.IntentRequestId,"N"));
            var matches=b.Where(r=>r.RequestId==key).ToArray();
            var at=n.Where(r=>r.RequestId==NativeAttemptKey(h)).ToArray();
            var outcome=o.Where(r=>r.RequestId==NativeOutcomeKey(h)).ToArray();
            var reconcile=c.Where(r=>r.RequestId==RejectedReconciliationKey(h)).ToArray();
            var success=s.Where(r=>r.RequestId==SuccessfulReconciliationKey(h)).ToArray();
            if(matches.Length>1||at.Length>1||outcome.Length>1||reconcile.Length>1||success.Length>1||reconcile.Length+success.Length>1)return true;
            if(matches.Length==1)
            {
                if(at.Length!=0||outcome.Length!=0||reconcile.Length!=0||success.Length!=0||!paired.Add(matches[0].Id)||ReadResolution(matches[0],row)==null)return true;
                continue;
            }
            if(at.Length==1&&(!paired.Add(at[0].Id)||ReadNativeAttempt(at[0],row)==null))return true;
            if(outcome.Length==1&&(at.Length!=1||!paired.Add(outcome[0].Id)||ReadNativeOutcome(outcome[0],at[0],row)==null))return true;
            if(reconcile.Length==1)
            {
                if(at.Length!=1||outcome.Length!=1||!paired.Add(reconcile[0].Id)||
                    ReadRejectedReconciliation(reconcile[0],outcome[0],at[0],row)==null)return true;
                continue;
            }
            if(success.Length==1)
            {
                if(at.Length!=1||outcome.Length!=1||!paired.Add(success[0].Id)||
                    ReadSuccessfulReconciliation(success[0],outcome[0],at[0],row)?.Header is not { } bound||
                    !await SuccessfulRebindRetainedAsync(db,bound,h,prep,ct))return true;
                continue;
            }
            if(row.RequestId!=allowPending||pendingFound)return true;
            bool allowed=kind switch
            {
                PendingKind.Unattempted=>at.Length==0&&outcome.Length==0,
                PendingKind.AttemptOnly=>at.Length==1&&outcome.Length==0,
                PendingKind.Rejected=>at.Length==1&&outcome.Length==1&&
                    ReadNativeOutcome(outcome[0],at[0],row)?.Header is {Observation:"fixture_rejected",NativeCalled:false},
                PendingKind.Succeeded=>at.Length==1&&outcome.Length==1&&
                    ReadNativeOutcome(outcome[0],at[0],row)?.Header is {Observation:"fixture_renamed",NativeCalled:true},
                _=>false
            };
            if(!allowed)return true;
            pendingFound=true;
        }
        return paired.Count!=b.Length+n.Length+o.Length+c.Length+s.Length||allowPending!=null&&!pendingFound;
    }
}