using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.OfflineDownload;
using OpenList.Infrastructure.Services;
using OpenList.Infrastructure.TaskRecovery;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Services;

/// <summary>
/// RSS 订阅入库服务（0.9.4）实现。
/// <para>
/// 状态机：只读发现（pending / excluded / ingested / duplicate / awaiting_confirmation）→
/// 提交下载（submitting → downloading）→ 等待文件稳定（downloaded）→
/// 自动整理（indexing → organizing → organized）→ 扫描核对（scanning → ingested / scan_failed）。
/// 所有写入步骤持久化意图，崩溃或重启后只按现状对账；提交结果不明时先查任务中心，禁止重复投递。
/// </para>
/// </summary>
public sealed class MediaRssService : IMediaRssService
{
    /// <summary>进程内串行名额：并发检查 / 确认 / 重试 / 后台推进共用，避免重复提交与唯一索引竞争。</summary>
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>内部系统身份（扫描、整理、下载均以管理员 / 系统身份执行）。</summary>
    private static readonly User SystemActor = User.System("media-rss");

    private const int MaxErrorLength = 500;
    private const int MaxPageSize = 200;
    private const int MaxStagedFiles = 5000;
    private static readonly TimeSpan SubmitGrace = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DownloadEmptyTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ScanTimeout = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan ScanRetryDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ScanIdleGrace = TimeSpan.FromSeconds(5);

    private readonly OpenListDbContext _db;
    private readonly IRssFeedFetcher _fetcher;
    private readonly IOfflineDownloadService _offline;
    private readonly ITaskService _tasks;
    private readonly IMediaOrganizeService _organize;
    private readonly IMediaScanService _scans;
    private readonly IFileSystemService _fs;
    private readonly TimeProvider _time;
    private readonly ILogger<MediaRssService>? _logger;
    private readonly IOfflineMediaTargetGuard? _targets;

    /// <summary>创建 RSS 订阅服务。</summary>
    public MediaRssService(
        OpenListDbContext db,
        IRssFeedFetcher fetcher,
        IOfflineDownloadService offline,
        ITaskService tasks,
        IMediaOrganizeService organize,
        IMediaScanService scans,
        IFileSystemService fs,
        TimeProvider? time = null,
        ILogger<MediaRssService>? logger = null, IOfflineMediaTargetGuard? targets = null)
    {
        _db = db;
        _fetcher = fetcher;
        _offline = offline;
        _tasks = tasks;
        _organize = organize;
        _scans = scans;
        _fs = fs;
        _time = time ?? TimeProvider.System;
        _logger = logger;
        _targets = targets;
    }

    // ==================================================================
    // 订阅配置
    // ==================================================================

    /// <inheritdoc />
    public async Task<Resp<RssPreviewResult>> PreviewAsync(
        RssPreviewRequest request, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<RssPreviewResult>.Fail("permission denied", RespCodes.Forbidden);
        if (!RssUrlGuard.TryValidateSyntax(request.Url, out _, out var urlError))
            return Resp<RssPreviewResult>.Fail(urlError, RespCodes.BadRequest);

        RssFetchResult feed;
        try
        {
            feed = await _fetcher.FetchAsync(request.Url.Trim(), ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Resp<RssPreviewResult>.Fail(SanitizeError(ex, request.Url), RespCodes.BadRequest);
        }

        var libraryIndex = await MediaRssMatcher.LoadLibraryIndexAsync(_db, request.LibraryId, ct);
        HashSet<string> existingKeys = [];
        if (request.SubscriptionId is long sid)
        {
            existingKeys = (await _db.MediaRssCandidates.AsNoTracking()
                .Where(c => c.SubscriptionId == sid)
                .Select(c => c.DedupeKey)
                .ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        }
        var inFlight = await _db.MediaRssCandidates.AsNoTracking()
            .Where(c => MediaRssCandidateStates.InFlightStates.Contains(c.State))
            .ToListAsync(ct);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var batchInFlight = new List<MediaRssCandidate>();
        var entries = new List<RssPreviewEntry>(feed.Items.Count);
        var counts = new ClassificationCounts();
        foreach (var item in feed.Items)
        {
            ct.ThrowIfCancellationRequested();
            var (entry, candidate) = Classify(
                item, request.IncludeKeywords, request.ExcludeKeywords,
                libraryIndex, existingKeys, seen, inFlight, batchInFlight);
            counts.Add(entry.Status);
            entries.Add(entry);
            if (candidate is not null && entry.Status == "hit") batchInFlight.Add(candidate);
        }

        return Resp<RssPreviewResult>.Ok(new RssPreviewResult
        {
            FeedTitle = feed.Title,
            Total = feed.Items.Count,
            Hits = counts.Hits,
            Duplicates = counts.Duplicates,
            Ingested = counts.Ingested,
            Excluded = counts.Excluded,
            Awaiting = counts.Awaiting,
            Entries = entries,
        });
    }

    /// <inheritdoc />
    public async Task<Resp<List<RssSubscriptionView>>> ListAsync(User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<List<RssSubscriptionView>>.Fail("permission denied", RespCodes.Forbidden);
        var subs = await _db.MediaRssSubscriptions.AsNoTracking().OrderByDescending(s => s.Id).ToListAsync(ct);
        return Resp<List<RssSubscriptionView>>.Ok(await ToViewsAsync(subs, ct));
    }

    /// <inheritdoc />
    public async Task<Resp<RssSubscriptionView>> GetAsync(long id, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<RssSubscriptionView>.Fail("permission denied", RespCodes.Forbidden);
        var sub = await _db.MediaRssSubscriptions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
        if (sub is null) return Resp<RssSubscriptionView>.Fail("subscription not found", RespCodes.NotFound);
        var views = await ToViewsAsync([sub], ct);
        return Resp<RssSubscriptionView>.Ok(views[0]);
    }

    /// <inheritdoc />
    public async Task<Resp<RssSubscriptionView>> CreateAsync(
        RssSubscriptionRequest request, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<RssSubscriptionView>.Fail("permission denied", RespCodes.Forbidden);
        var validation = await ValidateRequestAsync(request, null, ct);
        if (validation.Error is not null)
            return Resp<RssSubscriptionView>.Fail(validation.Error, RespCodes.BadRequest);

        var now = _time.GetUtcNow();
        var sub = new MediaRssSubscription
        {
            Name = validation.Name,
            Url = validation.Url,
            Enabled = request.Enabled,
            CheckIntervalMinutes = validation.Interval,
            IncludeKeywords = validation.IncludeKeywords,
            ExcludeKeywords = validation.ExcludeKeywords,
            AutoDownload = request.AutoDownload,
            DownloadTool = validation.DownloadTool,
            StagingDirectory = validation.StagingDirectory,
            AutoOrganize = request.AutoOrganize,
            LibraryId = request.LibraryId,
            Preset = validation.Preset,
            Pattern = validation.Pattern,
            CreatedAt = now,
            UpdatedAt = now,
        };
        _db.MediaRssSubscriptions.Add(sub);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            return Resp<RssSubscriptionView>.Fail("feed url is already subscribed", RespCodes.BadRequest);
        }
        var views = await ToViewsAsync([sub], ct);
        return Resp<RssSubscriptionView>.Ok(views[0]);
    }

    /// <inheritdoc />
    public async Task<Resp<RssSubscriptionView>> UpdateAsync(
        long id, RssSubscriptionRequest request, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<RssSubscriptionView>.Fail("permission denied", RespCodes.Forbidden);
        var sub = await _db.MediaRssSubscriptions.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (sub is null) return Resp<RssSubscriptionView>.Fail("subscription not found", RespCodes.NotFound);
        var validation = await ValidateRequestAsync(request, id, ct);
        if (validation.Error is not null)
            return Resp<RssSubscriptionView>.Fail(validation.Error, RespCodes.BadRequest);

        var urlChanged = !string.Equals(sub.Url, validation.Url, StringComparison.Ordinal);
        sub.Name = validation.Name;
        sub.Url = validation.Url;
        sub.Enabled = request.Enabled;
        sub.CheckIntervalMinutes = validation.Interval;
        sub.IncludeKeywords = validation.IncludeKeywords;
        sub.ExcludeKeywords = validation.ExcludeKeywords;
        sub.AutoDownload = request.AutoDownload;
        sub.DownloadTool = validation.DownloadTool;
        sub.StagingDirectory = validation.StagingDirectory;
        sub.AutoOrganize = request.AutoOrganize;
        sub.LibraryId = request.LibraryId;
        sub.Preset = validation.Preset;
        sub.Pattern = validation.Pattern;
        if (urlChanged)
        {
            sub.CursorKey = null;
            sub.CursorPublishedAt = null;
            sub.LastCheckedAt = null;
            sub.LastError = null;
        }
        sub.UpdatedAt = _time.GetUtcNow();
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            return Resp<RssSubscriptionView>.Fail("feed url is already subscribed", RespCodes.BadRequest);
        }
        var views = await ToViewsAsync([sub], ct);
        return Resp<RssSubscriptionView>.Ok(views[0]);
    }

    /// <inheritdoc />
    public async Task<Resp> DeleteAsync(long id, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp.Fail("permission denied", RespCodes.Forbidden);
        var sub = await _db.MediaRssSubscriptions.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (sub is null) return Resp.Fail("subscription not found", RespCodes.NotFound);
        var candidates = await _db.MediaRssCandidates.Where(c => c.SubscriptionId == id).ToListAsync(ct);
        _db.MediaRssCandidates.RemoveRange(candidates);
        _db.MediaRssSubscriptions.Remove(sub);
        await _db.SaveChangesAsync(ct);
        return Resp.Ok();
    }

    // ==================================================================
    // 检查 / 试读
    // ==================================================================

