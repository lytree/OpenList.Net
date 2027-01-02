using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Backup;

// A2.2b1 only: full-restore integrity check under the original restore
// transaction. Never enables a provider, reader, source, or terminal writer.
// Keep existing graph/primary/ACL restore guards independent and unchanged.
internal sealed class StandaloneProviderRestoreGuard(Dictionary<long, string> evidence, Dictionary<long, string> knownMixedPending)
{
    private readonly Dictionary<long, string> _evidence = evidence;
    private readonly Dictionary<long, string> _knownMixedPending = knownMixedPending;
    internal bool HasKnownMixedPending => _knownMixedPending.Count != 0;

    // The caller may skip legacy supersede ONLY for an exact pre-restore
    // mixed pending row. A subsequent complete capture still proves all
    // prefix and authority evidence unchanged before committing the restore.
    internal bool PreserveKnownMixedPending(StandaloneProviderTextEvent row) =>
        row.Phase == 1 && row.Status == "pending" &&
        _knownMixedPending.TryGetValue(row.ItemId, out var digest) && digest == Digest(row);
    private const int MaxRows = 10_000;
    private const int ChainLimit = 130;
    private const string Create = "standalone_metadata_create";
    private const string Manual = "standalone_manual_metadata_v1";
    private const string Provider = "standalone_provider_text_v1";
    private static BackupException Refused(string detail) => new("Standalone provider history restore refused: " + detail, 409);

    private static async Task<List<T>> Bounded<T>(IQueryable<T> query, CancellationToken ct)
    {
        var rows = await query.Take(MaxRows + 1).ToListAsync(ct);
        if (rows.Count > MaxRows) throw Refused("evidence inventory exceeds limits");
        return rows;
    }

