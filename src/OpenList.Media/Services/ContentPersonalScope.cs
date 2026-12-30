using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Media.Services;

// Personal rows are retained even when publication hides their item or file.
// Presentation uses the current whole-item/file scope, never historical IDs.
internal static class ContentPersonalScope
{
    internal static bool Protected(OpenListDbContext db,MediaItem item)=>
        db.FilterContentDisplay&&db.ContentProtectedLibraries.Contains(item.LibraryId);

    internal static async Task<List<MediaWatchSession>> FilterSessionsAsync(OpenListDbContext db,
        List<MediaWatchSession> sessions,IEnumerable<MediaItem> items,CancellationToken ct)
    {
        if(!db.FilterContentDisplay)return sessions;
        var protectedIds=items.Where(i=>Protected(db,i)).Select(i=>i.Id).ToHashSet();
        if(protectedIds.Count==0)return sessions;
        var ids=sessions.Where(s=>protectedIds.Contains(s.ItemId)&&s.FileId.HasValue)
            .Select(s=>s.FileId!.Value).Where(db.ContentReadableFiles.Contains).Distinct().ToArray();
        var current=ids.Length==0?new Dictionary<long,long>():
            await db.MediaFiles.AsNoTracking().Where(f=>ids.Contains(f.Id)&&protectedIds.Contains(f.ItemId))
                .ToDictionaryAsync(f=>f.Id,f=>f.ItemId,ct);
        return sessions.Where(s=>!protectedIds.Contains(s.ItemId)||
            s.FileId is long id&&current.TryGetValue(id,out var owner)&&owner==s.ItemId).ToList();
    }
}