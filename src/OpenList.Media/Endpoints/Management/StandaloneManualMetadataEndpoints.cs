using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

internal sealed record StandaloneManualInput(long ExpectedRevision, string? Title, string? OriginalTitle, int? Year, string? Overview);
internal sealed record StandaloneManualStamp(StandaloneLibrarySnapshot Library, StandaloneWorkResult Work, string? FieldOwnersJson,
    long OwnerRevision, long MembershipRevision, long PolicyRevision, string PolicyDigest, long HistoryRevision);
internal sealed record StandaloneManualPlan(StandaloneManualStamp Stamp, StandaloneWorkInput Proposed, long Actor,
    ContentPlaybackAuthProof Auth, DateTimeOffset ExpiresAt, long StartStamp);
internal sealed class StandaloneManualPlanStore : IDisposable
{
    private readonly MemoryCache plans = new(new MemoryCacheOptions { SizeLimit = 64 });
    internal void Set(Guid id, StandaloneManualPlan plan, TimeSpan ttl) => plans.Set(id, plan,
        new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(ttl));
    internal StandaloneManualPlan? Get(Guid id) => plans.Get<StandaloneManualPlan>(id);
    internal void Remove(Guid id) => plans.Remove(id);
    public void Dispose() => plans.Dispose();
}

internal static partial class StandaloneWorkEndpoints
{
    private const string ManualAction = "standalone_manual_metadata_v1";
    private static readonly string[] ManualFields = ["title", "original_title", "year", "overview"];
    private sealed record ManualSnapshot(string Kind, StandaloneWorkResult Work, string? FieldOwnersJson, long PriorItemRevision);
    private sealed record ManualReceipt(long ItemId, long LibraryId, long ItemRevision, long HistoryRevision, string SnapshotDigest,
        long OwnershipRevision, long MembershipRevision, long PolicyRevision, string LibraryDigest, string PolicyDigest);

    private static void MapStandaloneManualMetadata(RouteGroupBuilder group)
    {
        var edit = group.MapGroup("/libraries/{libraryId:long}/works/{itemId:long}/metadata");
        edit.MapPost("/preview", ManualPreviewAsync);
        edit.MapPost("/confirm", ManualConfirmAsync);
        edit.MapGet("/history", ManualHistoryAsync);
    }

    private static async Task<(User Actor, ContentPlaybackAuthProof Proof)?> ManualAdminAsync(HttpContext http, OpenListDbContext db)
        => http.RequestServices.GetRequiredService<PrimaryMetadataRuntime>().IsolatedEnabled ? await AdminAsync(http, db) : null;

    private static string ManualDigest<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private static Dictionary<string, string>? ManualOwners(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new(StringComparer.Ordinal);
        if (json.Length > 1024) return null;
        try
        {
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            return map != null && map.All(pair => ManualFields.Contains(pair.Key, StringComparer.Ordinal) && pair.Value == MediaFieldOwners.Manual)
                ? new(map, StringComparer.Ordinal) : null;
        }
        catch (JsonException) { return null; }
    }

