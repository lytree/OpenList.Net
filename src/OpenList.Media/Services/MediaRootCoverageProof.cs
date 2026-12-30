using System.Text.Json;
using OpenList.Media.Domain;

namespace OpenList.Media.Services;

/// <summary>Durable per-root proof from a completed fixed scan plan. The digest is opaque and
/// includes configuration, and separately the current process epoch and mount generations.
/// History without this proof is readable but cannot establish a verified root scope.</summary>
internal sealed record MediaRootCoverageProof(string Key, string Path, string Identity, long Version,
    string ConfigurationDigest, string RuntimeDigest)
{
    internal static bool ValidDigest(string? digest) => digest is { Length: 64 } && digest.All(Uri.IsHexDigit);

    internal static string Encode(IEnumerable<MediaRootCoverageProof> roots) =>
        JsonSerializer.Serialize(roots.ToArray());

    internal static bool Matches(MediaScanLog log, string rootPath, string? identity, long version,
        string? configurationDigest, string? runtimeDigest)
    {
        if (!MediaRootPath.HasValidIdentity(identity, version) || !ValidDigest(configurationDigest) ||
            log.RootCoverageJson is not { Length: > 0 and <= 32768 }) return false;
        try
        {
            var roots = JsonSerializer.Deserialize<MediaRootCoverageProof[]>(log.RootCoverageJson);
            if (roots is not { Length: >= 1 and <= 33 } ||
                roots.Any(r => r == null || !MediaRootPath.HasValidIdentity(r.Identity, r.Version) ||
                    !MediaScanRootPlan.IsCanonicalPath(r.Path) || string.IsNullOrWhiteSpace(r.Key) ||
                    !ValidDigest(r.ConfigurationDigest) || !ValidDigest(r.RuntimeDigest)) ||
                roots.Select(r => r.Key).Distinct(StringComparer.Ordinal).Count() != roots.Length ||
                roots.Select(r => r.Identity).Distinct(StringComparer.Ordinal).Count() != roots.Length) return false;
            for (var i = 0; i < roots.Length; i++)
            for (var j = i + 1; j < roots.Length; j++)
                if (MediaRootPath.Overlaps(roots[i].Path, roots[j].Path)) return false;
            return roots.Count(r => r.Path == rootPath && r.Identity == identity && r.Version == version &&
                r.ConfigurationDigest == configurationDigest && (runtimeDigest == null || r.RuntimeDigest == runtimeDigest)) == 1;
        }
        catch (JsonException) { return false; }
    }
}