    /// <inheritdoc />
    public async Task<Resp<RssCheckResult>> CheckAsync(long id, bool apply, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<RssCheckResult>.Fail("permission denied", RespCodes.Forbidden);
        var subscription = await _db.MediaRssSubscriptions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
        if (subscription is null) return Resp<RssCheckResult>.Fail("subscription not found", RespCodes.NotFound);

        RssFetchResult feed;
        try
        {
            feed = await _fetcher.FetchAsync(subscription.Url, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var error = SanitizeError(ex, subscription.Url);
            if (apply)
            {
                var tracked = await _db.MediaRssSubscriptions.FirstOrDefaultAsync(s => s.Id == id, ct);
                if (tracked is not null && tracked.UpdatedAt == subscription.UpdatedAt && tracked.Url == subscription.Url)
                {
                    tracked.LastError = error;
                    tracked.UpdatedAt = _time.GetUtcNow();
                    await _db.SaveChangesAsync(ct);
                }
            }
            return Resp<RssCheckResult>.Fail(error, RespCodes.BadRequest);
        }

        if (!apply)
        {
            var libraryIndex = await MediaRssMatcher.LoadLibraryIndexAsync(_db, subscription.LibraryId, ct);
            var existingKeys = (await _db.MediaRssCandidates.AsNoTracking()
                .Where(c => c.SubscriptionId == id).Select(c => c.DedupeKey).ToListAsync(ct))
                .ToHashSet(StringComparer.Ordinal);
            var inFlight = await _db.MediaRssCandidates.AsNoTracking()
                .Where(c => MediaRssCandidateStates.InFlightStates.Contains(c.State)).ToListAsync(ct);
            var (entries, counts) = ClassifyAll(feed, subscription.IncludeKeywords, subscription.ExcludeKeywords,
                libraryIndex, existingKeys, inFlight);
            return Resp<RssCheckResult>.Ok(new RssCheckResult
            {
                SubscriptionId = id,
                Applied = false,
                FeedTitle = feed.Title,
                Total = feed.Items.Count,
                Hits = counts.Hits,
                Duplicates = counts.Duplicates,
                Ingested = counts.Ingested,
                Excluded = counts.Excluded,
                Awaiting = counts.Awaiting,
                Entries = entries,
            });
        }

        await Gate.WaitAsync(ct);
        try
        {
            var sub = await _db.MediaRssSubscriptions.FirstOrDefaultAsync(s => s.Id == id, ct);
            if (sub is null) return Resp<RssCheckResult>.Fail("subscription not found", RespCodes.NotFound);
            await _db.Entry(sub).ReloadAsync(ct);
            if (_db.Entry(sub).State == EntityState.Detached || sub.Url != subscription.Url ||
                sub.Enabled != subscription.Enabled || sub.AutoDownload != subscription.AutoDownload ||
                sub.AutoOrganize != subscription.AutoOrganize || sub.LibraryId != subscription.LibraryId ||
                sub.DownloadTool != subscription.DownloadTool || sub.StagingDirectory != subscription.StagingDirectory ||
                sub.IncludeKeywords != subscription.IncludeKeywords || sub.ExcludeKeywords != subscription.ExcludeKeywords ||
                sub.Preset != subscription.Preset || sub.Pattern != subscription.Pattern ||
                (user.Id == User.SystemUserId && !sub.Enabled))
                return Resp<RssCheckResult>.Fail("subscription changed during fetch", RespCodes.Conflict);
            var now = _time.GetUtcNow();
            var libraryIndex = await MediaRssMatcher.LoadLibraryIndexAsync(_db, sub.LibraryId, ct);
            var existingKeys = (await _db.MediaRssCandidates.AsNoTracking()
                .Where(c => c.SubscriptionId == id).Select(c => c.DedupeKey).ToListAsync(ct))
                .ToHashSet(StringComparer.Ordinal);
            var inFlight = await _db.MediaRssCandidates.AsNoTracking()
                .Where(c => MediaRssCandidateStates.InFlightStates.Contains(c.State) && c.SubscriptionId != id)
                .ToListAsync(ct);

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var batchInFlight = new List<MediaRssCandidate>();
            var entries = new List<RssPreviewEntry>(feed.Items.Count);
            var counts = new ClassificationCounts();
            var submitted = 0;

            foreach (var item in feed.Items)
            {
                ct.ThrowIfCancellationRequested();
                // 已记录过的去重键：本次直接记为重复，不重复落库。
                var (entry, candidate) = Classify(
                    item, sub.IncludeKeywords, sub.ExcludeKeywords,
                    libraryIndex, existingKeys, seen, inFlight, batchInFlight);
                counts.Add(entry.Status);
                entries.Add(entry);
                if (candidate is null) continue;

                var entity = new MediaRssCandidate
                {
                    SubscriptionId = sub.Id,
                    EntryGuid = NullIfEmpty(item.Guid),
                    DedupeKey = candidate.DedupeKey,
                    Link = (item.Link ?? string.Empty).Trim(),
                    Title = Truncate(item.Title, 500),
                    EnclosureUrl = NullIfEmpty(entry.EnclosureUrl),
                    PublishedAt = item.PublishedAt,
                    Size = item.EnclosureLength,
                    TitleKey = NullIfEmpty(candidate.TitleKey),
                    MediaTitle = NullIfEmpty(candidate.MediaTitle),
                    Season = candidate.Season,
                    Episode = candidate.Episode,
                    Version = NullIfEmpty(candidate.Version),
                    MediaKey = candidate.MediaKey,
                    State = MediaRssCandidateStates.Pending,
                    CreatedAt = now,
                    UpdatedAt = now,
                };

                switch (entry.Status)
                {
                    case "excluded":
                        entity.State = MediaRssCandidateStates.Excluded;
                        entity.Reason = entry.Reason;
                        entity.CompletedAt = now;
                        entity.StageDirectory = null;
                        break;
                    case "ingested":
                        entity.State = MediaRssCandidateStates.Ingested;
                        entity.Reason = MediaRssReasons.LibraryDuplicate;
                        entity.ItemId = entry.ItemId;
                        entity.LibraryId = sub.LibraryId;
                        entity.CompletedAt = now;
                        break;
                    case "duplicate":
                        entity.State = MediaRssCandidateStates.Duplicate;
                        entity.Reason = entry.Reason;
                        entity.CompletedAt = now;
                        break;
                    case "awaiting_confirmation":
                        entity.State = MediaRssCandidateStates.AwaitingConfirmation;
                        entity.Reason = entry.Reason ?? MediaRssReasons.AmbiguousMatch;
                        entity.Error = entry.Reason;
                        break;
                    default:
                        entity.State = MediaRssCandidateStates.Pending;
                        break;
                }

                _db.MediaRssCandidates.Add(entity);
                await _db.SaveChangesAsync(ct);
                entry.CandidateId = entity.Id;

                if (entry.Status == "hit")
                {
                    if (sub.Enabled && sub.AutoDownload)
                    {
                        if (await SubmitDownloadAsync(entity, sub, ct)) submitted++;
                    }
                    // 同批次后续条目的跨源核对把刚发现的命中候选视为在途（避免同源两条不同 GUID 重复下载）。
                    candidate.Id = entity.Id;
                    candidate.State = entity.State is MediaRssCandidateStates.Submitting or MediaRssCandidateStates.Downloading
                        ? MediaRssCandidateStates.Downloading
                        : MediaRssCandidateStates.Pending;
                    batchInFlight.Add(candidate);
                }
            }

            // 游标：优先取最新发布时间的条目，否则取首条。
            var latest = feed.Items.Where(i => i.PublishedAt is not null)
                .OrderByDescending(i => i.PublishedAt).FirstOrDefault() ?? feed.Items.FirstOrDefault();
            if (latest is not null)
            {
                sub.CursorKey = MediaRssMatcher.ComputeDedupeKey(latest.Guid, latest.Link, latest.EnclosureUrl);
                sub.CursorPublishedAt = latest.PublishedAt;
            }
            sub.LastCheckedAt = now;
            sub.LastError = null;
            sub.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);

            return Resp<RssCheckResult>.Ok(new RssCheckResult
            {
                SubscriptionId = id,
                Applied = true,
                FeedTitle = feed.Title,
                Total = feed.Items.Count,
                Hits = counts.Hits,
                Duplicates = counts.Duplicates,
                Ingested = counts.Ingested,
                Excluded = counts.Excluded,
                Awaiting = counts.Awaiting,
                DownloadsSubmitted = submitted,
                Entries = entries,
            });
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<Resp<PageResp<RssCandidateView>>> ListCandidatesAsync(
        long subscriptionId, int page, int perPage, string? state, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<PageResp<RssCandidateView>>.Fail("permission denied", RespCodes.Forbidden);
        if (!await _db.MediaRssSubscriptions.AsNoTracking().AnyAsync(s => s.Id == subscriptionId, ct))
            return Resp<PageResp<RssCandidateView>>.Fail("subscription not found", RespCodes.NotFound);

        IQueryable<MediaRssCandidate> q = _db.MediaRssCandidates.AsNoTracking()
            .Where(c => c.SubscriptionId == subscriptionId);
        var states = (state ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (states.Length > 0) q = q.Where(c => states.Contains(c.State));

        var total = await q.LongCountAsync(ct);
        var p = Math.Max(1, page);
        var size = Math.Clamp(perPage, 1, MaxPageSize);
        var rows = await q.OrderByDescending(c => c.Id).Skip((p - 1) * size).Take(size).ToListAsync(ct);
        return Resp<PageResp<RssCandidateView>>.Ok(new PageResp<RssCandidateView>
        {
            Total = total,
            Content = rows.Select(ToCandidateView).ToList(),
        });
    }

    // ==================================================================
    // 候选操作（确认 / 手动下载 / 重试）
    // ==================================================================

    /// <inheritdoc />
    public async Task<Resp<RssCandidateView>> ConfirmCandidateAsync(long candidateId, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<RssCandidateView>.Fail("permission denied", RespCodes.Forbidden);
        await Gate.WaitAsync(ct);
        try
        {
            var candidate = await _db.MediaRssCandidates.FirstOrDefaultAsync(c => c.Id == candidateId, ct);
            if (candidate is null) return Resp<RssCandidateView>.Fail("candidate not found", RespCodes.NotFound);
            if (candidate.State != MediaRssCandidateStates.AwaitingConfirmation)
                return Resp<RssCandidateView>.Fail("candidate is not awaiting confirmation", RespCodes.Conflict);
            var sub = await _db.MediaRssSubscriptions.FirstOrDefaultAsync(s => s.Id == candidate.SubscriptionId, ct);
            if (sub is null) return Resp<RssCandidateView>.Fail("subscription not found", RespCodes.NotFound);

            if (sub.Enabled && sub.AutoDownload)
            {
                var submitted = await SubmitDownloadAsync(candidate, sub, ct);
                if (submitted) return Resp<RssCandidateView>.Ok(ToCandidateView(candidate));
            }
            else
            {
                candidate.State = MediaRssCandidateStates.Pending;
                candidate.Reason = null;
                candidate.Error = null;
                candidate.UpdatedAt = _time.GetUtcNow();
                await _db.SaveChangesAsync(ct);
            }
            return Resp<RssCandidateView>.Ok(ToCandidateView(candidate));
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<Resp<RssCandidateView>> DownloadCandidateAsync(long candidateId, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<RssCandidateView>.Fail("permission denied", RespCodes.Forbidden);
        await Gate.WaitAsync(ct);
        try
        {
            var candidate = await _db.MediaRssCandidates.FirstOrDefaultAsync(c => c.Id == candidateId, ct);
            if (candidate is null) return Resp<RssCandidateView>.Fail("candidate not found", RespCodes.NotFound);
            var sub = await _db.MediaRssSubscriptions.FirstOrDefaultAsync(s => s.Id == candidate.SubscriptionId, ct);
            if (sub is null) return Resp<RssCandidateView>.Fail("subscription not found", RespCodes.NotFound);

            if (candidate.Reason is MediaRssReasons.RootConflict or MediaRssReasons.TransferEvidenceMissing or MediaRssReasons.SubmitUnknown ||
                !string.IsNullOrEmpty(candidate.DownloadTaskId))
                return Resp<RssCandidateView>.Fail(candidate.Reason == MediaRssReasons.RootConflict ? "root_conflict" :
                    "check existing download in task center before retrying", RespCodes.Conflict);
            if (candidate.State is MediaRssCandidateStates.Downloading or MediaRssCandidateStates.Submitting
                or MediaRssCandidateStates.Downloaded or MediaRssCandidateStates.Indexing or MediaRssCandidateStates.Organizing
                or MediaRssCandidateStates.Organized or MediaRssCandidateStates.Scanning or MediaRssCandidateStates.Conflict
                or MediaRssCandidateStates.Ingested or MediaRssCandidateStates.Excluded or MediaRssCandidateStates.Duplicate)
                return Resp<RssCandidateView>.Fail($"candidate cannot be downloaded in state {candidate.State}", RespCodes.Conflict);
            if (candidate.State == MediaRssCandidateStates.Stored)
                return Resp<RssCandidateView>.Fail("candidate is already downloaded", RespCodes.Conflict);
            if (string.IsNullOrWhiteSpace(sub.DownloadTool) || string.IsNullOrWhiteSpace(sub.StagingDirectory))
                return Resp<RssCandidateView>.Fail("choose a download tool and staging directory first", RespCodes.BadRequest);

            // 跨源在途去重：同一媒体 / 版本已经在下载或整理时不再投递第二份。
            var identity = MediaRssMatcher.Parse(candidate.Title, candidate.EnclosureUrl);
            if (identity is not null)
            {
                var others = await _db.MediaRssCandidates.AsNoTracking()
                    .Where(c => MediaRssCandidateStates.InFlightStates.Contains(c.State) && c.Id != candidate.Id)
                    .ToListAsync(ct);
                var match = MediaRssMatcher.MatchInFlight(others, identity);
                if (match.Duplicate)
                    return Resp<RssCandidateView>.Fail("same media/version is already in flight", RespCodes.Conflict);
            }

            await SubmitDownloadAsync(candidate, sub, ct);
            if (candidate.State is MediaRssCandidateStates.Downloading or MediaRssCandidateStates.Submitting)
                return Resp<RssCandidateView>.Ok(ToCandidateView(candidate));
            return Resp<RssCandidateView>.Fail(candidate.Error ?? "failed to submit download",
                candidate.Reason == MediaRssReasons.RootConflict ? RespCodes.Conflict : RespCodes.BadRequest);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<Resp<RssCandidateView>> RetryCandidateAsync(long candidateId, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<RssCandidateView>.Fail("permission denied", RespCodes.Forbidden);
        await Gate.WaitAsync(ct);
        try
        {
            var candidate = await _db.MediaRssCandidates.FirstOrDefaultAsync(c => c.Id == candidateId, ct);
            if (candidate is null) return Resp<RssCandidateView>.Fail("candidate not found", RespCodes.NotFound);
            var sub = await _db.MediaRssSubscriptions.FirstOrDefaultAsync(s => s.Id == candidate.SubscriptionId, ct);
            if (sub is null) return Resp<RssCandidateView>.Fail("subscription not found", RespCodes.NotFound);
            var now = _time.GetUtcNow();
            using var rootLease = MediaRootOwnershipLease.TryRead(_db);
            if (rootLease == null ||
                candidate.StageDirectory != null && !await MediaDownloadTargetGuard.OwnsAsync(
                    _db, candidate.LibraryId ?? 0, candidate.StageDirectory, ct))
                return Resp<RssCandidateView>.Fail("root_conflict", RespCodes.Conflict);

            if (candidate.Reason is MediaRssReasons.RootConflict or MediaRssReasons.TransferEvidenceMissing)
            {
                var proof = await ReadReceiptAsync(candidate, ct);
                if (proof == null) return Resp<RssCandidateView>.Fail("original transfer receipt must be restored", 409);
                try { using var current = await MediaTransferReceipt.AcquireAsync(_targets, proof.Value.Task, proof.Value.Payload, ct); }
                catch (OfflineMediaTargetConflictException) { return Resp<RssCandidateView>.Fail("root_conflict", 409); }
                if (candidate.OrganizeBatchId is long batchId)
                {
                    var batch = await _organize.GetAsync(batchId, SystemActor, ct);
                    var plan = batch.Data;
                    if (batch.Code != 200 || plan == null || !await OrganizeMappingMatchesAsync(candidate, plan, ct) ||
                        !(plan.State == "completed" || plan.State == "preview" &&
                            plan.Groups.Count > 0 && plan.Groups.All(g => g.State == "skipped" &&
                            g.Items.All(i => i.State == "skipped" && i.Source == i.Target))))
                        return Resp<RssCandidateView>.Fail("review existing organize batch before retrying", 409);
                    candidate.Reason = candidate.Error = null;
                    await StartVerifyScanAsync(candidate, sub, now, ct);
                    return Resp<RssCandidateView>.Ok(ToCandidateView(candidate));
                }
                candidate.State = MediaRssCandidateStates.Downloaded;
                candidate.DownloadedAt = now;
                candidate.Reason = candidate.Error = null;
                candidate.StableChecks = 0;
                candidate.StageSignature = null;
                candidate.UpdatedAt = now;
                await _db.SaveChangesAsync(ct);
                return Resp<RssCandidateView>.Ok(ToCandidateView(candidate));
            }
            if (candidate.Reason == MediaRssReasons.OrganizePartial)
                return Resp<RssCandidateView>.Fail("review partially completed organize batch before retrying", 409);
            if (candidate.State is MediaRssCandidateStates.ScanFailed or MediaRssCandidateStates.Conflict ||
                candidate.State == MediaRssCandidateStates.Failed && candidate.Reason is
                    MediaRssReasons.OrganizePlanFailed or MediaRssReasons.NotIndexed or MediaRssReasons.OrganizePartial or
                    MediaRssReasons.IngestVerifyFailed or MediaRssReasons.OrganizeConfirmFailed)
            {
                var proof = await ReadReceiptAsync(candidate, ct);
                if (proof == null) return Resp<RssCandidateView>.Fail("completed transfer receipt missing", 409);
                try { using var current = await MediaTransferReceipt.AcquireAsync(_targets, proof.Value.Task, proof.Value.Payload, ct); }
                catch (OfflineMediaTargetConflictException) { return Resp<RssCandidateView>.Fail("root_conflict", 409); }
            }
            switch (candidate.State)
            {
                case MediaRssCandidateStates.ScanFailed:
                {
                    // 扫描失败只重试扫描：不重新下载、不重新整理。
                    candidate.State = candidate.ScanPurpose == "index"
                        ? MediaRssCandidateStates.Indexing
                        : MediaRssCandidateStates.Scanning;
                    candidate.Reason = null;
                    candidate.Error = null;
                    candidate.ScanStartedAt = null;
                    candidate.UpdatedAt = now;
                    await _db.SaveChangesAsync(ct);
                    var libId = candidate.LibraryId;
                    if (libId is long scanLib) await TriggerScanAsync(candidate, scanLib, ct);
                    return Resp<RssCandidateView>.Ok(ToCandidateView(candidate));
                }
                case MediaRssCandidateStates.Conflict:
                {
                    // 整理冲突：重新扫描暂存目录并生成新计划。
                    candidate.State = MediaRssCandidateStates.Indexing;
                    candidate.ScanPurpose = "index";
                    candidate.Reason = null;
                    candidate.Error = null;
                    candidate.ScanStartedAt = null;
                    candidate.StableChecks = 1;
                    candidate.UpdatedAt = now;
                    await _db.SaveChangesAsync(ct);
                    var libId = candidate.LibraryId;
                    if (libId is long lib) await TriggerScanAsync(candidate, lib, ct);
                    return Resp<RssCandidateView>.Ok(ToCandidateView(candidate));
                }
                case MediaRssCandidateStates.Submitting:
                {
                    var attached = await TryAttachSubmittedTaskAsync(candidate, ct);
                    if (!attached)
                        return Resp<RssCandidateView>.Fail(
                            "submission result is unknown; check the task center before retrying", RespCodes.Conflict);
                    return Resp<RssCandidateView>.Ok(ToCandidateView(candidate));
                }
                case MediaRssCandidateStates.Failed:
                {
                    var reason = candidate.Reason ?? string.Empty;
                    if (reason is MediaRssReasons.SubmitFailed or MediaRssReasons.DownloadFailed
                        or MediaRssReasons.DownloadCancelled or MediaRssReasons.TaskMissing
                        or MediaRssReasons.SubmitUnknown or MediaRssReasons.DownloadEmpty)
                    {
                        // 已有父任务时只处理失败阶段，不能按 URL 另建下载。
                        if (!string.IsNullOrEmpty(candidate.DownloadTaskId))
                        {
                            var id = candidate.DownloadTaskId;
                            var type = MediaDownloadService.ResolveDownType(candidate.DownloadTool);
                            var child = await _db.BackgroundTasks.AsNoTracking()
                                .SingleOrDefaultAsync(t => t.DedupeKey == "transfer:" + id, ct);
                            if (child?.State == TaskState.Succeeded)
                                return await PromoteDownloadedAsync(candidate, now, ct)
                                    ? Resp<RssCandidateView>.Ok(ToCandidateView(candidate))
                                    : Resp<RssCandidateView>.Fail("original transfer receipt or grant must be verified", 409);
                            var state = child?.State ?? (await _tasks.InfoAsync(type, id, ct)).Data?.State;
                            if (state is null || child is null && state == TaskState.Succeeded)
                                return Resp<RssCandidateView>.Fail("check download and transfer in task center", RespCodes.Conflict);
                            if (state is TaskState.Errored or TaskState.Canceled)
                            {
                                if (!await MediaTransferReceipt.CheckTaskGrantAsync(_db, _targets, child?.Id ?? id,
                                    candidate.LibraryId ?? 0, candidate.StageDirectory ?? "", User.SystemUserId, ct))
                                    return Resp<RssCandidateView>.Fail("original target grant must be verified", 409);
                                var retry = await _tasks.RetryAsync(child?.Type ?? type, child?.Id ?? id, ct);
                                if (retry.Code != 200) return Resp<RssCandidateView>.Fail(retry.Message, retry.Code);
                            }
                            candidate.State = MediaRssCandidateStates.Downloading;
                            candidate.Reason = candidate.Error = null;
                            candidate.UpdatedAt = now;
                            await _db.SaveChangesAsync(ct);
                            return Resp<RssCandidateView>.Ok(ToCandidateView(candidate));
                        }
                        // 先查任务中心是否已有该 URL 的任务，禁止重复投递。
                        var existing = await FindSubmittedTaskAsync(candidate, ct);
                        if (existing is not null)
                        {
                            candidate.DownloadTaskId = existing.Id;
                            candidate.State = MediaRssCandidateStates.Downloading;
                            candidate.Reason = null;
                            candidate.Error = null;
                            candidate.UpdatedAt = now;
                            await _db.SaveChangesAsync(ct);
                            return Resp<RssCandidateView>.Ok(ToCandidateView(candidate));
                        }
                        if (reason == MediaRssReasons.SubmitUnknown)
                            return Resp<RssCandidateView>.Fail("submission result is unknown; check task center", RespCodes.Conflict);
                        if (string.IsNullOrWhiteSpace(sub.DownloadTool) || string.IsNullOrWhiteSpace(sub.StagingDirectory))
                            return Resp<RssCandidateView>.Fail("choose a download tool and staging directory first", RespCodes.BadRequest);
                        await SubmitDownloadAsync(candidate, sub, ct);
                        if (candidate.State is MediaRssCandidateStates.Downloading or MediaRssCandidateStates.Submitting)
                            return Resp<RssCandidateView>.Ok(ToCandidateView(candidate));
                        return Resp<RssCandidateView>.Fail(candidate.Error ?? "failed to submit download",
                candidate.Reason == MediaRssReasons.RootConflict ? RespCodes.Conflict : RespCodes.BadRequest);
                    }
                    if (reason is MediaRssReasons.OrganizePlanFailed or MediaRssReasons.NotIndexed or MediaRssReasons.OrganizePartial)
                    {
                        var libId = candidate.LibraryId;
                        if (libId is null) return Resp<RssCandidateView>.Fail("library is not configured", RespCodes.BadRequest);
                        candidate.State = MediaRssCandidateStates.Indexing;
                        candidate.ScanPurpose = "index";
                        candidate.Reason = null;
                        candidate.Error = null;
                        candidate.ScanStartedAt = null;
                        candidate.StableChecks = 1;
                        candidate.UpdatedAt = now;
                        await _db.SaveChangesAsync(ct);
                        await TriggerScanAsync(candidate, libId.Value, ct);
                        return Resp<RssCandidateView>.Ok(ToCandidateView(candidate));
                    }
                    if (reason is MediaRssReasons.IngestVerifyFailed or MediaRssReasons.OrganizeConfirmFailed)
                    {
                        var libId = candidate.LibraryId;
                        if (libId is null) return Resp<RssCandidateView>.Fail("library is not configured", RespCodes.BadRequest);
                        candidate.State = MediaRssCandidateStates.Scanning;
                        candidate.ScanPurpose = "verify";
                        candidate.Reason = null;
                        candidate.Error = null;
                        candidate.ScanStartedAt = null;
                        candidate.UpdatedAt = now;
                        await _db.SaveChangesAsync(ct);
                        await TriggerScanAsync(candidate, libId.Value, ct);
                        return Resp<RssCandidateView>.Ok(ToCandidateView(candidate));
                    }
                    return Resp<RssCandidateView>.Fail("retry is not supported for this failure", RespCodes.BadRequest);
                }
                case MediaRssCandidateStates.Pending:
                case MediaRssCandidateStates.AwaitingConfirmation:
                {
                    await SubmitDownloadAsync(candidate, sub, ct);
                    if (candidate.State is MediaRssCandidateStates.Downloading or MediaRssCandidateStates.Submitting)
                        return Resp<RssCandidateView>.Ok(ToCandidateView(candidate));
                    return Resp<RssCandidateView>.Fail(candidate.Error ?? "failed to submit download",
                candidate.Reason == MediaRssReasons.RootConflict ? RespCodes.Conflict : RespCodes.BadRequest);
                }
                default:
                    return Resp<RssCandidateView>.Fail($"candidate cannot be retried in state {candidate.State}", RespCodes.Conflict);
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    // ==================================================================
    // 定时调度与后台推进
    // ==================================================================

    /// <inheritdoc />
    public async Task<int> CheckDueAsync(CancellationToken ct = default)
    {
        var subs = await _db.MediaRssSubscriptions.AsNoTracking()
            .Where(s => s.Enabled)
            .OrderBy(s => s.Id)
            .Select(s => new { s.Id, s.LastCheckedAt, s.LastError, s.UpdatedAt, s.CheckIntervalMinutes })
            .ToListAsync(ct);
        var now = _time.GetUtcNow();
        var checkedCount = 0;
        foreach (var sub in subs)
        {
            ct.ThrowIfCancellationRequested();
            var interval = TimeSpan.FromMinutes(Math.Clamp(sub.CheckIntervalMinutes, 5, 10080));
            var lastAttempt = sub.LastError is null ? sub.LastCheckedAt : sub.UpdatedAt;
            var due = lastAttempt is null || now - lastAttempt.Value >= interval;
            if (!due) continue;
            try
            {
                var resp = await CheckAsync(sub.Id, apply: true, SystemActor, ct);
                if (resp.Code == RespCodes.Ok) checkedCount++;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "rss subscription {SubscriptionId} check failed", sub.Id);
            }
        }
        return checkedCount;
    }

    /// <inheritdoc />
    public async Task<int> ReconcileAsync(CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var ids = await _db.MediaRssCandidates.AsNoTracking()
                .Where(c => c.State == MediaRssCandidateStates.Submitting
                            || c.State == MediaRssCandidateStates.Downloading
                            || c.State == MediaRssCandidateStates.Downloaded
                            || c.State == MediaRssCandidateStates.Indexing
                            || c.State == MediaRssCandidateStates.Organizing
                            || c.State == MediaRssCandidateStates.Organized
                            || c.State == MediaRssCandidateStates.Scanning
                            || c.State == MediaRssCandidateStates.ScanFailed)
                .OrderBy(c => c.Id)
                .Select(c => c.Id)
                .ToListAsync(ct);
            if (ids.Count == 0) return 0;

            var subs = await _db.MediaRssSubscriptions.ToDictionaryAsync(s => s.Id, ct);
            var changed = 0;
            foreach (var id in ids)
            {
                ct.ThrowIfCancellationRequested();
                var candidate = await _db.MediaRssCandidates.FirstOrDefaultAsync(c => c.Id == id, ct);
                if (candidate is null) continue;
                var before = candidate.State;
                MediaRssSubscription? sub = null;
                try
                {
                    if (subs.TryGetValue(candidate.SubscriptionId, out sub))
                        await AdvanceCandidateAsync(candidate, sub, ct);
                    else
                    {
                        candidate.State = MediaRssCandidateStates.Failed;
                        candidate.Reason = MediaRssReasons.SubmitFailed;
                        candidate.Error = "subscription no longer exists";
                        candidate.UpdatedAt = _time.GetUtcNow();
                        await _db.SaveChangesAsync(ct);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "rss candidate {CandidateId} reconcile failed", id);
                    candidate = await _db.MediaRssCandidates.FirstOrDefaultAsync(c => c.Id == id, ct);
                    if (candidate is not null)
                    {
                        candidate.State = MediaRssCandidateStates.Failed;
                        candidate.Reason = MediaRssReasons.IngestFailed;
                        candidate.Error = Truncate(RssUrlMasker.SanitizeMessage(ex.Message, sub?.Url, 400), MaxErrorLength);
                        candidate.UpdatedAt = _time.GetUtcNow();
                        await _db.SaveChangesAsync(ct);
                    }
                }
                if (candidate is not null && candidate.State != before) changed++;
            }
            return changed;
        }
        finally
        {
            Gate.Release();
        }
    }

    // ==================================================================
    // 候选推进（仅由 ReconcileAsync 在 Gate 内调用）
    // ==================================================================

    private async Task AdvanceCandidateAsync(MediaRssCandidate c, MediaRssSubscription sub, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        using var rootLease = MediaRootOwnershipLease.TryRead(_db);
        if (rootLease == null || c.Reason == MediaRssReasons.RootConflict) return;
        if (c.StageDirectory != null && !await MediaDownloadTargetGuard.OwnsAsync(
            _db, c.LibraryId ?? 0, c.StageDirectory, ct))
        {
            c.State = MediaRssCandidateStates.Conflict;
            c.Reason = MediaRssReasons.RootConflict;
            c.Error = "root_conflict";
            c.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);
            return;
        }
        IOfflineMediaTargetLease? targetLease = null;
        if (c.State is MediaRssCandidateStates.Downloaded or MediaRssCandidateStates.Indexing or
            MediaRssCandidateStates.Organizing or MediaRssCandidateStates.Organized or
            MediaRssCandidateStates.Scanning or MediaRssCandidateStates.ScanFailed)
        {
            var receipt = await ReadReceiptAsync(c, ct);
            if (receipt == null)
            {
                await FailAsync(c, MediaRssReasons.TransferEvidenceMissing, "completed transfer receipt is missing or inconsistent", now, ct);
                return;
            }
            try { targetLease = await MediaTransferReceipt.AcquireAsync(_targets, receipt.Value.Task, receipt.Value.Payload, ct); }
            catch (OfflineMediaTargetConflictException)
            {
                await FailAsync(c, MediaRssReasons.RootConflict, "root_conflict", now, ct);
                return;
            }
        }
        using var grant = targetLease;
        switch (c.State)
        {
            case MediaRssCandidateStates.Submitting:
            {
                var task = await FindSubmittedTaskAsync(c, ct);
                if (task is not null)
                {
                    c.DownloadTaskId = task.Id;
                    c.State = MediaRssCandidateStates.Downloading;
                    c.Reason = null;
                    c.Error = null;
                    c.UpdatedAt = now;
                    await _db.SaveChangesAsync(ct);
                }
                else if (now - c.UpdatedAt > SubmitGrace)
                {
                    c.State = MediaRssCandidateStates.Failed;
                    c.Reason = MediaRssReasons.SubmitUnknown;
                    c.Error = "submission result unknown; check the task center before retrying";
                    c.UpdatedAt = now;
                    await _db.SaveChangesAsync(ct);
                }
                return;
            }
            case MediaRssCandidateStates.Downloading:
            {
                if (string.IsNullOrWhiteSpace(c.DownloadTaskId))
                {
                    c.State = MediaRssCandidateStates.Submitting;
                    c.UpdatedAt = now;
                    await _db.SaveChangesAsync(ct);
                    return;
                }
                var type = MediaDownloadService.ResolveDownType(c.DownloadTool);
                var id = c.DownloadTaskId;
                var info = await _tasks.InfoAsync(type, id, ct);
                var parent = await _db.BackgroundTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, ct);
                var transfer = await _db.BackgroundTasks.AsNoTracking()
                    .SingleOrDefaultAsync(t => t.DedupeKey == "transfer:" + id, ct);

                // The independent, durable child receipt survives clearing a completed parent.
                // Never treat a missing in-memory parent as permission to submit again.
                if (transfer != null)
                {
                    if (transfer.State != TaskState.Succeeded &&
                        !await MediaTransferReceipt.CheckTaskGrantAsync(_db, _targets, transfer.Id,
                        c.LibraryId ?? 0, c.StageDirectory ?? "", User.SystemUserId, ct))
                    {
                        await FailAsync(c, MediaRssReasons.TransferEvidenceMissing, "original transfer grant must be verified", now, ct);
                        return;
                    }
                    if (transfer.State is TaskState.Pending or TaskState.Running or TaskState.Canceling) return;
                    if (transfer.State != TaskState.Succeeded)
                    {
                        await FailAsync(c, transfer.Error == "root_conflict" ? MediaRssReasons.RootConflict :
                            transfer.State == TaskState.Canceled ? MediaRssReasons.DownloadCancelled : MediaRssReasons.DownloadFailed,
                            transfer.Error ?? "transfer failed or cancelled", now, ct);
                        return;
                    }
                    // TaskService can expose success before its final parent state is persisted.
                    // Briefly wait for the original parent condition, not for a fresh submission.
                    if (parent?.State is TaskState.Pending or TaskState.Running or TaskState.Canceling ||
                        parent == null && info.Data?.State is TaskState.Pending or TaskState.Running or TaskState.Canceling)
                    {
                        if (now - (transfer.EndTime ?? c.UpdatedAt) <= SubmitGrace) return;
                        await FailAsync(c, MediaRssReasons.TransferEvidenceMissing,
                            "download parent has not reached a consistent durable terminal state", now, ct);
                        return;
                    }
                    await PromoteDownloadedAsync(c, now, ct);
                    return;
                }

                var state = parent?.State ?? info.Data?.State;
                switch (state)
                {
                    case TaskState.Pending:
                    case TaskState.Running:
                    case TaskState.Canceling:
                        return;
                    case TaskState.Succeeded:
                        // Child creation and parent success persist separately. Bound the grace period.
                        if (now - (parent?.EndTime ?? info.Data?.EndTime ?? c.UpdatedAt) <= SubmitGrace) return;
                        await FailAsync(c, MediaRssReasons.TaskMissing, "transfer task missing; check task center", now, ct);
                        return;
                    case TaskState.Errored:
                        await FailAsync(c, MediaRssReasons.DownloadFailed,
                            parent?.Error ?? info.Data?.Error ?? "download failed", now, ct);
                        return;
                    case TaskState.Canceled:
                        await FailAsync(c, MediaRssReasons.DownloadCancelled, "download task was cancelled", now, ct);
                        return;
                    default:
                        await FailAsync(c, MediaRssReasons.TaskMissing, "download and transfer task not found", now, ct);
                        return;
                }
            }
            case MediaRssCandidateStates.Downloaded:
            {
                await AdvanceDownloadedAsync(c, sub, now, ct);
                return;
            }
            case MediaRssCandidateStates.Indexing:
            {
                var libId = c.LibraryId;
                if (libId is null)
                {
                    await FailAsync(c, MediaRssReasons.OrganizePlanFailed, "library is not configured", now, ct);
                    return;
                }
                var scanState = await WaitScanAsync(c, libId.Value, now, targetLease, ct);
                if (scanState != "completed") return;
                try { if (grant != null) await grant.ValidateAsync(ct); }
                catch (OfflineMediaTargetConflictException)
                { await FailAsync(c, MediaRssReasons.RootConflict, "root_conflict", now, ct); return; }
                await BeginOrganizeAsync(c, sub, libId.Value, now, ct);
                return;
            }
            case MediaRssCandidateStates.Organizing:
            {
                await AdvanceOrganizingAsync(c, sub, now, ct);
                return;
            }
            case MediaRssCandidateStates.Organized:
            {
                await StartVerifyScanAsync(c, sub, now, ct);
                return;
            }
            case MediaRssCandidateStates.Scanning:
            {
                var libId = c.LibraryId;
                if (libId is null)
                {
                    await FailAsync(c, MediaRssReasons.IngestFailed, "library is not configured", now, ct);
                    return;
                }
                var scanState = await WaitScanAsync(c, libId.Value, now, targetLease, ct);
                if (scanState != "completed") return;
                try { if (grant != null) await grant.ValidateAsync(ct); }
                catch (OfflineMediaTargetConflictException)
                { await FailAsync(c, MediaRssReasons.RootConflict, "root_conflict", now, ct); return; }
                await VerifyIngestedAsync(c, sub, libId.Value, now, targetLease, ct);
                return;
            }
            case MediaRssCandidateStates.ScanFailed:
            {
                // 扫描失败仅重试扫描：间隔一段时间后自动重新触发，不重放下载 / 移动。
                if (now - c.UpdatedAt < ScanRetryDelay) return;
                var libId = c.LibraryId;
                if (libId is null) return;
                c.State = c.ScanPurpose == "index" ? MediaRssCandidateStates.Indexing : MediaRssCandidateStates.Scanning;
                c.Reason = null;
                c.Error = null;
                c.ScanStartedAt = null;
                c.UpdatedAt = now;
                await _db.SaveChangesAsync(ct);
                await TriggerScanAsync(c, libId.Value, ct);
                return;
            }
        }
    }

    private async Task<bool> PromoteDownloadedAsync(MediaRssCandidate c, DateTimeOffset now, CancellationToken ct)
    {
        var proof = await ReadReceiptAsync(c, ct);
        if (proof == null)
        {
            await FailAsync(c, MediaRssReasons.TransferEvidenceMissing, "completed transfer receipt is missing or inconsistent", now, ct);
            return false;
        }
        try
        {
            using var current = await MediaTransferReceipt.AcquireAsync(_targets, proof.Value.Task, proof.Value.Payload, ct);
        }
        catch (OfflineMediaTargetConflictException)
        {
            await FailAsync(c, MediaRssReasons.RootConflict, "root_conflict", now, ct);
            return false;
        }
        c.State = MediaRssCandidateStates.Downloaded;
        c.Reason = c.Error = null;
        c.DownloadedAt = now;
        c.StageSignature = null;
        c.StableChecks = 0;
        c.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);
        return true;
    }

    private async Task AdvanceDownloadedAsync(MediaRssCandidate c, MediaRssSubscription sub, DateTimeOffset now, CancellationToken ct)
    {
        var dir = c.StageDirectory;
        List<(string Relative, long Size, long Stamp)> files;
        if (string.IsNullOrWhiteSpace(dir))
        {
            files = [];
        }
        else
        {
            try
            {
                files = await ListStagedFilesAsync(dir, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 目录暂不存在 / 不可读：等待重试，超时后判空。
                files = [];
                _logger?.LogDebug(ex, "rss candidate {CandidateId} stage directory listing failed", c.Id);
            }
        }

        var receipt = await ReadReceiptAsync(c, ct);
        if (receipt == null) return;
        var expected = receipt.Value.Payload.Files.ToDictionary(f => f.Relative, f => f.Size, StringComparer.Ordinal);
        // Only the receipted manifest is eligible: an extra file, alias, or changed byte count requires review.
        if (files.Select(f => f.Relative).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count ||
            files.Any(f => !expected.TryGetValue(f.Relative, out var size) || size != f.Size))
        {
            await FailAsync(c, MediaRssReasons.TransferEvidenceMissing, "staging files do not match completed transfer receipt", now, ct);
            return;
        }
        if (files.Count != expected.Count)
        {
            if (c.DownloadedAt is { } done && now - done > DownloadEmptyTimeout)
                await FailAsync(c, MediaRssReasons.DownloadEmpty, "download finished but expected video or other file is missing in staging directory", now, ct);
            return;
        }

        var signature = MediaRssMatcher.Signature(files);
        if (string.Equals(signature, c.StageSignature, StringComparison.Ordinal))
            c.StableChecks++;
        else
        {
            c.StageSignature = signature;
            c.StableChecks = 1;
        }
        c.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);
        if (c.StableChecks < 2) return; // 需要连续两次观察到相同的文件快照，确认写入已稳定。

        var libId = c.LibraryId;
        if (sub.AutoOrganize)
        {
            if (libId is null)
            {
                await FailAsync(c, MediaRssReasons.OrganizePlanFailed, "auto organize requires a target library", now, ct);
                return;
            }
            var lib = await _db.MediaLibraries.AsNoTracking().FirstOrDefaultAsync(l => l.Id == libId.Value, ct);
            if (lib is null)
            {
                await FailAsync(c, MediaRssReasons.OrganizePlanFailed, "target library not found", now, ct);
                return;
            }
            if (!string.IsNullOrWhiteSpace(dir) && !IsUnder(dir, NormalizeDir(lib.Path)))
            {
                await FailAsync(c, MediaRssReasons.OrganizePlanFailed,
                    "staging directory must be inside the target library path", now, ct);
                return;
            }
            c.LibraryId = libId;
            c.State = MediaRssCandidateStates.Indexing;
            c.ScanPurpose = "index";
            c.Reason = null;
            c.Error = null;
            c.ScanStartedAt = null;
            c.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);
            await TriggerScanAsync(c, libId.Value, ct);
            return;
        }

        if (libId is long plainLibId)
        {
            var lib = await _db.MediaLibraries.AsNoTracking().FirstOrDefaultAsync(l => l.Id == plainLibId, ct);
            if (lib is not null && !string.IsNullOrWhiteSpace(dir) && IsUnder(dir, NormalizeDir(lib.Path)))
            {
                c.LibraryId = plainLibId;
                c.State = MediaRssCandidateStates.Scanning;
                c.ScanPurpose = "verify";
                c.Reason = null;
                c.Error = null;
                c.ScanStartedAt = null;
                c.UpdatedAt = now;
                await _db.SaveChangesAsync(ct);
                await TriggerScanAsync(c, plainLibId, ct);
                return;
            }
        }

        // 未配置目标库（或暂存目录不在库内）：只保留暂存目录里的文件，不触发扫描。
        c.State = MediaRssCandidateStates.Stored;
        c.Reason = MediaRssReasons.NoLibrary;
        c.Error = null;
        c.CompletedAt = now;
        c.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);
    }

    private async Task<string> WaitScanAsync(MediaRssCandidate c, long libraryId, DateTimeOffset now,
        IOfflineMediaTargetLease? targetLease, CancellationToken ct)
    {
        var progressResp = await _scans.GetProgressAsync(libraryId, ct);
        var state = progressResp.Data?.State ?? "idle";
        if (c.ReadyAt is { } ready && state != "running")
        {
            var latest = await _db.MediaScanLogs.AsNoTracking().Where(l => l.LibraryId == libraryId)
                .OrderByDescending(l => l.Id).FirstOrDefaultAsync(ct);
            var receipt = await ReadReceiptAsync(c, ct);
            if (receipt != null && latest != null && latest.StartedAt >= ready &&
                MediaTransferReceipt.IsVerifiedScan(latest, libraryId, receipt.Value.Task.EndTime!.Value,
                    receipt.Value.Payload.MediaTarget!, targetLease?.RootRuntimeDigest))
            {
                c.VerifiedRunId = latest.RunId;
                await _db.SaveChangesAsync(ct);
                return "completed";
            }
            if (progressResp.Data?.StartedAt is { } started && started < ready)
            {
                await TriggerScanAsync(c, libraryId, ct);
                return "running";
            }
            if (state == "completed")
            {
                await FailAsync(c, MediaRssReasons.ScanFailed, "completed scan has no matching durable full coverage receipt", now, ct);
                return "failed";
            }
        }

        if (state == "idle")
        {
            // 服务重启后扫描进度是内存态，第一次看到 idle 时重新触发一次（运行中会返回 409）。
            if (c.ScanStartedAt is null || now - c.ScanStartedAt > ScanIdleGrace)
            {
                var started = await _scans.StartAsync(libraryId, SystemActor, ct);
                if (started.Code == RespCodes.Ok || started.Code == RespCodes.Conflict)
                {
                    c.ScanStartedAt = now;
                    c.UpdatedAt = now;
                    await _db.SaveChangesAsync(ct);
                    return "running";
                }
                await FailAsync(c, MediaRssReasons.ScanFailed, "failed to start library scan: " + started.Message, now, ct);
                return "failed";
            }
            return "running";
        }

        if (state == "running")
        {
            if (c.ScanStartedAt is { } startedAt && now - startedAt > ScanTimeout)
            {
                await FailAsync(c, MediaRssReasons.ScanFailed, "library scan timed out", now, ct);
                return "failed";
            }
            return "running";
        }

        if (state is "failed" or "cancelled")
        {
            c.State = MediaRssCandidateStates.ScanFailed;
            c.Reason = MediaRssReasons.ScanFailed;
            c.Error = "library scan " + state;
            c.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);
            return "failed";
        }

        return "running"; // no durable completed scan, no ingestion
    }

    private async Task BeginOrganizeAsync(MediaRssCandidate c, MediaRssSubscription sub, long libraryId, DateTimeOffset now, CancellationToken ct)
    {
        var stageDir = c.StageDirectory ?? string.Empty;
        var prefix = stageDir.TrimEnd('/') + "/";
        var receipt = await ReadReceiptAsync(c, ct);
        if (receipt == null || c.VerifiedRunId == null) return;
        var expected = receipt.Value.Payload.Files.Where(f => MediaOrganizeNaming.IsVideoFile(f.Relative))
            .ToDictionary(f => prefix + f.Relative, f => f.Size, StringComparer.Ordinal);
        var candidates = await _db.MediaFiles.AsNoTracking()
            .Where(f => f.Path.StartsWith(prefix) && f.Availability == MediaAvailability.Available &&
                f.LastVerifiedRunId == c.VerifiedRunId &&
                _db.MediaItems.Any(i => i.Id == f.ItemId && i.LibraryId == libraryId))
            .Select(f => new { f.Id, f.Path, f.Size }).ToListAsync(ct);
        var fileIds = candidates.Where(f => expected.TryGetValue(f.Path, out var size) && size == f.Size).Select(f => f.Id).ToList();
        if (fileIds.Count != expected.Count || expected.Keys.Any(path => candidates.Count(f => f.Path == path &&
            f.Size == expected[path]) != 1))
        {
            await FailAsync(c, MediaRssReasons.NotIndexed, "full scan did not verify all transferred videos", now, ct);
            return;
        }

        var plan = await _organize.PlanAsync(libraryId, new OrganizePlanRequest
        {
            Preset = sub.Preset,
            Pattern = sub.Pattern,
            FileIds = fileIds.ToArray(),
        }, SystemActor, ct);
        if (plan.Code != RespCodes.Ok || plan.Data is null)
        {
            await FailAsync(c, MediaRssReasons.OrganizePlanFailed, RssUrlMasker.SanitizeMessage(plan.Message, sub.Url, 400), now, ct);
            return;
        }

        var batch = plan.Data;
        c.OrganizeBatchId = batch.Id;
        if (batch.ConflictGroups > 0 || batch.ReadyGroups == 0 && batch.SkippedGroups == 0)
        {
            var conflict = batch.Groups.FirstOrDefault(g => g.State == "conflict");
            c.State = MediaRssCandidateStates.Conflict;
            c.Reason = conflict?.Reason ?? MediaRssReasons.OrganizeConflict;
            c.Error = Truncate(conflict?.Detail ?? "organize plan has conflicts; resolve them before retrying", MaxErrorLength);
            c.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);
            return;
        }
        if (!await OrganizeMappingMatchesAsync(c, batch, ct))
        {
            await FailAsync(c, MediaRssReasons.TransferEvidenceMissing, "organize plan does not match transfer receipt", now, ct);
            return;
        }
        if (batch.ReadyGroups == 0)
        {
            // 全部 skipped（目标路径与源一致，无需移动）：直接进入核验扫描。
            c.State = MediaRssCandidateStates.Organized;
            c.Reason = null;
            c.Error = null;
            c.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);
            await StartVerifyScanAsync(c, sub, now, ct);
            return;
        }

        await ConfirmOrganizeAsync(c, batch, now, ct);
    }

