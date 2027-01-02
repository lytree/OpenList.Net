using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// A2.1b: isolated first application only. Not registered to any HTTP route,
// configuration, production resolver, worker or DI. Mixed read/restore and
// replay are deliberately not introduced here.
internal sealed record StandaloneProviderApplyRuntime(bool IsolatedEnabled = false, long AdminUserId = 0);
internal sealed record StandaloneProviderAppliedResult(StandaloneWorkResult Work, long HistoryRevision, IReadOnlyList<string> ChangedFields);
internal sealed class StandaloneProviderAtomicApply(StandaloneProviderApplyRuntime apply,
    StandaloneProviderIntentRuntime intent, StandaloneProviderTextRuntime text, HttpContext http, OpenListDbContext db,
    MountService mount, IOperationMaintenanceGate gate, Func<StandaloneProviderHostStamp?> isolatedHost, TimeProvider clock)
{
    internal bool IsEnabledFor(StandaloneProviderTextRuntime runtime) =>
        apply.IsolatedEnabled && intent.IsolatedEnabled && text.IsolatedEnabled && text == runtime &&
        apply.AdminUserId > 0 && apply.AdminUserId == intent.AdminUserId && intent.AdminUserId == text.AdminUserId;
    internal Task<StandaloneProviderAppliedResult?> ApplyAsync(StandaloneProviderTextPipeline.PreparedDurableConfirmation proof, CancellationToken ct)
        => IsEnabledFor(text)
            ? StandaloneWorkEndpoints.ApplyStandaloneProviderFirstAsync(apply, intent, text, http, db, mount, gate, isolatedHost, clock, proof, ct)
            : Task.FromResult<StandaloneProviderAppliedResult?>(null);
}

internal static partial class StandaloneWorkEndpoints
{
    private const string ProviderTextAction = "standalone_provider_text_v1";
    private sealed record ProviderTextSnapshot(int Version, string Kind, Guid OperationId, Guid RequestId, string Source,
        string ExternalId, long PriorItemRevision, StandaloneWorkResult Work, string? PriorOwnersJson, string? ResultOwnersJson,
        IReadOnlyList<string> ChangedFields, string PriorHistoryDigest, string ScopeDigest, string CandidateDigest, string SelectionDigest);
    private sealed record ProviderTextReceipt(long ItemId, long LibraryId, Guid OperationId, Guid RequestId, long PriorItemRevision,
        long ResultItemRevision, long HistoryRevision, long OwnershipRevision, long MembershipRevision, long PolicyRevision,
        string ScopeDigest, string CandidateDigest, string SelectionDigest, string SnapshotDigest);

    private static DateTimeOffset ProviderRecordedAt(TimeProvider clock)
    {
        // Common UTC microsecond precision for durable cross-provider evidence;
        // do not relax the exact comparison of any stored receipt or result.
        var now = clock.GetUtcNow().ToUniversalTime();
        return new(now.UtcTicks - now.UtcTicks % 10, TimeSpan.Zero);
    }

    private static bool MatchesIntent(StandaloneProviderTextEvent? row, StandaloneProviderIntentBinding binding)
    {
        var stamp = binding.Authority;
        return row != null && StandaloneProviderTextEventRules.Valid(row) && row.Phase == 1 &&
            row.OperationId == binding.OperationId && row.RequestId == binding.RequestId &&
            row.ActorId == stamp.ActorId && row.LibraryId == binding.Request.LibraryId && row.ItemId == binding.Request.ItemId &&
            row.ExpectedItemRevision == binding.Request.ItemRevision && row.ExpectedHistoryRevision == stamp.Current.HistoryRevision &&
            row.SourceAlias == binding.Request.Source && row.ScopeDigest == ManualDigest(stamp) &&
            row.CandidateDigest == binding.CandidateDigest && row.SelectionDigest == ManualDigest(binding.OrderedFields);
    }

