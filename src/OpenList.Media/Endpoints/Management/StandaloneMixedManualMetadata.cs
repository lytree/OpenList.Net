using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// P4b: internal, independently gated mixed human edits, not production
// registration, provider dispatch, a reader grant or a poster operation.
internal sealed record StandaloneMixedManualRuntime(bool IsolatedEnabled = false, long AdminUserId = 0);
internal sealed record StandaloneMixedManualInput(long ExpectedRevision, string? Title, string? OriginalTitle, int? Year,
    string? Overview, IReadOnlyList<string>? ChangedFields);
internal sealed record StandaloneMixedManualStamp(long ActorId, ContentPlaybackAuthProof Auth, StandaloneLibrarySnapshot Library,
    StandaloneWorkResult Work, string? OwnersJson, long OwnerRevision, long MembershipRevision, long PolicyRevision,
    long HistoryRevision, DateTimeOffset LastRecordedAt, string HistoryDigest, string PolicyDigest, string ProfileDigest,
    string RootConfigurationDigest, string RootRuntimeDigest, Guid RestoreGeneration);
internal sealed record StandaloneMixedManualPreview(Guid PreviewId, StandaloneWorkResult Current, StandaloneWorkInput Proposed,
    IReadOnlyList<string> ChangedFields, DateTimeOffset ExpiresAt);
internal sealed record StandaloneMixedManualResult(StandaloneWorkResult Work, long HistoryRevision, IReadOnlyList<string> ChangedFields,
    bool Replayed = false);
internal sealed record StandaloneMixedManualApplied(StandaloneMixedManualStamp After, Guid RequestId, string RowDigest, string ReceiptDigest);
internal sealed class StandaloneMixedManualPlan(StandaloneMixedManualStamp before, StandaloneWorkInput proposed,
    string[] fields, TimeProvider clock, DateTimeOffset expiresAt, long startStamp)
{
    private readonly object sync = new();
    private Guid attemptedRequest;
    private StandaloneMixedManualApplied? applied;
    internal StandaloneMixedManualStamp Before { get; } = before;
    internal StandaloneWorkInput Proposed { get; } = proposed;
    internal string[] Fields { get; } = fields;
    internal DateTimeOffset ExpiresAt { get; } = expiresAt;
    internal bool Alive(TimeProvider current) => ReferenceEquals(clock, current) &&
        current.GetUtcNow() < ExpiresAt && current.GetTimestamp() >= startStamp &&
        current.GetElapsedTime(startStamp) < TimeSpan.FromMinutes(5);
    // Same request after an attempted write is readback-only. No retry may
    // execute a second mutation, even after an unknown commit outcome.
    internal int Begin(Guid id)
    {
        lock (sync)
        {
            if (attemptedRequest == id) return 2;
            if (attemptedRequest != Guid.Empty || id == Guid.Empty) return 0;
            attemptedRequest = id;
            return 1;
        }
    }
    internal void RecordApplied(StandaloneMixedManualApplied value)
    {
        lock (sync)
        {
            if (attemptedRequest != value.RequestId || applied != null) throw new InvalidOperationException("Mixed manual plan already bound.");
            applied = value;
        }
    }
    internal StandaloneMixedManualApplied? ReadApplied(Guid id)
    {
        lock (sync) return attemptedRequest == id ? applied : null;
    }
}
internal sealed class StandaloneMixedManualPlanStore : IDisposable
{
    private readonly MemoryCache plans = new(new MemoryCacheOptions { SizeLimit = 64 });
    internal void Set(Guid id, StandaloneMixedManualPlan plan) => plans.Set(id, plan,
        new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(5)));
    internal StandaloneMixedManualPlan? Get(Guid id) => plans.Get<StandaloneMixedManualPlan>(id);
    public void Dispose() => plans.Dispose();
}

