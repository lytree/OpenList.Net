using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Media.Endpoints;

internal static partial class LibraryRootDraftEndpoints
{
    // Current source proof is separate from sealed evidence. An old publication
    // may be reactivated only if its actual indexed set and root evidence remain
    // exact, even if an editable candidate/draft has since changed.
    private static async Task<string?> CaptureLifecycleActivationSourceAsync(OpenListDbContext db,MountService mount,
        MediaContentPublication header,MediaContentPublicationState state,CancellationToken ct)
    {
        if(!await VerifyArchivedPublicationAsync(db,header,state,ct))return null;
        var context=await GradeContextAsync(header.LibraryId,header.OwnerId,db,mount,ct);
        if(context==null||context.Incomplete||context.Library.RootIdentity!=header.PrimaryIdentity||
            context.Library.RootVersion!=header.PrimaryVersion||GradeProofDigest(context)!=header.SourceProof)return null;
        var id=header.LibraryId;
        var rows=await db.MediaContentPublishedRows.AsNoTracking().Where(r=>r.LibraryId==id)
            .OrderBy(r=>r.ItemId).ThenBy(r=>r.FileId).Take(header.ItemCount+header.FileCount+1).ToArrayAsync(ct);
        if(rows.Length!=header.ItemCount+header.FileCount||PublicationDigest(header,rows)!=header.EvidenceDigest)return null;
        var items=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().Where(i=>i.LibraryId==id).OrderBy(i=>i.Id)
            .Select(i=>new ProjectionItem(i.Id,i.Revision,i.Folded,i.DirectoryPath,i.SourceRootDraftId,i.SourceRootIdentity,i.SourceRootVersion,i.SourceRootGeneration))
            .Take(header.ItemCount+1).ToArrayAsync(ct);
        var files=await(from f in db.MediaFiles.IgnoreQueryFilters().AsNoTracking()
                        join i in db.MediaItems.IgnoreQueryFilters().AsNoTracking() on f.ItemId equals i.Id
                        where i.LibraryId==id orderby f.Id
                        select new GradeFile(f.Id,f.ItemId,f.Path,f.Revision,f.Size,f.Availability,f.SourceRootDraftId,
                            f.SourceRootIdentity,f.SourceRootVersion,f.SourceRootGeneration))
            .Take(header.FileCount+1).ToArrayAsync(ct);
        if(items.Length!=header.ItemCount||files.Length!=header.FileCount)return null;
        var suppressed=await (from h in db.MediaSuppressions.AsNoTracking()
                              join f in db.MediaFiles.IgnoreQueryFilters().AsNoTracking() on h.FileId equals f.Id
                              join i in db.MediaItems.IgnoreQueryFilters().AsNoTracking() on f.ItemId equals i.Id
                              where i.LibraryId==id&&h.ItemId==i.Id orderby h.FileId select h.FileId)
            .Take(header.FileCount+1).ToArrayAsync(ct);
        if(suppressed.Length>header.FileCount)return null;
        var hidden=suppressed.ToHashSet();
        var itemById=items.ToDictionary(p=>p.Id);var fileById=files.ToDictionary(p=>p.Id);
        var readable=await MediaRootReadScope.CaptureAsync(db,mount,ct);
        foreach(var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if(!itemById.TryGetValue(row.ItemId,out var item)||item.Revision!=row.ItemRevision)return null;
            if(row.FileId==0)
            {
                if(row.Path!=item.DirectoryPath||row.RootDraftId!=item.RootDraftId||row.RootIdentity!=item.RootIdentity||
                    row.RootVersion!=item.RootVersion||row.Generation!=item.Generation||row.Audience!="blocked"&&item.Folded)return null;
                continue;
            }
            if(!fileById.TryGetValue(row.FileId,out var file)||file.ItemId!=row.ItemId||file.Revision!=row.FileRevision||
                file.Size!=row.Size||row.Path!=null&&row.Path!=file.Path)return null;
            if(row.Audience=="blocked")continue; // historical/unreviewed rows remain blocked, never gain access here
            var root=context.Roots.SingleOrDefault(r=>r.DraftId==item.RootDraftId.GetValueOrDefault());
            if(root==null||item.Folded||!FileMatches(row,file,root,item)||hidden.Contains(file.Id)||
                !MediaScanRootPlan.Contains(root.Path,file.Path)||!MediaScanRootPlan.Contains(root.Path,item.DirectoryPath)||
                (root.DraftId==0&&(!readable.AllowsOwnedFile(id,file.Path)||!readable.AllowsOwnedMetadata(id,item.DirectoryPath)))||
                row.SourceWriteTicksUtc==null||SourceWriteTicks(mount,row.Path,row.Size)!=row.SourceWriteTicksUtc)return null;
        }
        var art=await db.MediaContentArtworkManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==id,ct);
        var sidecars=await db.MediaContentSidecarManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==id,ct);
        var persons=await db.MediaContentPersonArtworkManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==id,ct);
        var sprites=await db.MediaContentSpriteManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==id,ct);
        var transport=await db.MediaContentTransportManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==id,ct);
        var large=await db.MediaContentLargePlaybackManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==id,ct);
        if(art!=null&&!await VerifyArtworkManifestSourcesAsync(art,header,mount,ct)||
            sidecars!=null&&!await VerifySidecarManifestSourcesAsync(sidecars,header,mount,ct)||
            persons!=null&&!await VerifyPersonArtworkManifestSourcesAsync(persons,header,db,mount,ct)||
            sprites!=null&&!await VerifySpriteManifestSourcesAsync(sprites,header,mount,ct)||
            transport!=null&&!await VerifyTransportManifestSourcesAsync(transport,header,mount,ct)||
            large!=null&&!await VerifyLargePlaybackManifestSourcesAsync(large,header,mount,ct))return null;
        // Bind live metadata permissions as a digest, never disclose them in a
        // management plan. The per-viewer ACL is still evaluated on every read.
        var metas=await db.Metas.AsNoTracking().OrderBy(m=>m.Id).Take(RuntimeMaxMetas+1).ToArrayAsync(ct);
        var final=await GradeContextAsync(id,header.OwnerId,db,mount,ct);
        if(metas.Length>RuntimeMaxMetas||final==null||final.Incomplete||GradeProofDigest(final)!=header.SourceProof)return null;
        return Digest(JsonSerializer.Serialize(new{header.PublicationId,header.Revision,header.EvidenceDigest,header.SourceProof,
            state.ArchiveDigest,items,files,suppressed,metas}));
    }
}
