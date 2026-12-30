using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Services;

/// <summary>Immutable explicit traversal scope. Draft roots cannot enter production plans.</summary>
internal sealed record MediaScanRoot(string Key, string Path, string? RootIdentity = null, long RootVersion = 0);

internal sealed class MediaScanRootPlan
{
    internal IReadOnlyList<MediaScanRoot> Roots { get; }

    private MediaScanRootPlan(MediaScanRoot[] roots) => Roots = Array.AsReadOnly(roots);

    internal static MediaScanRootPlan Primary(long libraryId, string path, string identity, long version)
    {
        if (!MediaRootPath.HasValidIdentity(identity, version)) throw new ArgumentException("invalid root identity");
        return Create([new($"primary:{libraryId}", path, identity, version)]);
    }

    // Only internal execution/test callers can supply multiple explicit roots;
    // persisted activation remains disabled until all root consumers are migrated.
    internal static MediaScanRootPlan Create(IEnumerable<MediaScanRoot> roots)
    {
        var snapshot = roots.ToArray();
        if (snapshot.Length is < 1 or > 33 || snapshot.Any(r =>
            string.IsNullOrWhiteSpace(r.Key) || !IsCanonicalPath(r.Path) ||
            !(r.RootIdentity is null && r.RootVersion == 0 || MediaRootPath.HasValidIdentity(r.RootIdentity, r.RootVersion))))
            throw new ArgumentException("invalid scan root plan");
        if (snapshot.Select(r => r.Key).Distinct(StringComparer.Ordinal).Count() != snapshot.Length)
            throw new ArgumentException("duplicate scan root identity");
        for (var i = 0; i < snapshot.Length; i++)
        for (var j = i + 1; j < snapshot.Length; j++)
            if (MediaRootPath.Overlaps(snapshot[i].Path, snapshot[j].Path))
                throw new ArgumentException("overlapping scan roots");
        return new(snapshot);
    }

    // Existing VFS filenames may contain literal % or spaces; never decode them here.
    internal static bool IsCanonicalPath(string? path) =>
        !string.IsNullOrEmpty(path) && path.StartsWith('/') &&
        !path.Contains('\\') && !path.Any(char.IsControl) &&
        !path.Contains("//", StringComparison.Ordinal) &&
        (path == "/" || !path.EndsWith('/')) &&
        !path.Split('/').Any(segment => segment is "." or "..");

    internal static bool Contains(string root, string path) =>
        IsCanonicalPath(path) && MediaRootPath.Contains(root, path);
}

/// <summary>All-root completion proof. Missing evidence is staged only after every root was read.</summary>
internal sealed class MediaRootScanBatch
{
    internal sealed record CompletedRoot(MediaScanRoot Root, MediaScanSession Session, MediaLibraryFilter Filter, ScanChanges Changes);
    private readonly IReadOnlyList<CompletedRoot> _roots;
    internal ScanChanges Changes { get; }

    internal MediaRootScanBatch(IReadOnlyList<CompletedRoot> roots)
    {
        _roots = roots;
        Changes = new(roots.Sum(r => r.Changes.Added), roots.Sum(r => r.Changes.Updated), roots.Sum(r => r.Changes.Removed));
    }

    internal async Task ClassifyAsync(MediaScanLog log, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var root in _roots)
        {
            ct.ThrowIfCancellationRequested();
            await root.Session.ClassifyAsync(log, now, root.Filter, ct);
        }
    }
}

/// <summary>
/// Real scanner orchestration over a fixed set of roots. Incremental newly discovered files are
/// retained on failure, but no missing-file classification is returned until every root completes.
/// </summary>
internal static class MediaRootScanExecutor
{
    internal static async Task<MediaRootScanBatch> ScanAsync(
        MediaScanRootPlan plan, OpenListDbContext db, IFileSystemService fs, MediaLibraryScanner scanner,
        long libraryId, MediaLibraryType type, string? include, string? exclude,
        MediaScanProgress progress, TimeProvider time, CancellationToken ct,
        Func<MediaScanRoot, CancellationToken, Task>? validateRoot = null,
        OpenList.Infrastructure.Transcode.VideoTranscodeService? video = null,
        MediaActiveRootResolver? activeRoots = null)
    {
        var ownership = (activeRoots ?? await MediaActiveRootResolver.CaptureAsync(db, ct)).WithPlan(libraryId, plan);
        var completed = new List<MediaRootScanBatch.CompletedRoot>();
        var addedBefore = 0;
        var updatedBefore = 0;
        foreach (var root in plan.Roots)
        {
            ct.ThrowIfCancellationRequested();
            Task Validate(CancellationToken token) => validateRoot?.Invoke(root, token) ?? Task.CompletedTask;
            await Validate(ct);
            var filter = MediaLibraryFilter.Create(include, exclude, root.Path);
            bool Owns(string path) => ownership.Owns(libraryId, root.Key, path);
            if (!Owns(root.Path))
                throw new MediaScanIncompleteException(MediaScanFailureCodes.RootConflict, root.Path);
            var session = await MediaScanSession.CreateRootScopedAsync(db, fs, libraryId, root.Path, type, ct, Owns);
            var pending = new List<MediaFileCandidate>();
            var sidecars = new List<MediaSidecarCandidate>();
            var coverage = await scanner.WalkAsync(root.Path, pending, progress, ct, sidecars, async (batch, token) =>
            {
                await Validate(token);
                var (added, updated) = await session.FlushAsync(batch, time.GetUtcNow(), token);
                progress.Added = addedBefore + added;
                progress.Updated = updatedBefore + updated;
            }, filter: filter, ownsPath: Owns, validateRead: Validate);
            if (pending.Count > 0)
            {
                await Validate(ct);
                var (added, updated) = await session.FlushAsync(pending, time.GetUtcNow(), ct);
                progress.Added = addedBefore + added;
                progress.Updated = updatedBefore + updated;
            }
            if (validateRoot is not null) await validateRoot(root, ct);
            if (coverage.IsEmpty && session.HasExistingRecords)
                throw new MediaScanIncompleteException(MediaScanFailureCodes.UnverifiedEmpty, root.Path);

            var changes = await session.FinalizeAsync(sidecars, time.GetUtcNow(), ct, video, ScanScope.Full, coverage, Validate);
            completed.Add(new(root, session, filter, changes));
            addedBefore += changes.Added;
            updatedBefore += changes.Updated;
            progress.Added = addedBefore;
            progress.Updated = updatedBefore;
        }
        ct.ThrowIfCancellationRequested();
        if (validateRoot is not null)
            foreach (var root in plan.Roots) await validateRoot(root, ct);
        return new MediaRootScanBatch(completed);
    }
}
