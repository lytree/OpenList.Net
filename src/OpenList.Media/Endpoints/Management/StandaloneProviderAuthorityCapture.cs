using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Infrastructure.Backup;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// A1.1: unregistered isolated capture only. The supplied host evidence is
// a test fixture, not a production SDK resolver, an enabled provider, or a
// client argument. No implementation is registered in the application.
internal sealed class StandaloneProviderAuthorityCapture(StandaloneProviderTextRuntime runtime,
    HttpContext http, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate,
    Func<StandaloneProviderHostStamp?> isolatedHost) : IStandaloneProviderAuthorityCapture
{
    public Task<StandaloneProviderAuthorityStamp?> CaptureCurrentAsync(StandaloneProviderTextRequest request, CancellationToken ct)
        => StandaloneWorkEndpoints.CaptureStandaloneProviderAuthorityAsync(runtime, http, db, mount, gate, isolatedHost, request, ct);
}

internal static partial class StandaloneWorkEndpoints
{
    private const int ProviderHistoryLimit = 128;
    private static bool ProviderDigest(string? value) => MediaRootCoverageProof.ValidDigest(value);
    private static bool ProviderBinding(GraphReceiptBinding? value, string action, long id) =>
        value is not null && value.Action == action && value.ItemId == id && value.PreviewId != Guid.Empty &&
        ProviderDigest(value.TokenDigest) && ProviderDigest(value.ActorDigest);

    private static bool ProviderNormalizedWork(StandaloneWorkResult work) =>
        Normalize(new(work.Title, work.Type, work.OriginalTitle, work.Year, work.Overview)) ==
        new StandaloneWorkInput(work.Title, work.Type, work.OriginalTitle, work.Year, work.Overview);

