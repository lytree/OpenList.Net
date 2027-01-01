using OpenList.Media.Endpoints;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Services;

/// <summary>Only test/isolated hosts may opt in. The production graph remains shadow-only.</summary>
internal sealed record MediaGraphConsumerRuntime(bool IsolatedEnabled,long GrantAdminUserId=0);

internal sealed class MediaGraphConsumerAccess(OpenListDbContext db, MountService mounts)
{
    internal static bool Allowed(IReadOnlyList<MediaGraphConsumerGrant> grants,long library,long item=0,Guid unit=default,long file=0)
        => grants.Any(g=>g.Allowed && g.LibraryId==library && g.ItemId==item && g.UnitId==unit && g.FileId==file);

    internal async Task<long[]> VisibleMembershipsAsync(User user,long itemId,long? libraryId,CancellationToken ct)
    {
        if (user.Disabled || user.Id<0) return [];
        var item=await DirectoryWork.Query(db.MediaItems.AsNoTracking()).SingleOrDefaultAsync(x=>x.Id==itemId,ct);
        var work=await db.Set<MediaWorkOwnership>().AsNoTracking().SingleOrDefaultAsync(x=>x.ItemId==itemId,ct);
        if(item==null || !DirectoryWork.IsDirectory(item) || work==null || work.Archived || item.AdditionalReadOnly || item.SourceRootDraftId!=null) return [];
        var candidates=await db.Set<MediaLibraryItemLink>().AsNoTracking().Where(x=>x.ItemId==itemId && x.Status=="included" &&
            (libraryId==null || x.LibraryId==libraryId)).Select(x=>x.LibraryId).ToListAsync(ct);
        // An existing restricted/experimental publication is never made public by the consumer graph.
        var protectedIds=await db.MediaContentPublications.AsNoTracking().Select(x=>x.LibraryId).Distinct().ToListAsync(ct);
        var states=await db.MediaContentPublicationStates.AsNoTracking().Select(x=>x.LibraryId).Distinct().ToListAsync(ct);
        var history=await db.MediaContentPublicationHistories.AsNoTracking().Select(x=>x.LibraryId).Distinct().ToListAsync(ct);
        var drafts=await db.MediaContentDrafts.AsNoTracking().Select(x=>x.LibraryId).Distinct().ToListAsync(ct);
        var denied=protectedIds.Concat(states).Concat(history).Concat(drafts).ToHashSet();
        if(denied.Contains(item.LibraryId))return [];
        var libraries=await db.MediaLibraries.AsNoTracking().Where(x=>candidates.Contains(x.Id)||x.Id==item.LibraryId).ToListAsync(ct);
        var owner=libraries.SingleOrDefault(x=>x.Id==item.LibraryId);
        if(owner==null || (owner.Private && user.Id==0)) return [];
        var roots=await MediaRootReadScope.CaptureAsync(db,mounts,ct);
        if(!roots.AllowsOwnedMetadata(item.LibraryId,item.DirectoryPath)) return [];
        var grants=await db.Set<MediaGraphConsumerGrant>().AsNoTracking().Where(x=>x.UserId==user.Id &&
            candidates.Contains(x.LibraryId) && (x.ItemId==0 || x.ItemId==itemId)).ToListAsync(ct);
        return libraries.Where(l=>candidates.Contains(l.Id) && (!l.Private||user.Id>0) && (!owner.Private||l.Private) &&
            !denied.Contains(l.Id)&&roots.AllowsOwnedMetadata(l.Id,l.Path)&&Allowed(grants,l.Id)&&Allowed(grants,l.Id,itemId))
            .Select(l=>l.Id).Order().ToArray();
    }

    internal async Task<bool> IsManagedAsync(long itemId,CancellationToken ct)
        => await db.Set<MediaWorkOwnership>().AsNoTracking().AnyAsync(x=>x.ItemId==itemId,ct);

