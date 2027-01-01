using System.Data;
using System.Data.Common;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using OpenList.Core.Drivers;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Media.Endpoints;

internal static partial class LibraryRootDraftEndpoints
{
    // First real activation is deliberately an independent, read-only private Local
    // catalog. Canonical read-only projection is a distinct explicit management operation.
    private const int PilotMaxFiles = 10000;
    private sealed record PilotPlan(long Owner, long LibraryId, long DraftId, string RootSnapshot,
        string Contract, string? PreviousGeneration, string? PreviousCanonicalGeneration, ScopeProof Scope, bool SyncCanonical);
    internal sealed record PilotPreviewInput(bool SyncCanonical = false);
    private sealed record PilotContext(Snapshot State, Draft Draft, Root Primary, MediaLibrary Library, ScopeProof Scope);
    private static readonly MemoryCache PilotPlans = new(new MemoryCacheOptions { SizeLimit = 128 });
    private static readonly FileExtensionContentTypeProvider PilotMime = new();

    private static bool PilotLocal(MountService mount, string path) =>
        mount.FindDriverForPath(path) is IFileSystemLocalPath driver &&
        driver.GetType().FullName == "OpenList.Drivers.Local.LocalDriver";

    private static async Task<PilotContext?> CurrentPilotContext(long id, long draftId, OpenListDbContext db,
        MountService mount, CancellationToken ct)
    {
        if (await AdditionalRenameExecutionLedger.BlocksRootAsync(db,id,draftId,ct)) return null;
        var state = await ReadAsync(db, ct);
        var primary = state.Primary.SingleOrDefault(r => r.Id == id);
        var draft = state.Drafts.SingleOrDefault(r => r.Id == draftId && r.LibraryId == id);
        var lib = await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(l => l.Id == id, ct);
        if (primary == null || draft == null || lib is not { Private: true } ||
            !ValidReservedSource(draft, primary) || !PilotLocal(mount, draft.Path) || await PluginLandingQuarantine.BlocksRootAsync(db,mount,draft.Path,ct) ||
            !MediaRootPath.HasValidIdentity(primary.Identity, primary.Version) ||
            lib.RootIdentity != primary.Identity || lib.RootVersion != primary.Version || lib.Path != primary.Path)
            return null;
        var proof = await GetReservationProofAsync(state, draft, db, mount, ct);
        if (proof == null || proof.Configuration != draft.ReservationConfigurationDigest) return null;
        return new(state, draft, primary, lib, proof);
    }

    private static string PilotContract(PilotContext context) =>
        Digest(JsonSerializer.Serialize(new { Root = context.Primary.Path, Contract = Contract(context.Library), context.Library.Private }));

    private static bool PilotMatches(MediaRootPilot grant, PilotContext context) =>
        grant.Enabled && grant.OwnerId > 0 && grant.LibraryId == context.Library.Id &&
        grant.DraftId == context.Draft.Id && MediaRootPath.HasValidIdentity(grant.Generation, 1) &&
        grant.ReservationIdentity == context.Draft.ReservationIdentity && grant.ReservationVersion == context.Draft.ReservationVersion &&
        grant.PrimaryIdentity == context.Primary.Identity && grant.PrimaryVersion == context.Primary.Version &&
        grant.ConfigurationDigest == context.Scope.Configuration && grant.RuntimeDigest == context.Scope.Runtime &&
        grant.ContractDigest == PilotContract(context) && grant.FileCount is >= 0 and <= PilotMaxFiles && grant.Bytes >= 0;

    private static object PilotView(MediaRootPilot? grant, string status, bool details = false) => new
    {
        status,
        enabled = status != "review_required" && grant?.Enabled == true,
        generation = details ? grant?.Generation : null,
        indexedAt = details ? grant?.IndexedAt : null,
        fileCount = details ? grant?.FileCount : null,
        bytes = details ? grant?.Bytes : null,
        canonical = details && status == "ready" && grant is { Enabled: true, CanonicalGeneration: not null } && grant.CanonicalGeneration == grant.Generation,
        canonicalRetained = details && grant?.CanonicalGeneration != null,
        canSyncCanonical = details && status != "review_required" && grant is { Enabled: true, CanonicalGeneration: not null } && grant.CanonicalGeneration == grant.Generation,
        readOnly = true,
    };

