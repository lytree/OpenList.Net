using System.Buffers.Binary;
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

namespace OpenList.Media.Endpoints;

internal sealed record SpriteHint(long FileId,string Digest);

internal static partial class LibraryRootDraftEndpoints
{
    // Conservative first slice: small, self-contained fast-start MP4 only.
    // Do not let a media path become an FFmpeg input argument.
    private const int SpriteMaxFiles=16, SpriteMaxBytes=32*1024*1024;
    private const long SpriteFreezeBudget=64L*1024*1024;
    private static readonly SemaphoreSlim PublishedSpriteGate=new(1);
    private sealed record SpriteEvidence(long ItemId,long ItemRevision,long FileId,long FileRevision,
        string Path,long Size,long WriteTicksUtc,int Duration,string Hash);

    private static string SpriteDigest(MediaContentPublication pub,string json)=>
        Digest(JsonSerializer.Serialize(new{pub.LibraryId,pub.PublicationId,pub.EvidenceDigest,pub.SourceProof,version=1,json}));

    // Validate the top-level container layout before offering an unseekable
    // snapshot to the pinned MOV demuxer. Non-faststart and playlists are refused.
    internal static bool IsFaststartSpriteMp4(ReadOnlySpan<byte> bytes)
    {
        int at=0,count=0;bool moov=false,mdat=false;
        while(at<bytes.Length)
        {
            if(++count>4096||bytes.Length-at<8)return false;
            long size=BinaryPrimitives.ReadUInt32BigEndian(bytes[at..]);
            int header=8;
            var type=bytes.Slice(at+4,4);
            if(size==1)
            {
                if(bytes.Length-at<16)return false;
                ulong big=BinaryPrimitives.ReadUInt64BigEndian(bytes[(at+8)..]);
                if(big>int.MaxValue)return false;
                size=(long)big;header=16;
            }
            if(size<header||size>bytes.Length-at)return false;
            if(at==0&&!type.SequenceEqual("ftyp"u8))return false;
            if(type.SequenceEqual("moov"u8))
            {if(moov||mdat)return false;moov=true;}
            if(type.SequenceEqual("mdat"u8))
            {if(!moov)return false;mdat=true;}
            at+=(int)size;
        }
        return moov&&mdat&&at==bytes.Length;
    }

    private static bool ValidSpriteEvidence(SpriteEvidence r)=>
        r.ItemId>0&&r.FileId>0&&r.ItemRevision>=0&&r.FileRevision>=0&&r.Size is >0 and <=SpriteMaxBytes&&
        r.WriteTicksUtc>0&&r.Duration is >0 and <=1800&&r.Path!=null&&r.Path.Length<=8192&&
        Path.GetExtension(r.Path).Equals(".mp4",StringComparison.OrdinalIgnoreCase)&&MediaScanRootPlan.IsCanonicalPath(r.Path)&&
        !r.Path.Contains(':')&&!r.Path.Contains('\\')&&r.Hash is {Length:64}&&r.Hash.All(Uri.IsHexDigit);

    private static SpriteEvidence[]? ParseSpriteManifest(MediaContentSpriteManifest manifest,MediaContentPublication pub)
    {
        if(manifest.LibraryId!=pub.LibraryId||manifest.PublicationId!=pub.PublicationId||
            manifest.EvidenceJson==null||manifest.EvidenceJson.Length>ArtworkMaxJson||
            manifest.EvidenceDigest!=SpriteDigest(pub,manifest.EvidenceJson))return null;
        try
        {
            var rows=JsonSerializer.Deserialize<SpriteEvidence[]>(manifest.EvidenceJson);
            return rows!=null&&rows.Length<=SpriteMaxFiles&&rows.All(r=>r!=null&&ValidSpriteEvidence(r))&&
                rows.Sum(r=>r.Size)<=SpriteFreezeBudget&&rows.Select(r=>r.FileId).Distinct().Count()==rows.Length?rows:null;
        }
        catch(JsonException){return null;}
    }

