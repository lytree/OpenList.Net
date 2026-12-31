using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Services;

// Append-only quarantine record. No member of this ledger is an execution
// token, and no worker consumes it. Its long reserved key cannot collide
// with existing client-supplied <=100-character or GUID request IDs.
public static partial class AdditionalRenameExecutionLedger
{
    public const string Prefix="openlist.media.internal.additional-root.rename-execution-quarantine.audit.v1:";
    public const string Marker="additional-rename-execution-quarantine-v1";
    public const int MaxRows=4096, MaxRecordChars=16384;
    public const int MinimumKeyChars=117; // 77-character reserved prefix + four positive IDs with colons + 32-character GUID.
    public static IQueryable<MediaDecision> ReservedRows(OpenListDbContext db)=>db.Set<MediaDecision>().AsNoTracking()
        .Where(r=>r.RequestId.Length>=MinimumKeyChars&&r.RequestId.StartsWith(Prefix));
    public sealed record Header(string Marker,long OwnerId,long LibraryId,long DraftId,long ItemId,long FileId,
        long PreparedRowId,string IntentRequestId,string ExecutionRequestId,string TicketDigest,string PreparedInputDigest,
        string PreparedResultDigest,string ProofDigest,string PreviousGeneration,string QuarantineGeneration,
        long ExpectedRevision,long ExpectedFileRevision,string ReservationIdentity,long ReservationVersion,DateTimeOffset RecordedAt);
    public sealed record Receipt(long LibraryId,long DraftId,long ItemId,long FileId,string IntentRequestId,string ExecutionRequestId,
        string State,string InitialState,DateTimeOffset RecordedAt,bool NativeAttempted,bool SourceFilesUnchanged,bool WriteGrant,bool RequiresManualReview);

    public static string LibraryPrefix(long id)=>FormattableString.Invariant($"{Prefix}{id}:");
    public static string RootPrefix(long id,long draftId)=>FormattableString.Invariant($"{LibraryPrefix(id)}{draftId}:");
    public static string Key(long id,long draftId,long itemId,long fileId,Guid intent)=>
        FormattableString.Invariant($"{RootPrefix(id,draftId)}{itemId}:{fileId}:{intent:N}");
    public static string PreparationKey(long id,long draftId,long itemId,long fileId,Guid intent)=>
        FormattableString.Invariant($"additional-rename:{id}:{draftId}:{itemId}:{fileId}:{intent:N}");
    public static string Digest(string text)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static bool GuidN(string? value)=>Guid.TryParseExact(value,"N",out var id)&&id!=Guid.Empty&&value==id.ToString("N");
    private static bool DigestValid(string? value)=>value is {Length:64}&&value.All(Uri.IsHexDigit)&&value==value.ToUpperInvariant();
    private static bool Bounded(string? text)=>text is {Length:>0 and <=MaxRecordChars};
    public static Receipt CreateReceipt(Header h)=>new(h.LibraryId,h.DraftId,h.ItemId,h.FileId,h.IntentRequestId,h.ExecutionRequestId,
        "review_required","attempting",h.RecordedAt,false,true,false,true);
    public static async Task<bool> BlocksRootAsync(OpenListDbContext db,long id,long draftId,CancellationToken ct)=>
        await NativeBoundaryExistsAsync(db,id,draftId,ct)||await BlocksScopeAsync(db,RootPrefix(id,draftId),ResolutionRootPrefix(id,draftId),ct);
    public static async Task<bool> BlocksLibraryAsync(OpenListDbContext db,long id,CancellationToken ct)=>
        await NativeBoundaryExistsAsync(db,id,null,ct)||await BlocksScopeAsync(db,LibraryPrefix(id),ResolutionLibraryPrefix(id),ct);

    public static (Header Header,Receipt Receipt)? Read(MediaDecision row)
    {
        if(row.Id<=0||row.RequestId is not {Length:>=MinimumKeyChars}||!Bounded(row.Input)||!Bounded(row.Result))return null;
        try
        {
            var h=JsonSerializer.Deserialize<Header>(row.Input);
            if(h==null||h.Marker!=Marker||h.OwnerId<=0||row.UserId!=h.OwnerId||h.LibraryId<=0||h.DraftId<=0||h.ItemId<=0||h.FileId<=0||
                h.PreparedRowId<=0||!GuidN(h.IntentRequestId)||!GuidN(h.ExecutionRequestId)||!GuidN(h.PreviousGeneration)||
                !GuidN(h.QuarantineGeneration)||h.PreviousGeneration==h.QuarantineGeneration||!GuidN(h.ReservationIdentity)||
                h.ReservationVersion<=0||h.ExpectedRevision<0||h.ExpectedFileRevision<0||h.RecordedAt<=DateTimeOffset.UnixEpoch||
                h.RecordedAt.Offset!=TimeSpan.Zero||!DigestValid(h.TicketDigest)||!DigestValid(h.PreparedInputDigest)||
                !DigestValid(h.PreparedResultDigest)||!DigestValid(h.ProofDigest)||
                row.RequestId!=Key(h.LibraryId,h.DraftId,h.ItemId,h.FileId,Guid.ParseExact(h.IntentRequestId,"N"))||
                JsonSerializer.Serialize(h)!=row.Input)return null;
            var receipt=CreateReceipt(h);
            // Exact canonical JSON, including all negative authorization bits.
            return JsonSerializer.Serialize(receipt)==row.Result?(h,receipt):null;
        }
        catch(Exception ex) when(ex is JsonException or ArgumentException){return null;}
    }

