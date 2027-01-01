
using System.Data;
using System.Text.Json;
using Microsoft.AspNetCore.Cors;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Win32.SafeHandles;
using OpenList.Core.Drivers;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

internal sealed record ResourceIntakeQueueInput(Guid PreviewId, Guid RequestId, Guid[]? CandidateIds);
internal sealed record ResourceIntakeQueueResultRow(long Id, long Revision, string Disposition);
internal sealed record ResourceIntakeQueueResult(long LibraryId, Guid[] CandidateIds, ResourceIntakeQueueResultRow[] Rows);

internal static partial class ResourceGraphManagementEndpoints
{
    // Exclude a restarted mount's runtime epoch from a durable observation, but never
    // from the actual preview/confirmation checks. Account/configuration and the full
    // native current-version proof still have to match when a candidate is reopened.
    private static string IntakePersistentContext(IntakeContext c) => IntakeDigest(new
    {
        c.Target.LibraryId, c.Target.Root, c.Target.Identity, c.Target.Version, c.Target.Private,
        c.Target.ConfigurationDigest, c.Contract, c.Meta, Download = c.Download == null ? null : new { c.Download.Id, c.Download.LibraryId, c.Download.TargetDirectory, c.Download.Completed }
    });
    private static string IntakePersistentObservation(IntakeObservation o) => IntakeDigest(new
    {
        o.Path, o.Size, o.Stamp, o.StorageId, o.StorageIdentity, o.Configuration, o.Native, o.ItemId, o.FileId,
        o.FileRevision, o.CatalogPathId, o.CatalogRevision, o.State
    });
    private static string IntakePathDigest(string path) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(path.ToUpperInvariant())));

    internal static void MapIntakeQueue(RouteGroupBuilder group)
    {
        group.MapGet("/libraries/{id:long}/queue", IntakeQueueListAsync);
        group.MapPost("/libraries/{id:long}/queue/enqueue", IntakeQueueConfirmAsync);
    }

    // Return only freshly reverified paths. Even an admin's old pending observation
    // cannot disclose a newly hidden path or one inside a protected mount/library.
    private static async Task<Resp<object>> IntakeQueueListAsync(long id, long? after, int? limit, HttpContext http,
        OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate)
    {
        NoCache(http);
        if (!Enabled(http) || !OperatingSystem.IsWindows()) return Fail("resource_graph_writes_closed", 403);
        if (id <= 0 || after < 0 || limit is <= 0 or > 50) return Fail("resource_graph_invalid", 400);
        var auth = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
        if (auth == null || auth.Value.Actor.Id <= 0) return Fail("resource_graph_unauthorized", 403);
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var lease = roots == null ? null : MediaLibraryLease.TryAcquire(db, id);
        if (lease == null) return Fail("resource_graph_busy", 503);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        try
        {
            var context = await CaptureIntakeContextAsync(id, null, db, mount, ct);
            if (context == null) return Fail("resource_intake_scope_unverified");
            var take = limit ?? 20;
            var rows = await db.Set<ResourceIntakeQueueEntry>().AsNoTracking()
                .Where(x => x.LibraryId == id && x.Status == "pending" && x.Origin != LandingReviewOrigin && x.Id > (after ?? 0))
                .OrderBy(x => x.Id).Take(take + 1).ToArrayAsync(ct);
            var output = new List<object>();
            foreach (var row in rows.Take(take))
            {
                var current = row.DownloadId == null ? context : await CaptureIntakeContextAsync(id, row.DownloadId, db, mount, ct);
                var observed = current == null ? null : await ObserveIntakeAsync(id, row.VirtualPath, db, mount, current, ct);
                var verified = current != null && observed != null &&
                    IntakePersistentContext(current) == row.ContextDigest &&
                    IntakePersistentObservation(observed) == row.ObservationDigest;
                output.Add(new { row.Id, row.Revision, row.Origin, row.ObservedAt, row.Status, verified,
                    path = verified ? row.VirtualPath : null, size = verified ? (long?)row.Size : null,
                    state = verified ? row.ObservationState : "requires_reobservation" });
            }
            if (await CaptureIntakeContextAsync(id, null, db, mount, ct) != context ||
                (await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db))?.Proof != auth.Value.Proof)
                return Fail("resource_intake_scope_changed");
            return Success(new { libraryId = id, candidates = output, next = rows.Length > take ? (long?)rows[take - 1].Id : null,
                persisted = true, associationAllowed = false, playbackGrant = false });
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested) { return Fail("resource_intake_limit"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        { return Fail("resource_intake_scope_unverified"); }
    }

    // Capture each native read handle before any mutation and keep it until the
    // candidate + receipt transaction commits. Discovery never writes source files.
    private static SafeFileHandle? HoldIntakeObservation(MountService mount, IntakeObservation observation)
    {
        SafeFileHandle? handle = null;
        try
        {
            if (!IntakeLocal(mount, observation.Path) ||
                mount.FindDriverForPath(observation.Path) is not IFileSystemLocalPath local ||
                !local.TryMapLocalPath(mount.ToDriverRelativePath(observation.Path), out var physical)) return null;
            handle = File.OpenHandle(physical, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (NativeSourceVersionReader.Capture(handle) != observation.Native ||
                !BoundedNativeSourceHash.CurrentMatches(physical, observation.Native) || !IntakeLocal(mount, observation.Path))
            { handle.Dispose(); return null; }
            return handle;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { handle?.Dispose(); return null; }
    }

    private static async Task<Resp<object>> IntakeQueueConfirmAsync(long id, ResourceIntakeQueueInput input,
        HttpContext http, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate, TimeProvider clock)
    {
        NoCache(http);
        if (!Enabled(http) || !OperatingSystem.IsWindows()) return Fail("resource_graph_writes_closed", 403);
        if (id <= 0 || input.PreviewId == Guid.Empty || input.RequestId == Guid.Empty ||
            input.CandidateIds is not { Length: > 0 and <= 16 } || input.CandidateIds.Contains(Guid.Empty) ||
            input.CandidateIds.Distinct().Count() != input.CandidateIds.Length)
            return Fail("resource_graph_invalid", 400);
        var ids = input.CandidateIds.Order().ToArray();
        var auth = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
        if (auth == null || auth.Value.Actor.Id <= 0) return Fail("resource_graph_unauthorized", 403);
        var ct = http.RequestAborted;
        var binding = new GraphReceiptBinding(input.PreviewId, auth.Value.Proof.TokenDigest, auth.Value.Proof.ActorDigest,
            "intake_enqueue", id);
        var graph = new ResourceGraphFoundation(db);
        try
        {
            if (await graph.ReplayApiReceiptAsync<ResourceIntakeQueueResult>(input.RequestId, auth.Value.Actor.Id, binding, ct) is { } replay)
            {
                if (replay.LibraryId != id || !replay.CandidateIds.SequenceEqual(ids))
                    return Fail("resource_graph_request_conflict");
                if (await CaptureIntakeContextAsync(id, null, db, mount, ct) == null)
                    return Fail("resource_graph_receipt_review_required");
                return Success(new { result = replay, persisted = true, associationAllowed = false, playbackGrant = false });
            }
        }
        catch (InvalidOperationException) { return Fail("resource_graph_request_conflict"); }
        catch (JsonException) { return Fail("resource_graph_request_conflict"); }
        if (!IntakeCandidatePlans.TryGetValue(input.PreviewId, out IntakeCandidatePlan? plan) || plan == null ||
            plan.Owner != auth.Value.Actor.Id || plan.Auth != auth.Value.Proof || plan.LibraryId != id ||
            clock.GetUtcNow() >= plan.ExpiresAt || clock.GetTimestamp() < plan.StartStamp ||
            clock.GetElapsedTime(plan.StartStamp) >= Lifetime) return Fail("resource_graph_preview_changed");
        var selected = plan.Rows.Where(x => ids.Contains(x.CandidateId)).OrderBy(x=>x.CandidateId).ToArray();
        if (selected.Length != ids.Length || selected.Any(x=>x.Observation.State == "native_alias_review"))
            return Fail("resource_intake_candidate_changed");
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var lease = roots == null ? null : MediaLibraryLease.TryAcquire(db, id);
        if (lease == null) return Fail("resource_graph_busy", 503);
        var handles = new List<SafeFileHandle>();
        try
        {
            var context = await CaptureIntakeContextAsync(id, plan.Context.Download?.Id, db, mount, ct);
            if (context != plan.Context) return Fail("resource_intake_scope_changed");
            foreach (var candidate in selected)
            {
                var observed = await ObserveIntakeAsync(id, candidate.Observation.Path, db, mount, context!, ct);
                if (observed != candidate.Observation || HoldIntakeObservation(mount, candidate.Observation) is not { } handle)
                    return Fail("resource_intake_candidate_changed");
                handles.Add(handle);
            }
            if (await CaptureIntakeContextAsync(id, plan.Context.Download?.Id, db, mount, ct) != context ||
                (await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db))?.Proof != auth.Value.Proof)
                return Fail("resource_intake_scope_changed");
            var result = await PersistIntakeQueueAsync(db, id, plan, selected, binding, input.RequestId,
                auth.Value.Actor.Id, clock.GetUtcNow(), ct);
            // Exact reply can be recovered durably when the response is lost. Other
            // request ids must obtain a fresh preview and explicitly select again.
            IntakeCandidatePlans.Remove(input.PreviewId);
            return Success(new { result, persisted = true, associationAllowed = false, playbackGrant = false });
        }
        catch (DbUpdateConcurrencyException) { return Fail("resource_graph_confirmation_changed"); }
        catch (Exception ex) when (ex is InvalidOperationException or DbUpdateException or IOException or UnauthorizedAccessException or TimeoutException)
        { return Fail("resource_graph_outcome_unknown", 503); }
        finally { foreach (var handle in handles) handle.Dispose(); }
    }

    private static async Task<ResourceIntakeQueueResult> PersistIntakeQueueAsync(OpenListDbContext db, long id,
        IntakeCandidatePlan plan, IntakeRow[] selected, GraphReceiptBinding binding, Guid requestId, long actor,
        DateTimeOffset now, CancellationToken ct)
    {
        // A single serializable transaction prevents both duplicate observations and
        // partial candidate sets. Nothing adds a MediaItem, MediaFile, ResourceId or ACL.
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var graph = new ResourceGraphFoundation(db);
        var ids = selected.Select(x=>x.CandidateId).Order().ToArray();
        if (await graph.ReplayApiReceiptAsync<ResourceIntakeQueueResult>(requestId, actor, binding, ct) is { } existing)
        {
            if (existing.LibraryId != id || !existing.CandidateIds.SequenceEqual(ids)) throw new InvalidOperationException("candidate receipt mismatch");
            await tx.CommitAsync(ct);
            return existing;
        }
        var contextDigest=IntakePersistentContext(plan.Context);
        var changed=await UpsertIntakeQueueAsync(db,id,plan.Origin,plan.Context,selected,requestId,now,ct);
        var result = new ResourceIntakeQueueResult(id, ids,
            changed.Select(x=>new ResourceIntakeQueueResultRow(x.Entry.Id, x.Entry.Revision, x.Disposition)).ToArray());
        db.Add(new ResourceGraphReceipt { RequestId = requestId, ActorId = actor,
            Fingerprint = IntakeDigest(new { binding, ids, id, contextDigest, selected = selected.Select(x=>IntakePersistentObservation(x.Observation)) }),
            ResultJson = JsonSerializer.Serialize(new GraphReceiptEnvelope<ResourceIntakeQueueResult>(binding, result, contextDigest)),
            RecordedAt = now });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }
    private static async Task<List<(ResourceIntakeQueueEntry Entry,string Disposition)>> UpsertIntakeQueueAsync(OpenListDbContext db,long id,string origin,IntakeContext context,IntakeRow[] selected,Guid requestId,DateTimeOffset now,CancellationToken ct)
    {
        var changed = new List<(ResourceIntakeQueueEntry Entry, string Disposition)>();
        var contextDigest = IntakePersistentContext(context);
        var count = await db.Set<ResourceIntakeQueueEntry>().CountAsync(x=>x.LibraryId==id, ct);
        foreach (var candidate in selected)
        {
            var o = candidate.Observation;
            var digest = IntakePersistentObservation(o);
            var pathDigest = IntakePathDigest(o.Path);
            var row = await db.Set<ResourceIntakeQueueEntry>().SingleOrDefaultAsync(x =>
                x.LibraryId == id && x.StorageIdentity == o.StorageIdentity && x.PathDigest == pathDigest, ct);
            var disposition = "existing";
            if (row == null)
            {
                if(++count>10000)
                    throw new InvalidOperationException("intake queue capacity exceeded");
                row = new ResourceIntakeQueueEntry { LibraryId = id, StorageId = o.StorageId, StorageIdentity = o.StorageIdentity,
                    PathDigest = pathDigest, Revision = 1 };
                db.Add(row); disposition = "added";
            }
            else if (row.Status != "pending" || row.Origin == LandingReviewOrigin)
            {
                // Processed rows are not reopened by a scan or by another discovery origin.
                changed.Add((row, "processed")); continue;
            }
            else if (row.ObservationDigest==digest && row.DownloadId.HasValue && context.Download==null)
            { changed.Add((row,"existing"));continue; }
            else if (row.ObservationDigest != digest || row.ContextDigest != contextDigest)
            { row.Revision++; disposition = "reobserved"; }
            if (disposition != "existing")
            {
                row.VirtualPath = o.Path; row.ObservationDigest = digest; row.ContextDigest = contextDigest;
                row.Origin = origin; row.DownloadId = context.Download?.Id;
                row.Size = o.Size; row.ObservationState = o.State; row.ObservedAt = now; row.LastRequestId = requestId;
            }
            changed.Add((row, disposition));
        }
        // Database-generated queue ids become known inside the same transaction.
        await db.SaveChangesAsync(ct);
        return changed;
    }
}