    // Strict manual-chain verification is additive to the existing manual and
    // metadata-reader checks, which are intentionally not changed. A missing,
    // inconsistent, oversized or nonmanual chain cannot authorize a new provider
    // plan. Only digest material leaves this method, never receipts or paths.
    private static async Task<string?> ProviderHistoryDigestAsync(OpenListDbContext db, StandaloneManualStamp current,
        long actor, CancellationToken ct)
    {
        var work = current.Work;
        if (current.HistoryRevision != work.Revision - 1 || current.HistoryRevision is < 0 or > ProviderHistoryLimit) return null;
        var n = work.ItemId.ToString(CultureInfo.InvariantCulture);
        var marker = "\"Result\":{\"ItemId\":" + n + ",";
        var creations = await db.Set<ResourceGraphReceipt>().AsNoTracking().Where(r =>
            r.ResultJson.Contains("\"Action\":\"standalone_metadata_create\"") && r.ResultJson.Contains(marker)).Take(2).ToListAsync(ct);
        if (creations.Count != 1 || creations[0].ActorId != actor || creations[0].RequestId == Guid.Empty || creations[0].ResultJson.Length > 8192 ||
            !ProviderDigest(creations[0].Fingerprint)) return null;
        try
        {
            var first = JsonSerializer.Deserialize<GraphReceiptEnvelope<StandaloneWorkResult>>(creations[0].ResultJson);
            if (first is not { Result: not null } || !ProviderBinding(first.Binding, Operation, work.LibraryId)) return null;
            var prior = first.Result;
            if (prior.ItemId != work.ItemId || prior.LibraryId != work.LibraryId || prior.Revision != 1 ||
                prior.Type != work.Type || prior.CreatedAt != work.CreatedAt || !ProviderNormalizedWork(prior)) return null;
            var owners = new Dictionary<string, string>(StringComparer.Ordinal) { ["title"] = MediaFieldOwners.Manual };
            if (prior.OriginalTitle != null) owners["original_title"] = MediaFieldOwners.Manual;
            if (prior.Year != null) owners["year"] = MediaFieldOwners.Manual;
            if (prior.Overview != null) owners["overview"] = MediaFieldOwners.Manual;
            var seen = new HashSet<Guid> { creations[0].RequestId };
            var proofs = new List<string> { ManualDigest(new { creations[0].RequestId, creations[0].Fingerprint, creations[0].ResultJson }) };
            var rows = await db.Set<WorkMetadataRevision>().AsNoTracking().Where(r => r.ItemId == work.ItemId)
                .OrderBy(r => r.Revision).Take(ProviderHistoryLimit + 1).ToListAsync(ct);
            if (rows.Count != current.HistoryRevision) return null;
            var manualReceipts = await db.Set<ResourceGraphReceipt>().AsNoTracking().Where(r =>
                r.ResultJson.Contains("\"Action\":\"standalone_manual_metadata_v1\"") && r.ResultJson.Contains(marker))
                .Take(ProviderHistoryLimit + 1).ToListAsync(ct);
            if (manualReceipts.Count != rows.Count || manualReceipts.Any(r => r.ActorId != actor)) return null;
            var receiptsById = manualReceipts.ToDictionary(r => r.RequestId);
            foreach (var row in rows)
            {
                if (row.Revision != prior.Revision || row.LibraryId != work.LibraryId ||
                    row.Provider != MediaFieldOwners.Manual || row.AuthorityRevision <= 0 || row.PolicyRevision < 0 ||
                    !row.ExternalId.StartsWith(ManualAction + ":", StringComparison.Ordinal) ||
                    !Guid.TryParseExact(row.ExternalId[(ManualAction.Length + 1)..], "N", out var id) || id == Guid.Empty ||
                    !seen.Add(id) || row.MetadataJson.Length > 8192) return null;
                var receipt = receiptsById.GetValueOrDefault(id);
                if (receipt == null || receipt.ActorId != actor || !ProviderDigest(receipt.Fingerprint) || receipt.ResultJson.Length > 8192) return null;
                var envelope = JsonSerializer.Deserialize<GraphReceiptEnvelope<ManualReceipt>>(receipt.ResultJson);
                var snapshot = JsonSerializer.Deserialize<ManualSnapshot>(row.MetadataJson);
                if (envelope is not { Result: not null } || !ProviderBinding(envelope.Binding, ManualAction, work.ItemId) ||
                    snapshot is not { Work: not null } || snapshot.Kind != ManualAction || snapshot.PriorItemRevision != prior.Revision ||
                    snapshot.Work.Revision != prior.Revision + 1 || snapshot.Work.ItemId != work.ItemId ||
                    snapshot.Work.LibraryId != work.LibraryId || snapshot.Work.Type != work.Type || snapshot.Work.CreatedAt != work.CreatedAt ||
                    !ProviderNormalizedWork(snapshot.Work) ||
                    envelope.Result.ItemId != work.ItemId || envelope.Result.LibraryId != work.LibraryId ||
                    envelope.Result.ItemRevision != snapshot.Work.Revision || envelope.Result.HistoryRevision != row.Revision ||
                    envelope.Result.OwnershipRevision != row.AuthorityRevision || envelope.Result.PolicyRevision != row.PolicyRevision ||
                    envelope.Result.MembershipRevision <= 0 || !ProviderDigest(envelope.Result.LibraryDigest) ||
                    !ProviderDigest(envelope.Result.PolicyDigest) || envelope.Result.SnapshotDigest != ManualDigest(row.MetadataJson)) return null;
                var next = snapshot.Work;
                if (prior.Title != next.Title) owners["title"] = MediaFieldOwners.Manual;
                if (prior.OriginalTitle != next.OriginalTitle) owners["original_title"] = MediaFieldOwners.Manual;
                if (prior.Year != next.Year) owners["year"] = MediaFieldOwners.Manual;
                if (prior.Overview != next.Overview) owners["overview"] = MediaFieldOwners.Manual;
                if (snapshot.FieldOwnersJson != MediaFieldOwners.Serialize(owners)) return null;
                proofs.Add(ManualDigest(new { row.Revision, row.AuthorityRevision, row.PolicyRevision, row.ExternalId,
                    row.MetadataJson, row.CreatedAt, receipt.Fingerprint, receipt.ResultJson }));
                prior = next;
            }
            return prior == work && current.FieldOwnersJson == MediaFieldOwners.Serialize(owners) ? ManualDigest(proofs) : null;
        }
        catch (JsonException) { return null; }
    }

