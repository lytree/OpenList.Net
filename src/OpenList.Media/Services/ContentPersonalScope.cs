using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Services;

// Personal rows are retained even when publication hides their item or file.
// Presentation uses the current whole-item/file scope, never historical IDs.
internal static class ContentPersonalScope
{
    internal static bool Protected(OpenListDbContext db,MediaItem item)=>
        db.FilterContentDisplay&&db.ContentProtectedLibraries.Contains(item.LibraryId);

    internal static async Task<List<MediaWatchSession>> FilterSessionsAsync(OpenListDbContext db,
        List<MediaWatchSession> sessions,IEnumerable<MediaItem> items,CancellationToken ct,
        IMediaLibraryService? libraries=null,User? user=null)
    {
        var materialized=items.ToList();
        if(db.FilterContentDisplay)
        {
            var protectedIds=materialized.Where(i=>Protected(db,i)).Select(i=>i.Id).ToHashSet();
            if(protectedIds.Count>0)
            {
                var ids=sessions.Where(s=>protectedIds.Contains(s.ItemId)&&s.FileId.HasValue)
                    .Select(s=>s.FileId!.Value).Where(db.ContentReadableFiles.Contains).Distinct().ToArray();
                var current=ids.Length==0?new Dictionary<long,long>():
                    await db.MediaFiles.AsNoTracking().Where(f=>ids.Contains(f.Id)&&protectedIds.Contains(f.ItemId))
                        .ToDictionaryAsync(f=>f.Id,f=>f.ItemId,ct);
                sessions=sessions.Where(s=>!protectedIds.Contains(s.ItemId)||
                    s.FileId is long id&&current.TryGetValue(id,out var owner)&&owner==s.ItemId).ToList();
            }
        }
        if(libraries is not MediaLibraryService real||user==null)return sessions;
        // An old item-only session never identifies a file and remains historical.
        // A file-bearing session must still resolve to the same currently allowed
        // file; do not erase any row or substitute a nearby source.
        using var lease=MediaRootOwnershipLease.TryRead(db);
        if(lease==null)return [];
        var itemScopes=await real.PersonalClaimScopesAsync(user,materialized.Select(i=>i.Id),ct);
        // Item-only old history has no exact FileId; on a mixed or entirely denied
        // claim item it cannot establish safe viewing activity or aggregate totals.
        sessions=sessions.Where(s=>!itemScopes.TryGetValue(s.ItemId,out var scope)||scope.Allowed.Count>0&&s.FileId.HasValue&&scope.Allowed.Contains(s.FileId.Value)).ToList();
        var scopes=new Dictionary<long,HashSet<long>>();
        foreach(var group in sessions.Where(x=>x.FileId.HasValue).GroupBy(x=>x.ItemId))
            scopes[group.Key]=await real.PersonalFileIdsAsync(user,group.Key,group.Select(x=>x.FileId!.Value),ct);
        return sessions.Where(s=>s.FileId is not long file||scopes.TryGetValue(s.ItemId,out var allowed)&&allowed.Contains(file)).ToList();
    }
}
