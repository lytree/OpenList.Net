using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;
using OpenList.Vfs;
using SkiaSharp;

namespace OpenList.Media.Endpoints;

internal static partial class LibraryRootDraftEndpoints
{
    private const int ArtworkMaxCount=64;
    private const long ArtworkMaxTotal=64*1024*1024;
    private const int ArtworkMaxJson=1024*1024;
    private sealed record ArtworkEvidence(long ItemId,long ItemRevision,string Kind,string Path,long Size,
        long WriteTicksUtc,string Hash,string ContentType);

    private static string ArtworkDigest(MediaContentPublication pub,string json)
        => Digest(JsonSerializer.Serialize(new {pub.LibraryId,pub.PublicationId,pub.EvidenceDigest,pub.SourceProof,version=1,json}));

    private static string ParentOfArtwork(string path)=>path[..Math.Max(1,path.LastIndexOf('/'))];
    private static string ArtworkItemName(string path)=>MediaNaming.IsVideoFile(Path.GetFileName(path))
        ?Path.GetFileNameWithoutExtension(path):Path.GetFileName(path);
    private static string ArtworkBindingKey(string dir,string itemPath)=>dir+"\0"+ArtworkItemName(itemPath);
    private static Dictionary<string,int> ArtworkBindingCounts(IEnumerable<MediaContentPublishedRow> rows,string root)
        => rows.Where(r=>r.Path!=null).SelectMany(r=>new[]{MediaNaming.SidecarDirectory(r.Path!,root),
            ArtworkBindingKey(MediaNaming.SidecarDirectory(r.Path!,root),r.Path!)})
            .GroupBy(p=>p,StringComparer.OrdinalIgnoreCase).ToDictionary(g=>g.Key,g=>g.Count(),StringComparer.OrdinalIgnoreCase);

    // A reservation alone is not an art grant. GradeContext proves the exact
    // active canonical generation and the frozen item must bind to that root.
    private static GradeRoot? ArtworkSource(MediaContentPublishedRow item,GradeContext context,long owner,long actor)
    {
        if(item.LibraryId!=context.Library.Id||item.Path==null||context.Incomplete)return null;
        var source=context.Roots.SingleOrDefault(r=>r.DraftId==item.RootDraftId.GetValueOrDefault());
        if(source==null||!MediaScanRootPlan.Contains(source.Path,item.Path))return null;
        if(source.DraftId==0)
            return item.RootDraftId==null&&item.RootIdentity==null&&item.RootVersion==null&&item.Generation==null?source:null;
        return owner>0&&actor==owner&&context.Library.Private&&item.RootIdentity==source.Identity&&
            item.RootVersion==source.Version&&item.Generation==source.Generation&&
            context.Ownership.Snapshot().Count(r=>r.LibraryId==item.LibraryId&&r.Reservation&&r.Key==$"reservation:{source.DraftId}"&&
                r.Path==source.Path&&r.Identity==source.Identity&&r.Version==source.Version&&r.Valid)==1?source:null;
    }

    private static bool ArtworkPathAllowed(string path,string kind,MediaContentPublishedRow item,GradeRoot source,
        IReadOnlyDictionary<string,int> directoryCounts,MountService mount,MediaRootReadScope readable,GradeContext context)
    {
        var root=source.Path;
        var ownKey=source.DraftId==0?$"primary:{item.LibraryId}":$"reservation:{source.DraftId}";
        var otherRoots=context.Ownership.Snapshot().Where(r=>r.LibraryId!=item.LibraryId||r.Key!=ownKey).Select(r=>r.Path).ToArray();
        if(item.Path==null||path.Length>8192||
            !MediaScanRootPlan.IsCanonicalPath(path)||path.Contains(':')||path.Contains('\\')||
            !MediaScanRootPlan.Contains(root,path)||source.DraftId==0&&!readable.AllowsOwnedFile(item.LibraryId,path)||
            otherRoots.Any(r=>!MediaScanRootPlan.IsCanonicalPath(r)||MediaActiveRootResolver.ContainsIgnoringCase(r,path)))return false;
        var dir=MediaNaming.SidecarDirectory(item.Path,root);
        if(ParentOfArtwork(path)!=dir)return false;
        string name=Path.GetFileNameWithoutExtension(path);
        var itemName=ArtworkItemName(item.Path);
        var kindNames=kind=="poster"?new[]{"poster","cover","folder"}:new[]{"backdrop","fanart"};
        bool named=directoryCounts.GetValueOrDefault(ArtworkBindingKey(dir,item.Path))==1&&
            kindNames.Any(k=>name.Equals(itemName+"-"+k,StringComparison.OrdinalIgnoreCase));
        bool generic=dir==item.Path&&dir!=root&&directoryCounts.GetValueOrDefault(dir)==1&&
            kindNames.Any(k=>name.Equals(k,StringComparison.OrdinalIgnoreCase));
        var driver=mount.FindDriverForPath(path);
        return (named||generic)&&driver?.GetType().FullName=="OpenList.Drivers.Local.LocalDriver"&&
            ReferenceEquals(driver,mount.FindDriverForPath(root))&&MediaCleanupService.NoLocalLink(mount,path,true)&&
            !MediaRootReservations.LocalOverlap(mount,path,otherRoots);
    }

