using Microsoft.EntityFrameworkCore;
using OpenList.Core.Drivers;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Media.Endpoints;

// The compatibility client receives only legacy libraries. This is a denial
// scope, not a grant to any published item. Never use a publication row as
// authority for legacy paths, or a legacy session as a playback grant.
internal sealed class JellyfinLegacyPublicationScope(
    long[] excludedLibraries,
    Dictionary<long, MountScopeSnapshot> allowedLegacy,
    string[] protectedPaths,
    JellyfinPhysicalNamespace? physicalNamespace,
    JellyfinPhysicalNamespace.Location[] protectedLocations,
    MediaRootReadScope? readable,
    MediaRootMountCatalog? catalog,
    MountService mount,
    Meta[] metas)
{
    internal bool Mixed => excludedLibraries.Length != 0;
    internal bool Excluded(long id) => Mixed && !allowedLegacy.ContainsKey(id);
    internal void Apply(OpenListDbContext db) =>
        new ContentReadScope(excludedLibraries, [], [], [], "jellyfin-legacy-only").Apply(db);

    private string? PhysicalFile(long library, string path, User user)
    {
        if (!allowedLegacy.TryGetValue(library, out var root) ||
            readable==null||catalog==null||!MediaScanRootPlan.IsCanonicalPath(path)||
            !readable.AllowsOwnedFile(library,path)||
            !MetaAccess.CanAccess(user,MetaAccess.FindNearest(metas,path),path,null)||
            protectedPaths.Any(p=>MediaRootReservations.Overlaps(p,path))||
            mount.ValidateScope(root,catalog.Enabled).State!=MountScopeStates.Ok||
            mount.FindDriverForPath(path) is not IFileSystemLocalPath local||
            local.GetType().FullName!="OpenList.Drivers.Local.LocalDriver"||
            !MediaCleanupService.NoLocalLink(mount,path,true)||
            MediaRootReservations.LocalOverlap(mount,path,protectedPaths)||
            !local.TryMapLocalPath(mount.ToDriverRelativePath(path),out var physical))return null;
        var full=Path.GetFullPath(physical);
        var location=physicalNamespace?.Resolve(full);
        return location!=null&&!protectedLocations.Any(p=>p.Overlaps(location))?full:null;
    }

    internal sealed class Opened(FileStream bytes,string physical,NativeSourceVersion version,
        Func<string?> current)
    {
        internal FileStream Bytes => bytes;
        internal bool StillCurrent() =>
            string.Equals(current(),physical,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)&&
            NativeSourceVersionReader.Capture(bytes.SafeFileHandle)==version&&
            BoundedNativeSourceHash.CurrentMatches(physical,version);
    }

    internal Opened? Open(long library,string path,User user)
    {
        FileStream? file=null;
        try
        {
            var physical=PhysicalFile(library,path,user);
            if(physical==null)return null;
            file=new FileStream(physical,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.Asynchronous);
            var version=NativeSourceVersionReader.Capture(file.SafeFileHandle);
            if(version==null||version.Size!=file.Length||physicalNamespace?.Resolve(physical)?.MatchesNative(version)!=true)return null;
            var opened=new Opened(file,physical,version,()=>PhysicalFile(library,path,user));
            if(!opened.StillCurrent())return null;
            file=null;
            return opened;
        }
        catch(Exception ex) when(ex is not OperationCanceledException and not OutOfMemoryException){return null;}
        finally{file?.Dispose();}
    }

    internal bool CanRead(long library,string path,User user)
    {
        if(!Mixed)return true;
        var opened=Open(library,path,user);
        if(opened==null)return false;
        using(opened.Bytes)return opened.StillCurrent();
    }

    internal async Task<byte[]?> ReadSmallAsync(long library,string path,User user,long max,CancellationToken ct)
    {
        var opened=Open(library,path,user);
        if(opened==null)return null;
        await using var stream=opened.Bytes;
        if(stream.Length<=0||stream.Length>max)return null;
        var bytes=new byte[(int)stream.Length];
        try
        {
            await stream.ReadExactlyAsync(bytes,ct);
            return opened.StillCurrent()&&stream.ReadByte()==-1?bytes:null;
        }
        catch(IOException){return null;}
    }
}

