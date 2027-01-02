using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Backup;

// A2.2a: pure evidence verifier for the first provider application only.
// No DB, authorization, restore, route, provider or reader grant is involved.
// The caller must supply the complete scoped history/receipt/event inventory;
// a successful result is historical consistency, not a current permission.
internal static partial class StandaloneProviderHistoryVerifier
{
    private const string Create = "standalone_metadata_create";
    private const string Manual = "standalone_manual_metadata_v1";
    private const string Provider = "standalone_provider_text_v1";
    private const int Limit = 128;
    private static readonly string[] ProviderFields = ["original_title", "year", "overview"];

    // Keep wire names/order exact with the existing producer. Do not share
    // Media's private authorization objects with Infrastructure.
    private sealed record Work(long ItemId, long LibraryId, long Revision, string Title, MediaLibraryType Type,
        string? OriginalTitle, int? Year, string? Overview, DateTimeOffset CreatedAt);
    private sealed record Input(string? Title, MediaLibraryType Type, string? OriginalTitle, int? Year, string? Overview);
    private sealed record Binding(Guid PreviewId, string TokenDigest, string ActorDigest, string Action, long ItemId);
    private sealed record Envelope<T>(Binding Binding, T Result, string? EvidenceDigest = null, string? NativeContentDigest = null);
    private sealed record ManualSnapshot(string Kind, Work Work, string? FieldOwnersJson, long PriorItemRevision);
    private sealed record ManualReceipt(long ItemId, long LibraryId, long ItemRevision, long HistoryRevision, string SnapshotDigest,
        long OwnershipRevision, long MembershipRevision, long PolicyRevision, string LibraryDigest, string PolicyDigest);
    private sealed record ProviderSnapshot(int Version, string Kind, Guid OperationId, Guid RequestId, string Source,
        string ExternalId, long PriorItemRevision, Work Work, string? PriorOwnersJson, string? ResultOwnersJson,
        IReadOnlyList<string> ChangedFields, string PriorHistoryDigest, string ScopeDigest, string CandidateDigest, string SelectionDigest);
    private sealed record ProviderReceipt(long ItemId, long LibraryId, Guid OperationId, Guid RequestId, long PriorItemRevision,
        long ResultItemRevision, long HistoryRevision, long OwnershipRevision, long MembershipRevision, long PolicyRevision,
        string ScopeDigest, string CandidateDigest, string SelectionDigest, string SnapshotDigest);

    private static string Digest<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
    private static bool Utc(DateTimeOffset time) => time != default && time.Offset == TimeSpan.Zero;
    private static T? Read<T>(string? json) where T : class
    {
        if (json is not { Length: > 0 and <= 8192 }) return null;
        var result = JsonSerializer.Deserialize<T>(json);
        // Stored envelopes are typed default-serializer output, not arbitrary JSON.
        // Reject duplicate fields, unknown fields and noncanonical encodings.
        return result != null && JsonSerializer.Serialize(result) == json ? result : null;
    }
    private static bool Bound<T>(Envelope<T>? envelope, string action, long id) where T : class =>
        envelope is { Binding: not null, Result: not null, EvidenceDigest: null, NativeContentDigest: null } &&
        envelope.Binding.Action == action && envelope.Binding.ItemId == id && envelope.Binding.PreviewId != Guid.Empty &&
        IsDigest(envelope.Binding.TokenDigest) && IsDigest(envelope.Binding.ActorDigest);

    private static bool Normalized(Work w) =>
        !string.IsNullOrWhiteSpace(w.Title) && w.Title.Length <= 200 && w.Title == w.Title.Trim() &&
        !w.Title.Any(char.IsControl) &&
        (w.OriginalTitle == null || w.OriginalTitle.Length is > 0 and <= 200 && w.OriginalTitle == w.OriginalTitle.Trim() &&
         !w.OriginalTitle.Any(char.IsControl)) &&
        (w.Overview == null || w.Overview.Length is > 0 and <= 4000 && w.Overview == w.Overview.Trim() &&
         !w.Overview.Any(c => char.IsControl(c) && c is not '\r' and not '\n' and not '\t')) &&
        w.Year is not (< 1800 or > 2100) && w.Type is (MediaLibraryType.Movie or MediaLibraryType.TvShow or MediaLibraryType.Code) &&
        Utc(w.CreatedAt) && JsonSerializer.Serialize(new Input(w.Title, w.Type, w.OriginalTitle, w.Year, w.Overview)).Length <= 6500;

