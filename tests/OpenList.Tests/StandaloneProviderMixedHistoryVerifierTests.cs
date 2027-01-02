using System.Security.Cryptography;
using System.Text.Json;
using OpenList.Infrastructure.Backup;
using OpenList.Media.Domain;

namespace OpenList.Tests;

// Pure evidence fixtures. These are hypothetical completed chains, not
// database applications, restore acceptance, or new authorization receipts.
public sealed class StandaloneProviderMixedHistoryVerifierTests
{
    private const string Create = "standalone_metadata_create";
    private const string Manual = "standalone_manual_metadata_v1";
    private const string Provider = "standalone_provider_text_v1";
    private const string MixedManual = "standalone_provider_manual_v1";
    private static readonly DateTimeOffset At = new(2027, 1, 1, 1, 2, 3, TimeSpan.Zero);
    private static readonly string Scope = new('A', 64);
    private static readonly string Candidate = new('B', 64);
    private static string Digest<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    // Independent wire fixture records, not the verifier's internal records.
    private sealed record Work(long ItemId, long LibraryId, long Revision, string Title, MediaLibraryType Type,
        string? OriginalTitle, int? Year, string? Overview, DateTimeOffset CreatedAt);
    private sealed record Binding(Guid PreviewId, string TokenDigest, string ActorDigest, string Action, long ItemId);
    private sealed record Envelope<T>(Binding Binding, T Result, string? EvidenceDigest = null, string? NativeContentDigest = null);
    private sealed record LegacySnapshot(string Kind, Work Work, string? FieldOwnersJson, long PriorItemRevision);
    private sealed record LegacyReceipt(long ItemId, long LibraryId, long ItemRevision, long HistoryRevision, string SnapshotDigest,
        long OwnershipRevision, long MembershipRevision, long PolicyRevision, string LibraryDigest, string PolicyDigest);
    private sealed record ProviderSnapshot(int Version, string Kind, Guid OperationId, Guid RequestId, string Source,
        string ExternalId, long PriorItemRevision, Work Work, string? PriorOwnersJson, string? ResultOwnersJson,
        IReadOnlyList<string> ChangedFields, string PriorHistoryDigest, string ScopeDigest, string CandidateDigest, string SelectionDigest);
    private sealed record ProviderReceipt(long ItemId, long LibraryId, Guid OperationId, Guid RequestId, long PriorItemRevision,
        long ResultItemRevision, long HistoryRevision, long OwnershipRevision, long MembershipRevision, long PolicyRevision,
        string ScopeDigest, string CandidateDigest, string SelectionDigest, string SnapshotDigest);
    private sealed record MixedSnapshot(int Version, string Kind, Guid RequestId, long PriorItemRevision,
        Work Work, string? PriorOwnersJson, string? ResultOwnersJson, IReadOnlyList<string> ChangedFields,
        string PriorHistoryDigest, string ScopeDigest);
    private sealed record MixedReceipt(long ItemId, long LibraryId, Guid RequestId, long PriorItemRevision,
        long ResultItemRevision, long HistoryRevision, long OwnershipRevision, long MembershipRevision, long PolicyRevision,
        string ScopeDigest, string SnapshotDigest);

