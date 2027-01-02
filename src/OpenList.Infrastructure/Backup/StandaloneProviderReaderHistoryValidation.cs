using System.Text.Json;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Backup;

// Pure historical evidence for the independent provider-backed reader.
// No store, auth, provider, ACL, poster object or grant is read here.
public sealed record StandaloneFirstPosterAnchorProof(string SourceAlias, string ExternalId,
    Guid OperationId, Guid RequestId, long ItemRevision, long HistoryRevision,
    long OwnerRevision, long MembershipRevision, long PolicyRevision, string SnapshotDigest, string ChainDigest);

public sealed record StandaloneProviderReaderHistoryProof(string Shape, long HistoryRevision, string TextHistoryDigest,
    Guid LastProviderOperationId, Guid LastProviderRequestId, long LastProviderResultItemRevision,
    long LastProviderResultHistoryRevision, string LastProviderSnapshotDigest, string LastProviderSourceAlias,
    StandaloneFirstPosterAnchorProof? FirstPosterAnchor);

public static class StandaloneProviderReaderHistoryValidation
{
    private const string Provider = "standalone_provider_text_v1";
    private const string MixedManual = "standalone_provider_manual_v1";

    public static StandaloneProviderReaderHistoryProof? Verify(MediaItem item, long historicalActor,
        IReadOnlyList<WorkMetadataRevision> history, IReadOnlyList<ResourceGraphReceipt> receipts,
        IReadOnlyList<StandaloneProviderTextEvent> events, MediaWorkOwnership owner, MediaLibraryItemLink member,
        long policyRevision)
    {
        if (owner.ItemId != item.Id || owner.PrimaryLibraryId != item.LibraryId || owner.Archived ||
            owner.Revision <= 0 || member.ItemId != item.Id || member.LibraryId != item.LibraryId ||
            member.Status != "included" || member.Revision <= 0 || policyRevision <= 0 ||
            history.Count is < 1 or > 130 || receipts.Count > 130 || events.Count is not (2 or 4)) return null;
        var ordered = history.OrderBy(x => x.Revision).ToArray(); var last = ordered[^1];
        if (last.AuthorityRevision != owner.Revision || last.PolicyRevision != policyRevision ||
            last.Revision != item.Revision - 1) return null;
        var count = ordered.Count(r => r.Provider == Provider);
        var mixed = ordered.Any(r => r.Provider == MixedManual);
        string shape;
        if (events.Count == 2 && count == 1 && !mixed && last.Provider == Provider &&
            StandaloneProviderHistoryVerifier.VerifyFirstApplication(item, historicalActor, ordered, receipts, events))
            shape = "first";
        else if (events.Count == 2 && count == 1 && mixed && last.Provider == MixedManual)
            shape = "mixed_manual";
        else if (events.Count == 4 && count == 2 && mixed && last.Provider == Provider &&
            ordered.Length >= 2 && ordered[^2].Provider == MixedManual)
            shape = "second";
        else return null;

        var digest = StandaloneProviderHistoryVerifier.CompletedMixedHistoryDigest(item, historicalActor, ordered, receipts, events);
        if (digest == null) return null;
        var terminals = events.Where(e => e.Phase == 2 && e.Status == "applied")
            .OrderBy(e => e.ResultHistoryRevision).ToArray();
        if (terminals.Length != count || terminals[^1].ResultItemRevision is not long itemRevision ||
            terminals[^1].ResultHistoryRevision is not long historyRevision || terminals[^1].SnapshotDigest == null) return null;
        var terminal = terminals[^1];
        try
        {
            Guid request;
            if (shape == "mixed_manual")
            {
                if (!last.ExternalId.StartsWith(MixedManual + ":", StringComparison.Ordinal) ||
                    !Guid.TryParseExact(last.ExternalId[(MixedManual.Length + 1)..], "N", out request)) return null;
            }
            else request = terminal.RequestId;
            var receipt = receipts.SingleOrDefault(r => r.RequestId == request);
            if (receipt == null) return null;
            using var doc = JsonDocument.Parse(receipt.ResultJson);
            if (!doc.RootElement.TryGetProperty("Result", out var result) ||
                !result.TryGetProperty("MembershipRevision", out var memberRev) || !memberRev.TryGetInt64(out var m) || m != member.Revision ||
                !result.TryGetProperty("OwnershipRevision", out var ownerRev) || !ownerRev.TryGetInt64(out var o) || o != owner.Revision ||
                !result.TryGetProperty("PolicyRevision", out var policyRev) || !policyRev.TryGetInt64(out var p) || p != policyRevision) return null;
            StandaloneFirstPosterAnchorProof? first = null;
            if (shape == "first")
            {
                var anchor = StandaloneProviderHistoryVerifier.GetPosterHistoryAnchor(item, historicalActor, ordered, receipts, events, owner, member);
                if (anchor == null || anchor.PolicyRevision != policyRevision) return null;
                first = new(anchor.Source, anchor.ExternalId, anchor.TextOperationId, anchor.TextRequestId,
                    anchor.TextRevision, anchor.TextHistoryRevision, anchor.OwnerRevision, anchor.MemberRevision,
                    anchor.PolicyRevision, anchor.SnapshotDigest, anchor.ChainDigest);
            }
            return new(shape, last.Revision, digest, terminal.OperationId, terminal.RequestId,
                itemRevision, historyRevision, terminal.SnapshotDigest!, terminal.SourceAlias, first);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return null; }
    }

    // A restart changes process-local mount generations. Historical runtime
    // digest remains immutable audit evidence; it is not recomputed or used
    // as present authority. The caller separately captures and compares
    // fresh live runtime (including process epoch) twice per request.
    public static bool SamePersistentScope(StandaloneProviderTextReaderScope recorded, StandaloneProviderTextReaderScope current) =>
        StandaloneProviderTextReaderEvidenceRules.ValidScope(recorded) &&
        StandaloneProviderTextReaderEvidenceRules.ValidScope(current) &&
        (recorded with { RootRuntimeDigest = "" }) == (current with { RootRuntimeDigest = "" });
}
