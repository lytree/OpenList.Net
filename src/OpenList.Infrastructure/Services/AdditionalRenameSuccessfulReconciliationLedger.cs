using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Services;

// A known synthetic NTFS success may be reconciled with a verified catalog rebind.
// This receipt never authorizes native I/O or reactivates the previous generation.
public static partial class AdditionalRenameExecutionLedger
{
    public const string SuccessfulReconciliationPrefix="openlist.media.internal.additional-root.rename-native-success-reconciliation.audit.v1:";
    public const string SuccessfulReconciliationMarker="additional-rename-native-success-reconciliation-v1";
    public static readonly int SuccessfulReconciliationMinimumKeyChars=SuccessfulReconciliationPrefix.Length+8+32;
    public static IQueryable<MediaDecision> SuccessfulReconciliationRows(OpenListDbContext db)=>db.Set<MediaDecision>().AsNoTracking()
        .Where(r=>r.RequestId.Length>=SuccessfulReconciliationMinimumKeyChars&&r.RequestId.StartsWith(SuccessfulReconciliationPrefix));
    public static string SuccessfulReconciliationKey(Header h)=>
        FormattableString.Invariant($"{SuccessfulReconciliationPrefix}{h.LibraryId}:{h.DraftId}:{h.ItemId}:{h.FileId}:{h.IntentRequestId}");
    public sealed record SuccessfulReconciliationHeader(string Marker,long OwnerId,long LibraryId,long DraftId,long ItemId,long FileId,
        string IntentRequestId,string RequestId,string TicketDigest,long AuditRowId,string AuditInputDigest,string AuditResultDigest,
        long AttemptRowId,string AttemptInputDigest,string AttemptResultDigest,long OutcomeRowId,string OutcomeInputDigest,string OutcomeResultDigest,
        string PreparedInputDigest,string PreparedResultDigest,string ProofDigest,string ReviewDigest,string QuarantineGeneration,
        string DisabledGeneration,long PreviousFileRevision,long ReboundFileRevision,string TargetNativeDigest,
        string OldPathDigest,string NewPathDigest,DateTimeOffset RecordedAt);
    public sealed record SuccessfulReconciliationReceipt(long LibraryId,long DraftId,long ItemId,long FileId,string IntentRequestId,string RequestId,
        string State,string Observation,DateTimeOffset RecordedAt,bool HistoricalAttemptRecorded,bool NativeCalled,bool CatalogRebound,
        bool WriteGrant,bool RequiresManualReview,bool PilotEnabled,bool RequiresFreshIndex);
    public static SuccessfulReconciliationReceipt CreateSuccessfulReconciliationReceipt(SuccessfulReconciliationHeader h)=>
        new(h.LibraryId,h.DraftId,h.ItemId,h.FileId,h.IntentRequestId,h.RequestId,"reconciled_renamed","fixture_renamed",
            h.RecordedAt,true,true,true,false,false,false,true);
    public static (SuccessfulReconciliationHeader Header,SuccessfulReconciliationReceipt Receipt)? ReadSuccessfulReconciliation(
        MediaDecision row,MediaDecision outcome,MediaDecision attempt,MediaDecision audit)
    {
        var original=Read(audit);var observed=ReadNativeOutcome(outcome,attempt,audit);
        if(original==null||observed==null||observed.Value.Header.Observation!="fixture_renamed"||!observed.Value.Header.NativeCalled||
            row.Id<=0||row.RequestId.Length<SuccessfulReconciliationMinimumKeyChars||!Bounded(row.Input)||!Bounded(row.Result))return null;
        var a=original.Value.Header;
        try
        {
            var h=JsonSerializer.Deserialize<SuccessfulReconciliationHeader>(row.Input);
            if(h==null||h.Marker!=SuccessfulReconciliationMarker||h.OwnerId!=a.OwnerId||row.UserId!=a.OwnerId||
                h.LibraryId!=a.LibraryId||h.DraftId!=a.DraftId||h.ItemId!=a.ItemId||h.FileId!=a.FileId||h.IntentRequestId!=a.IntentRequestId||
                !GuidN(h.RequestId)||!DigestValid(h.TicketDigest)||h.AuditRowId!=audit.Id||
                h.AuditInputDigest!=Digest(audit.Input)||h.AuditResultDigest!=Digest(audit.Result)||
                h.AttemptRowId!=attempt.Id||h.AttemptInputDigest!=Digest(attempt.Input)||h.AttemptResultDigest!=Digest(attempt.Result)||
                h.OutcomeRowId!=outcome.Id||h.OutcomeInputDigest!=Digest(outcome.Input)||h.OutcomeResultDigest!=Digest(outcome.Result)||
                h.PreparedInputDigest!=a.PreparedInputDigest||h.PreparedResultDigest!=a.PreparedResultDigest||h.ProofDigest!=a.ProofDigest||
                !DigestValid(h.ReviewDigest)||h.PreviousFileRevision!=a.ExpectedFileRevision||h.PreviousFileRevision==long.MaxValue||
                h.ReboundFileRevision!=h.PreviousFileRevision+1||!DigestValid(h.TargetNativeDigest)||h.TargetNativeDigest!=observed.Value.Header.NativeVersionDigest||
                !DigestValid(h.OldPathDigest)||!DigestValid(h.NewPathDigest)||h.OldPathDigest==h.NewPathDigest||
                !GuidN(h.QuarantineGeneration)||!GuidN(h.DisabledGeneration)||
                h.QuarantineGeneration==a.PreviousGeneration||h.DisabledGeneration==a.PreviousGeneration||
                h.QuarantineGeneration==h.DisabledGeneration||h.RecordedAt<observed.Value.Header.RecordedAt||h.RecordedAt.Offset!=TimeSpan.Zero||
                row.RequestId!=SuccessfulReconciliationKey(a)||JsonSerializer.Serialize(h)!=row.Input)return null;
            var receipt=CreateSuccessfulReconciliationReceipt(h);
            return JsonSerializer.Serialize(receipt)==row.Result?(h,receipt):null;
        }
        catch(Exception ex) when(ex is JsonException or ArgumentException){return null;}
    }

