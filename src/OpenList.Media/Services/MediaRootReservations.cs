using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Core.Drivers;
using OpenList.Media.Domain;

namespace OpenList.Media.Services;

/// <summary>Durable exclusive preparation boundaries. Reservations block conflicting
/// media ownership, trash and downloader grants; they never confer source access.</summary>
internal static class MediaRootReservations
{
    // Inconsistent partial legacy/restore evidence remains a reservation, not a bypass.
    internal static IQueryable<MediaLibraryRootDraft> Query(OpenListDbContext db) =>
        db.MediaLibraryRootDrafts.Where(r => r.ReservationIdentity != null || r.ReservedAt != null ||
            r.ReservedBy != null || r.ReservationConfigurationDigest != null || r.ReservationRuntimeDigest != null ||
            r.ReservationPrimaryIdentity != null || r.ReservationPrimaryVersion != null);

    internal static bool Overlaps(string first, string second) =>
        MediaActiveRootResolver.ContainsIgnoringCase(first, second) ||
        MediaActiveRootResolver.ContainsIgnoringCase(second, first);

    internal static bool LocalOverlap(MountService mount, string path, IEnumerable<string> otherPaths)
    {
        var candidates = otherPaths.ToArray();
        if (candidates.Length == 0) return false;
        try
        {
            var driver = mount.FindDriverForPath(path);
            if (driver?.GetType().FullName != "OpenList.Drivers.Local.LocalDriver") return false;
            if (driver is not IFileSystemLocalPath local || !MediaCleanupService.NoLocalLink(mount, path, false) ||
                !local.TryMapLocalPath(mount.ToDriverRelativePath(path), out var candidate)) return true;
            var first = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
            static bool Contains(string root, string value) => value.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                value.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            foreach (var other in candidates)
            {
                var otherDriver = mount.FindDriverForPath(other);
                if (otherDriver?.GetType().FullName != "OpenList.Drivers.Local.LocalDriver") continue;
                if (otherDriver is not IFileSystemLocalPath otherLocal || !MediaCleanupService.NoLocalLink(mount, other, false) ||
                    !otherLocal.TryMapLocalPath(mount.ToDriverRelativePath(other), out var mapped)) return true;
                var second = Path.TrimEndingDirectorySeparator(Path.GetFullPath(mapped));
                if (Contains(first, second) || Contains(second, first)) return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return true; }
    }

    internal static async Task<bool> OverlapsAsync(OpenListDbContext db, string path, CancellationToken ct, MountService? mount = null)
    {
        var paths = await Query(db).AsNoTracking().Select(r => r.Path).ToArrayAsync(ct);
        return paths.Any(p => !MediaScanRootPlan.IsCanonicalPath(p) || Overlaps(p, path)) ||
            mount != null && LocalOverlap(mount, path, paths);
    }
}
