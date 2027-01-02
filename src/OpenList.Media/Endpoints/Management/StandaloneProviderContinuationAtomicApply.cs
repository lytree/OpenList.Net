using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// C2b only: independent default-off atomic application of the already
// prepared C2a private proof. No production registration, request route,
// provider transport, third provider, poster/source or reader grant.
internal sealed record StandaloneContinuationApplyRuntime(bool IsolatedEnabled = false, long AdminUserId = 0);
internal sealed record StandaloneContinuationAppliedResult(StandaloneWorkResult Work, long HistoryRevision,
    IReadOnlyList<string> ChangedFields);
internal sealed record StandaloneContinuationAppliedCommit(StandaloneWorkResult Work, string? OwnersJson,
    long HistoryRevision, DateTimeOffset RecordedAt, string HistoryDigest, string HistoryRowDigest,
    string GraphReceiptDigest, string TerminalDigest, StandaloneContinuationPendingStamp Pending);

internal sealed class StandaloneProviderContinuationAtomicApply(StandaloneContinuationApplyRuntime runtime,
    StandaloneContinuationConfirmationRuntime confirmationRuntime, HttpContext http, OpenListDbContext db,
    MountService mount, IOperationMaintenanceGate gate, Func<StandaloneProviderHostStamp?> isolatedHost, TimeProvider clock)
{
    internal async Task<StandaloneContinuationAppliedResult?> ApplyAsync(
        StandaloneProviderContinuationConfirmation.PreparedContinuation proof, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!runtime.IsolatedEnabled || !confirmationRuntime.IsolatedEnabled || runtime.AdminUserId <= 0 ||
            runtime.AdminUserId != confirmationRuntime.AdminUserId || !proof.BelongsToStore(db)) return null;
        var committed = await StandaloneWorkEndpoints.ApplyContinuationIsolatedAsync(runtime, confirmationRuntime, http,
            db, mount, gate, isolatedHost, clock, proof, ct);
        if (committed == null || db.Database.CurrentTransaction != null || !proof.IsAlive(clock)) return null;
        // Known commit is not the same as a successful independent durable
        // readback. Never return fabricated success or auto-retry uncertainty.
        try
        {
            await using var scope = http.RequestServices.CreateAsyncScope();
            var sibling = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            if (!StandaloneProviderContinuationIntentJournal.SameStore(sibling, db) || !proof.BelongsToStore(sibling) ||
                sibling.Database.CurrentTransaction != null ||
                !await StandaloneWorkEndpoints.VerifyContinuationAppliedIsolatedAsync(runtime, confirmationRuntime, http,
                    sibling, mount, gate, isolatedHost, clock, proof, committed, ct) || !proof.IsAlive(clock)) return null;
            return new(committed.Work, committed.HistoryRevision, proof.Binding.Selection.ChangedFields);
        }
        catch (Exception e) when (e is System.Data.Common.DbException or DbUpdateException or InvalidOperationException or JsonException)
        {
            // An exact persisted success or pending outcome remains evidence;
            // a failed readback is not an instruction to apply again.
            return null;
        }
    }
}

internal static partial class StandaloneWorkEndpoints
{
    private static bool ApplyRuntimeEnabled(StandaloneContinuationApplyRuntime runtime, StandaloneContinuationConfirmationRuntime confirmation,
        StandaloneContinuationIntentBinding binding) => runtime.IsolatedEnabled && confirmation.IsolatedEnabled &&
        runtime.AdminUserId > 0 && runtime.AdminUserId == confirmation.AdminUserId && runtime.AdminUserId == binding.Authority.Current.ActorId &&
        ValidContinuationIntentBinding(confirmation, binding);

    private static bool TerminalMatchesContinuation(StandaloneProviderTextEvent pending, StandaloneProviderTextEvent terminal,
        StandaloneContinuationIntentBinding binding, StandaloneContinuationAppliedCommit commit) =>
        ContinuationPendingMatches(pending, binding) && ContinuationPendingStamp(pending) == commit.Pending &&
        StandaloneProviderTextEventRules.MatchingTerminal(pending, terminal) && terminal.Status == "applied" &&
        terminal.ResultItemRevision == commit.Work.Revision && terminal.ResultHistoryRevision == commit.HistoryRevision &&
        terminal.RecordedAt.EqualsExact(commit.RecordedAt) && ManualDigest(terminal) == commit.TerminalDigest;

