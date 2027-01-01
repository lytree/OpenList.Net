using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;

namespace OpenList.Media.Services;

/// <summary>Current reserved sources are not media catalog access grants.
/// Check direct bytes against the actual VFS and historical disabled mounts.
/// Resource-library permissions remain independent.</summary>
internal sealed class MediaRootReadScope(string[] reserved, MediaRootMountCatalog catalog, MountService? mount, MediaActiveRootResolver ownership, string[]? landingPaths)
{
    internal static async Task<MediaRootReadScope> CaptureAsync(OpenListDbContext db, MountService? mount, CancellationToken ct)
    {
        var roots = await MediaActiveRootResolver.CaptureAsync(db, ct);
        var paths = roots.Snapshot().Where(r => r.Reservation).Select(r => r.Path).ToArray();
        return new(paths, await MediaRootMountCatalog.LoadAsync(db, ct), mount, roots, await PluginLandingQuarantine.CaptureReadPathsAsync(db,ct));
    }

    internal bool AllowsMetadataPath(string path) =>
        reserved.Length == 0 || MediaScanRootPlan.IsCanonicalPath(path) &&
        reserved.All(r => MediaScanRootPlan.IsCanonicalPath(r) &&
            !MediaActiveRootResolver.ContainsIgnoringCase(r, path)) &&
        (mount is null || !MediaRootReservations.LocalOverlap(mount, path, reserved));

    internal bool AllowsFile(string path) =>
        MediaScanRootPlan.IsCanonicalPath(path) && AllowsMetadataPath(path) &&
        catalog.DisabledBoundary(path) is null && PluginLandingQuarantine.AllowsReadPath(landingPaths,mount,path);

    // For the current single-effective-root model, read authorization must agree
    // with the exact owner; an unreserved or released draft cannot confer access.
    internal bool AllowsOwnedFile(long libraryId, string path) =>
        AllowsFile(path) && ownership.OwnsForMutation(libraryId, path);

    internal bool AllowsOwnedMetadata(long libraryId, string path) =>
        AllowsMetadataPath(path) && ownership.OwnsForMutation(libraryId, path);
}
