using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Media.Services;

/// <summary>Immutable active-root ownership snapshot. Additional draft records are not active roots.</summary>
internal sealed record ActiveMediaRoot(long LibraryId, string Key, string Path, string? Identity, long Version, bool Reservation = false)
{
    // A null/zero pair is allowed only on explicitly supplied internal synthetic scan plans.
    // CaptureAsync never produces that pair for a database library.
    internal bool Valid => Identity == null && Version == 0 || MediaRootPath.HasValidIdentity(Identity, Version);
}

internal sealed class MediaActiveRootResolver
{
    private readonly ActiveMediaRoot[] _roots;

    private MediaActiveRootResolver(IEnumerable<ActiveMediaRoot> roots) =>
        _roots = roots.OrderBy(r => r.LibraryId).ThenBy(r => r.Key, StringComparer.Ordinal).ToArray();

    internal static async Task<MediaActiveRootResolver> CaptureAsync(OpenListDbContext db, CancellationToken ct)
    {
        var libraries = await db.MediaLibraries.AsNoTracking().Select(l => new { l.Id, l.Path, l.RootIdentity, l.RootVersion }).ToListAsync(ct);
        var reservations = await MediaRootReservations.Query(db).AsNoTracking().ToArrayAsync(ct);
        return new(libraries.Select(l => new ActiveMediaRoot(l.Id, $"primary:{l.Id}", l.Path,
            l.RootIdentity ?? "", l.RootVersion)).Concat(reservations.Select(r => new ActiveMediaRoot(
                r.LibraryId, $"reservation:{r.Id}", r.Path, r.ReservationIdentity ?? "", r.ReservationVersion, true))));
    }

    // The internal scanner's explicit plan is authoritative for the target library.
    // Production constructs that plan from the primary only; tests can supply disjoint roots.
    internal MediaActiveRootResolver WithPlan(long libraryId, MediaScanRootPlan plan) =>
        new(_roots.Where(r => r.LibraryId != libraryId || r.Reservation)
            .Concat(plan.Roots.Select(r => new ActiveMediaRoot(libraryId, r.Key, r.Path, r.RootIdentity, r.RootVersion))));

    internal bool SameAs(MediaActiveRootResolver other) => _roots.SequenceEqual(other._roots);

    // Stable preview binding; drafts do not affect actual ownership.
    internal ActiveMediaRoot[] Snapshot() => _roots.ToArray();

    internal ActiveMediaRoot? Resolve(string path)
    {
        if (!MediaScanRootPlan.IsCanonicalPath(path)) return null;
        // Legacy overlapping primary roots retain deepest ownership. Equal-depth
        // ambiguous ownership fails closed rather than choosing one library.
        ActiveMediaRoot? best = null;
        var ambiguous = false;
        foreach (var root in _roots)
        {
            if (!MediaScanRootPlan.IsCanonicalPath(root.Path) || !MediaRootPath.Contains(root.Path, path)) continue;
            if (best is null || root.Path.Length > best.Path.Length)
            {
                best = root;
                ambiguous = false;
            }
            else if (root.Path.Length == best.Path.Length)
                ambiguous = true;
        }
        return ambiguous || best is not { Valid: true, Reservation: false } ? null : best;
    }

    // VFS is case-insensitive even when the logical root catalog is ordinal.
    // A destructive action may proceed only if both interpretations agree;
    // case aliases of a nested/other active root must never bypass ownership.
    internal bool OwnsForMutation(long libraryId, string path)
    {
        if (Resolve(path) is not { } exact || exact.LibraryId != libraryId ||
            _roots.Any(r => r.Reservation && (!MediaScanRootPlan.IsCanonicalPath(r.Path) || ContainsIgnoringCase(r.Path, path)))) return false;
        var matches = _roots.Where(r => ContainsIgnoringCase(r.Path, path))
            .OrderByDescending(r => r.Path.Length).Take(2).ToArray();
        return matches.Length > 0 && matches[0] == exact &&
            (matches.Length == 1 || matches[1].Path.Length < exact.Path.Length);
    }

    // Downloaders can write arbitrary descendants, not just the directory itself.
    internal bool OwnsSubtree(long libraryId, string path) =>
        OwnsForMutation(libraryId, path) &&
        _roots.All(r => r.Valid && MediaScanRootPlan.IsCanonicalPath(r.Path) &&
            (r.LibraryId == libraryId && !r.Reservation || !ContainsIgnoringCase(path, r.Path)));

    internal bool IsOutsideAllRoots(string path) =>
        MediaScanRootPlan.IsCanonicalPath(path) && path != "/" &&
        _roots.All(r => r.Valid && MediaScanRootPlan.IsCanonicalPath(r.Path) &&
            !ContainsIgnoringCase(r.Path, path) && !ContainsIgnoringCase(path, r.Path));

    /// <summary>Historical tasks must match the persisted root identity/version, not only its path or numeric library id.</summary>
    internal bool OwnsAuthorizedSubtree(long libraryId, string path, string rootPath, string? identity, long version) =>
        libraryId == 0 ? rootPath == "" && identity is null && version == 0 && IsOutsideAllRoots(path)
        : MediaRootPath.HasValidIdentity(identity, version) && OwnsSubtree(libraryId, path) &&
            Resolve(path) is { } root && root.Path == rootPath && root.Identity == identity && root.Version == version;

    internal static bool ContainsIgnoringCase(string root, string path) =>
        root == "/" || path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);

    internal bool Owns(long libraryId, string rootKey, string path) =>
        OwnsForMutation(libraryId, path) && Resolve(path) is { } root && root.Key == rootKey;
}
