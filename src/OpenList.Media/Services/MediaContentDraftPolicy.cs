using OpenList.Media.Domain;

namespace OpenList.Media.Services;

/// <summary>Proposal only. The result is never a resource/library/stream access check.</summary>
internal static class MediaContentDraftPolicy
{
    internal sealed record Values(string? Category, string Grade, string Visibility, string Review, bool PublicCandidate,
        bool NeedsReview);
    internal sealed record Target(long RootDraftId, string RootIdentity, long RootVersion, string RelativePath,
        long FileId, long FileRevision, long Size, string? Generation);

    internal static bool ValidRelative(string path, bool allowEmpty = false) =>
        path.Length == 0 ? allowEmpty : path.Length <= 8191 && !path.StartsWith('/') && !path.EndsWith('/') &&
        !path.Contains(':') && MediaScanRootPlan.IsCanonicalPath("/" + path);

    internal static bool Contains(string directory, string relative) => directory == "" ||
        relative.StartsWith(directory + "/", StringComparison.Ordinal);

    internal static bool ContainsIgnoringCase(string directory, string relative) => directory == "" ||
        relative.StartsWith(directory + "/", StringComparison.OrdinalIgnoreCase);

    internal static bool SameRoot(MediaContentDraftRule rule, Target target) =>
        rule.RootDraftId == target.RootDraftId && rule.RootIdentity == target.RootIdentity && rule.RootVersion == target.RootVersion;

    internal static bool SameFile(MediaContentDraftRule rule, Target target) => SameRoot(rule,target) &&
        rule.FileId == target.FileId && rule.RelativePath == target.RelativePath && rule.FileRevision == target.FileRevision &&
        rule.FileSize == target.Size && rule.FileGeneration == target.Generation;

    internal static Values Resolve(IReadOnlyList<MediaContentDraftRule> rules, Target target, bool privateLibrary)
    {
        // Defaults are fail-closed proposals, not active permissions. More-specific
        // review overrides a default pending review, but inherited rejected/private/
        // restricted values are never relaxed by a more-specific directive.
        string? category = null, grade = null, visibility = null, review = null;
        bool restricted = false, denyPublic = privateLibrary || target.RootDraftId != 0, rejected = false, stale = false;
        void Apply(MediaContentDraftRule r)
        {
            category = r.Category ?? category;
            grade = r.Grade ?? grade;
            visibility = r.Visibility ?? visibility;
            review = r.Review ?? review;
            restricted |= r.Grade == "restricted";
            denyPublic |= r.Visibility == "private";
            rejected |= r.Review == "rejected";
        }
        var defaults = rules.Where(r => r.Scope == "library").ToArray();
        if (defaults.Length > 1) stale = true;
        else if (defaults.Length == 1) Apply(defaults[0]);
        var dirs = rules.Where(r => r.Scope == "directory" && r.RootDraftId == target.RootDraftId &&
            ContainsIgnoringCase(r.RelativePath,target.RelativePath)).OrderBy(r=>r.RelativePath.Length).ToArray();
        foreach (var group in dirs.GroupBy(r => r.RelativePath.Length))
        {
            var exact = group.ToArray();
            if (exact.Length != 1 || !SameRoot(exact[0], target) || !Contains(exact[0].RelativePath,target.RelativePath))
            { stale = true; continue; }
            Apply(exact[0]);
        }
        var files = rules.Where(r => r.Scope == "file" && r.FileId == target.FileId).ToArray();
        if (files.Length > 1 || files.Length == 1 && !SameFile(files[0], target)) stale = true;
        else if (files.Length == 1) Apply(files[0]);
        grade = restricted ? "restricted" : grade ?? "ungraded";
        visibility = denyPublic || stale ? "private" : visibility ?? "private";
        review = rejected ? "rejected" : stale ? "pending" : review ?? "pending";
        return new(category, grade, visibility, review, !stale && grade == "ordinary" && visibility == "public" && review == "approved",
            stale || grade == "ungraded" || review == "pending");
    }
}
