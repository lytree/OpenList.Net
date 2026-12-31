using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Services;

// An irreversible quarantine boundary, not a resumable command. A durable
// marker means "may have been attempted", even if there is no outcome row.
public static partial class AdditionalRenameExecutionLedger
{
    public const string NativeAttemptPrefix="openlist.media.internal.additional-root.rename-native-attempt.audit.v1:";
    public const string NativeOutcomePrefix="openlist.media.internal.additional-root.rename-native-outcome.audit.v1:";
    public const string NativeAttemptMarker="additional-rename-native-attempt-boundary-v1";
    public const string NativeOutcomeMarker="additional-rename-native-observation-v1";
    public static readonly int NativeAttemptMinimumKeyChars=NativeAttemptPrefix.Length+8+32;
    public static readonly int NativeOutcomeMinimumKeyChars=NativeOutcomePrefix.Length+8+32;
    public static IQueryable<MediaDecision> NativeAttemptRows(OpenListDbContext db)=>db.Set<MediaDecision>().AsNoTracking()
        .Where(r=>r.RequestId.Length>=NativeAttemptMinimumKeyChars&&r.RequestId.StartsWith(NativeAttemptPrefix));
    public static IQueryable<MediaDecision> NativeOutcomeRows(OpenListDbContext db)=>db.Set<MediaDecision>().AsNoTracking()
        .Where(r=>r.RequestId.Length>=NativeOutcomeMinimumKeyChars&&r.RequestId.StartsWith(NativeOutcomePrefix));
    public static string NativeAttemptKey(Header h)=>
        FormattableString.Invariant($"{NativeAttemptPrefix}{h.LibraryId}:{h.DraftId}:{h.ItemId}:{h.FileId}:{h.IntentRequestId}");
    public static string NativeOutcomeKey(Header h)=>
        FormattableString.Invariant($"{NativeOutcomePrefix}{h.LibraryId}:{h.DraftId}:{h.ItemId}:{h.FileId}:{h.IntentRequestId}");
    public static async Task<bool> NativeBoundaryExistsAsync(OpenListDbContext db,long id,long? draftId,CancellationToken ct)
    {
        string suffix=draftId.HasValue?FormattableString.Invariant($"{id}:{draftId.Value}:"):FormattableString.Invariant($"{id}:");
        string attempt=NativeAttemptPrefix+suffix,outcome=NativeOutcomePrefix+suffix;
        return await NativeAttemptRows(db).AnyAsync(r=>r.RequestId.StartsWith(attempt),ct)||
            await NativeOutcomeRows(db).AnyAsync(r=>r.RequestId.StartsWith(outcome),ct);
    }
    public sealed record NativeAttemptHeader(string Marker,long OwnerId,long LibraryId,long DraftId,long ItemId,long FileId,
        string IntentRequestId,string RequestId,string TicketDigest,long AuditRowId,string AuditInputDigest,string AuditResultDigest,
        string PreparedInputDigest,string PreparedResultDigest,string ProofDigest,string ReviewDigest,string QuarantineGeneration,
        string FixtureMode,DateTimeOffset RecordedAt);
    public sealed record NativeAttemptReceipt(long LibraryId,long DraftId,long ItemId,long FileId,string IntentRequestId,string RequestId,
        string State,DateTimeOffset RecordedAt,bool MayHaveAttempted,bool RequiresManualReview,bool WriteGrant,bool PilotEnabled);
    public sealed record NativeOutcomeHeader(string Marker,long OwnerId,long AttemptRowId,string AttemptInputDigest,string AttemptResultDigest,
        string Observation,bool NativeCalled,int? NativeError,int? NativeStatus,string? NativeVersionDigest,DateTimeOffset RecordedAt);
    public sealed record NativeOutcomeReceipt(long LibraryId,long DraftId,long ItemId,long FileId,string IntentRequestId,
        string State,string Observation,bool NativeCalled,DateTimeOffset RecordedAt,bool RequiresManualReview,bool WriteGrant,bool PilotEnabled);
    public static NativeAttemptReceipt CreateNativeAttemptReceipt(NativeAttemptHeader h)=>new(h.LibraryId,h.DraftId,h.ItemId,h.FileId,
        h.IntentRequestId,h.RequestId,"review_required",h.RecordedAt,true,true,false,false);
    public static NativeOutcomeReceipt CreateNativeOutcomeReceipt(NativeOutcomeHeader h,NativeAttemptHeader a)=>
        new(a.LibraryId,a.DraftId,a.ItemId,a.FileId,a.IntentRequestId,"review_required",h.Observation,h.NativeCalled,h.RecordedAt,true,false,false);