    private sealed class Fixture
    {
        private Work current = new(10, 20, 1, "Seed", MediaLibraryType.Movie, null, null, null, At);
        private readonly Dictionary<string, string> owners = new(StringComparer.Ordinal) { ["title"] = MediaFieldOwners.Manual };
        private readonly List<string> proofs = [];
        internal List<WorkMetadataRevision> History { get; } = [];
        internal List<ResourceGraphReceipt> Receipts { get; } = [];
        internal List<StandaloneProviderTextEvent> Events { get; } = [];
        internal string ExpectedDigest => Digest(proofs);
        internal MediaItem Item
        {
            get
            {
                var item = MediaItem.NewStandaloneMetadata(current.LibraryId, current.Type, current.Title,
                    current.OriginalTitle, current.Year, current.Overview, current.CreatedAt);
                item.Id = current.ItemId;
                item.Revision = current.Revision;
                item.UpdatedAt = History.LastOrDefault()?.CreatedAt ?? At;
                item.FieldOwnersJson = OwnerJson();
                return item;
            }
        }
        private string? OwnerJson() => MediaFieldOwners.Serialize(owners);
        internal Fixture()
        {
            var creation = Graph(Guid.NewGuid(), At, new Envelope<Work>(Bind(Create, current.LibraryId), current), Scope);
            Receipts.Add(creation);
            proofs.Add(Digest(new { creation.RequestId, creation.Fingerprint, creation.ResultJson }));
        }
        private static Binding Bind(string action, long id, Guid? preview = null) =>
            new(preview ?? Guid.NewGuid(), Candidate, Scope, action, id);
        private static ResourceGraphReceipt Graph<T>(Guid request, DateTimeOffset at, Envelope<T> envelope, string fingerprint) =>
            new() { RequestId = request, ActorId = 1, Fingerprint = fingerprint, ResultJson = JsonSerializer.Serialize(envelope), RecordedAt = at };
        private WorkMetadataRevision Row(string kind, Guid id, object snapshot) =>
            new()
            {
                ItemId = current.ItemId, LibraryId = current.LibraryId, Revision = current.Revision,
                AuthorityRevision = 2, PolicyRevision = 3, Provider = kind == Manual ? MediaFieldOwners.Manual : kind,
                ExternalId = kind + ":" + id.ToString("N"), MetadataJson = JsonSerializer.Serialize(snapshot),
                CreatedAt = At.AddSeconds(current.Revision * 2)
            };
        internal void LegacyManual()
        {
            var id = Guid.NewGuid();
            var next = current with { Revision = current.Revision + 1, Title = "Human corrected" };
            var row = Row(Manual, id, new LegacySnapshot(Manual, next, OwnerJson(), current.Revision));
            var graph = Graph(id, row.CreatedAt, new Envelope<LegacyReceipt>(Bind(Manual, current.ItemId),
                new(current.ItemId, current.LibraryId, next.Revision, row.Revision, Digest(row.MetadataJson),
                    row.AuthorityRevision, 4, row.PolicyRevision, Candidate, Scope)), Scope);
            History.Add(row);
            Receipts.Add(graph);
            proofs.Add(Digest(new { row.Revision, row.AuthorityRevision, row.PolicyRevision, row.ExternalId,
                row.MetadataJson, row.CreatedAt, graph.Fingerprint, graph.ResultJson }));
            current = next;
        }
        internal void Fill(string field, object value, Guid? operationOverride = null, string? priorHistoryOverride = null)
        {
            var operation = operationOverride ?? Guid.NewGuid();
            var request = Guid.NewGuid();
            var oldOwners = OwnerJson();
            var next = field switch
            {
                "original_title" => current with { OriginalTitle = (string)value, Revision = current.Revision + 1 },
                "year" => current with { Year = (int)value, Revision = current.Revision + 1 },
                "overview" => current with { Overview = (string)value, Revision = current.Revision + 1 },
                "title" => current with { Title = (string)value, Revision = current.Revision + 1 },
                _ => current with { Revision = current.Revision + 1 }
            };
            owners[field] = "standalone-provider:tmdb";
            string[] selection = [field];
            var priorHistory = priorHistoryOverride ?? ExpectedDigest;
            var snapshot = new ProviderSnapshot(1, Provider, operation, request, "tmdb", "123", current.Revision, next,
                oldOwners, OwnerJson(), selection, priorHistory, Scope, Candidate, Digest(selection));
            var row = Row(Provider, operation, snapshot);
            var receiptBinding = Bind(Provider, current.ItemId, operation);
            var receipt = new ProviderReceipt(current.ItemId, current.LibraryId, operation, request, current.Revision, next.Revision,
                row.Revision, row.AuthorityRevision, 4, row.PolicyRevision, Scope, Candidate, Digest(selection), Digest(row.MetadataJson));
            var graph = Graph(request, row.CreatedAt, new Envelope<ProviderReceipt>(receiptBinding, receipt),
                Digest(new { receiptBinding, receipt, priorHistory }));
            var intent = new StandaloneProviderTextEvent
            {
                OperationId = operation, RequestId = request, Phase = 1, ActorId = 1, LibraryId = current.LibraryId, ItemId = current.ItemId,
                ExpectedItemRevision = current.Revision, ExpectedHistoryRevision = current.Revision - 1, SourceAlias = "tmdb",
                ScopeDigest = Scope, CandidateDigest = Candidate, SelectionDigest = Digest(selection), RecordedAt = row.CreatedAt.AddSeconds(-1)
            };
            var terminal = new StandaloneProviderTextEvent
            {
                OperationId = operation, RequestId = request, Phase = 2, ActorId = 1, LibraryId = current.LibraryId, ItemId = current.ItemId,
                ExpectedItemRevision = current.Revision, ExpectedHistoryRevision = current.Revision - 1, SourceAlias = "tmdb",
                ScopeDigest = Scope, CandidateDigest = Candidate, SelectionDigest = Digest(selection), Status = "applied",
                ResultItemRevision = next.Revision, ResultHistoryRevision = row.Revision, SnapshotDigest = Digest(row.MetadataJson),
                RecordedAt = row.CreatedAt
            };
            History.Add(row);
            Receipts.Add(graph);
            Events.AddRange([intent, terminal]);
            proofs.Add(Digest(new { row, graph, intent, terminal }));
            current = next;
        }

