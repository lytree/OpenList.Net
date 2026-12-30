using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;

namespace OpenList.Media.Services;

/// <summary>One persisted mount-catalog snapshot, including disabled historical boundaries.
/// An enabled ancestor is not authorization to fall through to its underlying directory.</summary>
internal sealed class MediaRootMountCatalog
{
    private readonly (string Path, bool Disabled)[] _boundaries;
    internal ConfiguredMount[] Enabled { get; }

    private MediaRootMountCatalog((string Path, bool Disabled)[] boundaries, ConfiguredMount[] enabled)
    {
        _boundaries = boundaries;
        Enabled = enabled;
    }

    internal static async Task<MediaRootMountCatalog> LoadAsync(OpenListDbContext db, CancellationToken ct)
    {
        var rows = await db.Storages.AsNoTracking().Select(s => new
        {
            s.Id, s.MountPath, s.Driver, s.Addition, s.Disabled
        }).ToListAsync(ct);
        return new(rows.Select(s => (Normalize(s.MountPath, s.Disabled), s.Disabled)).ToArray(),
            rows.Where(s => !s.Disabled).Select(s => new ConfiguredMount(s.Id, s.MountPath,
                MountService.ConfiguredIdentity(s.Id, s.MountPath, s.Driver, s.Addition))).ToArray());
    }

    internal string? DisabledBoundary(string path) =>
        _boundaries.Where(s => s.Disabled &&
            (MediaActiveRootResolver.ContainsIgnoringCase(path, s.Path) ||
                MediaActiveRootResolver.ContainsIgnoringCase(s.Path, path)))
            .Select(s => s.Path).OrderBy(p => p, StringComparer.Ordinal).FirstOrDefault();

    internal bool HasEnabledAncestor(string path) => _boundaries.Any(s => !s.Disabled &&
        MediaActiveRootResolver.ContainsIgnoringCase(s.Path, path));

    internal bool HasConfiguredAtOrBelow(string path) => _boundaries.Any(s =>
        MediaActiveRootResolver.ContainsIgnoringCase(path, s.Path));

    internal bool HasConfiguredChild(string path) => _boundaries.Any(s =>
        !s.Path.Equals(path, StringComparison.OrdinalIgnoreCase) &&
        MediaActiveRootResolver.ContainsIgnoringCase(path, s.Path));

    // Match MountService's canonical VFS interpretation, not host filesystem syntax.
    // Malformed legacy paths are conservative unknown boundaries rather than bypasses.
    private static string Normalize(string path, bool disabled)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        var normalized = (path.StartsWith('/') ? path : "/" + path).TrimEnd('/');
        if (normalized.Length == 0) return "/";
        return MediaScanRootPlan.IsCanonicalPath(normalized) ? normalized : disabled ? "/" : "\0";
    }
}
