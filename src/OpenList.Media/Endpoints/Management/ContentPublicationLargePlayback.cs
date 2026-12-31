using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Drivers;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Infrastructure.Thumbnails;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

internal sealed record LargePlaybackHint(long FileId,string Digest);

internal static partial class LibraryRootDraftEndpoints
{
    // Independent from the in-memory <=32 MiB transport manifest. The spool
    // is private, short lived and shared by freeze/generation (one globally).
    internal const int LargePlaybackMaxFiles=2;
    internal const long LargePlaybackBudget=768L*1024*1024;
    private static readonly SemaphoreSlim LargeSpoolBudget=new(1);
    private static readonly TimeSpan LargeHashTimeout=TimeSpan.FromSeconds(45);
    internal sealed record LargePlaybackEvidence(long ItemId,long ItemRevision,long FileId,long FileRevision,
        string Path,long Size,long WriteTicksUtc,NativeSourceSeal Seal,LargeMp4Profile Profile);

    private static string LargePlaybackDigest(MediaContentPublication pub,string json)=>
        Digest(JsonSerializer.Serialize(new{pub.LibraryId,pub.PublicationId,pub.EvidenceDigest,pub.SourceProof,
            kind="large-local-hls",version=1,json}));

    private static bool ValidLargeSeal(NativeSourceSeal? seal,long size)
    {
        var v=seal?.Version;
        return seal?.Sha256 is {Length:64} hash&&hash.All(Uri.IsHexDigit)&&hash==hash.ToUpperInvariant()&&
            v!=null&&v.Platform is "ntfs" or "ext"&&v.Size==size&&v.Volume is {Length:>0 and <=64}&&
            v.Volume.All(c=>Uri.IsHexDigit(c)||c==':')&&v.FileId is {Length:16 or 32}&&v.FileId.All(Uri.IsHexDigit)&&
            v.Change>0&&v.Write>0&&v.ChangeFraction is >=0 and <1_000_000_000&&v.WriteFraction is >=0 and <1_000_000_000;
    }

    private static bool ValidLargeProfile(LargeMp4Profile? profile,long size)=>
        profile!=null&&profile.SourceBytes==size&&profile.ChunkCount is >0 and <=50000&&
        profile.Input is { } p&&double.IsFinite(p.Seconds)&&p.Seconds is >=0.1 and <=ProtectedHlsMaxSeconds&&
        p.Width is >=2 and <=4096&&p.Height is >=2 and <=4096&&(long)p.Width*p.Height<=16_000_000;

    private static bool ValidLargePath(string? path)=>path!=null&&path.Length<=8192&&MediaScanRootPlan.IsCanonicalPath(path)&&
        !path.Contains(':')&&!path.Contains('\\')&&Path.GetExtension(path).Equals(".mp4",StringComparison.OrdinalIgnoreCase);

    private static bool ValidLargeEvidence(LargePlaybackEvidence r)=>
        r.ItemId>0&&r.ItemRevision>=0&&r.FileId>0&&r.FileRevision>=0&&
        r.Size is >TransportMaxBytes and <=BoundedNativeSourceHash.MaxBytes&&r.WriteTicksUtc>0&&ValidLargePath(r.Path)&&
        ValidLargeSeal(r.Seal,r.Size)&&ValidLargeProfile(r.Profile,r.Size);

    private static LargePlaybackEvidence[]? ParseLargePlaybackManifest(MediaContentLargePlaybackManifest manifest,MediaContentPublication pub)
    {
        if(manifest.LibraryId!=pub.LibraryId||manifest.PublicationId!=pub.PublicationId||
            manifest.EvidenceJson==null||manifest.EvidenceJson.Length>ArtworkMaxJson||
            manifest.EvidenceDigest!=LargePlaybackDigest(pub,manifest.EvidenceJson))return null;
        try
        {
            var rows=JsonSerializer.Deserialize<LargePlaybackEvidence[]>(manifest.EvidenceJson);
            return rows!=null&&rows.Length is >0 and <=LargePlaybackMaxFiles&&rows.All(r=>r!=null&&ValidLargeEvidence(r))&&
                rows.Sum(r=>r.Size)<=LargePlaybackBudget&&rows.Select(r=>r.FileId).Distinct().Count()==rows.Length?rows:null;
        }
        catch(JsonException){return null;}
    }