internal static partial class StandaloneWorkEndpoints
{
    private const string MixedManualAction = "standalone_provider_manual_v1";
    private sealed record MixedManualSnapshot(int Version, string Kind, Guid RequestId, long PriorItemRevision,
        StandaloneWorkResult Work, string? PriorOwnersJson, string? ResultOwnersJson, IReadOnlyList<string> ChangedFields,
        string PriorHistoryDigest, string ScopeDigest);
    private sealed record MixedManualReceipt(long ItemId, long LibraryId, Guid RequestId, long PriorItemRevision,
        long ResultItemRevision, long HistoryRevision, long OwnershipRevision, long MembershipRevision, long PolicyRevision,
        string ScopeDigest, string SnapshotDigest);

    private static async Task<StandaloneMixedManualStamp?> CaptureMixedManualHeldAsync(StandaloneMixedManualRuntime runtime,
        HttpContext http, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate,
        long libraryId, long itemId, CancellationToken ct)
    {
        if (!runtime.IsolatedEnabled || runtime.AdminUserId <= 0 || libraryId <= 0 || itemId <= 0 ||
            !TryRestoreGeneration(http, gate, out var generation)) return null;
        var auth = await ManualAdminAsync(http, db);
        if (auth == null || auth.Value.Actor.Id != runtime.AdminUserId) return null;
        var actor = auth.Value.Actor.Id;
        var library = await LibraryAsync(db, actor, libraryId, ct);
        if (library == null || !MediaRootPath.HasValidIdentity(library.RootIdentity, library.RootVersion)) return null;
        var path = await db.MediaLibraries.AsNoTracking().Where(l => l.Id == libraryId).Select(l => l.Path).SingleOrDefaultAsync(ct);
        if (path == null || !MediaScanRootPlan.IsCanonicalPath(path) ||
            !(await MediaRootReadScope.CaptureAsync(db, mount, ct)).AllowsOwnedMetadata(libraryId, path)) return null;
        var catalog = await MediaRootMountCatalog.LoadAsync(db, ct);
        if (catalog.DisabledBoundary(path) != null) return null;
        var root = mount.CaptureScope(path, catalog.Enabled);
        if (root.State != MountScopeStates.Ok || !ProviderDigest(root.ConfigurationDigest) || !ProviderDigest(root.RuntimeDigest)) return null;
        var profile = await db.Set<LibraryProfile>().AsNoTracking().SingleOrDefaultAsync(p => p.LibraryId == libraryId, ct);
        var policy = await db.Set<PrimaryMetadataPolicy>().AsNoTracking().SingleOrDefaultAsync(p => p.LibraryId == libraryId, ct);
        if (profile is not { Offline: false, Revision: > 0 } || profile.Revision != library.ProfileRevision ||
            policy is not { Revision: > 0 }) return null;
        var item = await VisibleAdminWorks(db, libraryId).SingleOrDefaultAsync(i => i.Id == itemId &&
            i.Revision >= 2 && i.Revision <= PosterChainLimit && i.Status == MediaItemStatus.Ignored && !i.Folded, ct);
        if (item == null || !Compatible(library.Type, item.Type) ||
            await db.Set<StandalonePosterEvent>().AnyAsync(x => x.ItemId == itemId, ct) ||
            await db.Set<StandalonePosterObject>().AnyAsync(x => x.ItemId == itemId, ct) ||
            await db.Set<WorkMetadataAsset>().AnyAsync(x => x.ItemId == itemId, ct) ||
            await db.Set<WorkMetadataOperation>().AnyAsync(x => x.ItemId == itemId, ct) ||
            await db.Set<WorkMetadataSyncTarget>().AnyAsync(x => x.ItemId == itemId, ct) ||
            await db.Set<WorkMetadataSyncReceipt>().AnyAsync(x => x.ItemId == itemId, ct)) return null;
        var owner = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleOrDefaultAsync(o => o.ItemId == itemId, ct);
        var members = await db.Set<MediaLibraryItemLink>().AsNoTracking().Where(m => m.ItemId == itemId).Take(2).ToListAsync(ct);
        if (owner == null || owner.Archived || owner.PrimaryLibraryId != libraryId || owner.Revision <= 0 ||
            members.Count != 1 || members[0].LibraryId != libraryId || members[0].Status != "included" || members[0].Revision <= 0) return null;
        var member = members[0];
        var history = await db.Set<WorkMetadataRevision>().AsNoTracking().Where(r => r.ItemId == itemId)
            .OrderBy(r => r.Revision).Take(PosterChainLimit + 1).ToListAsync(ct);
        var events = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().Where(e => e.ItemId == itemId)
            .OrderBy(e => e.Phase).Take(3).ToListAsync(ct);
        var receipts = await PosterReceiptsAsync(db, itemId, ct); // Shared bounded, canonical historical inventory only.
        if (receipts == null || events.Count != 2 || events[1].Status != "applied" ||
            history.Count(r => r.Provider == ProviderTextAction) != 1) return null;
        var chain = StandaloneProviderHistoryValidation.CompletedMixedHistoryDigest(item, actor, history, receipts, events);
        if (chain == null || !history.Any()) return null;
        var last = history[^1];
        if (last.AuthorityRevision != owner.Revision || last.PolicyRevision != policy.Revision) return null;
        // The new subset still requires the actual first/sole provider and
        // all subsequent typed mixed-manual rows. The last receipt must bind
        // the current owner/member/policy revision, not just the current data.
        long memberRevision;
        if (last.Provider == ProviderTextAction)
        {
            if (!StandaloneProviderHistoryValidation.VerifyFirstApplication(item, actor, history, receipts, events)) return null;
            var graph = receipts.Single(r => r.RequestId == events[1].RequestId);
            var envelope = JsonSerializer.Deserialize<GraphReceiptEnvelope<ProviderTextReceipt>>(graph.ResultJson);
            if (envelope is not { Result: not null }) return null;
            memberRevision = envelope.Result.MembershipRevision;
        }
        else if (last.Provider == MixedManualAction)
        {
            var snapshot = JsonSerializer.Deserialize<MixedManualSnapshot>(last.MetadataJson);
            if (snapshot == null) return null;
            var graph = receipts.Single(r => r.RequestId == snapshot.RequestId);
            var envelope = JsonSerializer.Deserialize<GraphReceiptEnvelope<MixedManualReceipt>>(graph.ResultJson);
            if (envelope is not { Result: not null }) return null;
            memberRevision = envelope.Result.MembershipRevision;
        }
        else return null;
        if (memberRevision != member.Revision ||
            (await ManualAdminAsync(http, db))?.Proof != auth.Value.Proof ||
            !TryRestoreGeneration(http, gate, out var finalGeneration) || finalGeneration != generation) return null;
        return new(actor, auth.Value.Proof, library, Result(item), item.FieldOwnersJson, owner.Revision, member.Revision,
            policy.Revision, last.Revision, last.CreatedAt, chain, ManualDigest(policy), ManualDigest(profile),
            root.ConfigurationDigest!, root.RuntimeDigest!, generation);
    }