    private static string Digest<T>(T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        if (bytes.Length > 64 * 1024) throw Refused("current evidence exceeds limits");
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    internal static async Task<StandaloneProviderRestoreGuard> CaptureAsync(OpenListDbContext db, CancellationToken ct)
    {
        // Union all three durable provider markers and relevant receipt actions.
        // An applied ledger cannot be hidden by replacing the current item or
        // deleting/relabeling a single marker. The original graph/primary guards
        // separately preserve prior ledger, receipt and authority rows.
        var events = await Bounded(db.Set<StandaloneProviderTextEvent>().AsNoTracking(), ct);
        var typed = await Bounded(db.Set<WorkMetadataRevision>().AsNoTracking()
            .Where(r => r.Provider.StartsWith("standalone_provider") || r.ExternalId.StartsWith("standalone_provider"))
            .Select(r => r.ItemId), ct);
        var ownerRows = await Bounded(db.MediaItems.IgnoreQueryFilters().AsNoTracking()
            .Where(i => i.FieldOwnersJson != null && (i.WorkOrigin == MediaWorkOrigin.Standalone || i.FieldOwnersJson.Contains("standalone-provider")))
            .Select(i => new { i.Id, i.FieldOwnersJson }), ct);
        var owners = ownerRows.Where(i => i.FieldOwnersJson!.Contains("standalone-provider", StringComparison.Ordinal) ||
            MediaFieldOwners.Parse(i.FieldOwnersJson).Values.Any(v => v.StartsWith("standalone-provider", StringComparison.Ordinal))).Select(i => i.Id);
        var receiptRows = await Bounded(db.Set<ResourceGraphReceipt>().AsNoTracking(), ct);
        var ids = events.Select(e => e.ItemId).Concat(typed).Concat(owners).ToHashSet();
        var receipts = new Dictionary<long, List<ResourceGraphReceipt>>();
        foreach (var row in receiptRows)
        {
            if (row.ResultJson.Length > 8192) throw Refused("receipt text exceeds limits");
            try
            {
                using var json = JsonDocument.Parse(row.ResultJson);
                var root = json.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("Binding", out var binding) ||
                    binding.ValueKind != JsonValueKind.Object || !binding.TryGetProperty("Action", out var kind) ||
                    kind.ValueKind != JsonValueKind.String) continue;
                var action = kind.GetString();
                if (action != Create && action != Manual && action?.StartsWith("standalone_provider", StringComparison.Ordinal) != true) continue;
                if (!root.TryGetProperty("Result", out var result) || result.ValueKind != JsonValueKind.Object ||
                    !result.TryGetProperty("ItemId", out var item) || item.ValueKind != JsonValueKind.Number ||
                    !item.TryGetInt64(out var id) || id <= 0) throw Refused("malformed standalone receipt identity");
                if (action != Create && action != Manual) ids.Add(id);
                if (!receipts.TryGetValue(id, out var list)) receipts.Add(id, list = []);
                if (list.Count >= ChainLimit) throw Refused("work receipt chain exceeds limits");
                list.Add(row);
            }
            catch (JsonException)
            {
                if (row.ResultJson.Contains(Create, StringComparison.Ordinal) || row.ResultJson.Contains(Manual, StringComparison.Ordinal) ||
                    row.ResultJson.Contains("standalone_provider", StringComparison.Ordinal)) throw Refused("malformed standalone receipt");
                // Other legacy graph receipts remain the original guard's responsibility.
            }
        }
        if (ids.Count > MaxRows || ids.Any(i => i <= 0)) throw Refused("invalid affected work inventory");
        if (ids.Count == 0) return new(new(), new());

        var byWork = events.ToLookup(e => e.ItemId);
        var values = new Dictionary<long, string>();
        var pendingValues = new Dictionary<long, string>();
        foreach (var id in ids)
        {
            var work = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(i => i.Id == id, ct);
            var ledger = byWork[id].ToArray();
            if (work == null || ledger.Length == 0 || ledger.Any(e => !StandaloneProviderTextEventRules.Valid(e)))
                throw Refused("standalone provider work or ledger is missing/invalid");
            var actor = ledger[0].ActorId;
            var library = await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(l => l.Id == work.LibraryId, ct);
            var ownership = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleOrDefaultAsync(o => o.ItemId == id, ct);
            var membership = await db.Set<MediaLibraryItemLink>().AsNoTracking().Where(m => m.ItemId == id).Take(2).ToListAsync(ct);
            var profile = await db.Set<LibraryProfile>().AsNoTracking().SingleOrDefaultAsync(p => p.LibraryId == work.LibraryId, ct);
            if (library == null || library.CreatedBy != actor || !library.Private ||
                (library.Type != MediaLibraryType.Mixed && library.Type != work.Type) ||
                ownership == null || ownership.Archived || ownership.PrimaryLibraryId != work.LibraryId || ownership.Revision <= 0 ||
                membership.Count != 1 || membership[0].LibraryId != work.LibraryId || membership[0].Status != "included" || membership[0].Revision <= 0 ||
                await db.MediaContentPublications.AnyAsync(x => x.LibraryId == work.LibraryId, ct) ||
                await db.MediaContentPublicationStates.AnyAsync(x => x.LibraryId == work.LibraryId, ct) ||
                await db.MediaContentPublicationHistories.AnyAsync(x => x.LibraryId == work.LibraryId, ct) ||
                await db.MediaContentDrafts.AnyAsync(x => x.LibraryId == work.LibraryId, ct) ||
                await db.MediaFiles.IgnoreQueryFilters().AnyAsync(x => x.ItemId == id, ct) ||
                await db.Set<MediaPlaybackUnit>().AnyAsync(x => x.ItemId == id, ct) ||
                await db.Set<MediaFileResourceLink>().AnyAsync(x => x.ItemId == id, ct) ||
                await db.Set<MediaLibrarySourceLink>().AnyAsync(x => x.ItemId == id, ct) ||
                await db.Set<WorkMetadataAsset>().AnyAsync(x => x.ItemId == id, ct) ||
                await db.Set<WorkMetadataOperation>().AnyAsync(x => x.ItemId == id, ct) ||
                await db.Set<WorkMetadataSyncTarget>().AnyAsync(x => x.ItemId == id, ct) ||
                await db.Set<WorkMetadataSyncReceipt>().AnyAsync(x => x.ItemId == id, ct))
                throw Refused("standalone provider work shape or ownership is invalid");

            var history = await db.Set<WorkMetadataRevision>().AsNoTracking().Where(r => r.ItemId == id)
                .Take(ChainLimit + 1).ToListAsync(ct);
            if (!receipts.TryGetValue(id, out var ownReceipts) || history.Count > ChainLimit || ownReceipts.Count > ChainLimit)
                throw Refused("work history or receipt chain is missing/oversize");
            // An operation's request ID cannot hide a receipt by changing its
            // action or Result.ItemId. For a non-applied event no receipt may exist.
            var operationRequests = ledger.Select(e => e.RequestId).Distinct().ToArray();
            var operationReceiptIds = await db.Set<ResourceGraphReceipt>().AsNoTracking()
                .Where(r => operationRequests.Contains(r.RequestId)).Select(r => r.RequestId).ToListAsync(ct);
            var applied = ledger.Any(e => e.Status == "applied");
            const string mixedManual = "standalone_provider_manual_v1";
            var mixed = history.Any(r => r.Provider == mixedManual || r.ExternalId.StartsWith(mixedManual + ":", StringComparison.Ordinal));
            // Preserve the old first/quarantined and P4b predicate and
            // digest exactly. Only the actual C2a/b writer shapes enter the
            // extension; a generic theoretical multi-round verifier is not
            // authority to import a third provider or a mixed terminal.
            var extended = mixed && ledger.Length is 3 or 4;
            string? completedMixed = null;
            string? pendingDigest = null;
            PrimaryMetadataPolicy? extendedPolicy = null;
            bool valid;
            if (extended)
            {
                var sorted = history.OrderBy(r => r.Revision).ToArray();
                var isPending = ledger.Length == 3;
                var expectedProviders = isPending ? 1 : 2;
                var last = sorted.LastOrDefault();
                if (last == null || sorted.Count(r => r.Provider == Provider) != expectedProviders ||
                    last.Provider != (isPending ? mixedManual : Provider) ||
                    (!isPending && (sorted.Length < 2 || sorted[^2].Provider != mixedManual)) ||
                    operationReceiptIds.Count != expectedProviders ||
                    operationReceiptIds.Any(request => !ownReceipts.Any(r => r.RequestId == request)) ||
                    await db.Set<MediaGraphConsumerGrant>().AnyAsync(x => x.ItemId == id, ct) ||
                    await db.Set<StandalonePosterEvent>().AnyAsync(x => x.ItemId == id, ct) ||
                    await db.Set<StandalonePosterObject>().AnyAsync(x => x.ItemId == id, ct))
                    throw Refused("continuation evidence has unsupported shape or grant");
                var groups = ledger.GroupBy(e => e.OperationId).Select(g => g.OrderBy(e => e.Phase).ToArray()).ToArray();
                var singles = groups.Where(g => g.Length == 1).ToArray();
                if (groups.Length != 2 || singles.Length != (isPending ? 1 : 0) ||
                    groups.Where(g => g.Length != 1).Any(g => g.Length != 2 ||
                        !StandaloneProviderTextEventRules.MatchingTerminal(g[0], g[1]) || g[1].Status != "applied"))
                    throw Refused("continuation pairs are not exact");
                StandaloneProviderTextEvent? pending = isPending ? singles[0][0] : null;
                if (pending != null &&
                    (pending.Phase != 1 || pending.Status != "pending" ||
                     pending.ActorId != actor || pending.LibraryId != work.LibraryId ||
                     pending.ExpectedItemRevision != work.Revision || pending.ExpectedHistoryRevision != last.Revision ||
                     pending.RecordedAt < work.UpdatedAt ||
                     operationReceiptIds.Contains(pending.RequestId)))
                    throw Refused("continuation pending identity is not exact");
                var completed = ledger.Where(e => !ReferenceEquals(e, pending)).ToArray();
                if (!operationReceiptIds.ToHashSet().SetEquals(completed.Where(e => e.Phase == 2).Select(e => e.RequestId)))
                    throw Refused("continuation graph receipts do not match terminal rows");
                completedMixed = StandaloneProviderHistoryVerifier.CompletedMixedHistoryDigest(work, actor, history, ownReceipts, completed);
                extendedPolicy = await db.Set<PrimaryMetadataPolicy>().AsNoTracking().SingleOrDefaultAsync(p => p.LibraryId == work.LibraryId, ct);
                var lastRequest = completed.Where(e => e.Phase == 2).OrderBy(e => e.ResultHistoryRevision).LastOrDefault()?.RequestId;
                if (isPending && Guid.TryParseExact(last.ExternalId.StartsWith(mixedManual + ":", StringComparison.Ordinal)
                        ? last.ExternalId[(mixedManual.Length + 1)..] : "", "N", out var manualRequest)) lastRequest = manualRequest;
                if (completedMixed == null || profile is not { Offline: false, Revision: > 0 } ||
                    extendedPolicy == null || extendedPolicy.Revision <= 0 || last.PolicyRevision != extendedPolicy.Revision ||
                    last.AuthorityRevision != ownership.Revision || lastRequest == null ||
                    !LastAuthorityMatches(ownReceipts, lastRequest.Value, membership[0].Revision, ownership.Revision, extendedPolicy.Revision) ||
                    !await ContinuationNamespacesAsync(db, id, ledger, events, ownReceipts, receiptRows, ct))
                    throw Refused("continuation prefix, last authority or global identity differs");
                if (pending != null)
                {
                    // Historical scope is opaque. Only exact pre-existing
                    // evidence can be preserved; no historical authority is
                    // reconstructed and no pending operation is resumed.
                    pendingDigest = Digest(pending);
                    pendingValues.Add(id, pendingDigest);
                }
                valid = true;
            }
            else
            {
                if (applied ? operationReceiptIds.Count != 1 || !ownReceipts.Any(r => r.RequestId == operationReceiptIds[0])
                    : operationReceiptIds.Count != 0)
                    throw Refused("operation receipt does not match its ledger");

                // P4b's first and sole original application followed by typed
                // mixed human edits keeps its exact prior predicate and hash.
                if (mixed)
                {
                    if (!applied || ledger.Length != 2 || history.Count(r => r.Provider == Provider) != 1 ||
                        await db.Set<StandalonePosterEvent>().AnyAsync(x => x.ItemId == id, ct) ||
                        await db.Set<StandalonePosterObject>().AnyAsync(x => x.ItemId == id, ct))
                        throw Refused("mixed manual history has unsupported operation or poster evidence");
                    completedMixed = StandaloneProviderHistoryVerifier.CompletedMixedHistoryDigest(work, actor, history, ownReceipts, ledger);
                    valid = completedMixed != null;
                }
                else valid = applied
                    ? StandaloneProviderHistoryVerifier.VerifyFirstApplication(work, actor, history, ownReceipts, ledger)
                    : StandaloneProviderHistoryVerifier.VerifyQuarantined(work, actor, history, ownReceipts, ledger);
            }
            if (!valid) throw Refused("current standalone provider history is inconsistent");
            var currentDigest = Digest(new
            {
                work.Id, work.LibraryId, work.Revision, work.Title, work.Type, work.OriginalTitle, work.Year, work.Overview,
                work.FieldOwnersJson, work.CreatedAt, work.UpdatedAt, work.WorkOrigin, work.DirectoryPath, work.Status, work.Folded,
                work.SourceRootDraftId, work.SourceRootIdentity, work.SourceRootVersion, work.SourceRootGeneration,
                work.MetadataProvider, work.TmdbId, work.Code, work.PosterPath, work.BackdropPath,
                Library = new { library.Id, library.CreatedBy, library.Private, library.Type, library.Path, library.RootIdentity, library.RootVersion },
                Ownership = ownership, Membership = membership[0], Profile = profile
            });
            values.Add(id, extended ? Digest(new { currentDigest, completedMixed, pendingDigest, extendedPolicy }) :
                mixed ? Digest(new { currentDigest, completedMixed }) : currentDigest);
        }
        return new(values, pendingValues);
    }

