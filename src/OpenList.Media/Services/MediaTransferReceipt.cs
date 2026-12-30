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
            payload.Files is not { Count: > 0 } || payload.Files.Any(f => f == null || f.Size < 0 ||
                !OfflineMediaTargetPath.IsSafeRelative(f.Relative)) ||
            payload.Files.Select(f => f.Relative).Distinct(StringComparer.OrdinalIgnoreCase).Count() != payload.Files.Count ||
            !payload.Files.Any(f => f.Size > 0 && MediaOrganizeNaming.IsVideoFile(f.Relative))) return null;
        try { OfflineMediaTargetPath.ValidateRelativePaths(payload.Files.Select(f => f.Relative)); }
        catch (OfflineMediaTargetConflictException) { return null; }
        var roots = await MediaActiveRootResolver.CaptureAsync(db, ct);
        if (libraryId == 0 ? grant.RootPath != "" || !roots.IsOutsideAllRoots(target)
            : !roots.OwnsSubtree(libraryId, target) || roots.Resolve(target)?.Path != grant.RootPath) return null;
        var parent = await db.BackgroundTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == parentId, ct);
        if (parent != null)
        {
            var original = TaskRecoveryJson.Deserialize<OfflineDownloadPayload>(parent.Payload);
            if (!OfflineDownloadCatalog.IsDownloadType(parent.Type) || parent.State != TaskState.Succeeded ||
                original?.MediaTarget != grant ||
                parent.OwnerId != child.OwnerId || original.OwnerId != child.OwnerId || original.DestPath != target) return null;
        }
        var items = await db.TaskItems.AsNoTracking().Where(i => i.TaskId == child.Id).ToListAsync(ct);
        if (items.Count != payload.Files.Count || !payload.Files.All(f => items.Count(i => i.RelativePath == f.Relative &&
            i.Stage == "Completed" && i.SourceSize == f.Size && i.DestinationSize == f.Size) == 1)) return null;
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
            string.IsNullOrWhiteSpace(grant.MountIdentity)) return false;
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
        if (libraryId == 0 ? grant.RootPath != "" || !roots.IsOutsideAllRoots(path)
            : !roots.OwnsSubtree(libraryId, path) || roots.Resolve(path)?.Path != grant.RootPath) return false;
        if (targets == null) return true;
        try
        {
            using var lease = await targets.AcquireAsync(task.Id, path, grant, ct);
            return lease != null;
        }
        catch (OfflineMediaTargetConflictException) { return false; }
    }

    internal static bool IsVerifiedScan(MediaScanLog log, long libraryId, DateTimeOffset after) =>
        log.LibraryId == libraryId && !string.IsNullOrEmpty(log.RunId) && log.Scope == "full" &&
        log.Coverage == "complete" && string.IsNullOrEmpty(log.Error) &&
        log.FinishedAt is { } finished && finished >= log.StartedAt && log.StartedAt > after;
}
