using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Core.Drivers;
using OpenList.Core.Security;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Media.Endpoints;

internal sealed record TransportHint(long FileId,string Digest,bool TranscodeEligible=false,bool HlsEligible=false);

internal static partial class LibraryRootDraftEndpoints
{
    // First transport slice intentionally only accepts bounded, self-contained
    // AVC/AAC fast-start MP4. No path-based external-player fallback, no remux,
    // no links/playlists and no assumption that a container extension is safe.
    internal const int TransportMaxBytes=32*1024*1024;
    private const int TransportMaxFiles=16;
    private const long TransportBudget=64L*1024*1024;
    internal sealed record TransportEvidence(long ItemId,long ItemRevision,long FileId,long FileRevision,
        string Path,long Size,long WriteTicksUtc,string Hash,bool TranscodeEligible=false,bool HlsEligible=false);
    private sealed record Mp4Box(string Type,int Start,int End);

    private static List<Mp4Box>? Mp4Boxes(ReadOnlySpan<byte> bytes,int start,int end,ref int budget)
    {
        if(start<0||end<start||end>bytes.Length)return null;
        var result=new List<Mp4Box>();
        while(start<end)
        {
            if(--budget<0||end-start<8)return null;
            long size=BinaryPrimitives.ReadUInt32BigEndian(bytes[start..]);
            var type=Encoding.ASCII.GetString(bytes.Slice(start+4,4));
            int header=8;
            if(size==1)
            {
                if(end-start<16)return null;
                ulong extended=BinaryPrimitives.ReadUInt64BigEndian(bytes[(start+8)..]);
                if(extended>int.MaxValue)return null;
                size=(long)extended;header=16;
            }
            if(size<header||size>end-start)return null;
            result.Add(new(type,start+header,start+(int)size));
            start+=(int)size;
        }
        return result;
    }

    private static Mp4Box? ExactlyOneBox(List<Mp4Box>? boxes,string name)
    {
        if(boxes==null)return null;
        var matches=boxes.Where(b=>b.Type==name).Take(2).ToArray();
        return matches.Length==1?matches[0]:null;
    }

    // Data-reference entries must all be self-contained URL entries with no
    // location strings. Each codec sample description references one such
    // entry. Only AVC/AAC known sample entries are enabled in this slice.
    internal static bool IsSelfContainedTransportMp4(ReadOnlySpan<byte> bytes)
    {
        if(bytes.Length>TransportMaxBytes||!IsFaststartSpriteMp4(bytes))return false;
        int budget=8192;
        var top=Mp4Boxes(bytes,0,bytes.Length,ref budget);
        if(top==null||top.Any(b=>b.Type is not ("ftyp" or "moov" or "mdat" or "free" or "skip" or "wide"))||
            ExactlyOneBox(top,"ftyp")==null)return false;
        var moov=ExactlyOneBox(top,"moov");
        return moov!=null&&IsSelfContainedTransportMovie(bytes,moov,ref budget);
    }