    private static async Task<Resp<object>> PilotStatusAsync(long id, long draftId, ClaimsPrincipal principal,
        OpenListDbContext db, MountService mount, IOperationMaintenanceGate maintenance, CancellationToken ct)
    {
        var owner = principal.ToUser().Id;
        if (owner <= 0) return Resp<object>.Fail("permission denied", 403);
        using var permit = maintenance.TryEnterBackgroundOperation();
        if (permit == null) return Resp<object>.Fail("maintenance", 409);
        using var rootLease = MediaRootOwnershipLease.TryRead(db);
        if (rootLease == null) return Resp<object>.Fail("library roots busy", 409);
        if (!await db.MediaLibraryRootDrafts.AsNoTracking().AnyAsync(d => d.Id == draftId && d.LibraryId == id, ct))
            return Resp<object>.Fail("root draft not found", 404);
        var grant = await db.MediaRootPilots.AsNoTracking().SingleOrDefaultAsync(g => g.DraftId == draftId && g.LibraryId == id, ct);
        if (await AdditionalRenameExecutionLedger.BlocksRootAsync(db,id,draftId,ct))
            return Resp<object>.Ok(PilotView(grant, "review_required", grant?.OwnerId == owner));
        if (grant == null) return Resp<object>.Ok(PilotView(null, "not_indexed"));
        if (!grant.Enabled) return Resp<object>.Ok(PilotView(grant, "disabled", grant.OwnerId == owner));
        if (grant.OwnerId != owner) return Resp<object>.Ok(PilotView(grant, "restricted"));
        var current = await CurrentPilotContext(id, draftId, db, mount, ct);
        return Resp<object>.Ok(PilotView(grant, current != null && PilotMatches(grant, current) ? "ready" : "requires_reindex", details: true));
    }