    private static string? RasterType(string path,byte[] bytes)
    {
        var ext=Path.GetExtension(path).ToLowerInvariant();
        // Restrict to bounded, decoded PNG/JPEG, with no SVG, animation or external URI.
        bool png=ext==".png"&&bytes.AsSpan().StartsWith(new byte[]{137,80,78,71,13,10,26,10})&&
            bytes.AsSpan().EndsWith(new byte[]{0,0,0,0,73,69,78,68,174,66,96,130});
        bool jpeg=ext is ".jpg" or ".jpeg"&&bytes.AsSpan().StartsWith(new byte[]{255,216,255})&&
            bytes.AsSpan().EndsWith(new byte[]{255,217});
        if(!png&&!jpeg||png&&!IsSingleFramePng(bytes))return null;
        using var data=SKData.CreateCopy(bytes);
        using var codec=SKCodec.Create(data);
        if(codec==null||codec.EncodedFormat!=(png?SKEncodedImageFormat.Png:SKEncodedImageFormat.Jpeg)||
            codec.Info.Width is <1 or >4096||codec.Info.Height is <1 or >4096||
            (long)codec.Info.Width*codec.Info.Height>12000000||codec.FrameCount>1)return null;
        var info=new SKImageInfo(codec.Info.Width,codec.Info.Height,SKColorType.Bgra8888,SKAlphaType.Premul);
        using var bitmap=new SKBitmap(info);
        if(bitmap.GetPixels()==IntPtr.Zero||codec.GetPixels(info,bitmap.GetPixels())!=SKCodecResult.Success)return null;
        return png?"image/png":"image/jpeg";
    }

