using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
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
    // A dry-run uses the actual paged scanner, but may never use a MediaScanSession,
    // persist a MediaItem/MediaFile, create a normal scan log, or authorize playback.
    private const int InspectionMaxEntries = 25000;
    private const int InspectionMaxDepth = 64;
    private const int InspectionMaxPathChars = 4_000_000;
    private const int InspectionMaxReadChecks = 6000;
    private const string InspectionMarker = "root-inspection-v1:";
    internal sealed record InspectionRootSummary(string Key, string Path, string Kind, int Directories,
        int Entries, int Videos, long Bytes, int FilteredVideos, int SkippedBoundaries);
    internal sealed record InspectionReport(string Id, long LibraryId, DateTimeOffset CompletedAt,
        string Status, InspectionRootSummary[] Roots, bool CanActivate = false);
    private sealed record InspectionRootProof(MediaRootCoverageProof Scope, string CandidateMetadataDigest);
    private sealed record InspectionSource(MediaScanRoot Root, Draft? Draft, MountScopeSnapshot Mount);
    private sealed record InspectionContract(string Identity, long Version, MediaLibraryType Type,
        string? Include, string? Exclude, string? SeriesFolders);
    private sealed record InspectionEvidence(string RootSnapshotDigest, string ContractDigest, InspectionRootProof[] Roots);
    private sealed class InspectionFault(string code) : Exception(code);

    private static string InspectionPrefix(long libraryId) => $"root-inspection:{libraryId.ToString(System.Globalization.CultureInfo.InvariantCulture)}:";
    private static string Digest(string input) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
    private static InspectionContract Contract(MediaLibrary library) =>
        new(library.RootIdentity, library.RootVersion, library.Type, library.IncludeRegexes, library.ExcludeRegexes, library.SeriesFoldersJson);

    private static bool ValidReservedSource(Draft draft, Root primary) =>
        draft.Reserved && draft.ReservedAt != null && draft.ReservedBy > 0 &&
        MediaRootPath.HasValidIdentity(draft.ReservationIdentity, draft.ReservationVersion) &&
        draft.ReservationPrimaryIdentity == primary.Identity && draft.ReservationPrimaryVersion == primary.Version &&
        MediaRootCoverageProof.ValidDigest(draft.ReservationConfigurationDigest) &&
        MediaRootCoverageProof.ValidDigest(draft.ReservationRuntimeDigest);

    private static MountScopeSnapshot InspectionMount(MediaScanRoot root, MediaRootMountCatalog catalog, MountService mount)
    {
        if (!catalog.HasEnabledAncestor(root.Path) || catalog.DisabledBoundary(root.Path) is not null ||
            !MediaCleanupService.NoLocalLink(mount, root.Path, true) || !mount.Root.DirectoryExists(new UPath(root.Path)))
            throw new InspectionFault("source_unavailable");
        var scope = mount.CaptureScope(root.Path, catalog.Enabled);
        if (scope.State != MountScopeStates.Ok || !MediaRootCoverageProof.ValidDigest(scope.ConfigurationDigest) ||
            !MediaRootCoverageProof.ValidDigest(scope.RuntimeDigest))
            throw new InspectionFault("source_unavailable");
        return scope;
    }

    private static async Task<Resp<InspectionReport>> InspectRootsAsync(long id, ClaimsPrincipal principal,
        OpenListDbContext db, MountService mount, MediaLibraryScanner scanner,
        IOperationMaintenanceGate maintenance, CancellationToken requestCt)
    {
        var owner = principal.ToUser().Id;
        if (owner <= 0) return Resp<InspectionReport>.Fail("permission denied", 403);
        using var permit = maintenance.TryEnterBackgroundOperation();
        if (permit == null) return Resp<InspectionReport>.Fail("maintenance", 409);
        using var rootLease = MediaRootOwnershipLease.TryRead(db);
        if (rootLease == null) return Resp<InspectionReport>.Fail("library roots busy", 409);
        using var libraryLease = MediaLibraryLease.TryAcquire(db, id);
        if (libraryLease == null) return Resp<InspectionReport>.Fail("library busy", 409);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(requestCt);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        try
        {
            var state = await ReadAsync(db, ct);
            var stateDigest = Digest(JsonSerializer.Serialize(state));
            var primary = state.Primary.SingleOrDefault(r => r.Id == id);
            var lib = await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(l => l.Id == id, ct);
            if (primary == null || lib == null) return Resp<InspectionReport>.Fail("library not found", 404);
            var contract = Contract(lib);
            if (!MediaRootPath.HasValidIdentity(primary.Identity, primary.Version) ||
                contract.Identity != primary.Identity || contract.Version != primary.Version || lib.Path != primary.Path)
                throw new InspectionFault("root_conflict");
            var drafts = state.Drafts.Where(d => d.LibraryId == id && d.Reserved).OrderBy(d => d.Id).ToArray();
            if (drafts.Length == 0) return Resp<InspectionReport>.Fail("reserve an additional root before inspection", 409);
            if (drafts.Length > 32 || drafts.Any(d => !ValidReservedSource(d, primary)))
                throw new InspectionFault("reservation_changed");
            var plan = MediaScanRootPlan.Create(new[] { new MediaScanRoot($"primary:{id}", primary.Path, primary.Identity, primary.Version) }
                .Concat(drafts.Select(d => new MediaScanRoot($"reservation:{d.Id}", d.Path, d.ReservationIdentity, d.ReservationVersion))));
            var roots = await MediaActiveRootResolver.CaptureAsync(db, ct);
            if (!roots.OwnsForMutation(id, primary.Path)) throw new InspectionFault("root_conflict");
            var reservedPaths = roots.Snapshot().Where(r => r.Reservation).Select(r => r.Path).ToArray();
            var catalog = await MediaRootMountCatalog.LoadAsync(db, ct);
            var sources = new List<InspectionSource>();
            foreach (var root in plan.Roots)
            {
                var draft = drafts.SingleOrDefault(d => $"reservation:{d.Id}" == root.Key);
                var snapshot = InspectionMount(root, catalog, mount);
                if (draft != null)
                {
                    // Fresh manual inspection can recapture runtime epoch after restart;
                    // changed durable configuration still requires a new reservation.
                    var fresh = await GetReservationProofAsync(state, draft, db, mount, ct);
                    if (fresh == null || fresh.Configuration != draft.ReservationConfigurationDigest ||
                        fresh.Configuration != snapshot.ConfigurationDigest || fresh.Runtime != snapshot.RuntimeDigest)
                        throw new InspectionFault("reservation_changed");
                }
                else if (MediaRootReservations.LocalOverlap(mount, root.Path, reservedPaths))
                    throw new InspectionFault("root_conflict");
                sources.Add(new(root, draft, snapshot));
            }

            var summaries = new List<InspectionRootSummary>();
            var proofs = new List<InspectionRootProof>();
            var totalEntries = 0;
            long totalPathChars = 0;
            var readChecks = 0;

            async Task ValidateSource(InspectionSource source, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (++readChecks > InspectionMaxReadChecks) throw new InspectionFault("inspection_limit");
                var current = await MediaRootMountCatalog.LoadAsync(db, token);
                if (current.DisabledBoundary(source.Root.Path) is not null ||
                    source.Draft != null && current.HasConfiguredChild(source.Root.Path) ||
                    !MediaCleanupService.NoLocalLink(mount, source.Root.Path, true) || !mount.Root.DirectoryExists(new UPath(source.Root.Path)) ||
                    source.Draft == null && MediaRootReservations.LocalOverlap(mount, source.Root.Path, reservedPaths) ||
                    mount.ValidateScope(source.Mount, current.Enabled).State != MountScopeStates.Ok)
                    throw new InspectionFault("source_changed");
            }

            foreach (var source in sources)
            {
                var root = source.Root;
                if (!MediaLibraryFilter.TryCreate(contract.Include, contract.Exclude, root.Path, out var filter, out _))
                    throw new InspectionFault("invalid_filter");
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var hashes = new List<string>();
                var candidates = new List<MediaFileCandidate>();
                var skipped = 0;
                var files = 0;
                long bytes = 0;

                bool OwnsForInspection(string path)
                {
                    if (++totalEntries > InspectionMaxEntries + sources.Count ||
                        (totalPathChars += path.Length) > InspectionMaxPathChars ||
                        path.Length > 8192 || path.Count(c => c == '/') - root.Path.Count(c => c == '/') > InspectionMaxDepth)
                        throw new InspectionFault("inspection_limit");
                    if (!MediaScanRootPlan.Contains(root.Path, path) || !seen.Add(path))
                        throw new InspectionFault("invalid_or_ambiguous_entry");
                    if (source.Draft == null && !roots.Owns(id, root.Key, path))
                    {
                        skipped++;
                        return false;
                    }
                    // Strict inspection aborts instead of silently skipping a symlink or
                    // a known physical alias into any reservation.
                    if (!MediaCleanupService.NoLocalLink(mount, path, true) ||
                        source.Draft == null && MediaRootReservations.LocalOverlap(mount, path, reservedPaths))
                        throw new InspectionFault("unsafe_or_linked_entry");
                    return true;
                }
                Task CountBatch(IReadOnlyList<MediaFileCandidate> batch, CancellationToken token)
                {
                    foreach (var entry in batch)
                    {
                        token.ThrowIfCancellationRequested();
                        if (entry.Size < 0) throw new InspectionFault("invalid_entry");
                        files++;
                        bytes = checked(bytes + entry.Size);
                        hashes.Add(Digest(JsonSerializer.Serialize(new { entry.Path, entry.Size, ModifiedUtcTicks = entry.Modified.UtcTicks })));
                    }
                    return Task.CompletedTask;
                }
                await ValidateSource(source, ct);
                var coverage = await scanner.WalkAsync(root.Path, candidates, new MediaScanProgress(), ct,
                    sidecars: null, onBatch: CountBatch, filter: filter, ownsPath: OwnsForInspection,
                    validateRead: token => ValidateSource(source, token));
                await CountBatch(candidates, ct);
                await ValidateSource(source, ct);
                if (coverage.Directories < 1 || coverage.IsEmpty && source.Draft == null &&
                    await db.MediaItems.IgnoreQueryFilters().AsNoTracking().AnyAsync(i => i.LibraryId == id, ct))
                    throw new InspectionFault("unverified_empty");
                // Only qualified video metadata enters the digest; no file contents,
                // filenames or sidecar payloads are persisted in the evidence.
                var evidence = new MediaRootCoverageProof(root.Key, root.Path, root.RootIdentity!, root.RootVersion,
                    source.Mount.ConfigurationDigest!, source.Mount.RuntimeDigest!);
                proofs.Add(new(evidence, Digest(string.Join('\n', hashes.Order(StringComparer.Ordinal)))));
                summaries.Add(new(root.Key, root.Path, source.Draft == null ? "primary" : "reserved",
                    coverage.Directories, coverage.Entries, files, bytes, coverage.ExcludedVideos, skipped));
            }

            // One complete all-root result or nothing. Recheck root configuration and
            // every mount again before recording; history cannot grant any authority.
            var currentState = await ReadAsync(db, ct);
            var currentLibrary = await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(l => l.Id == id, ct);
            if (Digest(JsonSerializer.Serialize(currentState)) != stateDigest ||
                currentLibrary == null || Contract(currentLibrary) != contract || currentLibrary.Path != lib.Path)
                throw new InspectionFault("root_changed");
            foreach (var source in sources)
            {
                await ValidateSource(source, ct);
                if (source.Draft is { } draft)
                {
                    var fresh = await GetReservationProofAsync(currentState, draft, db, mount, ct);
                    if (fresh == null || fresh.Configuration != source.Mount.ConfigurationDigest ||
                        fresh.Runtime != source.Mount.RuntimeDigest) throw new InspectionFault("reservation_changed");
                }
            }
            var result = new InspectionReport(Guid.NewGuid().ToString("N"), id, DateTimeOffset.UtcNow,
                "complete_read_only", summaries.ToArray());
            db.Add(new MediaDecision { UserId = owner, RequestId = InspectionPrefix(id) + result.Id,
                Input = InspectionMarker + JsonSerializer.Serialize(new InspectionEvidence(stateDigest, Digest(JsonSerializer.Serialize(contract)), proofs.ToArray())),
                Result = JsonSerializer.Serialize(result) });
            await db.SaveChangesAsync(ct);
            return Resp<InspectionReport>.Ok(result);
        }
        catch (InspectionFault ex) { return Resp<InspectionReport>.Fail("root_inspection_incomplete: " + ex.Message, 409); }
        catch (MediaScanIncompleteException ex) { return Resp<InspectionReport>.Fail("root_inspection_incomplete: " + ex.Code, 409); }
        catch (OperationCanceledException) when (!requestCt.IsCancellationRequested)
        { return Resp<InspectionReport>.Fail("root_inspection_incomplete: inspection_limit", 409); }
        catch (OperationCanceledException) { throw; }
        catch (ArgumentException) { return Resp<InspectionReport>.Fail("root_inspection_incomplete: root_conflict", 409); }
        catch (Exception) { return Resp<InspectionReport>.Fail("root_inspection_incomplete: unavailable", 409); }
    }

    private static async Task<Resp<InspectionReport?>> LatestRootInspectionAsync(long id, ClaimsPrincipal principal,
        OpenListDbContext db, CancellationToken ct)
    {
        var owner = principal.ToUser().Id;
        if (owner <= 0) return Resp<InspectionReport?>.Fail("permission denied", 403);
        if (!await db.MediaLibraries.AsNoTracking().AnyAsync(l => l.Id == id, ct))
            return Resp<InspectionReport?>.Fail("library not found", 404);
        var prefix = InspectionPrefix(id);
        var row = await db.Set<MediaDecision>().AsNoTracking()
            .Where(d => d.UserId == owner && d.RequestId.StartsWith(prefix) && d.Input.StartsWith(InspectionMarker))
            .OrderByDescending(d => d.Id).FirstOrDefaultAsync(ct);
        if (row == null) return Resp<InspectionReport?>.Ok(null);
        try
        {
            var report = JsonSerializer.Deserialize<InspectionReport>(row.Result);
            if (report == null || report.LibraryId != id || report.Roots is not { Length: >= 2 and <= 33 })
                return Resp<InspectionReport?>.Fail("inspection evidence unavailable", 409);
            return Resp<InspectionReport?>.Ok(report with { Status = "historical_read_only", CanActivate = false });
        }
        catch (JsonException) { return Resp<InspectionReport?>.Fail("inspection evidence unavailable", 409); }
    }
}
