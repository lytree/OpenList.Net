namespace OpenList.Infrastructure.TaskRecovery;

/// <summary>Persisted authorization of a media-originated download, independent of media UI records.
/// LibraryId zero means explicit staging outside every active library. No credential is stored.</summary>
public sealed record OfflineMediaTarget(long LibraryId, string RootPath, string TargetPath, string MountIdentity,
    string? RootIdentity = null, long RootVersion = 0, string? RootConfigurationDigest = null);

public sealed class OfflineMediaTargetConflictException : InvalidOperationException
{
    public OfflineMediaTargetConflictException() : base("root_conflict") { }
}

/// <summary>Short capture lease or actual transfer lease. The latter protects all VFS writes.</summary>
public interface IOfflineMediaTargetLease : IDisposable
{
    OfflineMediaTarget Authorization { get; }
    /// <summary>Current full-root process-local scope proof; null for explicit root-free staging.</summary>
    string? RootRuntimeDigest { get; }
    Task ValidateAsync(CancellationToken ct);
}

/// <summary>Optional media module policy. Ordinary resource downloads retain their existing workflow.</summary>
public interface IOfflineMediaTargetGuard
{
    Task<IOfflineMediaTargetLease> CaptureAsync(long libraryId, string path, CancellationToken ct);
    Task<IOfflineMediaTargetLease?> AcquireAsync(string taskId, string path, OfflineMediaTarget? authorization,
        CancellationToken ct);
}

/// <summary>Media transfers cannot normalize traversal, absolute paths or empty segments into a target.</summary>
public static class OfflineMediaTargetPath
{
    public static bool IsSafeRelative(string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.StartsWith('/') || relative.Contains('\\') || relative.Contains(':') ||
            relative.Any(char.IsControl)) return false;
        return relative.Split('/').All(segment => segment.Length > 0 && segment is not ("." or "..") &&
            !segment.EndsWith('.') && !char.IsWhiteSpace(segment[^1]));
    }

    public static bool IsSafeTarget(string? path) => path is { Length: > 1 } &&
        path.StartsWith('/') && IsSafeRelative(path[1..]);

    public static void ValidateRelativePaths(IEnumerable<string> paths)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
            if (!IsSafeRelative(path) || !seen.Add(path))
                throw new OfflineMediaTargetConflictException();
        foreach (var path in seen)
        {
            var parent = path;
            while (parent.LastIndexOf('/') is var slash && slash > 0)
            {
                parent = parent[..slash];
                if (seen.Contains(parent)) throw new OfflineMediaTargetConflictException();
            }
        }
    }
}
