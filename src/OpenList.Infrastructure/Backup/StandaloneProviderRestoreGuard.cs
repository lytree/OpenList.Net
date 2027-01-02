using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Backup;

// A2.2b1 only: full-restore integrity check under the original restore
// transaction. Never enables a provider, reader, source, or terminal writer.
// Keep existing graph/primary/ACL restore guards independent and unchanged.
internal sealed class StandaloneProviderRestoreGuard(Dictionary<long, string> evidence)
{
    private readonly Dictionary<long, string> _evidence = evidence;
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
        if (ids.Count == 0) return new(new());

        var byWork = events.ToLookup(e => e.ItemId);
        var values = new Dictionary<long, string>();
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
            if (applied ? operationReceiptIds.Count != 1 || !ownReceipts.Any(r => r.RequestId == operationReceiptIds[0])
                : operationReceiptIds.Count != 0)
                throw Refused("operation receipt does not match its ledger");

            // P4b only: the first and sole original provider application,
            // followed by typed mixed human edits. Keep the old first/
            // quarantined proof unchanged. Multi-provider and nonterminal
            // mixed histories are not yet accepted by a business writer.
            const string mixedManual = "standalone_provider_manual_v1";
            var mixed = history.Any(r => r.Provider == mixedManual || r.ExternalId.StartsWith(mixedManual + ":", StringComparison.Ordinal));
            string? completedMixed = null;
            bool valid;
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
            values.Add(id, mixed ? Digest(new { currentDigest, completedMixed }) : currentDigest);
        }
        return new(values);
    }

    internal async Task VerifyAsync(OpenListDbContext db, CancellationToken ct)
    {
        var restored = await CaptureAsync(db, ct);
        // A previously known work cannot be omitted/rolled back, even if the
        // archive retains all immutable receipts. Newly imported complete
        // chains are validated above, never granted new authority.
        if (_evidence.Any(x => !restored._evidence.TryGetValue(x.Key, out var current) || current != x.Value))
            throw Refused("archive omits or changes a current standalone provider work");
    }
}