    private static async Task<Resp<object>> PreviewPilotAsync(long id, long draftId, PilotPreviewInput? input, ClaimsPrincipal principal,
        OpenListDbContext db, MountService mount, IOperationMaintenanceGate maintenance, CancellationToken ct)
    {
        var owner = principal.ToUser().Id;
        if (owner <= 0) return Resp<object>.Fail("permission denied", 403);
        using var permit = maintenance.TryEnterBackgroundOperation();
        if (permit == null) return Resp<object>.Fail("maintenance", 409);
        using var rootLease = MediaRootOwnershipLease.TryRead(db);
        if (rootLease == null) return Resp<object>.Fail("library roots busy", 409);
        var current = await CurrentPilotContext(id, draftId, db, mount, ct);
        if (current == null) return Resp<object>.Fail("pilot requires a valid reserved Local root in a private library", 409);
        var grant = await db.MediaRootPilots.AsNoTracking().SingleOrDefaultAsync(g => g.DraftId == draftId, ct);
        if (grant is { Enabled: true } && grant.OwnerId != owner) return Resp<object>.Fail("pilot owned by another administrator", 403);
        var syncCanonical = input?.SyncCanonical == true;
        if (syncCanonical && (grant is not { Enabled: true, CanonicalGeneration: not null } ||
            grant.OwnerId != owner || grant.CanonicalGeneration != grant.Generation))
            return Resp<object>.Fail("combined refresh requires an already canonical source owned by this administrator", 409);
        var previewId = Guid.NewGuid().ToString("N");
        PilotPlans.Set(previewId, new PilotPlan(owner, id, draftId, Digest(JsonSerializer.Serialize(current.State)),
            PilotContract(current), grant?.Generation, grant?.CanonicalGeneration, current.Scope, syncCanonical),
            new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(5)));
        return Resp<object>.Ok(new { previewId, draftId, libraryId = id, path = current.Draft.Path,
            refresh = grant is { Enabled: true }, canonical = syncCanonical, readOnly = true, maxFiles = PilotMaxFiles });
    }

    private static bool PlanMatches(PilotPlan plan, PilotContext current, MediaRootPilot? grant) =>
        plan.RootSnapshot == Digest(JsonSerializer.Serialize(current.State)) && plan.Contract == PilotContract(current) &&
        plan.Scope == current.Scope && plan.PreviousGeneration == grant?.Generation &&
        plan.PreviousCanonicalGeneration == grant?.CanonicalGeneration &&
        (grant is not { Enabled: true } || grant.OwnerId == plan.Owner) &&
        (!plan.SyncCanonical || (grant is { Enabled: true, CanonicalGeneration: not null } &&
            grant.OwnerId == plan.Owner && grant.CanonicalGeneration == grant.Generation));

    private static async Task<Resp<object>> ConfirmPilotAsync(long id, long draftId, Confirmation input,
        ClaimsPrincipal principal, OpenListDbContext db, MountService mount, MediaLibraryScanner scanner,
        IOperationMaintenanceGate maintenance, CancellationToken requestCt)
    {
        var owner = principal.ToUser().Id;
        if (owner <= 0) return Resp<object>.Fail("permission denied", 403);
        if (!Guid.TryParseExact(input.PreviewId, "N", out _) || !Guid.TryParse(input.RequestId, out var requestGuid))
            return Resp<object>.Fail("invalid request", 400);
        using var permit = maintenance.TryEnterBackgroundOperation();
        if (permit == null) return Resp<object>.Fail("maintenance", 409);
        await Gate.WaitAsync(requestCt);
        try
        {
            using var rootLease = MediaRootOwnershipLease.TryWrite(db);
            if (rootLease == null) return Resp<object>.Fail("library roots busy", 409);
            using var libraryLease = MediaLibraryLease.TryAcquire(db, id);
            if (libraryLease == null) return Resp<object>.Fail("library busy", 409);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(requestCt);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var ct = timeout.Token;
            var requestKey = "root-pilot:" + requestGuid.ToString("N");
            var fingerprint = Digest(JsonSerializer.Serialize(new { id, draftId, input.PreviewId }));
            var receipt = await db.Set<MediaDecision>().AsNoTracking().SingleOrDefaultAsync(r =>
                r.UserId == owner && r.RequestId == requestKey, ct);
            var current = await CurrentPilotContext(id, draftId, db, mount, ct);
            var grant = await db.MediaRootPilots.AsNoTracking().SingleOrDefaultAsync(g => g.DraftId == draftId, ct);
            if (receipt != null)
                return receipt.Input == fingerprint && grant is { OwnerId: var actualOwner } && actualOwner == owner &&
                    receipt.Result == grant.Generation && current != null && PilotMatches(grant, current)
                    ? Resp<object>.Ok(PilotView(grant, "ready", true))
                    : Resp<object>.Fail("request stale or conflicting; preview again", 409);
            if (!PilotPlans.TryGetValue<PilotPlan>(input.PreviewId, out var plan) || plan == null ||
                plan.Owner != owner || plan.LibraryId != id || plan.DraftId != draftId || current == null ||
                !PlanMatches(plan, current, grant)) return Resp<object>.Fail("pilot source changed or preview expired", 409);

            var path = current.Draft.Path;
            var root = new MediaScanRoot("pilot:" + draftId, path, current.Draft.ReservationIdentity, current.Draft.ReservationVersion);
            var catalog = await MediaRootMountCatalog.LoadAsync(db, ct);
            var snapshot = InspectionMount(root, catalog, mount);
            if (snapshot.ConfigurationDigest != plan.Scope.Configuration || snapshot.RuntimeDigest != plan.Scope.Runtime ||
                !MediaLibraryFilter.TryCreate(current.Library.IncludeRegexes, current.Library.ExcludeRegexes, path, out var filter, out _))
                throw new InspectionFault("source_changed");

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new List<MediaFileCandidate>();
            var files = new List<MediaFileCandidate>();
            long totalChars = 0, bytes = 0;
            var reads = 0;
            async Task Validate(CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (++reads > InspectionMaxReadChecks) throw new InspectionFault("inspection_limit");
                var live = await MediaRootMountCatalog.LoadAsync(db, token);
                if (!PilotLocal(mount, path) || live.DisabledBoundary(path) is not null || live.HasConfiguredChild(path) ||
                    !MediaCleanupService.NoLocalLink(mount, path, true) || !mount.Root.DirectoryExists(new UPath(path)) ||
                    mount.ValidateScope(snapshot, live.Enabled).State != MountScopeStates.Ok)
                    throw new InspectionFault("source_changed");
            }
            bool AcceptPath(string candidate)
            {
                if (!MediaScanRootPlan.Contains(path, candidate) || !seen.Add(candidate) ||
                    seen.Count > InspectionMaxEntries + 1 || (totalChars += candidate.Length) > InspectionMaxPathChars ||
                    candidate.Length > 8192 || candidate.Count(c => c == '/') - path.Count(c => c == '/') > InspectionMaxDepth ||
                    !MediaCleanupService.NoLocalLink(mount, candidate, true))
                    throw new InspectionFault("unsafe_entry_or_limit");
                return true;
            }
            Task Collect(IReadOnlyList<MediaFileCandidate> batch, CancellationToken token)
            {
                foreach (var file in batch)
                {
                    token.ThrowIfCancellationRequested();
                    if (file.Size < 0 || files.Count >= PilotMaxFiles || file.Path.Length <= path.Length + 1 ||
                        !ValidPilotRelativePath(file.Path[(path.Length + 1)..]))
                        throw new InspectionFault("pilot_file_limit");
                    bytes = checked(bytes + file.Size);
                    files.Add(file);
                }
                return Task.CompletedTask;
            }
            await Validate(ct);
            var coverage = await scanner.WalkAsync(path, pending, new MediaScanProgress(), ct,
                sidecars: null, onBatch: Collect, filter: filter, ownsPath: AcceptPath, validateRead: Validate);
            await Collect(pending, ct);
            await Validate(ct);
            if (coverage.Directories < 1) throw new InspectionFault("unverified_empty");
            // Recheck full source/contract and prior generation after actual traversal.
            // Failed/cancelled refresh never publishes a partial replacement.
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var fresh = await CurrentPilotContext(id, draftId, db, mount, ct);
            var row = await db.MediaRootPilots.SingleOrDefaultAsync(g => g.DraftId == draftId, ct);
            if (fresh == null || !PlanMatches(plan, fresh, row))
                return Resp<object>.Fail("pilot source changed; preview again", 409);
            if (row != null)
                await db.MediaRootPilotFiles.Where(f => f.DraftId == draftId).ExecuteDeleteAsync(ct);
            else { row = new MediaRootPilot { DraftId = draftId }; db.MediaRootPilots.Add(row); }
            row.LibraryId = id; row.OwnerId = owner; row.Enabled = true; row.Generation = Guid.NewGuid().ToString("N");
            row.ReservationIdentity = fresh.Draft.ReservationIdentity!; row.ReservationVersion = fresh.Draft.ReservationVersion;
            row.PrimaryIdentity = fresh.Primary.Identity; row.PrimaryVersion = fresh.Primary.Version;
            row.ConfigurationDigest = fresh.Scope.Configuration; row.RuntimeDigest = fresh.Scope.Runtime; row.ContractDigest = PilotContract(fresh);
            row.IndexedAt = DateTimeOffset.UtcNow; row.FileCount = files.Count; row.Bytes = bytes;
            db.MediaRootPilotFiles.AddRange(files.OrderBy(f => f.Path, StringComparer.Ordinal).Select((f, index) => new MediaRootPilotFile
            {
                DraftId = draftId, Ordinal = index + 1, RelativePath = f.Path[(path.Length + 1)..],
                Size = f.Size, ModifiedUtcTicks = f.Modified.UtcTicks,
            }));
            db.Add(new MediaDecision { UserId = owner, RequestId = requestKey, Input = fingerprint, Result = row.Generation });
            await db.SaveChangesAsync(ct);
            if (plan.SyncCanonical)
            {
                var error = await ProjectCanonicalAsync(id, draftId, row, fresh, db, mount, ct);
                if (error != null) return Resp<object>.Fail(error, 409);
            }
            await Validate(ct);
            var final = await CurrentPilotContext(id, draftId, db, mount, ct);
            if (final == null || !PilotMatches(row, final)) return Resp<object>.Fail("pilot source changed; preview again", 409);
            await tx.CommitAsync(ct);
            PilotPlans.Remove(input.PreviewId);
            return Resp<object>.Ok(PilotView(row, "ready", true));
        }
        catch (InspectionFault ex) { return Resp<object>.Fail("pilot incomplete: " + ex.Message, 409); }
        catch (MediaScanIncompleteException ex) { return Resp<object>.Fail("pilot incomplete: " + ex.Code, 409); }
        catch (OperationCanceledException) when (!requestCt.IsCancellationRequested) { return Resp<object>.Fail("pilot timed out", 409); }
        catch (OperationCanceledException) { throw; }
        catch (DbUpdateException) { return Resp<object>.Fail("pilot changed; preview again", 409); }
        catch (DbException) { return Resp<object>.Fail("pilot changed; preview again", 409); }
        catch (Exception) { return Resp<object>.Fail("pilot unavailable", 409); }
        finally { Gate.Release(); }
    }

    private static async Task<Resp<object>> DisablePilotAsync(long id, long draftId, ClaimsPrincipal principal,
        OpenListDbContext db, IOperationMaintenanceGate maintenance, CancellationToken ct)
    {
        if (principal.ToUser().Id <= 0) return Resp<object>.Fail("permission denied", 403);
        using var permit = maintenance.TryEnterBackgroundOperation();
        if (permit == null) return Resp<object>.Fail("maintenance", 409);
        await Gate.WaitAsync(ct);
        try
        {
            using var rootLease = MediaRootOwnershipLease.TryWrite(db);
            if (rootLease == null) return Resp<object>.Fail("library roots busy", 409);
            using var libraryLease = MediaLibraryLease.TryAcquire(db, id);
            if (libraryLease == null) return Resp<object>.Fail("library busy", 409);
            var row = await db.MediaRootPilots.SingleOrDefaultAsync(g => g.DraftId == draftId && g.LibraryId == id, ct);
            if (row == null) return Resp<object>.Fail("pilot not found", 404);
            if (row.Enabled) { row.Enabled = false; row.Generation = Guid.NewGuid().ToString("N"); await db.SaveChangesAsync(ct); }
            return Resp<object>.Ok(PilotView(row, "disabled", row.OwnerId == principal.ToUser().Id));
        }
        catch (DbUpdateException) { return Resp<object>.Fail("pilot changed; retry", 409); }
        finally { Gate.Release(); }
    }

    private static async Task<(MediaRootPilot Grant, PilotContext Context)?> ResolvePilot(long id, long draftId, string generation,
        long owner, OpenListDbContext db, MountService mount, CancellationToken ct)
    {
        if (owner <= 0 || !Guid.TryParseExact(generation, "N", out _)) return null;
        var grant = await db.MediaRootPilots.AsNoTracking().SingleOrDefaultAsync(g =>
            g.LibraryId == id && g.DraftId == draftId && g.OwnerId == owner && g.Enabled && g.Generation == generation, ct);
        if (grant == null) return null;
        var current = await CurrentPilotContext(id, draftId, db, mount, ct);
        return current != null && PilotMatches(grant, current) ? (grant, current) : null;
    }

    private static async Task<Resp<object>> ListPilotFilesAsync(long id, long draftId, string generation,
        int? page, int? perPage, ClaimsPrincipal principal, OpenListDbContext db, MountService mount,
        IOperationMaintenanceGate maintenance, CancellationToken ct)
    {
        using var permit = maintenance.TryEnterBackgroundOperation();
        if (permit == null) return Resp<object>.Fail("maintenance", 409);
        using var rootLease = MediaRootOwnershipLease.TryRead(db);
        if (rootLease == null) return Resp<object>.Fail("library roots busy", 409);
        var valid = await ResolvePilot(id, draftId, generation, principal.ToUser().Id, db, mount, ct);
        if (valid == null) return Resp<object>.Fail("pilot unavailable; reindex required", 409);
        var size = Math.Clamp(perPage ?? 30, 1, 100);
        var selected = Math.Clamp(page ?? 1, 1, 10000);
        var rows = await db.MediaRootPilotFiles.AsNoTracking().Where(f => f.DraftId == draftId)
            .OrderBy(f => f.Ordinal).Skip((selected - 1) * size).Take(size).ToArrayAsync(ct);
        var offset = (selected - 1) * size;
        var expected = Math.Clamp(valid.Value.Grant.FileCount - offset, 0, size);
        if (rows.Length != expected || rows.Where((row, index) => row.Ordinal != offset + index + 1).Any() ||
            rows.Any(f => !ValidPilotRelativePath(f.RelativePath) || f.Size < 0 || f.ModifiedUtcTicks < DateTime.MinValue.Ticks ||
                f.ModifiedUtcTicks > DateTime.MaxValue.Ticks || !MediaScanRootPlan.Contains(valid.Value.Context.Draft.Path,
                    valid.Value.Context.Draft.Path + "/" + f.RelativePath)) ||
            await ResolvePilot(id, draftId, generation, principal.ToUser().Id, db, mount, ct) == null)
            return Resp<object>.Fail("pilot unavailable; reindex required", 409);
        return Resp<object>.Ok(new { page = selected, perPage = size, total = valid.Value.Grant.FileCount,
            generation, content = rows.Select(f => new { ordinal = f.Ordinal, relativePath = f.RelativePath, size = f.Size,
                modifiedUtc = new DateTimeOffset(f.ModifiedUtcTicks, TimeSpan.Zero),
                path = valid.Value.Context.Draft.Path + "/" + f.RelativePath }).ToArray() });
    }

    private static bool ValidPilotRelativePath(string path) => !string.IsNullOrEmpty(path) && path.Length <= 8192 &&
        !path.StartsWith('/') && !path.Contains(':') && MediaScanRootPlan.IsCanonicalPath("/" + path);

    private static async Task<IResult> StreamPilotFileAsync(long id, long draftId, string generation, int ordinal,
        HttpContext http, ClaimsPrincipal principal, OpenListDbContext db, MountService mount,
        IOperationMaintenanceGate maintenance, CancellationToken ct)
    {
        using var permit = maintenance.TryEnterBackgroundOperation();
        if (permit == null) return Results.NotFound();
        using var rootLease = MediaRootOwnershipLease.TryRead(db);
        if (rootLease == null) return Results.NotFound();
        var valid = await ResolvePilot(id, draftId, generation, principal.ToUser().Id, db, mount, ct);
        if (valid == null || ordinal < 1 || ordinal > valid.Value.Grant.FileCount) return Results.NotFound();
        var file = await db.MediaRootPilotFiles.AsNoTracking().SingleOrDefaultAsync(f => f.DraftId == draftId && f.Ordinal == ordinal, ct);
        if (file == null || file.Size < 0 || !ValidPilotRelativePath(file.RelativePath) ||
            file.ModifiedUtcTicks < DateTime.MinValue.Ticks || file.ModifiedUtcTicks > DateTime.MaxValue.Ticks) return Results.NotFound();
        var root = valid.Value.Context.Draft.Path;
        var path = root + "/" + file.RelativePath;
        if (!MediaScanRootPlan.Contains(root, path) || !PilotLocal(mount, path) ||
            !MediaNaming.IsVideoFile(Path.GetFileName(path)) || !MediaCleanupService.NoLocalLink(mount, path, false) ||
            mount.FindDriverForPath(path) is not IFileSystemLocalPath local ||
            !local.TryMapLocalPath(mount.ToDriverRelativePath(path), out var physical)) return Results.NotFound();
        FileStream? stream = null;
        try
        {
            var info = new FileInfo(physical);
            if (!info.Exists || info.Length != file.Size || info.LastWriteTimeUtc.Ticks != file.ModifiedUtcTicks)
                return Results.NotFound();
            stream = new FileStream(physical, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
            info.Refresh();
            if (stream.Length != file.Size || info.LastWriteTimeUtc.Ticks != file.ModifiedUtcTicks ||
                !MediaCleanupService.NoLocalLink(mount, path, false) ||
                await ResolvePilot(id, draftId, generation, principal.ToUser().Id, db, mount, ct) == null)
            {
                await stream.DisposeAsync();
                return Results.NotFound();
            }
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers["Referrer-Policy"] = "no-referrer";
            http.Response.Headers["X-Content-Type-Options"] = "nosniff";
            return Results.Stream(stream, PilotMime.TryGetContentType(path, out var mime) ? mime : "application/octet-stream",
                lastModified: new DateTimeOffset(file.ModifiedUtcTicks, TimeSpan.Zero), enableRangeProcessing: true);
        }
        catch (OperationCanceledException) { if (stream != null) await stream.DisposeAsync(); throw; }
        catch (Exception) { if (stream != null) await stream.DisposeAsync(); return Results.NotFound(); }
    }
}
