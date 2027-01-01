using System.Text.Json;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Providers;

namespace OpenList.Media.Endpoints;

// Pure, unregistered field planning only. No provider resolving, network,
// endpoint, database mutation, authority grant, or persistence is performed here.
internal sealed record StandaloneProviderFieldCandidate(string Id, StandaloneWorkInput Fields);
internal sealed record StandaloneProviderFieldSearch(StandaloneManualStamp Stamp, string Source, string Language,
    IReadOnlyList<StandaloneProviderFieldCandidate> Candidates);
internal sealed record StandaloneProviderFieldPreview(StandaloneManualStamp Stamp, string Source, string Language,
    StandaloneProviderFieldCandidate Candidate, IReadOnlyList<string> AvailableFields, IReadOnlyList<string> ProtectedFields);
internal sealed record StandaloneProviderFieldProposal(StandaloneWorkInput Fields, string Source, string ExternalId,
    IReadOnlyList<string> ChangedFields, string CandidateDigest);

internal static partial class StandaloneWorkEndpoints
{
    private static bool IsStandaloneProviderScope(StandaloneManualStamp stamp, PrimaryMetadataPolicy policy, string source)
    {
        if (stamp.Work.ItemId <= 0 || stamp.Work.LibraryId != stamp.Library.Id || stamp.Work.Revision <= 0 ||
            stamp.OwnerRevision <= 0 || stamp.MembershipRevision <= 0 || stamp.HistoryRevision < 0 ||
            stamp.PolicyRevision <= 0 || policy.Revision != stamp.PolicyRevision || policy.LibraryId != stamp.Library.Id ||
            stamp.PolicyDigest != ManualDigest(policy) || !Compatible(stamp.Library.Type, stamp.Work.Type) ||
            !OfficialScraperSdkAdapter.SupportedSources.Contains(source, StringComparer.Ordinal) ||
            policy.Mode is not ("manual" or "confirm_first" or "automatic") ||
            string.IsNullOrWhiteSpace(policy.Language) || policy.Language.Length > 32 ||
            !policy.Language.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            return false;
        var owners = ManualOwners(stamp.FieldOwnersJson);
        if (owners == null || owners.GetValueOrDefault("title") != MediaFieldOwners.Manual ||
            stamp.Work.Year != null && owners.GetValueOrDefault("year") != MediaFieldOwners.Manual ||
            stamp.Work.OriginalTitle != null && owners.GetValueOrDefault("original_title") != MediaFieldOwners.Manual ||
            stamp.Work.Overview != null && owners.GetValueOrDefault("overview") != MediaFieldOwners.Manual)
            return false;
        try
        {
            var sources = JsonSerializer.Deserialize<string[]>(policy.SourcesJson);
            return sources is { Length: > 0 and <= 16 } &&
                sources.Distinct(StringComparer.Ordinal).Count() == sources.Length &&
                sources.All(x => OfficialScraperSdkAdapter.SupportedSources.Contains(x, StringComparer.Ordinal)) &&
                sources.Contains(source, StringComparer.Ordinal);
        }
        catch (JsonException) { return false; }
    }

    // The external ID is an opaque scalar, never a path, URL, or SDK image ticket.
    private static StandaloneProviderFieldCandidate? ProjectProviderFields(string id, string title, string? original,
        int? year, string? overview, MediaLibraryType type)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128 ||
            !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) return null;
        var fields = Normalize(new(title, type, original, year, overview));
        return fields == null ? null : new(id, fields);
    }

    internal static StandaloneProviderFieldSearch? ProjectStandaloneProviderSearch(StandaloneManualStamp stamp,
        PrimaryMetadataPolicy policy, string source, IReadOnlyList<MetadataSearchResult> rows)
    {
        if (!IsStandaloneProviderScope(stamp, policy, source) || rows.Count > 50) return null;
        var projected = new List<StandaloneProviderFieldCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (row == null) return null;
            var candidate = ProjectProviderFields(row.Id, row.Title, row.OriginalTitle, row.Year, row.Overview, stamp.Work.Type);
            if (candidate == null || !seen.Add(candidate.Id)) return null;
            projected.Add(candidate);
        }
        return new(stamp, source, policy.Language, projected.AsReadOnly());
    }

    internal static StandaloneProviderFieldPreview? CompareStandaloneProviderCandidate(StandaloneProviderFieldSearch search,
        StandaloneManualStamp current, PrimaryMetadataPolicy policy, string selectedId, MediaMetadata detail)
    {
        // The caller must still hold independent current authority. A stamp is
        // comparison data, not authorization. Only a visible explicit choice is accepted.
        if (search.Stamp != current || !IsStandaloneProviderScope(current, policy, search.Source) ||
            search.Language != policy.Language || search.Candidates.Count(x => x.Id == selectedId) != 1 ||
            detail.Id != selectedId) return null;
        var candidate = ProjectProviderFields(detail.Id, detail.Title, detail.OriginalTitle, detail.Year,
            detail.Overview, current.Work.Type);
        if (candidate == null) return null;
        var owners = ManualOwners(current.FieldOwnersJson)!;
        var protectedFields = ManualFields.Where(owners.ContainsKey).ToArray();
        // The manual ledger supports only previously empty fields; a provider
        // cannot erase a value or fill one the human explicitly cleared.
        var fields = new List<string>();
        if (!owners.ContainsKey("original_title") && current.Work.OriginalTitle == null && candidate.Fields.OriginalTitle != null)
            fields.Add("original_title");
        if (!owners.ContainsKey("year") && current.Work.Year == null && candidate.Fields.Year != null)
            fields.Add("year");
        if (!owners.ContainsKey("overview") && current.Work.Overview == null && candidate.Fields.Overview != null)
            fields.Add("overview");
        return new(current, search.Source, search.Language, candidate, fields.AsReadOnly(), Array.AsReadOnly(protectedFields));
    }

    internal static StandaloneProviderFieldProposal? ConfirmStandaloneProviderFields(StandaloneProviderFieldPreview preview,
        StandaloneManualStamp current, PrimaryMetadataPolicy policy, MediaMetadata freshDetail, IReadOnlyList<string> selectedFields)
    {
        if (preview.Stamp != current || !IsStandaloneProviderScope(current, policy, preview.Source) ||
            preview.Language != policy.Language || selectedFields.Count is < 1 or > 3 ||
            selectedFields.Distinct(StringComparer.Ordinal).Count() != selectedFields.Count) return null;
        var fresh = ProjectProviderFields(freshDetail.Id, freshDetail.Title, freshDetail.OriginalTitle, freshDetail.Year,
            freshDetail.Overview, current.Work.Type);
        if (fresh != preview.Candidate) return null;
        // Re-derive allowed fields from current ownership and data rather than
        // trusting a provided comparison or requested field list.
        var search = new StandaloneProviderFieldSearch(current, preview.Source, preview.Language,
            Array.AsReadOnly(new[] { preview.Candidate }));
        var compared = CompareStandaloneProviderCandidate(search, current, policy, preview.Candidate.Id, freshDetail);
        if (compared == null || !selectedFields.All(x => compared.AvailableFields.Contains(x, StringComparer.Ordinal))) return null;
        var fields = Normalize(new(current.Work.Title, current.Work.Type,
            selectedFields.Contains("original_title") ? fresh!.Fields.OriginalTitle : current.Work.OriginalTitle,
            selectedFields.Contains("year") ? fresh!.Fields.Year : current.Work.Year,
            selectedFields.Contains("overview") ? fresh!.Fields.Overview : current.Work.Overview));
        if (fields == null) return null;
        var ordered = ManualFields.Where(selectedFields.Contains).ToArray();
        return new(fields, preview.Source, preview.Candidate.Id, Array.AsReadOnly(ordered),
            ManualDigest(new { current, preview.Source, preview.Language, candidate = preview.Candidate, changed = ordered }));
    }
}
