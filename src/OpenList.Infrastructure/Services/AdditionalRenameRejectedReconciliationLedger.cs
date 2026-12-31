using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Services;

// A known, observed pre-native rejection can be reconciled separately.
// Missing, uncertain and successful native results are never discharged here.
public static partial class AdditionalRenameExecutionLedger
{
    public const string RejectedReconciliationPrefix="openlist.media.internal.additional-root.rename-native-rejection-reconciliation.audit.v1:";
    public const string RejectedReconciliationMarker="additional-rename-native-rejection-reconciliation-v1";
    public static readonly int RejectedReconciliationMinimumKeyChars=RejectedReconciliationPrefix.Length+8+32;
    public static IQueryable<MediaDecision> RejectedReconciliationRows(OpenListDbContext db)=>db.Set<MediaDecision>().AsNoTracking()
        .Where(r=>r.RequestId.Length>=RejectedReconciliationMinimumKeyChars&&r.RequestId.StartsWith(RejectedReconciliationPrefix));
    public static string RejectedReconciliationKey(Header h)=>
        FormattableString.Invariant($"{RejectedReconciliationPrefix}{h.LibraryId}:{h.DraftId}:{h.ItemId}:{h.FileId}:{h.IntentRequestId}");
    public sealed record RejectedReconciliationHeader(string Marker,long OwnerId,long LibraryId,long DraftId,long ItemId,long FileId,
        string IntentRequestId,string RequestId,string TicketDigest,long AuditRowId,string AuditInputDigest,string AuditResultDigest,
        long AttemptRowId,string AttemptInputDigest,string AttemptResultDigest,long OutcomeRowId,string OutcomeInputDigest,string OutcomeResultDigest,
        string PreparedInputDigest,string PreparedResultDigest,string ProofDigest,string ReviewDigest,string QuarantineGeneration,
        string DisabledGeneration,DateTimeOffset RecordedAt);
    public sealed record RejectedReconciliationReceipt(long LibraryId,long DraftId,long ItemId,long FileId,string IntentRequestId,string RequestId,
        string State,string Observation,DateTimeOffset RecordedAt,bool HistoricalAttemptRecorded,bool NativeCalled,bool SourceFilesUnchanged,
        bool WriteGrant,bool RequiresManualReview,bool PilotEnabled,bool RequiresFreshIndex);
    public static RejectedReconciliationReceipt CreateRejectedReconciliationReceipt(RejectedReconciliationHeader h)=>
        new(h.LibraryId,h.DraftId,h.ItemId,h.FileId,h.IntentRequestId,h.RequestId,"reconciled_rejected","fixture_rejected",
            h.RecordedAt,true,false,true,false,false,false,true);
    public static (RejectedReconciliationHeader Header,RejectedReconciliationReceipt Receipt)? ReadRejectedReconciliation(
        MediaDecision row,MediaDecision outcome,MediaDecision attempt,MediaDecision audit)
    {
        var original=Read(audit);var observed=ReadNativeOutcome(outcome,attempt,audit);
        if(original==null||observed==null||observed.Value.Header.Observation!="fixture_rejected"||observed.Value.Header.NativeCalled||
            row.Id<=0||row.RequestId.Length<RejectedReconciliationMinimumKeyChars||!Bounded(row.Input)||!Bounded(row.Result))return null;
        var a=original.Value.Header;
        try
        {
            var h=JsonSerializer.Deserialize<RejectedReconciliationHeader>(row.Input);
            if(h==null||h.Marker!=RejectedReconciliationMarker||h.OwnerId!=a.OwnerId||row.UserId!=a.OwnerId||
                h.LibraryId!=a.LibraryId||h.DraftId!=a.DraftId||h.ItemId!=a.ItemId||h.FileId!=a.FileId||h.IntentRequestId!=a.IntentRequestId||
                !GuidN(h.RequestId)||!DigestValid(h.TicketDigest)||h.AuditRowId!=audit.Id||
                h.AuditInputDigest!=Digest(audit.Input)||h.AuditResultDigest!=Digest(audit.Result)||
                h.AttemptRowId!=attempt.Id||h.AttemptInputDigest!=Digest(attempt.Input)||h.AttemptResultDigest!=Digest(attempt.Result)||
                h.OutcomeRowId!=outcome.Id||h.OutcomeInputDigest!=Digest(outcome.Input)||h.OutcomeResultDigest!=Digest(outcome.Result)||
                h.PreparedInputDigest!=a.PreparedInputDigest||h.PreparedResultDigest!=a.PreparedResultDigest||h.ProofDigest!=a.ProofDigest||
                !DigestValid(h.ReviewDigest)||!GuidN(h.QuarantineGeneration)||!GuidN(h.DisabledGeneration)||
                h.QuarantineGeneration==a.PreviousGeneration||h.DisabledGeneration==a.PreviousGeneration||
                h.QuarantineGeneration==h.DisabledGeneration||h.RecordedAt<observed.Value.Header.RecordedAt||h.RecordedAt.Offset!=TimeSpan.Zero||
                row.RequestId!=RejectedReconciliationKey(a)||JsonSerializer.Serialize(h)!=row.Input)return null;
            var receipt=CreateRejectedReconciliationReceipt(h);
            return JsonSerializer.Serialize(receipt)==row.Result?(h,receipt):null;
        }
        catch(Exception ex) when(ex is JsonException or ArgumentException){return null;}
    }

    public sealed record RejectedEvidence(MediaDecision Attempt,MediaDecision Outcome);
    public static async Task<RejectedEvidence?> RejectedEvidenceAsync(OpenListDbContext db,MediaDecision audit,CancellationToken ct)
    {
        var original=Read(audit);if(original==null)return null;var h=original.Value.Header;
        var aq=NativeAttemptRows(db).Where(r=>r.RequestId==NativeAttemptKey(h));
        var oq=NativeOutcomeRows(db).Where(r=>r.RequestId==NativeOutcomeKey(h));
        if(await aq.AnyAsync(r=>r.Input.Length>MaxRecordChars||r.Result.Length>MaxRecordChars,ct)||
            await oq.AnyAsync(r=>r.Input.Length>MaxRecordChars||r.Result.Length>MaxRecordChars,ct))return null;
        var a=await aq.Take(2).ToArrayAsync(ct);var o=await oq.Take(2).ToArrayAsync(ct);
        if(a.Length!=1||o.Length!=1||ReadNativeOutcome(o[0],a[0],audit)?.Header is not {Observation:"fixture_rejected",NativeCalled:false})return null;
        return new(a[0],o[0]);
    }
}