    private static async Task<StandaloneMixedManualStamp?> CaptureMixedManualStableHeldAsync(StandaloneMixedManualRuntime runtime,
        HttpContext http, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate,
        long libraryId, long itemId, CancellationToken ct)
    {
        var first = await CaptureMixedManualHeldAsync(runtime, http, db, mount, gate, libraryId, itemId, ct);
        return first != null && await CaptureMixedManualHeldAsync(runtime, http, db, mount, gate, libraryId, itemId, ct) == first ? first : null;
    }

    private static string[] MixedManualChanges(StandaloneWorkResult current, StandaloneWorkInput input)
    {
        var result = new List<string>();
        if (current.Title != input.Title) result.Add("title");
        if (current.OriginalTitle != input.OriginalTitle) result.Add("original_title");
        if (current.Year != input.Year) result.Add("year");
        if (current.Overview != input.Overview) result.Add("overview");
        return result.ToArray();
    }

    internal static async Task<StandaloneMixedManualPreview?> PreviewMixedManualIsolatedAsync(StandaloneMixedManualRuntime runtime,
        HttpContext http, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate, StandaloneMixedManualPlanStore plans,
        TimeProvider clock, long libraryId, long itemId, StandaloneMixedManualInput input, CancellationToken ct = default)
    {
        if (!runtime.IsolatedEnabled || input.ExpectedRevision is < 2 or >= PosterChainLimit) return null;
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var libraryLease = roots == null ? null : MediaLibraryLease.TryAcquire(db, libraryId);
        if (libraryLease == null) return null;
        var stamp = await CaptureMixedManualStableHeldAsync(runtime, http, db, mount, gate, libraryId, itemId, ct);
        if (stamp == null || stamp.Work.Revision != input.ExpectedRevision) return null;
        var proposed = Normalize(new(input.Title, stamp.Work.Type, input.OriginalTitle, input.Year, input.Overview));
        if (proposed == null) return null;
        var changed = MixedManualChanges(stamp.Work, proposed);
        if (changed.Length == 0 || input.ChangedFields == null || !input.ChangedFields.SequenceEqual(changed, StringComparer.Ordinal)) return null;
        var id = Guid.NewGuid();
        var expiry = clock.GetUtcNow().Add(Lifetime);
        plans.Set(id, new(stamp, proposed, changed, clock, expiry, clock.GetTimestamp()));
        return new(id, stamp.Work, proposed, Array.AsReadOnly(changed), expiry);
    }

