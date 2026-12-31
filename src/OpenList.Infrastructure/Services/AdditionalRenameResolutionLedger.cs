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

    // Every reserved row must belong to exactly one original audit. Unknown,
    // duplicate, orphaned or damaged resolutions cannot clear a review block.
    public static async Task<bool> SolePendingAsync(OpenListDbContext db,Header h,CancellationToken ct)=>
        !await NativeBoundaryExistsAsync(db,h.LibraryId,h.DraftId,ct)&&
        !await BlocksScopeAsync(db,RootPrefix(h.LibraryId,h.DraftId),ResolutionRootPrefix(h.LibraryId,h.DraftId),ct,
            Key(h.LibraryId,h.DraftId,h.ItemId,h.FileId,Guid.ParseExact(h.IntentRequestId,"N")));

    private static async Task<bool> BlocksScopeAsync(OpenListDbContext db,string auditPrefix,string resolutionPrefix,CancellationToken ct,string? allowPending=null)
    {
        var audits=ReservedRows(db).Where(r=>r.RequestId.StartsWith(auditPrefix));
        var resolutions=ResolutionRows(db).Where(r=>r.RequestId.StartsWith(resolutionPrefix));
        if(await audits.AnyAsync(r=>r.Input.Length>MaxRecordChars||r.Result.Length>MaxRecordChars,ct)||
            await resolutions.AnyAsync(r=>r.Input.Length>MaxRecordChars||r.Result.Length>MaxRecordChars,ct))return true;
        var a=await audits.Take(MaxRows+1).ToArrayAsync(ct);
        var b=await resolutions.Take(MaxRows+1).ToArrayAsync(ct);
        if(a.Length>MaxRows||b.Length>MaxRows||a.Length!=b.Length+(allowPending==null?0:1))return true;
        var paired=new HashSet<long>();var keys=new HashSet<string>(StringComparer.Ordinal);bool pendingFound=false;
        foreach(var row in a)
        {
            var parsed=Read(row);
            if(parsed==null||!keys.Add(row.RequestId))return true;
            var h=parsed.Value.Header;
            var key=ResolutionKey(h.LibraryId,h.DraftId,h.ItemId,h.FileId,Guid.ParseExact(h.IntentRequestId,"N"));
            var matches=b.Where(r=>r.RequestId==key).ToArray();
            if(row.RequestId==allowPending&&matches.Length==0&&!pendingFound){pendingFound=true;continue;}
            if(matches.Length!=1||!paired.Add(matches[0].Id)||ReadResolution(matches[0],row)==null||
                await PreparationAsync(db,h,ct)==null)return true;
        }
        return paired.Count!=b.Length||allowPending!=null&&!pendingFound;
    }
}