    internal static async Task<StandaloneProviderAuthorityStamp?> CaptureStandaloneProviderAuthorityAsync(
        StandaloneProviderTextRuntime runtime, HttpContext http, OpenListDbContext db, MountService mount,
        IOperationMaintenanceGate gate, Func<StandaloneProviderHostStamp?> isolatedHost,
        StandaloneProviderTextRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!runtime.IsolatedEnabled || runtime.AdminUserId <= 0 || request.LibraryId <= 0 ||
            request.ItemId <= 0 || request.ItemRevision <= 0 || request.PolicyRevision <= 0) return null;
        var auth = await ManualAdminAsync(http, db);
        if (auth == null || auth.Value.Actor.Id != runtime.AdminUserId) return null;
        using var permit = gate.TryEnterBackgroundOperation();
        using var rootLease = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var libraryLease = rootLease == null ? null : MediaLibraryLease.TryAcquire(db, request.LibraryId);
        if (libraryLease == null) return null;
        var captured = await CaptureStandaloneProviderAuthorityHeldAsync(runtime, http, db, mount, gate, isolatedHost, request, ct);
        return captured?.Auth == auth.Value.Proof ? captured : null;
    }

    private static bool TryRestoreGeneration(HttpContext http, IOperationMaintenanceGate gate, out Guid generation)
    {
        generation = Guid.Empty;
        if (gate is not BackupMaintenanceGate actual ||
            !ReferenceEquals(actual, http.RequestServices.GetService<BackupMaintenanceGate>()) || actual.IsRestoring)
            return false;
        generation = actual.RestoreGeneration;
        return generation != Guid.Empty;
    }
    // Only the outer capture and separate intent transaction in this partial
    // can call the core. The non-reentrant library lease must already be held.
    private static async Task<StandaloneProviderAuthorityStamp?> CaptureStandaloneProviderAuthorityHeldAsync(
        StandaloneProviderTextRuntime runtime, HttpContext http, OpenListDbContext db, MountService mount,
        IOperationMaintenanceGate gate, Func<StandaloneProviderHostStamp?> isolatedHost, StandaloneProviderTextRequest request, CancellationToken ct)
    {
        // The caller already holds a real read permit. A substitute gate or
        // an in-progress restore must not provide an isolated authority stamp.
        if (!TryRestoreGeneration(http, gate, out var generation)) return null;
        var auth = await ManualAdminAsync(http, db);
        if (!runtime.IsolatedEnabled || auth == null || auth.Value.Actor.Id != runtime.AdminUserId) return null;
        var current = await CaptureManualAsync(db, mount, auth.Value.Actor.Id, request.LibraryId, request.ItemId, ct);
        if (current == null || current.Work.Revision != request.ItemRevision || current.PolicyRevision != request.PolicyRevision) return null;
        if (await db.Set<WorkMetadataSyncReceipt>().AnyAsync(r => r.ItemId == request.ItemId, ct)) return null;
        var profile = await db.Set<LibraryProfile>().AsNoTracking().SingleOrDefaultAsync(p => p.LibraryId == request.LibraryId, ct);
        if (profile != null && (profile.Revision <= 0 || profile.Offline) || profile?.Revision != current.Library.ProfileRevision) return null;
        var policy = await db.Set<PrimaryMetadataPolicy>().AsNoTracking().SingleOrDefaultAsync(p => p.LibraryId == request.LibraryId, ct);
        if (policy == null || ProjectStandaloneProviderSearch(current, policy, request.Source, []) == null) return null;
        var path = await db.MediaLibraries.AsNoTracking().Where(l => l.Id == request.LibraryId).Select(l => l.Path).SingleOrDefaultAsync(ct);
        if (path == null) return null;
        var catalog = await MediaRootMountCatalog.LoadAsync(db, ct);
        if (catalog.DisabledBoundary(path) != null) return null;
        var mountScope = mount.CaptureScope(path, catalog.Enabled);
        if (mountScope.State != MountScopeStates.Ok || !ProviderDigest(mountScope.ConfigurationDigest) ||
            !ProviderDigest(mountScope.RuntimeDigest)) return null;
        var history = await ProviderHistoryDigestAsync(db, current, auth.Value.Actor.Id, ct);
        if (history == null) return null;
        var host = isolatedHost();
        if (!StandaloneProviderTextPipeline.HostMatches(request.Source, current.Work.Type, host)) return null;
        // Recheck actual authority/current state and configuration before the
        // short leases are released. No transport can happen inside these leases.
        if ((await ManualAdminAsync(http, db))?.Proof != auth.Value.Proof ||
            await CaptureManualAsync(db, mount, auth.Value.Actor.Id, request.LibraryId, request.ItemId, ct) != current ||
            await ProviderHistoryDigestAsync(db, current, auth.Value.Actor.Id, ct) != history ||
            await db.Set<WorkMetadataSyncReceipt>().AnyAsync(r => r.ItemId == request.ItemId, ct) ||
            ManualDigest(await db.Set<LibraryProfile>().AsNoTracking().SingleOrDefaultAsync(p => p.LibraryId == request.LibraryId, ct)) != ManualDigest(profile) ||
            isolatedHost() != host) return null;
        var currentPath = await db.MediaLibraries.AsNoTracking().Where(l => l.Id == request.LibraryId).Select(l => l.Path).SingleOrDefaultAsync(ct);
        var freshCatalog = await MediaRootMountCatalog.LoadAsync(db, ct);
        if (currentPath != path || freshCatalog.DisabledBoundary(path) != null) return null;
        var freshScope = mount.CaptureScope(path, freshCatalog.Enabled);
        if (freshScope.State != MountScopeStates.Ok || freshScope.ConfigurationDigest != mountScope.ConfigurationDigest ||
            freshScope.RuntimeDigest != mountScope.RuntimeDigest ||
            !TryRestoreGeneration(http, gate, out var currentGeneration) || currentGeneration != generation) return null;
        return new(auth.Value.Actor.Id, auth.Value.Proof, current,
            new(policy.LibraryId, policy.Mode, policy.SourcesJson, policy.Language, policy.Revision),
            mountScope.ConfigurationDigest!, mountScope.RuntimeDigest!, ManualDigest(profile), history, host!,
            new(true, true, true, true, true, true, true, true), generation);
    }
}