    private static bool SpriteAllowed(SpriteEvidence r,MediaContentPublishedRow item,MediaContentPublishedRow file,
        GradeContext context,GradeRoot source,MediaRootReadScope scope,MountService mount)
    {
        if(!ValidSpriteEvidence(r)||item.ItemId!=r.ItemId||item.ItemRevision!=r.ItemRevision||file.ItemId!=r.ItemId||
            file.ItemRevision!=r.ItemRevision||file.FileId!=r.FileId||file.FileRevision!=r.FileRevision||
            file.Path!=r.Path||file.Size!=r.Size||file.SourceWriteTicksUtc!=r.WriteTicksUtc||file.Audience=="blocked"||item.Audience=="blocked"||
            file.RootDraftId!=source.DraftId||file.RootIdentity!=source.Identity||file.RootVersion!=source.Version||
            file.Generation!=source.Generation||!MediaScanRootPlan.Contains(source.Path,r.Path)||
            source.DraftId==0&&!scope.AllowsOwnedFile(item.LibraryId,r.Path))return false;
        var ownKey=source.DraftId==0?$"primary:{item.LibraryId}":$"reservation:{source.DraftId}";
        var others=context.Ownership.Snapshot().Where(i=>i.LibraryId!=item.LibraryId||i.Key!=ownKey).Select(i=>i.Path).ToArray();
        var driver=mount.FindDriverForPath(r.Path);
        return driver?.GetType().FullName=="OpenList.Drivers.Local.LocalDriver"&&
            ReferenceEquals(driver,mount.FindDriverForPath(source.Path))&&
            !others.Any(p=>!MediaScanRootPlan.IsCanonicalPath(p)||MediaActiveRootResolver.ContainsIgnoringCase(p,r.Path))&&
            MediaCleanupService.NoLocalLink(mount,r.Path,true)&&!MediaRootReservations.LocalOverlap(mount,r.Path,others);
    }

    // Only exact bounded bytes go to the decoder. Never pass VFS/physical/URL
    // strings, never reuse a legacy path+mtime sprite cache.
    private static async Task<byte[]?> ReadSpriteSourceAsync(SpriteEvidence r,MountService mount,CancellationToken ct,bool checkHash)
    {
        try
        {
            if(!ValidSpriteEvidence(r)||SourceWriteTicks(mount,r.Path,r.Size)!=r.WriteTicksUtc)return null;
            var bytes=new byte[(int)r.Size];
            await using(var stream=mount.Root.OpenFile(new UPath(r.Path),FileMode.Open,FileAccess.Read))
            {
                await stream.ReadExactlyAsync(bytes,ct);
                if(await stream.ReadAsync(new byte[1],ct)!=0)return null;
            }
            if(SourceWriteTicks(mount,r.Path,r.Size)!=r.WriteTicksUtc||!IsFaststartSpriteMp4(bytes)||
                checkHash&&!Convert.ToHexString(SHA256.HashData(bytes)).Equals(r.Hash,StringComparison.Ordinal))return null;
            return bytes;
        }
        catch(Exception ex) when(ex is not OperationCanceledException){return null;}
    }

    private static async Task<bool> SpritesEnabledAsync(OpenListDbContext db,CancellationToken ct)
    {
        var settings=await db.Settings.AsNoTracking().Where(s=>s.Key=="thumb_enable"||s.Key=="thumb_video_enable")
            .ToDictionaryAsync(s=>s.Key,s=>s.Value,ct);
        return bool.TryParse(settings.GetValueOrDefault("thumb_enable"),out var enabled)&&enabled&&
            (!settings.TryGetValue("thumb_video_enable",out var video)||bool.TryParse(video,out var videoEnabled)&&videoEnabled);
    }

