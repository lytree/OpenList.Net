using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Providers;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// P4d1b: independent, unregistered and default-off text-only capture.
// No writer, grant route, provider call, source or poster access.
internal sealed record StandaloneProviderTextReaderRuntime(bool IsolatedEnabled = false, long HistoricalAdminId = 0);
internal sealed record StandaloneProviderTextReaderWork(long ItemId, long LibraryId, long Revision,
    string Title, MediaLibraryType Type, string? OriginalTitle, int? Year, string? Overview,
    int FileCount = 0, bool SourceGrant = false);
internal sealed record StandaloneProviderTextReaderProof(StandaloneProviderTextReaderScope CurrentScope,
    StandaloneProviderReaderHistoryProof History, long HistoricalActorId,
    long GrantSequence, Guid GrantRequestId, string GrantEventDigest, string RecordedScopeDigest,
    Guid DurableEpoch, long DurableEpochRevision, Guid LiveRestoreGeneration, ContentPlaybackAuthProof ReaderAuth);
internal sealed record StandaloneProviderTextReaderRead(StandaloneProviderTextReaderWork Work,
    [property: JsonIgnore] StandaloneProviderTextReaderProof Proof);

internal sealed partial class StandaloneProviderTextReaderCapture(StandaloneProviderTextReaderRuntime runtime,
    HttpContext http, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate)
{
    // Exact original dependencies for the separate held-proof partial; not a
    // caller-supplied context or authorization seam.
    private OpenListDbContext HeldOrigin => db;
    private HttpContext HeldRequest => http;
    private IOperationMaintenanceGate HeldMaintenance => gate;
    private long HeldHistoricalAdminId => runtime.HistoricalAdminId;
    private const int ReceiptLimit = 10_000;
    private const int ChainLimit = 130;
    private const string Create = "standalone_metadata_create";
    private const string Manual = "standalone_manual_metadata_v1";
    private const string ProviderPrefix = "standalone_provider";
    private sealed record Context(StandaloneProviderTextReaderScope Scope, StandaloneProviderReaderHistoryProof History,
        long HistoricalActorId, StandaloneProviderTextReaderWork Work, ContentPlaybackAuthProof Auth, Guid LiveEpoch,
        string NamespaceDigest);
    private sealed record TargetData(StandaloneProviderTextReaderScope Scope, StandaloneProviderReaderHistoryProof History,
        long HistoricalActorId, StandaloneProviderTextReaderWork Work, string NamespaceDigest);
    private sealed record ReceiptHint(Guid RequestId, string ResultJson);

    private static string Hash<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    private static bool Digest(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    private bool Enabled() => runtime.IsolatedEnabled && runtime.HistoricalAdminId > 0 &&
        ContentPlaybackGrantEndpoints.Local(http) &&
        ReferenceEquals(db, http.RequestServices.GetService<OpenListDbContext>()) &&
        ReferenceEquals(mount, http.RequestServices.GetService<MountService>()) &&
        http.RequestServices.GetService<StandaloneWorkRuntime>() is { IsolatedEnabled: true } work &&
        work.AdminUserId == runtime.HistoricalAdminId &&
        http.RequestServices.GetService<MediaGraphConsumerRuntime>() is { IsolatedEnabled: true } graph &&
        graph.GrantAdminUserId == runtime.HistoricalAdminId &&
        http.RequestServices.GetService<ResourceGraphRuntime>() is { IsolatedEnabled: true };

    private bool Epoch(out Guid value)
    {
        value = Guid.Empty;
        if (gate is not BackupMaintenanceGate actual ||
            !ReferenceEquals(actual, http.RequestServices.GetService<BackupMaintenanceGate>()) || actual.IsRestoring) return false;
        value = actual.RestoreGeneration; return value != Guid.Empty;
    }

    private static bool Policy(PrimaryMetadataPolicy policy, string source)
    {
        if (policy.Revision <= 0 || policy.Mode is not ("manual" or "confirm_first" or "automatic") ||
            string.IsNullOrWhiteSpace(policy.Language) || policy.Language.Length > 32 ||
            !policy.Language.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') || policy.SourcesJson.Length > 4096) return false;
        try
        {
            var values = JsonSerializer.Deserialize<string[]>(policy.SourcesJson);
            return values is { Length: > 0 and <= 16 } && values.Distinct(StringComparer.Ordinal).Count() == values.Length &&
                values.All(v => OfficialScraperSdkAdapter.SupportedSources.Contains(v, StringComparer.Ordinal)) &&
                values.Contains(source, StringComparer.Ordinal);
        }
        catch (JsonException) { return false; }
    }

    private static bool Duplicate(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object && value.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Any(g => g.Count() > 1);

    // Only select bounded receipt candidates related to the standalone action
    // namespace (or escaped JSON that must be parsed for hidden identifiers).
    // Unrelated user records are never loaded or used; unrelated receipt
    // bodies are not returned or retained in the scoped proof.
    private async Task<List<ResourceGraphReceipt>?> ReadOwnReceipts(long item, CancellationToken ct)
    {
        var possible = db.Set<ResourceGraphReceipt>().AsNoTracking().Where(r =>
            r.ResultJson.Contains(Create) || r.ResultJson.Contains(Manual) ||
            r.ResultJson.Contains(ProviderPrefix) || r.ResultJson.Contains("\\u"));
        if (await possible.AnyAsync(r => r.ResultJson.Length > 8192, ct)) return null;
        var inventory = await possible.Take(ReceiptLimit + 1).ToListAsync(ct);
        if (inventory.Count > ReceiptLimit) return null;
        var own = new List<ResourceGraphReceipt>();
        foreach (var row in inventory)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var doc = JsonDocument.Parse(row.ResultJson);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                if (Duplicate(root)) return null;
                if (!root.TryGetProperty("Binding", out var binding) || binding.ValueKind != JsonValueKind.Object) continue;
                if (Duplicate(binding)) return null;
                if (!binding.TryGetProperty("Action", out var kind) || kind.ValueKind != JsonValueKind.String) continue;
                var action = kind.GetString();
                if (action != Create && action != Manual && action?.StartsWith(ProviderPrefix, StringComparison.Ordinal) != true) continue;
                if (!root.TryGetProperty("Result", out var result) || result.ValueKind != JsonValueKind.Object || Duplicate(result) ||
                    !result.TryGetProperty("ItemId", out var id) || id.ValueKind != JsonValueKind.Number ||
                    !id.TryGetInt64(out var value) || value <= 0) return null;
                if (value != item) continue;
                own.Add(row); if (own.Count > ChainLimit) return null;
            }
            catch (JsonException) { return null; }
        }
        return own;
    }

    private static bool Preview(ReceiptHint row, out Guid? key)
    {
        key = null;
        try
        {
            using var doc = JsonDocument.Parse(row.ResultJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return true;
            if (Duplicate(root)) return false;
            if (!root.TryGetProperty("Binding", out var binding)) return true;
            if (binding.ValueKind != JsonValueKind.Object || Duplicate(binding)) return false;
            if (!binding.TryGetProperty("PreviewId", out var value)) return true;
            if (value.ValueKind != JsonValueKind.String || !value.TryGetGuid(out var id)) return false;
            key = id == Guid.Empty ? null : id;
            return true;
        }
        catch (JsonException) { return false; }
    }

    private async Task<bool> AnyForeignPreview(Guid[] ids, Guid[] ownRequests, CancellationToken ct)
    {
        var query = db.Set<ResourceGraphReceipt>().AsNoTracking().Where(r => !ownRequests.Contains(r.RequestId));
        // Exact raw identifier candidates, including noncanonical uppercase.
        // Separately parse escaped identifiers; compare GUIDs, never substrings.
        var escaped = query.Where(r => r.ResultJson.Contains("\\u"));
        if (await escaped.AnyAsync(r => r.ResultJson.Length > 8192, ct)) return true;
        var hints = await escaped.Take(ReceiptLimit + 1).Select(r => new ReceiptHint(r.RequestId, r.ResultJson)).ToListAsync(ct);
        if (hints.Count > ReceiptLimit || hints.Any(h => !Preview(h, out var key) || key.HasValue && ids.Contains(key.Value))) return true;
        foreach (var id in ids)
        {
            var needle = id.ToString("D").ToLowerInvariant();
            var candidates = query.Where(r => r.ResultJson.ToLower().Contains(needle));
            if (await candidates.AnyAsync(r => r.ResultJson.Length > 8192, ct)) return true;
            var rows = await candidates.Take(ReceiptLimit + 1).Select(r => new ReceiptHint(r.RequestId, r.ResultJson)).ToListAsync(ct);
            if (rows.Count > ReceiptLimit || rows.Any(h => !Preview(h, out var key) || key == id)) return true;
        }
        return false;
    }

    // Only the B2 ledger's own request/epoch identities are reserved.
    // B2 ScopeJson deliberately references C/first-provider evidence and is
    // not an additional namespace. Never scan those legitimate references.
    private static async Task<bool> PosterReaderOwnIdsAvailable(OpenListDbContext candidate, Guid[] ids, CancellationToken ct)
    {
        if (ids.Length == 0 || ids.Contains(Guid.Empty)) return false;
        return !await candidate.Set<StandalonePosterReaderGrantEvent>().AnyAsync(e =>
                ids.Contains(e.RequestId) || ids.Contains(e.Epoch), ct) &&
            !await candidate.Set<StandalonePosterReaderEpoch>().AnyAsync(e => ids.Contains(e.Epoch), ct);
    }

    private async Task<string?> Namespace(long item, IReadOnlyList<ResourceGraphReceipt> receipts,
        IReadOnlyList<StandaloneProviderTextEvent> events, CancellationToken ct)
    {
        var requests = receipts.Select(r => r.RequestId).ToArray();
        var operationIds = events.Select(e => e.OperationId).ToHashSet();
        var eventRequests = events.Select(e => e.RequestId).ToHashSet();
        if (operationIds.Overlaps(eventRequests) || operationIds.Overlaps(requests) || !eventRequests.IsSubsetOf(requests)) return null;
        var previews = new HashSet<Guid>();
        foreach (var row in receipts)
        {
            if (!Preview(new(row.RequestId, row.ResultJson), out var key) || key == null ||
                !previews.Add(key.Value) || requests.Contains(key.Value) ||
                operationIds.Contains(key.Value) && !events.Any(e => e.OperationId == key.Value && e.RequestId == row.RequestId))
                return null;
        }
        if (!operationIds.IsSubsetOf(previews)) return null;
        var keys = requests.Concat(operationIds).Concat(previews).Distinct().Order().ToArray();
        if (await db.Set<StandaloneProviderTextEvent>().AnyAsync(e => e.ItemId != item &&
                (keys.Contains(e.OperationId) || keys.Contains(e.RequestId)), ct) ||
            await db.Set<StandalonePosterEvent>().AnyAsync(e => keys.Contains(e.OperationId) || keys.Contains(e.RequestId), ct) ||
            await db.Set<StandaloneProviderTextReaderGrantEvent>().AnyAsync(e => keys.Contains(e.RequestId), ct) ||
            !await PosterReaderOwnIdsAvailable(db, keys, ct) ||
            await db.Set<ResourceGraphReceipt>().AnyAsync(r => !requests.Contains(r.RequestId) && keys.Contains(r.RequestId), ct) ||
            await AnyForeignPreview(keys, requests, ct)) return null;
        return Hash(keys);
    }

    private async Task<Context?> CaptureHeld(long libraryId, long itemId, CancellationToken ct)
    {
        if (!Enabled() || !Epoch(out var live)) return null;
        var auth = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
        if (auth is not { } reader || reader.Actor.Id <= 0 || reader.Actor.Disabled) return null;
        var data = await CaptureTargetDataHeld(libraryId, itemId, reader.Actor, ct);
        if (data == null || data.Scope.ReaderAccountDigest != reader.Proof.ActorDigest ||
            (await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db))?.Proof != reader.Proof ||
            !Epoch(out var final) || final != live) return null;
        return new(data.Scope, data.History, data.HistoricalActorId, data.Work, reader.Proof, live, data.NamespaceDigest);
    }

    // Neutral private data capture, never a permission. The reader above
    // still requires its own actual JWT before and after. The new nested
    // writer can review a separately loaded target using real admin auth,
    // but cannot construct or borrow a target JWT or return its text.
    private async Task<TargetData?> CaptureTargetDataHeld(long libraryId, long itemId, User target, CancellationToken ct)
    {
        if (target.Id <= 0 || target.Disabled) return null;
        var library = await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(l => l.Id == libraryId &&
            l.Private && l.CreatedBy == runtime.HistoricalAdminId &&
            !db.MediaContentPublications.Any(x => x.LibraryId == l.Id) &&
            !db.MediaContentPublicationStates.Any(x => x.LibraryId == l.Id) &&
            !db.MediaContentPublicationHistories.Any(x => x.LibraryId == l.Id) &&
            !db.MediaContentDrafts.Any(x => x.LibraryId == l.Id), ct);
        if (library == null || !MediaRootPath.HasValidIdentity(library.RootIdentity, library.RootVersion) ||
            !MediaScanRootPlan.IsCanonicalPath(library.Path) ||
            !(await MediaRootReadScope.CaptureAsync(db, mount, ct)).AllowsOwnedMetadata(libraryId, library.Path)) return null;
        var catalog = await MediaRootMountCatalog.LoadAsync(db, ct);
        if (catalog.DisabledBoundary(library.Path) != null) return null;
        var root = mount.CaptureScope(library.Path, catalog.Enabled);
        if (root.State != MountScopeStates.Ok || !Digest(root.ConfigurationDigest) || !Digest(root.RuntimeDigest)) return null;
        var profile = await db.Set<LibraryProfile>().AsNoTracking().SingleOrDefaultAsync(p => p.LibraryId == libraryId, ct);
        var policy = await db.Set<PrimaryMetadataPolicy>().AsNoTracking().SingleOrDefaultAsync(p => p.LibraryId == libraryId, ct);
        if (profile is not { Offline: false, Revision: > 0 } || policy == null) return null;

        // The only inherited permission is this actual exact library-level
        // ACL. Old item grants and administrator identity grant nothing here.
        var libraryGrant = await db.Set<MediaGraphConsumerGrant>().AsNoTracking().SingleOrDefaultAsync(g =>
            g.UserId == target.Id && g.LibraryId == libraryId && g.ItemId == 0 && g.UnitId == Guid.Empty && g.FileId == 0, ct);
        if (libraryGrant is not { Allowed: true, Revision: > 0 } || libraryGrant.ChangedBy != runtime.HistoricalAdminId) return null;
        var item = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(i => i.Id == itemId &&
            i.LibraryId == libraryId && i.WorkOrigin == MediaWorkOrigin.Standalone && i.DirectoryPath == null &&
            i.Status == MediaItemStatus.Ignored && !i.Folded && i.SourceRootDraftId == null && i.SourceRootIdentity == null &&
            i.SourceRootVersion == null && i.SourceRootGeneration == null && i.PosterPath == null && i.BackdropPath == null, ct);
        if (item == null || item.Type is not (MediaLibraryType.Movie or MediaLibraryType.TvShow or MediaLibraryType.Code) ||
            (library.Type != MediaLibraryType.Mixed && library.Type != item.Type) ||
            await db.MediaFiles.IgnoreQueryFilters().AnyAsync(x => x.ItemId == itemId, ct) ||
            await db.Set<MediaPlaybackUnit>().AnyAsync(x => x.ItemId == itemId, ct) ||
            await db.Set<MediaFileResourceLink>().AnyAsync(x => x.ItemId == itemId, ct) ||
            await db.Set<MediaLibrarySourceLink>().AnyAsync(x => x.ItemId == itemId, ct) ||
            await db.Set<WorkMetadataAsset>().AnyAsync(x => x.ItemId == itemId, ct) ||
            await db.Set<WorkMetadataOperation>().AnyAsync(x => x.ItemId == itemId, ct) ||
            await db.Set<WorkMetadataSyncTarget>().AnyAsync(x => x.ItemId == itemId, ct) ||
            await db.Set<WorkMetadataSyncReceipt>().AnyAsync(x => x.ItemId == itemId, ct)) return null;
        var owner = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleOrDefaultAsync(o => o.ItemId == itemId, ct);
        var members = await db.Set<MediaLibraryItemLink>().AsNoTracking().Where(m => m.ItemId == itemId).Take(2).ToListAsync(ct);
        if (owner == null || members.Count != 1) return null;
        var member = members[0];
        var history = await db.Set<WorkMetadataRevision>().AsNoTracking().Where(r => r.ItemId == itemId).Take(ChainLimit + 1).ToListAsync(ct);
        var events = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().Where(e => e.ItemId == itemId).Take(5).ToListAsync(ct);
        var receipts = await ReadOwnReceipts(itemId, ct);
        if (receipts == null) return null;
        var verified = StandaloneProviderReaderHistoryValidation.Verify(item, library.CreatedBy, history, receipts, events,
            owner, member, policy.Revision);
        if (verified == null || !Policy(policy, verified.LastProviderSourceAlias) ||
            (verified.Shape != "first" && (await db.Set<StandalonePosterEvent>().AnyAsync(x => x.ItemId == itemId, ct) ||
                    await db.Set<StandalonePosterObject>().AnyAsync(x => x.ItemId == itemId, ct)))) return null;
        var namespaceDigest = await Namespace(itemId, receipts, events, ct);
        if (namespaceDigest == null) return null;
        var scope = new StandaloneProviderTextReaderScope(target.Id, ContentPlaybackGrantEndpoints.ActorDigest(target),
            library.Id, library.CreatedAt.ToUniversalTime(), library.UpdatedAt.ToUniversalTime(), item.Id,
            item.CreatedAt.ToUniversalTime(), item.Revision, verified.HistoryRevision, verified.TextHistoryDigest,
            verified.LastProviderOperationId, verified.LastProviderRequestId, verified.LastProviderResultItemRevision,
            verified.LastProviderResultHistoryRevision, verified.LastProviderSnapshotDigest, owner.Revision, member.Revision,
            policy.Revision, Hash(policy), profile.Revision, Hash(profile), Hash(library.RootIdentity), library.RootVersion,
            root.ConfigurationDigest!, root.RuntimeDigest!, libraryGrant.Revision, libraryGrant.ChangedBy,
            libraryGrant.ChangedAt.ToUniversalTime());
        if (!StandaloneProviderTextReaderEvidenceRules.ValidScope(scope)) return null;
        return new(scope, verified, library.CreatedBy,
            new(item.Id, library.Id, item.Revision, item.Title, item.Type, item.OriginalTitle, item.Year, item.Overview),
            namespaceDigest);
    }

    // A private isolated review seam returns only scope evidence, never
    // metadata or a grant. Existing administrative APIs cannot use it.
    internal async Task<StandaloneProviderTextReaderScope?> CaptureReviewScopeIsolatedAsync(long libraryId, long itemId,
        CancellationToken ct = default)
    {
        if (!Enabled() || libraryId <= 0 || itemId <= 0) return null;
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var lease = roots == null ? null : MediaLibraryLease.TryAcquire(db, libraryId);
        if (lease == null) return null;
        var first = await CaptureHeld(libraryId, itemId, ct);
        return first != null && await CaptureHeld(libraryId, itemId, ct) == first ? first.Scope : null;
    }

    private async Task<StandaloneProviderTextReaderTargetGrantBinding?> GrantEvidenceHeld(
        StandaloneProviderTextReaderScope scope, StandaloneProviderReaderHistoryProof history, long historicalActorId,
        Guid liveEpoch, string namespaceDigest, CancellationToken ct)
    {
        var epochRows = await db.Set<StandaloneProviderTextReaderEpoch>().AsNoTracking().Take(2).ToListAsync(ct);
        if (epochRows.Count != 1 || !StandaloneProviderTextReaderEvidenceRules.ValidEpoch(epochRows[0])) return null;
        var epoch = epochRows[0];
        var rows = await db.Set<StandaloneProviderTextReaderGrantEvent>().AsNoTracking().Where(r =>
            r.ReaderId == scope.ReaderId && r.LibraryId == scope.LibraryId && r.ItemId == scope.ItemId)
            .OrderBy(r => r.Sequence).Take(StandaloneProviderTextReaderEvidenceRules.MaximumChain + 1).ToListAsync(ct);
        if (!StandaloneProviderTextReaderEvidenceRules.ValidChain(rows) ||
            rows.Any(r => r.EpochRevision > epoch.Revision || r.EpochRevision == epoch.Revision && r.Epoch != epoch.Epoch ||
                r.Action != "restore_revoke" && r.ActorId != historicalActorId)) return null;
        var row = rows[^1];
        var old = StandaloneProviderTextReaderEvidenceRules.ReadScope(row);
        if (row.Action != "allow" || row.Epoch != epoch.Epoch || row.EpochRevision != epoch.Revision ||
            row.RecordedAt < epoch.UpdatedAt || old == null ||
            !StandaloneProviderReaderHistoryValidation.SamePersistentScope(old, scope)) return null;
        var requests = rows.Select(r => r.RequestId).ToArray();
        var ownIds = requests.Concat(rows.Select(r => r.Epoch)).Append(epoch.Epoch).Distinct().ToArray();
        if (!await PosterReaderOwnIdsAvailable(db, ownIds, ct) ||
            await db.Set<ResourceGraphReceipt>().AnyAsync(r => requests.Contains(r.RequestId), ct) ||
            await db.Set<StandaloneProviderTextEvent>().AnyAsync(e => requests.Contains(e.OperationId) || requests.Contains(e.RequestId), ct) ||
            await db.Set<StandalonePosterEvent>().AnyAsync(e => requests.Contains(e.OperationId) || requests.Contains(e.RequestId), ct) ||
            await AnyForeignPreview(requests, [], ct)) return null;
        return new(scope, history, historicalActorId, row.Sequence, row.RequestId, row.EventDigest,
            row.ScopeDigest, epoch.Epoch, epoch.Revision, liveEpoch, namespaceDigest);
    }

    private async Task<StandaloneProviderTextReaderProof?> GrantHeld(Context current, CancellationToken ct)
    {
        var value = await GrantEvidenceHeld(current.Scope, current.History, current.HistoricalActorId,
            current.LiveEpoch, current.NamespaceDigest, ct);
        return value == null ? null : new(value.CurrentScope, value.History, value.HistoricalActorId,
            value.GrantSequence, value.GrantRequestId, value.GrantEventDigest, value.RecordedScopeDigest,
            value.DurableEpoch, value.DurableEpochRevision, value.LiveRestoreGeneration, current.Auth);
    }

    // Internal only. Presentation must use Work; Proof is private, not a DTO,
    // token, cached permission, or a poster grant. A separate B2 read must
    // freshly recapture this exact proof and independently check its grant.
    internal async Task<StandaloneProviderTextReaderRead?> ReadIsolatedAsync(long libraryId, long itemId, CancellationToken ct = default)
    {
        if (!Enabled() || libraryId <= 0 || itemId <= 0) return null;
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var lease = roots == null ? null : MediaLibraryLease.TryAcquire(db, libraryId);
        if (lease == null) return null;
        return (await ReadCurrentHeldAsync(libraryId, itemId, ct))?.Read;
    }

    private sealed record CurrentHeldRead(StandaloneProviderTextReaderRead Read, string NamespaceDigest);

    // Exactly the original double-capture and actual reader authentication.
    // Callers must hold the same maintenance, root and library leases.
    private async Task<CurrentHeldRead?> ReadCurrentHeldAsync(long libraryId, long itemId, CancellationToken ct)
    {
        var first = await CaptureHeld(libraryId, itemId, ct);
        if (first == null) return null;
        var grant = await GrantHeld(first, ct);
        if (grant == null) return null;
        var final = await CaptureHeld(libraryId, itemId, ct);
        if (final == null || final != first || await GrantHeld(final, ct) != grant ||
            (await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db))?.Proof != grant.ReaderAuth ||
            !Epoch(out var live) || live != grant.LiveRestoreGeneration) return null;
        return new(new(final.Work, grant), final.NamespaceDigest);
    }
}
