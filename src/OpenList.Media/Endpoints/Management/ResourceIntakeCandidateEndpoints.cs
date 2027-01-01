using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Cors;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Drivers;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Media.Endpoints;

internal sealed record ResourceIntakePreviewInput(string Origin, string[]? Paths = null, long? DownloadId = null, long? AfterFileId = null);
internal sealed record ResourceIntakeReviewInput(Guid PreviewId, Guid[]? CandidateIds);

internal static partial class ResourceGraphManagementEndpoints
{
    private static readonly MemoryCache IntakeCandidatePlans = new(new MemoryCacheOptions { SizeLimit = 32 });
    private const int IntakeMaxCandidates = 100, IntakeMaxEntries = 2000, IntakeMaxDepth = 32;
    private sealed record IntakeDownload(long Id, long LibraryId, string TargetDirectory, DateTimeOffset Completed,
        DateTimeOffset Updated, DateTimeOffset? Ingested);
    private sealed record IntakeContext(TargetSnapshot Target, string Contract, string Meta, IntakeDownload? Download);
    private sealed record IntakeObservation(string Path, long Size, long Stamp, long StorageId, string StorageIdentity,
        string Configuration, string Runtime, NativeSourceVersion Native, long? ItemId, long? FileId,
        long? FileRevision, Guid? CatalogPathId, long? CatalogRevision, string State);
    private sealed record IntakeRow(Guid CandidateId, IntakeObservation Observation);
    private sealed record IntakeCandidatePlan(long LibraryId, string Origin, IntakeContext Context, IntakeRow[] Rows,
        long Owner, ContentPlaybackAuthProof Auth, DateTimeOffset ExpiresAt, long StartStamp);
    private sealed class IntakeCandidateFault(string reason) : Exception(reason);
    private static string IntakeDigest<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    private static bool IntakePathValid(string? path) => path != null && path.Length <= 4096 &&
        MediaScanRootPlan.IsCanonicalPath(path) && path.Split('/').Skip(1).All(p =>
            p.IndexOfAny(['<', '>', ':', '"', '|', '?', '*']) < 0 && p.TrimEnd(' ', '.') == p);
    private static bool IntakeLocal(MountService mount, string path) =>
        mount.FindDriverForPath(path)?.GetType().FullName == "OpenList.Drivers.Local.LocalDriver" &&
        MediaCleanupService.NoLocalLink(mount, path, true);