    private static bool LastAuthorityMatches(IReadOnlyList<ResourceGraphReceipt> receipts, Guid request,
        long membershipRevision, long ownerRevision, long policyRevision)
    {
        var row = receipts.SingleOrDefault(r => r.RequestId == request);
        if (row == null) return false;
        using var document = JsonDocument.Parse(row.ResultJson);
        return document.RootElement.TryGetProperty("Result", out var result) &&
            result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("MembershipRevision", out var member) && member.TryGetInt64(out var m) && m == membershipRevision &&
            result.TryGetProperty("OwnershipRevision", out var owner) && owner.TryGetInt64(out var o) && o == ownerRevision &&
            result.TryGetProperty("PolicyRevision", out var policy) && policy.TryGetInt64(out var p) && p == policyRevision;
    }

    private static async Task<bool> ContinuationNamespacesAsync(OpenListDbContext db, long item,
        IReadOnlyList<StandaloneProviderTextEvent> ledger, IReadOnlyList<StandaloneProviderTextEvent> allEvents,
        IReadOnlyList<ResourceGraphReceipt> own, IReadOnlyList<ResourceGraphReceipt> allReceipts, CancellationToken ct)
    {
        var operations = ledger.Select(e => e.OperationId).ToHashSet();
        var requests = ledger.Select(e => e.RequestId).ToHashSet();
        if (operations.Overlaps(requests)) return false;
        var ownRequests = own.Select(r => r.RequestId).ToHashSet();
        var previews = new HashSet<Guid>();
        try
        {
            foreach (var r in own)
            {
                using var doc = JsonDocument.Parse(r.ResultJson);
                if (!doc.RootElement.TryGetProperty("Binding", out var binding) ||
                    !binding.TryGetProperty("PreviewId", out var preview) || !preview.TryGetGuid(out var key) ||
                    key == Guid.Empty || !previews.Add(key)) return false;
            }
            var keys = operations.Concat(requests).Concat(ownRequests).Concat(previews).ToHashSet();
            if (allEvents.Any(e => e.ItemId != item && (keys.Contains(e.OperationId) || keys.Contains(e.RequestId)))) return false;
            foreach (var row in allReceipts.Where(r => !ownRequests.Contains(r.RequestId)))
            {
                if (keys.Contains(row.RequestId)) return false;
                using var doc = JsonDocument.Parse(row.ResultJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                if (doc.RootElement.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Any(g => g.Count() != 1)) return false;
                if (!doc.RootElement.TryGetProperty("Binding", out var binding)) continue;
                if (binding.ValueKind != JsonValueKind.Object ||
                    binding.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Any(g => g.Count() != 1)) return false;
                if (binding.TryGetProperty("PreviewId", out var preview) &&
                    (preview.ValueKind != JsonValueKind.String || !preview.TryGetGuid(out var key) || keys.Contains(key))) return false;
            }
            // A pending ID cannot collide with an earlier manual preview or
            // any graph identity even though it deliberately has no receipt.
            var pending = ledger.GroupBy(e => e.OperationId).SingleOrDefault(g => g.Count() == 1)?.Single();
            if (pending != null && (previews.Contains(pending.OperationId) || previews.Contains(pending.RequestId) ||
                ownRequests.Contains(pending.OperationId) || ownRequests.Contains(pending.RequestId))) return false;
            var identity = keys.ToArray();
            return !await db.Set<StandalonePosterEvent>().AnyAsync(e => identity.Contains(e.OperationId) || identity.Contains(e.RequestId), ct);
        }
        catch (JsonException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    internal async Task VerifyAsync(OpenListDbContext db, CancellationToken ct)
    {
        var restored = await CaptureAsync(db, ct);
        // A previously known work cannot be omitted/rolled back, even if the
        // archive retains all immutable receipts. Newly imported complete
        // chains are validated above, never granted new authority.
        if (_knownMixedPending.Count != restored._knownMixedPending.Count ||
            _knownMixedPending.Any(x => !restored._knownMixedPending.TryGetValue(x.Key, out var digest) || digest != x.Value))
            throw Refused("archive imports, omits or changes a quarantined mixed pending operation");
        if (_evidence.Any(x => !restored._evidence.TryGetValue(x.Key, out var current) || current != x.Value))
            throw Refused("archive omits or changes a current standalone provider work");
    }
}
