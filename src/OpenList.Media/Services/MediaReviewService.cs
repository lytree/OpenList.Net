using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Services;

/// <summary>
/// 元数据人工复核实现：低置信度条目查询 + 手工修正。
/// <para>
/// 只看 <see cref="MediaItemStatus.Matched"/> 且已有置信度的行 —— 从未刮削过的
/// Pending / 完全没匹配上的 Unmatched 不是「复核」的对象（前者等批量刮削，后者逐条重试）。
/// </para>
/// </summary>
public sealed class MediaReviewService : IMediaReviewService
{
    private readonly OpenListDbContext _db;
    private readonly IMediaLibraryService _libraries;
    private readonly TimeProvider _time;

    /// <summary>创建复核服务实例。</summary>
    public MediaReviewService(OpenListDbContext db, IMediaLibraryService libraries, TimeProvider? time = null)
    {
        _db = db;
        _libraries = libraries;
        _time = time ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task<Resp<PageResp<MediaItem>>> ListAsync(
        double threshold, int page, int perPage, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<PageResp<MediaItem>>.Fail("permission denied", 403);

        var thresholdValue = Math.Clamp(threshold, 0, 1);
        var libraries = await _db.MediaLibraries.AsNoTracking().ToListAsync(ct);
        var visibleLibIds = libraries
            .Where(l => _libraries.CanSeeLibrary(user, l))
            .Select(l => l.Id)
            .ToHashSet();

        // 复核对象有两类：
        // ① 待确认候选（单源社区结果，未落库、不受阈值限制，始终列出）；
        // ② 已匹配但置信度低于阈值的条目。
        var items = await _db.MediaItems.AsNoTracking()
            .Where(i => (i.Status == MediaItemStatus.Matched
                         && i.MatchConfidence != null
                         && i.MatchConfidence < thresholdValue)
                        || i.Status == MediaItemStatus.Candidate)
            .ToListAsync(ct);

        var ordered = items
            .Where(i => visibleLibIds.Contains(i.LibraryId))
            .Where(i => _libraries.CanSeeItem(user, i))
            .OrderBy(i => i.MatchConfidence)
            .ThenBy(i => i.Title, StringComparer.CurrentCulture)
            .ToList();

        var size = Math.Clamp(perPage, 1, 200);
        var current = Math.Max(1, page);
        return Resp<PageResp<MediaItem>>.Ok(new PageResp<MediaItem>
        {
            Content = ordered.Skip((current - 1) * size).Take(size).ToList(),
            Total = ordered.Count,
        });
    }

    /// <inheritdoc />
    public async Task<Resp<MediaItem>> CorrectAsync(
        long itemId, MediaCorrectReq req, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<MediaItem>.Fail("permission denied", 403);

        var item = await _db.MediaItems.FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null) return Resp<MediaItem>.Fail("item not found", RespCodes.NotFound);
        if (!await _libraries.CanSeeItemAsync(user, item, ct))
            return Resp<MediaItem>.Fail("item not found", RespCodes.NotFound);

        var owners = new Dictionary<string, string>(
            MediaFieldOwners.Parse(item.FieldOwnersJson), StringComparer.Ordinal);
        void MarkManual(string field) => owners[field] = MediaFieldOwners.Manual;

        if (req.Title is not null)
        {
            var title = req.Title.Trim();
            if (title.Length == 0)
                return Resp<MediaItem>.Fail("title cannot be empty", RespCodes.BadRequest);
            item.Title = title;
            MarkManual("title");
        }
        if (req.Year is not null)
        {
            if (req.Year is < 1800 or > 2200)
                return Resp<MediaItem>.Fail("year is out of range", RespCodes.BadRequest);
            item.Year = req.Year;
            MarkManual("year");
        }
        if (req.Rating is not null)
        {
            if (req.Rating is < 0 or > 10)
                return Resp<MediaItem>.Fail("rating must be between 0 and 10", RespCodes.BadRequest);
            item.Rating = req.Rating;
            MarkManual("rating");
        }
        if (req.Overview is not null)
        {
            item.Overview = req.Overview.Trim();
            MarkManual("overview");
        }

        item.FieldOwnersJson = MediaFieldOwners.Serialize(owners);
        item.Provenance = MediaProvenance.Manual;
        _db.Add(new MediaMaintenanceEvidence { ItemId = item.Id, Kind = "manual_review" });
        if (req.Overview is not null && item.Overview?.Length == 0)
            _db.Add(new MediaMaintenanceEvidence { ItemId = item.Id, Kind = "manual_clear", FieldKey = "overview" });
        item.MatchConfidence = 1;
        item.Status = MediaItemStatus.Matched;
        item.UpdatedAt = _time.GetUtcNow();
        await _db.SaveChangesAsync(ct);
        return Resp<MediaItem>.Ok(item);
    }

    /// <inheritdoc />
    public async Task<Resp<MediaItem>> RejectCandidateAsync(
        long itemId, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<MediaItem>.Fail("permission denied", 403);

        var item = await _db.MediaItems.FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null) return Resp<MediaItem>.Fail("item not found", RespCodes.NotFound);
        if (!await _libraries.CanSeeItemAsync(user, item, ct))
            return Resp<MediaItem>.Fail("item not found", RespCodes.NotFound);
        if (string.IsNullOrWhiteSpace(item.CandidateJson) && item.Status != MediaItemStatus.Candidate)
            return Resp<MediaItem>.Fail("no candidate to reject", RespCodes.BadRequest);

        item.CandidateJson = null;
        item.Status = MediaItemStatus.Unmatched;
        item.MatchConfidence = null;
        item.ScrapeIssue = "candidate_rejected";
        item.Provenance = MediaProvenance.Manual;
        item.UpdatedAt = _time.GetUtcNow();
        _db.Add(new MediaMaintenanceEvidence { ItemId = item.Id, Kind = "candidate_rejected" });
        await _db.SaveChangesAsync(ct);
        return Resp<MediaItem>.Ok(item);
    }
}