internal static partial class LibraryRootDraftEndpoints
{
    // A changed/unknown publication root must not be interpreted as ordinary.
    // Bounds deliberately conservative until unrestricted client support.
    internal static async Task<JellyfinLegacyPublicationScope?> CaptureJellyfinLegacyScopeAsync(
        OpenListDbContext db,MountService mount,CancellationToken ct)
    {
        var pubs=await db.MediaContentPublications.AsNoTracking().OrderBy(p=>p.LibraryId)
            .Take(RuntimeMaxLibraries+1).ToArrayAsync(ct);
        var protectedIds=await ProtectedPublicationLibraryIdsAsync(db,ct);
        if(protectedIds.Length==0)return new([],[],[],null,[],null,null,mount,[]);
        // No serving header means its historical root cannot be proven. Fail the
        // compatibility request closed instead of guessing ordinary ownership.
        if(pubs.Length>RuntimeMaxLibraries||!protectedIds.SequenceEqual(pubs.Select(p=>p.LibraryId)))return null;
        const int maxLibraries=256,maxPaths=256;
        var libraries=await db.MediaLibraries.AsNoTracking().OrderBy(l=>l.Id)
            .Take(maxLibraries+1).ToArrayAsync(ct);
        if(libraries.Length>maxLibraries)return null;
        var catalog=await MediaRootMountCatalog.LoadAsync(db,ct);
        var protectedPaths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var excluded=pubs.Select(p=>p.LibraryId).ToHashSet();
        foreach(var pub in pubs)
        {
            try
            {
                var context=await GradeContextAsync(pub.LibraryId,pub.OwnerId,db,mount,ct);
                if(context==null||context.Incomplete||context.Library.RootIdentity!=pub.PrimaryIdentity||
                    context.Library.RootVersion!=pub.PrimaryVersion||GradeProofDigest(context)!=pub.SourceProof)return null;
                foreach(var root in context.Roots)
                {
                    if(!MediaScanRootPlan.IsCanonicalPath(root.Path)||
                        mount.FindDriverForPath(root.Path)?.GetType().FullName!="OpenList.Drivers.Local.LocalDriver"||
                        !MediaCleanupService.NoLocalLink(mount,root.Path,true))return null;
                    protectedPaths.Add(root.Path);
                    foreach(var child in catalog.Enabled.Where(m=>MediaActiveRootResolver.ContainsIgnoringCase(root.Path,m.MountPath)))
                    {
                        if(!MediaScanRootPlan.IsCanonicalPath(child.MountPath)||
                            mount.FindDriverForPath(child.MountPath)?.GetType().FullName!="OpenList.Drivers.Local.LocalDriver"||
                            !MediaCleanupService.NoLocalLink(mount,child.MountPath,true))return null;
                        protectedPaths.Add(child.MountPath);
                    }
                }
                if(protectedPaths.Count>maxPaths)return null;
            }
            catch(GradeFault){return null;}
        }
        var protectedArray=protectedPaths.ToArray();
        var physicalNamespace=JellyfinPhysicalNamespace.Capture();
        if(physicalNamespace==null)return null;
        JellyfinPhysicalNamespace.Location? Map(string path)
        {
            if(mount.FindDriverForPath(path) is not IFileSystemLocalPath local||
                local.GetType().FullName!="OpenList.Drivers.Local.LocalDriver"||
                !local.TryMapLocalPath(mount.ToDriverRelativePath(path),out var physical))return null;
            return physicalNamespace.Resolve(Path.GetFullPath(physical));
        }
        var protectedLocations=new List<JellyfinPhysicalNamespace.Location>();
        foreach(var path in protectedArray)
        {
            var mapped=Map(path);
            if(mapped==null)return null;
            protectedLocations.Add(mapped);
        }
        var readable=await MediaRootReadScope.CaptureAsync(db,mount,ct);
        var metas=await db.Metas.AsNoTracking().OrderBy(m=>m.Id).Take(RuntimeMaxMetas+1).ToArrayAsync(ct);
        if(metas.Length>RuntimeMaxMetas)return null;
        var allowed=new Dictionary<long,MountScopeSnapshot>();
        foreach(var library in libraries.Where(l=>!excluded.Contains(l.Id)))
        {
            // A local distinct primary root only. Nested/aliased or unknown
            // sources may not borrow the legacy compatibility route.
            try
            {
                if(!MediaRootPath.HasValidIdentity(library.RootIdentity,library.RootVersion)||
                    !readable.AllowsOwnedMetadata(library.Id,library.Path)||
                    catalog.HasConfiguredChild(library.Path)||
                    mount.FindDriverForPath(library.Path)?.GetType().FullName!="OpenList.Drivers.Local.LocalDriver"||
                    protectedArray.Any(p=>MediaRootReservations.Overlaps(p,library.Path))||
                    MediaRootReservations.LocalOverlap(mount,library.Path,protectedArray)||
                    Map(library.Path) is not { } mapped||protectedLocations.Any(p=>p.Overlaps(mapped)))
                {excluded.Add(library.Id);continue;}
                var proof=InspectionMount(new MediaScanRoot($"primary:{library.Id}",library.Path,library.RootIdentity,library.RootVersion),catalog,mount);
                allowed.Add(library.Id,proof);
            }
            catch(InspectionFault){excluded.Add(library.Id);}
        }
        return new(excluded.Order().ToArray(),allowed,protectedArray,physicalNamespace,protectedLocations.ToArray(),readable,catalog,mount,metas);
    }
}