    // Caller must have independently resolved the exact published file/root,
    // ACL and no physical overlap before invoking this helper.
    private static string? LargePhysicalPath(MountService mount,string path,long size,long writeTicks)
    {
        try
        {
            if(!ValidLargePath(path)||size is <=TransportMaxBytes or >BoundedNativeSourceHash.MaxBytes||
                SourceWriteTicks(mount,path,size)!=writeTicks)return null;
            var driver=mount.FindDriverForPath(path);
            if(driver?.GetType().FullName!="OpenList.Drivers.Local.LocalDriver"||
                driver is not IFileSystemLocalPath local||driver is not IVideoTranscodeSwitch{VideoTranscodeEnabled:true}||
                !MediaCleanupService.NoLocalLink(mount,path,true)||
                !local.TryGetLocalPath(mount.ToDriverRelativePath(path),out var physical)||!Path.IsPathFullyQualified(physical))return null;
            return physical;
        }
        catch(Exception ex) when(ex is not OutOfMemoryException){return null;}
    }

    private static bool CurrentLargePlayback(LargePlaybackEvidence r,MountService mount)
    {
        if(!ValidLargeEvidence(r))return false;
        var physical=LargePhysicalPath(mount,r.Path,r.Size,r.WriteTicksUtc);
        return physical!=null&&BoundedNativeSourceHash.CurrentMatches(physical,r.Seal.Version)&&
            LargePhysicalPath(mount,r.Path,r.Size,r.WriteTicksUtc)==physical;
    }

    // Random create-new file, non-shared handle and delete-on-close; never
    // passes any resource/staging pathname or arbitrary flags to the decoder.
    private static FileStream CreateLargeSpool()
    {
        string path=Path.Combine(Path.GetTempPath(),"openlist-private-hls-"+Guid.NewGuid().ToString("N")+".bin");
        var opts=new FileStreamOptions{Mode=FileMode.CreateNew,Access=FileAccess.ReadWrite,Share=FileShare.None,
            BufferSize=BoundedNativeSourceHash.BufferSize,Options=FileOptions.Asynchronous|FileOptions.DeleteOnClose};
        if(!OperatingSystem.IsWindows())opts.UnixCreateMode=UnixFileMode.UserRead|UnixFileMode.UserWrite;
        return new FileStream(path,opts);
    }

    private static async Task<(NativeSourceSeal Seal,LargeMp4Profile Profile)?> ProbeLargeSourceAsync(
        string path,long size,long ticks,MountService mount,CancellationToken ct)
    {
        if(!await LargeSpoolBudget.WaitAsync(0,ct))return null;
        try
        {
            var physical=LargePhysicalPath(mount,path,size,ticks);
            if(physical==null)return null;
            await using var spool=CreateLargeSpool();
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(LargeHashTimeout);
            var seal=await BoundedNativeSourceHash.CaptureAsync(physical,size,deadline.Token,destination:spool);
            if(!ValidLargeSeal(seal,size)||spool.Length!=size||LargePhysicalPath(mount,path,size,ticks)!=physical)return null;
            spool.Position=0;
            var profile=DescribeLargeMp4(spool,ct);
            if(!ValidLargeProfile(profile,size)||!BoundedNativeSourceHash.CurrentMatches(physical,seal!.Version))return null;
            return (seal,profile!);
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){return null;}
        catch(Exception ex) when(ex is not OperationCanceledException and not OutOfMemoryException){return null;}
        finally{LargeSpoolBudget.Release();}
    }