    public static async Task<MediaDecision?> PreparationAsync(OpenListDbContext db,Header h,CancellationToken ct)
    {
        var key=PreparationKey(h.LibraryId,h.DraftId,h.ItemId,h.FileId,Guid.ParseExact(h.IntentRequestId,"N"));
        var row=await db.Set<MediaDecision>().AsNoTracking().SingleOrDefaultAsync(r=>r.Id==h.PreparedRowId&&r.UserId==h.OwnerId&&r.RequestId==key&&
            r.Input.Length<=MaxRecordChars&&r.Result.Length<=MaxRecordChars,ct);
        if(row==null||!Bounded(row.Input)||!Bounded(row.Result)||Digest(row.Input)!=h.PreparedInputDigest||Digest(row.Result)!=h.PreparedResultDigest)return null;
        try
        {
            using var input=JsonDocument.Parse(row.Input,new JsonDocumentOptions{MaxDepth=16});
            using var output=JsonDocument.Parse(row.Result,new JsonDocumentOptions{MaxDepth=16});
            var i=input.RootElement;var o=output.RootElement;var command=i.GetProperty("Command");var proof=i.GetProperty("Proof");
            bool valid=i.GetProperty("Marker").GetString()=="additional-rename-intent-v1"&&
                i.GetProperty("OwnerId").GetInt64()==h.OwnerId&&i.GetProperty("LibraryId").GetInt64()==h.LibraryId&&
                i.GetProperty("DraftId").GetInt64()==h.DraftId&&i.GetProperty("ItemId").GetInt64()==h.ItemId&&i.GetProperty("FileId").GetInt64()==h.FileId&&
                command.GetProperty("Generation").GetString()==h.PreviousGeneration&&command.GetProperty("ExpectedRevision").GetInt64()==h.ExpectedRevision&&
                command.GetProperty("ExpectedFileRevision").GetInt64()==h.ExpectedFileRevision&&Digest(proof.GetRawText())==h.ProofDigest&&
                proof.GetProperty("OldPath").ValueKind==JsonValueKind.String&&!string.IsNullOrEmpty(proof.GetProperty("OldPath").GetString())&&
                proof.GetProperty("NewPath").ValueKind==JsonValueKind.String&&!string.IsNullOrEmpty(proof.GetProperty("NewPath").GetString())&&
                o.GetProperty("State").GetString()=="prepared"&&o.GetProperty("RequestId").GetString()==h.IntentRequestId&&
                o.GetProperty("LibraryId").GetInt64()==h.LibraryId&&o.GetProperty("DraftId").GetInt64()==h.DraftId&&
                o.GetProperty("ItemId").GetInt64()==h.ItemId&&o.GetProperty("FileId").GetInt64()==h.FileId&&
                o.GetProperty("PreparedAt").GetDateTimeOffset()==i.GetProperty("PreparedAt").GetDateTimeOffset()&&
                i.GetProperty("PreparedAt").GetDateTimeOffset()<=h.RecordedAt&&
                o.GetProperty("SourceFilesUnchanged").GetBoolean()&&!o.GetProperty("WriteGrant").GetBoolean();
            return valid?row:null;
        }
        catch(Exception ex) when(ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException){return null;}
    }

    // No filesystem operation. Used after the quarantine transaction write
    // and after full restore to protect audit and original catalog identities.
    public static async Task<bool> QuarantineRetainedAsync(OpenListDbContext db,Header h,bool exactGeneration,CancellationToken ct)
    {
        var grant=await db.MediaRootPilots.AsNoTracking().SingleOrDefaultAsync(p=>p.LibraryId==h.LibraryId&&p.DraftId==h.DraftId,ct);
        if(grant==null||grant.OwnerId!=h.OwnerId||grant.Enabled||grant.CanonicalGeneration!=h.PreviousGeneration||
            !GuidN(grant.Generation)||grant.Generation==h.PreviousGeneration||exactGeneration&&grant.Generation!=h.QuarantineGeneration||
            grant.ReservationIdentity!=h.ReservationIdentity||grant.ReservationVersion!=h.ReservationVersion)return false;
        if(!await db.MediaLibraries.AsNoTracking().AnyAsync(l=>l.Id==h.LibraryId&&l.Private,ct)||
            !await db.MediaLibraryRootDrafts.AsNoTracking().AnyAsync(d=>d.Id==h.DraftId&&d.LibraryId==h.LibraryId&&
                d.ReservationIdentity==h.ReservationIdentity&&d.ReservationVersion==h.ReservationVersion,ct))return false;
        var prep=await PreparationAsync(db,h,ct);
        if(prep==null)return false;
        using var document=JsonDocument.Parse(prep.Input,new JsonDocumentOptions{MaxDepth=16});
        var proof=document.RootElement.GetProperty("Proof");
        var path=proof.GetProperty("OldPath").GetString();
        if(string.IsNullOrEmpty(path))return false;
        return await db.MediaItems.IgnoreQueryFilters().AsNoTracking().AnyAsync(i=>i.Id==h.ItemId&&i.LibraryId==h.LibraryId&&
            i.Revision==h.ExpectedRevision&&i.SourceRootDraftId==h.DraftId&&i.SourceRootGeneration==h.PreviousGeneration&&
            i.SourceRootIdentity==h.ReservationIdentity&&i.SourceRootVersion==h.ReservationVersion,ct)&&
            await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().AnyAsync(f=>f.Id==h.FileId&&f.ItemId==h.ItemId&&
                f.Path==path&&f.Revision==h.ExpectedFileRevision&&f.SourceRootDraftId==h.DraftId&&
                f.SourceRootGeneration==h.PreviousGeneration&&f.SourceRootIdentity==h.ReservationIdentity&&f.SourceRootVersion==h.ReservationVersion,ct);
    }
}
