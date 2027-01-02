using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

internal static partial class StandaloneWorkEndpoints
{
    // Administrative review is not the independent text reader authorization.
    // This value contains only local verification proof and a redacted projection.
    private sealed record ProviderAdminVerifiedHistory(string Stamp, StandaloneProviderAdminHistoryRow[] Rows);

    private static bool ProviderAdminPreviewKey(ResourceGraphReceipt row, out Guid key)
    {
        key = Guid.Empty;
        using var doc = JsonDocument.Parse(row.ResultJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return true;
        if (root.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Any(g => g.Count() > 1)) return false;
        if (!root.TryGetProperty("Binding", out var binding)) return true;
        if (binding.ValueKind != JsonValueKind.Object ||
            binding.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Any(g => g.Count() > 1)) return false;
        return !binding.TryGetProperty("PreviewId", out var preview) ||
            preview.ValueKind == JsonValueKind.String && preview.TryGetGuid(out key);
    }

    private static async Task<string?> ProviderAdminHistoryNamespaceAsync(OpenListDbContext db, long itemId,
        IReadOnlyList<ResourceGraphReceipt> receipts, IReadOnlyList<StandaloneProviderTextEvent> events, CancellationToken ct)
    {
        var requests = receipts.Select(r => r.RequestId).ToHashSet();
        var operations = events.Select(e => e.OperationId).ToHashSet();
        var eventRequests = events.Select(e => e.RequestId).ToHashSet();
        if (operations.Overlaps(requests) || operations.Overlaps(eventRequests) || !eventRequests.IsSubsetOf(requests)) return null;
        var previews = new HashSet<Guid>();
        foreach (var row in receipts)
            if (!ProviderAdminPreviewKey(row, out var preview) || preview == Guid.Empty || !previews.Add(preview) ||
                requests.Contains(preview) || operations.Contains(preview) &&
                !events.Any(e => e.OperationId == preview && e.RequestId == row.RequestId)) return null;
        if (!operations.IsSubsetOf(previews)) return null;
        var ids = requests.Concat(operations).Concat(previews).Distinct().Order().ToArray();
        var own = requests.ToArray();
        if (await db.Set<StandaloneProviderTextEvent>().AsNoTracking().AnyAsync(e => e.ItemId != itemId &&
                (ids.Contains(e.OperationId) || ids.Contains(e.RequestId)), ct) ||
            await db.Set<StandalonePosterEvent>().AsNoTracking().AnyAsync(e => ids.Contains(e.OperationId) || ids.Contains(e.RequestId), ct) ||
            await db.Set<StandaloneProviderTextReaderGrantEvent>().AsNoTracking().AnyAsync(e => ids.Contains(e.RequestId), ct) ||
            await db.Set<ResourceGraphReceipt>().AsNoTracking().AnyAsync(r => !own.Contains(r.RequestId) && ids.Contains(r.RequestId), ct))
            return null;
        // Check exact GUID equivalence, including alternate JSON escapes, without
        // returning foreign receipt bodies. The existing inventory bound is retained.
        var query = db.Set<ResourceGraphReceipt>().AsNoTracking().Where(r => !own.Contains(r.RequestId));
        if (await query.AnyAsync(r => r.ResultJson.Length > 8192, ct)) return null;
        var others = await query.Take(PosterReceiptInventoryLimit + 1).ToListAsync(ct);
        if (others.Count > PosterReceiptInventoryLimit) return null;
        foreach (var other in others)
        {
            ct.ThrowIfCancellationRequested();
            if (!ProviderAdminPreviewKey(other, out var key) || ids.Contains(key)) return null;
        }
        return ManualDigest(ids);
    }

    // Called under the route's actual maintenance/root/library leases. Never
    // reads credentials, dispatches any provider method or takes a reader ACL.
    private static async Task<ProviderAdminVerifiedHistory?> ProviderAdminCaptureVerifiedHistoryHeldAsync(HttpContext http,
        ProviderAdminRequestContext c, StandaloneProviderAdminScope scope, ContentPlaybackAuthProof authProof)
    {
        var ct = http.RequestAborted;
        var db = c.Db; var libraryId = scope.LibraryId; var itemId = scope.ItemId;
        if (!c.Runtime.IsolatedEnabled || !TryRestoreGeneration(http, c.Gate, out var generation) ||
            await ManualAdminAsync(http, db) is not {} auth || auth.Actor.Id != c.Runtime.AdminUserId || auth.Proof != authProof) return null;
        var library = await LibraryAsync(db, auth.Actor.Id, libraryId, ct);
        if (library == null || library.ProfileRevision is not > 0 ||
            !MediaRootPath.HasValidIdentity(library.RootIdentity, library.RootVersion)) return null;
        var path = await db.MediaLibraries.AsNoTracking().Where(l => l.Id == libraryId).Select(l => l.Path).SingleOrDefaultAsync(ct);
        if (path == null || !MediaScanRootPlan.IsCanonicalPath(path) ||
            !(await MediaRootReadScope.CaptureAsync(db, c.Mount, ct)).AllowsOwnedMetadata(libraryId, path)) return null;
        var catalog = await MediaRootMountCatalog.LoadAsync(db, ct);
        if (catalog.DisabledBoundary(path) != null) return null;
        var root = c.Mount.CaptureScope(path, catalog.Enabled);
        if (root.State != MountScopeStates.Ok || !ProviderDigest(root.ConfigurationDigest) || !ProviderDigest(root.RuntimeDigest)) return null;
        var profile = await db.Set<LibraryProfile>().AsNoTracking().SingleOrDefaultAsync(p => p.LibraryId == libraryId, ct);
        var policy = await db.Set<PrimaryMetadataPolicy>().AsNoTracking().SingleOrDefaultAsync(p => p.LibraryId == libraryId, ct);
        if (profile is not { Offline: false, Revision: > 0 } || profile.Revision != library.ProfileRevision ||
            policy == null || policy.Revision != scope.PolicyRevision) return null;
        var item = await VisibleAdminWorks(db, libraryId).SingleOrDefaultAsync(i => i.Id == itemId &&
            i.Revision == scope.ItemRevision && i.Status == MediaItemStatus.Ignored && !i.Folded &&
            i.PosterPath == null && i.BackdropPath == null, ct);
        if (item == null || !Compatible(library.Type, item.Type) ||
            await db.Set<WorkMetadataAsset>().AnyAsync(x => x.ItemId == itemId, ct) ||
            await db.Set<WorkMetadataOperation>().AnyAsync(x => x.ItemId == itemId, ct) ||
            await db.Set<WorkMetadataSyncTarget>().AnyAsync(x => x.ItemId == itemId, ct) ||
            await db.Set<WorkMetadataSyncReceipt>().AnyAsync(x => x.ItemId == itemId, ct)) return null;
        var owner = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleOrDefaultAsync(o => o.ItemId == itemId, ct);
        var members = await db.Set<MediaLibraryItemLink>().AsNoTracking().Where(m => m.ItemId == itemId).Take(2).ToListAsync(ct);
        if (owner == null || members.Count != 1) return null;
        var history = await db.Set<WorkMetadataRevision>().AsNoTracking().Where(r => r.ItemId == itemId)
            .OrderBy(r => r.Revision).Take(PosterChainLimit + 1).ToArrayAsync(ct);
        var events = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().Where(e => e.ItemId == itemId)
            .OrderBy(e => e.OperationId).ThenBy(e => e.Phase).Take(5).ToArrayAsync(ct);
        var receipts = await PosterReceiptsAsync(db, itemId, ct);
        if (receipts == null || events.Length is not (2 or 4) || history.Length > PosterChainLimit) return null;
        var proof = StandaloneProviderReaderHistoryValidation.Verify(item, library.CreatedBy, history, receipts, events, owner, members[0], policy.Revision);
        if (proof == null || !StandaloneProviderAdminInteractionContracts.Source(proof.LastProviderSourceAlias) ||
            !PosterPolicy(policy, new(libraryId, itemId, item.Revision, policy.Revision, proof.LastProviderSourceAlias, "poster")) ||
            (proof.Shape != "first" && (await db.Set<StandalonePosterEvent>().AnyAsync(x => x.ItemId == itemId, ct) ||
                await db.Set<StandalonePosterObject>().AnyAsync(x => x.ItemId == itemId, ct)))) return null;
        var namespaceDigest = await ProviderAdminHistoryNamespaceAsync(db, itemId, receipts, events, ct);
        if (namespaceDigest == null) return null;
        var prior = await StandaloneMetadataEndpoints.ReadCreationEvidenceAsync(db, item, auth.Actor.Id, ct);
        if (prior == null) return null;
        var rows = new List<StandaloneProviderAdminHistoryRow>();
        foreach (var row in history)
        {
            StandaloneWorkResult? next = null;
            string? source = null;
            switch (row.Provider)
            {
                case MediaFieldOwners.Manual:
                    next = JsonSerializer.Deserialize<ManualSnapshot>(row.MetadataJson)?.Work; break;
                case MixedManualAction:
                    next = JsonSerializer.Deserialize<MixedManualSnapshot>(row.MetadataJson)?.Work; break;
                case ProviderTextAction:
                    var snapshot = JsonSerializer.Deserialize<ProviderTextSnapshot>(row.MetadataJson);
                    next = snapshot?.Work; source = snapshot?.Source;
                    if (!StandaloneProviderAdminInteractionContracts.Source(source)) return null;
                    break;
                default: return null;
            }
            if (next == null || row.Revision != prior.Revision || next.Revision != prior.Revision + 1) return null;
            var changed = ManualFields.Where(f => f switch
            {
                "title" => prior.Title != next.Title, "original_title" => prior.OriginalTitle != next.OriginalTitle,
                "year" => prior.Year != next.Year, "overview" => prior.Overview != next.Overview, _ => false
            }).ToArray();
            if (changed.Length == 0) return null;
            rows.Add(new(row.Revision, next.Revision, source == null ? "manual" : "provider", source, changed, row.CreatedAt));
            prior = next;
        }
        if (prior != Result(item) || (await ManualAdminAsync(http, db))?.Proof != authProof ||
            !TryRestoreGeneration(http, c.Gate, out var lastGeneration) || lastGeneration != generation) return null;
        var stamp = ManualDigest(new { library, profile = ManualDigest(profile), policy = ManualDigest(policy),
            root.ConfigurationDigest, root.RuntimeDigest, generation, authProof, proof, namespaceDigest,
            owner = ManualDigest(owner), member = ManualDigest(members[0]), rows, item = Result(item) });
        return new(stamp, rows.ToArray());
    }

    private static async Task<(int Status, object? Data)> ProviderAdminVerifiedHistoryHeldAsync(HttpContext http,
        ProviderAdminRequestContext c, StandaloneProviderAdminScope scope, long after, ContentPlaybackAuthProof auth)
    {
        var first = await ProviderAdminCaptureVerifiedHistoryHeldAsync(http, c, scope, auth);
        if (first == null || after > scope.ItemRevision - 1) return (404, null);
        var second = await ProviderAdminCaptureVerifiedHistoryHeldAsync(http, c, scope, auth);
        if (second == null || first.Stamp != second.Stamp) return (409, null);
        var history = first.Rows.Where(r => r.HistoryRevision > after).ToArray();
        var page = history.Take(50).Select(r => new { r.HistoryRevision, r.ItemRevision, r.Kind, r.Source,
            r.ChangedFields, recordedAt = ProviderAdminUtc(r.RecordedAt) }).ToArray();
        return (200, new { scope, rows = page, nextAfterRevision = history.Length > 50 ? (long?)history[49].HistoryRevision : null,
            fileCount = 0, sourceGrant = false });
    }
}