    private static async Task<MediaContentSpriteManifest?> FreezeSpritesAsync(MediaContentPublication pub,
        MediaContentPublishedRow[] evidence,GradeContext context,OpenListDbContext db,MountService mount,CancellationToken ct)
    {
        if(!await SpritesEnabledAsync(db,ct))return null;
        var owner=await db.Users.AsNoTracking().SingleOrDefaultAsync(u=>u.Id==pub.OwnerId&&!u.Disabled,ct);
        var metas=await db.Metas.AsNoTracking().OrderBy(m=>m.Id).Take(RuntimeMaxMetas+1).ToArrayAsync(ct);
        if(owner==null||metas.Length>RuntimeMaxMetas)return null;
        var scope=await MediaRootReadScope.CaptureAsync(db,mount,ct);
        var items=evidence.Where(r=>r.FileId==0).ToDictionary(r=>r.ItemId);
        var blocked=evidence.Where(r=>r.Audience=="blocked").Select(r=>r.ItemId).ToHashSet();
        var ids=evidence.Where(r=>r.FileId!=0).Select(r=>r.FileId).ToArray();
        var durations=await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().Where(f=>ids.Contains(f.Id))
            .ToDictionaryAsync(f=>f.Id,f=>f.DurationSeconds,ct);
        var rows=new List<SpriteEvidence>();long budget=SpriteFreezeBudget;int attempts=0;
        foreach(var file in evidence.Where(r=>r.FileId!=0&&r.Path!=null).OrderBy(r=>r.FileId))
        {
            ct.ThrowIfCancellationRequested();
            if(rows.Count>=SpriteMaxFiles||attempts>=32||budget<=0)break;
            if(blocked.Contains(file.ItemId)||!items.TryGetValue(file.ItemId,out var item)||file.FileRevision==null||
                file.Size is not (>0 and <=SpriteMaxBytes)||file.Size>budget||file.SourceWriteTicksUtc==null||
                !durations.TryGetValue(file.FileId,out var duration)||duration is not (>0 and <=1800))continue;
            var source=ArtworkSource(item,context,pub.OwnerId,owner.Id);
            var row=new SpriteEvidence(file.ItemId,file.ItemRevision,file.FileId,file.FileRevision.Value,file.Path!,
                file.Size.Value,file.SourceWriteTicksUtc.Value,duration.Value,new string('0',64));
            if(source==null||!SpriteAllowed(row,item,file,context,source,scope,mount)||
                !MetaAccess.CanAccess(owner,MetaAccess.FindNearest(metas,row.Path),row.Path,null))continue;
            attempts++;budget-=row.Size;
            var bytes=await ReadSpriteSourceAsync(row,mount,ct,false);
            if(bytes!=null)rows.Add(row with{Hash=Convert.ToHexString(SHA256.HashData(bytes))});
        }
        if(rows.Count==0)return null;
        var json=JsonSerializer.Serialize(rows);
        return new(){LibraryId=pub.LibraryId,PublicationId=pub.PublicationId,EvidenceJson=json,EvidenceDigest=SpriteDigest(pub,json)};
    }

    private static async Task<bool> VerifySpriteManifestSourcesAsync(MediaContentSpriteManifest manifest,MediaContentPublication pub,
        MountService mount,CancellationToken ct)
    {
        var rows=ParseSpriteManifest(manifest,pub);
        if(rows==null)return false;
        foreach(var row in rows)
            if(await ReadSpriteSourceAsync(row,mount,ct,true)==null)return false;
        return true;
    }

