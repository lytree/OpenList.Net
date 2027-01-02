using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

internal static partial class StandaloneWorkEndpoints
{
    internal static StandaloneContinuationPendingStamp ContinuationPendingStamp(StandaloneProviderTextEvent row) =>
        new(row.OperationId, row.RequestId, row.RecordedAt, ManualDigest(row));

    private static bool ContinuationPendingMatches(StandaloneProviderTextEvent row, StandaloneContinuationIntentBinding binding) =>
        StandaloneProviderTextEventRules.Valid(row) && row.Phase == 1 && row.Status == "pending" &&
        row.OperationId == binding.OperationId && row.RequestId == binding.RequestId && row.ActorId == binding.Authority.Current.ActorId &&
        row.ItemId == binding.Request.ItemId && row.LibraryId == binding.Request.LibraryId &&
        row.ExpectedItemRevision == binding.Request.ItemRevision && row.ExpectedHistoryRevision == binding.Authority.Current.HistoryRevision &&
        row.SourceAlias == binding.Request.Source && row.ScopeDigest == binding.ScopeDigest && row.CandidateDigest == binding.CandidateDigest &&
        row.SelectionDigest == binding.SelectionDigest && row.RecordedAt >= binding.Authority.Current.LastRecordedAt;

    internal static bool ContinuationPendingSame(StandaloneProviderTextEvent actual, StandaloneProviderTextEvent expected,
        StandaloneContinuationIntentBinding binding) => ContinuationPendingMatches(actual, binding) &&
        ContinuationPendingMatches(expected, binding) && actual.RecordedAt.EqualsExact(expected.RecordedAt) &&
        ContinuationPendingStamp(actual) == ContinuationPendingStamp(expected);