    // Post-write verification under the same row fences. A1.1's strict
    // all-manual capture must now reject the provider revision, not be loosened.
    // Check the unchanged authorization scope and exact new row; this is not
    // a general mixed-history verifier or a read/grant permission.
    private static async Task<bool> ProviderPostWriteScopeAsync(HttpContext http, OpenListDbContext db, MountService mount,
        IOperationMaintenanceGate gate, Func<StandaloneProviderHostStamp?> isolatedHost, StandaloneProviderAuthorityStamp expected,
        StandaloneWorkResult result, string? ownersJson, CancellationToken ct)
    {
        if (!TryRestoreGeneration(http, gate, out var generation) || generation != expected.RestoreGeneration ||
            (await ManualAdminAsync(http, db))?.Proof != expected.Auth ||
            await LibraryAsync(db, expected.ActorId, result.LibraryId, ct) != expected.Current.Library ||
            isolatedHost() != expected.Host) return false;
        var profile = await db.Set<LibraryProfile>().AsNoTracking().SingleOrDefaultAsync(p => p.LibraryId == result.LibraryId, ct);
        var policy = await db.Set<PrimaryMetadataPolicy>().AsNoTracking().SingleOrDefaultAsync(p => p.LibraryId == result.LibraryId, ct);
        if (profile is not { Offline: false, Revision: > 0 } || ManualDigest(profile) != expected.ProfileDigest ||
            policy == null || ManualDigest(policy) != expected.Current.PolicyDigest) return false;
        var owner = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleOrDefaultAsync(o => o.ItemId == result.ItemId, ct);
        var member = await db.Set<MediaLibraryItemLink>().AsNoTracking().SingleOrDefaultAsync(m => m.ItemId == result.ItemId && m.LibraryId == result.LibraryId, ct);
        if (owner == null || owner.Archived || owner.PrimaryLibraryId != result.LibraryId || owner.Revision != expected.Current.OwnerRevision ||
            member == null || member.Status != "included" || member.Revision != expected.Current.MembershipRevision) return false;
        var item = await VisibleAdminWorks(db, result.LibraryId).SingleOrDefaultAsync(i => i.Id == result.ItemId &&
            i.Status == MediaItemStatus.Ignored && !i.Folded, ct);
        if (item == null || Result(item) != result || item.FieldOwnersJson != ownersJson ||
            item.MetadataProvider != null || item.TmdbId != null || item.Code != null || item.PosterPath != null || item.BackdropPath != null ||
            await db.Set<WorkMetadataAsset>().AnyAsync(x => x.ItemId == result.ItemId, ct) ||
            await db.Set<WorkMetadataOperation>().AnyAsync(x => x.ItemId == result.ItemId, ct) ||
            await db.Set<WorkMetadataSyncTarget>().AnyAsync(x => x.ItemId == result.ItemId, ct) ||
            await db.Set<WorkMetadataSyncReceipt>().AnyAsync(x => x.ItemId == result.ItemId, ct)) return false;
        var path = await db.MediaLibraries.AsNoTracking().Where(l => l.Id == result.LibraryId).Select(l => l.Path).SingleOrDefaultAsync(ct);
        if (path == null || !(await MediaRootReadScope.CaptureAsync(db, mount, ct)).AllowsOwnedMetadata(result.LibraryId, path)) return false;
        var catalog = await MediaRootMountCatalog.LoadAsync(db, ct);
        if (catalog.DisabledBoundary(path) != null) return false;
        var root = mount.CaptureScope(path, catalog.Enabled);
        return root.State == MountScopeStates.Ok && root.ConfigurationDigest == expected.RootConfigurationDigest &&
            root.RuntimeDigest == expected.RootRuntimeDigest &&
            TryRestoreGeneration(http, gate, out var currentGeneration) && currentGeneration == generation;
    }