    private static async Task<MediaContentLargePlaybackManifest?> FreezeLargePlaybackAsync(MediaContentPublication pub,
        MediaContentPublishedRow[] evidence,GradeContext context,OpenListDbContext db,MountService mount,CancellationToken ct)
    {
        var owner=await db.Users.AsNoTracking().SingleOrDefaultAsync(u=>u.Id==pub.OwnerId&&!u.Disabled,ct);
        var metas=await db.Metas.AsNoTracking().OrderBy(m=>m.Id).Take(RuntimeMaxMetas+1).ToArrayAsync(ct);
        if(owner==null||metas.Length>RuntimeMaxMetas)return null;
        var scope=await MediaRootReadScope.CaptureAsync(db,mount,ct);
        var items=evidence.Where(r=>r.FileId==0).ToDictionary(r=>r.ItemId);
        var blocked=evidence.Where(r=>r.Audience=="blocked").Select(r=>r.ItemId).ToHashSet();
        var rows=new List<LargePlaybackEvidence>();long budget=LargePlaybackBudget;int attempts=0;
        foreach(var file in evidence.Where(r=>r.FileId!=0&&r.Path!=null).OrderBy(r=>r.FileId))
        {
            ct.ThrowIfCancellationRequested();
            if(rows.Count>=LargePlaybackMaxFiles||attempts>=LargePlaybackMaxFiles||budget<=TransportMaxBytes)break;
            if(blocked.Contains(file.ItemId)||!items.TryGetValue(file.ItemId,out var item)||file.FileRevision==null||
                file.Size is not (>TransportMaxBytes and <=BoundedNativeSourceHash.MaxBytes)||file.Size>budget||
                file.SourceWriteTicksUtc==null||!ValidLargePath(file.Path))continue;
            var source=ArtworkSource(item,context,pub.OwnerId,owner.Id);
            if(source==null||!ExactPlaybackSourceAllowed(file.ItemId,file.ItemRevision,file.FileId,file.FileRevision.Value,
                file.Path!,file.Size.Value,file.SourceWriteTicksUtc.Value,item,file,context,source,scope,mount)||
                !MetaAccess.CanAccess(owner,MetaAccess.FindNearest(metas,file.Path!),file.Path!,null))continue;
            attempts++;budget-=file.Size.Value;
            var proof=await ProbeLargeSourceAsync(file.Path!,file.Size.Value,file.SourceWriteTicksUtc.Value,mount,ct);
            if(proof!=null)rows.Add(new(file.ItemId,file.ItemRevision,file.FileId,file.FileRevision.Value,file.Path!,
                file.Size.Value,file.SourceWriteTicksUtc.Value,proof.Value.Seal,proof.Value.Profile));
        }
        if(rows.Count==0)return null;
        var json=JsonSerializer.Serialize(rows);
        return new(){LibraryId=pub.LibraryId,PublicationId=pub.PublicationId,EvidenceJson=json,EvidenceDigest=LargePlaybackDigest(pub,json)};
    }

    private static async Task<bool> VerifyLargePlaybackManifestSourcesAsync(MediaContentLargePlaybackManifest manifest,
        MediaContentPublication pub,MountService mount,CancellationToken ct)
    {
        var rows=ParseLargePlaybackManifest(manifest,pub);
        if(rows==null||!await LargeSpoolBudget.WaitAsync(0,ct))return false;
        try
        {
            foreach(var row in rows)
            {
                var physical=LargePhysicalPath(mount,row.Path,row.Size,row.WriteTicksUtc);
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(LargeHashTimeout);
                if(physical==null||await BoundedNativeSourceHash.CaptureAsync(physical,row.Size,deadline.Token,row.Seal)==null||
                    !CurrentLargePlayback(row,mount))return false;
            }
            return true;
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){return false;}
        finally{LargeSpoolBudget.Release();}
    }