    public static bool SuccessfulReconciliationBindsPreparation(SuccessfulReconciliationHeader h,MediaDecision prep)
    {
        try
        {
            using var doc=JsonDocument.Parse(prep.Input,new JsonDocumentOptions{MaxDepth=16});
            var proof=doc.RootElement.GetProperty("Proof");var old=proof.GetProperty("OldPath").GetString();var target=proof.GetProperty("NewPath").GetString();
            return !string.IsNullOrEmpty(old)&&!string.IsNullOrEmpty(target)&&old.LastIndexOf('/')>0&&
                target.LastIndexOf('/')==old.LastIndexOf('/')&&old[..old.LastIndexOf('/')]==target[..target.LastIndexOf('/')]&&
                proof.TryGetProperty("Size",out var size)&&size.ValueKind==JsonValueKind.Number&&size.TryGetInt64(out long bytes)&&bytes>0&&
                proof.TryGetProperty("Stamp",out var stamp)&&stamp.ValueKind==JsonValueKind.Number&&stamp.TryGetInt64(out long ticks)&&
                ticks>=DateTime.MinValue.Ticks&&ticks<=DateTime.MaxValue.Ticks&&h.OldPathDigest==Digest(old)&&h.NewPathDigest==Digest(target);
        }
        catch(Exception ex) when(ex is JsonException or InvalidOperationException or KeyNotFoundException){return false;}
    }
    // Completed history may outlive a later fresh catalog or explicit
    // release. Until that happens, a retained original-generation catalog
    // must show the exact database rebind, not the old vanished path.
    public static async Task<bool> SuccessfulRebindRetainedAsync(OpenListDbContext db,SuccessfulReconciliationHeader h,
        Header original,MediaDecision prep,CancellationToken ct)
    {
        if(!SuccessfulReconciliationBindsPreparation(h,prep))return false;
        var grant=await db.MediaRootPilots.AsNoTracking().SingleOrDefaultAsync(p=>p.LibraryId==h.LibraryId&&p.DraftId==h.DraftId,ct);
        if(grant==null)return true;
        if(grant.Generation==original.PreviousGeneration)return false;
        if(grant.CanonicalGeneration!=original.PreviousGeneration)return true;
        if(grant.OwnerId!=h.OwnerId||grant.ReservationIdentity!=original.ReservationIdentity||grant.ReservationVersion!=original.ReservationVersion)return false;
        using var doc=JsonDocument.Parse(prep.Input,new JsonDocumentOptions{MaxDepth=16});
        var proof=doc.RootElement.GetProperty("Proof");var old=proof.GetProperty("OldPath").GetString()!;var target=proof.GetProperty("NewPath").GetString()!;
        var slash=old.LastIndexOf('/');if(slash<=0)return false;var parent=old[..slash];var size=proof.GetProperty("Size").GetInt64();
        var oldKey=old.ToUpperInvariant();var targetKey=target.ToUpperInvariant();
        if(!await db.MediaItems.IgnoreQueryFilters().AsNoTracking().AnyAsync(i=>i.Id==h.ItemId&&i.LibraryId==h.LibraryId&&
            i.Revision==original.ExpectedRevision&&i.DirectoryPath==parent&&i.SourceRootDraftId==h.DraftId&&
            i.SourceRootGeneration==original.PreviousGeneration&&i.SourceRootIdentity==original.ReservationIdentity&&i.SourceRootVersion==original.ReservationVersion,ct)||
            !await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().AnyAsync(f=>f.Id==h.FileId&&f.ItemId==h.ItemId&&f.Path==target&&f.Revision==h.ReboundFileRevision&&f.Size==size&&f.Availability==MediaAvailability.Available&&
            f.SourceRootDraftId==h.DraftId&&f.SourceRootGeneration==original.PreviousGeneration&&f.SourceRootIdentity==original.ReservationIdentity&&
            f.SourceRootVersion==original.ReservationVersion,ct)||
            await db.MediaFiles.IgnoreQueryFilters().AnyAsync(f=>f.Id!=h.FileId&&(f.Path.ToUpper()==oldKey||f.Path.ToUpper()==targetKey),ct))return false;
        // The index is exact at confirmation. A later independent fresh
        // index may legitimately change its contents before canonicalization.
        if(grant.Generation!=h.DisabledGeneration)return true;
        if(grant.Enabled||grant.FileCount!=1||grant.Bytes!=size)return false;
        var root=await db.MediaLibraryRootDrafts.AsNoTracking().Where(d=>d.LibraryId==h.LibraryId&&d.Id==h.DraftId&&
            d.ReservationIdentity==original.ReservationIdentity&&d.ReservationVersion==original.ReservationVersion).Select(d=>d.Path).SingleOrDefaultAsync(ct);
        if(string.IsNullOrEmpty(root)||!target.StartsWith(root+"/",StringComparison.Ordinal))return false;
        var relative=target[(root.Length+1)..];
        var entries=await db.MediaRootPilotFiles.AsNoTracking().Where(e=>e.DraftId==h.DraftId).Take(2).ToArrayAsync(ct);
        return entries.Length==1&&entries[0].Ordinal==1&&entries[0].RelativePath==relative&&
            entries[0].Size==proof.GetProperty("Size").GetInt64()&&entries[0].ModifiedUtcTicks==proof.GetProperty("Stamp").GetInt64();
    }
    public sealed record SuccessfulEvidence(MediaDecision Attempt,MediaDecision Outcome);
    public static async Task<SuccessfulEvidence?> SuccessfulEvidenceAsync(OpenListDbContext db,MediaDecision audit,CancellationToken ct)
    {
        var original=Read(audit);if(original==null)return null;var h=original.Value.Header;
        var aq=NativeAttemptRows(db).Where(r=>r.RequestId==NativeAttemptKey(h));
        var oq=NativeOutcomeRows(db).Where(r=>r.RequestId==NativeOutcomeKey(h));
        if(await aq.AnyAsync(r=>r.Input.Length>MaxRecordChars||r.Result.Length>MaxRecordChars,ct)||
            await oq.AnyAsync(r=>r.Input.Length>MaxRecordChars||r.Result.Length>MaxRecordChars,ct))return null;
        var a=await aq.Take(2).ToArrayAsync(ct);var o=await oq.Take(2).ToArrayAsync(ct);
        if(a.Length!=1||o.Length!=1||ReadNativeOutcome(o[0],a[0],audit)?.Header is not {Observation:"fixture_renamed",NativeCalled:true})return null;
        return new(a[0],o[0]);
    }
}