    // Shared bounded movie metadata validation. No sample payload is read or
    // trusted here; the large-source caller separately checks chunk extents.
    private static bool IsSelfContainedTransportMovie(ReadOnlySpan<byte> bytes,Mp4Box moov,ref int budget)
    {
        var movie=Mp4Boxes(bytes,moov.Start,moov.End,ref budget);
        if(movie==null||movie.Any(b=>b.Type is not ("mvhd" or "trak" or "udta" or "meta" or "free" or "skip" or "iods")))
            return false;
        var tracks=movie.Where(b=>b.Type=="trak").ToArray();
        if(tracks.Length is <1 or >8)return false;
        bool video=false;
        foreach(var track in tracks)
        {
            var tk=Mp4Boxes(bytes,track.Start,track.End,ref budget);
            if(tk==null||tk.Any(b=>b.Type is not ("tkhd" or "mdia" or "edts" or "tref" or "udta" or "free" or "skip")))return false;
            var mdia=ExactlyOneBox(tk,"mdia");
            if(mdia==null)return false;
            var md=Mp4Boxes(bytes,mdia.Start,mdia.End,ref budget);
            if(md==null||md.Any(b=>b.Type is not ("mdhd" or "hdlr" or "minf" or "elng" or "free")))return false;
            var minf=ExactlyOneBox(md,"minf");
            if(minf==null)return false;
            var mi=Mp4Boxes(bytes,minf.Start,minf.End,ref budget);
            if(mi==null||mi.Any(b=>b.Type is not ("vmhd" or "smhd" or "hdlr" or "dinf" or "stbl" or "hmhd" or "nmhd" or "free")))return false;
            var dinf=ExactlyOneBox(mi,"dinf");var stbl=ExactlyOneBox(mi,"stbl");
            if(dinf==null||stbl==null)return false;
            var di=Mp4Boxes(bytes,dinf.Start,dinf.End,ref budget);
            var dref=ExactlyOneBox(di,"dref");
            if(di==null||di.Any(b=>b.Type is not ("dref" or "free"))||dref==null||
                dref.End-dref.Start<8||BinaryPrimitives.ReadUInt32BigEndian(bytes[dref.Start..])!=0)return false;
            uint refs=BinaryPrimitives.ReadUInt32BigEndian(bytes[(dref.Start+4)..]);
            if(refs is 0 or >16)return false;
            var entries=Mp4Boxes(bytes,dref.Start+8,dref.End,ref budget);
            if(entries==null||entries.Count!=refs)return false;
            foreach(var entry in entries)
                if(entry.Type!="url "||entry.End-entry.Start!=4||BinaryPrimitives.ReadUInt32BigEndian(bytes[entry.Start..])!=1)return false;
            var table=Mp4Boxes(bytes,stbl.Start,stbl.End,ref budget);
            if(table==null||table.Any(b=>b.Type is not ("stsd" or "stts" or "stss" or "ctts" or "stsc" or "stsz" or "stco" or "co64" or "sdtp" or "sgpd" or "sbgp" or "subs" or "styp" or "padb" or "stsh" or "free" or "skip" or "stz2")))
                return false;
            var stsd=ExactlyOneBox(table,"stsd");
            if(stsd==null||stsd.End-stsd.Start<8||BinaryPrimitives.ReadUInt32BigEndian(bytes[stsd.Start..])!=0)return false;
            uint descriptions=BinaryPrimitives.ReadUInt32BigEndian(bytes[(stsd.Start+4)..]);
            if(descriptions is 0 or >16)return false;
            var samples=Mp4Boxes(bytes,stsd.Start+8,stsd.End,ref budget);
            if(samples==null||samples.Count!=descriptions)return false;
            foreach(var sample in samples)
            {
                if(sample.Type is not ("avc1" or "avc3" or "mp4a")||sample.End-sample.Start<8)return false;
                var reference=BinaryPrimitives.ReadUInt16BigEndian(bytes[(sample.Start+6)..]);
                if(reference==0||reference>refs)return false;
                if(sample.Type is "avc1" or "avc3")video=true;
            }
        }
        return video;
    }

    private static string TransportDigest(MediaContentPublication pub,string json)=>
        Digest(JsonSerializer.Serialize(new{pub.LibraryId,pub.PublicationId,pub.EvidenceDigest,pub.SourceProof,version=1,json}));

    private static bool ValidTransportEvidence(TransportEvidence r)=>
        r.ItemId>0&&r.FileId>0&&r.ItemRevision>=0&&r.FileRevision>=0&&r.Size is >0 and <=TransportMaxBytes&&
        r.WriteTicksUtc>0&&r.Path!=null&&r.Path.Length<=8192&&
        Path.GetExtension(r.Path).Equals(".mp4",StringComparison.OrdinalIgnoreCase)&&MediaScanRootPlan.IsCanonicalPath(r.Path)&&
        !r.Path.Contains(':')&&!r.Path.Contains('\\')&&r.Hash is {Length:64}&&r.Hash.All(Uri.IsHexDigit);