    private static async Task<LargePlaybackHint[]> CaptureLargePlaybackHintsAsync(MediaContentPublication pub,
        MediaContentPublishedRow[] snapshot,GradeContext context,User user,HashSet<long> readableItems,HashSet<long> readableFiles,
        Meta[] metas,MediaRootReadScope scope,OpenListDbContext db,MountService mount,CancellationToken ct)
    {
        if(user.Id<=0)return [];
        try
        {
            var manifest=await db.MediaContentLargePlaybackManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==pub.LibraryId,ct);
            if(manifest==null)return [];
            var rows=ParseLargePlaybackManifest(manifest,pub);
            if(rows==null)return [];
            var items=snapshot.Where(r=>r.FileId==0).ToDictionary(r=>r.ItemId);
            var files=snapshot.Where(r=>r.FileId!=0).ToDictionary(r=>r.FileId);
            var hints=new List<LargePlaybackHint>();
            foreach(var row in rows)
            {
                if(!readableItems.Contains(row.ItemId)||!readableFiles.Contains(row.FileId)||!items.TryGetValue(row.ItemId,out var item)||
                    !files.TryGetValue(row.FileId,out var file))continue;
                var source=ArtworkSource(item,context,pub.OwnerId,user.Id);
                if(source==null||!ExactPlaybackSourceAllowed(row.ItemId,row.ItemRevision,row.FileId,row.FileRevision,row.Path,row.Size,row.WriteTicksUtc,
                    item,file,context,source,scope,mount)||!MetaAccess.CanAccess(user,MetaAccess.FindNearest(metas,row.Path),row.Path,null)||
                    !CurrentLargePlayback(row,mount))continue;
                hints.Add(new(row.FileId,manifest.EvidenceDigest));
            }
            return hints.ToArray();
        }
        catch(Exception ex) when(ex is not OperationCanceledException and not OutOfMemoryException){return [];}
    }

    internal static async Task<(ContentPlaybackBinding Binding,LargePlaybackEvidence Evidence)?> ResolveLargePlaybackAsync(
        User actor,long item,long file,OpenListDbContext db,MountService mount,CancellationToken ct)
    {
        if(actor.Id<=0||actor.Disabled||item<=0||file<=0)return null;
        var scope=await CaptureContentReadScopeAsync(actor,db,mount,ct);
        if(!scope.Items.Contains(item)||!scope.Files.Contains(file))return null;
        var hint=scope.LargePlayback.SingleOrDefault(r=>r.FileId==file);
        if(hint==null)return null;
        var library=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().Where(i=>i.Id==item).Select(i=>i.LibraryId).SingleOrDefaultAsync(ct);
        if(!scope.ProtectedLibraries.Contains(library))return null;
        var pub=await db.MediaContentPublications.AsNoTracking().SingleOrDefaultAsync(p=>p.LibraryId==library,ct);
        var manifest=await db.MediaContentLargePlaybackManifests.AsNoTracking().SingleOrDefaultAsync(m=>m.LibraryId==library,ct);
        if(pub==null||manifest==null||manifest.EvidenceDigest!=hint.Digest)return null;
        var row=ParseLargePlaybackManifest(manifest,pub)?.SingleOrDefault(r=>r.FileId==file&&r.ItemId==item);
        if(row==null||!CurrentLargePlayback(row,mount))return null;
        return (new(actor.Id,library,item,file,row.ItemRevision,row.FileRevision,pub.PublicationId,pub.EvidenceDigest,
            manifest.EvidenceDigest,scope.Digest,LargeSource:true),row);
    }

    // Full exact content hash before generation, native identity/version before
    // and after, and an independently parsed private spool. Later segments use
    // immutable generated bytes only; any current native/ACL mismatch revokes.
    internal static async Task<byte[]?> GenerateLargePlaybackAsync(LargePlaybackEvidence row,MountService mount,
        FfmpegProcessRunner runner,string executable,CancellationToken ct)
    {
        if(!ValidLargeEvidence(row)||!await LargeSpoolBudget.WaitAsync(0,ct))return null;
        try
        {
            var physical=LargePhysicalPath(mount,row.Path,row.Size,row.WriteTicksUtc);
            if(physical==null)return null;
            await using var spool=CreateLargeSpool();
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(LargeHashTimeout);
            var seal=await BoundedNativeSourceHash.CaptureAsync(physical,row.Size,deadline.Token,row.Seal,spool);
            if(seal!=row.Seal||spool.Length!=row.Size||!CurrentLargePlayback(row,mount))return null;
            spool.Position=0;
            var profile=DescribeLargeMp4(spool,ct);
            if(profile!=row.Profile)return null;
            var output=await runner.RunBoundedPipeAsync(executable,ProtectedTranscodeArguments(profile.Input,hls:true),
                spool,row.Size,ProtectedTranscodeMaxOutput,TimeSpan.FromSeconds(90),ct);
            if(output==null||!CurrentLargePlayback(row,mount))return null;
            var info=InspectProtectedTranscodeFragment(output,hls:true);
            return info!=null&&Math.Abs(info.Seconds-profile.Input.Seconds)<=0.5&&info.HasAudio==profile.Input.HasAudio?output:null;
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){return null;}
        catch(Exception ex) when(ex is not OperationCanceledException and not OutOfMemoryException){return null;}
        finally{LargeSpoolBudget.Release();}
    }
}