    internal async Task<IReadOnlyDictionary<long,Guid>> ReadSourcesAsync(User user,long itemId,long? libraryId,CancellationToken ct)
    {
        var libraryIds=await VisibleMembershipsAsync(user,itemId,libraryId,ct);
        if(libraryIds.Length==0)return new Dictionary<long,Guid>();
        var item=await DirectoryWork.Query(db.MediaItems.AsNoTracking()).SingleOrDefaultAsync(x=>x.Id==itemId,ct);
        if(item==null || !DirectoryWork.IsDirectory(item))return new Dictionary<long,Guid>();
        var grants=await db.Set<MediaGraphConsumerGrant>().AsNoTracking().Where(g=>g.UserId==user.Id && libraryIds.Contains(g.LibraryId) && g.ItemId==itemId).ToListAsync(ct);
        var rows=await (from source in db.Set<MediaLibrarySourceLink>().AsNoTracking()
            join link in db.Set<MediaFileResourceLink>().AsNoTracking() on new{source.FileId,source.ItemId} equals new{link.FileId,link.ItemId}
            join unit in db.Set<MediaPlaybackUnit>().AsNoTracking() on new{Id=link.UnitId,link.ItemId} equals new{unit.Id,unit.ItemId}
            join resource in db.Set<ResourceCatalogEntry>().AsNoTracking() on link.ResourceId equals resource.Id
            join file in db.MediaFiles.AsNoTracking() on new{Id=link.FileId,link.ItemId} equals new{file.Id,file.ItemId}
            where source.ItemId==itemId && libraryIds.Contains(source.LibraryId) && source.Status=="included" &&
                file.SourceRootDraftId==null && file.Availability==MediaAvailability.Available &&
                resource.CurrentPath==file.Path && resource.Size==file.Size && resource.Availability=="observed" && resource.ActivePathDigest!=null
            select new {source.LibraryId,link.FileId,link.UnitId,link.ResourceId, resource.StorageId,resource.StorageIdentity,file.Path,file.Size}).ToListAsync(ct);
        var roots=await MediaRootReadScope.CaptureAsync(db,mounts,ct);
        var catalog=await MediaRootMountCatalog.LoadAsync(db,ct);
        var suppressions=await db.MediaSuppressions.AsNoTracking().Where(x=>x.ItemId==itemId).Select(x=>x.FileId).ToListAsync(ct);
        var landingPaths=await PluginLandingQuarantine.AllowedReadPathsAsync(db,mounts,rows.Select(r=>r.Path),ct);
        var result=new Dictionary<long,Guid>();
        if(landingPaths==null)return result;
        foreach(var row in rows)
        {
            if(!Allowed(grants,row.LibraryId,itemId,row.UnitId)||!Allowed(grants,row.LibraryId,itemId,row.UnitId,row.FileId)
                || suppressions.Contains(row.FileId)||!roots.AllowsOwnedFile(item.LibraryId,row.Path)||!landingPaths.Contains(row.Path)
                || mounts.UploadIdentity(row.Path)!=row.StorageIdentity)continue;
            var matching=catalog.Enabled.Where(x=>MediaActiveRootResolver.ContainsIgnoringCase(x.MountPath,row.Path))
                .OrderByDescending(x=>x.MountPath.Length).ToArray();
            if(matching.Length==0||matching[0].StorageId!=row.StorageId||matching[0].ConfigurationIdentity!=row.StorageIdentity)continue;
            var current=mounts.CaptureScope(row.Path,catalog.Enabled);
            if(current.State!=MountScopeStates.Ok)continue;
            try
            {
                var path=new OpenList.Vfs.UPath(row.Path);
                if(!mounts.Root.FileExists(path)||mounts.Root.GetFileEntry(path).Length!=row.Size||
                    !MediaCleanupService.NoLocalLink(mounts,row.Path,false)||mounts.ValidateScope(current,catalog.Enabled).State!=MountScopeStates.Ok)continue;
                if(!await ResourceGraphManagementEndpoints.VerifyCurrentConfirmedSourceAsync(itemId,row.FileId,row.ResourceId,db,mounts,ct))continue;
                result[row.FileId]=row.UnitId;
            }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException){}
        }
        return result;
    }
    internal async Task<string?> ArtworkAsync(User user,long itemId,long? libraryId,string kind,CancellationToken ct)
    {
        // Metadata-only membership never reveals an artwork source. Explicit playable
        // source grant and a current owner-root path proof are both required.
        if((await ReadSourcesAsync(user,itemId,libraryId,ct)).Count==0)return null;
        var item=await DirectoryWork.Query(db.MediaItems.AsNoTracking()).SingleOrDefaultAsync(i=>i.Id==itemId,ct);
        if(item==null || !DirectoryWork.IsDirectory(item))return null;
        var path=kind=="backdrop"?item.BackdropPath:item.PosterPath;
        if(string.IsNullOrEmpty(path)||!new[]{".png",".jpg",".jpeg",".webp",".gif"}.Contains(Path.GetExtension(path).ToLowerInvariant())||!MediaScanRootPlan.IsCanonicalPath(path)||
            !MediaActiveRootResolver.ContainsIgnoringCase(item.DirectoryPath,path))return null;
        var scope=await MediaRootReadScope.CaptureAsync(db,mounts,ct);
        if(!scope.AllowsOwnedFile(item.LibraryId,path)||!MediaCleanupService.NoLocalLink(mounts,path,false)||
            !await PluginLandingQuarantine.AllowsReadPathAsync(db,mounts,path,ct))return null;
        try
        {
            return mounts.Root.FileExists(new OpenList.Vfs.UPath(path))?path:null;
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or ArgumentException){return null;}
    }}
