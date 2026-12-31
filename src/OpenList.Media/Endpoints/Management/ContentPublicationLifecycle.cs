using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Media.Endpoints;

internal sealed record PublicationLifecycleExpectation(long LibraryId,string PublicationId,long Revision,long Epoch,
    bool Active,bool Revoked,string ArchiveDigest,long OwnerId);

internal static partial class LibraryRootDraftEndpoints
{
    // Internal only: this is a deterministic transition, not an authorization
    // endpoint. The future confirm route must hold the maintenance/root write and
    // library leases, verify current account/source proof and persist atomically.
    internal static bool ApplyPublicationTransition(MediaContentPublicationState state,PublicationLifecycleExpectation expected,
        long actor,string action,bool verifiedActivation,DateTimeOffset now)
    {
        if(actor<=0||actor!=expected.OwnerId||state.LibraryId!=expected.LibraryId||state.LibraryId<=0||
            state.PublicationId!=expected.PublicationId||!Guid.TryParseExact(state.PublicationId,"N",out _)||
            state.Revision!=expected.Revision||state.Revision<=0||state.Epoch!=expected.Epoch||state.Epoch<=0||
            state.Epoch==long.MaxValue||state.Active!=expected.Active||state.Revoked!=expected.Revoked||
            state.ArchiveDigest!=expected.ArchiveDigest||state.ArchiveDigest.Length!=64||
            !state.ArchiveDigest.All(Uri.IsHexDigit)||state.Revoked)return false;
        switch(action)
        {
            case "activate" when !state.Active&&verifiedActivation: state.Active=true;break;
            case "disable" when state.Active: state.Active=false;break;
            case "revoke": state.Active=false;state.Revoked=true;break;
            default:return false;
        }
        state.Epoch++;state.UpdatedBy=actor;state.UpdatedAt=now;
        return true;
    }

    // Management-only verification of the sealed evidence against all serving
    // rows and manifests. This does not grant source access or replace a fresh
    // root/file proof. It deliberately ignores CreatedAt as authority; PG stores
    // a microsecond precision timestamp while the archive preserves .NET ticks.
    internal static async Task<bool> VerifyArchivedPublicationAsync(OpenListDbContext db,MediaContentPublication header,
        MediaContentPublicationState state,CancellationToken ct)
    {
        if(state.LibraryId!=header.LibraryId||state.PublicationId!=header.PublicationId||
            state.Revision!=header.Revision||header.OwnerId<=0||header.ItemCount<0||header.FileCount<0||
            header.ItemCount>ProjectionMaxItems||header.FileCount>RuntimeMaxFiles||
            (long)header.ItemCount+header.FileCount>RuntimeMaxRows)return false;
        var history=await db.MediaContentPublicationHistories.AsNoTracking()
            .SingleOrDefaultAsync(h=>h.LibraryId==header.LibraryId&&h.Revision==header.Revision,ct);
        if(history==null||history.PublicationId!=header.PublicationId||history.OwnerId!=header.OwnerId||
            history.PublicationDigest!=header.EvidenceDigest||history.ArchiveDigest!=state.ArchiveDigest||
            history.ArchiveDigest.Length!=64||Encoding.UTF8.GetByteCount(history.ArchiveJson)>32*1024*1024||
            Digest(history.ArchiveJson)!=history.ArchiveDigest)return false;
        try
        {
            using var document=JsonDocument.Parse(history.ArchiveJson,new JsonDocumentOptions{MaxDepth=32});
            var archive=document.RootElement;
            string[] names=["header","rows","artwork","sidecars","persons","sprites","transport","large"];
            if(archive.ValueKind!=JsonValueKind.Object||
                !archive.EnumerateObject().Select(p=>p.Name).Order(StringComparer.Ordinal)
                    .SequenceEqual(names.Order(StringComparer.Ordinal)))return false;
            var frozenHeader=archive.GetProperty("header").Deserialize<MediaContentPublication>();
            var frozenRows=archive.GetProperty("rows").Deserialize<MediaContentPublishedRow[]>();
            var count=header.ItemCount+header.FileCount;
            if(frozenHeader==null||frozenRows==null||frozenRows.Length!=count||
                frozenHeader.EvidenceDigest!=header.EvidenceDigest||
                PublicationDigest(frozenHeader,frozenRows)!=header.EvidenceDigest)return false;
            var rows=await db.MediaContentPublishedRows.AsNoTracking().Where(r=>r.LibraryId==header.LibraryId)
                .OrderBy(r=>r.ItemId).ThenBy(r=>r.FileId).Take(count+1).ToArrayAsync(ct);
            if(rows.Length!=count||rows.Count(r=>r.FileId==0)!=header.ItemCount||
                PublicationDigest(header,rows)!=header.EvidenceDigest)return false;
            var id=header.LibraryId;
            return MatchManifest(archive,"artwork",await db.MediaContentArtworkManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==id,ct))&&
                MatchManifest(archive,"sidecars",await db.MediaContentSidecarManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==id,ct))&&
                MatchManifest(archive,"persons",await db.MediaContentPersonArtworkManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==id,ct))&&
                MatchManifest(archive,"sprites",await db.MediaContentSpriteManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==id,ct))&&
                MatchManifest(archive,"transport",await db.MediaContentTransportManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==id,ct))&&
                MatchManifest(archive,"large",await db.MediaContentLargePlaybackManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==id,ct));
        }
        catch(JsonException){return false;}
        catch(InvalidOperationException){return false;}
    }

    private static bool MatchManifest<T>(JsonElement archive,string name,T? current) where T:class
        =>JsonElement.DeepEquals(archive.GetProperty(name),JsonSerializer.SerializeToElement(current));
}