    private static bool Next(Work previous, Work? next) => next != null && Normalized(next) &&
        next.ItemId == previous.ItemId && next.LibraryId == previous.LibraryId && next.Revision == previous.Revision + 1 &&
        next.Type == previous.Type && next.CreatedAt.EqualsExact(previous.CreatedAt);

    private static bool ValidExternal(string source, MediaLibraryType type, string? id) => id is { Length: > 0 and <= 128 } &&
        (source == "tmdb" && type is (MediaLibraryType.Movie or MediaLibraryType.TvShow) && id.All(char.IsAsciiDigit) &&
         long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0 ||
         source == "code" && type == MediaLibraryType.Code && id.Any(char.IsAsciiLetterOrDigit) &&
         id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'));

    private static bool ApplyFields(Work prior, Work next, IReadOnlyList<string>? fields, Dictionary<string, string> owners, string source)
    {
        if (fields is not { Count: > 0 and <= 3 } || !fields.SequenceEqual(ProviderFields.Where(fields.Contains)) ||
            prior.Title != next.Title) return false;
        foreach (var f in ProviderFields)
        {
            object? before = f switch { "original_title" => prior.OriginalTitle, "year" => prior.Year, _ => prior.Overview };
            object? after = f switch { "original_title" => next.OriginalTitle, "year" => next.Year, _ => next.Overview };
            if (fields.Contains(f))
            {
                if (before != null || after == null || owners.ContainsKey(f)) return false;
                owners[f] = "standalone-provider:" + source;
            }
            else if (!Equals(before, after)) return false;
        }
        return true;
    }

    private sealed record ManualPrefix(Work Prior, Dictionary<string, string> Owners, HashSet<Guid> Seen,
        List<string> Proofs, Dictionary<Guid, ResourceGraphReceipt> ReceiptMap);

    private static ManualPrefix? VerifyManualPrefix(MediaItem item, IReadOnlyList<WorkMetadataRevision> history,
        IReadOnlyList<ResourceGraphReceipt> receipts)
    {
        // Creation and old manual fingerprints contain historical scope not
        // retained in full. Their exact stored hashes form the prefix; they
        // cannot be independently re-created or resist a whole-DB writer.
        var creations = receipts.Select(r => (Row: r, Envelope: Read<Envelope<Work>>(r.ResultJson)))
            .Where(x => Bound(x.Envelope, Create, item.LibraryId)).ToArray();
        if (creations.Length != 1) return null;
        var creation = creations[0];
        var prior = creation.Envelope!.Result;
        if (prior.ItemId != item.Id || prior.LibraryId != item.LibraryId || prior.Revision != 1 || !Normalized(prior)) return null;
        var owners = new Dictionary<string, string>(StringComparer.Ordinal) { ["title"] = MediaFieldOwners.Manual };
        if (prior.OriginalTitle != null) owners["original_title"] = MediaFieldOwners.Manual;
        if (prior.Year != null) owners["year"] = MediaFieldOwners.Manual;
        if (prior.Overview != null) owners["overview"] = MediaFieldOwners.Manual;
        var seen = new HashSet<Guid> { creation.Row.RequestId };
        var proofs = new List<string> { Digest(new { creation.Row.RequestId, creation.Row.Fingerprint, creation.Row.ResultJson }) };
        var receiptMap = receipts.ToDictionary(r => r.RequestId);

        foreach (var row in history.OrderBy(r => r.Revision))
        {
            if (row.Revision != prior.Revision || row.Provider != MediaFieldOwners.Manual ||
                row.ExternalId is not { } external || !external.StartsWith(Manual + ":", StringComparison.Ordinal) ||
                !Guid.TryParseExact(external[(Manual.Length + 1)..], "N", out var id) || !seen.Add(id) ||
                !receiptMap.TryGetValue(id, out var receipt)) return null;
            var snapshot = Read<ManualSnapshot>(row.MetadataJson);
            var envelope = Read<Envelope<ManualReceipt>>(receipt.ResultJson);
            if (!Bound(envelope, Manual, item.Id) || snapshot == null || snapshot.Kind != Manual ||
                snapshot.PriorItemRevision != prior.Revision || !Next(prior, snapshot.Work)) return null;
            var result = envelope!.Result;
            if (result.ItemId != item.Id || result.LibraryId != item.LibraryId || result.ItemRevision != snapshot.Work.Revision ||
                result.HistoryRevision != row.Revision || result.OwnershipRevision != row.AuthorityRevision ||
                result.PolicyRevision != row.PolicyRevision || result.MembershipRevision <= 0 ||
                !IsDigest(result.LibraryDigest) || !IsDigest(result.PolicyDigest) || result.SnapshotDigest != Digest(row.MetadataJson)) return null;
            var next = snapshot.Work;
            if (prior.Title != next.Title) owners["title"] = MediaFieldOwners.Manual;
            if (prior.OriginalTitle != next.OriginalTitle) owners["original_title"] = MediaFieldOwners.Manual;
            if (prior.Year != next.Year) owners["year"] = MediaFieldOwners.Manual;
            if (prior.Overview != next.Overview) owners["overview"] = MediaFieldOwners.Manual;
            if (snapshot.FieldOwnersJson != MediaFieldOwners.Serialize(owners)) return null;
            proofs.Add(Digest(new { row.Revision, row.AuthorityRevision, row.PolicyRevision, row.ExternalId,
                row.MetadataJson, row.CreatedAt, receipt.Fingerprint, receipt.ResultJson }));
            prior = next;
        }

        return new(prior, owners, seen, proofs, receiptMap);
    }

    // Recovery-only shape evidence. No successful provider application or
    // provider field is permitted in a quarantined all-manual chain.
    internal static bool VerifyQuarantined(MediaItem item, long actor, IReadOnlyList<WorkMetadataRevision> history,
        IReadOnlyList<ResourceGraphReceipt> receipts, IReadOnlyList<StandaloneProviderTextEvent> events)
    {
        if (actor <= 0 || item.Id <= 0 || item.LibraryId <= 0 || item.Revision is < 1 or > Limit + 1 ||
            item.WorkOrigin != MediaWorkOrigin.Standalone || item.DirectoryPath != null || item.Status != MediaItemStatus.Ignored ||
            item.Folded || item.SourceRootDraftId != null || item.SourceRootIdentity != null || item.SourceRootVersion != null ||
            item.SourceRootGeneration != null || item.MetadataProvider != null || item.TmdbId != null || item.Code != null ||
            item.PosterPath != null || item.BackdropPath != null || !Utc(item.UpdatedAt) ||
            history.Count != item.Revision - 1 || receipts.Count != item.Revision || events.Count == 0 ||
            history.Any(r => r.ItemId != item.Id || r.LibraryId != item.LibraryId || r.AuthorityRevision <= 0 ||
                r.PolicyRevision < 0 || !Utc(r.CreatedAt)) ||
            receipts.Any(r => r.ActorId != actor || r.RequestId == Guid.Empty || !IsDigest(r.Fingerprint) || !Utc(r.RecordedAt)) ||
            receipts.Select(r => r.RequestId).Distinct().Count() != receipts.Count ||
            events.Any(e => e.ActorId != actor || e.LibraryId != item.LibraryId || e.ItemId != item.Id ||
                !StandaloneProviderTextEventRules.Valid(e) || e.ExpectedItemRevision > item.Revision)) return false;
        try
        {
            var prefix = VerifyManualPrefix(item, history, receipts);
            if (prefix == null || prefix.Seen.Count != receipts.Count) return false;
            var pending = 0;
            var requestIds = new HashSet<Guid>();
            foreach (var group in events.GroupBy(e => e.OperationId))
            {
                var pair = group.OrderBy(e => e.Phase).ToArray();
                if (pair.Length is < 1 or > 2 || pair[0].Phase != 1 ||
                    !requestIds.Add(pair[0].RequestId) || prefix.Seen.Contains(pair[0].RequestId)) return false;
                if (pair.Length == 1) pending++;
                else if (!StandaloneProviderTextEventRules.MatchingTerminal(pair[0], pair[1]) || pair[1].Status == "applied") return false;
            }
            var current = new Work(item.Id, item.LibraryId, item.Revision, item.Title, item.Type,
                item.OriginalTitle, item.Year, item.Overview, item.CreatedAt);
            return pending <= 1 && prefix.Prior == current && prefix.Prior.CreatedAt.EqualsExact(current.CreatedAt) &&
                item.FieldOwnersJson == MediaFieldOwners.Serialize(prefix.Owners);
        }
        catch (JsonException) { return false; }
    }
    internal static bool VerifyFirstApplication(MediaItem item, long actor, IReadOnlyList<WorkMetadataRevision> history,
        IReadOnlyList<ResourceGraphReceipt> receipts, IReadOnlyList<StandaloneProviderTextEvent> events)
    {
        if (actor <= 0 || item.Id <= 0 || item.LibraryId <= 0 || item.Revision is < 2 or > Limit + 2 ||
            item.WorkOrigin != MediaWorkOrigin.Standalone || item.DirectoryPath != null || item.Status != MediaItemStatus.Ignored ||
            item.Folded || item.SourceRootDraftId != null || item.SourceRootIdentity != null || item.SourceRootVersion != null ||
            item.SourceRootGeneration != null || item.MetadataProvider != null || item.TmdbId != null || item.Code != null ||
            item.PosterPath != null || item.BackdropPath != null ||
            history.Count != item.Revision - 1 || receipts.Count != item.Revision || events.Count != 2 ||
            history.Any(r => r.ItemId != item.Id || r.LibraryId != item.LibraryId || r.AuthorityRevision <= 0 ||
                r.PolicyRevision < 0 || !Utc(r.CreatedAt)) ||
            receipts.Any(r => r.ActorId != actor || r.RequestId == Guid.Empty || !IsDigest(r.Fingerprint) || !Utc(r.RecordedAt)) ||
            receipts.Select(r => r.RequestId).Distinct().Count() != receipts.Count ||
            events.Any(e => e.ActorId != actor || e.LibraryId != item.LibraryId || e.ItemId != item.Id ||
                !StandaloneProviderTextEventRules.Valid(e))) return false;
        try
        {
            var sorted = history.OrderBy(r => r.Revision).ToArray();
            var prefix = VerifyManualPrefix(item, sorted[..^1], receipts);
            if (prefix == null) return false;
            var (prior, owners, seen, proofs, receiptMap) = prefix;
            var last = sorted[^1];
            var provider = Read<ProviderSnapshot>(last.MetadataJson);
            var priorHistory = Digest(proofs);
            if (provider == null || provider.Version != 1 || provider.Kind != Provider || last.Provider != Provider ||
                last.PolicyRevision <= 0 || last.Revision != prior.Revision || provider.PriorItemRevision != prior.Revision ||
                provider.OperationId == Guid.Empty || provider.RequestId == Guid.Empty ||
                last.ExternalId != Provider + ":" + provider.OperationId.ToString("N") ||
                provider.PriorHistoryDigest != priorHistory || !ValidExternal(provider.Source, prior.Type, provider.ExternalId) ||
                !Next(prior, provider.Work) || provider.PriorOwnersJson != MediaFieldOwners.Serialize(owners) ||
                !ApplyFields(prior, provider.Work, provider.ChangedFields, owners, provider.Source) ||
                provider.ResultOwnersJson != MediaFieldOwners.Serialize(owners) ||
                provider.SelectionDigest != Digest(provider.ChangedFields) ||
                !seen.Add(provider.RequestId) || !receiptMap.TryGetValue(provider.RequestId, out var graph)) return false;
            var typed = Read<Envelope<ProviderReceipt>>(graph.ResultJson);
            if (!Bound(typed, Provider, item.Id) || typed!.Binding.PreviewId != provider.OperationId ||
                seen.Count != receipts.Count) return false;
            var providerReceipt = typed.Result;
            var snapshotDigest = Digest(last.MetadataJson);
            if (providerReceipt != new ProviderReceipt(item.Id, item.LibraryId, provider.OperationId, provider.RequestId,
                prior.Revision, provider.Work.Revision, last.Revision, last.AuthorityRevision, providerReceipt.MembershipRevision,
                last.PolicyRevision, provider.ScopeDigest, provider.CandidateDigest, provider.SelectionDigest, snapshotDigest) ||
                providerReceipt.MembershipRevision <= 0 ||
                graph.Fingerprint != Digest(new { receiptBinding = typed.Binding, receipt = providerReceipt, priorHistory })) return false;

            // A2.1b is the only supported writer: exactly one intent and one
            // applied terminal. Other attempts are quarantined, not accepted as
            // a mixed chain until a separate terminal/history policy is verified.
            var pair = events.OrderBy(e => e.Phase).ToArray();
            var intent = pair[0];
            var terminal = pair[1];
            if (!StandaloneProviderTextEventRules.MatchingTerminal(intent, terminal) ||
                intent.OperationId != provider.OperationId || terminal.Status != "applied" ||
                intent.RequestId != provider.RequestId || intent.ExpectedItemRevision != prior.Revision ||
                intent.ExpectedHistoryRevision != last.Revision - 1 || intent.SourceAlias != provider.Source ||
                intent.ScopeDigest != provider.ScopeDigest || intent.CandidateDigest != provider.CandidateDigest ||
                intent.SelectionDigest != provider.SelectionDigest || terminal.ResultItemRevision != provider.Work.Revision ||
                terminal.ResultHistoryRevision != last.Revision || terminal.SnapshotDigest != snapshotDigest ||
                !terminal.RecordedAt.EqualsExact(last.CreatedAt) || !graph.RecordedAt.EqualsExact(last.CreatedAt)) return false;
            var current = new Work(item.Id, item.LibraryId, item.Revision, item.Title, item.Type,
                item.OriginalTitle, item.Year, item.Overview, item.CreatedAt);
            return current == provider.Work && current.CreatedAt.EqualsExact(provider.Work.CreatedAt) &&
                item.FieldOwnersJson == provider.ResultOwnersJson && item.UpdatedAt.EqualsExact(last.CreatedAt);
        }
        catch (JsonException) { return false; }
    }

    // Narrow internal historical anchor for d1 restore only. It never grants
    // current access or reconstructs ephemeral host/session/approval proofs.
    internal sealed record PosterHistoryAnchor(string Source, string ExternalId, Guid TextOperationId, Guid TextRequestId,
        long TextRevision, long TextHistoryRevision, long OwnerRevision, long MemberRevision, long PolicyRevision,
        string SnapshotDigest, string ChainDigest);

    internal static PosterHistoryAnchor? GetPosterHistoryAnchor(MediaItem item, long actor,
        IReadOnlyList<WorkMetadataRevision> history, IReadOnlyList<ResourceGraphReceipt> receipts,
        IReadOnlyList<StandaloneProviderTextEvent> events, MediaWorkOwnership owner, MediaLibraryItemLink member)
    {
        if (!VerifyFirstApplication(item, actor, history, receipts, events)) return null;
        var sorted = history.OrderBy(r => r.Revision).ToList();
        var ledger = events.OrderBy(e => e.Phase).ToList();
        var last = sorted[^1]; var terminal = ledger[1];
        try
        {
            var snapshot = Read<ProviderSnapshot>(last.MetadataJson);
            var graph = receipts.Single(r => r.RequestId == terminal.RequestId);
            var envelope = Read<Envelope<ProviderReceipt>>(graph.ResultJson);
            if (snapshot == null || envelope is not { Result: not null } || owner.ItemId != item.Id || owner.Archived ||
                owner.PrimaryLibraryId != item.LibraryId || owner.Revision != last.AuthorityRevision ||
                member.ItemId != item.Id || member.LibraryId != item.LibraryId || member.Status != "included" ||
                member.Revision != envelope.Result.MembershipRevision || terminal.SnapshotDigest == null) return null;
            // Exact same names, types, ordering, and serializer as the real
            // current poster authority capture. Historical config not retained
            // is NOT reconstructed or accepted through a matching digest alone.
            return new(snapshot.Source, snapshot.ExternalId, terminal.OperationId, terminal.RequestId,
                item.Revision, last.Revision, owner.Revision, member.Revision, last.PolicyRevision,
                terminal.SnapshotDigest, Digest(new { history = sorted, receipts = receipts.OrderBy(r => r.RequestId), ledger, owner, member }));
        }
        catch (JsonException) { return null; }
    }
}
