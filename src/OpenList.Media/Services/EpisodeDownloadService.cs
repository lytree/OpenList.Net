using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.OfflineDownload;
using OpenList.Infrastructure.Services;
using OpenList.Infrastructure.TaskRecovery;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using static OpenList.Media.Endpoints.MediaBridgeEndpoints;

namespace OpenList.Media.Services;

internal sealed class EpisodeDownloadService(OpenListDbContext db, IResourceSearchService search,
    IOfflineDownloadService offline, ITaskService tasks, IMediaScanService scans, IOperationMaintenanceGate maintenance, IOfflineMediaTargetGuard? targets = null)
{
    internal record Submit(string ResourceRef, string Tool, string RequestId);
    internal record Retry(string Stage, string RequestId);
    private record Choice(long Owner, long Item, long Library, string Path, int Season, int Episode, string Version, string Url);
    private static readonly MemoryCache Choices = new(new MemoryCacheOptions { SizeLimit = 2048 });
    private static Resp<object> Conflict() => Resp<object>.Fail("episode or task changed", 409);

    public async Task<Resp<object>> GetAsync(long id, User user, CancellationToken ct)
    {
        var j = await db.Set<EpisodeDownload>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.UserId == user.Id, ct);
        return j == null ? Resp<object>.Fail("episode task not found", 404) : Resp<object>.Ok(new
        {
            j.Id, j.LibraryId, j.ItemId, j.Season, j.Episode, j.Stage, j.TaskId, j.TransferId, j.ExpectedRunId,
            j.Tool, j.Version, j.TargetPath, j.ReadyAt, j.UpdatedAt,
            reason = j.Stage.EndsWith("_failed") || j.Stage is "review_task" or "root_conflict" ? j.Stage : null
        });
    }

    public async Task<Resp<object>> ListAsync(long id, User user, CancellationToken ct) =>
        Resp<object>.Ok(await db.Set<EpisodeDownload>().AsNoTracking().Where(j => j.ItemId == id && j.UserId == user.Id)
            .OrderByDescending(j => j.Id).Take(200).Select(j => new { j.Id, j.Stage, j.Season, j.Episode, j.Version,
                j.Tool, j.TargetPath, j.TaskId, j.TransferId, j.ExpectedRunId }).ToListAsync(ct));

    private async Task<bool> EligibleAsync(MediaItem item, int season, int episode, CancellationToken ct)
    {
        var path = item.DirectoryPath;
        var ownership = await MediaActiveRootResolver.CaptureAsync(db, ct);
        return ownership.OwnsSubtree(item.LibraryId, path) && (await GapsAsync(item.Id, db, ct, season, onlyEpisode: episode)).Data is List<Gap> gaps &&
            gaps.Any(g => g.Season == season && g.Episode == episode && g.State == "no_source");
    }

    public async Task<Resp<object>> SearchAsync(long id, int season, int episode, string q, User user, CancellationToken ct)
    {
        var item = await db.MediaItems.AsNoTracking().SingleOrDefaultAsync(i => i.Id == id, ct);
        if (item == null || string.IsNullOrWhiteSpace(q) || q.Length > 300 || !await EligibleAsync(item, season, episode, ct))
            return Conflict();
        var response = await search.SearchAsync(q, user, ct);
        if (response.Code != 200) return Resp<object>.Fail("resource search failed", response.Code);
        var results = new List<object>();
        foreach (var resource in (response.Data ?? []).Take(100))
        {
            var match = MediaRssMatcher.Parse(resource.Title, null);
            if (match?.Season != season || match.Episode != episode || string.IsNullOrWhiteSpace(resource.DownloadUrl)) continue;
            var resourceRef = Guid.NewGuid().ToString("N");
            Choices.Set(resourceRef, new Choice(user.Id, id, item.LibraryId, item.DirectoryPath, season, episode,
                match.Version, resource.DownloadUrl.Trim()), new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(5)));
            results.Add(new { resourceRef, resource.Title, resource.Source, match.Version, target = item.DirectoryPath });
        }
        return Resp<object>.Ok(results);
    }

    public async Task<Resp<object>> SubmitAsync(long id, Submit input, User user, CancellationToken ct)
    {
        using var lease = maintenance.TryEnterBackgroundOperation();
        if (lease == null || !Guid.TryParse(input.RequestId, out _) || string.IsNullOrEmpty(input.ResourceRef)) return Conflict();
        await FillGate.WaitAsync(ct);
        try
        {
            var jobs = db.Set<EpisodeDownload>();
            var old = await jobs.SingleOrDefaultAsync(j => j.UserId == user.Id && j.RequestId == input.RequestId, ct);
            var fingerprint = System.Text.Json.JsonSerializer.Serialize(new { action = "episode", id, input });
            var decision = await db.Set<MediaDecision>().SingleOrDefaultAsync(d => d.UserId == user.Id && d.RequestId == input.RequestId, ct);
            if (old != null || decision != null)
                return old != null && decision?.Input == fingerprint ? await GetAsync(old.Id, user, ct) : Conflict();
            if (!Choices.TryGetValue<Choice>(input.ResourceRef, out var c) || c == null || c.Owner != user.Id || c.Item != id ||
                !OfflineDownloadCatalog.TryNormalize(input.Tool, out var key) || !OfflineDownloadCatalog.Accepts(key, c.Url)) return Conflict();
            using var rootLease = MediaRootOwnershipLease.TryRead(db);
            if (rootLease == null) return Conflict();
            var item = await db.MediaItems.AsNoTracking().SingleOrDefaultAsync(i => i.Id == id, ct);
            if (item == null || item.LibraryId != c.Library || item.DirectoryPath != c.Path ||
                !await EligibleAsync(item, c.Season, c.Episode, ct)) return Conflict();
            var job = new EpisodeDownload { UserId = user.Id, ItemId = id, LibraryId = c.Library, TargetPath = c.Path,
                RequestId = input.RequestId, Version = c.Version, Tool = key, Season = c.Season, Episode = c.Episode,
                ResourceRef = OfflineDownloadService.DownloadKey(user.Id, key, c.Path, c.Url, c.Library) };
            var receipt = new MediaDecision { UserId = user.Id, RequestId = input.RequestId, Input = fingerprint, Result = "{}" };
            db.Add(receipt);
            jobs.Add(job);
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { return Conflict(); }
            var added = await offline.AddAsync(new OfflineDownloadReq { Tool = key, Path = c.Path, Urls = [c.Url], MediaLibraryId = c.Library,
                DisplayName = $"Episode {id} S{c.Season:D2}E{c.Episode:D2}" }, user, ct);
            // A preflight rejection creates no task. An uncertain submission must stay reserved.
            if (added.Code is 400 or 403 or 404)
            {
                jobs.Remove(job);
                db.Remove(receipt);
                await db.SaveChangesAsync(ct);
                return Resp<object>.Fail(added.Message, added.Code);
            }
            job.TaskId = added.Data?.Tasks.FirstOrDefault();
            job.Stage = job.TaskId == null ? "review_task" : "downloading";
            await db.SaveChangesAsync(ct);
            return await GetAsync(job.Id, user, ct);
        }
        finally { FillGate.Release(); }
    }

    public async Task<Resp<object>> RetryAsync(long id, Retry input, User user, CancellationToken ct)
    {
        using var lease = maintenance.TryEnterBackgroundOperation();
        if (lease == null || !Guid.TryParse(input.RequestId, out _)) return Conflict();
        await FillGate.WaitAsync(ct);
        try
        {
            var j = await db.Set<EpisodeDownload>().SingleOrDefaultAsync(x => x.Id == id && x.UserId == user.Id, ct);
            if (j == null) return Conflict();
            var fingerprint = System.Text.Json.JsonSerializer.Serialize(new { action = "episode-retry", id, input.Stage });
            var previous = await db.Set<MediaDecision>().SingleOrDefaultAsync(d => d.UserId == user.Id && d.RequestId == input.RequestId, ct);
            if (previous != null) return previous.Input == fingerprint ? await GetAsync(id, user, ct) : Conflict();
            if (j.Stage != input.Stage) return Conflict();
            using var rootLease = MediaRootOwnershipLease.TryRead(db);
            if (rootLease == null || !await MediaDownloadTargetGuard.OwnsAsync(db, j.LibraryId, j.TargetPath, ct))
                return Resp<object>.Fail("root_conflict", 409);
            if (j.Stage is "scan_failed" or "root_conflict")
            {
                var proof = await MediaTransferReceipt.ReadAsync(db, j.TaskId, j.LibraryId, j.TargetPath, j.UserId, ct);
                if (proof == null) return Conflict();
                try { using var current = await MediaTransferReceipt.AcquireAsync(targets, proof.Value.Task, proof.Value.Payload, ct); }
                catch (OfflineMediaTargetConflictException) { return Resp<object>.Fail("root_conflict", 409); }
                j.ExpectedRunId = null;
                j.ReadyAt = DateTimeOffset.UtcNow;
                j.Stage = "verifying";
            }
            else if (j.Stage is "download_failed" or "transfer_failed")
            {
                var tid = j.Stage == "download_failed" ? j.TaskId : j.TransferId;
                var task = await db.BackgroundTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == tid && t.OwnerId == user.Id, ct);
                if (task?.State is not (TaskState.Errored or TaskState.Canceled) ||
                    !await MediaTransferReceipt.CheckTaskGrantAsync(db, targets, task.Id, j.LibraryId, j.TargetPath, j.UserId, ct) ||
                    (await tasks.RetryAsync(task.Type, task.Id, ct)).Code != 200) return Conflict();
                j.Stage = j.Stage == "download_failed" ? "downloading" : "transferring";
            }
            else return Conflict();
            db.Add(new MediaDecision { UserId = user.Id, RequestId = input.RequestId, Input = fingerprint, Result = "{}" });
            j.RetryRequestId = input.RequestId;
            j.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            return await GetAsync(id, user, ct);
        }
        finally { FillGate.Release(); }
    }

    public async Task RefreshAsync(CancellationToken ct)
    {
        if (!await FillGate.WaitAsync(0, ct)) return;
        try
        {
            var jobs = await db.Set<EpisodeDownload>().Where(j => j.Stage == "submitting" || j.Stage == "downloading" ||
                j.Stage == "transferring" || j.Stage == "verifying" || j.Stage == "review_task").ToListAsync(ct);
            foreach (var j in jobs)
            {
                using var rootLease = MediaRootOwnershipLease.TryRead(db);
                if (rootLease == null) continue;
                var stage = await MediaDownloadTargetGuard.OwnsAsync(db, j.LibraryId, j.TargetPath, ct)
                    ? await AdvanceAsync(j, ct) : "root_conflict";
                if (stage != j.Stage) j.UpdatedAt = DateTimeOffset.UtcNow;
                j.Stage = stage;
                await db.SaveChangesAsync(ct);
            }
        }
        finally { FillGate.Release(); }
    }

    private async Task<string> AdvanceAsync(EpisodeDownload j, CancellationToken ct)
    {
        var owned = db.BackgroundTasks.AsNoTracking().Where(t => t.OwnerId == j.UserId);
        if (j.TaskId == null)
        {
            var possible = await owned.Where(t => t.DedupeKey == j.ResourceRef).Take(2).ToListAsync(ct);
            if (possible.Count != 1 || !await MediaTransferReceipt.CheckTaskGrantAsync(db, targets, possible[0].Id,
                j.LibraryId, j.TargetPath, j.UserId, ct)) return "review_task";
            j.TaskId = possible[0].Id;
        }
        var transfer = await owned.FirstOrDefaultAsync(t => t.DedupeKey == "transfer:" + j.TaskId, ct);
        if (transfer == null)
        {
            if (j.TransferId != null) return "review_task";
            var parent = await owned.SingleOrDefaultAsync(t => t.Id == j.TaskId, ct);
            return parent?.State switch {
                TaskState.Errored or TaskState.Canceled => "download_failed",
                null or TaskState.Succeeded => "review_task",
                _ => "downloading"
            };
        }
        if (j.TransferId != null && j.TransferId != transfer.Id) return "review_task";
        j.TransferId = transfer.Id;
        if (transfer.State is TaskState.Errored or TaskState.Canceled) return "transfer_failed";
        if (transfer.State != TaskState.Succeeded) return "transferring";
        var receipt = await MediaTransferReceipt.ReadAsync(db, j.TaskId, j.LibraryId, j.TargetPath, j.UserId, ct);
        if (receipt == null) return "review_task";
        var payload = receipt.Value.Payload;
        IOfflineMediaTargetLease? targetLease;
        try { targetLease = await MediaTransferReceipt.AcquireAsync(targets, transfer, payload, ct); }
        catch (OfflineMediaTargetConflictException) { return "root_conflict"; }
        using var grant = targetLease;
        j.ReadyAt ??= DateTimeOffset.UtcNow;
        var log = await db.MediaScanLogs.AsNoTracking().Where(l => l.LibraryId == j.LibraryId &&
            (j.ExpectedRunId == null || l.RunId == j.ExpectedRunId)).OrderByDescending(l => l.Id).FirstOrDefaultAsync(ct);
        if (log?.RunId != null && log.StartedAt > j.ReadyAt && log.Scope == "full")
        {
            j.ExpectedRunId = log.RunId;
            if (log.FinishedAt == null) return "verifying";
            if (!MediaTransferReceipt.IsVerifiedScan(log, j.LibraryId, transfer.EndTime!.Value, payload.MediaTarget!, grant?.RootRuntimeDigest)) return "scan_failed";
            if (!await db.MediaItems.AsNoTracking().AnyAsync(i => i.Id == j.ItemId && i.LibraryId == j.LibraryId, ct)) return "review_task";
            var files = await db.MediaFiles.AsNoTracking().Where(f => f.ItemId == j.ItemId &&
                f.LastVerifiedRunId == log.RunId && f.Availability == MediaAvailability.Available).ToListAsync(ct);
            foreach (var entry in payload.Files.Where(f => MediaOrganizeNaming.IsVideoFile(f.Relative)))
            {
                var path = j.TargetPath.TrimEnd('/') + "/" + entry.Relative.Replace('\\','/');
                var identity = MediaRssMatcher.Parse(Path.GetFileName(path), null);
                if (identity?.Season == j.Season && identity.Episode == j.Episode &&
                    files.Any(f => f.Path == path && f.Size == entry.Size && f.Size > 0))
                {
                    try { if (grant != null) await grant.ValidateAsync(ct); }
                    catch (OfflineMediaTargetConflictException) { return "root_conflict"; }
                    return "completed";
                }
            }
            return "scan_failed";
        }
        if (DateTimeOffset.UtcNow - j.ReadyAt > TimeSpan.FromHours(2)) return "scan_failed";
        if (j.ExpectedRunId == null)
        {
            var result = await scans.StartAsync(j.LibraryId, User.System("episode"), ct);
            if (result.Code == 200)
            {
                var progress = (await scans.GetProgressAsync(j.LibraryId, ct)).Data;
                if (progress?.StartedAt > j.ReadyAt) j.ExpectedRunId = progress.RunId;
            }
            else if (result.Code != 409) return "scan_failed";
        }
        return "verifying";
    }
}