    private static async Task<StandaloneManualStamp?> CaptureManualAsync(OpenListDbContext db, MountService mount,
        long admin, long libraryId, long itemId, CancellationToken ct)
    {
        var library = await LibraryAsync(db, admin, libraryId, ct);
        if (library == null || !MediaRootPath.HasValidIdentity(library.RootIdentity, library.RootVersion)) return null;
        var path = await db.MediaLibraries.AsNoTracking().Where(l => l.Id == libraryId).Select(l => l.Path).SingleOrDefaultAsync(ct);
        if (path == null || !MediaScanRootPlan.IsCanonicalPath(path) ||
            !(await MediaRootReadScope.CaptureAsync(db, mount, ct)).AllowsOwnedMetadata(libraryId, path)) return null;
        var item = await VisibleAdminWorks(db, libraryId).SingleOrDefaultAsync(i => i.Id == itemId &&
            i.Status == MediaItemStatus.Ignored && !i.Folded && i.Revision > 0 && i.Revision < long.MaxValue, ct);
        if (item == null || ManualOwners(item.FieldOwnersJson) == null ||
            !await StandaloneMetadataEndpoints.HasCreationEvidenceAsync(db, item, admin, ct)) return null;
        // Independent manual metadata is not a provider operation and may not
        // enqueue synchronization, update image paths or coexist with a source.
        if (await db.Set<WorkMetadataAsset>().AnyAsync(a => a.ItemId == itemId, ct) ||
            await db.Set<WorkMetadataSyncTarget>().AnyAsync(t => t.ItemId == itemId, ct) ||
            await db.Set<WorkMetadataOperation>().AnyAsync(o => o.ItemId == itemId, ct) ||
            await db.Set<WorkMetadataRevision>().AnyAsync(r => r.ItemId == itemId &&
                (r.LibraryId != libraryId || r.Provider != MediaFieldOwners.Manual || !r.ExternalId.StartsWith(ManualAction + ":")), ct) ||
            item.PosterPath != null || item.BackdropPath != null || item.MetadataProvider != null ||
            item.TmdbId != null || item.Code != null) return null;
        var owner = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleOrDefaultAsync(o => o.ItemId == itemId, ct);
        var member = await db.Set<MediaLibraryItemLink>().AsNoTracking().SingleOrDefaultAsync(m => m.LibraryId == libraryId && m.ItemId == itemId, ct);
        var policy = await db.Set<PrimaryMetadataPolicy>().AsNoTracking().SingleOrDefaultAsync(p => p.LibraryId == libraryId, ct);
        if (owner == null || owner.Archived || owner.PrimaryLibraryId != libraryId || owner.Revision <= 0 ||
            member == null || member.Status != "included" || member.Revision <= 0 ||
            policy != null && policy.Revision <= 0) return null;
        // No policy means no provider permission. Only the explicitly gated
        // manual operation is permitted, with a zero policy revision snapshot.
        var history = await db.Set<WorkMetadataRevision>().Where(r => r.ItemId == itemId).MaxAsync(r => (long?)r.Revision, ct) ?? 0;
        if (history < 0 || history == long.MaxValue) return null;
        return new(library, Result(item), item.FieldOwnersJson, owner.Revision, member.Revision, policy?.Revision ?? 0,
            ManualDigest(policy), history);
    }

    private static async Task<Resp<object>> ManualPreviewAsync(long libraryId, long itemId, StandaloneManualInput input,
        HttpContext http, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate, StandaloneManualPlanStore plans, TimeProvider clock)
    {
        NoCache(http);
        var auth = await ManualAdminAsync(http, db);
        if (auth == null) return Fail("standalone_manual_closed", 403);
        if (input.ExpectedRevision <= 0 || libraryId <= 0 || itemId <= 0) return Fail("standalone_metadata_invalid", 400);
        var ct = http.RequestAborted;
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var libraryLease = roots == null ? null : MediaLibraryLease.TryAcquire(db, libraryId);
        if (libraryLease == null) return Fail("standalone_busy", 503);
        var stamp = await CaptureManualAsync(db, mount, auth.Value.Actor.Id, libraryId, itemId, ct);
        if (stamp == null) return Fail("standalone_metadata_unavailable", 404);
        if (stamp.Work.Revision != input.ExpectedRevision) return Fail("standalone_scope_changed");
        var proposal = Normalize(new(input.Title, stamp.Work.Type, input.OriginalTitle, input.Year, input.Overview));
        if (proposal == null) return Fail("standalone_metadata_invalid", 400);
        if (proposal == new StandaloneWorkInput(stamp.Work.Title, stamp.Work.Type, stamp.Work.OriginalTitle, stamp.Work.Year, stamp.Work.Overview))
            return Fail("standalone_metadata_unchanged");
        if ((await ManualAdminAsync(http, db))?.Proof != auth.Value.Proof) return Fail("standalone_scope_changed");
        var id = Guid.NewGuid();
        var expires = clock.GetUtcNow().Add(Lifetime);
        plans.Set(id, new(stamp, proposal, auth.Value.Actor.Id, auth.Value.Proof, expires, clock.GetTimestamp()), Lifetime);
        return Ok(new { previewId = id, expiresAt = expires, current = stamp.Work, proposed = proposal, fileCount = 0, sourceGrant = false });
    }