        internal void Human(string? newOverview = null, string[]? selection = null, string? priorHistoryOverride = null, Guid? preview = null)
        {
            var request = Guid.NewGuid();
            var oldOwners = OwnerJson();
            var next = current with { Overview = newOverview, Revision = current.Revision + 1 };
            owners["overview"] = MediaFieldOwners.Manual;
            var priorHistory = priorHistoryOverride ?? ExpectedDigest;
            var snapshot = new MixedSnapshot(1, MixedManual, request, current.Revision, next, oldOwners, OwnerJson(),
                selection ?? ["overview"], priorHistory, Scope);
            var row = Row(MixedManual, request, snapshot);
            var receiptBinding = Bind(MixedManual, current.ItemId, preview);
            var receipt = new MixedReceipt(current.ItemId, current.LibraryId, request, current.Revision,
                next.Revision, row.Revision, row.AuthorityRevision, 4, row.PolicyRevision, Scope, Digest(row.MetadataJson));
            var graph = Graph(request, row.CreatedAt, new Envelope<MixedReceipt>(receiptBinding, receipt),
                Digest(new { receiptBinding, receipt, priorHistory }));
            History.Add(row);
            Receipts.Add(graph);
            proofs.Add(Digest(new { row, graph }));
            current = next;
        }
        internal string? Verify(MediaItem? item = null) =>
            StandaloneProviderHistoryVerifier.CompletedMixedHistoryDigest(item ?? Item, 1, History, Receipts, Events);
    }
    private static Fixture First()
    {
        var f = new Fixture();
        f.LegacyManual();
        f.Fill("overview", "Provider one");
        return f;
    }
    private static Fixture Mixed()
    {
        var f = First();
        f.Human(); // Explicit clear remains manual-owned.
        f.Fill("year", 2020); // Different, truly empty field only.
        return f;
    }

    [Test]
    public async Task Legacy_first_application_remains_valid_and_new_digest_is_canonical()
    {
        var first = First();
        await Assert.That(StandaloneProviderHistoryVerifier.VerifyFirstApplication(first.Item, 1, first.History, first.Receipts, first.Events)).IsTrue();
        await Assert.That(first.Verify()).IsEqualTo(first.ExpectedDigest);
        first.Human("Human override");
        await Assert.That(first.Verify()).IsEqualTo(first.ExpectedDigest);
        await Assert.That(StandaloneProviderHistoryVerifier.VerifyFirstApplication(first.Item, 1, first.History, first.Receipts, first.Events)).IsFalse();
        first.Fill("year", 2020);
        await Assert.That(first.Verify()).IsEqualTo(first.ExpectedDigest);
        await Assert.That(MediaFieldOwners.Parse(first.Item.FieldOwnersJson)["overview"]).IsEqualTo(MediaFieldOwners.Manual);
    }

