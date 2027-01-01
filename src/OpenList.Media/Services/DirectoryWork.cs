using OpenList.Media.Domain;

namespace OpenList.Media.Services;

/// <summary>
/// Typed boundary for directory-indexed maintenance. This is not an ACL or
/// a path validator: existing callers must retain their root/ownership checks.
/// Preserve the stored path verbatim; never synthesize a directory for another
/// origin or reinterpret an ordinary (including fileless or missing) work.
/// </summary>
internal sealed class DirectoryWork
{
    private DirectoryWork(MediaItem item, string path) => (Item, Path) = (item, path);

    public MediaItem Item { get; }
    public string Path { get; }

    public static IQueryable<MediaItem> Query(IQueryable<MediaItem> items) =>
        items.Where(i => i.WorkOrigin == MediaWorkOrigin.Directory);

    public static bool IsDirectory(MediaItem item) =>
        item.WorkOrigin == MediaWorkOrigin.Directory && item.DirectoryPath is not null;

    // Only a new directory work may derive its directory from a real observation.
    // This helper does not validate or authorize that path; the caller still must.
    public static string? IntakeDirectory(MediaItem? existing, string observedFilePath)
    {
        if (existing is not null) return IsDirectory(existing) ? Require(existing).Path : null;
        var slash = observedFilePath.LastIndexOf('/');
        return slash < 0 ? null : observedFilePath[..slash];
    }

    public static DirectoryWork Require(MediaItem item)
    {
        var path = item.DirectoryPath;
        if (item.WorkOrigin != MediaWorkOrigin.Directory || path is null)
            throw new InvalidOperationException("Directory maintenance requires an explicit directory-origin work.");
        return new DirectoryWork(item, path);
    }
}
