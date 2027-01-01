using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;

namespace OpenList.Media.Services;

internal static class MediaKeywords
{
    public static IQueryable<MediaItem> Match(this IQueryable<MediaItem> query,
        OpenListDbContext db, string text, bool guest)
    {
        // This legacy keyword projection includes directory and file names. A
        // future metadata-only origin needs a separate authorized search path.
        query = DirectoryWork.Query(query);
        var enabled = Environment.GetEnvironmentVariable("OPENLIST_TERM_INDEX") != "0";
        foreach (var term in SearchTerms.Split(text))
        {
            // Use a Han bigram to narrow candidates. Check the original phrase afterwards.
            // Old rows with no index keep matching while a rebuild is in progress.
            var gram = enabled ? SearchTerms.Index(term).FirstOrDefault(x => x[0] >= '㐀' && x.Length == 2) : null;
            query = query.Where(i =>
                ((gram == null || db.Set<MediaTextIndex>().Any(t => t.ItemId == i.Id && t.Term == gram) ||
                  !db.Set<MediaTextIndex>().Any(t => t.ItemId == i.Id)) &&
                (i.Title.ToLower().Contains(term) ||
                (i.OriginalTitle != null && i.OriginalTitle.ToLower().Contains(term)) ||
                (i.Code != null && i.Code.ToLower().Contains(term)) ||
                (i.Overview != null && i.Overview.ToLower().Contains(term)) ||
                (i.GenresJson != null && i.GenresJson.ToLower().Contains(term)) ||
                i.DirectoryPath.ToLower().Contains(term))) ||
                db.MediaFiles.Any(f => f.ItemId == i.Id && f.Path.ToLower().Contains(term)) ||
                db.MediaStudios.Any(s => s.Id == i.StudioId && s.Name.ToLower().Contains(term)) ||
                db.MediaSeries.Any(s => s.Id == i.SeriesId && s.Name.ToLower().Contains(term)) ||
                db.MediaItemPersons.Any(r => r.ItemId == i.Id &&
                    db.MediaPersons.Any(p => p.Id == r.PersonId && p.Name.ToLower().Contains(term))) ||
                db.MediaItemTags.Any(r => r.ItemId == i.Id &&
                    db.MediaTags.Any(t => t.Id == r.TagId && t.Name.ToLower().Contains(term))) ||
                db.Set<LibraryFieldValue>().Any(v => v.ItemId == i.Id && v.Searchable &&
                    (!guest || v.Guest) && v.Value.ToLower().Contains(term)));
        }
        return query;
    }
}