    [Test]
    public async Task Provider_manual_provider_clear_and_input_permutations_are_valid()
    {
        var f = Mixed();
        await Assert.That(f.Verify()).IsEqualTo(f.ExpectedDigest);
        await Assert.That(f.Item.Overview).IsNull();
        await Assert.That(MediaFieldOwners.Parse(f.Item.FieldOwnersJson)["overview"]).IsEqualTo(MediaFieldOwners.Manual);
        await Assert.That(MediaFieldOwners.Parse(f.Item.FieldOwnersJson)["year"]).IsEqualTo("standalone-provider:tmdb");
        var current = f.Item;
        f.History.Reverse();
        f.Receipts.Reverse();
        f.Events.Reverse();
        await Assert.That(f.Verify(current)).IsEqualTo(f.ExpectedDigest);
    }

    [Test]
    public async Task Even_recomputed_graph_fingerprints_cannot_authorize_overwrite_or_illegal_fields()
    {
        var f = First();
        f.Fill("overview", "Provider overwrite");
        await Assert.That(f.Verify()).IsNull();
        f = First(); f.Human(); f.Fill("overview", "Fill cleared field");
        await Assert.That(f.Verify()).IsNull();
        f = First(); f.Fill("title", "Provider controls title");
        await Assert.That(f.Verify()).IsNull();
        f = First(); f.Human("Human override", ["title"]);
        await Assert.That(f.Verify()).IsNull();
        f = First(); f.Human("Human override", ["overview", "overview"]);
        await Assert.That(f.Verify()).IsNull();
        f = First(); f.Human("Provider one"); // A no-change action cannot invent an owner takeover.
        await Assert.That(f.Verify()).IsNull();
    }

    [Test]
    public async Task Complete_history_receipts_events_and_current_item_must_match()
    {
        var f = Mixed(); f.History.RemoveAt(1); await Assert.That(f.Verify()).IsNull();
        f = Mixed(); f.History[2].Revision++; await Assert.That(f.Verify()).IsNull();
        f = Mixed(); f.History[2].MetadataJson = f.History[2].MetadataJson.Replace(MixedManual, Manual);
        await Assert.That(f.Verify()).IsNull();
        f = Mixed(); f.Receipts[^1].Fingerprint = Scope; await Assert.That(f.Verify()).IsNull();
        f = Mixed(); f.Receipts[^1].ActorId = 2; await Assert.That(f.Verify()).IsNull();
        f = Mixed(); f.Receipts.RemoveAt(2); await Assert.That(f.Verify()).IsNull();
        f = Mixed(); f.Events.RemoveAt(1); await Assert.That(f.Verify()).IsNull();
        f = Mixed(); f.Events[2].CandidateDigest = Scope; await Assert.That(f.Verify()).IsNull();
        f = Mixed(); f.Events[3].SnapshotDigest = Scope; await Assert.That(f.Verify()).IsNull();
        f = Mixed(); f.Events[3].Status = "superseded"; f.Events[3].ResultItemRevision = null;
        f.Events[3].ResultHistoryRevision = null; f.Events[3].SnapshotDigest = null;
        await Assert.That(f.Verify()).IsNull();
        f = Mixed(); var item = f.Item; item.Year = 1999; await Assert.That(f.Verify(item)).IsNull();
        f = Mixed(); item = f.Item; item.FieldOwnersJson = "{}"; await Assert.That(f.Verify(item)).IsNull();
        f = Mixed(); item = f.Item; item.PosterPath = "synthetic"; await Assert.That(f.Verify(item)).IsNull();
    }

    [Test]
    public async Task Cross_namespace_collisions_and_rebased_snapshots_are_refused()
    {
        var f = First();
        f.Fill("year", 2020, operationOverride: f.Receipts[0].RequestId);
        await Assert.That(f.Verify()).IsNull();
        f = First();
        f.Human("Human override", preview: f.Events[0].OperationId);
        await Assert.That(f.Verify()).IsNull();
        f = First();
        f.Human("Human override", priorHistoryOverride: Scope);
        await Assert.That(f.Verify()).IsNull();
        f = First();
        f.Human();
        f.Fill("year", 2020, priorHistoryOverride: Scope);
        await Assert.That(f.Verify()).IsNull();
        f = Mixed();
        f.Events[2].RequestId = f.Events[0].RequestId;
        f.Events[3].RequestId = f.Events[0].RequestId;
        await Assert.That(f.Verify()).IsNull();
    }
}
