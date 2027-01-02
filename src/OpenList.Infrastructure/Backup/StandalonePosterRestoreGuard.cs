using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Backup;

// B1.2d1. Historical consistency and immutable recovery evidence, NOT a
// current read permission. The existing A2, Graph, Primary and ACL guards
// must run in the same restore transaction and are not replaced.
internal sealed class StandalonePosterRestoreGuard
{
    private sealed record OperationEvidence(StandalonePosterEvent[] Pair, string? ObjectProof, string ScopeProof)
    {
        internal string Exact => Digest(new { Pair, ObjectProof, ScopeProof });
    }
    private readonly Dictionary<Guid, OperationEvidence> _operations;
    private StandalonePosterRestoreGuard(Dictionary<Guid, OperationEvidence> operations) => _operations = operations;
    private const int Limit = StandalonePosterArchiveBudget.MaxEvents;
    private const int ChainLimit = 130;
    private static BackupException Refused(string detail) => new("Standalone poster restore refused: " + detail, 409);

    private static string Digest<T>(T value)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        if (bytes.Length > 64 * 1024) throw Refused("evidence exceeds limits");
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static bool CurrentPolicy(PrimaryMetadataPolicy policy, StandalonePosterEvent e)
    {
        if (policy.LibraryId != e.LibraryId || policy.Revision != e.PolicyRevision ||
            policy.Mode is not ("manual" or "confirm_first" or "automatic") ||
            string.IsNullOrWhiteSpace(policy.Language) || policy.Language.Length > 32 ||
            !policy.Language.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') || policy.SourcesJson.Length > 4096) return false;
        try
        {
            var sources = JsonSerializer.Deserialize<string[]>(policy.SourcesJson);
            return sources is { Length: > 0 and <= 16 } && sources.Distinct(StringComparer.Ordinal).Count() == sources.Length &&
                sources.All(s => s is "tmdb" or "code") && sources.Contains(e.SourceAlias, StringComparer.Ordinal);
        }
        catch (JsonException) { return false; }
    }

    // Bounded complete graph receipt inventory; independent current authority
    // capture is not invoked (no session, provider or grant during restore).
    private static Dictionary<long, List<ResourceGraphReceipt>> ReceiptInventory(IReadOnlyList<ResourceGraphReceipt> rows, HashSet<long> items)
    {
        var result = new Dictionary<long, List<ResourceGraphReceipt>>();
        foreach (var row in rows)
        {
            try
            {
                using var json = JsonDocument.Parse(row.ResultJson);
                var root = json.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                if (root.EnumerateObject().GroupBy(x => x.Name, StringComparer.Ordinal).Any(g => g.Count() != 1)) throw Refused("duplicate receipt field");
                if (!root.TryGetProperty("Binding", out var binding) || binding.ValueKind != JsonValueKind.Object) continue;
                if (binding.EnumerateObject().GroupBy(x => x.Name, StringComparer.Ordinal).Any(g => g.Count() != 1)) throw Refused("duplicate receipt binding");
                if (!binding.TryGetProperty("Action", out var action) || action.ValueKind != JsonValueKind.String) continue;
                string? kind = action.GetString();
                if (kind is not ("standalone_metadata_create" or "standalone_manual_metadata_v1") &&
                    kind?.StartsWith("standalone_provider", StringComparison.Ordinal) != true) continue;
                if (!root.TryGetProperty("Result", out var value) || value.ValueKind != JsonValueKind.Object ||
                    value.EnumerateObject().GroupBy(x => x.Name, StringComparer.Ordinal).Any(g => g.Count() != 1) ||
                    !value.TryGetProperty("ItemId", out var item) || item.ValueKind != JsonValueKind.Number ||
                    !item.TryGetInt64(out var id) || id <= 0) throw Refused("malformed text receipt identity");
                if (!items.Contains(id)) continue;
                if (!result.TryGetValue(id, out var list)) result.Add(id, list = []);
                if (list.Count >= ChainLimit) throw Refused("text receipt chain too large");
                list.Add(row);
            }
            catch (JsonException)
            {
                if (row.ResultJson.Contains("standalone_metadata_create", StringComparison.Ordinal) ||
                    row.ResultJson.Contains("standalone_manual_metadata_v1", StringComparison.Ordinal) ||
                    row.ResultJson.Contains("standalone_provider", StringComparison.Ordinal)) throw Refused("malformed text receipt");
            }
        }
        return result;
    }

    internal static async Task<StandalonePosterRestoreGuard> CaptureAsync(OpenListDbContext db, CancellationToken ct)
    {
        // Actual relational length/budgets before allocating a single BLOB.
        await StandalonePosterArchiveBudget.VerifyDatabaseBudgetAsync(db, ct);
        var ledger = await db.Set<StandalonePosterEvent>().AsNoTracking().Take(Limit + 1).ToListAsync(ct);
        var objects = db.Set<StandalonePosterObject>().AsNoTracking();
        var objectIds = await objects.Select(o => new { o.OperationId, o.RequestId, o.ItemId, o.LibraryId, o.TextRevision, o.AssetRevision, o.Kind })
            .Take(StandalonePosterArchiveBudget.MaxObjects + 1).ToListAsync(ct);
        if (ledger.Count > Limit || objectIds.Count > StandalonePosterArchiveBudget.MaxObjects) throw Refused("inventory exceeds limits");
        if (ledger.Count == 0 && objectIds.Count == 0) return new(new());
        if (ledger.Any(e => !StandalonePosterEvidenceRules.Valid(e))) throw Refused("invalid event shape");
        var groups = ledger.GroupBy(e => e.OperationId).ToArray();
        var usedIds = new HashSet<Guid>();
        var usedItems = new HashSet<long>();
        var textLedger = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().Take(Limit + 1).ToListAsync(ct);
        if (textLedger.Count > Limit || await db.Set<ResourceGraphReceipt>().AnyAsync(r => r.ResultJson.Length > 8192, ct))
            throw Refused("text evidence inventory exceeds limits");
        var receipts = await db.Set<ResourceGraphReceipt>().AsNoTracking().Take(Limit + 1).ToListAsync(ct);
        if (receipts.Count > Limit) throw Refused("receipt inventory exceeds limits");
        var otherIds = textLedger.SelectMany(e => new[] { e.OperationId, e.RequestId }).Concat(receipts.Select(r => r.RequestId)).ToHashSet();
        var items = ledger.Select(e => e.ItemId).Concat(objectIds.Select(o => o.ItemId)).ToHashSet();
        var receiptMap = ReceiptInventory(receipts, items);
        var byText = textLedger.ToLookup(e => e.ItemId);
        var byOperation = objectIds.ToLookup(o => o.OperationId);
        var verifiedObjects = 0;
        var result = new Dictionary<Guid, OperationEvidence>();
        foreach (var group in groups)
        {
            ct.ThrowIfCancellationRequested();
            var pair = group.OrderBy(e => e.Phase).ToArray();
            if (pair.Length is < 1 or > 2 || pair[0].Phase != 1 ||
                pair.Length == 2 && !StandalonePosterEvidenceRules.MatchingTerminal(pair[0], pair[1])) throw Refused("intent and terminal mismatch");
            var intent = pair[0];
            if (!usedIds.Add(intent.OperationId) || !usedIds.Add(intent.RequestId) || otherIds.Contains(intent.OperationId) ||
                otherIds.Contains(intent.RequestId) || !usedItems.Add(intent.ItemId)) throw Refused("poster operation or work identity collision");
            var item = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(x => x.Id == intent.ItemId, ct);
            var lib = await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(x => x.Id == intent.LibraryId, ct);
            var owner = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleOrDefaultAsync(x => x.ItemId == intent.ItemId, ct);
            var members = await db.Set<MediaLibraryItemLink>().AsNoTracking().Where(x => x.ItemId == intent.ItemId).Take(2).ToListAsync(ct);
            var profile = await db.Set<LibraryProfile>().AsNoTracking().SingleOrDefaultAsync(x => x.LibraryId == intent.LibraryId, ct);
            var policy = await db.Set<PrimaryMetadataPolicy>().AsNoTracking().SingleOrDefaultAsync(x => x.LibraryId == intent.LibraryId, ct);
            if (item == null || item.LibraryId != intent.LibraryId || lib == null || lib.CreatedBy != intent.ActorId ||
                !lib.Private || (lib.Type != MediaLibraryType.Mixed && lib.Type != item.Type) ||
                !MediaRootPath.HasValidIdentity(lib.RootIdentity, lib.RootVersion) ||
                !MediaRootPath.TryNormalize(lib.Path, out var rootPath) || rootPath != lib.Path ||
                owner == null || members.Count != 1 || profile is not { Offline: false, Revision: > 0 } ||
                policy == null || !CurrentPolicy(policy, intent) || !receiptMap.TryGetValue(intent.ItemId, out var ownReceipts))
                throw Refused("poster work or historical owner identity mismatch");
            // Existing StandaloneProviderRestoreGuard separately verifies this
            // full first chain's no-file/source/publication and ordinary asset
            // exclusions. Repeat the actual first-chain anchor, not a text
            // grant or a boolean supplied by a caller.
            var history = await db.Set<WorkMetadataRevision>().AsNoTracking().Where(x => x.ItemId == intent.ItemId)
                .OrderBy(x => x.Revision).Take(ChainLimit + 1).ToListAsync(ct);
            if (history.Count > ChainLimit) throw Refused("text history exceeds limits");
            var anchor = StandaloneProviderHistoryVerifier.GetPosterHistoryAnchor(item, intent.ActorId, history,
                ownReceipts, byText[intent.ItemId].OrderBy(x => x.Phase).ToList(), owner, members[0]);
            if (anchor == null || anchor.Source != intent.SourceAlias || anchor.ExternalId != intent.ExternalId ||
                anchor.TextOperationId != intent.TextOperationId || anchor.TextRequestId != intent.TextRequestId ||
                anchor.TextRevision != intent.TextRevision || anchor.TextHistoryRevision != intent.TextHistoryRevision ||
                anchor.OwnerRevision != intent.OwnershipRevision || anchor.MemberRevision != intent.MembershipRevision ||
                anchor.PolicyRevision != intent.PolicyRevision || anchor.SnapshotDigest != intent.SnapshotDigest ||
                anchor.ChainDigest != intent.ChainDigest) throw Refused("poster provenance does not match its exact text chain");
            var ids = byOperation[intent.OperationId].ToArray();
            string? objectProof = null;
            if (pair.Length == 2 && pair[1].Status == "applied")
            {
                if (ids.Length != 1 || ids[0].RequestId != intent.RequestId || ids[0].ItemId != intent.ItemId ||
                    ids[0].LibraryId != intent.LibraryId || ids[0].TextRevision != intent.TextRevision ||
                    ids[0].AssetRevision != 1 || ids[0].Kind != "poster") throw Refused("applied poster object identity mismatch");
                // Only the exactly identified, individually capped row. The
                // previous SQL checks bound inventory, actual total and per-lib
                // length under this same serializable restore transaction.
                var value = await objects.SingleAsync(o => o.OperationId == intent.OperationId, ct);
                if (!StandalonePosterEvidenceRules.MatchingObject(pair[1], value)) throw Refused("poster object bytes or terminal mismatch");
                var clean = StandalonePosterPngVerifier.Verify(value.Bytes, "image/png", TimeProvider.System, ct);
                if (clean == null || clean.Width != value.Width || clean.Height != value.Height || clean.Channels != value.Channels ||
                    clean.SourceSha256 != value.CanonicalSha256 || clean.CanonicalSha256 != value.CanonicalSha256 ||
                    !clean.CanonicalBytes.AsSpan().SequenceEqual(value.Bytes)) throw Refused("object is not its exact canonical PNG");
                objectProof = Digest(new { terminal = pair[1], value.ContentType, actualLength = value.Bytes.Length, actualSha = clean.CanonicalSha256 });
                verifiedObjects++;
            }
            else if (ids.Length != 0) throw Refused("non-applied poster has an object");
            // Exact entire operation digest: a current pending operation
            // cannot gain an applied terminal merely by importing an archive.
            // raw-source SHA and ephemeral digest fields are immutable history,
            // not reproduced host/session proofs or current read authority.
            result.Add(intent.OperationId, new(pair, objectProof, Digest(new { anchor,
                Library = new { lib.Id, lib.CreatedBy, lib.Private, lib.Type, lib.Path, lib.RootIdentity, lib.RootVersion },
                Policy = policy, Profile = profile })));
        }
        if (verifiedObjects != objectIds.Count) throw Refused("orphan poster object");
        return new(result);
    }

    internal async Task<StandalonePosterRestoreGuard> VerifyAsync(OpenListDbContext db, CancellationToken ct)
    {
        var restored = await CaptureAsync(db, ct);
        if (_operations.Any(x => !restored._operations.TryGetValue(x.Key, out var value) || value.Exact != x.Value.Exact))
            throw Refused("archive omits or changes existing poster recovery evidence");
        return restored;
    }

    // The sole exception to the exact operation map is an independently
    // proven terminal just appended by this very restore transaction after
    // every existing guard. Imported archives never get this exception.
    internal async Task VerifyAfterSupersedeAsync(OpenListDbContext db,
        IReadOnlyDictionary<Guid, StandalonePosterEvent> appended, CancellationToken ct)
    {
        var actual = await CaptureAsync(db, ct);
        if (actual._operations.Count != _operations.Count || appended.Keys.Any(id => !_operations.ContainsKey(id)))
            throw Refused("post-supersede inventory changed");
        foreach (var (id, prior) in _operations)
        {
            if (!actual._operations.TryGetValue(id, out var current)) throw Refused("poster evidence missing after supersede");
            var expected = prior;
            if (prior.Pair.Length == 1 && !appended.ContainsKey(id)) throw Refused("pending poster was not superseded");
            if (appended.TryGetValue(id, out var terminal))
            {
                if (prior.Pair.Length != 1 || prior.ObjectProof != null || terminal.Status != "superseded" ||
                    !StandalonePosterEvidenceRules.MatchingTerminal(prior.Pair[0], terminal))
                    throw Refused("invalid appended poster quarantine");
                expected = prior with { Pair = [prior.Pair[0], terminal] };
            }
            if (expected.Exact != current.Exact) throw Refused("poster evidence changed after supersede");
        }
    }
}