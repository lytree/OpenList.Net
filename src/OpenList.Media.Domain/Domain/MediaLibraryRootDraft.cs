namespace OpenList.Media.Domain;

/// <summary>
/// Proposed additional storage root. This is deliberately not an active scan root.
/// The primary root remains MediaLibrary.Path until every consumer supports multiple roots.
/// </summary>
public sealed class MediaLibraryRootDraft
{
    public long Id { get; set; }
    public long LibraryId { get; set; }
    public string Path { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }

    // Activation preparation only: a reservation is never an active traversal root.
    // Version survives release, so a prior preview cannot resurrect an old grant.
    public string? ReservationIdentity { get; set; }
    public long ReservationVersion { get; set; }
    public string? ReservationConfigurationDigest { get; set; }
    public string? ReservationRuntimeDigest { get; set; }
    public string? ReservationPrimaryIdentity { get; set; }
    public long? ReservationPrimaryVersion { get; set; }
    public DateTimeOffset? ReservedAt { get; set; }
    public long? ReservedBy { get; set; }
}

/// <summary>Canonical, ordinal VFS path boundaries shared by future root consumers.</summary>
public static class MediaRootPath
{
    public static bool HasValidIdentity(string? identity, long version) =>
        version > 0 && Guid.TryParseExact(identity, "N", out var id) && id != Guid.Empty;

    public static bool TryNormalize(string? path, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(path) || path.Length > 1024 || !path.StartsWith('/') ||
            path.Contains('\\') || path.Any(char.IsControl)) return false;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(p => p is "." or ".." || p.Trim() != p || p.Contains('%'))) return false;
        normalized = "/" + string.Join('/', parts);
        return true;
    }

    public static bool Contains(string root, string path) =>
        root == "/" || root == path || path.StartsWith(root + "/", StringComparison.Ordinal);

    public static bool Overlaps(string first, string second) => Contains(first, second) || Contains(second, first);

    /// <summary>Requires canonical roots; rejects equal-depth ambiguity instead of arbitrarily choosing one.</summary>
    public static T? ResolveDeepest<T>(IEnumerable<T> roots, Func<T, string> path, string candidate) where T : class
    {
        if (!TryNormalize(candidate, out var canonical)) return null;
        var matches = roots.Where(root => Contains(path(root), canonical))
            .OrderByDescending(root => path(root).Length).Take(2).ToArray();
        if (matches.Length == 0 || matches.Length == 2 && path(matches[0]).Length == path(matches[1]).Length) return null;
        return matches[0];
    }
}
