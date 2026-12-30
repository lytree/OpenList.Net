using System.Data.Common;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

internal static partial class LibraryRootDraftEndpoints
{
    private const int BatchMaxRoots = 4;
    private const string BatchMarker = "root-batch-v1:";
    internal sealed record RootBatchInput(long[]? DraftIds);
    private sealed record BatchCandidate(long DraftId, string Path, string Generation, int FileCount);
    private sealed record BatchPlan(long Owner, long LibraryId, BatchEntry[] Entries);
    private sealed record BatchEntry(long DraftId, string Path, string PreviousGeneration, string PilotPreviewId, string ChildRequestId,
        string Status = "not_started", string? Generation = null, string? Message = null);
    private sealed record BatchReceipt(long LibraryId, string RequestId, DateTimeOffset StartedAt, BatchEntry[] Entries);
    private static readonly MemoryCache BatchPlans = new(new MemoryCacheOptions { SizeLimit = 32 });
    // Separate from the single-root gate: each confirmed root owns its own independent
    // lease/transaction and DI scope. Never hold the root write lease across the batch.
    private static readonly SemaphoreSlim BatchGate = new(1);

    private static string BatchPrefix(long libraryId) => $"root-batch:{libraryId.ToString(System.Globalization.CultureInfo.InvariantCulture)}:";
    private static string BatchFingerprint(long id, string previewId) => BatchMarker + Digest(JsonSerializer.Serialize(new { id, previewId }));

    private static bool BatchEligible(MediaRootPilot grant, long owner) =>
        grant.OwnerId == owner && grant.Enabled && grant.CanonicalGeneration != null &&
        grant.Generation == grant.CanonicalGeneration && MediaRootPath.HasValidIdentity(grant.Generation, 1) &&
        grant.FileCount is >= 0 and <= PilotMaxFiles && grant.Bytes >= 0;

    private static async Task<Resp<object>> BatchCandidatesAsync(long id, ClaimsPrincipal principal, OpenListDbContext db,
        MountService mount, IOperationMaintenanceGate maintenance, CancellationToken ct)
    {
        var owner = principal.ToUser().Id;
        if (owner <= 0) return Resp<object>.Fail("permission denied", 403);
        using var permit = maintenance.TryEnterBackgroundOperation();
        if (permit == null) return Resp<object>.Fail("maintenance", 409);
        using var rootLease = MediaRootOwnershipLease.TryRead(db);
        if (rootLease == null) return Resp<object>.Fail("library roots busy", 409);
        if (!await db.MediaLibraries.AsNoTracking().AnyAsync(l => l.Id == id, ct))
            return Resp<object>.Fail("library not found", 404);
        var grants = await db.MediaRootPilots.AsNoTracking().Where(g => g.LibraryId == id && g.OwnerId == owner &&
            g.Enabled && g.CanonicalGeneration == g.Generation).OrderBy(g => g.DraftId).Take(33).ToArrayAsync(ct);
        if (grants.Length > 32) return Resp<object>.Fail("too many additional roots", 409);
        var candidates = new List<BatchCandidate>();
        foreach (var grant in grants)
        {
            if (!BatchEligible(grant, owner)) continue;
            var current = await CurrentPilotContext(id, grant.DraftId, db, mount, ct);
            if (current != null) candidates.Add(new(grant.DraftId, current.Draft.Path, grant.Generation, grant.FileCount));
        }
        return Resp<object>.Ok(new { maxRoots = BatchMaxRoots, roots = candidates.ToArray(), readOnly = true });
    }