    // After apply the sole additional operation must be represented by the
    // exact graph receipt and both event phases, with no other namespace
    // collisions. The ordinary pending-only checker stays unchanged.
    private static async Task<bool> ContinuationAppliedNamespaceAsync(OpenListDbContext db,
        StandaloneContinuationIntentBinding binding, StandaloneProviderTextEvent pending, StandaloneProviderTextEvent terminal,
        ResourceGraphReceipt graph, StandaloneContinuationAppliedCommit commit, CancellationToken ct)
    {
        var ids = new[] { binding.OperationId, binding.RequestId, binding.ReviewNonce };
        if (ids.Any(x => x == Guid.Empty) || ids.Distinct().Count() != 3 ||
            await db.Set<StandalonePosterEvent>().AnyAsync(r => ids.Contains(r.OperationId) || ids.Contains(r.RequestId), ct)) return false;
        var events = await db.Set<StandaloneProviderTextEvent>().AsNoTracking()
            .Where(r => ids.Contains(r.OperationId) || ids.Contains(r.RequestId)).OrderBy(r => r.Phase).Take(3).ToListAsync(ct);
        if (events.Count != 2 || !ContinuationPendingSame(events[0], pending, binding) ||
            !TerminalMatchesContinuation(events[0], events[1], binding, commit) ||
            ManualDigest(events[1]) != ManualDigest(terminal)) return false;
        var matches = await db.Set<ResourceGraphReceipt>().AsNoTracking().Where(r => ids.Contains(r.RequestId)).Take(2).ToListAsync(ct);
        if (matches.Count != 1 || matches[0].RequestId != binding.RequestId || ManualDigest(matches[0]) != commit.GraphReceiptDigest ||
            ManualDigest(graph) != commit.GraphReceiptDigest) return false;

        var query = db.Set<ResourceGraphReceipt>().AsNoTracking();
        if (await query.AnyAsync(r => r.ResultJson.Length > 8192, ct)) return false;
        var receipts = await query.Take(PosterReceiptInventoryLimit + 1).ToListAsync(ct);
        if (receipts.Count > PosterReceiptInventoryLimit) return false;
        var found = 0;
        foreach (var row in receipts)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var doc = JsonDocument.Parse(row.ResultJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                if (doc.RootElement.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Any(g => g.Count() != 1)) return false;
                if (!doc.RootElement.TryGetProperty("Binding", out var bind)) continue;
                if (bind.ValueKind != JsonValueKind.Object ||
                    bind.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Any(g => g.Count() != 1)) return false;
                if (!bind.TryGetProperty("PreviewId", out var property)) continue;
                if (property.ValueKind != JsonValueKind.String || !property.TryGetGuid(out var id)) return false;
                if (!ids.Contains(id)) continue;
                if (id != binding.OperationId || row.RequestId != binding.RequestId || ManualDigest(row) != commit.GraphReceiptDigest)
                    return false;
                found++;
            }
            catch (JsonException) { return false; }
        }
        return found == 1;
    }

    // Re-capture the unchanged actual auth/root/owner/current policy plus
    // the exact new item and complete two-provider mixed history. No general
    // relaxed post-write scope or reader permission is introduced.
    private static async Task<string?> ContinuationAppliedHistoryHeldAsync(StandaloneContinuationApplyRuntime runtime,
        StandaloneContinuationConfirmationRuntime confirmation, HttpContext http, OpenListDbContext db, MountService mount,
        IOperationMaintenanceGate gate, Func<StandaloneProviderHostStamp?> isolatedHost,
        StandaloneContinuationIntentBinding binding, StandaloneContinuationAppliedCommit committed, CancellationToken ct)
    {
        var expected = binding.Authority;
        var current = expected.Current;
        var request = binding.Request;
        if (!ApplyRuntimeEnabled(runtime, confirmation, binding) || committed.Work.ItemId != request.ItemId ||
            committed.Work.LibraryId != request.LibraryId || committed.Work.Revision != request.ItemRevision + 1 ||
            committed.HistoryRevision != current.HistoryRevision + 1 ||
            committed.Work.Title != current.Work.Title || committed.Work.Type != current.Work.Type ||
            !committed.Work.CreatedAt.EqualsExact(current.Work.CreatedAt) ||
            !TryRestoreGeneration(http, gate, out var epoch) || epoch != current.RestoreGeneration ||
            (await ManualAdminAsync(http, db))?.Proof != current.Auth ||
            await LibraryAsync(db, current.ActorId, request.LibraryId, ct) != current.Library ||
            isolatedHost() != expected.Host) return null;

        var profile = await db.Set<LibraryProfile>().AsNoTracking().SingleOrDefaultAsync(p => p.LibraryId == request.LibraryId, ct);
        var policy = await db.Set<PrimaryMetadataPolicy>().AsNoTracking().SingleOrDefaultAsync(p => p.LibraryId == request.LibraryId, ct);
        if (profile is not { Offline: false, Revision: > 0 } || profile.Revision != current.Library.ProfileRevision ||
            ManualDigest(profile) != current.ProfileDigest || policy == null || ManualDigest(policy) != current.PolicyDigest ||
            new StandaloneProviderPolicySnapshot(policy.LibraryId, policy.Mode, policy.SourcesJson, policy.Language, policy.Revision) != expected.Policy ||
            !ContinuationPolicy(policy, request) || !StandaloneProviderTextPipeline.HostMatches(request.Source, current.Work.Type, expected.Host))
            return null;
        var path = await db.MediaLibraries.AsNoTracking().Where(l => l.Id == request.LibraryId).Select(l => l.Path).SingleOrDefaultAsync(ct);
        if (path == null || !MediaScanRootPlan.IsCanonicalPath(path) ||
            !(await MediaRootReadScope.CaptureAsync(db, mount, ct)).AllowsOwnedMetadata(request.LibraryId, path)) return null;
        var catalog = await MediaRootMountCatalog.LoadAsync(db, ct);
        if (catalog.DisabledBoundary(path) != null) return null;
        var root = mount.CaptureScope(path, catalog.Enabled);
        if (root.State != MountScopeStates.Ok || root.ConfigurationDigest != current.RootConfigurationDigest ||
            root.RuntimeDigest != current.RootRuntimeDigest) return null;

        var item = await VisibleAdminWorks(db, request.LibraryId).SingleOrDefaultAsync(i => i.Id == request.ItemId &&
            i.Status == MediaItemStatus.Ignored && !i.Folded, ct);
        if (item == null || Result(item) != committed.Work || item.FieldOwnersJson != committed.OwnersJson ||
            !item.UpdatedAt.EqualsExact(committed.RecordedAt) ||
            await db.Set<MediaGraphConsumerGrant>().AnyAsync(x => x.ItemId == item.Id, ct) ||
            await db.Set<StandalonePosterEvent>().AnyAsync(x => x.ItemId == item.Id, ct) ||
            await db.Set<StandalonePosterObject>().AnyAsync(x => x.ItemId == item.Id, ct) ||
            await db.Set<WorkMetadataAsset>().AnyAsync(x => x.ItemId == item.Id, ct) ||
            await db.Set<WorkMetadataOperation>().AnyAsync(x => x.ItemId == item.Id, ct) ||
            await db.Set<WorkMetadataSyncTarget>().AnyAsync(x => x.ItemId == item.Id, ct) ||
            await db.Set<WorkMetadataSyncReceipt>().AnyAsync(x => x.ItemId == item.Id, ct)) return null;
        var owner = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleOrDefaultAsync(o => o.ItemId == item.Id, ct);
        var members = await db.Set<MediaLibraryItemLink>().AsNoTracking().Where(m => m.ItemId == item.Id).Take(2).ToListAsync(ct);
        if (owner == null || owner.Archived || owner.PrimaryLibraryId != request.LibraryId || owner.Revision != current.OwnerRevision ||
            members.Count != 1 || members[0].LibraryId != request.LibraryId || members[0].Status != "included" ||
            members[0].Revision != current.MembershipRevision) return null;

        var history = await db.Set<WorkMetadataRevision>().AsNoTracking().Where(r => r.ItemId == item.Id)
            .OrderBy(r => r.Revision).Take(PosterChainLimit + 1).ToListAsync(ct);
        var events = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().Where(e => e.ItemId == item.Id).Take(5).ToListAsync(ct);
        var receipts = await PosterReceiptsAsync(db, item.Id, ct);
        if (receipts == null || events.Count != 4 || history.Count < 2 || history.Count(r => r.Provider == ProviderTextAction) != 2) return null;
        var last = history[^1];
        var prior = history[^2];
        var priorGraph = receipts.SingleOrDefault(r => r.RequestId == expected.LastManualRequestId);
        var graph = receipts.SingleOrDefault(r => r.RequestId == binding.RequestId);
        var pending = events.SingleOrDefault(e => e.OperationId == binding.OperationId && e.Phase == 1);
        var terminal = events.SingleOrDefault(e => e.OperationId == binding.OperationId && e.Phase == 2);
        if (last.Revision != committed.HistoryRevision || last.Provider != ProviderTextAction ||
            ManualDigest(last) != committed.HistoryRowDigest || !last.CreatedAt.EqualsExact(committed.RecordedAt) ||
            prior.Revision != current.HistoryRevision || prior.Provider != MixedManualAction ||
            ManualDigest(prior) != expected.LastManualRowDigest || priorGraph == null ||
            ManualDigest(priorGraph) != expected.LastManualReceiptDigest || graph == null || pending == null || terminal == null ||
            !TerminalMatchesContinuation(pending, terminal, binding, committed) ||
            terminal.SnapshotDigest != ManualDigest(last.MetadataJson) || !graph.RecordedAt.EqualsExact(committed.RecordedAt) ||
            !events.Any(e => e.Phase == 2 && e.Status == "applied" && e.OperationId == expected.FirstProviderOperationId &&
                e.RequestId == expected.FirstProviderRequestId) ||
            !await ContinuationAppliedNamespaceAsync(db, binding, pending, terminal, graph, committed, ct)) return null;
        // Verifies the complete chronological chain, every earlier receipt
        // and the new v1 snapshot.PriorHistoryDigest vs its verified prefix.
        var full = StandaloneProviderHistoryValidation.CompletedMixedHistoryDigest(item, current.ActorId, history, receipts, events);
        if (full == null || (committed.HistoryDigest.Length != 0 && full != committed.HistoryDigest) ||
            (await ManualAdminAsync(http, db))?.Proof != current.Auth || isolatedHost() != expected.Host ||
            !TryRestoreGeneration(http, gate, out var finalEpoch) || finalEpoch != epoch) return null;
        return full;
    }

    internal static async Task<StandaloneContinuationAppliedCommit?> ApplyContinuationIsolatedAsync(
        StandaloneContinuationApplyRuntime runtime, StandaloneContinuationConfirmationRuntime confirmation, HttpContext http,
        OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate, Func<StandaloneProviderHostStamp?> isolatedHost,
        TimeProvider clock, StandaloneProviderContinuationConfirmation.PreparedContinuation proof, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var binding = proof.Binding;
        if (!ApplyRuntimeEnabled(runtime, confirmation, binding) || !proof.BelongsToStore(db) ||
            !proof.TryConsumeForApply(clock) || db.ChangeTracker.HasChanges()) return null;
        var expected = binding.Authority;
        var current = expected.Current;
        var request = binding.Request;
        var candidate = ProjectContinuationCandidate(current.Work.Type, request.Source, proof.Fresh);
        var selection = candidate == null ? null : SelectContinuationFields(current.Work, current.OwnersJson, candidate, binding.Selection.ChangedFields);
        if (candidate != binding.Candidate || selection == null || selection.Proposed != binding.Selection.Proposed ||
            !selection.ChangedFields.SequenceEqual(binding.Selection.ChangedFields, StringComparer.Ordinal)) return null;

        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var library = roots == null ? null : MediaLibraryLease.TryAcquire(db, request.LibraryId);
        if (library == null) return null;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var pending = await db.Set<StandaloneProviderTextEvent>().AsNoTracking()
                .SingleOrDefaultAsync(e => e.OperationId == binding.OperationId && e.Phase == 1, ct);
            if (pending == null || ContinuationPendingStamp(pending) != proof.Pending || !ContinuationPendingMatches(pending, binding) ||
                !await CaptureContinuationPendingHeldAsync(confirmation, http, db, mount, gate, isolatedHost, binding, pending, ct) ||
                !await FenceMixedManualAsync(db, current, ct) ||
                !await CaptureContinuationPendingHeldAsync(confirmation, http, db, mount, gate, isolatedHost, binding, pending, ct) ||
                !proof.IsAlive(clock)) return null;

            var item = await db.MediaItems.IgnoreQueryFilters().SingleAsync(i => i.Id == request.ItemId &&
                i.LibraryId == request.LibraryId && i.WorkOrigin == MediaWorkOrigin.Standalone && i.DirectoryPath == null, ct);
            if (Result(item) != current.Work || item.FieldOwnersJson != current.OwnersJson) return null;
            var priorOwners = ContinuationOwners(current.Work, item.FieldOwnersJson);
            if (priorOwners == null) return null;
            var owners = new Dictionary<string, string>(priorOwners, StringComparer.Ordinal);
            var oldOwnersJson = item.FieldOwnersJson;
            foreach (var field in selection.ChangedFields)
            {
                if (owners.ContainsKey(field)) return null;
                switch (field)
                {
                    case "original_title" when item.OriginalTitle == null && selection.Proposed.OriginalTitle != null:
                        item.OriginalTitle = selection.Proposed.OriginalTitle; break;
                    case "year" when item.Year == null && selection.Proposed.Year != null:
                        item.Year = selection.Proposed.Year; break;
                    case "overview" when item.Overview == null && selection.Proposed.Overview != null:
                        item.Overview = selection.Proposed.Overview; break;
                    default: return null;
                }
                owners[field] = "standalone-provider:" + request.Source;
            }
            item.FieldOwnersJson = MediaFieldOwners.Serialize(owners);
            item.Revision++;
            var recorded = ProviderRecordedAt(clock);
            if (recorded < pending.RecordedAt) return null;
            item.UpdatedAt = recorded;
            var result = Result(item);
            if (result.Title != current.Work.Title || result.Type != current.Work.Type || !result.CreatedAt.EqualsExact(current.Work.CreatedAt) ||
                result.OriginalTitle != selection.Proposed.OriginalTitle || result.Year != selection.Proposed.Year ||
                result.Overview != selection.Proposed.Overview) return null;

            var historyRevision = current.HistoryRevision + 1;
            // Existing v1 typed snapshot/receipt format; P4a's canonical
            // mixed prefix digest is the prior history binding for this second
            // provider. No existing history or receipt is reconstructed.
            var snapshot = new ProviderTextSnapshot(1, ProviderTextAction, binding.OperationId, binding.RequestId, request.Source,
                binding.Candidate.Id, request.ItemRevision, result, oldOwnersJson, item.FieldOwnersJson, selection.ChangedFields,
                current.HistoryDigest, pending.ScopeDigest, pending.CandidateDigest, pending.SelectionDigest);
            var snapshotJson = JsonSerializer.Serialize(snapshot);
            if (snapshotJson.Length > 8192) return null;
            var snapshotDigest = ManualDigest(snapshotJson);
            var history = new WorkMetadataRevision { ItemId = item.Id, LibraryId = item.LibraryId, Revision = historyRevision,
                AuthorityRevision = current.OwnerRevision, PolicyRevision = current.PolicyRevision, Provider = ProviderTextAction,
                ExternalId = ProviderTextAction + ":" + binding.OperationId.ToString("N"), MetadataJson = snapshotJson, CreatedAt = recorded };
            var receipt = new ProviderTextReceipt(item.Id, item.LibraryId, binding.OperationId, binding.RequestId, request.ItemRevision,
                result.Revision, historyRevision, current.OwnerRevision, current.MembershipRevision, current.PolicyRevision,
                pending.ScopeDigest, pending.CandidateDigest, pending.SelectionDigest, snapshotDigest);
            var receiptBinding = new GraphReceiptBinding(binding.OperationId, current.Auth.TokenDigest, current.Auth.ActorDigest,
                ProviderTextAction, item.Id);
            var receiptJson = JsonSerializer.Serialize(new GraphReceiptEnvelope<ProviderTextReceipt>(receiptBinding, receipt));
            if (receiptJson.Length > 8192) return null;
            var graph = new ResourceGraphReceipt { RequestId = binding.RequestId, ActorId = current.ActorId,
                Fingerprint = ManualDigest(new { receiptBinding, receipt, priorHistory = current.HistoryDigest }),
                ResultJson = receiptJson, RecordedAt = recorded };
            var terminal = new StandaloneProviderTextEvent { OperationId = pending.OperationId, RequestId = pending.RequestId,
                Phase = 2, Version = pending.Version, ActorId = pending.ActorId, LibraryId = pending.LibraryId, ItemId = pending.ItemId,
                ExpectedItemRevision = pending.ExpectedItemRevision, ExpectedHistoryRevision = pending.ExpectedHistoryRevision,
                SourceAlias = pending.SourceAlias, ScopeDigest = pending.ScopeDigest, CandidateDigest = pending.CandidateDigest,
                SelectionDigest = pending.SelectionDigest, Status = "applied", ResultItemRevision = result.Revision,
                ResultHistoryRevision = historyRevision, SnapshotDigest = snapshotDigest, RecordedAt = recorded };
            if (!StandaloneProviderTextEventRules.MatchingTerminal(pending, terminal)) return null;
            db.Add(history); db.Add(graph); db.Add(terminal);
            await db.SaveChangesAsync(ct);
            var expectedRows = new StandaloneContinuationAppliedCommit(result, item.FieldOwnersJson, historyRevision, recorded, "",
                ManualDigest(history), ManualDigest(graph), ManualDigest(terminal), proof.Pending);
            var digest = await ContinuationAppliedHistoryHeldAsync(runtime, confirmation, http, db, mount, gate, isolatedHost,
                binding, expectedRows, ct);
            if (digest == null) return null;
            var commit = expectedRows with { HistoryDigest = digest };
            if (await ContinuationAppliedHistoryHeldAsync(runtime, confirmation, http, db, mount, gate, isolatedHost,
                    binding, commit, ct) != digest || !proof.IsAlive(clock) || !proof.BelongsToStore(db)) return null;
            await tx.CommitAsync(ct);
            return commit;
        }
        catch (Exception e) when (e is System.Data.Common.DbException or DbUpdateException or InvalidOperationException or JsonException)
        {
            // Unknown commit is neither success nor a new attempt. If the
            // commit did not take effect, the already committed C2a intent
            // remains quarantined; if it did, its exact terminal persists.
            return null;
        }
        finally { db.ChangeTracker.Clear(); }
    }

    internal static async Task<bool> VerifyContinuationAppliedIsolatedAsync(StandaloneContinuationApplyRuntime runtime,
        StandaloneContinuationConfirmationRuntime confirmation, HttpContext http, OpenListDbContext db, MountService mount,
        IOperationMaintenanceGate gate, Func<StandaloneProviderHostStamp?> isolatedHost, TimeProvider clock,
        StandaloneProviderContinuationConfirmation.PreparedContinuation proof, StandaloneContinuationAppliedCommit commit,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!proof.IsAlive(clock) || !proof.BelongsToStore(db) || !ProviderDigest(commit.HistoryDigest)) return false;
        var binding = proof.Binding;
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var library = roots == null ? null : MediaLibraryLease.TryAcquire(db, binding.Request.LibraryId);
        return library != null && await ContinuationAppliedHistoryHeldAsync(runtime, confirmation, http, db, mount, gate, isolatedHost,
            binding, commit, ct) == commit.HistoryDigest &&
            await ContinuationAppliedHistoryHeldAsync(runtime, confirmation, http, db, mount, gate, isolatedHost,
                binding, commit, ct) == commit.HistoryDigest && proof.IsAlive(clock);
    }
}