    private static TransportEvidence[]? ParseTransportManifest(MediaContentTransportManifest manifest,MediaContentPublication pub)
    {
        if(manifest.LibraryId!=pub.LibraryId||manifest.PublicationId!=pub.PublicationId||
            manifest.EvidenceJson==null||manifest.EvidenceJson.Length>ArtworkMaxJson||
            manifest.EvidenceDigest!=TransportDigest(pub,manifest.EvidenceJson))return null;
        try
        {
            var rows=JsonSerializer.Deserialize<TransportEvidence[]>(manifest.EvidenceJson);
            return rows!=null&&rows.Length<=TransportMaxFiles&&rows.All(r=>r!=null&&ValidTransportEvidence(r))&&
                rows.Sum(r=>r.Size)<=TransportBudget&&rows.Select(r=>r.FileId).Distinct().Count()==rows.Length?rows:null;
        }
        catch(JsonException){return null;}
    }

    private static bool TransportAllowed(TransportEvidence r,MediaContentPublishedRow item,MediaContentPublishedRow file,
        GradeContext context,GradeRoot source,MediaRootReadScope scope,MountService mount)
    {
        if(!ValidTransportEvidence(r))return false;
        return ExactPlaybackSourceAllowed(r.ItemId,r.ItemRevision,r.FileId,r.FileRevision,r.Path,r.Size,r.WriteTicksUtc,
            item,file,context,source,scope,mount);
    }

    private static bool ExactPlaybackSourceAllowed(long itemId,long itemRevision,long fileId,long fileRevision,string path,long size,long writeTicks,
        MediaContentPublishedRow item,MediaContentPublishedRow file,GradeContext context,GradeRoot source,MediaRootReadScope scope,MountService mount)
    {
        if(item.ItemId!=itemId||item.ItemRevision!=itemRevision||file.ItemId!=itemId||
            file.ItemRevision!=itemRevision||file.FileId!=fileId||file.FileRevision!=fileRevision||
            file.Path!=path||file.Size!=size||file.SourceWriteTicksUtc!=writeTicks||file.Audience=="blocked"||item.Audience=="blocked"||
            file.RootDraftId!=source.DraftId||file.RootIdentity!=source.Identity||file.RootVersion!=source.Version||
            file.Generation!=source.Generation||!MediaScanRootPlan.Contains(source.Path,path)||
            source.DraftId==0&&!scope.AllowsOwnedFile(item.LibraryId,path))return false;
        var ownKey=source.DraftId==0?$"primary:{item.LibraryId}":$"reservation:{source.DraftId}";
        var others=context.Ownership.Snapshot().Where(i=>i.LibraryId!=item.LibraryId||i.Key!=ownKey).Select(i=>i.Path).ToArray();
        var driver=mount.FindDriverForPath(path);
        return driver?.GetType().FullName=="OpenList.Drivers.Local.LocalDriver"&&
            ReferenceEquals(driver,mount.FindDriverForPath(source.Path))&&
            !others.Any(p=>!MediaScanRootPlan.IsCanonicalPath(p)||MediaActiveRootResolver.ContainsIgnoringCase(p,path))&&
            MediaCleanupService.NoLocalLink(mount,path,true)&&!MediaRootReservations.LocalOverlap(mount,path,others);
    }

