using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Backup;

// P4a: completed mixed history evidence only. Never grants access, reads a
// database, reconstructs a historical scope, or relaxes the first-poster
// anchor. Pending/non-applied operations remain outside this contract.
internal static partial class StandaloneProviderHistoryVerifier
{
    private const string MixedManual = "standalone_provider_manual_v1";
    private static readonly string[] MixedManualFields = ["title", "original_title", "year", "overview"];
    private sealed record MixedManualSnapshot(int Version, string Kind, Guid RequestId, long PriorItemRevision,
        Work Work, string? PriorOwnersJson, string? ResultOwnersJson, IReadOnlyList<string> ChangedFields,
        string PriorHistoryDigest, string ScopeDigest);
    private sealed record MixedManualReceipt(long ItemId, long LibraryId, Guid RequestId, long PriorItemRevision,
        long ResultItemRevision, long HistoryRevision, long OwnershipRevision, long MembershipRevision, long PolicyRevision,
        string ScopeDigest, string SnapshotDigest);

    // The result is a prefix digest for a future independently authorized
    // operation. The complete inventory is supplied by the caller. It is not
    // proof of authorization, absence of other DB rows, or an anti-DB-writer
    // signature. Historical scope digests are linked, never re-created.
    internal static string? CompletedMixedHistoryDigest(MediaItem item, long actor,
        IReadOnlyList<WorkMetadataRevision> history, IReadOnlyList<ResourceGraphReceipt> receipts,
        IReadOnlyList<StandaloneProviderTextEvent> events)
    {
        if (actor <= 0 || item.Id <= 0 || item.LibraryId <= 0 || item.Revision is < 2 or > Limit + 2 ||
            item.WorkOrigin != MediaWorkOrigin.Standalone || item.DirectoryPath != null || item.Status != MediaItemStatus.Ignored ||
            item.Folded || item.SourceRootDraftId != null || item.SourceRootIdentity != null || item.SourceRootVersion != null ||
            item.SourceRootGeneration != null || item.MetadataProvider != null || item.TmdbId != null || item.Code != null ||
            item.PosterPath != null || item.BackdropPath != null || !Utc(item.UpdatedAt) ||
            history.Count != item.Revision - 1 || receipts.Count != item.Revision ||
            events.Count < 2 || events.Count > history.Count * 2 || events.Count % 2 != 0 ||
            history.Any(r => r.ItemId != item.Id || r.LibraryId != item.LibraryId || r.AuthorityRevision <= 0 ||
                r.PolicyRevision < 0 || !Utc(r.CreatedAt) || r.MetadataJson is not { Length: > 0 and <= 8192 }) ||
            receipts.Any(r => r.ActorId != actor || r.RequestId == Guid.Empty || !IsDigest(r.Fingerprint) || !Utc(r.RecordedAt) ||
                r.ResultJson is not { Length: > 0 and <= 8192 }) ||
            receipts.Select(r => r.RequestId).Distinct().Count() != receipts.Count ||
            events.Any(e => e.ActorId != actor || e.LibraryId != item.LibraryId || e.ItemId != item.Id ||
                !StandaloneProviderTextEventRules.Valid(e))) return null;
        try
        {
            var sorted = history.OrderBy(r => r.Revision).ToArray();
            var firstProvider = Array.FindIndex(sorted, r => r.Provider == Provider);
            if (firstProvider < 0) return null;
            // The pre-provider legacy path has exactly the original proof
            // bytes and historical limitations; it cannot absorb typed rows.
            var prefix = VerifyManualPrefix(item, sorted[..firstProvider], receipts);
            if (prefix == null) return null;
            var (prior, owners, seen, proofs, receiptMap) = prefix;
            var operationPairs = new Dictionary<Guid, (StandaloneProviderTextEvent Intent, StandaloneProviderTextEvent Terminal)>();
            var requestIds = receipts.Select(r => r.RequestId).ToHashSet();
            foreach (var group in events.GroupBy(e => e.OperationId))
            {
                var pair = group.OrderBy(e => e.Phase).ToArray();
                if (pair.Length != 2 || !StandaloneProviderTextEventRules.MatchingTerminal(pair[0], pair[1]) ||
                    pair[1].Status != "applied" || requestIds.Contains(group.Key) ||
                    !requestIds.Contains(pair[0].RequestId)) return null;
                operationPairs.Add(group.Key, (pair[0], pair[1]));
            }
            if (operationPairs.Values.Select(p => p.Intent.RequestId).Distinct().Count() != operationPairs.Count) return null;

            // Preview identifiers cannot be reused as another operation or
            // request. For a provider row the preview is that operation ID.
            // Read the canonical envelopes below before trusting their shape.
            var previews = new HashSet<Guid>();
            foreach (var id in seen)
            {
                if (!receiptMap.TryGetValue(id, out var receipt)) return null;
                using var envelopeJson = System.Text.Json.JsonDocument.Parse(receipt.ResultJson);
                var binding = envelopeJson.RootElement.TryGetProperty("Binding", out var bindingJson)
                    ? Read<Binding>(bindingJson.GetRawText()) : null;
                if (binding == null || !RegisterMixedPreview(binding.PreviewId, null, previews, requestIds, operationPairs))
                    return null;
            }
            var usedOperations = new HashSet<Guid>();
            DateTimeOffset lastTime = default;
            foreach (var row in sorted[firstProvider..])
            {
                var priorHistory = Digest(proofs);
                if (row.Revision != prior.Revision || (lastTime != default && row.CreatedAt < lastTime)) return null;
                if (row.Provider == Provider)
                {
                    var snapshot = Read<ProviderSnapshot>(row.MetadataJson);
                    if (snapshot == null || snapshot.Version != 1 || snapshot.Kind != Provider || row.PolicyRevision <= 0 ||
                        row.ExternalId != Provider + ":" + snapshot.OperationId.ToString("N") ||
                        snapshot.PriorItemRevision != prior.Revision || snapshot.PriorHistoryDigest != priorHistory ||
                        !ValidExternal(snapshot.Source, prior.Type, snapshot.ExternalId) || !Next(prior, snapshot.Work) ||
                        snapshot.PriorOwnersJson != MediaFieldOwners.Serialize(owners) ||
                        !ApplyFields(prior, snapshot.Work, snapshot.ChangedFields, owners, snapshot.Source) ||
                        snapshot.ResultOwnersJson != MediaFieldOwners.Serialize(owners) ||
                        snapshot.SelectionDigest != Digest(snapshot.ChangedFields) ||
                        !seen.Add(snapshot.RequestId) || !usedOperations.Add(snapshot.OperationId) ||
                        !operationPairs.TryGetValue(snapshot.OperationId, out var pair) ||
                        !receiptMap.TryGetValue(snapshot.RequestId, out var graph)) return null;
                    var typed = Read<Envelope<ProviderReceipt>>(graph.ResultJson);
                    if (!Bound(typed, Provider, item.Id) || typed!.Binding.PreviewId != snapshot.OperationId ||
                        !RegisterMixedPreview(typed.Binding.PreviewId, snapshot.OperationId, previews, requestIds, operationPairs)) return null;
                    var providerReceipt = typed.Result;
                    var snapshotDigest = Digest(row.MetadataJson);
                    if (providerReceipt != new ProviderReceipt(item.Id, item.LibraryId, snapshot.OperationId, snapshot.RequestId,
                        prior.Revision, snapshot.Work.Revision, row.Revision, row.AuthorityRevision,
                        providerReceipt.MembershipRevision, row.PolicyRevision, snapshot.ScopeDigest, snapshot.CandidateDigest,
                        snapshot.SelectionDigest, snapshotDigest) || providerReceipt.MembershipRevision <= 0 ||
                        graph.Fingerprint != Digest(new { receiptBinding = typed.Binding, receipt = providerReceipt, priorHistory }) ||
                        pair.Intent.RequestId != snapshot.RequestId || pair.Intent.ExpectedItemRevision != prior.Revision ||
                        pair.Intent.ExpectedHistoryRevision != row.Revision - 1 || pair.Intent.SourceAlias != snapshot.Source ||
                        pair.Intent.ScopeDigest != snapshot.ScopeDigest || pair.Intent.CandidateDigest != snapshot.CandidateDigest ||
                        pair.Intent.SelectionDigest != snapshot.SelectionDigest ||
                        pair.Terminal.ResultItemRevision != snapshot.Work.Revision ||
                        pair.Terminal.ResultHistoryRevision != row.Revision || pair.Terminal.SnapshotDigest != snapshotDigest ||
                        !pair.Terminal.RecordedAt.EqualsExact(row.CreatedAt) || !graph.RecordedAt.EqualsExact(row.CreatedAt) ||
                        (lastTime != default && pair.Intent.RecordedAt < lastTime)) return null;
                    // New chain order after a provider: one digest includes
                    // its exact row, receipt and both append-only event rows.
                    proofs.Add(Digest(new { row, graph, intent = pair.Intent, terminal = pair.Terminal }));
                    prior = snapshot.Work;
                }
                else if (row.Provider == MixedManual)
                {
                    var snapshot = Read<MixedManualSnapshot>(row.MetadataJson);
                    if (snapshot == null || snapshot.Version != 1 || snapshot.Kind != MixedManual ||
                        row.ExternalId != MixedManual + ":" + snapshot.RequestId.ToString("N") ||
                        snapshot.PriorItemRevision != prior.Revision || snapshot.PriorHistoryDigest != priorHistory ||
                        !IsDigest(snapshot.ScopeDigest) || !Next(prior, snapshot.Work) ||
                        snapshot.PriorOwnersJson != MediaFieldOwners.Serialize(owners) ||
                        !ApplyMixedManualFields(prior, snapshot.Work, snapshot.ChangedFields, owners) ||
                        snapshot.ResultOwnersJson != MediaFieldOwners.Serialize(owners) ||
                        !seen.Add(snapshot.RequestId) || !receiptMap.TryGetValue(snapshot.RequestId, out var graph)) return null;
                    var typed = Read<Envelope<MixedManualReceipt>>(graph.ResultJson);
                    if (!Bound(typed, MixedManual, item.Id) ||
                        !RegisterMixedPreview(typed!.Binding.PreviewId, null, previews, requestIds, operationPairs)) return null;
                    var result = typed.Result;
                    if (result != new MixedManualReceipt(item.Id, item.LibraryId, snapshot.RequestId, prior.Revision,
                        snapshot.Work.Revision, row.Revision, row.AuthorityRevision, result.MembershipRevision, row.PolicyRevision,
                        snapshot.ScopeDigest, Digest(row.MetadataJson)) || result.MembershipRevision <= 0 ||
                        graph.Fingerprint != Digest(new { receiptBinding = typed.Binding, receipt = result, priorHistory }) ||
                        !graph.RecordedAt.EqualsExact(row.CreatedAt)) return null;
                    proofs.Add(Digest(new { row, graph }));
                    prior = snapshot.Work;
                }
                else return null;
                lastTime = row.CreatedAt;
            }
            var current = new Work(item.Id, item.LibraryId, item.Revision, item.Title, item.Type,
                item.OriginalTitle, item.Year, item.Overview, item.CreatedAt);
            if (seen.Count != receipts.Count || usedOperations.Count != operationPairs.Count ||
                current != prior || !current.CreatedAt.EqualsExact(prior.CreatedAt) ||
                item.FieldOwnersJson != MediaFieldOwners.Serialize(owners) || !item.UpdatedAt.EqualsExact(lastTime)) return null;
            return Digest(proofs);
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private static bool RegisterMixedPreview(Guid previewId, Guid? expectedOperation, HashSet<Guid> seen,
        HashSet<Guid> requests, IReadOnlyDictionary<Guid, (StandaloneProviderTextEvent Intent, StandaloneProviderTextEvent Terminal)> pairs) =>
        previewId != Guid.Empty && seen.Add(previewId) && !requests.Contains(previewId) &&
        (expectedOperation == previewId || !pairs.ContainsKey(previewId));

    private static bool ApplyMixedManualFields(Work prior, Work next, IReadOnlyList<string>? fields,
        Dictionary<string, string> owners)
    {
        if (fields is not { Count: > 0 and <= 4 } || !fields.SequenceEqual(MixedManualFields.Where(fields.Contains))) return false;
        foreach (var field in MixedManualFields)
        {
            object? before = field switch { "title" => prior.Title, "original_title" => prior.OriginalTitle, "year" => prior.Year, _ => prior.Overview };
            object? after = field switch { "title" => next.Title, "original_title" => next.OriginalTitle, "year" => next.Year, _ => next.Overview };
            if (fields.Contains(field))
            {
                if (Equals(before, after)) return false;
                owners[field] = MediaFieldOwners.Manual; // Explicit clear still remains human-owned.
            }
            else if (!Equals(before, after)) return false;
        }
        return true;
    }
}
