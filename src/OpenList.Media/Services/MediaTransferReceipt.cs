using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.OfflineDownload;
using OpenList.Infrastructure.TaskRecovery;
using OpenList.Media.Domain;

namespace OpenList.Media.Services;

/// <summary>Durable transfer proof: success alone, a directory listing, or a scan is never a receipt.</summary>
internal static class MediaTransferReceipt
{
    internal static async Task<(BackgroundTask Task, OfflineTransferPayload Payload)?> ReadAsync(
        OpenListDbContext db, string? parentId, long libraryId, string target, long? owner, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(parentId)) return null;
        var child = await db.BackgroundTasks.AsNoTracking()
            .SingleOrDefaultAsync(t => t.DedupeKey == "transfer:" + parentId, ct);
        if (child == null || !OfflineDownloadCatalog.IsTransferType(child.Type) ||
            child.State != TaskState.Succeeded || child.EndTime == null ||
            child.RecoveryState is not (TaskRecoveryState.None or TaskRecoveryState.Reconciled) ||
            owner.HasValue && child.OwnerId != owner) return null;
        var payload = TaskRecoveryJson.Deserialize<OfflineTransferPayload>(child.Payload);
        if (payload?.MediaTarget is not { } grant || payload.DestPath != target || payload.OwnerId != child.OwnerId ||
            grant.LibraryId != libraryId || grant.TargetPath != target || string.IsNullOrWhiteSpace(grant.MountIdentity) ||
            !HasCoverageGrant(grant) ||
            payload.Files is not { Count: > 0 } || payload.Files.Any(f => f == null || f.Size < 0 ||
                !OfflineMediaTargetPath.IsSafeRelative(f.Relative)) ||
            payload.Files.Select(f => f.Relative).Distinct(StringComparer.OrdinalIgnoreCase).Count() != payload.Files.Count ||
            !payload.Files.Any(f => f.Size > 0 && MediaOrganizeNaming.IsVideoFile(f.Relative))) return null;
        try { OfflineMediaTargetPath.ValidateRelativePaths(payload.Files.Select(f => f.Relative)); }
        catch (OfflineMediaTargetConflictException) { return null; }
        var roots = await MediaActiveRootResolver.CaptureAsync(db, ct);
        if (!roots.OwnsAuthorizedSubtree(libraryId, target, grant.RootPath, grant.RootIdentity, grant.RootVersion)) return null;
        var parent = await db.BackgroundTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == parentId, ct);
        if (parent != null)
        {
            var original = TaskRecoveryJson.Deserialize<OfflineDownloadPayload>(parent.Payload);
            if (!OfflineDownloadCatalog.IsDownloadType(parent.Type) || parent.State != TaskState.Succeeded ||
                original?.MediaTarget != grant ||
                parent.OwnerId != child.OwnerId || original.OwnerId != child.OwnerId || original.DestPath != target) return null;
        }
        var items = await db.TaskItems.AsNoTracking().Where(i => i.TaskId == child.Id).ToListAsync(ct);
        var checkpoints = new Dictionary<string, TaskItem>(StringComparer.Ordinal);
        if (items.Count != payload.Files.Count || items.Any(i => !checkpoints.TryAdd(i.RelativePath, i)) ||
            !payload.Files.All(f => checkpoints.TryGetValue(f.Relative, out var i) && i.Stage == "Completed" &&
                i.SourceSize == f.Size && i.DestinationSize == f.Size)) return null;
        return (child, payload);
    }

    internal static async Task<IOfflineMediaTargetLease?> AcquireAsync(IOfflineMediaTargetGuard? targets,
        BackgroundTask task, OfflineTransferPayload payload, CancellationToken ct)
    {
        if (targets == null) return null; // isolated in-memory tests; production registers the guard
        return await targets.AcquireAsync(task.Id, payload.DestPath, payload.MediaTarget, ct)
            ?? throw new OfflineMediaTargetConflictException();
    }

    internal static async Task<bool> CheckTaskGrantAsync(OpenListDbContext db, IOfflineMediaTargetGuard? targets,
        string taskId, long libraryId, string path, long owner, CancellationToken ct)
    {
        var task = await db.BackgroundTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == taskId && t.OwnerId == owner, ct);
        if (task == null) return false;
        OfflineMediaTarget? grant;
        if (OfflineDownloadCatalog.IsDownloadType(task.Type))
        {
            var payload = TaskRecoveryJson.Deserialize<OfflineDownloadPayload>(task.Payload);
            if (payload?.OwnerId != owner || payload.DestPath != path) return false;
            grant = payload.MediaTarget;
        }
        else if (OfflineDownloadCatalog.IsTransferType(task.Type))
        {
            var payload = TaskRecoveryJson.Deserialize<OfflineTransferPayload>(task.Payload);
            if (payload?.OwnerId != owner || payload.DestPath != path) return false;
            grant = payload.MediaTarget;
        }
        else return false;
        if (grant == null || grant.LibraryId != libraryId || grant.TargetPath != path ||
            string.IsNullOrWhiteSpace(grant.MountIdentity) || !HasCoverageGrant(grant)) return false;
        if (OfflineDownloadCatalog.IsTransferType(task.Type))
        {
            if (task.DedupeKey is not { } key || !key.StartsWith("transfer:", StringComparison.Ordinal)) return false;
            var parentId = key["transfer:".Length..];
            var parent = await db.BackgroundTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == parentId, ct);
            if (parent != null)
            {
                var original = TaskRecoveryJson.Deserialize<OfflineDownloadPayload>(parent.Payload);
                if (!OfflineDownloadCatalog.IsDownloadType(parent.Type) || parent.OwnerId != owner ||
                    original?.MediaTarget != grant || original.OwnerId != owner || original.DestPath != path) return false;
            }
        }
        var roots = await MediaActiveRootResolver.CaptureAsync(db, ct);
        if (!roots.OwnsAuthorizedSubtree(libraryId, path, grant.RootPath, grant.RootIdentity, grant.RootVersion)) return false;
        if (targets == null) return true;
        try
        {
            using var lease = await targets.AcquireAsync(task.Id, path, grant, ct);
            return lease != null;
        }
        catch (OfflineMediaTargetConflictException) { return false; }
    }

    private static bool HasCoverageGrant(OfflineMediaTarget grant) => grant.LibraryId == 0
        ? grant.RootConfigurationDigest == null
        : MediaRootCoverageProof.ValidDigest(grant.RootConfigurationDigest);

    internal static bool IsVerifiedScan(MediaScanLog log, long libraryId, DateTimeOffset after, OfflineMediaTarget grant,
        string? currentRootRuntimeDigest = null) =>
        grant.LibraryId == libraryId && MediaRootPath.HasValidIdentity(grant.RootIdentity, grant.RootVersion) &&
        log.RootIdentity == grant.RootIdentity && log.RootVersion == grant.RootVersion &&
        MediaRootCoverageProof.Matches(log, grant.RootPath, grant.RootIdentity, grant.RootVersion,
            grant.RootConfigurationDigest, currentRootRuntimeDigest) &&
        log.LibraryId == libraryId && !string.IsNullOrEmpty(log.RunId) && log.Scope == "full" &&
        log.Coverage == "complete" && string.IsNullOrEmpty(log.Error) &&
        log.FinishedAt is { } finished && finished >= log.StartedAt && log.StartedAt > after;
}