    // Verify the complete snapshot before it leaves the authorization boundary;
    // a sent Range is sliced from this immutable private byte array, not from a
    // mutable VFS file opened after permission verification.
    internal static async Task<byte[]?> ReadTransportSourceAsync(TransportEvidence r,MountService mount,CancellationToken ct,bool checkHash=true)
    {
        try
        {
            if(!ValidTransportEvidence(r)||SourceWriteTicks(mount,r.Path,r.Size)!=r.WriteTicksUtc)return null;
            var bytes=new byte[(int)r.Size];
            // A browser requests init and media segments concurrently. Share
            // only read access; writers/deletes remain excluded on Windows,
            // and the exact full SHA/stat proof still gates every response.
            await using(var stream=mount.Root.OpenFile(new UPath(r.Path),FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                await stream.ReadExactlyAsync(bytes,ct);
                if(await stream.ReadAsync(new byte[1],ct)!=0)return null;
            }
            if(SourceWriteTicks(mount,r.Path,r.Size)!=r.WriteTicksUtc||!IsSelfContainedTransportMp4(bytes)||
                checkHash&&!Convert.ToHexString(SHA256.HashData(bytes)).Equals(r.Hash,StringComparison.Ordinal))return null;
            return bytes;
        }
        catch(Exception ex) when(ex is not OperationCanceledException){return null;}
    }

    private static async Task<MediaContentTransportManifest?> FreezeTransportAsync(MediaContentPublication pub,
        MediaContentPublishedRow[] evidence,GradeContext context,OpenListDbContext db,MountService mount,CancellationToken ct)
    {
        var owner=await db.Users.AsNoTracking().SingleOrDefaultAsync(u=>u.Id==pub.OwnerId&&!u.Disabled,ct);
        var metas=await db.Metas.AsNoTracking().OrderBy(m=>m.Id).Take(RuntimeMaxMetas+1).ToArrayAsync(ct);
        if(owner==null||metas.Length>RuntimeMaxMetas)return null;
        var scope=await MediaRootReadScope.CaptureAsync(db,mount,ct);
        var items=evidence.Where(r=>r.FileId==0).ToDictionary(r=>r.ItemId);
        var blocked=evidence.Where(r=>r.Audience=="blocked").Select(r=>r.ItemId).ToHashSet();
        var rows=new List<TransportEvidence>();long budget=TransportBudget;int attempts=0;
        foreach(var file in evidence.Where(r=>r.FileId!=0&&r.Path!=null).OrderBy(r=>r.FileId))
        {
            ct.ThrowIfCancellationRequested();
            if(rows.Count>=TransportMaxFiles||attempts>=32||budget<=0)break;
            if(blocked.Contains(file.ItemId)||!items.TryGetValue(file.ItemId,out var item)||file.FileRevision==null||
                file.Size is not (>0 and <=TransportMaxBytes)||file.Size>budget||file.SourceWriteTicksUtc==null)continue;
            var source=ArtworkSource(item,context,pub.OwnerId,owner.Id);
            var row=new TransportEvidence(file.ItemId,file.ItemRevision,file.FileId,file.FileRevision.Value,file.Path!,
                file.Size.Value,file.SourceWriteTicksUtc.Value,new string('0',64));
            if(source==null||!TransportAllowed(row,item,file,context,source,scope,mount)||
                !MetaAccess.CanAccess(owner,MetaAccess.FindNearest(metas,row.Path),row.Path,null))continue;
            attempts++;budget-=row.Size;
            var bytes=await ReadTransportSourceAsync(row,mount,ct,false);
            if(bytes!=null)rows.Add(row with{Hash=Convert.ToHexString(SHA256.HashData(bytes)),
                TranscodeEligible=mount.FindDriverForPath(row.Path) is IVideoTranscodeSwitch{VideoTranscodeEnabled:true}&&
                    DescribeProtectedTranscodeInput(bytes)!=null,
                HlsEligible=mount.FindDriverForPath(row.Path) is IVideoTranscodeSwitch{VideoTranscodeEnabled:true}&&
                    DescribeProtectedTranscodeInput(bytes,hls:true)!=null});
        }
        if(rows.Count==0)return null;
        var json=JsonSerializer.Serialize(rows);
        return new(){LibraryId=pub.LibraryId,PublicationId=pub.PublicationId,EvidenceJson=json,EvidenceDigest=TransportDigest(pub,json)};
    }

    private static async Task<bool> VerifyTransportManifestSourcesAsync(MediaContentTransportManifest manifest,MediaContentPublication pub,
        MountService mount,CancellationToken ct)
    {
        var rows=ParseTransportManifest(manifest,pub);
        if(rows==null)return false;
        foreach(var row in rows)
            if(await ReadTransportSourceAsync(row,mount,ct)==null)return false;
        return true;
    }

    private static async Task<TransportHint[]> CaptureTransportHintsAsync(MediaContentPublication pub,MediaContentPublishedRow[] snapshot,
        GradeContext context,User user,HashSet<long> readableItems,HashSet<long> readableFiles,Meta[] metas,MediaRootReadScope scope,
        OpenListDbContext db,MountService mount,CancellationToken ct)
    {
        if(user.Id<=0)return [];
        try
        {
            var manifest=await db.MediaContentTransportManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==pub.LibraryId,ct);
            if(manifest==null)return [];
            var rows=ParseTransportManifest(manifest,pub);
            if(rows==null)return [];
            var items=snapshot.Where(r=>r.FileId==0).ToDictionary(r=>r.ItemId);
            var files=snapshot.Where(r=>r.FileId!=0).ToDictionary(r=>r.FileId);
            var hints=new List<TransportHint>();
            foreach(var row in rows)
            {
                if(!readableItems.Contains(row.ItemId)||!readableFiles.Contains(row.FileId)||!items.TryGetValue(row.ItemId,out var item)||
                    !files.TryGetValue(row.FileId,out var file))continue;
                var source=ArtworkSource(item,context,pub.OwnerId,user.Id);
                if(source==null||!TransportAllowed(row,item,file,context,source,scope,mount)||
                    !MetaAccess.CanAccess(user,MetaAccess.FindNearest(metas,row.Path),row.Path,null)||
                    SourceWriteTicks(mount,row.Path,row.Size)!=row.WriteTicksUtc)continue;
                bool enabled=mount.FindDriverForPath(row.Path) is IVideoTranscodeSwitch{VideoTranscodeEnabled:true};
                hints.Add(new(row.FileId,manifest.EvidenceDigest,row.TranscodeEligible&&enabled,row.HlsEligible&&enabled));
            }
            return hints.ToArray();
        }
        catch(Exception ex) when(ex is not OperationCanceledException){return [];}
    }

