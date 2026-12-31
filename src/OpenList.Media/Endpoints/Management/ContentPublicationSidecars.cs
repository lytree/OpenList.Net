using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Drivers;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Media.Endpoints;

internal sealed record SidecarHint(long ItemId,string Id,string Digest,string Kind);
internal sealed record ProtectedClientSubtitleTrack(string Id,long FileId,string Format);

internal static partial class LibraryRootDraftEndpoints
{
    private const int SidecarMaxFiles=64, SidecarMaxBytes=2*1024*1024, SidecarMaxEntries=4096, SidecarMaxDirectories=128;
    private const long SidecarBudget=32*1024*1024;
    private sealed record SidecarEvidence(string Id,long ItemId,long ItemRevision,long FileId,long FileRevision,
        string VideoPath,string Path,string Kind,string Format,long Size,long WriteTicksUtc,string Hash);
    private static string SidecarDigest(MediaContentPublication pub,string json)
        =>Digest(JsonSerializer.Serialize(new{pub.LibraryId,pub.PublicationId,pub.EvidenceDigest,pub.SourceProof,version=1,json}));

    // No arbitrary sidecar paths. Match one unambiguous actual video name and
    // explicitly supported subtitle language variants or danmaku suffixes.
    private static bool MatchesSidecar(string name,string video,out string kind,out string format)
    {
        kind="";format=Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
        var stem=Path.GetFileNameWithoutExtension(video);
        var sideStem=Path.GetFileNameWithoutExtension(name);
        if(format is "srt" or "vtt")
        {
            kind="subtitle";
            if(sideStem.Equals(stem,StringComparison.OrdinalIgnoreCase))return true;
            return sideStem.StartsWith(stem+".",StringComparison.OrdinalIgnoreCase)&&
                Regex.IsMatch(sideStem[(stem.Length+1)..],@"^(?:zh(?:-cn|-tw)?|chs|cht|en(?:-us|-gb)?|eng|ja|jpn|ko|kor)$",
                    RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        }
        if(format is "xml" or "json")
        {
            kind="danmaku";
            return sideStem.Equals(stem+".danmaku",StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private static string[]? ReadSidecarDirectory(string video,MountService mount,ref int remaining)
    {
        try
        {
            var driver=mount.FindDriverForPath(video);
            if(driver?.GetType().FullName!="OpenList.Drivers.Local.LocalDriver"||
                driver is not IFileSystemLocalPath local||!MediaCleanupService.NoLocalLink(mount,video,true)||
                !local.TryGetLocalPath(mount.ToDriverRelativePath(video),out var physical))return null;
            var parent=Path.GetDirectoryName(physical);
            if(parent==null)return null;
            var names=new List<string>();
            foreach(var entry in Directory.EnumerateFileSystemEntries(parent))
            {
                if(remaining--<=0)return null;
                names.Add(Path.GetFileName(entry));
            }
            return names.ToArray();
        }
        catch(Exception ex) when(ex is not OperationCanceledException){return null;}
    }

    private static bool SidecarAllowed(SidecarEvidence row,MediaContentPublishedRow item,MediaContentPublishedRow file,
        GradeContext context,GradeRoot source,MediaRootReadScope readable,MountService mount,string[] names)
    {
        if(item.Path==null||file.Path!=row.VideoPath||file.FileId!=row.FileId||file.FileRevision!=row.FileRevision||
            file.ItemRevision!=row.ItemRevision||item.ItemRevision!=row.ItemRevision||file.ItemId!=item.ItemId||
            file.RootDraftId!=source.DraftId||file.RootIdentity!=source.Identity||file.RootVersion!=source.Version||
            file.Generation!=source.Generation||file.Audience=="blocked"||item.Audience=="blocked"||
            !MediaScanRootPlan.Contains(source.Path,row.VideoPath)||!MediaNaming.IsVideoFile(row.VideoPath)||
            row.Path.Length>8192||!MediaScanRootPlan.IsCanonicalPath(row.Path)||row.Path.Contains(':')||row.Path.Contains('\\')||
            !MediaScanRootPlan.Contains(source.Path,row.Path)||ParentOfArtwork(row.Path)!=ParentOfArtwork(row.VideoPath)||
            source.DraftId==0&&!readable.AllowsOwnedFile(item.LibraryId,row.Path))return false;
        string filename=Path.GetFileName(row.Path), video=Path.GetFileName(row.VideoPath);
        if(!MatchesSidecar(filename,video,out var kind,out var format)||kind!=row.Kind||format!=row.Format||
            names.Count(n=>n.Equals(filename,StringComparison.OrdinalIgnoreCase))!=1||!names.Contains(filename,StringComparer.Ordinal)||
            names.Count(n=>MediaNaming.IsVideoFile(n)&&MatchesSidecar(filename,n,out _,out _))!=1||
            !names.Contains(video,StringComparer.Ordinal))return false;
        string ownKey=source.DraftId==0?$"primary:{item.LibraryId}":$"reservation:{source.DraftId}";
        var others=context.Ownership.Snapshot().Where(r=>r.LibraryId!=item.LibraryId||r.Key!=ownKey).Select(r=>r.Path).ToArray();
        var driver=mount.FindDriverForPath(row.Path);
        return driver?.GetType().FullName=="OpenList.Drivers.Local.LocalDriver"&&
            ReferenceEquals(driver,mount.FindDriverForPath(row.VideoPath))&&ReferenceEquals(driver,mount.FindDriverForPath(source.Path))&&
            !others.Any(r=>!MediaScanRootPlan.IsCanonicalPath(r)||MediaActiveRootResolver.ContainsIgnoringCase(r,row.Path))&&
            MediaCleanupService.NoLocalLink(mount,row.Path,true)&&!MediaRootReservations.LocalOverlap(mount,row.Path,others);
    }

    private static bool ValidDanmakuParam(string? value)
    {
        var p=value?.Split(',');
        return p is {Length:>=4 and <=16}&&double.TryParse(p[0],NumberStyles.Float,CultureInfo.InvariantCulture,out var t)&&
            double.IsFinite(t)&&t>=0&&t<=864000&&int.TryParse(p[1],out var mode)&&mode is >=1 and <=8&&
            int.TryParse(p[2],out var size)&&size is >=1 and <=128&&int.TryParse(p[3],out var color)&&color is >=0 and <=16777215;
    }

    private static bool ValidSidecar(string format,byte[] bytes)
    {
        try
        {
            string text=new UTF8Encoding(false,true).GetString(bytes).TrimStart('\uFEFF');
            if(text.Contains('\0')||text.Any(c=>char.IsControl(c)&&c is not ('\r' or '\n' or '\t')))return false;
            if(format is "srt" or "vtt")
            {
                string normalized=text.Replace("\r\n","\n").Replace('\r','\n').Trim();
                if(format=="vtt")
                {
                    if(!normalized.StartsWith("WEBVTT\n",StringComparison.Ordinal)&&!normalized.StartsWith("WEBVTT ",StringComparison.Ordinal))return false;
                    int header=normalized.IndexOf("\n\n",StringComparison.Ordinal);
                    if(header<0)return false;
                    normalized=normalized[(header+2)..];
                }
                var blocks=Regex.Split(normalized,@"\n[ \t]*\n+");
                if(blocks.Length is <1 or >10000)return false;
                foreach(var block in blocks)
                {
                    var lines=block.Split('\n');
                    int i=lines[0].Contains("-->",StringComparison.Ordinal)?0:1;
                    if(lines.Length<=i+1||format=="srt"&&i==1&&!int.TryParse(lines[0],out _)||
                        !Regex.IsMatch(lines[i],format=="srt"
                            ?@"^\d{2}:[0-5]\d:[0-5]\d,\d{3}\s+-->\s+\d{2}:[0-5]\d:[0-5]\d,\d{3}$"
                            :@"^(?:\d{2,}:)?[0-5]\d:[0-5]\d\.\d{3}\s+-->\s+(?:\d{2,}:)?[0-5]\d:[0-5]\d\.\d{3}$")||
                        lines.Skip(i+1).All(string.IsNullOrWhiteSpace))return false;
                }
                return true;
            }
            if(format=="xml")
            {
                using var reader=XmlReader.Create(new StringReader(text),new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,
                    XmlResolver=null,MaxCharactersInDocument=SidecarMaxBytes,IgnoreComments=true,IgnoreProcessingInstructions=false});
                // Stream structure first; a malicious deeply nested XML must not
                // allocate a full document or exploit recursive traversal.
                int count=0, cues=0;
                while(reader.Read())
                {
                    if(++count>100000||reader.Depth>2)return false;
                    if(reader.NodeType==XmlNodeType.ProcessingInstruction)return false;
                    if(reader.NodeType!=XmlNodeType.Element)continue;
                    if(reader.Depth==0&&reader.Name!="i")return false;
                    if(reader.Depth==1)
                    {
                        if(reader.Name=="d")
                        {
                            if(!ValidDanmakuParam(reader.GetAttribute("p"))||++cues>20000)return false;
                        }
                        else if(reader.Name is not ("chatserver" or "chatid" or "mission" or "maxlimit" or "state" or "real_name" or "source"))return false;
                    }
                    if(reader.Depth>=2)return false;
                }
                return cues>0;
            }
            if(format!="json")return false;
            using var doc=JsonDocument.Parse(text,new JsonDocumentOptions{MaxDepth=4});
            var list=doc.RootElement;
            if(list.ValueKind==JsonValueKind.Object)
            {
                if(list.EnumerateObject().Count()!=1||!list.TryGetProperty("danmaku",out list))return false;
            }
            if(list.ValueKind!=JsonValueKind.Array||list.GetArrayLength() is <1 or >20000)return false;
            foreach(var cue in list.EnumerateArray())
            {
                if(cue.ValueKind!=JsonValueKind.Object||cue.EnumerateObject().Count()!=2||
                    !cue.TryGetProperty("c",out var c)||c.ValueKind!=JsonValueKind.String||!ValidDanmakuParam(c.GetString())||
                    !cue.TryGetProperty("m",out var m)||m.ValueKind!=JsonValueKind.String||string.IsNullOrWhiteSpace(m.GetString()))return false;
            }
            return true;
        }
        catch(Exception ex) when(ex is DecoderFallbackException or JsonException or XmlException or ArgumentException){return false;}
    }

    private static async Task<(SidecarEvidence Proof,byte[] Bytes)?> ReadSidecarAsync(SidecarEvidence row,MountService mount,CancellationToken ct)
    {
        try
        {
            if(row.Size<=0||row.Size>SidecarMaxBytes||SourceWriteTicks(mount,row.Path,row.Size)!=row.WriteTicksUtc)return null;
            var bytes=new byte[(int)row.Size];
            await using(var stream=mount.Root.OpenFile(new UPath(row.Path),FileMode.Open,FileAccess.Read))
            {
                await stream.ReadExactlyAsync(bytes,ct);
                if(await stream.ReadAsync(new byte[1],ct)!=0)return null;
            }
            if(SourceWriteTicks(mount,row.Path,row.Size)!=row.WriteTicksUtc||!ValidSidecar(row.Format,bytes))return null;
            return (row with {Hash=Convert.ToHexString(SHA256.HashData(bytes))},bytes);
        }
        catch(Exception ex) when(ex is not OperationCanceledException){return null;}
    }

    private static SidecarEvidence[]? ParseSidecarManifest(MediaContentSidecarManifest manifest,MediaContentPublication pub)
    {
        if(manifest.LibraryId!=pub.LibraryId||manifest.PublicationId!=pub.PublicationId||
            manifest.EvidenceJson.Length>ArtworkMaxJson||manifest.EvidenceDigest!=SidecarDigest(pub,manifest.EvidenceJson))return null;
        try
        {
            var rows=JsonSerializer.Deserialize<SidecarEvidence[]>(manifest.EvidenceJson);
            if(rows==null||rows.Length>SidecarMaxFiles||rows.Any(r=>r==null||!Guid.TryParseExact(r.Id,"N",out _)||
                r.ItemId<=0||r.FileId<=0||r.Size is <=0 or >SidecarMaxBytes||r.Hash?.Length!=64||r.Path==null||r.VideoPath==null||
                !(r.Kind=="subtitle"&&r.Format is "srt" or "vtt"||r.Kind=="danmaku"&&r.Format is "xml" or "json"))||
                rows.Sum(r=>r.Size)>SidecarBudget||rows.Select(r=>r.Id).Distinct().Count()!=rows.Length||
                rows.Select(r=>r.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=rows.Length)return null;
            return rows;
        }
        catch(JsonException){return null;}
    }

    private static async Task<MediaContentSidecarManifest?> FreezeSidecarsAsync(MediaContentPublication pub,MediaContentPublishedRow[] evidence,
        GradeContext context,OpenListDbContext db,MountService mount,CancellationToken ct)
    {
        var owner=await db.Users.AsNoTracking().SingleOrDefaultAsync(u=>u.Id==pub.OwnerId&&!u.Disabled,ct);
        var metas=await db.Metas.AsNoTracking().OrderBy(m=>m.Id).Take(RuntimeMaxMetas+1).ToArrayAsync(ct);
        if(owner==null||metas.Length>RuntimeMaxMetas)return null;
        var scope=await MediaRootReadScope.CaptureAsync(db,mount,ct);
        var items=evidence.Where(r=>r.FileId==0).ToDictionary(r=>r.ItemId);
        var blocked=evidence.Where(r=>r.Audience=="blocked").Select(r=>r.ItemId).ToHashSet();
        var dirs=new Dictionary<string,string[]?>(StringComparer.Ordinal);
        var rows=new List<SidecarEvidence>();
        int remaining=SidecarMaxEntries,attempts=0;
        long budget=SidecarBudget;
        foreach(var file in evidence.Where(r=>r.FileId!=0&&r.Path!=null))
        {
            ct.ThrowIfCancellationRequested();
            if(rows.Count>=SidecarMaxFiles||attempts>=128||budget<=0)break;
            if(blocked.Contains(file.ItemId)||!items.TryGetValue(file.ItemId,out var item)||file.FileRevision==null)continue;
            var source=ArtworkSource(item,context,pub.OwnerId,owner.Id);
            if(source==null||!MediaNaming.IsVideoFile(file.Path!)||!MetaAccess.CanAccess(owner,MetaAccess.FindNearest(metas,file.Path!),file.Path!,null))continue;
            var dir=ParentOfArtwork(file.Path!);
            if(!dirs.TryGetValue(dir,out var names))
            {
                if(dirs.Count>=SidecarMaxDirectories||remaining<=0)continue;
                dirs[dir]=names=ReadSidecarDirectory(file.Path!,mount,ref remaining);
            }
            if(names==null)continue;
            foreach(var name in names.Order(StringComparer.Ordinal))
            {
                if(rows.Count>=SidecarMaxFiles||attempts>=128||budget<=0)break;
                if(!MatchesSidecar(name,file.Path!,out var kind,out var format))continue;
                var path=dir.TrimEnd('/')+"/"+name;
                var row=new SidecarEvidence(Guid.NewGuid().ToString("N"),file.ItemId,item.ItemRevision,file.FileId,file.FileRevision.Value,
                    file.Path!,path,kind,format,0,0,"");
                if(!SidecarAllowed(row,item,file,context,source,scope,mount,names)||
                    !MetaAccess.CanAccess(owner,MetaAccess.FindNearest(metas,path),path,null))continue;
                attempts++;
                long size;
                try{size=mount.Root.GetFileEntry(new UPath(path)).Length;}
                catch(Exception ex) when(ex is not OperationCanceledException){continue;}
                if(size<=0||size>SidecarMaxBytes||size>budget)continue;
                budget-=size;
                var stamp=SourceWriteTicks(mount,path,size);
                if(stamp==null)continue;
                var read=await ReadSidecarAsync(row with{Size=size,WriteTicksUtc=stamp.Value},mount,ct);
                if(read!=null)rows.Add(read.Value.Proof);
            }
        }
        if(rows.Count==0)return null;
        var json=JsonSerializer.Serialize(rows);
        return json.Length>ArtworkMaxJson?null:new(){LibraryId=pub.LibraryId,PublicationId=pub.PublicationId,EvidenceJson=json,EvidenceDigest=SidecarDigest(pub,json)};
    }

    private static async Task<bool> VerifySidecarManifestSourcesAsync(MediaContentSidecarManifest manifest,MediaContentPublication pub,
        MountService mount,CancellationToken ct)
    {
        var rows=ParseSidecarManifest(manifest,pub);
        if(rows==null)return false;
        foreach(var row in rows)
        {
            var read=await ReadSidecarAsync(row,mount,ct);
            if(read==null||read.Value.Proof!=row)return false;
        }
        return true;
    }

    private static async Task<SidecarHint[]> CaptureSidecarHintsAsync(MediaContentPublication pub,MediaContentPublishedRow[] snapshot,
        GradeContext context,User user,HashSet<long> readableItems,HashSet<long> readableFiles,Meta[] metas,MediaRootReadScope scope,
        OpenListDbContext db,MountService mount,CancellationToken ct)
    {
        try
        {
            var manifest=await db.MediaContentSidecarManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==pub.LibraryId,ct);
            if(manifest==null)return [];
            var rows=ParseSidecarManifest(manifest,pub);
            if(rows==null)return [];
            var items=snapshot.Where(r=>r.FileId==0).ToDictionary(r=>r.ItemId);
            var files=snapshot.Where(r=>r.FileId!=0).ToDictionary(r=>r.FileId);
            var dirs=new Dictionary<string,string[]?>(StringComparer.Ordinal);
            var hints=new List<SidecarHint>();
            int remaining=SidecarMaxEntries;
            foreach(var row in rows)
            {
                if(!readableItems.Contains(row.ItemId)||!readableFiles.Contains(row.FileId)||!items.TryGetValue(row.ItemId,out var item)||
                    !files.TryGetValue(row.FileId,out var file))continue;
                var source=ArtworkSource(item,context,pub.OwnerId,user.Id);
                if(source==null||!MetaAccess.CanAccess(user,MetaAccess.FindNearest(metas,row.Path),row.Path,null)||
                    SourceWriteTicks(mount,row.Path,row.Size)!=row.WriteTicksUtc)continue;
                var dir=ParentOfArtwork(row.VideoPath);
                if(!dirs.TryGetValue(dir,out var names))dirs[dir]=names=ReadSidecarDirectory(row.VideoPath,mount,ref remaining);
                if(names==null||!SidecarAllowed(row,item,file,context,source,scope,mount,names))continue;
                hints.Add(new(row.ItemId,row.Id,manifest.EvidenceDigest,row.Kind));
            }
            return hints.ToArray();
        }
        catch(Exception ex) when(ex is not OperationCanceledException){return [];}
    }

    private static async Task<SidecarEvidence[]> CurrentSidecarsAsync(long id,string kind,OpenListDbContext db,CancellationToken ct)
    {
        if(!db.ContentReadableItems.Contains(id))return [];
        var lib=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().Where(i=>i.Id==id).Select(i=>i.LibraryId).SingleOrDefaultAsync(ct);
        if(!db.ContentProtectedLibraries.Contains(lib))return [];
        var pub=await db.MediaContentPublications.AsNoTracking().SingleOrDefaultAsync(p=>p.LibraryId==lib,ct);
        var manifest=await db.MediaContentSidecarManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==lib,ct);
        if(pub==null||manifest==null)return [];
        return ParseSidecarManifest(manifest,pub)?.Where(r=>r.ItemId==id&&r.Kind==kind&&
            db.ContentReadableFiles.Contains(r.FileId)&&db.ContentSidecarEvidence.GetValueOrDefault(r.Id)==manifest.EvidenceDigest).ToArray()??[];
    }

    internal static async Task<IResult> ListPublishedSidecarsAsync(long id,string kind,OpenListDbContext db,HttpContext http)
    {
        var rows=await CurrentSidecarsAsync(id,kind,db,http.RequestAborted);
        http.Response.Headers.CacheControl="no-store";
        return kind=="subtitle"
            ?Results.Ok(Resp<List<ItemSubtitleFile>>.Ok(rows.Select(r=>new ItemSubtitleFile{Path="published:"+r.Id,Name=Path.GetFileName(r.Path),Format=r.Format,VideoPath=r.VideoPath}).ToList()))
            :Results.Ok(Resp<List<ItemDanmakuFile>>.Ok(rows.Select(r=>new ItemDanmakuFile{Path="published:"+r.Id,Name=Path.GetFileName(r.Path),Format=r.Format,VideoPath=r.VideoPath}).ToList()));
    }

    // File-specific narrow DTO for the separately authorized client extension.
    // No source path, URL, video filename or legacy fallback is returned.
    internal static async Task<ProtectedClientSubtitleTrack[]> ListProtectedClientSubtitlesAsync(
        long item,long file,OpenListDbContext db,CancellationToken ct)
    {
        if(item<=0||file<=0||!db.ContentReadableFiles.Contains(file))return [];
        return (await CurrentSidecarsAsync(item,"subtitle",db,ct)).Where(r=>r.FileId==file)
            .Select(r=>new ProtectedClientSubtitleTrack(r.Id,r.FileId,r.Format)).OrderBy(r=>r.Id,StringComparer.Ordinal).ToArray();
    }

    internal static Task<IResult> ServePublishedSidecarAsync(long id,string kind,string key,OpenListDbContext db,MountService mount,HttpContext http)
        =>ServePublishedSidecarWithProofAsync(id,kind,key,null,db,mount,http,()=>MediaEndpoints.VerifyContentReadBeforeBytesAsync(http));

    internal static async Task<IResult> ServePublishedSidecarWithProofAsync(long id,string kind,string key,long? requiredFile,
        OpenListDbContext db,MountService mount,HttpContext http,Func<Task<bool>> verify)
    {
        if(!key.StartsWith("published:",StringComparison.Ordinal)||!Guid.TryParseExact(key[10..],"N",out _))return Results.NotFound();
        var ct=http.RequestAborted;
        try
        {
            var record=(await CurrentSidecarsAsync(id,kind,db,ct)).SingleOrDefault(r=>key=="published:"+r.Id&&(!requiredFile.HasValue||r.FileId==requiredFile.Value));
            if(record==null||!await verify())return Results.NotFound();
            var read=await ReadSidecarAsync(record,mount,ct);
            if(read==null||read.Value.Proof!=record||!await verify()||
                !(await CurrentSidecarsAsync(id,kind,db,ct)).Contains(record))return Results.NotFound();
            http.Response.Headers.CacheControl="no-store";
            http.Response.Headers.XContentTypeOptions="nosniff";
            return Results.File(read.Value.Bytes,"text/plain; charset=utf-8");
        }
        catch(Exception ex) when(ex is not OperationCanceledException){return Results.NotFound();}
    }
}