    private static async Task<Resp<object>> PreviewBatchAsync(long id, RootBatchInput input, ClaimsPrincipal principal,
        OpenListDbContext db, MountService mount, IOperationMaintenanceGate maintenance, CancellationToken ct)
    {
        var owner = principal.ToUser().Id;
        if (owner <= 0) return Resp<object>.Fail("permission denied", 403);
        if (input.DraftIds is not { Length: >= 1 and <= BatchMaxRoots } ids ||
            ids.Any(x => x <= 0) || ids.Distinct().Count() != ids.Length)
            return Resp<object>.Fail("select one to four distinct roots", 400);
        using var permit = maintenance.TryEnterBackgroundOperation();
        if (permit == null) return Resp<object>.Fail("maintenance", 409);
        using var rootLease = MediaRootOwnershipLease.TryRead(db);
        if (rootLease == null) return Resp<object>.Fail("library roots busy", 409);
        var selected = new List<(BatchEntry Entry, PilotPlan Plan)>();
        foreach (var draftId in ids.Order())
        {
            var grant = await db.MediaRootPilots.AsNoTracking().SingleOrDefaultAsync(g => g.LibraryId == id && g.DraftId == draftId, ct);
            if (grant == null || !BatchEligible(grant, owner))
                return Resp<object>.Fail("selected root not eligible; reload", 409);
            var current = await CurrentPilotContext(id, draftId, db, mount, ct);
            if (current == null) return Resp<object>.Fail("selected root unavailable; reload", 409);
            var entry = new BatchEntry(draftId, current.Draft.Path, grant.Generation, Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
            var plan = new PilotPlan(owner, id, draftId, Digest(JsonSerializer.Serialize(current.State)), PilotContract(current),
                grant.Generation, grant.CanonicalGeneration, current.Scope, true);
            selected.Add((entry, plan));
        }
        // The internal one-root tickets are never returned to the client.
        foreach (var (entry, plan) in selected)
            PilotPlans.Set(entry.PilotPreviewId, plan, new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(5)));
        var previewId = Guid.NewGuid().ToString("N");
        BatchPlans.Set(previewId, new BatchPlan(owner, id, selected.Select(x => x.Entry).ToArray()),
            new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(5)));
        return Resp<object>.Ok(new { previewId, libraryId = id, perRootAtomic = true, roots = selected.Select(x =>
            new { draftId = x.Entry.DraftId, path = x.Entry.Path, generation = x.Entry.PreviousGeneration }).ToArray() });
    }

    private static BatchReceipt? ParseBatch(MediaDecision row)
    {
        if (!row.Input.StartsWith(BatchMarker, StringComparison.Ordinal)) return null;
        try { return JsonSerializer.Deserialize<BatchReceipt>(row.Result); }
        catch (JsonException) { return null; }
    }

    // A committed single-root receipt can identify a success even if the outer
    // process lost its response. Historical reconciliation is read-only, never replay.
    private static async Task<string?> CommittedBatchRootAsync(long owner, long id, BatchEntry entry, OpenListDbContext db, CancellationToken ct)
    {
        var key = "root-pilot:" + entry.ChildRequestId;
        var fingerprint = Digest(JsonSerializer.Serialize(new { id, draftId = entry.DraftId, PreviewId = entry.PilotPreviewId }));
        var receipt = await db.Set<MediaDecision>().AsNoTracking().SingleOrDefaultAsync(r => r.UserId == owner && r.RequestId == key, ct);
        return receipt != null && receipt.Input == fingerprint && Guid.TryParseExact(receipt.Result, "N", out _) &&
            receipt.Result != entry.PreviousGeneration ? receipt.Result : null;
    }

    private static async Task<object> BatchViewAsync(long owner, BatchReceipt receipt, OpenListDbContext db, CancellationToken ct)
    {
        var visible = new List<object>();
        var complete = true;
        foreach (var entry in receipt.Entries)
        {
            var status = entry.Status;
            var generation = entry.Generation;
            if (status is "running" or "needs_review")
            {
                generation = await CommittedBatchRootAsync(owner, receipt.LibraryId, entry, db, ct);
                status = generation != null ? "completed" : "needs_review";
            }
            if (status != "completed") complete = false;
            visible.Add(new { draftId = entry.DraftId, path = entry.Path, status, generation, message = status == "completed" ? null : entry.Message });
        }
        return new { libraryId = receipt.LibraryId, requestId = receipt.RequestId, startedAt = receipt.StartedAt,
            status = complete ? "completed" : "partial_or_review", perRootAtomic = true, roots = visible.ToArray() };
    }

    private static async Task<Resp<object>> LatestBatchAsync(long id, ClaimsPrincipal principal,
        OpenListDbContext db, IOperationMaintenanceGate maintenance, CancellationToken ct)
    {
        var owner = principal.ToUser().Id;
        if (owner <= 0) return Resp<object>.Fail("permission denied", 403);
        using var permit = maintenance.TryEnterBackgroundOperation();
        if (permit == null) return Resp<object>.Fail("maintenance", 409);
        if (!await db.MediaLibraries.AsNoTracking().AnyAsync(l => l.Id == id, ct))
            return Resp<object>.Fail("library not found", 404);
        var prefix = BatchPrefix(id);
        var last = await db.Set<MediaDecision>().AsNoTracking().Where(r => r.UserId == owner && r.RequestId.StartsWith(prefix) &&
            r.Input.StartsWith(BatchMarker)).OrderByDescending(r => r.Id).FirstOrDefaultAsync(ct);
        if (last == null) return Resp<object>.Ok();
        var receipt = ParseBatch(last);
        return receipt == null || receipt.LibraryId != id ? Resp<object>.Fail("batch evidence unavailable", 409)
            : Resp<object>.Ok(await BatchViewAsync(owner, receipt, db, ct));
    }

    private static async Task<Resp<object>> BatchReceiptAsync(long id, string requestId, ClaimsPrincipal principal,
        OpenListDbContext db, IOperationMaintenanceGate maintenance, CancellationToken ct)
    {
        var owner = principal.ToUser().Id;
        if (owner <= 0) return Resp<object>.Fail("permission denied", 403);
        if (!Guid.TryParse(requestId, out var guid)) return Resp<object>.Fail("invalid request", 400);
        using var permit = maintenance.TryEnterBackgroundOperation();
        if (permit == null) return Resp<object>.Fail("maintenance", 409);
        if (!await db.MediaLibraries.AsNoTracking().AnyAsync(l => l.Id == id, ct))
            return Resp<object>.Fail("library not found", 404);
        var key = BatchPrefix(id) + guid.ToString("N");
        var row = await db.Set<MediaDecision>().AsNoTracking().SingleOrDefaultAsync(r => r.UserId == owner &&
            r.RequestId == key && r.Input.StartsWith(BatchMarker), ct);
        if (row == null) return Resp<object>.Ok();
        var receipt = ParseBatch(row);
        return receipt == null || receipt.LibraryId != id ? Resp<object>.Fail("batch evidence unavailable", 409)
            : Resp<object>.Ok(await BatchViewAsync(owner, receipt, db, ct));
    }

    private static async Task<Resp<object>> ConfirmBatchAsync(long id, Confirmation input, ClaimsPrincipal principal,
        OpenListDbContext db, IServiceScopeFactory scopes, IOperationMaintenanceGate maintenance, CancellationToken requestCt)
    {
        var owner = principal.ToUser().Id;
        if (owner <= 0) return Resp<object>.Fail("permission denied", 403);
        if (!Guid.TryParseExact(input.PreviewId, "N", out _) || !Guid.TryParse(input.RequestId, out var requestGuid))
            return Resp<object>.Fail("invalid request", 400);
        using var permit = maintenance.TryEnterBackgroundOperation();
        if (permit == null) return Resp<object>.Fail("maintenance", 409);
        if (!await BatchGate.WaitAsync(0, requestCt)) return Resp<object>.Fail("batch busy; review last receipt", 409);
        try
        {
            if (!await db.MediaLibraries.AsNoTracking().AnyAsync(l => l.Id == id, requestCt))
                return Resp<object>.Fail("library not found", 404);
            var key = BatchPrefix(id) + requestGuid.ToString("N");
            var fingerprint = BatchFingerprint(id, input.PreviewId);
            var old = await db.Set<MediaDecision>().AsNoTracking().SingleOrDefaultAsync(r => r.UserId == owner && r.RequestId == key, requestCt);
            if (old != null)
            {
                var stored = ParseBatch(old);
                if (old.Input != fingerprint || stored == null || stored.LibraryId != id)
                    return Resp<object>.Fail("batch request conflict", 409);
                return Resp<object>.Ok(await BatchViewAsync(owner, stored, db, requestCt));
            }
            if (!BatchPlans.TryGetValue<BatchPlan>(input.PreviewId, out var plan) || plan == null ||
                plan.Owner != owner || plan.LibraryId != id) return Resp<object>.Fail("batch preview expired or changed", 409);
            BatchPlans.Remove(input.PreviewId); // consume before durable receipt/any action
            var receipt = new BatchReceipt(id, requestGuid.ToString("N"), DateTimeOffset.UtcNow, plan.Entries.ToArray());
            var row = new MediaDecision { UserId = owner, RequestId = key, Input = fingerprint, Result = JsonSerializer.Serialize(receipt) };
            db.Add(row);
            await db.SaveChangesAsync(requestCt); // no source traversal before durable batch evidence
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(requestCt);
            timeout.CancelAfter(TimeSpan.FromMinutes(4));
            var ct = timeout.Token;
            for (var n = 0; n < receipt.Entries.Length; n++)
            {
                if (ct.IsCancellationRequested) break;
                var entry = receipt.Entries[n];
                receipt.Entries[n] = entry with { Status = "running" };
                row.Result = JsonSerializer.Serialize(receipt);
                await db.SaveChangesAsync(ct); // durable intent before the single-root transaction
                await using var scope = scopes.CreateAsyncScope();
                var services = scope.ServiceProvider;
                var childDb = services.GetRequiredService<OpenListDbContext>();
                var result = await ConfirmPilotAsync(id, entry.DraftId, new Confirmation(entry.PilotPreviewId, entry.ChildRequestId),
                    principal, childDb, services.GetRequiredService<MountService>(), services.GetRequiredService<MediaLibraryScanner>(), maintenance, ct);
                // Inspect the committed receipt independently of a failed/tracked child DbContext.
                var generation = await CommittedBatchRootAsync(owner, id, entry, db, ct);
                receipt.Entries[n] = generation != null
                    ? entry with { Status = "completed", Generation = generation }
                    : entry with { Status = result.Code == 200 ? "needs_review" : "failed", Message = result.Code == 200 ? "receipt unavailable; review required" : result.Message };
                row.Result = JsonSerializer.Serialize(receipt);
                await db.SaveChangesAsync(ct);
            }
            return Resp<object>.Ok(await BatchViewAsync(owner, receipt, db, requestCt));
        }
        catch (OperationCanceledException) when (!requestCt.IsCancellationRequested)
        { return Resp<object>.Fail("batch stopped; review last receipt", 409); }
        catch (OperationCanceledException) { throw; }
        catch (DbUpdateException) { return Resp<object>.Fail("batch evidence changed; review last receipt", 409); }
        catch (DbException) { return Resp<object>.Fail("batch evidence unavailable; review last receipt", 409); }
        finally { BatchGate.Release(); }
    }
}