    internal static async Task<(ContentPlaybackBinding Binding,TransportEvidence Evidence)?> ResolveTransportAsync(User actor,long item,long file,
        OpenListDbContext db,MountService mount,CancellationToken ct)
    {
        if(actor.Id<=0||actor.Disabled||item<=0||file<=0)return null;
        var scope=await CaptureContentReadScopeAsync(actor,db,mount,ct);
        if(!scope.Items.Contains(item)||!scope.Files.Contains(file))return null;
        var hint=scope.Transport.SingleOrDefault(r=>r.FileId==file);
        if(hint==null)return null;
        var library=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().Where(i=>i.Id==item).Select(i=>i.LibraryId).SingleOrDefaultAsync(ct);
        if(!scope.ProtectedLibraries.Contains(library))return null;
        var pub=await db.MediaContentPublications.AsNoTracking().SingleOrDefaultAsync(p=>p.LibraryId==library,ct);
        var manifest=await db.MediaContentTransportManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==library,ct);
        if(pub==null||manifest==null||manifest.EvidenceDigest!=hint.Digest)return null;
        var row=ParseTransportManifest(manifest,pub)?.SingleOrDefault(r=>r.FileId==file&&r.ItemId==item);
        if(row==null)return null;
        return (new(actor.Id,library,item,file,row.ItemRevision,row.FileRevision,pub.PublicationId,pub.EvidenceDigest,
            manifest.EvidenceDigest,scope.Digest),row);
    }
}
