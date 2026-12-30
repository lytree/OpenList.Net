using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;

namespace OpenList.Media.Services;

/// <summary>Conservative scope checks for destructive media operations, not an activation mechanism.</summary>
internal static class MediaRootOperationGuard
{
    internal static async Task<bool> TrashSafeAsync(OpenListDbContext db, MountService mount,
        MediaActiveRootResolver roots, string path, CancellationToken ct)
    {
        if (!roots.IsOutsideAllRoots(path) || MediaRootReservations.LocalOverlap(mount, path,
                roots.Snapshot().Where(r => r.Reservation).Select(r => r.Path))) return false;
        // Never purge/overwrite a mount point or virtual ancestor of a mount,
        // even when an enabled configured storage happens to be offline.
        if (mount.Root.MountedPaths.Any(p => MediaActiveRootResolver.ContainsIgnoringCase(path, p.ToString())))
            return false;
        var catalog = await MediaRootMountCatalog.LoadAsync(db, ct);
        return catalog.DisabledBoundary(path) is null && !catalog.HasConfiguredAtOrBelow(path);
    }
}

/// <summary>Acquire all involved library leases or none, in stable order, after the shared root lease.</summary>
internal sealed class MediaLibraryLeaseSet : IDisposable
{
    private readonly List<MediaLibraryLease> _leases = [];
    internal static MediaLibraryLeaseSet? TryAcquire(OpenListDbContext db, IEnumerable<long> ids)
    {
        var result = new MediaLibraryLeaseSet();
        foreach (var id in ids.Distinct().Order())
        {
            var lease = MediaLibraryLease.TryAcquire(db, id);
            if (lease is null) { result.Dispose(); return null; }
            result._leases.Add(lease);
        }
        return result;
    }

    public void Dispose()
    {
        foreach (var lease in _leases) lease.Dispose();
        _leases.Clear();
    }
}
