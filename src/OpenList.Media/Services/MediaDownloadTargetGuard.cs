using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.OfflineDownload;
using OpenList.Infrastructure.Services;
using OpenList.Infrastructure.TaskRecovery;
using OpenList.Media.Domain;

namespace OpenList.Media.Services;

/// <summary>Validates media-originated offline writes, including task-center recovery.
/// Authorization lives on both durable task payloads, not only the media queue.
/// No network or file writes are performed here.</summary>
internal sealed class MediaDownloadTargetGuard(IServiceScopeFactory scopes, MountService mount) : IOfflineMediaTargetGuard
{
    public Task<IOfflineMediaTargetLease> CaptureAsync(long libraryId, string path, CancellationToken ct) =>
        EnterAsync(libraryId, path, null, ct);

    public async Task<IOfflineMediaTargetLease?> AcquireAsync(string taskId, string path,
        OfflineMediaTarget? authorization, CancellationToken ct)
    {
        if (authorization is not null)
            return await EnterAsync(authorization.LibraryId, path, authorization, ct);
        // Old tasks identifiable from media records cannot silently gain a new target grant.
        // Unrelated, ordinary resource-library tasks keep their legacy behavior.
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        if (await IsKnownLegacyMediaTaskAsync(db, taskId, ct))
            throw new OfflineMediaTargetConflictException();
        return null;
    }