    internal static async Task<StandaloneProviderAppliedResult?> ApplyStandaloneProviderFirstAsync(
        StandaloneProviderApplyRuntime apply, StandaloneProviderIntentRuntime intent, StandaloneProviderTextRuntime text,
        HttpContext http, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate,
        Func<StandaloneProviderHostStamp?> isolatedHost, TimeProvider clock,
        StandaloneProviderTextPipeline.PreparedDurableConfirmation proof, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!apply.IsolatedEnabled || !intent.IsolatedEnabled || !text.IsolatedEnabled || apply.AdminUserId <= 0 ||
            apply.AdminUserId != intent.AdminUserId || apply.AdminUserId != text.AdminUserId ||
            !proof.TryConsumeForApply(clock)) return null;
        var binding = proof.Binding;
        var request = binding.Request;
        var expected = binding.Authority;
        if (expected.ActorId != apply.AdminUserId || expected.Current.Library.ProfileRevision is not > 0 ||
            request.ItemRevision == long.MaxValue || expected.Current.HistoryRevision == long.MaxValue) return null;
        var fresh = proof.Fresh;
        // Recompute from the actual fresh detail held by the private proof,
        // not a caller-authored proposal/snapshot or an on-disk candidate.
        var plan = ConfirmStandaloneProviderFields(proof.Preview, expected.Current, expected.Policy.ToPolicy(),
            new MediaMetadata { Id = fresh.Id, Title = fresh.Title, OriginalTitle = fresh.OriginalTitle, Year = fresh.Year, Overview = fresh.Overview },
            binding.OrderedFields);
        if (plan == null || plan.CandidateDigest != binding.CandidateDigest || plan.Fields != proof.Proposal.Fields ||
            plan.Source != proof.Proposal.Source || plan.ExternalId != proof.Proposal.ExternalId ||
            !plan.ChangedFields.SequenceEqual(binding.OrderedFields, StringComparer.Ordinal) ||
            !plan.ChangedFields.SequenceEqual(proof.Proposal.ChangedFields, StringComparer.Ordinal)) return null;

        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var libraryLease = roots == null ? null : MediaLibraryLease.TryAcquire(db, request.LibraryId);
        if (libraryLease == null) return null;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            if (await CaptureStandaloneProviderAuthorityHeldAsync(text, http, db, mount, gate, isolatedHost, request, ct) != expected ||
                !await FenceStandaloneProviderAuthorityAsync(db, request, expected, ct) ||
                await CaptureStandaloneProviderAuthorityHeldAsync(text, http, db, mount, gate, isolatedHost, request, ct) != expected) return null;
            var pending = await db.Set<StandaloneProviderTextEvent>().AsNoTracking()
                .SingleOrDefaultAsync(e => e.OperationId == binding.OperationId && e.Phase == 1, ct);
            if (!MatchesIntent(pending, binding) ||
                await db.Set<StandaloneProviderTextEvent>().AnyAsync(e => e.OperationId == binding.OperationId && e.Phase == 2, ct) ||
                await db.Set<ResourceGraphReceipt>().AnyAsync(r => r.RequestId == binding.RequestId, ct)) return null;
            var item = await db.MediaItems.IgnoreQueryFilters().SingleAsync(i => i.Id == request.ItemId &&
                i.LibraryId == request.LibraryId && i.WorkOrigin == MediaWorkOrigin.Standalone && i.DirectoryPath == null, ct);
            if (Result(item) != expected.Current.Work || item.FieldOwnersJson != expected.Current.FieldOwnersJson) return null;
            var owners = ManualOwners(item.FieldOwnersJson);
            if (owners == null) return null;
            var priorOwners = item.FieldOwnersJson;
            var ownerLabel = "standalone-provider:" + request.Source;
            // The first A2.1b application can only fill previously empty,
            // wholly unowned values. Existing provider/manual fields are never
            // refreshed or erased, and unselected fields remain exact.
            foreach (var f in plan.ChangedFields)
            {
                if (owners.ContainsKey(f)) return null;
                switch (f)
                {
                    case "original_title" when item.OriginalTitle == null && plan.Fields.OriginalTitle != null:
                        item.OriginalTitle = plan.Fields.OriginalTitle; break;
                    case "year" when item.Year == null && plan.Fields.Year != null:
                        item.Year = plan.Fields.Year; break;
                    case "overview" when item.Overview == null && plan.Fields.Overview != null:
                        item.Overview = plan.Fields.Overview; break;
                    default: return null;
                }
                owners[f] = ownerLabel;
            }
            item.FieldOwnersJson = MediaFieldOwners.Serialize(owners);
            item.Revision++;
            var recorded = ProviderRecordedAt(clock);
            if (recorded < pending!.RecordedAt) return null;
            item.UpdatedAt = recorded;
            var result = Result(item);
            if (result.Title != expected.Current.Work.Title || result.Type != expected.Current.Work.Type ||
                result.CreatedAt != expected.Current.Work.CreatedAt) return null;
            var historyRevision = expected.Current.HistoryRevision + 1;
            var snapshot = new ProviderTextSnapshot(1, ProviderTextAction, binding.OperationId, binding.RequestId, request.Source,
                plan.ExternalId, request.ItemRevision, result, priorOwners, item.FieldOwnersJson, plan.ChangedFields,
                expected.HistoryDigest, pending.ScopeDigest, pending.CandidateDigest, pending.SelectionDigest);
            var snapshotJson = JsonSerializer.Serialize(snapshot);
            if (snapshotJson.Length > 8192) return null;
            var snapshotDigest = ManualDigest(snapshotJson);
            var history = new WorkMetadataRevision { ItemId = item.Id, LibraryId = item.LibraryId, Revision = historyRevision,
                AuthorityRevision = expected.Current.OwnerRevision, PolicyRevision = expected.Current.PolicyRevision,
                Provider = ProviderTextAction, ExternalId = ProviderTextAction + ":" + binding.OperationId.ToString("N"),
                MetadataJson = snapshotJson, CreatedAt = recorded };
            var receipt = new ProviderTextReceipt(item.Id, item.LibraryId, binding.OperationId, binding.RequestId,
                request.ItemRevision, result.Revision, historyRevision, expected.Current.OwnerRevision, expected.Current.MembershipRevision,
                expected.Current.PolicyRevision, pending.ScopeDigest, pending.CandidateDigest, pending.SelectionDigest, snapshotDigest);
            var receiptBinding = new GraphReceiptBinding(binding.OperationId, expected.Auth.TokenDigest, expected.Auth.ActorDigest,
                ProviderTextAction, item.Id);
            var receiptJson = JsonSerializer.Serialize(new GraphReceiptEnvelope<ProviderTextReceipt>(receiptBinding, receipt));
            if (receiptJson.Length > 8192) return null;
            var graphReceipt = new ResourceGraphReceipt { RequestId = binding.RequestId, ActorId = expected.ActorId,
                Fingerprint = ManualDigest(new { receiptBinding, receipt, priorHistory = expected.HistoryDigest }),
                ResultJson = receiptJson, RecordedAt = recorded };
            var terminal = new StandaloneProviderTextEvent
            {
                OperationId = pending.OperationId, RequestId = pending.RequestId, Phase = 2, ActorId = pending.ActorId,
                LibraryId = pending.LibraryId, ItemId = pending.ItemId, Version = pending.Version,
                ExpectedItemRevision = pending.ExpectedItemRevision, ExpectedHistoryRevision = pending.ExpectedHistoryRevision,
                SourceAlias = pending.SourceAlias, ScopeDigest = pending.ScopeDigest, CandidateDigest = pending.CandidateDigest,
                SelectionDigest = pending.SelectionDigest, Status = "applied", ResultItemRevision = result.Revision,
                ResultHistoryRevision = historyRevision, SnapshotDigest = snapshotDigest, RecordedAt = recorded
            };
            if (!StandaloneProviderTextEventRules.MatchingTerminal(pending, terminal)) return null;
            db.Add(history); db.Add(graphReceipt); db.Add(terminal);
            await db.SaveChangesAsync(ct);
            // Read actual persisted values before commit. All four writes remain
            // transaction-local; no provider or asset call is possible here.
            var savedHistory = await db.Set<WorkMetadataRevision>().AsNoTracking().SingleOrDefaultAsync(r => r.ItemId == item.Id && r.Revision == historyRevision, ct);
            var savedReceipt = await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r => r.RequestId == binding.RequestId, ct);
            var savedTerminal = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().SingleOrDefaultAsync(e => e.OperationId == binding.OperationId && e.Phase == 2, ct);
            if (savedHistory == null || savedHistory.MetadataJson != snapshotJson || savedHistory.Provider != ProviderTextAction ||
                savedHistory.ExternalId != history.ExternalId || savedHistory.LibraryId != item.LibraryId ||
                savedHistory.AuthorityRevision != history.AuthorityRevision || savedHistory.PolicyRevision != history.PolicyRevision ||
                savedHistory.CreatedAt != recorded || savedReceipt == null || savedReceipt.ActorId != expected.ActorId ||
                savedReceipt.Fingerprint != graphReceipt.Fingerprint || savedReceipt.ResultJson != receiptJson || savedReceipt.RecordedAt != recorded ||
                savedTerminal == null || !StandaloneProviderTextEventRules.MatchingTerminal(pending, savedTerminal) ||
                savedTerminal.Status != "applied" || savedTerminal.SnapshotDigest != snapshotDigest ||
                savedTerminal.ResultItemRevision != result.Revision || savedTerminal.ResultHistoryRevision != historyRevision ||
                savedTerminal.RecordedAt != recorded ||
                !await ProviderPostWriteScopeAsync(http, db, mount, gate, isolatedHost, expected, result, item.FieldOwnersJson, ct)) return null;
            if (!proof.IsAlive(clock)) return null;
            await tx.CommitAsync(ct);
            return new(result, historyRevision, plan.ChangedFields);
        }
        catch (Exception e) when (e is System.Data.Common.DbException or DbUpdateException or InvalidOperationException or JsonException)
        {
            // If commit outcome is unknown, do not automatically repeat the
            // operation. The prior pending event and any durable successful
            // terminal/receipt remain authoritative evidence for later review.
            return null;
        }
        finally { db.ChangeTracker.Clear(); }
    }
}