    private static async Task<Resp<object>> ManualConfirmAsync(long libraryId, long itemId, StandaloneWorkConfirm input,
        HttpContext http, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate, StandaloneManualPlanStore plans, TimeProvider clock)
    {
        NoCache(http);
        var auth = await ManualAdminAsync(http, db);
        if (auth == null) return Fail("standalone_manual_closed", 403);
        if (input.PreviewId == Guid.Empty || input.RequestId == Guid.Empty || libraryId <= 0 || itemId <= 0)
            return Fail("standalone_metadata_invalid", 400);
        var actor = auth.Value.Actor.Id;
        var ct = http.RequestAborted;
        var binding = new GraphReceiptBinding(input.PreviewId, auth.Value.Proof.TokenDigest, auth.Value.Proof.ActorDigest, ManualAction, itemId);
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var libraryLease = roots == null ? null : MediaLibraryLease.TryAcquire(db, libraryId);
        if (libraryLease == null) return Fail("standalone_busy", 503);
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var current = await CaptureManualAsync(db, mount, actor, libraryId, itemId, ct);
            if (current == null) return Fail("standalone_metadata_unavailable", 404);
            var replay = await new ResourceGraphFoundation(db).ReplayApiReceiptAsync<ManualReceipt>(input.RequestId, actor, binding, ct);
            if (replay != null)
            {
                var snapshot = await db.Set<WorkMetadataRevision>().AsNoTracking()
                    .SingleOrDefaultAsync(r => r.ItemId == itemId && r.Revision == replay.HistoryRevision, ct);
                var applied = snapshot == null || snapshot.MetadataJson.Length > 8192 ? null : JsonSerializer.Deserialize<ManualSnapshot>(snapshot.MetadataJson);
                if (replay.ItemId != itemId || replay.LibraryId != libraryId || replay.ItemRevision != current.Work.Revision ||
                    replay.OwnershipRevision != current.OwnerRevision || replay.MembershipRevision != current.MembershipRevision ||
                    replay.PolicyRevision != current.PolicyRevision || replay.HistoryRevision != current.HistoryRevision ||
                    replay.LibraryDigest != ManualDigest(current.Library) || replay.PolicyDigest != current.PolicyDigest ||
                    snapshot == null || snapshot.ExternalId != ManualAction + ":" + input.RequestId.ToString("N") ||
                    applied?.Kind != ManualAction || applied.Work != current.Work || applied.FieldOwnersJson != current.FieldOwnersJson ||
                    ManualDigest(snapshot.MetadataJson) != replay.SnapshotDigest ||
                    (await ManualAdminAsync(http, db))?.Proof != auth.Value.Proof)
                    return Fail("standalone_receipt_review_required");
                return Ok(new { work = current.Work, historyRevision = replay.HistoryRevision, fileCount = 0, sourceGrant = false });
            }
            var plan = plans.Get(input.PreviewId);
            if (plan == null || plan.Actor != actor || plan.Auth != auth.Value.Proof || plan.Stamp != current ||
                clock.GetUtcNow() >= plan.ExpiresAt || clock.GetTimestamp() < plan.StartStamp || clock.GetElapsedTime(plan.StartStamp) >= Lifetime)
                return Fail("standalone_preview_changed");
            var marker = input.PreviewId.ToString();
            if (await db.Set<ResourceGraphReceipt>().AnyAsync(r => r.ResultJson.Contains(marker), ct))
                return Fail("standalone_preview_changed");
            // Existing metadata pipelines use row write fences; apply the same
            // discipline to the isolated owner/member/policy/current item tuple.
            if (await db.Set<MediaWorkOwnership>().Where(o => o.ItemId == itemId && o.PrimaryLibraryId == libraryId &&
                    o.Revision == current.OwnerRevision && !o.Archived).ExecuteUpdateAsync(s => s.SetProperty(o => o.Revision, o => o.Revision), ct) != 1 ||
                await db.Set<MediaLibraryItemLink>().Where(m => m.ItemId == itemId && m.LibraryId == libraryId &&
                    m.Revision == current.MembershipRevision && m.Status == "included").ExecuteUpdateAsync(s => s.SetProperty(m => m.Revision, m => m.Revision), ct) != 1 ||
                current.PolicyRevision > 0 && await db.Set<PrimaryMetadataPolicy>().Where(p => p.LibraryId == libraryId &&
                    p.Revision == current.PolicyRevision).ExecuteUpdateAsync(s => s.SetProperty(p => p.Revision, p => p.Revision), ct) != 1 ||
                await VisibleAdminWorks(db, libraryId).Where(i => i.Id == itemId && i.Revision == current.Work.Revision)
                    .ExecuteUpdateAsync(s => s.SetProperty(i => i.Revision, i => i.Revision), ct) != 1)
                return Fail("standalone_scope_changed");
            if (await CaptureManualAsync(db, mount, actor, libraryId, itemId, ct) != current)
                return Fail("standalone_scope_changed");
            var item = await db.MediaItems.IgnoreQueryFilters().SingleAsync(i => i.Id == itemId && i.LibraryId == libraryId &&
                i.WorkOrigin == MediaWorkOrigin.Standalone && i.DirectoryPath == null, ct);
            var owners = ManualOwners(item.FieldOwnersJson)!;
            var proposed = plan.Proposed;
            if (item.Title != proposed.Title) { item.Title = proposed.Title!; owners["title"] = MediaFieldOwners.Manual; }
            if (item.OriginalTitle != proposed.OriginalTitle) { item.OriginalTitle = proposed.OriginalTitle; owners["original_title"] = MediaFieldOwners.Manual; }
            if (item.Year != proposed.Year) { item.Year = proposed.Year; owners["year"] = MediaFieldOwners.Manual; }
            if (item.Overview != proposed.Overview) { item.Overview = proposed.Overview; owners["overview"] = MediaFieldOwners.Manual; }
            item.FieldOwnersJson = MediaFieldOwners.Serialize(owners);
            item.Revision++;
            item.UpdatedAt = clock.GetUtcNow();
            var result = Result(item);
            var metadataRevision = current.HistoryRevision + 1;
            var snapshotJson = JsonSerializer.Serialize(new ManualSnapshot(ManualAction, result, item.FieldOwnersJson, current.Work.Revision));
            db.Add(new WorkMetadataRevision { ItemId = itemId, Revision = metadataRevision, AuthorityRevision = current.OwnerRevision,
                PolicyRevision = current.PolicyRevision, LibraryId = libraryId, Provider = MediaFieldOwners.Manual,
                ExternalId = ManualAction + ":" + input.RequestId.ToString("N"), MetadataJson = snapshotJson, CreatedAt = clock.GetUtcNow() });
            var receipt = new ManualReceipt(itemId, libraryId, item.Revision, metadataRevision, ManualDigest(snapshotJson),
                current.OwnerRevision, current.MembershipRevision, current.PolicyRevision, ManualDigest(current.Library), current.PolicyDigest);
            db.Add(new ResourceGraphReceipt { RequestId = input.RequestId, ActorId = actor,
                Fingerprint = ManualDigest(new { binding, current, proposed }), ResultJson = JsonSerializer.Serialize(new GraphReceiptEnvelope<ManualReceipt>(binding, receipt)),
                RecordedAt = clock.GetUtcNow() });
            if ((await ManualAdminAsync(http, db))?.Proof != auth.Value.Proof) return Fail("standalone_scope_changed");
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            plans.Remove(input.PreviewId);
            return Ok(new { work = result, historyRevision = metadataRevision, fileCount = 0, sourceGrant = false });
        }
        catch (Exception e) when (e is System.Data.Common.DbException or DbUpdateException or InvalidOperationException or JsonException)
        {
            db.ChangeTracker.Clear();
            return Fail("standalone_outcome_unknown_retry_same_request", 503);
        }
    }

    private static async Task<Resp<object>> ManualHistoryAsync(long libraryId, long itemId, HttpContext http, OpenListDbContext db,
        MountService mount, IOperationMaintenanceGate gate, long? afterRevision = null)
    {
        NoCache(http);
        var auth = await ManualAdminAsync(http, db);
        if (auth == null) return Fail("standalone_manual_closed", 403);
        if (afterRevision is < 0) return Fail("standalone_metadata_invalid", 400);
        var ct = http.RequestAborted;
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var libraryLease = roots == null ? null : MediaLibraryLease.TryAcquire(db, libraryId);
        if (libraryLease == null) return Fail("standalone_busy", 503);
        var current = await CaptureManualAsync(db, mount, auth.Value.Actor.Id, libraryId, itemId, ct);
        if (current == null) return Fail("standalone_metadata_unavailable", 404);
        var item = await VisibleAdminWorks(db, libraryId).SingleAsync(i => i.Id == itemId, ct);
        var creation = await StandaloneMetadataEndpoints.ReadCreationEvidenceAsync(db, item, auth.Value.Actor.Id, ct);
        if (creation == null) return Fail("standalone_receipt_review_required");
        var revisions = await db.Set<WorkMetadataRevision>().AsNoTracking().Where(r => r.ItemId == itemId && r.Revision > (afterRevision ?? 0))
            .OrderBy(r => r.Revision).Take(21).ToListAsync(ct);
        var result = new List<object>();
        try
        {
            foreach (var revision in revisions.Take(20))
            {
                if (revision.LibraryId != libraryId || revision.Provider != MediaFieldOwners.Manual ||
                    !revision.ExternalId.StartsWith(ManualAction + ":", StringComparison.Ordinal) ||
                    !Guid.TryParseExact(revision.ExternalId[(ManualAction.Length + 1)..], "N", out var requestId) ||
                    revision.MetadataJson.Length > 8192) return Fail("standalone_receipt_review_required");
                var receipt = await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleOrDefaultAsync(r => r.RequestId == requestId, ct);
                var envelope = receipt == null ? null : JsonSerializer.Deserialize<GraphReceiptEnvelope<ManualReceipt>>(receipt.ResultJson);
                var snapshot = JsonSerializer.Deserialize<ManualSnapshot>(revision.MetadataJson);
                if (receipt?.ActorId != auth.Value.Actor.Id || envelope is not { Binding: not null, Result: not null } ||
                    envelope.Binding.Action != ManualAction || envelope.Binding.ItemId != itemId ||
                    envelope.Result.ItemId != itemId || envelope.Result.LibraryId != libraryId ||
                    envelope.Result.HistoryRevision != revision.Revision || envelope.Result.OwnershipRevision != revision.AuthorityRevision ||
                    envelope.Result.PolicyRevision != revision.PolicyRevision || envelope.Result.SnapshotDigest != ManualDigest(revision.MetadataJson) ||
                    snapshot is not { Work: not null } || snapshot.Kind != ManualAction || snapshot.Work.ItemId != itemId || snapshot.Work.LibraryId != libraryId ||
                    snapshot.Work.Revision != envelope.Result.ItemRevision || snapshot.Work.CreatedAt.UtcTicks / 10 != current.Work.CreatedAt.UtcTicks / 10 ||
                    ManualOwners(snapshot.FieldOwnersJson) == null) return Fail("standalone_receipt_review_required");
                result.Add(new { revision = revision.Revision, itemRevision = snapshot.Work.Revision, previousItemRevision = snapshot.PriorItemRevision,
                    snapshot.Work.Title, snapshot.Work.Type, snapshot.Work.OriginalTitle, snapshot.Work.Year, snapshot.Work.Overview,
                    fieldOwners = ManualOwners(snapshot.FieldOwnersJson), recordedAt = revision.CreatedAt });
            }
        }
        catch (JsonException) { return Fail("standalone_receipt_review_required"); }
        if ((await ManualAdminAsync(http, db))?.Proof != auth.Value.Proof || await CaptureManualAsync(db, mount, auth.Value.Actor.Id, libraryId, itemId, ct) != current)
            return Fail("standalone_scope_changed");
        return Ok(new { current = current.Work, creation, fields = ManualOwners(current.FieldOwnersJson), revisions = result,
            nextAfterRevision = revisions.Count > 20 ? (long?)revisions[19].Revision : null, fileCount = 0, sourceGrant = false });
    }
}