    // PNG decoder may report zero frames for a still image. Reject explicit
    // animation chunks independently and require a complete, bounded chunk chain.
    private static bool IsSingleFramePng(byte[] bytes)
    {
        int offset=8;
        while(offset<=bytes.Length-12)
        {
            uint length=System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset,4));
            if(length>(uint)(bytes.Length-offset-12))return false;
            var type=bytes.AsSpan(offset+4,4);
            if(type.SequenceEqual("acTL"u8)||type.SequenceEqual("fcTL"u8)||type.SequenceEqual("fdAT"u8))return false;
            if(type.SequenceEqual("IEND"u8))return length==0&&offset+12==bytes.Length;
            offset+=12+(int)length;
        }
        return false;
    }

    // Read at most the already bounded stat length, with a one-byte EOF check.
    // FileSystemService.ReadFileAsync copies to EOF and is not itself an ACL check.
    private static async Task<(ArtworkEvidence Proof,byte[] Bytes)?> ReadArtworkAsync(
        long item,long revision,string kind,string path,MountService mount,CancellationToken ct,long maxBytes=MediaImages.MaxBytes)
    {
        try
        {
            if(!MediaCleanupService.NoLocalLink(mount,path,true))return null;
            var upath=new UPath(path);
            if(!mount.Root.FileExists(upath))return null;
            var size=mount.Root.GetFileEntry(upath).Length;
            if(size<=0||size>MediaImages.MaxBytes||size>maxBytes)return null;
            var stamp=SourceWriteTicks(mount,path,size);
            if(stamp==null)return null;
            var bytes=new byte[(int)size];
            await using(var stream=mount.Root.OpenFile(upath,FileMode.Open,FileAccess.Read))
            {
                await stream.ReadExactlyAsync(bytes,ct);
                if(await stream.ReadAsync(new byte[1],ct)!=0)return null;
            }
            if(SourceWriteTicks(mount,path,size)!=stamp)return null;
            var type=RasterType(path,bytes);
            if(type==null)return null;
            return (new(item,revision,kind,path,size,stamp.Value,Convert.ToHexString(SHA256.HashData(bytes)),type),bytes);
        }
        catch(Exception ex) when(ex is not OperationCanceledException){return null;}
    }

    private static ArtworkEvidence[]? ParseArtworkManifest(MediaContentArtworkManifest manifest,MediaContentPublication pub)
    {
        if(manifest.LibraryId!=pub.LibraryId||manifest.PublicationId!=pub.PublicationId||
            manifest.EvidenceJson.Length>ArtworkMaxJson||manifest.EvidenceDigest!=ArtworkDigest(pub,manifest.EvidenceJson))return null;
        try
        {
            var rows=JsonSerializer.Deserialize<ArtworkEvidence[]>(manifest.EvidenceJson);
            if(rows==null||rows.Length>ArtworkMaxCount||rows.Any(r=>r==null||r.Size<=0||r.Size>MediaImages.MaxBytes||
                r.ItemId<=0||r.Kind is not ("poster" or "backdrop")||r.Path==null||r.Hash==null||
                r.ContentType is not ("image/png" or "image/jpeg")||r.Hash.Length!=64)||
                rows.Sum(r=>r.Size)>ArtworkMaxTotal||rows.Select(r=>(r.ItemId,r.Kind)).Distinct().Count()!=rows.Length)return null;
            return rows;
        }
        catch(JsonException){return null;}
    }

    private static async Task<MediaContentArtworkManifest?> FreezeArtworkAsync(MediaContentPublication pub,MediaContentPublishedRow[] evidence,
        GradeContext context,OpenListDbContext db,MountService mount,CancellationToken ct)
    {
        var owner=await db.Users.AsNoTracking().SingleOrDefaultAsync(u=>u.Id==pub.OwnerId&&!u.Disabled,ct);
        if(owner==null)return null;
        var metas=await db.Metas.AsNoTracking().OrderBy(m=>m.Id).Take(RuntimeMaxMetas+1).ToArrayAsync(ct);
        if(metas.Length>RuntimeMaxMetas)return null;
        var items=evidence.Where(r=>r.FileId==0&&r.Path!=null).ToDictionary(r=>r.ItemId);
        var dirs=context.Roots.ToDictionary(r=>r.DraftId,r=>ArtworkBindingCounts(items.Values.Where(i=>i.RootDraftId.GetValueOrDefault()==r.DraftId),r.Path));
        var files=evidence.Where(r=>r.FileId!=0).ToLookup(r=>r.ItemId);
        var readable=await MediaRootReadScope.CaptureAsync(db,mount,ct);
        var metadata=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().Where(i=>i.LibraryId==pub.LibraryId)
            .OrderBy(i=>i.Id).Select(i=>new{i.Id,i.PosterPath,i.BackdropPath}).Take(ProjectionMaxItems+1).ToArrayAsync(ct);
        var rows=new List<ArtworkEvidence>();
        long budget=ArtworkMaxTotal;
        int attempts=0;
        foreach(var m in metadata)
        {
            if(!items.TryGetValue(m.Id,out var item)||item.Audience=="blocked"||
                !files[m.Id].Any()||files[m.Id].Any(f=>f.Audience=="blocked"))continue;
            var source=ArtworkSource(item,context,pub.OwnerId,owner.Id);
            if(source==null)continue;
            foreach(var (kind,path) in new[]{("poster",m.PosterPath),("backdrop",m.BackdropPath)})
            {
                if(rows.Count>=ArtworkMaxCount||budget<=0||attempts>=ArtworkMaxCount*2)break;
                if(path==null||!ArtworkPathAllowed(path,kind,item,source,dirs[source.DraftId],mount,readable,context)||
                    !MetaAccess.CanAccess(owner,MetaAccess.FindNearest(metas,path),path,null))continue;
                // Charge attempts even for invalid art, and reserve exactly the
                // stat length. The bounded reader cannot exceed that reservation.
                attempts++;
                long length;
                try{length=mount.Root.GetFileEntry(new UPath(path)).Length;}
                catch(Exception ex) when(ex is not OperationCanceledException){continue;}
                if(length<=0||length>MediaImages.MaxBytes||length>budget)continue;
                budget-=length;
                var read=await ReadArtworkAsync(item.ItemId,item.ItemRevision,kind,path,mount,ct,length);
                if(read==null)continue;
                rows.Add(read.Value.Proof);
            }
        }
        if(rows.Count==0)return null;
        var json=JsonSerializer.Serialize(rows);
        return json.Length>ArtworkMaxJson?null:new(){LibraryId=pub.LibraryId,PublicationId=pub.PublicationId,
            EvidenceJson=json,EvidenceDigest=ArtworkDigest(pub,json)};
    }

    private static async Task<bool> VerifyArtworkManifestSourcesAsync(MediaContentArtworkManifest manifest,MediaContentPublication pub,
        MountService mount,CancellationToken ct)
    {
        var rows=ParseArtworkManifest(manifest,pub);
        if(rows==null)return false;
        foreach(var r in rows)
        {
            var current=await ReadArtworkAsync(r.ItemId,r.ItemRevision,r.Kind,r.Path,mount,ct);
            if(current==null||current.Value.Proof!=r)return false;
        }
        return true;
    }

    // Availability is a bounded presentation hint, never a byte grant. It
    // checks the frozen publication/current metadata and live root+ACL+stat,
    // while the actual GET repeats all checks and validates image bytes.
    private static async Task<ArtworkHint[]> CaptureArtworkHintsAsync(MediaContentPublication pub,
        MediaContentPublishedRow[] snapshot,GradeContext context,User user,HashSet<long> readableItems,
        Meta[] metas,MediaRootReadScope readable,OpenListDbContext db,MountService mount,CancellationToken ct)
    {
        try
        {
            var manifest=await db.MediaContentArtworkManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==pub.LibraryId,ct);
            if(manifest==null)return [];
            var rows=ParseArtworkManifest(manifest,pub)?.Where(r=>readableItems.Contains(r.ItemId)).ToArray();
            if(rows==null||rows.Length==0)return [];
            var candidates=rows.Select(r=>r.ItemId).Distinct().ToArray();
            var data=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().Where(i=>i.LibraryId==pub.LibraryId&&candidates.Contains(i.Id))
                .Select(i=>new{i.Id,i.Revision,i.PosterPath,i.BackdropPath}).ToDictionaryAsync(i=>i.Id,ct);
            var items=snapshot.Where(r=>r.FileId==0).ToDictionary(r=>r.ItemId);
            var dirs=context.Roots.ToDictionary(r=>r.DraftId,r=>ArtworkBindingCounts(items.Values.Where(i=>i.RootDraftId.GetValueOrDefault()==r.DraftId),r.Path));
            var hints=new List<ArtworkHint>();
            foreach(var row in rows)
            {
                if(!items.TryGetValue(row.ItemId,out var item)||!data.TryGetValue(row.ItemId,out var current)||
                    row.ItemRevision!=current.Revision||row.Path!=(row.Kind=="poster"?current.PosterPath:current.BackdropPath))continue;
                var source=ArtworkSource(item,context,pub.OwnerId,user.Id);
                if(source==null||!ArtworkPathAllowed(row.Path,row.Kind,item,source,dirs[source.DraftId],mount,readable,context)||
                    !MetaAccess.CanAccess(user,MetaAccess.FindNearest(metas,row.Path),row.Path,null)||
                    SourceWriteTicks(mount,row.Path,row.Size)!=row.WriteTicksUtc)continue;
                hints.Add(new(row.ItemId,row.Kind,manifest.EvidenceDigest));
            }
            return hints.ToArray();
        }
        catch(Exception ex) when(ex is not OperationCanceledException){return [];}
    }

    internal static Task<IResult> ServePublishedArtworkAsync(long id,string kind,User user,OpenListDbContext db,
        MountService mount,HttpContext http)
        =>ServePublishedArtworkWithProofAsync(id,kind,user,db,mount,http,()=>MediaEndpoints.VerifyContentReadBeforeBytesAsync(http));

    // Shared exact raster source proof; each independently authenticated
    // caller must supply its own current-session / publication verifier.
    internal static async Task<IResult> ServePublishedArtworkWithProofAsync(long id,string kind,User user,OpenListDbContext db,
        MountService mount,HttpContext http,Func<Task<bool>> verify)
    {
        var ct=http.RequestAborted;
        if(kind is not ("poster" or "backdrop")||!db.ContentReadableItems.Contains(id))return Results.NotFound();
        var hints=kind=="poster"?db.ContentPosterEvidence:db.ContentBackdropEvidence;
        if(!hints.TryGetValue(id,out var expectedManifest))return Results.NotFound();
        try
        {
            // Resolve current metadata only after the scoped GetItemAsync succeeded.
            // No caller-supplied path or redirect and no unprotected legacy proxy in the experiment.
            var item=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(i=>i.Id==id,ct);
            if(item==null||!db.ContentProtectedLibraries.Contains(item.LibraryId))return Results.NotFound();
            var pub=await db.MediaContentPublications.AsNoTracking().SingleOrDefaultAsync(p=>p.LibraryId==item.LibraryId,ct);
            var manifest=await db.MediaContentArtworkManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==item.LibraryId,ct);
            if(pub==null||manifest==null||manifest.EvidenceDigest!=expectedManifest)return Results.NotFound();
            var record=ParseArtworkManifest(manifest,pub)?.SingleOrDefault(a=>a.ItemId==id&&a.Kind==kind);
            if(record==null||record.ItemRevision!=item.Revision||record.Path!=(kind=="poster"?item.PosterPath:item.BackdropPath))return Results.NotFound();
            var frozen=await db.MediaContentPublishedRows.AsNoTracking().Where(r=>r.LibraryId==item.LibraryId&&r.FileId==0)
                .OrderBy(r=>r.ItemId).Take(ProjectionMaxItems+1).ToArrayAsync(ct);
            var evidence=frozen.SingleOrDefault(r=>r.ItemId==id);
            if(evidence==null||evidence.Path!=item.DirectoryPath||evidence.ItemRevision!=item.Revision)return Results.NotFound();
            async Task<bool> CurrentAllows()
            {
                var context=await GradeContextAsync(pub.LibraryId,pub.OwnerId,db,mount,ct);
                if(context==null||context.Incomplete||GradeProofDigest(context)!=pub.SourceProof)return false;
                var source=ArtworkSource(evidence,context,pub.OwnerId,user.Id);
                if(source==null)return false;
                var dirs=ArtworkBindingCounts(frozen.Where(r=>r.RootDraftId.GetValueOrDefault()==source.DraftId),source.Path);
                var metas=await db.Metas.AsNoTracking().OrderBy(m=>m.Id).Take(RuntimeMaxMetas+1).ToArrayAsync(ct);
                var scope=await MediaRootReadScope.CaptureAsync(db,mount,ct);
                return metas.Length<=RuntimeMaxMetas&&MetaAccess.CanAccess(user,MetaAccess.FindNearest(metas,record.Path),record.Path,null)&&
                    ArtworkPathAllowed(record.Path,kind,evidence,source,dirs,mount,scope,context);
            }
            if(!await CurrentAllows())return Results.NotFound();
            var read=await ReadArtworkAsync(id,item.Revision,kind,record.Path,mount,ct);
            if(read==null||read.Value.Proof!=record||!await CurrentAllows()||!await verify())
                return Results.NotFound();
            // Re-read the manifest and current metadata binding before releasing bytes.
            var current=await db.MediaContentArtworkManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==item.LibraryId,ct);
            var currentPath=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().Where(i=>i.Id==id&&i.Revision==item.Revision)
                .Select(i=>kind=="poster"?i.PosterPath:i.BackdropPath).SingleOrDefaultAsync(ct);
            if(current==null||current.EvidenceDigest!=manifest.EvidenceDigest||current.EvidenceJson!=manifest.EvidenceJson||
                current.PublicationId!=manifest.PublicationId||currentPath!=record.Path)return Results.NotFound();
            http.Response.Headers.CacheControl="no-store";
            http.Response.Headers.XContentTypeOptions="nosniff";
            return Results.File(read.Value.Bytes,record.ContentType);
        }
        catch(Exception ex) when(ex is not OperationCanceledException){return Results.NotFound();}
    }
}
