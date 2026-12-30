using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.OfflineDownload;
using OpenList.Infrastructure.TaskRecovery;
using OpenList.Media.Domain;

namespace OpenList.Media.Services;

/// <summary>Download-stage success is not transfer or library-ingestion evidence.</summary>
internal static class MediaDownloadEvidence
{
    internal static async Task<(BackgroundTask Task, OfflineTransferPayload Payload)?> CompletedTransferAsync(
        OpenListDbContext db, MediaDownload download, CancellationToken ct)
        => await MediaTransferReceipt.ReadAsync(db, download.TaskId, download.LibraryId, download.TargetDirectory, null, ct);


    internal static async Task<int> LinkVerifiedAsync(OpenListDbContext db, long? wantId, DateTimeOffset now,
        IOfflineMediaTargetGuard? targets, CancellationToken ct)
    {
        using var rootLease = MediaRootOwnershipLease.TryRead(db);
        if (rootLease == null) return 0;
        var pending = await (from d in db.MediaDownloads
                             join w in db.MediaWants on d.WantId equals w.Id
                             where d.Status == MediaDownloadStatus.Completed && d.IngestedAt == null &&
                                 (wantId == null || d.WantId == wantId)
                             select new { Download = d, w.ExternalId, w.MediaType }).ToListAsync(ct);
        var linked = 0;
        foreach (var row in pending)
        {
            var download = row.Download;
            if (!await MediaDownloadTargetGuard.OwnsAsync(db, download.LibraryId, download.TargetDirectory, ct)) continue;
            var evidence = await CompletedTransferAsync(db, download, ct);
            if (evidence == null) continue;
            var (transfer, payload) = evidence.Value;
            IOfflineMediaTargetLease? grant;
            try { grant = await MediaTransferReceipt.AcquireAsync(targets, transfer, payload, ct); }
            catch (OfflineMediaTargetConflictException) { continue; }
            using var targetLease = grant;
            var type = MediaExternal.ToLibraryType(row.MediaType);
            var indexed = await (from file in db.MediaFiles.AsNoTracking()
                                 join item in db.MediaItems.AsNoTracking() on file.ItemId equals item.Id
                                 where item.LibraryId == download.LibraryId && item.Type == type &&
                                     item.TmdbId == row.ExternalId && file.Availability == MediaAvailability.Available &&
                                     file.LastVerifiedRunId != null
                                 select new { file.ItemId, file.Path, file.Size, file.LastVerifiedRunId }).ToListAsync(ct);
            var logs = await db.MediaScanLogs.AsNoTracking().Where(l => l.LibraryId == download.LibraryId &&
                l.RunId != null && l.Scope == "full" && l.Coverage == "complete" &&
                l.FinishedAt != null && l.Error == null).ToListAsync(ct);
            var provenRuns = logs.Where(l => MediaTransferReceipt.IsVerifiedScan(l, download.LibraryId, transfer.EndTime!.Value, payload.MediaTarget!, targetLease?.RootRuntimeDigest)).Select(l => l.RunId!).ToHashSet();
            var hits = new List<(long Item, string Run)>();
            var expected = payload.Files.Where(f => MediaOrganizeNaming.IsVideoFile(f.Relative)).ToArray();
            foreach (var file in expected)
            {
                var dest = download.TargetDirectory.TrimEnd('/') + "/" + file.Relative;
                var candidates = indexed.Where(i => i.Path == dest && i.Size == file.Size &&
                    i.Size > 0 && provenRuns.Contains(i.LastVerifiedRunId!)).ToArray();
                if (candidates.Length == 1) hits.Add((candidates[0].ItemId, candidates[0].LastVerifiedRunId!));
            }
            if (hits.Count != expected.Length || hits.Distinct().Count() != 1) continue;
            try { if (targetLease != null) await targetLease.ValidateAsync(ct); }
            catch (OfflineMediaTargetConflictException) { continue; }
            download.ItemId = hits[0].Item;
            download.IngestedAt = now;
            download.Error = null;
            linked++;
        }
        if (linked > 0) await db.SaveChangesAsync(ct);
        return linked;
    }
}