    private async Task<IOfflineMediaTargetLease> EnterAsync(long libraryId, string path,
        OfflineMediaTarget? expected, CancellationToken ct)
    {
        if (!OfflineMediaTargetPath.IsSafeTarget(path)) throw new OfflineMediaTargetConflictException();
        var scope = scopes.CreateScope();
        MediaRootOwnershipLease? lease = null;
        try
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            lease = MediaRootOwnershipLease.TryRead(db) ?? throw new OfflineMediaTargetConflictException();
            var roots = await MediaActiveRootResolver.CaptureAsync(db, ct);
            var root = libraryId > 0 ? roots.Resolve(path) : null;
            if (libraryId == 0 ? !roots.IsOutsideAllRoots(path) :
                root is null || !MediaRootPath.HasValidIdentity(root.Identity, root.Version) || !roots.OwnsSubtree(libraryId, path))
                throw new OfflineMediaTargetConflictException();
            if (MediaRootReservations.LocalOverlap(mount, path, roots.Snapshot().Where(r => r.Reservation).Select(r => r.Path)))
                throw new OfflineMediaTargetConflictException();
            var configured = await ConfiguredAsync(db, path, root?.Path, ct);
            var snapshot = mount.CaptureScope(path, configured);
            var identity = mount.UploadIdentity(path);
            if (snapshot.State != MountScopeStates.Ok || string.IsNullOrEmpty(identity) ||
                !mount.CanUpload(path) || mount.Root.MountedPaths.Any(p =>
                    p.ToString() != path && MediaActiveRootResolver.ContainsIgnoringCase(path, p.ToString())))
                throw new OfflineMediaTargetConflictException();
            var rootScope = root == null ? null : mount.CaptureScope(root.Path, configured);
            if (rootScope != null && (rootScope.State != MountScopeStates.Ok ||
                !MediaRootCoverageProof.ValidDigest(rootScope.ConfigurationDigest) ||
                !MediaRootCoverageProof.ValidDigest(rootScope.RuntimeDigest)))
                throw new OfflineMediaTargetConflictException();
            var target = new OfflineMediaTarget(libraryId, root?.Path ?? "", path, identity, root?.Identity,
                root?.Version ?? 0, rootScope?.ConfigurationDigest);
            if (expected != null && expected != target) throw new OfflineMediaTargetConflictException();
            var result = new Lease(scope, lease, db, mount, snapshot, rootScope, target);
            await result.ValidateAsync(ct);
            return result;
        }
        catch { lease?.Dispose(); scope.Dispose(); throw; }
    }

    // A transfer target is a single actual upload mount; reject configured nested mounts,
    // including disabled/offline mounts, to avoid an arbitrary downloaded child crossing one.
    private static async Task<ConfiguredMount[]> ConfiguredAsync(OpenListDbContext db, string path, string? rootPath, CancellationToken ct)
    {
        var catalog = await MediaRootMountCatalog.LoadAsync(db, ct);
        if (!catalog.HasEnabledAncestor(path) || catalog.HasConfiguredChild(path) ||
            catalog.DisabledBoundary(path) is not null ||
            rootPath is { Length: > 0 } && catalog.DisabledBoundary(rootPath) is not null)
            throw new OfflineMediaTargetConflictException();
        return catalog.Enabled;
    }

    private sealed class Lease(IServiceScope scope, MediaRootOwnershipLease rootsLease, OpenListDbContext db,
        MountService mount, MountScopeSnapshot snapshot, MountScopeSnapshot? rootScope,
        OfflineMediaTarget authorization) : IOfflineMediaTargetLease
    {
        public OfflineMediaTarget Authorization => authorization;
        public string? RootRuntimeDigest => rootScope?.RuntimeDigest;
        public async Task ValidateAsync(CancellationToken ct)
        {
            var roots = await MediaActiveRootResolver.CaptureAsync(db, ct);
            var ownerOk = roots.OwnsAuthorizedSubtree(authorization.LibraryId, authorization.TargetPath,
                authorization.RootPath, authorization.RootIdentity, authorization.RootVersion);
            var configured = await ConfiguredAsync(db, authorization.TargetPath, authorization.LibraryId > 0 ? authorization.RootPath : null, ct);
            if (!ownerOk || MediaRootReservations.LocalOverlap(mount, authorization.TargetPath,
                    roots.Snapshot().Where(r => r.Reservation).Select(r => r.Path)) ||
                mount.ValidateScope(snapshot, configured).State != MountScopeStates.Ok ||
                rootScope != null && mount.ValidateScope(rootScope, configured).State != MountScopeStates.Ok ||
                mount.UploadIdentity(authorization.TargetPath) != authorization.MountIdentity ||
                !mount.CanUpload(authorization.TargetPath) ||
                mount.Root.MountedPaths.Any(p => p.ToString() != authorization.TargetPath &&
                    MediaActiveRootResolver.ContainsIgnoringCase(authorization.TargetPath, p.ToString())))
                throw new OfflineMediaTargetConflictException();
        }
        public void Dispose() { rootsLease.Dispose(); scope.Dispose(); }
    }

    private static async Task<bool> IsKnownLegacyMediaTaskAsync(OpenListDbContext db, string taskId, CancellationToken ct)
    {
        var task = await db.BackgroundTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == taskId, ct);
        var parentId = task?.DedupeKey is { } key && key.StartsWith("transfer:", StringComparison.Ordinal)
            ? key["transfer:".Length..] : taskId;
        var parent = parentId == taskId ? task : await db.BackgroundTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == parentId, ct);
        var parentKey = parent?.DedupeKey;
        if (await db.MediaDownloads.AnyAsync(d => d.TaskId == taskId || d.TaskId == parentId, ct)
            || await db.Set<OpenList.Media.Domain.EpisodeDownload>().AnyAsync(d => d.TaskId == taskId ||
                d.TaskId == parentId || d.TransferId == taskId ||
                (parentKey != null && d.ResourceRef == parentKey), ct)
            || await db.MediaRssCandidates.AnyAsync(c => c.DownloadTaskId == taskId || c.DownloadTaskId == parentId, ct))
            return true;
        // Legacy RSS wrote a submitting intent before calling AddAsync, so even an
        // unattached old task can be identified by the exact tool/URL/stage tuple.
        var payload = TaskRecoveryJson.Deserialize<OfflineDownloadPayload>(parent?.Payload);
        return payload is { OwnerId: User.SystemUserId } && await db.MediaRssCandidates.AnyAsync(c =>
            c.StageDirectory == payload.DestPath && c.DownloadTool == payload.ToolKey &&
            c.EnclosureUrl == payload.Url, ct);
    }

    // Durable pending/reconciling task records are reservations. The write lease on root
    // CRUD serializes this with media submission, while execution revalidates old grants.
    internal static async Task<OfflineMediaTarget[]> PendingTargetsAsync(OpenListDbContext db, CancellationToken ct)
    {
        var rows = await db.BackgroundTasks.AsNoTracking().Where(t =>
            t.State == TaskState.Pending || t.State == TaskState.Running || t.State == TaskState.Canceling ||
            t.RecoveryState == TaskRecoveryState.NeedsConfirmation ||
            t.RecoveryState == TaskRecoveryState.Reconciling ||
            t.RecoveryState == TaskRecoveryState.RetryLater).ToListAsync(ct);
        return rows.Select(t => OfflineDownloadCatalog.IsDownloadType(t.Type)
                ? TaskRecoveryJson.Deserialize<OfflineDownloadPayload>(t.Payload)?.MediaTarget
                : OfflineDownloadCatalog.IsTransferType(t.Type)
                    ? TaskRecoveryJson.Deserialize<OfflineTransferPayload>(t.Payload)?.MediaTarget : null)
            .OfType<OfflineMediaTarget>().Distinct().ToArray();
    }

    internal static async Task<bool> BlocksCreationAsync(OpenListDbContext db, string path, CancellationToken ct) =>
        (await PendingTargetsAsync(db, ct)).Any(t =>
            (t.LibraryId == 0 || path.Length > t.RootPath.Length) &&
            (MediaActiveRootResolver.ContainsIgnoringCase(path, t.TargetPath) ||
                MediaActiveRootResolver.ContainsIgnoringCase(t.TargetPath, path)));

    internal static async Task<bool> BlocksDeletionAsync(OpenListDbContext db, long id, CancellationToken ct) =>
        (await PendingTargetsAsync(db, ct)).Any(t => t.LibraryId == id);

    internal static async Task<bool> OwnsAsync(OpenListDbContext db, long libraryId, string path, CancellationToken ct)
    {
        if (!OfflineMediaTargetPath.IsSafeTarget(path)) return false;
        var roots = await MediaActiveRootResolver.CaptureAsync(db, ct);
        return libraryId == 0 ? roots.IsOutsideAllRoots(path) : roots.OwnsSubtree(libraryId, path);
    }
}