    internal static void MapResourceIntakeCandidates(this RouteGroupBuilder manage)
    {
        var group = manage.MapGroup("/resource-intake").WithMetadata(new DisableCorsAttribute());
        group.MapGet("/status", async (HttpContext http, OpenListDbContext db) =>
        {
            NoCache(http);
            if (await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db) == null)
                return Fail("resource_graph_unauthorized", 403);
            return Success(new { enabled = Enabled(http) && OperatingSystem.IsWindows(),
                origins = new[] { "scan_preview", "manual_selection", "completed_download", "legacy_backfill" },
                schedulerHook = Enabled(http)&&http.RequestServices.GetRequiredService<ResourceGraphRuntime>().BackgroundDiscoveryEnabled&&OperatingSystem.IsWindows(), downloadHook = Enabled(http)&&http.RequestServices.GetRequiredService<ResourceGraphRuntime>().BackgroundDiscoveryEnabled&&OperatingSystem.IsWindows(), readOnly = true, associationAllowed = false, queueAllowed = Enabled(http) && OperatingSystem.IsWindows(), decisionAllowed = Enabled(http) && OperatingSystem.IsWindows() });
        });
        group.MapGet("/libraries/{id:long}/completed-downloads", IntakeCompletedDownloadsAsync);
        group.MapPost("/libraries/{id:long}/preview", IntakeCandidatePreviewAsync);
        group.MapPost("/libraries/{id:long}/review", IntakeCandidateReviewAsync);
        MapResourceAdmissionReview(group);
        MapPluginLanding(group);
        MapIntakeQueue(group);
        MapIntakeDecisions(group);
    }


    private static async Task<Resp<object>> IntakeCompletedDownloadsAsync(long id, HttpContext http,
        OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate)
    {
        NoCache(http);
        if (!Enabled(http) || !OperatingSystem.IsWindows()) return Fail("resource_graph_writes_closed", 403);
        if (id <= 0 || await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db) is not { } auth ||
            auth.Actor.Id <= 0) return Fail("resource_graph_unauthorized", 403);
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var lease = roots == null ? null : MediaLibraryLease.TryAcquire(db, id);
        if (lease == null) return Fail("resource_graph_busy");
        var ct = http.RequestAborted;
        var context = await CaptureIntakeContextAsync(id, null, db, mount, ct);
        if (context == null) return Fail("resource_intake_scope_unverified");
        var rows = await db.MediaDownloads.AsNoTracking().Where(x=>x.LibraryId==id &&
            x.Status==MediaDownloadStatus.Completed && x.CompletedAt != null).OrderByDescending(x=>x.Id).Take(101).ToArrayAsync(ct);
        if(rows.Length > 100) return Fail("resource_intake_limit");
        var options = new List<object>();
        foreach(var row in rows)
        {
            var candidate = await CaptureIntakeContextAsync(id, row.Id, db, mount, ct);
            if(candidate?.Download is not { } download || !IntakeLocal(mount, download.TargetDirectory) ||
                !mount.Root.DirectoryExists(new UPath(download.TargetDirectory))) continue;
            options.Add(new { download.Id, download.TargetDirectory, completedAt=download.Completed, alreadyIngested=download.Ingested != null });
        }
        if(await CaptureIntakeContextAsync(id, null, db, mount, ct)!=context ||
            (await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db))?.Proof != auth.Proof)
            return Fail("resource_intake_scope_changed");
        return Success(new { libraryId=id, downloads=options, readOnly=true });
    }
    private static async Task<IntakeContext?> CaptureIntakeContextAsync(long libraryId, long? downloadId,
        OpenListDbContext db, MountService mount, CancellationToken ct)
    {
        var target = await CaptureTargetAsync(libraryId, db, mount, ct);
        var lib = await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(x => x.Id == libraryId, ct);
        if (target == null || lib == null || !IntakePathValid(target.Root)) return null;
        var metas = await db.Metas.AsNoTracking().OrderBy(x => x.Id).Take(1001).ToArrayAsync(ct);
        if (metas.Length > 1000 || metas.Any(m => !MediaScanRootPlan.IsCanonicalPath(m.Path) ||
            MediaRootReservations.Overlaps(target.Root, m.Path) && (!string.IsNullOrEmpty(m.Password) ||
                !string.IsNullOrEmpty(m.Hide) || m.WebdavPolicy != 0 || m.WebdavRead != 0 ||
                m.WebdavWrite != 0 || m.WebdavManagement != 0))) return null;
        IntakeDownload? download = null;
        if (downloadId.HasValue)
        {
            // Only a server-owned completed record can define this origin. Never accept
            // URL, tool ID, staging path or claimed completion from the client.
            var row = await db.MediaDownloads.AsNoTracking().SingleOrDefaultAsync(x => x.Id == downloadId && x.LibraryId == libraryId, ct);
            if (row == null || row.Status != MediaDownloadStatus.Completed || row.CompletedAt is not { } completed ||
                !IntakePathValid(row.TargetDirectory) || !MediaActiveRootResolver.ContainsIgnoringCase(target.Root, row.TargetDirectory) ||
                row.TargetDirectory.Equals(target.Root, StringComparison.OrdinalIgnoreCase)) return null;
            var ownership = await MediaActiveRootResolver.CaptureAsync(db, ct);
            if (!ownership.OwnsForMutation(libraryId,row.TargetDirectory) || !IntakeLocal(mount,row.TargetDirectory) ||
                !mount.Root.DirectoryExists(new UPath(row.TargetDirectory)) || await MediaRootReservations.OverlapsAsync(db,row.TargetDirectory,ct,mount)) return null;
            download = new IntakeDownload(row.Id, row.LibraryId, row.TargetDirectory, completed, row.UpdatedAt, row.IngestedAt);
        }
        return new IntakeContext(target, IntakeDigest(new { lib.Type, lib.IncludeRegexes, lib.ExcludeRegexes, lib.SeriesFoldersJson }),
            IntakeDigest(metas.Select(m => new { m.Id, m.Path, m.Password, m.PSub, m.Hide, m.HideSub, m.WebdavPolicy,
                m.WebdavRead, m.WebdavWrite, m.WebdavManagement })), download);
    }

    private static async Task<IntakeObservation?> ObserveIntakeAsync(long id, string path,
        OpenListDbContext db, MountService mount, IntakeContext context, CancellationToken ct, PluginLandingQuarantine.Claim? landingClaim=null)
    {
        var lib = await db.MediaLibraries.AsNoTracking().SingleAsync(x => x.Id == id, ct);
        if(landingClaim==null?await PluginLandingQuarantine.BlocksPathAsync(db,mount,path,ct):
            landingClaim.TargetPath!=path||!await PluginLandingQuarantine.MatchesAsync(db,landingClaim,ct))return null;
        var owner = await MediaActiveRootResolver.CaptureAsync(db, ct);
        if (!IntakePathValid(path) || !MediaNaming.IsVideoFile(path) || !owner.OwnsForMutation(id, path) ||
            !MediaLibraryFilter.Create(lib.IncludeRegexes, lib.ExcludeRegexes, lib.Path).IsIncluded(path) ||
            !IntakeLocal(mount, path) ||
            context.Download != null && !MediaActiveRootResolver.ContainsIgnoringCase(context.Download.TargetDirectory, path))
            return null;
        var catalog = await MediaRootMountCatalog.LoadAsync(db, ct);
        if (catalog.DisabledBoundary(path) != null || await MediaRootReservations.OverlapsAsync(db, path, ct, mount)) return null;
        var scope = mount.CaptureScope(path, catalog.Enabled);
        if (scope.State != MountScopeStates.Ok || !MediaRootCoverageProof.ValidDigest(scope.ConfigurationDigest) ||
            !MediaRootCoverageProof.ValidDigest(scope.RuntimeDigest)) return null;
        var storage = catalog.Enabled.Where(x => MediaActiveRootResolver.ContainsIgnoringCase(x.MountPath, path))
            .OrderByDescending(x => x.MountPath.Length).FirstOrDefault();
        var identity = mount.UploadIdentity(path);
        if (storage == null || identity == null || identity != storage.ConfigurationIdentity ||
            mount.FindDriverForPath(path) is not IFileSystemLocalPath driver ||
            !driver.TryMapLocalPath(mount.ToDriverRelativePath(path), out var physical)) return null;
        try
        {
            var vfsPath = new UPath(path);
            if (!mount.Root.FileExists(vfsPath)) return null;
            var entry = mount.Root.GetFileEntry(vfsPath);
            if (entry.Length <= 0) return null;
            var stamp = entry.LastWriteTime.ToUniversalTime().Ticks;
            using var handle = File.OpenHandle(physical, FileMode.Open, FileAccess.Read, FileShare.Read);
            var native = NativeSourceVersionReader.Capture(handle);
            if (native == null || native.Platform != "ntfs" || native.Size != entry.Length ||
                !BoundedNativeSourceHash.CurrentMatches(physical, native) || !IntakeLocal(mount, path) ||
                mount.ValidateScope(scope, catalog.Enabled).State != MountScopeStates.Ok) return null;
            var info = new FileInfo(physical);
            if (!info.Exists || info.Length != native.Size || info.LastWriteTimeUtc.Ticks != stamp) return null;

            // Existing identity is only a possible match; a matching path is not continuity.
            var upper = path.ToUpperInvariant();
            var known = await db.MediaFiles.IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.Path == path || x.Path.ToUpper() == upper).Take(2).ToArrayAsync(ct);
            if (known.Length > 1) return null;
            var file = known.SingleOrDefault();
            if (file != null && (file.SourceRootDraftId != null ||
                await db.MediaSuppressions.AsNoTracking().AnyAsync(x => x.FileId == file.Id, ct) ||
                !await db.MediaItems.IgnoreQueryFilters().AsNoTracking().AnyAsync(x => x.Id == file.ItemId &&
                    x.LibraryId == id && x.SourceRootDraftId == null, ct))) return null;
            var digest = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(upper)));
            var resources = await db.Set<ResourceCatalogEntry>().AsNoTracking()
                .Where(x => x.StorageIdentity == identity && x.ActivePathDigest == digest).Take(2).ToArrayAsync(ct);
            if (resources.Length > 1) return null;
            var resource = resources.SingleOrDefault();
            var stable=GraphNativeIdentity(identity,native,null);
            var priorNative=await db.Set<ResourceNativeIdentity>().AsNoTracking().SingleOrDefaultAsync(x=>x.Driver==stable.Driver&&x.ScopeDigest==stable.ScopeDigest&&x.NativeObjectDigest==stable.ObjectDigest,ct);
            var state = priorNative!=null&&priorNative.ResourceId!=resource?.Id?"native_alias_review":resource != null ? "catalog_path_review" : file != null ? "legacy_path_review" : "unindexed_review";
            return new IntakeObservation(path, info.Length, stamp, storage.StorageId, identity, scope.ConfigurationDigest!,
                scope.RuntimeDigest!, native, file?.ItemId, file?.Id, file?.Revision, resource?.Id, resource?.Revision, state);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        { return null; }
    }

    private static async Task<string[]> FindIntakePathsAsync(long id, string[] requested,
        OpenListDbContext db, MountService mount, MediaLibraryScanner scanner, IntakeContext context, CancellationToken ct)
    {
        var lib = await db.MediaLibraries.AsNoTracking().SingleAsync(x => x.Id == id, ct);
        var roots = await MediaActiveRootResolver.CaptureAsync(db, ct);
        var filter = MediaLibraryFilter.Create(lib.IncludeRegexes, lib.ExcludeRegexes, lib.Path);
        var catalog = await MediaRootMountCatalog.LoadAsync(db, ct);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var count = 0; var readChecks = 0;
        bool Owns(string path)
        {
            ct.ThrowIfCancellationRequested();
            if (++count > IntakeMaxEntries || path.Count(c => c == '/') - lib.Path.Count(c => c == '/') > IntakeMaxDepth)
                throw new IntakeCandidateFault("resource_intake_limit");
            return IntakePathValid(path) && roots.Owns(id, $"primary:{id}", path) &&
                catalog.DisabledBoundary(path) == null && IntakeLocal(mount, path);
        }
        async Task Validate(CancellationToken token)
        {
            if (++readChecks > IntakeMaxEntries || await CaptureIntakeContextAsync(id, context.Download?.Id, db, mount, token) != context)
                throw new IntakeCandidateFault("resource_intake_scope_changed");
        }
        foreach (var path in requested)
        {
            if (!Owns(path)) throw new IntakeCandidateFault("resource_intake_path_unverified");
            await Validate(ct);
            var vfs = new UPath(path);
            if (mount.Root.DirectoryExists(vfs))
            {
                var sink = new List<MediaFileCandidate>();
                await scanner.WalkAsync(path, sink, new MediaScanProgress(), ct, onBatch: (batch, _) =>
                {
                    foreach (var candidate in batch)
                        if (!paths.Add(candidate.Path) || paths.Count > IntakeMaxCandidates)
                            throw new IntakeCandidateFault("resource_intake_limit");
                    return Task.CompletedTask;
                }, batchSize: 20, filter: filter, ownsPath: Owns, validateRead: Validate);
                foreach (var candidate in sink)
                    if (!paths.Add(candidate.Path) || paths.Count > IntakeMaxCandidates)
                        throw new IntakeCandidateFault("resource_intake_limit");
            }
            else if (MediaNaming.IsVideoFile(path) && filter.IsIncluded(path) && mount.Root.FileExists(vfs))
            {
                if (!paths.Add(path) || paths.Count > IntakeMaxCandidates) throw new IntakeCandidateFault("resource_intake_limit");
            }
            else throw new IntakeCandidateFault("resource_intake_path_unverified");
        }
        await Validate(ct);
        return paths.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static object PublicIntakeRow(IntakeRow row) => new { row.CandidateId, row.Observation.Path,
        row.Observation.Size, row.Observation.State, row.Observation.ItemId, row.Observation.FileId,
        catalogPathObserved = row.Observation.CatalogPathId != null, selectable = row.Observation.State != "native_alias_review" };

    private static async Task<Resp<object>> IntakeCandidatePreviewAsync(long id, ResourceIntakePreviewInput input,
        HttpContext http, OpenListDbContext db, MountService mount, MediaLibraryScanner scanner,
        IOperationMaintenanceGate gate, TimeProvider clock)
    {
        NoCache(http);
        if (!Enabled(http) || !OperatingSystem.IsWindows()) return Fail("resource_graph_writes_closed", 403);
        if (id <= 0 || (input.Origin switch
        {
            "scan_preview" => input.Paths is not { Length: > 0 } && input.DownloadId == null && input.AfterFileId==null,
            "manual_selection" => input.DownloadId == null && input.AfterFileId==null && input.Paths is { Length: > 0 and <= 16 } &&
                input.Paths.All(IntakePathValid) && input.Paths.Distinct(StringComparer.OrdinalIgnoreCase).Count() == input.Paths.Length,
            "completed_download" => input.DownloadId > 0 && input.AfterFileId==null && input.Paths is not { Length: > 0 },
            "legacy_backfill" => input.DownloadId==null && input.Paths is not {Length:>0} && input.AfterFileId is not <0,
            _ => false
        }) == false) return Fail("resource_graph_invalid", 400);
        var auth = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
        if (auth == null || auth.Value.Actor.Id <= 0) return Fail("resource_graph_unauthorized", 403);
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var lease = roots == null ? null : MediaLibraryLease.TryAcquire(db, id);
        if (lease == null) return Fail("resource_graph_busy");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        try
        {
            var context = await CaptureIntakeContextAsync(id, input.DownloadId, db, mount, ct);
            if (context == null) return Fail("resource_intake_scope_unverified");
            var requested = input.Origin == "manual_selection" ? input.Paths! :
                new[] { context.Download?.TargetDirectory ?? context.Target.Root };
                        long? nextLegacyFileId=null;Dictionary<string,long>? legacy=null;string[] paths;
            if(input.Origin=="legacy_backfill")
            {
                // An explicit, bounded page of legacy rows. Only current native observations of
                // their exact recorded paths may enter the common candidate flow; no inference of identity.
                var old=await (from f in db.MediaFiles.IgnoreQueryFilters().AsNoTracking()
                    join item in db.MediaItems.IgnoreQueryFilters().AsNoTracking() on f.ItemId equals item.Id
                    where item.LibraryId==id&&item.SourceRootDraftId==null&&!item.Folded&&f.SourceRootDraftId==null&&f.Id>(input.AfterFileId??0)&&
                    !db.Set<MediaFileResourceLink>().Any(x=>x.FileId==f.Id)&&!db.MediaSuppressions.Any(x=>x.FileId==f.Id)
                    orderby f.Id select new {f.Id,f.Path}).Take(17).ToArrayAsync(ct);
                var selected=old.Take(16).ToArray();nextLegacyFileId=old.Length>16?selected[^1].Id:null;
                legacy=selected.GroupBy(x=>x.Path,StringComparer.OrdinalIgnoreCase).Where(g=>g.Count()==1).ToDictionary(g=>g.Key,g=>g.Single().Id,StringComparer.OrdinalIgnoreCase);
                paths=legacy.Keys.ToArray();
            }
            else paths=await FindIntakePathsAsync(id, requested, db, mount, scanner, context, ct);
            var rows=new List<IntakeRow>();var unavailable=0;
            foreach (var path in paths)
            {
                var observation = await ObserveIntakeAsync(id, path, db, mount, context, ct);
                if (observation == null || legacy!=null&&(observation.FileId!=legacy[path]||observation.State!="legacy_path_review")) { unavailable++; continue; }
                rows.Add(new IntakeRow(Guid.NewGuid(), observation));
            }
            // Never select two physical aliases as separate resources.
            var aliases = rows.GroupBy(x => (x.Observation.Native.Volume, x.Observation.Native.FileId))
                .Where(g => g.Count() > 1).SelectMany(g => g.Select(x => x.CandidateId)).ToHashSet();
            var result = rows.Select(x => aliases.Contains(x.CandidateId)
                ? x with { Observation = x.Observation with { State = "native_alias_review" } } : x).ToArray();
            if (await CaptureIntakeContextAsync(id, input.DownloadId, db, mount, ct) != context)
                return Fail("resource_intake_scope_changed");
            var fresh = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
            if (fresh?.Proof != auth.Value.Proof) return Fail("resource_graph_session_changed", 403);
            var previewId = Guid.NewGuid(); var expiresAt = clock.GetUtcNow().Add(Lifetime);
            IntakeCandidatePlans.Set(previewId, new IntakeCandidatePlan(id, input.Origin, context, result,
                auth.Value.Actor.Id, auth.Value.Proof, expiresAt, clock.GetTimestamp()),
                new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(Lifetime));
            return Success(new { previewId, expiresAt, libraryId = id, input.Origin, candidates = result.Select(PublicIntakeRow),
                unavailableCount = unavailable, nextLegacyFileId, readOnly = true, candidateOnly = true, associationAllowed = false,
                schedulerHook = false, downloadHook = false });
        }
        catch (IntakeCandidateFault ex) { return Fail(ex.Message); }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested) { return Fail("resource_intake_limit"); }
        catch (Exception ex) when (ex is MediaScanIncompleteException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        { return Fail("resource_intake_scope_unverified"); }
    }

    private static async Task<Resp<object>> IntakeCandidateReviewAsync(long id, ResourceIntakeReviewInput input,
        HttpContext http, OpenListDbContext db, MountService mount, IOperationMaintenanceGate gate, TimeProvider clock)
    {
        NoCache(http);
        if (!Enabled(http) || !OperatingSystem.IsWindows()) return Fail("resource_graph_writes_closed", 403);
        if (id <= 0 || input.PreviewId == Guid.Empty || input.CandidateIds is not { Length: > 0 and <= 16 } ||
            input.CandidateIds.Distinct().Count() != input.CandidateIds.Length) return Fail("resource_graph_invalid", 400);
        var auth = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
        if (auth == null || auth.Value.Actor.Id <= 0) return Fail("resource_graph_unauthorized", 403);
        if (!IntakeCandidatePlans.TryGetValue(input.PreviewId, out IntakeCandidatePlan? plan) || plan == null ||
            plan.Owner != auth.Value.Actor.Id || plan.Auth != auth.Value.Proof || plan.LibraryId != id ||
            clock.GetUtcNow() >= plan.ExpiresAt || clock.GetTimestamp() < plan.StartStamp ||
            clock.GetElapsedTime(plan.StartStamp) >= Lifetime) return Fail("resource_graph_preview_changed");
        var selected = plan.Rows.Where(x => input.CandidateIds.Contains(x.CandidateId)).ToArray();
        if (selected.Length != input.CandidateIds.Length || selected.Any(x => x.Observation.State == "native_alias_review"))
            return Fail("resource_intake_candidate_changed");
        using var permit = gate.TryEnterBackgroundOperation();
        using var roots = permit == null ? null : MediaRootOwnershipLease.TryRead(db);
        using var lease = roots == null ? null : MediaLibraryLease.TryAcquire(db, id);
        if (lease == null) return Fail("resource_graph_busy");
        var ct = http.RequestAborted;
        try
        {
            var current = await CaptureIntakeContextAsync(id, plan.Context.Download?.Id, db, mount, ct);
            if (current != plan.Context) return Fail("resource_intake_scope_changed");
            foreach (var row in selected)
                if (await ObserveIntakeAsync(id, row.Observation.Path, db, mount, current!, ct) != row.Observation)
                    return Fail("resource_intake_candidate_changed");
            if (await CaptureIntakeContextAsync(id, plan.Context.Download?.Id, db, mount, ct) != plan.Context)
                return Fail("resource_intake_scope_changed");
            var fresh = await ContentPlaybackGrantEndpoints.AuthenticatedAsync(http, db);
            if (fresh?.Proof != auth.Value.Proof) return Fail("resource_graph_session_changed", 403);
            // Human acknowledgement is a read-only review result, never an admission or persisted candidate.
            return Success(new { libraryId = id, plan.Origin, reviewed = selected.Select(PublicIntakeRow),
                readOnly = true, candidateOnly = true, associationAllowed = false, persisted = false, playbackGrant = false });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        { return Fail("resource_intake_scope_unverified"); }
    }
}