    private static async Task<bool> FenceMixedManualAsync(OpenListDbContext db, StandaloneMixedManualStamp expected, CancellationToken ct)
    {
        var id = expected.Work.ItemId;
        var library = expected.Library.Id;
        return await db.Set<MediaWorkOwnership>().Where(o => o.ItemId == id && o.PrimaryLibraryId == library &&
                o.Revision == expected.OwnerRevision && !o.Archived).ExecuteUpdateAsync(s => s.SetProperty(o => o.Revision, o => o.Revision), ct) == 1 &&
            await db.Set<MediaLibraryItemLink>().Where(m => m.ItemId == id && m.LibraryId == library &&
                m.Revision == expected.MembershipRevision && m.Status == "included").ExecuteUpdateAsync(s => s.SetProperty(m => m.Revision, m => m.Revision), ct) == 1 &&
            await db.Set<PrimaryMetadataPolicy>().Where(p => p.LibraryId == library && p.Revision == expected.PolicyRevision)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Revision, p => p.Revision), ct) == 1 &&
            await db.Set<LibraryProfile>().Where(p => p.LibraryId == library && !p.Offline && p.Revision == expected.Library.ProfileRevision)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Revision, p => p.Revision), ct) == 1 &&
            await db.MediaLibraries.Where(l => l.Id == library && l.Private && l.CreatedBy == expected.ActorId &&
                l.RootIdentity == expected.Library.RootIdentity && l.RootVersion == expected.Library.RootVersion && l.UpdatedAt == expected.Library.UpdatedAt)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.RootVersion, l => l.RootVersion), ct) == 1 &&
            await VisibleAdminWorks(db, library).Where(i => i.Id == id && i.Revision == expected.Work.Revision)
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.Revision, i => i.Revision), ct) == 1;
    }

    private static async Task<bool> MixedManualIdsAvailableAsync(OpenListDbContext db, Guid preview, Guid request, CancellationToken ct)
    {
        if (preview == request ||
            await db.Set<ResourceGraphReceipt>().AnyAsync(r => r.RequestId == request || r.RequestId == preview, ct) ||
            await db.Set<StandaloneProviderTextEvent>().AnyAsync(e => e.OperationId == preview || e.OperationId == request ||
                e.RequestId == preview || e.RequestId == request, ct) ||
            await db.Set<StandalonePosterEvent>().AnyAsync(e => e.OperationId == preview || e.OperationId == request ||
                e.RequestId == preview || e.RequestId == request, ct)) return false;
        // All graph preview IDs are checked by JSON property rather than
        // substring matches that could miss escaped or alternate encoding.
        var query = db.Set<ResourceGraphReceipt>().AsNoTracking();
        if (await query.AnyAsync(r => r.ResultJson.Length > 8192, ct)) return false;
        var rows = await query.Take(PosterReceiptInventoryLimit + 1).Select(r => r.ResultJson).ToListAsync(ct);
        if (rows.Count > PosterReceiptInventoryLimit) return false;
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var json = JsonDocument.Parse(row);
                if (json.RootElement.ValueKind == JsonValueKind.Object &&
                    json.RootElement.TryGetProperty("Binding", out var binding) && binding.ValueKind == JsonValueKind.Object &&
                    binding.TryGetProperty("PreviewId", out var value) && value.ValueKind == JsonValueKind.String &&
                    value.TryGetGuid(out var id) && (id == request || id == preview)) return false;
            }
            catch (JsonException)
            {
                if (row.Contains(Operation, StringComparison.Ordinal) || row.Contains(ManualAction, StringComparison.Ordinal) ||
                    row.Contains("standalone_provider", StringComparison.Ordinal)) return false;
            }
        }
        return true;
    }

    private static bool SameMixedManualAfter(StandaloneMixedManualStamp before, StandaloneMixedManualStamp? after,
        StandaloneWorkResult result, string? owners, DateTimeOffset time)
        => after != null && after == (before with { Work = result, OwnersJson = owners, HistoryRevision = before.HistoryRevision + 1,
            LastRecordedAt = time, HistoryDigest = after.HistoryDigest });

    private static async Task<bool> ReadMixedManualAppliedAsync(OpenListDbContext db, StandaloneMixedManualApplied applied, CancellationToken ct)
    {
        var savedRow = await db.Set<WorkMetadataRevision>().AsNoTracking().SingleOrDefaultAsync(r =>
            r.ItemId == applied.After.Work.ItemId && r.Revision == applied.After.HistoryRevision, ct);
        var savedReceipt = await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r => r.RequestId == applied.RequestId, ct);
        return savedRow != null && savedReceipt != null && ManualDigest(savedRow) == applied.RowDigest &&
            ManualDigest(savedReceipt) == applied.ReceiptDigest;
    }

    internal static async Task<StandaloneMixedManualResult?> ConfirmMixedManualIsolatedAsync(StandaloneMixedManualRuntime runtime,
        HttpContext http, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate, StandaloneMixedManualPlanStore plans,
        TimeProvider clock, long libraryId, long itemId, StandaloneWorkConfirm input, CancellationToken ct = default)
    {
        if (!runtime.IsolatedEnabled || input.PreviewId == Guid.Empty || input.RequestId == Guid.Empty) return null;
        var plan = plans.Get(input.PreviewId);
        if (plan == null || !plan.Alive(clock) || plan.Before.Work.ItemId != itemId || plan.Before.Library.Id != libraryId) return null;
        var before = plan.Before;
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var libraryLease = roots == null ? null : MediaLibraryLease.TryAcquire(db, libraryId);
        if (libraryLease == null) return null;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var current = await CaptureMixedManualStableHeldAsync(runtime, http, db, mount, gate, libraryId, itemId, ct);
            if (current == null || current.Auth != before.Auth || current.RestoreGeneration != before.RestoreGeneration ||
                !plan.Alive(clock)) return null;
            var attempted = plan.Begin(input.RequestId);
            if (attempted == 2)
            {
                var applied = plan.ReadApplied(input.RequestId);
                if (applied == null || current != applied.After || !await ReadMixedManualAppliedAsync(db, applied, ct) ||
                    await CaptureMixedManualStableHeldAsync(runtime, http, db, mount, gate, libraryId, itemId, ct) != applied.After ||
                    !plan.Alive(clock)) return null;
                // No reapplication even if the previous commit outcome was unknown.
                return new(applied.After.Work, applied.After.HistoryRevision, Array.AsReadOnly(plan.Fields), Replayed: true);
            }
            if (attempted != 1 || current != before || !await FenceMixedManualAsync(db, before, ct) ||
                await CaptureMixedManualStableHeldAsync(runtime, http, db, mount, gate, libraryId, itemId, ct) != before ||
                !await MixedManualIdsAvailableAsync(db, input.PreviewId, input.RequestId, ct)) return null;
            var item = await db.MediaItems.IgnoreQueryFilters().SingleAsync(i => i.Id == itemId && i.LibraryId == libraryId &&
                i.WorkOrigin == MediaWorkOrigin.Standalone && i.DirectoryPath == null, ct);
            if (Result(item) != before.Work || item.FieldOwnersJson != before.OwnersJson ||
                !MixedManualChanges(before.Work, plan.Proposed).SequenceEqual(plan.Fields, StringComparer.Ordinal)) return null;
            var recorded = ProviderRecordedAt(clock);
            if (recorded < before.LastRecordedAt) return null;
            var owners = new Dictionary<string, string>(MediaFieldOwners.Parse(item.FieldOwnersJson), StringComparer.Ordinal);
            var proposed = plan.Proposed;
            foreach (var f in plan.Fields)
            {
                switch (f)
                {
                    case "title": item.Title = proposed.Title!; break;
                    case "original_title": item.OriginalTitle = proposed.OriginalTitle; break;
                    case "year": item.Year = proposed.Year; break;
                    case "overview": item.Overview = proposed.Overview; break;
                    default: return null;
                }
                owners[f] = MediaFieldOwners.Manual;
            }
            item.FieldOwnersJson = MediaFieldOwners.Serialize(owners);
            item.Revision++;
            item.UpdatedAt = recorded;
            var result = Result(item);
            var priorHistory = before.HistoryDigest;
            var scopeDigest = ManualDigest(before);
            var snapshot = new MixedManualSnapshot(1, MixedManualAction, input.RequestId, before.Work.Revision, result,
                before.OwnersJson, item.FieldOwnersJson, plan.Fields, priorHistory, scopeDigest);
            var snapshotJson = JsonSerializer.Serialize(snapshot);
            if (snapshotJson.Length > 8192) return null;
            var historyRevision = before.HistoryRevision + 1;
            var row = new WorkMetadataRevision { ItemId = itemId, LibraryId = libraryId, Revision = historyRevision,
                AuthorityRevision = before.OwnerRevision, PolicyRevision = before.PolicyRevision, Provider = MixedManualAction,
                ExternalId = MixedManualAction + ":" + input.RequestId.ToString("N"), MetadataJson = snapshotJson, CreatedAt = recorded };
            var receiptBinding = new GraphReceiptBinding(input.PreviewId, before.Auth.TokenDigest, before.Auth.ActorDigest, MixedManualAction, itemId);
            var receipt = new MixedManualReceipt(itemId, libraryId, input.RequestId, before.Work.Revision, result.Revision,
                historyRevision, before.OwnerRevision, before.MembershipRevision, before.PolicyRevision, scopeDigest, ManualDigest(snapshotJson));
            var receiptJson = JsonSerializer.Serialize(new GraphReceiptEnvelope<MixedManualReceipt>(receiptBinding, receipt));
            if (receiptJson.Length > 8192) return null;
            var graph = new ResourceGraphReceipt { RequestId = input.RequestId, ActorId = before.ActorId,
                Fingerprint = ManualDigest(new { receiptBinding, receipt, priorHistory }), ResultJson = receiptJson, RecordedAt = recorded };
            db.Add(row); db.Add(graph);
            await db.SaveChangesAsync(ct);
            var after = await CaptureMixedManualStableHeldAsync(runtime, http, db, mount, gate, libraryId, itemId, ct);
            if (!SameMixedManualAfter(before, after, result, item.FieldOwnersJson, recorded) || !plan.Alive(clock)) return null;
            var evidence = new StandaloneMixedManualApplied(after!, input.RequestId, ManualDigest(row), ManualDigest(graph));
            if (!await ReadMixedManualAppliedAsync(db, evidence, ct)) return null;
            plan.RecordApplied(evidence); // Only same live plan may later read an unknown successful commit.
            await tx.CommitAsync(ct);
            return new(result, historyRevision, Array.AsReadOnly(plan.Fields));
        }
        catch (Exception e) when (e is System.Data.Common.DbException or DbUpdateException or InvalidOperationException or JsonException)
        {
            return null;
        }
        finally { db.ChangeTracker.Clear(); }
    }
}