    public static (NativeAttemptHeader Header,NativeAttemptReceipt Receipt)? ReadNativeAttempt(MediaDecision row,MediaDecision audit)
    {
        var original=Read(audit);
        if(original==null||original.Value.Receipt.NativeAttempted||original.Value.Receipt.WriteGrant||row.Id<=0||
            row.RequestId.Length<NativeAttemptMinimumKeyChars||!Bounded(row.Input)||!Bounded(row.Result))return null;
        var a=original.Value.Header;
        try
        {
            var h=JsonSerializer.Deserialize<NativeAttemptHeader>(row.Input);
            if(h==null||h.Marker!=NativeAttemptMarker||h.OwnerId!=a.OwnerId||row.UserId!=a.OwnerId||
                h.LibraryId!=a.LibraryId||h.DraftId!=a.DraftId||h.ItemId!=a.ItemId||h.FileId!=a.FileId||h.IntentRequestId!=a.IntentRequestId||
                !GuidN(h.RequestId)||!DigestValid(h.TicketDigest)||h.AuditRowId!=audit.Id||h.AuditInputDigest!=Digest(audit.Input)||
                h.AuditResultDigest!=Digest(audit.Result)||h.PreparedInputDigest!=a.PreparedInputDigest||
                h.PreparedResultDigest!=a.PreparedResultDigest||h.ProofDigest!=a.ProofDigest||!DigestValid(h.ReviewDigest)||
                !GuidN(h.QuarantineGeneration)||h.QuarantineGeneration==a.PreviousGeneration||
                h.FixtureMode is not ("synthetic_mock" or "synthetic_ntfs")||h.RecordedAt<a.RecordedAt||h.RecordedAt.Offset!=TimeSpan.Zero||
                row.RequestId!=NativeAttemptKey(a)||JsonSerializer.Serialize(h)!=row.Input)return null;
            var receipt=CreateNativeAttemptReceipt(h);
            return JsonSerializer.Serialize(receipt)==row.Result?(h,receipt):null;
        }
        catch(Exception ex) when(ex is JsonException or ArgumentException){return null;}
    }

    public static (NativeOutcomeHeader Header,NativeOutcomeReceipt Receipt)? ReadNativeOutcome(MediaDecision row,MediaDecision attempt,MediaDecision audit)
    {
        var recorded=ReadNativeAttempt(attempt,audit);
        if(recorded==null||row.Id<=0||row.RequestId.Length<NativeOutcomeMinimumKeyChars||!Bounded(row.Input)||!Bounded(row.Result))return null;
        var a=recorded.Value.Header;
        var original=Read(audit)!.Value.Header;
        try
        {
            var h=JsonSerializer.Deserialize<NativeOutcomeHeader>(row.Input);
            if(h==null||h.Marker!=NativeOutcomeMarker||h.OwnerId!=a.OwnerId||row.UserId!=a.OwnerId||
                h.AttemptRowId!=attempt.Id||h.AttemptInputDigest!=Digest(attempt.Input)||h.AttemptResultDigest!=Digest(attempt.Result)||
                h.RecordedAt<a.RecordedAt||h.RecordedAt.Offset!=TimeSpan.Zero||
                h.Observation is not ("fixture_renamed" or "fixture_rejected" or "fixture_uncertain")||
                h.Observation=="fixture_renamed"&&(!h.NativeCalled||h.NativeError!=0||h.NativeStatus!=0||!DigestValid(h.NativeVersionDigest)||
                    a.FixtureMode!="synthetic_ntfs")||
                h.Observation=="fixture_rejected"&&(h.NativeCalled||h.NativeError!=null||h.NativeStatus!=null||h.NativeVersionDigest!=null)||
                h.Observation=="fixture_uncertain"&&h.NativeVersionDigest!=null||
                row.RequestId!=NativeOutcomeKey(original)||JsonSerializer.Serialize(h)!=row.Input)return null;
            var receipt=CreateNativeOutcomeReceipt(h,a);
            return JsonSerializer.Serialize(receipt)==row.Result?(h,receipt):null;
        }
        catch(Exception ex) when(ex is JsonException or ArgumentException){return null;}
    }
}