    private static async Task<SpriteHint[]> CaptureSpriteHintsAsync(MediaContentPublication pub,MediaContentPublishedRow[] snapshot,
        GradeContext context,User user,HashSet<long> readableItems,HashSet<long> readableFiles,Meta[] metas,MediaRootReadScope scope,
        OpenListDbContext db,MountService mount,CancellationToken ct)
    {
        try
        {
            if(!await SpritesEnabledAsync(db,ct))return [];
            var manifest=await db.MediaContentSpriteManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==pub.LibraryId,ct);
            if(manifest==null)return [];
            var rows=ParseSpriteManifest(manifest,pub);
            if(rows==null)return [];
            var items=snapshot.Where(r=>r.FileId==0).ToDictionary(r=>r.ItemId);
            var files=snapshot.Where(r=>r.FileId!=0).ToDictionary(r=>r.FileId);
            var ids=rows.Select(r=>r.FileId).ToArray();
            var duration=await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().Where(f=>ids.Contains(f.Id))
                .ToDictionaryAsync(f=>f.Id,f=>f.DurationSeconds,ct);
            var hints=new List<SpriteHint>();
            foreach(var row in rows)
            {
                if(!readableItems.Contains(row.ItemId)||!readableFiles.Contains(row.FileId)||!items.TryGetValue(row.ItemId,out var item)||
                    !files.TryGetValue(row.FileId,out var file)||duration.GetValueOrDefault(row.FileId)!=row.Duration)continue;
                var source=ArtworkSource(item,context,pub.OwnerId,user.Id);
                if(source==null||!SpriteAllowed(row,item,file,context,source,scope,mount)||
                    !MetaAccess.CanAccess(user,MetaAccess.FindNearest(metas,row.Path),row.Path,null)||
                    SourceWriteTicks(mount,row.Path,row.Size)!=row.WriteTicksUtc)continue;
                hints.Add(new(row.FileId,manifest.EvidenceDigest));
            }
            return hints.ToArray();
        }
        catch(Exception ex) when(ex is not OperationCanceledException){return [];}
    }

    internal static async Task<IResult> ServePublishedSpriteAsync(long id,long libraryId,long fileId,OpenListDbContext db,
        MountService mount,MediaSpriteService sprites,HttpContext http)
    {
        var ct=http.RequestAborted;
        http.Response.Headers.CacheControl="no-store";
        http.Response.Headers.XContentTypeOptions="nosniff";
        if(!db.ContentReadableItems.Contains(id)||!db.ContentReadableFiles.Contains(fileId)||
            !db.ContentSpriteEvidence.TryGetValue(fileId,out var expected)||
            !await PublishedSpriteGate.WaitAsync(0,ct))return Results.NotFound();
        try
        {
            if(!await MediaEndpoints.VerifyContentReadBeforeBytesAsync(http))return Results.NotFound();
            var pub=await db.MediaContentPublications.AsNoTracking().SingleOrDefaultAsync(p=>p.LibraryId==libraryId,ct);
            var manifest=await db.MediaContentSpriteManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==libraryId,ct);
            if(pub==null||manifest==null||manifest.EvidenceDigest!=expected)return Results.NotFound();
            var row=ParseSpriteManifest(manifest,pub)?.SingleOrDefault(r=>r.ItemId==id&&r.FileId==fileId);
            if(row==null)return Results.NotFound();
            var bytes=await ReadSpriteSourceAsync(row,mount,ct,true);
            if(bytes==null||!await MediaEndpoints.VerifyContentReadBeforeBytesAsync(http))return Results.NotFound();
            var result=await sprites.GetPublishedAsync(bytes,row.Duration,ct);
            if(result.Status!=SpriteStatus.Ok||result.Data==null||result.Meta==null||
                !await MediaEndpoints.VerifyContentReadBeforeBytesAsync(http)||
                await ReadSpriteSourceAsync(row,mount,ct,true)==null)return Results.NotFound();
            // Re-read the immutable manifest after decode; avoid an old result
            // when source/policy changes or a concurrent backup was restored.
            var current=await db.MediaContentSpriteManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==libraryId,ct);
            if(current==null||current.EvidenceDigest!=expected||current.EvidenceJson!=manifest.EvidenceJson||
                current.PublicationId!=manifest.PublicationId)return Results.NotFound();
            if(http.Request.Query.ContainsKey("meta"))
                return Results.Ok(Resp<SpriteMetaResponse>.Ok(new(){Columns=result.Meta.Columns,Rows=result.Meta.Rows,
                    FrameWidth=result.Meta.FrameWidth,FrameHeight=result.Meta.FrameHeight,IntervalSeconds=result.Meta.IntervalSeconds,
                    Url=$"/api/media/items/{id}/sprite?file_id={fileId}"}));
            http.Response.Headers["X-Sprite-Columns"]=result.Meta.Columns.ToString(System.Globalization.CultureInfo.InvariantCulture);
            http.Response.Headers["X-Sprite-Rows"]=result.Meta.Rows.ToString(System.Globalization.CultureInfo.InvariantCulture);
            http.Response.Headers["X-Sprite-Frame-Width"]=result.Meta.FrameWidth.ToString(System.Globalization.CultureInfo.InvariantCulture);
            http.Response.Headers["X-Sprite-Frame-Height"]=result.Meta.FrameHeight.ToString(System.Globalization.CultureInfo.InvariantCulture);
            http.Response.Headers["X-Sprite-Interval-Seconds"]=result.Meta.IntervalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.File(result.Data,"image/jpeg");
        }
        catch(Exception ex) when(ex is not OperationCanceledException){return Results.NotFound();}
        finally{PublishedSpriteGate.Release();}
    }
}