    private async Task AdvanceOrganizingAsync(MediaRssCandidate c, MediaRssSubscription sub, DateTimeOffset now, CancellationToken ct)
    {
        if (c.OrganizeBatchId is not long batchId)
        {
            await FailAsync(c, MediaRssReasons.OrganizeConfirmFailed, "organize batch id is missing", now, ct);
            return;
        }
        var loaded = await _organize.GetAsync(batchId, SystemActor, ct);
        if (loaded.Code != RespCodes.Ok || loaded.Data is null)
        {
            await FailAsync(c, MediaRssReasons.OrganizeConfirmFailed, "organize batch not found", now, ct);
            return;
        }
        var batch = loaded.Data;
        if (batch.State == "completed")
        {
            c.State = MediaRssCandidateStates.Organized;
            c.Reason = null;
            c.Error = null;
            c.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);
            await StartVerifyScanAsync(c, sub, now, ct);
            return;
        }
        if (batch.State == "running") return; // 整理执行中（例如另一处正在确认）等待下一轮
        if (batch.State == "preview")
        {
            // 崩溃发生在 Plan 与 Confirm 之间：重新确认可执行组。
            await ConfirmOrganizeAsync(c, batch, now, ct);
            return;
        }
        var failedGroup = batch.Groups.FirstOrDefault(g => g.State is "conflict" or "failed");
        if (batch.State == "partial")
        {
            c.State = MediaRssCandidateStates.Conflict;
            c.Reason = MediaRssReasons.OrganizePartial;
            c.Error = Truncate(batch.Error ?? failedGroup?.Detail ?? "organize partially completed", MaxErrorLength);
            c.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);
            return;
        }
        c.State = MediaRssCandidateStates.Conflict;
        c.Reason = failedGroup?.Reason ?? MediaRssReasons.OrganizeConflict;
        c.Error = Truncate(batch.Error ?? failedGroup?.Detail ?? "organize failed", MaxErrorLength);
        c.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);
    }

    private async Task ConfirmOrganizeAsync(MediaRssCandidate c, OrganizeBatchView batch, DateTimeOffset now, CancellationToken ct)
    {
        if (!await OrganizeMappingMatchesAsync(c, batch, ct))
        {
            await FailAsync(c, MediaRssReasons.TransferEvidenceMissing, "organize plan does not match transfer receipt", now, ct);
            return;
        }
        var readyGroupIds = batch.Groups.Where(g => g.State == "ready").Select(g => g.Id).ToArray();
        if (readyGroupIds.Length == 0)
        {
            c.State = MediaRssCandidateStates.Organized;
            c.Reason = null;
            c.Error = null;
            c.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);
            return;
        }
        c.State = MediaRssCandidateStates.Organizing;
        c.Reason = null;
        c.Error = null;
        c.UpdatedAt = now;
        await _db.SaveChangesAsync(ct); // 先记意图，崩溃后按批次现状对账

        var confirm = await _organize.ConfirmAsync(batch.Id, new OrganizeConfirmRequest
        {
            Revision = batch.Revision,
            GroupIds = readyGroupIds,
        }, SystemActor, ct);
        if (confirm.Code != RespCodes.Ok || confirm.Data is null)
        {
            await FailAsync(c, MediaRssReasons.OrganizeConfirmFailed,
                RssUrlMasker.SanitizeMessage(confirm.Message, null, 400), now, ct);
            return;
        }
        var result = confirm.Data;
        if (result.State == "completed")
        {
            c.State = MediaRssCandidateStates.Organized;
            c.Reason = null;
            c.Error = null;
            c.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);
            return;
        }
        var failedGroup = result.Groups.FirstOrDefault(g => g.State is "conflict" or "failed");
        if (result.State == "partial")
        {
            c.State = MediaRssCandidateStates.Conflict;
            c.Reason = MediaRssReasons.OrganizePartial;
            c.Error = Truncate(result.Error ?? failedGroup?.Detail ?? "organize partially completed", MaxErrorLength);
        }
        else
        {
            c.State = MediaRssCandidateStates.Conflict;
            c.Reason = failedGroup?.Reason ?? MediaRssReasons.OrganizeConflict;
            c.Error = Truncate(result.Error ?? failedGroup?.Detail ?? "organize failed", MaxErrorLength);
        }
        c.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);
    }

    private async Task StartVerifyScanAsync(MediaRssCandidate c, MediaRssSubscription sub, DateTimeOffset now, CancellationToken ct)
    {
        var libId = c.LibraryId;
        if (libId is null)
        {
            await FailAsync(c, MediaRssReasons.IngestFailed, "library is not configured", now, ct);
            return;
        }
        c.LibraryId = libId;
        c.State = MediaRssCandidateStates.Scanning;
        c.ScanPurpose = "verify";
        c.Reason = null;
        c.Error = null;
        c.ScanStartedAt = null;
        c.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);
        await TriggerScanAsync(c, libId.Value, ct);
    }

    private async Task VerifyIngestedAsync(MediaRssCandidate c, MediaRssSubscription sub, long libraryId, DateTimeOffset now,
        IOfflineMediaTargetLease? targetLease, CancellationToken ct)
    {
        long? itemId = null;
        var receipt = await ReadReceiptAsync(c, ct);
        if (receipt == null || c.VerifiedRunId == null) return;
        var prefix = c.StageDirectory!.TrimEnd('/') + "/";
        var expected = receipt.Value.Payload.Files.Where(f => MediaOrganizeNaming.IsVideoFile(f.Relative))
            .ToDictionary(f => prefix + f.Relative, f => f.Size, StringComparer.Ordinal);
        var scan = await _db.MediaScanLogs.AsNoTracking().SingleOrDefaultAsync(l =>
            l.LibraryId == libraryId && l.RunId == c.VerifiedRunId, ct);
        if (scan == null || !MediaTransferReceipt.IsVerifiedScan(scan, libraryId, receipt.Value.Task.EndTime!.Value, receipt.Value.Payload.MediaTarget!, targetLease?.RootRuntimeDigest))
        {
            await FailAsync(c, MediaRssReasons.IngestVerifyFailed, "scan receipt predates transfer", now, ct);
            return;
        }
        var matches = new List<long>();
        var actual = await (from file in _db.MediaFiles.AsNoTracking()
                            join item in _db.MediaItems.AsNoTracking() on file.ItemId equals item.Id
                            where item.LibraryId == libraryId && file.Availability == MediaAvailability.Available &&
                                file.LastVerifiedRunId == c.VerifiedRunId
                            select new { file.Id, file.Path, file.Size, file.ItemId }).ToListAsync(ct);
        var roots = await MediaActiveRootResolver.CaptureAsync(_db, ct);
        if (c.OrganizeBatchId is long batchId)
        {
            var batch = await _db.Set<MediaOrganizeBatch>().AsNoTracking().SingleOrDefaultAsync(b => b.Id == batchId, ct);
            var rows = await _db.Set<MediaOrganizeItem>().AsNoTracking().Where(i => i.BatchId == batchId).ToListAsync(ct);
            var manifest = receipt.Value.Payload.Files.ToDictionary(f => prefix + f.Relative, f => f.Size, StringComparer.Ordinal);
            if (batch?.LibraryId == libraryId && (batch.State == "completed" ||
                batch.State == "preview" && rows.Count > 0 && rows.All(r => r.State == "skipped" && r.Source == r.Target)) &&
                MediaTransferReceipt.IsVerifiedScan(scan, libraryId, batch.UpdatedAt, receipt.Value.Payload.MediaTarget!, targetLease?.RootRuntimeDigest) &&
                rows.All(r => manifest.TryGetValue(r.Source, out var size) && size == r.Size &&
                    roots.OwnsForMutation(libraryId, r.Target) &&
                    (r.State == "completed" || r.State == "skipped" && r.Source == r.Target)) &&
                rows.Select(r => r.Target).Distinct(StringComparer.OrdinalIgnoreCase).Count() == rows.Count)
            {
                var videos = rows.Where(r => r.Role == "video").ToList();
                if (videos.Count == expected.Count && expected.Keys.All(path => videos.Count(r => r.Source == path) == 1))
                    foreach (var row in videos)
                    {
                        if (_targets != null)
                        {
                            try
                            {
                                using var verifiedTarget = await _targets.CaptureAsync(libraryId, row.Target, ct);
                                if (verifiedTarget.Authorization.RootPath != receipt.Value.Payload.MediaTarget!.RootPath ||
                                    verifiedTarget.Authorization.MountIdentity != receipt.Value.Payload.MediaTarget.MountIdentity ||
                                    verifiedTarget.Authorization.RootIdentity != receipt.Value.Payload.MediaTarget.RootIdentity ||
                                    verifiedTarget.Authorization.RootVersion != receipt.Value.Payload.MediaTarget.RootVersion ||
                                    verifiedTarget.Authorization.RootConfigurationDigest != receipt.Value.Payload.MediaTarget.RootConfigurationDigest ||
                                    verifiedTarget.RootRuntimeDigest != targetLease?.RootRuntimeDigest) continue;
                            }
                            catch (OfflineMediaTargetConflictException) { continue; }
                        }
                        var found = actual.Where(f => f.Id == row.FileId && f.Path == row.Target && f.Size == row.Size).ToArray();
                        if (found.Length == 1) matches.Add(found[0].ItemId);
                    }
            }
        }
        else
        {
            foreach (var video in expected)
            {
                var found = actual.Where(f => f.Path == video.Key && f.Size == video.Value &&
                    roots.OwnsForMutation(libraryId, f.Path)).ToArray();
                if (found.Length == 1) matches.Add(found[0].ItemId);
            }
        }
        if (matches.Count == expected.Count && matches.Distinct().Count() == 1) itemId = matches[0];

        if (itemId is null)
        {
            await FailAsync(c, MediaRssReasons.IngestVerifyFailed,
                "scan completed but the ingested item could not be verified", now, ct);
            return;
        }
        try { if (targetLease != null) await targetLease.ValidateAsync(ct); }
        catch (OfflineMediaTargetConflictException)
        { await FailAsync(c, MediaRssReasons.RootConflict, "root_conflict", now, ct); return; }
        c.State = MediaRssCandidateStates.Ingested;
        c.ItemId = itemId;
        c.Reason = null;
        c.Error = null;
        c.CompletedAt = now;
        c.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);
    }

    private Task<(BackgroundTask Task, OfflineTransferPayload Payload)?> ReadReceiptAsync(MediaRssCandidate c, CancellationToken ct) =>
        MediaTransferReceipt.ReadAsync(_db, c.DownloadTaskId, c.LibraryId ?? 0, c.StageDirectory ?? "", User.SystemUserId, ct);

    private async Task<bool> OrganizeMappingMatchesAsync(MediaRssCandidate c, OrganizeBatchView batch, CancellationToken ct)
    {
        var receipt = await ReadReceiptAsync(c, ct);
        if (receipt == null || c.LibraryId is not long lib || batch.LibraryId != lib) return false;
        var prefix = c.StageDirectory!.TrimEnd('/') + "/";
        var manifest = receipt.Value.Payload.Files.ToDictionary(f => prefix + f.Relative, f => f.Size, StringComparer.Ordinal);
        var expected = manifest.Keys.Where(MediaOrganizeNaming.IsVideoFile).ToArray();
        var rows = batch.Groups.SelectMany(g => g.Items).ToList();
        var roots = await MediaActiveRootResolver.CaptureAsync(_db, ct);
        if (rows.Select(r => r.Source).Distinct(StringComparer.OrdinalIgnoreCase).Count() != rows.Count ||
            rows.Select(r => r.Target).Distinct(StringComparer.OrdinalIgnoreCase).Count() != rows.Count ||
            rows.Any(r => !manifest.TryGetValue(r.Source, out var size) || size != r.Size ||
                !roots.OwnsForMutation(lib, r.Target))) return false;
        var videos = rows.Where(r => r.Role == "video").ToList();
        if (videos.Count != expected.Length || expected.Any(path => videos.Count(r => r.Source == path) != 1)) return false;
        foreach (var row in rows)
        {
            if (_targets == null) continue;
            try
            {
                using var target = await _targets.CaptureAsync(lib, row.Target, ct);
                if (target.Authorization.MountIdentity != receipt.Value.Payload.MediaTarget!.MountIdentity ||
                    target.Authorization.RootPath != receipt.Value.Payload.MediaTarget.RootPath ||
                    target.Authorization.RootIdentity != receipt.Value.Payload.MediaTarget.RootIdentity ||
                    target.Authorization.RootVersion != receipt.Value.Payload.MediaTarget.RootVersion ||
                    target.Authorization.RootConfigurationDigest != receipt.Value.Payload.MediaTarget.RootConfigurationDigest) return false;
            }
            catch (OfflineMediaTargetConflictException) { return false; }
        }
        return true;
    }

    private async Task TriggerScanAsync(MediaRssCandidate c, long libraryId, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        if (c.ScanStartedAt == null || c.ReadyAt == null) c.ReadyAt = now;
        c.VerifiedRunId = null;
        var resp = await _scans.StartAsync(libraryId, SystemActor, ct);
        if (resp.Code == RespCodes.Ok || resp.Code == RespCodes.Conflict)
        {
            c.ScanStartedAt = now;
            c.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);
            return;
        }
        await FailAsync(c, MediaRssReasons.ScanFailed, "failed to start library scan: " + resp.Message, now, ct);
    }

    private async Task FailAsync(MediaRssCandidate c, string reason, string error, DateTimeOffset now, CancellationToken ct)
    {
        c.State = reason switch
        {
            MediaRssReasons.RootConflict => MediaRssCandidateStates.Conflict,
            MediaRssReasons.ScanFailed => MediaRssCandidateStates.ScanFailed,
            _ => MediaRssCandidateStates.Failed
        };
        c.Reason = reason;
        c.Error = Truncate(error, MaxErrorLength);
        c.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);
    }

    // ==================================================================
    // 下载提交
    // ==================================================================

    private async Task<bool> SubmitDownloadAsync(MediaRssCandidate c, MediaRssSubscription sub, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var url = (c.EnclosureUrl ?? string.Empty).Trim();
        if (!MediaRssMatcher.IsSupportedDownloadUrl(url))
        {
            c.State = MediaRssCandidateStates.Failed;
            c.Reason = MediaRssReasons.NoLink;
            c.Error = "candidate has no downloadable link";
            c.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);
            return false;
        }
        if (string.IsNullOrWhiteSpace(sub.DownloadTool) || string.IsNullOrWhiteSpace(sub.StagingDirectory))
        {
            c.State = MediaRssCandidateStates.Failed;
            c.Reason = MediaRssReasons.DownloadNotConfigured;
            c.Error = "download tool and staging directory are required";
            c.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);
            return false;
        }
        if (!OfflineDownloadCatalog.TryNormalize(sub.DownloadTool, out var tool))
        {
            c.State = MediaRssCandidateStates.Failed;
            c.Reason = MediaRssReasons.DownloadNotConfigured;
            c.Error = $"unknown download tool: {sub.DownloadTool}";
            c.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);
            return false;
        }

        var staging = NormalizeDir(sub.StagingDirectory);
        var stageDir = staging == "/" ? $"/rss-{c.Id}" : $"{staging}/rss-{c.Id}";
        using var rootLease = MediaRootOwnershipLease.TryRead(_db);
        var libraryId = sub.LibraryId ?? 0;
        // A retry may not silently change the original target or staging configuration.
        if (rootLease == null || (c.StageDirectory != null &&
                (c.StageDirectory != stageDir || c.LibraryId != sub.LibraryId)) ||
            !await MediaDownloadTargetGuard.OwnsAsync(_db, libraryId, staging, ct) ||
            !await MediaDownloadTargetGuard.OwnsAsync(_db, libraryId, stageDir, ct))
        {
            await FailAsync(c, MediaRssReasons.RootConflict, "root_conflict", now, ct);
            return false;
        }
        IOfflineMediaTargetLease? captured;
        try { captured = _targets == null ? null : await _targets.CaptureAsync(libraryId, stageDir, ct); }
        catch (OfflineMediaTargetConflictException ex)
        {
            await FailAsync(c, MediaRssReasons.RootConflict, ex.Message, now, ct);
            return false;
        }
        using var targetLease = captured;
        c.LibraryId = sub.LibraryId;
        c.DownloadTool = tool;
        c.StagingDirectory = staging;
        c.StageDirectory = stageDir;
        c.State = MediaRssCandidateStates.Submitting;
        c.Reason = null;
        c.Error = null;
        c.DownloadTaskId = null;
        c.StageSignature = null;
        c.StableChecks = 0;
        c.UpdatedAt = now;
        await _db.SaveChangesAsync(ct); // 先落提交意图

        try
        {
            await EnsureDirectoryAsync(staging, ct);
            if (targetLease != null) await targetLease.ValidateAsync(ct);
            await EnsureDirectoryAsync(stageDir, ct);
            if (targetLease != null) await targetLease.ValidateAsync(ct);
        }
        catch (OfflineMediaTargetConflictException ex)
        {
            await FailAsync(c, MediaRssReasons.RootConflict, ex.Message, now, ct);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            c.State = MediaRssCandidateStates.Failed;
            c.Reason = MediaRssReasons.StagingUnavailable;
            c.Error = Truncate("staging directory unavailable: " + ex.Message, MaxErrorLength);
            c.UpdatedAt = _time.GetUtcNow();
            await _db.SaveChangesAsync(ct);
            return false;
        }

        try
        {
            var added = await _offline.AddAsync(new OfflineDownloadReq
            {
                Urls = [url],
                Path = stageDir,
                MediaLibraryId = libraryId,
                MediaMountIdentity = targetLease?.Authorization.MountIdentity,
                MediaRootConfigurationDigest = targetLease?.Authorization.RootConfigurationDigest,
                MediaRootRuntimeDigest = targetLease?.RootRuntimeDigest,
                Tool = tool,
                DeletePolicy = OfflineDownloadService.DeleteOnUploadSucceed,
            }, SystemActor, ct);
            now = _time.GetUtcNow();
            if (added.Code == RespCodes.Ok && added.Data?.Tasks.FirstOrDefault() is { Length: > 0 } taskId)
            {
                c.DownloadTaskId = taskId;
                c.State = MediaRssCandidateStates.Downloading;
                c.Reason = null;
                c.Error = null;
                c.UpdatedAt = now;
                await _db.SaveChangesAsync(ct);
                return true;
            }
            if (added.Code == RespCodes.Ok)
            {
                // 下载器接受了请求但没返回任务 id：结果不明，保留 submitting 等待对账，禁止重复投递。
                c.State = MediaRssCandidateStates.Submitting;
                c.Reason = MediaRssReasons.SubmitUnknown;
                c.Error = "downloader did not return a task id";
                c.UpdatedAt = now;
                await _db.SaveChangesAsync(ct);
                return false;
            }
            c.State = MediaRssCandidateStates.Failed;
            c.Reason = added.Message == "root_conflict" ? MediaRssReasons.RootConflict : MediaRssReasons.SubmitFailed;
            c.Error = Truncate(added.Message, MaxErrorLength);
            c.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);
            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 异常不代表下载器没接住（可能任务已建、响应丢失）：保持 submitting，交给对账查任务中心。
            c.State = MediaRssCandidateStates.Submitting;
            c.Reason = MediaRssReasons.SubmitUnknown;
            c.Error = Truncate("submit result unknown; check the task center before retrying: " + ex.Message, MaxErrorLength);
            c.UpdatedAt = _time.GetUtcNow();
            await _db.SaveChangesAsync(ct);
            return false;
        }
    }

    private async Task EnsureDirectoryAsync(string path, CancellationToken ct)
    {
        var mk = await _fs.MkdirAsync(path, SystemActor, ct);
        if (mk.Code == RespCodes.Ok || mk.Code == RespCodes.Conflict) return;
        var listed = await _fs.ListAsync(new FsListReq { Path = path, PerPage = 1 }, SystemActor, ct);
        if (listed.Code == RespCodes.Ok) return;
        throw new InvalidOperationException(mk.Message);
    }

    private async Task<bool> TryAttachSubmittedTaskAsync(MediaRssCandidate c, CancellationToken ct)
    {
        var task = await FindSubmittedTaskAsync(c, ct);
        if (task is null) return false;
        c.DownloadTaskId = task.Id;
        c.State = MediaRssCandidateStates.Downloading;
        c.Reason = null;
        c.Error = null;
        c.UpdatedAt = _time.GetUtcNow();
        await _db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Use the exact durable task key and target grant; URL alone is ambiguous.</summary>
    private async Task<TaskInfo?> FindSubmittedTaskAsync(MediaRssCandidate c, CancellationToken ct)
    {
        if (!OfflineDownloadCatalog.TryNormalize(c.DownloadTool, out var tool)) return null;
        var type = OfflineDownloadCatalog.TypesFor(tool).Down;
        if (!string.IsNullOrWhiteSpace(c.DownloadTaskId))
            return (await _tasks.InfoAsync(type, c.DownloadTaskId, ct)).Data;
        if (string.IsNullOrWhiteSpace(c.StageDirectory) || string.IsNullOrWhiteSpace(c.EnclosureUrl)) return null;
        var key = OfflineDownloadService.DownloadKey(SystemActor.Id, tool, c.StageDirectory,
            c.EnclosureUrl, c.LibraryId ?? 0);
        var matches = await _db.BackgroundTasks.AsNoTracking().Where(t =>
            t.Type == type && t.OwnerId == SystemActor.Id && t.DedupeKey == key).Take(2).ToListAsync(ct);
        if (matches.Count != 1) return null;
        var task = matches[0];
        var payload = TaskRecoveryJson.Deserialize<OfflineDownloadPayload>(task.Payload);
        if (payload?.MediaTarget is not { } grant || grant.LibraryId != (c.LibraryId ?? 0) ||
            grant.TargetPath != c.StageDirectory || payload.DestPath != c.StageDirectory ||
            payload.Url != c.EnclosureUrl.Trim() || payload.ToolKey != tool) return null;
        return (await _tasks.InfoAsync(type, task.Id, ct)).Data;
    }

    // ==================================================================
    // 分类（只读判定）
    // ==================================================================

    private sealed class ClassificationCounts
    {
        public int Hits; public int Duplicates; public int Ingested; public int Excluded; public int Awaiting;
        public void Add(string status)
        {
            switch (status)
            {
                case "hit": Hits++; break;
                case "duplicate": Duplicates++; break;
                case "ingested": Ingested++; break;
                case "excluded": Excluded++; break;
                case "awaiting_confirmation": Awaiting++; break;
            }
        }
    }

    private static (List<RssPreviewEntry> Entries, ClassificationCounts Counts) ClassifyAll(
        RssFetchResult feed, string? include, string? exclude,
        List<RssLibraryEntry> libraryIndex, HashSet<string> existingKeys, List<MediaRssCandidate> inFlight)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var batch = new List<MediaRssCandidate>();
        var entries = new List<RssPreviewEntry>(feed.Items.Count);
        var counts = new ClassificationCounts();
        foreach (var item in feed.Items)
        {
            var (entry, candidate) = Classify(item, include, exclude, libraryIndex, existingKeys, seen, inFlight, batch);
            counts.Add(entry.Status);
            entries.Add(entry);
            if (candidate is not null && entry.Status == "hit") batch.Add(candidate);
        }
        return (entries, counts);
    }

    /// <summary>
    /// 单条分类：返回展示条目以及（命中时）用于后续在途比对的合成候选。
    /// 合成候选取 <c>DedupeKey</c> 暂存去重键（真实实体落库前也能传递）。
    /// </summary>
    private static (RssPreviewEntry Entry, MediaRssCandidate? InFlightCandidate) Classify(
        RssFeedItem item,
        string? include, string? exclude,
        List<RssLibraryEntry> libraryIndex,
        HashSet<string> existingKeys,
        HashSet<string> seen,
        List<MediaRssCandidate> inFlight,
        List<MediaRssCandidate> batchInFlight)
    {
        var title = (item.Title ?? string.Empty).Trim();
        if (title.Length == 0) title = (item.Link ?? item.EnclosureUrl ?? string.Empty).Trim();
        var entry = new RssPreviewEntry
        {
            Title = title,
            Link = item.Link,
            EnclosureUrl = item.EnclosureUrl,
            Guid = item.Guid,
            PublishedAt = item.PublishedAt,
        };

        var dedupeKey = MediaRssMatcher.ComputeDedupeKey(item.Guid, item.Link, item.EnclosureUrl);
        if (dedupeKey is null || title.Length == 0)
        {
            entry.Status = "excluded";
            entry.Reason = MediaRssReasons.MissingIdentity;
            return (entry, null);
        }
        if (!seen.Add(dedupeKey) || existingKeys.Contains(dedupeKey))
        {
            entry.Status = "duplicate";
            entry.Reason = MediaRssReasons.DuplicateEntry;
            return (entry, null);
        }

        var synthetic = new MediaRssCandidate
        {
            DedupeKey = dedupeKey,
            Title = title,
            State = MediaRssCandidateStates.Excluded,
        };

        var enclosure = (item.EnclosureUrl ?? string.Empty).Trim();
        string? download = null;
        if (MediaRssMatcher.IsSupportedDownloadUrl(enclosure)) download = enclosure;
        else if (enclosure.Length > 0)
        {
            entry.Status = "excluded";
            entry.Reason = MediaRssReasons.UnsupportedUrl;
            return (entry, synthetic);
        }
        else if (!string.IsNullOrWhiteSpace(item.Link) && MediaRssMatcher.IsSupportedDownloadUrl(item.Link))
        {
            // 无 enclosure 的磁力条目：允许直接以下载地址作为链接（仅磁力或直接的 http 下载地址）。
            download = item.Link!.Trim();
        }
        if (download is null)
        {
            entry.Status = "excluded";
            entry.Reason = MediaRssReasons.NoLink;
            return (entry, synthetic);
        }
        entry.EnclosureUrl = download;

        if (!MediaRssMatcher.PassesKeywords(title, include, exclude))
        {
            entry.Status = "excluded";
            entry.Reason = MediaRssReasons.FilteredOut;
            return (entry, synthetic);
        }

        var identity = MediaRssMatcher.Parse(title, download);
        if (identity is null)
        {
            entry.Status = "excluded";
            entry.Reason = MediaRssReasons.MissingIdentity;
            return (entry, synthetic);
        }
        entry.MediaTitle = identity.DisplayTitle;
        entry.Season = identity.Season;
        entry.Episode = identity.Episode;
        entry.Version = identity.Version;
        synthetic.TitleKey = identity.TitleKey;
        synthetic.MediaTitle = identity.DisplayTitle;
        synthetic.Season = identity.Season;
        synthetic.Episode = identity.Episode;
        synthetic.Version = identity.Version;
        synthetic.MediaKey = identity.MediaKey;

        var libraryMatch = MediaRssMatcher.MatchLibrary(libraryIndex, identity);
        if (libraryMatch.Kind == RssLibraryMatchKind.Ingested)
        {
            entry.Status = "ingested";
            entry.Reason = MediaRssReasons.LibraryDuplicate;
            entry.ItemId = libraryMatch.ItemId;
            synthetic.State = MediaRssCandidateStates.Ingested;
            synthetic.ItemId = libraryMatch.ItemId;
            return (entry, synthetic);
        }
        if (libraryMatch.Kind == RssLibraryMatchKind.Ambiguous)
        {
            entry.Status = "awaiting_confirmation";
            entry.Reason = MediaRssReasons.AmbiguousMatch;
            entry.ItemId = null;
            synthetic.State = MediaRssCandidateStates.AwaitingConfirmation;
            return (entry, synthetic);
        }

        // 跨源在途（数据库里其它订阅的在途候选）+ 本批次此前命中的候选。
        if (batchInFlight.Count > 0)
        {
            // 批次内同媒体 / 季集 / 版本：与已命中条目做同一套核对。
            var batchMatch = MediaRssMatcher.MatchInFlight(batchInFlight, identity);
            if (batchMatch.Duplicate || batchMatch.Ambiguous)
            {
                entry.Status = batchMatch.Duplicate ? "duplicate" : "awaiting_confirmation";
                entry.Reason = batchMatch.Duplicate ? MediaRssReasons.InFlightDuplicate : MediaRssReasons.AmbiguousInFlight;
                entry.CandidateId = batchMatch.CandidateId;
                synthetic.State = batchMatch.Duplicate
                    ? MediaRssCandidateStates.Duplicate
                    : MediaRssCandidateStates.AwaitingConfirmation;
                return (entry, synthetic);
            }
        }
        var inFlightMatch = MediaRssMatcher.MatchInFlight(inFlight, identity);
        if (inFlightMatch.Duplicate)
        {
            entry.Status = "duplicate";
            entry.Reason = MediaRssReasons.InFlightDuplicate;
            entry.CandidateId = inFlightMatch.CandidateId;
            synthetic.State = MediaRssCandidateStates.Duplicate;
            return (entry, synthetic);
        }
        if (inFlightMatch.Ambiguous)
        {
            entry.Status = "awaiting_confirmation";
            entry.Reason = MediaRssReasons.AmbiguousInFlight;
            entry.CandidateId = inFlightMatch.CandidateId;
            synthetic.State = MediaRssCandidateStates.AwaitingConfirmation;
            return (entry, synthetic);
        }

        entry.Status = "hit";
        synthetic.State = MediaRssCandidateStates.Pending;
        return (entry, synthetic);
    }

    // ==================================================================
    // 校验 / 视图 / 辅助
    // ==================================================================

    private sealed class ValidatedRequest
    {
        public string? Error { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public int Interval { get; set; } = 60;
        public string? IncludeKeywords { get; set; }
        public string? ExcludeKeywords { get; set; }
        public string? DownloadTool { get; set; }
        public string? StagingDirectory { get; set; }
        public string Preset { get; set; } = "movie";
        public string? Pattern { get; set; }
    }

    private async Task<ValidatedRequest> ValidateRequestAsync(
        RssSubscriptionRequest request, long? editingId, CancellationToken ct)
    {
        var result = new ValidatedRequest();
        if (!RssUrlGuard.TryValidateSyntax(request.Url, out var uri, out var urlError))
        {
            result.Error = urlError;
            return result;
        }
        var url = uri!.AbsoluteUri;
        if (url.Length > 1024)
        {
            result.Error = "feed url is too long";
            return result;
        }
        var duplicate = await _db.MediaRssSubscriptions.AsNoTracking()
            .AnyAsync(s => s.Url == url && (editingId == null || s.Id != editingId.Value), ct);
        if (duplicate)
        {
            result.Error = "feed url is already subscribed";
            return result;
        }
        result.Url = url;

        var interval = request.CheckIntervalMinutes <= 0 ? 60 : request.CheckIntervalMinutes;
        if (interval < 5 || interval > 10080)
        {
            result.Error = "check_interval_minutes must be between 5 and 10080";
            return result;
        }
        result.Interval = interval;

        var host = uri.Host;
        var name = (request.Name ?? string.Empty).Trim();
        if (name.Length == 0) name = host;
        if (name.Length > 200) name = name[..200];
        result.Name = name;

        var include = NullIfEmpty(request.IncludeKeywords);
        var exclude = NullIfEmpty(request.ExcludeKeywords);
        if (include is { Length: > 2000 } || exclude is { Length: > 2000 })
        {
            result.Error = "keywords are too long";
            return result;
        }
        result.IncludeKeywords = include;
        result.ExcludeKeywords = exclude;

        string? staging = null;
        if (!string.IsNullOrWhiteSpace(request.StagingDirectory))
        {
            if (!TryNormalizeVfsPath(request.StagingDirectory, out staging))
            {
                result.Error = "staging directory must be an absolute VFS path";
                return result;
            }
        }
        result.StagingDirectory = staging;

        string? tool = null;
        if (!string.IsNullOrWhiteSpace(request.DownloadTool))
        {
            if (!OfflineDownloadCatalog.TryNormalize(request.DownloadTool, out tool))
            {
                result.Error = $"unknown download tool: {request.DownloadTool}";
                return result;
            }
        }
        result.DownloadTool = tool;

        if (request.AutoDownload && (tool is null || staging is null))
        {
            result.Error = "auto download requires a download tool and staging directory";
            return result;
        }

        MediaLibrary? library = null;
        if (request.LibraryId is long libraryId)
        {
            library = await _db.MediaLibraries.AsNoTracking().FirstOrDefaultAsync(l => l.Id == libraryId, ct);
            if (library is null)
            {
                result.Error = "library not found";
                return result;
            }
        }

        var preset = (request.Preset ?? "movie").Trim().ToLowerInvariant();
        if (preset.Length == 0) preset = "movie";
        if (!MediaOrganizeNaming.IsKnownPreset(preset))
        {
            result.Error = "unknown preset";
            return result;
        }
        result.Preset = preset;
        string? pattern = string.IsNullOrWhiteSpace(request.Pattern) ? null : request.Pattern.Trim();
        if (pattern is not null && (!MediaOrganizeNaming.TryParse(pattern, out _, out var patternError)))
        {
            result.Error = patternError;
            return result;
        }
        result.Pattern = pattern;

        if (request.AutoOrganize)
        {
            if (library is null)
            {
                result.Error = "auto organize requires a target library";
                return result;
            }
            if (staging is null)
            {
                result.Error = "auto organize requires a staging directory";
                return result;
            }
            if (!IsUnder(staging, NormalizeDir(library.Path)))
            {
                result.Error = "staging directory must be inside the target library path";
                return result;
            }
        }
        else if (library is not null && staging is not null && !IsUnder(staging, NormalizeDir(library.Path)))
        {
            result.Error = "staging directory must be inside the target library path when library_id is set";
            return result;
        }

        if (staging != null && !await MediaDownloadTargetGuard.OwnsAsync(_db, library?.Id ?? 0, staging, ct))
        {
            result.Error = "root_conflict: staging directory crosses active media roots";
            return result;
        }
        return result;
    }

    private async Task<List<RssSubscriptionView>> ToViewsAsync(List<MediaRssSubscription> subs, CancellationToken ct)
    {
        if (subs.Count == 0) return [];
        var ids = subs.Select(s => s.Id).ToList();
        var states = await _db.MediaRssCandidates.AsNoTracking()
            .Where(c => ids.Contains(c.SubscriptionId))
            .Select(c => new { c.SubscriptionId, c.State })
            .ToListAsync(ct);
        var bySub = states.GroupBy(s => s.SubscriptionId).ToDictionary(g => g.Key, g => g.ToList());
        var libraryIds = subs.Where(s => s.LibraryId != null).Select(s => s.LibraryId!.Value).Distinct().ToList();
        var libraries = libraryIds.Count == 0
            ? new Dictionary<long, string>()
            : await _db.MediaLibraries.AsNoTracking()
                .Where(l => libraryIds.Contains(l.Id))
                .ToDictionaryAsync(l => l.Id, l => l.Name, ct);

        var views = new List<RssSubscriptionView>(subs.Count);
        foreach (var sub in subs)
        {
            var list = bySub.GetValueOrDefault(sub.Id) ?? [];
            var lastAttempt = sub.LastError is null ? sub.LastCheckedAt : sub.UpdatedAt;
            var next = lastAttempt?.AddMinutes(sub.CheckIntervalMinutes);
            views.Add(new RssSubscriptionView
            {
                Id = sub.Id,
                Name = sub.Name,
                Url = sub.Url,
                MaskedUrl = RssUrlMasker.Mask(sub.Url),
                Enabled = sub.Enabled,
                CheckIntervalMinutes = sub.CheckIntervalMinutes,
                IncludeKeywords = sub.IncludeKeywords,
                ExcludeKeywords = sub.ExcludeKeywords,
                AutoDownload = sub.AutoDownload,
                DownloadTool = sub.DownloadTool,
                StagingDirectory = sub.StagingDirectory,
                AutoOrganize = sub.AutoOrganize,
                LibraryId = sub.LibraryId,
                LibraryName = sub.LibraryId is long libId ? libraries.GetValueOrDefault(libId) : null,
                Preset = sub.Preset,
                Pattern = sub.Pattern,
                CursorKey = sub.CursorKey,
                CursorPublishedAt = sub.CursorPublishedAt,
                LastCheckedAt = sub.LastCheckedAt,
                LastError = sub.LastError,
                NextCheckAt = next,
                CreatedAt = sub.CreatedAt,
                UpdatedAt = sub.UpdatedAt,
                CandidateCount = list.Count,
                PendingCount = list.Count(c => c.State == MediaRssCandidateStates.Pending),
                IngestedCount = list.Count(c => c.State == MediaRssCandidateStates.Ingested),
                ExcludedCount = list.Count(c => c.State == MediaRssCandidateStates.Excluded),
                DuplicateCount = list.Count(c => c.State == MediaRssCandidateStates.Duplicate),
                AwaitingCount = list.Count(c => c.State == MediaRssCandidateStates.AwaitingConfirmation),
                InProgressCount = list.Count(c => MediaRssCandidateStates.InFlight.Contains(c.State)),
                FailedCount = list.Count(c => c.State == MediaRssCandidateStates.Failed),
            });
        }
        return views;
    }

    private static RssCandidateView ToCandidateView(MediaRssCandidate c) => new()
    {
        Id = c.Id,
        SubscriptionId = c.SubscriptionId,
        EntryGuid = c.EntryGuid,
        Title = c.Title,
        Link = c.Link,
        EnclosureUrl = c.EnclosureUrl,
        PublishedAt = c.PublishedAt,
        Size = c.Size,
        State = c.State,
        Reason = c.Reason,
        Error = c.Error,
        MediaTitle = c.MediaTitle,
        Season = c.Season,
        Episode = c.Episode,
        Version = c.Version,
        MediaKey = c.MediaKey,
        DownloadTool = c.DownloadTool,
        DownloadTaskId = c.DownloadTaskId,
        OrganizeBatchId = c.OrganizeBatchId,
        LibraryId = c.LibraryId,
        ItemId = c.ItemId,
        StageDirectory = c.StageDirectory,
        CompletedAt = c.CompletedAt,
        CreatedAt = c.CreatedAt,
        UpdatedAt = c.UpdatedAt,
    };

    private async Task<List<(string Relative, long Size, long Stamp)>> ListStagedFilesAsync(string dir, CancellationToken ct)
    {
        var result = new List<(string, long, long)>();
        var root = NormalizeDir(dir);
        var queue = new Queue<string>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var current = queue.Dequeue();
            var page = 1;
            while (true)
            {
                var resp = await _fs.ListAsync(new FsListReq { Path = current, PerPage = 500, Page = page }, SystemActor, ct);
                if (resp.Code != RespCodes.Ok || resp.Data is null)
                    throw new InvalidOperationException(resp.Message ?? "cannot list staging directory");
                foreach (var entry in resp.Data.Content)
                {
                    var child = current == "/" ? "/" + entry.Name : current.TrimEnd('/') + "/" + entry.Name;
                    if (entry.IsDir)
                    {
                        queue.Enqueue(child);
                        continue;
                    }
                    var relative = child.Length > root.Length ? child[(root.Length + 1)..] : entry.Name;
                    result.Add((relative, entry.Size, entry.Modified.ToUniversalTime().Ticks));
                    if (result.Count >= MaxStagedFiles) return result;
                }
                if (resp.Data.Content.Count == 0 || page * 500 >= resp.Data.Total) break;
                page++;
            }
        }
        return result;
    }

    private static string SanitizeError(Exception ex, string? url)
        => Truncate(RssUrlMasker.SanitizeMessage(ex.Message, url, 400), MaxErrorLength);

    private static string Truncate(string? value, int max)
    {
        var text = value ?? string.Empty;
        return text.Length <= max ? text : text[..max];
    }

    private static string? NullIfEmpty(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        return text.Length == 0 ? null : text;
    }

    private static string NormalizeDir(string? path)
    {
        var p = (path ?? string.Empty).Trim().Replace('\\', '/');
        if (p.Length == 0) return "/";
        if (!p.StartsWith('/')) p = "/" + p;
        if (p.Length > 1) p = p.TrimEnd('/');
        return p.Length == 0 ? "/" : p;
    }

    private static bool TryNormalizeVfsPath(string? raw, out string normalized)
    {
        normalized = string.Empty;
        var path = (raw ?? string.Empty).Trim();
        if (path.Length == 0 || path.Length > 1024) return false;
        if (!path.StartsWith('/') || path.Contains('\\') || path.Contains(':')) return false;
        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment is "." or "..") return false;
            if (segment.IndexOfAny(['*', '?', '"', '<', '>', '|']) >= 0) return false;
        }
        var p = path.Length > 1 ? path.TrimEnd('/') : path;
        if (p.Length == 0) p = "/";
        normalized = p;
        return true;
    }

    private static bool IsUnder(string path, string root)
    {
        var p = NormalizeDir(path);
        var r = NormalizeDir(root);
        if (r == "/") return true;
        return p.Equals(r, StringComparison.OrdinalIgnoreCase)
               || p.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase);
    }
}