    // Compare all three new identifiers against actual graph/event namespaces.
    // The ONLY exception after append is the exact single private pending row.
    // Nothing here ignores a generic phase/status or a caller-supplied list.
    private static async Task<bool> ContinuationPendingNamespaceAsync(OpenListDbContext db,
        StandaloneContinuationIntentBinding binding, StandaloneProviderTextEvent pending, CancellationToken ct)
    {
        var ids = new[] { binding.OperationId, binding.RequestId, binding.ReviewNonce };
        if (ids.Any(x => x == Guid.Empty) || ids.Distinct().Count() != 3 ||
            await db.Set<ResourceGraphReceipt>().AnyAsync(r => ids.Contains(r.RequestId), ct) ||
            await db.Set<StandalonePosterEvent>().AnyAsync(r => ids.Contains(r.OperationId) || ids.Contains(r.RequestId), ct)) return false;
        var matching = await db.Set<StandaloneProviderTextEvent>().AsNoTracking()
            .Where(r => ids.Contains(r.OperationId) || ids.Contains(r.RequestId)).Take(2).ToListAsync(ct);
        if (matching.Count != 1 || !ContinuationPendingSame(matching[0], pending, binding)) return false;
        var all = db.Set<ResourceGraphReceipt>().AsNoTracking();
        if (await all.AnyAsync(r => r.ResultJson.Length > 8192, ct)) return false;
        var receipts = await all.Take(PosterReceiptInventoryLimit + 1).Select(r => r.ResultJson).ToListAsync(ct);
        if (receipts.Count > PosterReceiptInventoryLimit) return false;
        foreach (var value in receipts)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var doc = JsonDocument.Parse(value);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                if (doc.RootElement.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Any(g => g.Count() != 1)) return false;
                if (!doc.RootElement.TryGetProperty("Binding", out var bind)) continue;
                if (bind.ValueKind != JsonValueKind.Object ||
                    bind.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Any(g => g.Count() != 1)) return false;
                if (!bind.TryGetProperty("PreviewId", out var property)) continue;
                if (property.ValueKind != JsonValueKind.String || !property.TryGetGuid(out var id) || ids.Contains(id)) return false;
            }
            catch (JsonException) { return false; }
        }
        return true;
    }

    // Independent restricted capture: the ordinary C1 and P4b read paths
    // continue to reject ANY pending. Only this private in-flight operation
    // read seam may subtract one actual, field-exact pending row, and only
    // after proving its global IDs, absence of terminal/receipt, and scope.
    private static async Task<bool> CaptureContinuationPendingHeldAsync(StandaloneContinuationConfirmationRuntime runtime,
        HttpContext http, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate,
        Func<StandaloneProviderHostStamp?> isolatedHost, StandaloneContinuationIntentBinding binding,
        StandaloneProviderTextEvent pending, CancellationToken ct)
    {
        var expected = binding.Authority;
        var current = expected.Current;
        var request = binding.Request;
        if (!runtime.IsolatedEnabled || runtime.AdminUserId <= 0 || current.ActorId != runtime.AdminUserId ||
            current.Work.ItemId != request.ItemId || current.Work.LibraryId != request.LibraryId ||
            current.Work.Revision != request.ItemRevision || current.PolicyRevision != request.PolicyRevision ||
            current.HistoryRevision != request.ItemRevision - 1 || current.Library.ProfileRevision is not > 0 ||
            !TryRestoreGeneration(http, gate, out var generation) || generation != current.RestoreGeneration ||
            (await ManualAdminAsync(http, db))?.Proof != current.Auth ||
            await LibraryAsync(db, current.ActorId, request.LibraryId, ct) != current.Library ||
            !ContinuationPendingMatches(pending, binding)) return false;

        var profile = await db.Set<LibraryProfile>().AsNoTracking().SingleOrDefaultAsync(p => p.LibraryId == request.LibraryId, ct);
        var policy = await db.Set<PrimaryMetadataPolicy>().AsNoTracking().SingleOrDefaultAsync(p => p.LibraryId == request.LibraryId, ct);
        if (profile is not { Offline: false, Revision: > 0 } || profile.Revision != current.Library.ProfileRevision ||
            ManualDigest(profile) != current.ProfileDigest || policy == null || ManualDigest(policy) != current.PolicyDigest ||
            new StandaloneProviderPolicySnapshot(policy.LibraryId, policy.Mode, policy.SourcesJson, policy.Language, policy.Revision) != expected.Policy ||
            !ContinuationPolicy(policy, request) || isolatedHost() != expected.Host ||
            !StandaloneProviderTextPipeline.HostMatches(request.Source, current.Work.Type, expected.Host)) return false;

        var path = await db.MediaLibraries.AsNoTracking().Where(l => l.Id == request.LibraryId).Select(l => l.Path).SingleOrDefaultAsync(ct);
        if (path == null || !MediaScanRootPlan.IsCanonicalPath(path) ||
            !(await MediaRootReadScope.CaptureAsync(db, mount, ct)).AllowsOwnedMetadata(request.LibraryId, path)) return false;
        var catalog = await MediaRootMountCatalog.LoadAsync(db, ct);
        if (catalog.DisabledBoundary(path) != null) return false;
        var root = mount.CaptureScope(path, catalog.Enabled);
        if (root.State != MountScopeStates.Ok || root.ConfigurationDigest != current.RootConfigurationDigest ||
            root.RuntimeDigest != current.RootRuntimeDigest) return false;

        var item = await VisibleAdminWorks(db, request.LibraryId).SingleOrDefaultAsync(i => i.Id == request.ItemId &&
            i.Status == MediaItemStatus.Ignored && !i.Folded, ct);
        if (item == null || Result(item) != current.Work || item.FieldOwnersJson != current.OwnersJson ||
            !item.UpdatedAt.EqualsExact(current.LastRecordedAt) ||
            await db.Set<MediaGraphConsumerGrant>().AnyAsync(x => x.ItemId == request.ItemId, ct) ||
            await db.Set<StandalonePosterEvent>().AnyAsync(x => x.ItemId == request.ItemId, ct) ||
            await db.Set<StandalonePosterObject>().AnyAsync(x => x.ItemId == request.ItemId, ct) ||
            await db.Set<WorkMetadataAsset>().AnyAsync(x => x.ItemId == request.ItemId, ct) ||
            await db.Set<WorkMetadataOperation>().AnyAsync(x => x.ItemId == request.ItemId, ct) ||
            await db.Set<WorkMetadataSyncTarget>().AnyAsync(x => x.ItemId == request.ItemId, ct) ||
            await db.Set<WorkMetadataSyncReceipt>().AnyAsync(x => x.ItemId == request.ItemId, ct)) return false;
        var owner = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleOrDefaultAsync(o => o.ItemId == item.Id, ct);
        var members = await db.Set<MediaLibraryItemLink>().AsNoTracking().Where(m => m.ItemId == item.Id).Take(2).ToListAsync(ct);
        if (owner == null || owner.Archived || owner.PrimaryLibraryId != request.LibraryId || owner.Revision != current.OwnerRevision ||
            members.Count != 1 || members[0].LibraryId != request.LibraryId || members[0].Status != "included" ||
            members[0].Revision != current.MembershipRevision) return false;

        var events = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().Where(e => e.ItemId == item.Id).Take(4).ToListAsync(ct);
        if (events.Count != 3) return false;
        var ownPending = events.Where(e => e.OperationId == pending.OperationId || e.RequestId == pending.RequestId).ToArray();
        if (ownPending.Length != 1 || !ContinuationPendingSame(ownPending[0], pending, binding) ||
            !await ContinuationPendingNamespaceAsync(db, binding, pending, ct)) return false;
        var completed = events.Where(e => !ReferenceEquals(e, ownPending[0])).ToArray();
        if (completed.Length != 2 || !completed.Any(e => e.Phase == 2 && e.Status == "applied" &&
                e.OperationId == expected.FirstProviderOperationId && e.RequestId == expected.FirstProviderRequestId &&
                e.ResultItemRevision < request.ItemRevision)) return false;
        var history = await db.Set<WorkMetadataRevision>().AsNoTracking().Where(r => r.ItemId == item.Id)
            .OrderBy(r => r.Revision).Take(PosterChainLimit + 1).ToListAsync(ct);
        var receipts = await PosterReceiptsAsync(db, item.Id, ct);
        if (receipts == null || history.Count == 0 || history.Count(r => r.Provider == ProviderTextAction) != 1 ||
            StandaloneProviderHistoryValidation.CompletedMixedHistoryDigest(item, current.ActorId, history, receipts, completed) != current.HistoryDigest)
            return false;
        var last = history[^1];
        var graph = receipts.SingleOrDefault(r => r.RequestId == expected.LastManualRequestId);
        if (last.Revision != current.HistoryRevision || last.Provider != MixedManualAction ||
            last.AuthorityRevision != current.OwnerRevision || last.PolicyRevision != request.PolicyRevision ||
            ManualDigest(last) != expected.LastManualRowDigest || graph == null ||
            ManualDigest(graph) != expected.LastManualReceiptDigest) return false;
        return (await ManualAdminAsync(http, db))?.Proof == current.Auth && isolatedHost() == expected.Host &&
            TryRestoreGeneration(http, gate, out var finalGeneration) && finalGeneration == generation;
    }

    internal static async Task<bool> VerifyContinuationPendingIsolatedAsync(StandaloneContinuationConfirmationRuntime runtime,
        HttpContext http, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate,
        Func<StandaloneProviderHostStamp?> isolatedHost, StandaloneContinuationIntentBinding binding,
        StandaloneProviderTextEvent pending, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var library = roots == null ? null : MediaLibraryLease.TryAcquire(db, binding.Request.LibraryId);
        return library != null && await CaptureContinuationPendingHeldAsync(runtime, http, db, mount, gate, isolatedHost, binding, pending, ct) &&
            await CaptureContinuationPendingHeldAsync(runtime, http, db, mount, gate, isolatedHost, binding, pending, ct);
    }
}
