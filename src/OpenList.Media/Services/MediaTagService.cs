using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Services;

/// <summary>
/// 用户自定义标签服务实现。
/// <para>
/// 三条规则：
/// </para>
/// <list type="number">
/// <item>名称是自然键：建标签按名称幂等，合并目标也按名称解析；</item>
/// <item>计数只统计当前用户可见的条目（游客不会被私有库的条目抬高数字）；</item>
/// <item>合并先去重再迁：目标上已有的同一 (条目, 标签) 关联直接删掉，避免撞唯一索引。</item>
/// </list>
/// </summary>
public sealed class MediaTagService : IMediaTagService
{
    /// <summary>标签名长度上限。</summary>
    private const int NameMaxLength = 128;
    /// <summary>一次设置条目上允许的标签数量上限（防止误粘贴超长清单）。</summary>
    private const int MaxTagsPerItem = 50;

    private readonly OpenListDbContext _db;
    private readonly IMediaLibraryService _libraries;
    private readonly TimeProvider _time;

    /// <summary>创建标签服务实例。</summary>
    public MediaTagService(OpenListDbContext db, IMediaLibraryService libraries, TimeProvider? time = null)
    {
        _db = db;
        _libraries = libraries;
        _time = time ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task<Resp<List<MediaTagSummary>>> ListAsync(User user, CancellationToken ct = default)
    {
        var tags = await _db.MediaTags.AsNoTracking().ToListAsync(ct);
        if (tags.Count == 0) return Resp<List<MediaTagSummary>>.Ok([]);
        if(_db.FilterContentDisplay)
        {
            var visible=(await LoadContentVisibleItemsAsync(user,ct)).Select(i=>i.Id).ToArray();
            // Links themselves have no query filter. Raw links are consulted only
            // to distinguish globally empty tags from tags with hidden members.
            var grouped=await _db.MediaItemTags.AsNoTracking().Where(r=>visible.Contains(r.ItemId))
                .GroupBy(r=>r.TagId).Select(g=>new{TagId=g.Key,Count=g.Count()}).ToListAsync(ct);
            var counts=grouped.ToDictionary(g=>g.TagId,g=>g.Count);
            var linked=(await _db.MediaItemTags.AsNoTracking().Select(r=>r.TagId).Distinct().ToListAsync(ct)).ToHashSet();
            return Resp<List<MediaTagSummary>>.Ok(tags
                .Where(t=>counts.ContainsKey(t.Id)||!linked.Contains(t.Id))
                .Select(t=>ToSummary(t,counts.GetValueOrDefault(t.Id)))
                .OrderByDescending(t=>t.ItemCount).ThenBy(t=>t.Name,StringComparer.CurrentCulture).ToList());
        }

        // 可见库集合：登录用户全可见；游客排除私有库（与 MediaLibraryService.CanSeeLibrary 同口径）。
        var libs = await _db.MediaLibraries.AsNoTracking()
            .Select(l => new { l.Id, l.Private })
            .ToListAsync(ct);
        var visibleLibIds = libs
            .Where(l => user.Id != 0 || !l.Private)
            .Select(l => l.Id)
            .ToList();

        var byTag = new Dictionary<long, int>();
        if (visibleLibIds.Count > 0)
        {
            var counts = await _db.MediaItemTags.AsNoTracking()
                .Where(r => _db.MediaItems.Any(i => i.Id == r.ItemId && visibleLibIds.Contains(i.LibraryId)))
                .GroupBy(r => r.TagId)
                .Select(g => new { TagId = g.Key, Count = g.Count() })
                .ToListAsync(ct);
            byTag = counts.ToDictionary(c => c.TagId, c => c.Count);
        }

        var summaries = tags
            .Select(t => new MediaTagSummary
            {
                Id = t.Id,
                Name = t.Name,
                ItemCount = byTag.GetValueOrDefault(t.Id),
                CreatedAt = t.CreatedAt,
            })
            // 常用的排前面；同数量按名称，保证每次刷新顺序稳定。
            .OrderByDescending(t => t.ItemCount)
            .ThenBy(t => t.Name, StringComparer.CurrentCulture)
            .ToList();
        return Resp<List<MediaTagSummary>>.Ok(summaries);
    }

    /// <inheritdoc />
    public async Task<Resp<MediaTagSummary>> CreateAsync(string name, User user, CancellationToken ct = default)
    {
        var normalized = NormalizeName(name, out var error);
        if (normalized is null) return Resp<MediaTagSummary>.Fail(error!, RespCodes.BadRequest);

        var existing = await _db.MediaTags.FirstOrDefaultAsync(t => t.Name == normalized, ct);
        if (existing is not null)
            return Resp<MediaTagSummary>.Ok(ToSummary(existing, await CountVisibleAsync(existing.Id, user, ct)));

        var now = _time.GetUtcNow();
        var tag = new MediaTag { Name = normalized, CreatedAt = now, UpdatedAt = now };
        _db.MediaTags.Add(tag);
        await _db.SaveChangesAsync(ct);
        return Resp<MediaTagSummary>.Ok(ToSummary(tag, 0));
    }

    /// <inheritdoc />
    public async Task<Resp> DeleteAsync(long id, User user, CancellationToken ct = default)
    {
        var tag = await _db.MediaTags.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (tag is null) return Resp.Fail("tag not found", RespCodes.NotFound);

        var links = await _db.MediaItemTags.Where(r => r.TagId == id).ToListAsync(ct);
        _db.MediaItemTags.RemoveRange(links);
        _db.MediaTags.Remove(tag);
        await _db.SaveChangesAsync(ct);
        return Resp.Ok();
    }

    /// <inheritdoc />
    public async Task<Resp<List<MediaTag>>> ListItemTagsAsync(long itemId, User user, CancellationToken ct = default)
    {
        var item = await _db.MediaItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null) return Resp<List<MediaTag>>.Fail("item not found", RespCodes.NotFound);
        if (!await _libraries.CanSeeItemAsync(user, item, ct))
            return Resp<List<MediaTag>>.Fail("item not found", RespCodes.NotFound);

        var tags = await _db.MediaItemTags.AsNoTracking()
            .Where(r => r.ItemId == itemId)
            .Join(_db.MediaTags.AsNoTracking(), r => r.TagId, t => t.Id, (_, t) => t)
            .OrderBy(t => t.Name)
            .ToListAsync(ct);
        return Resp<List<MediaTag>>.Ok(tags);
    }

    /// <inheritdoc />
    public async Task<Resp<List<MediaTag>>> SetItemTagsAsync(
        long itemId, IReadOnlyList<string> tags, User user, CancellationToken ct = default)
    {
        var item = await _db.MediaItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null) return Resp<List<MediaTag>>.Fail("item not found", RespCodes.NotFound);
        if (!await _libraries.CanSeeItemAsync(user, item, ct))
            return Resp<List<MediaTag>>.Fail("item not found", RespCodes.NotFound);

        // 名称归一 + 忽略大小写去重（保留首次出现的拼写）。
        var wanted = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in tags)
        {
            var name = NormalizeName(raw, out var error);
            if (name is null) return Resp<List<MediaTag>>.Fail(error!, RespCodes.BadRequest);
            if (seen.Add(name)) wanted.Add(name);
        }
        if (wanted.Count > MaxTagsPerItem)
            return Resp<List<MediaTag>>.Fail($"at most {MaxTagsPerItem} tags per item", RespCodes.BadRequest);

        // 标签总量很小，全量加载后按「忽略大小写」匹配：避免 "Sci-Fi" / "sci-fi" 被建成两条。
        var all = await _db.MediaTags.ToListAsync(ct);
        var byName = new Dictionary<string, MediaTag>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in all) byName[tag.Name] = tag;

        var now = _time.GetUtcNow();
        foreach (var name in wanted.Where(n => !byName.ContainsKey(n)))
        {
            var created = new MediaTag { Name = name, CreatedAt = now, UpdatedAt = now };
            _db.MediaTags.Add(created);
            byName[name] = created;
        }
        // 新建的标签要先落库拿到 id，关联表才能引用。
        await _db.SaveChangesAsync(ct);

        // 目标集合必须只取「这次要挂的名字」：byName 里还有全库其它标签，
        // 直接用 Values 会把条目挂满整张标签表（同步差集也会因此永不清除）。
        var targetIds = wanted.Select(name => byName[name].Id).ToHashSet();
        var current = await _db.MediaItemTags.Where(r => r.ItemId == itemId).ToListAsync(ct);
        var currentIds = current.Select(r => r.TagId).ToHashSet();

        if (!currentIds.SetEquals(targetIds))
            _db.Add(new MediaMaintenanceEvidence { ItemId = itemId, Kind = MediaRetentionReasons.ManualTags });
        _db.MediaItemTags.RemoveRange(current.Where(r => !targetIds.Contains(r.TagId)));
        foreach (var tagId in targetIds.Where(id => !currentIds.Contains(id)))
            _db.MediaItemTags.Add(new MediaItemTag { ItemId = itemId, TagId = tagId });
        await _db.SaveChangesAsync(ct);

        return await ListItemTagsAsync(itemId, user, ct);
    }

    /// <inheritdoc />
    public async Task<Resp<MediaTagSummary>> MergeAsync(MergeMediaTagsReq req, User user, CancellationToken ct = default)
    {
        var sourceIds = (req.SourceIds ?? []).Distinct().ToList();
        if (sourceIds.Count == 0)
            return Resp<MediaTagSummary>.Fail("source_ids is required", RespCodes.BadRequest);

        var sources = await _db.MediaTags.Where(t => sourceIds.Contains(t.Id)).ToListAsync(ct);
        if (sources.Count != sourceIds.Count)
            return Resp<MediaTagSummary>.Fail("tag not found", RespCodes.NotFound);

        // 解析目标：已有 id > 按名称查找 / 新建。
        MediaTag target;
        if (req.TargetId is > 0)
        {
            var found = await _db.MediaTags.FirstOrDefaultAsync(t => t.Id == req.TargetId.Value, ct);
            if (found is null) return Resp<MediaTagSummary>.Fail("target tag not found", RespCodes.NotFound);
            target = found;
        }
        else
        {
            var name = NormalizeName(req.Name, out var error);
            if (name is null) return Resp<MediaTagSummary>.Fail(error!, RespCodes.BadRequest);
            var found = await _db.MediaTags.FirstOrDefaultAsync(t => t.Name == name, ct);
            if (found is null)
            {
                var now = _time.GetUtcNow();
                found = new MediaTag { Name = name, CreatedAt = now, UpdatedAt = now };
                _db.MediaTags.Add(found);
                await _db.SaveChangesAsync(ct);
            }
            target = found;
        }

        var mergeFrom = sources.Where(t => t.Id != target.Id).ToList();
        if (mergeFrom.Count == 0)
            return Resp<MediaTagSummary>.Ok(ToSummary(target, await CountVisibleAsync(target.Id, user, ct)));

        var fromIds = mergeFrom.Select(t => t.Id).ToList();
        var allLinks = await _db.MediaItemTags
            .Where(r => fromIds.Contains(r.TagId) || r.TagId == target.Id)
            .ToListAsync(ct);

        // 目标上已挂的条目：来源里重复的关联直接删，避免撞 UNIQUE(ItemId, TagId)。
        var targetItemIds = allLinks.Where(r => r.TagId == target.Id).Select(r => r.ItemId).ToHashSet();
        var moved = 0;
        foreach (var link in allLinks.Where(r => fromIds.Contains(r.TagId)))
        {
            if (targetItemIds.Contains(link.ItemId))
            {
                _db.MediaItemTags.Remove(link);
            }
            else
            {
                link.TagId = target.Id;
                targetItemIds.Add(link.ItemId);
                moved++;
            }
        }

        _db.MediaTags.RemoveRange(mergeFrom);
        target.UpdatedAt = _time.GetUtcNow();
        await _db.SaveChangesAsync(ct);

        return Resp<MediaTagSummary>.Ok(ToSummary(target, await CountVisibleAsync(target.Id, user, ct)));
    }

    /// <inheritdoc />
    public async Task<Resp<PageResp<MediaItem>>> ListItemsAsync(
        long tagId, int page, int perPage, User user, CancellationToken ct = default)
    {
        var exists = await _db.MediaTags.AsNoTracking().AnyAsync(t => t.Id == tagId, ct);
        if (!exists) return Resp<PageResp<MediaItem>>.Fail("tag not found", RespCodes.NotFound);

        var itemIds = await _db.MediaItemTags.AsNoTracking()
            .Where(r => r.TagId == tagId)
            .Select(r => r.ItemId)
            .ToListAsync(ct);
        if (itemIds.Count == 0)
            return Resp<PageResp<MediaItem>>.Ok(new PageResp<MediaItem> { Content = [], Total = 0 });

        if(_db.FilterContentDisplay)
        {
            var ids=itemIds.ToHashSet();
            var visible=(await LoadContentVisibleItemsAsync(user,ct)).Where(i=>ids.Contains(i.Id))
                .OrderByDescending(i=>i.CreatedAt).ThenByDescending(i=>i.Id).ToList();
            if(visible.Count==0)return Resp<PageResp<MediaItem>>.Fail("tag not found",RespCodes.NotFound);
            var take=Math.Clamp(perPage,1,200);
            return Resp<PageResp<MediaItem>>.Ok(new PageResp<MediaItem>{
                Content=visible.Skip((Math.Max(page,1)-1)*take).Take(take).ToList(),Total=visible.Count});
        }

        var libs = await _db.MediaLibraries.AsNoTracking()
            .Select(l => new { l.Id, l.Private })
            .ToListAsync(ct);
        var visibleLibIds = libs
            .Where(l => user.Id != 0 || !l.Private)
            .Select(l => l.Id)
            .ToList();

        var items = await _db.MediaItems.AsNoTracking()
            .Where(i => itemIds.Contains(i.Id) && visibleLibIds.Contains(i.LibraryId))
            .ToListAsync(ct);

        // SQLite 不支持在 SQL 层对 DateTimeOffset 排序，入库时间倒序放到内存里做。
        var ordered = items
            .OrderByDescending(i => i.CreatedAt)
            .ThenByDescending(i => i.Id)
            .ToList();

        var size = Math.Clamp(perPage, 1, 200);
        var current = Math.Max(1, page);
        var slice = ordered.Skip((current - 1) * size).Take(size).ToList();
        return Resp<PageResp<MediaItem>>.Ok(new PageResp<MediaItem> { Content = slice, Total = ordered.Count });
    }

    /// <summary>统计某标签下当前用户可见的条目数。</summary>
    private async Task<int> CountVisibleAsync(long tagId, User user, CancellationToken ct)
    {
        var libs = await _db.MediaLibraries.AsNoTracking()
            .Select(l => new { l.Id, l.Private })
            .ToListAsync(ct);
        var visibleLibIds = libs
            .Where(l => user.Id != 0 || !l.Private)
            .Select(l => l.Id)
            .ToList();
        if (visibleLibIds.Count == 0) return 0;
        return await _db.MediaItemTags.AsNoTracking()
            .Where(r => r.TagId == tagId
                && _db.MediaItems.Any(i => i.Id == r.ItemId && visibleLibIds.Contains(i.LibraryId)))
            .CountAsync(ct);
    }

    private async Task<List<MediaItem>> LoadContentVisibleItemsAsync(User user,CancellationToken ct)
    {
        var libraries=(await _libraries.ListAsync(user,ct)).Data?.Select(l=>l.Id).ToHashSet()??[];
        var rows=await _db.MediaItems.AsNoTracking().ToListAsync(ct);
        var visible=rows.Where(i=>libraries.Contains(i.LibraryId)&&_libraries.CanSeeItem(user,i)).ToList();
        foreach(var item in visible)MediaLibraryService.MaskUnauditedArt(_db,item);
        return visible;
    }

    private static MediaTagSummary ToSummary(MediaTag tag, int count) => new()
    {
        Id = tag.Id,
        Name = tag.Name,
        ItemCount = count,
        CreatedAt = tag.CreatedAt,
    };

    /// <summary>名称归一：去首尾空白并按上限校验；失败时 <paramref name="error"/> 给出原因。</summary>
    private static string? NormalizeName(string? raw, out string? error)
    {
        error = null;
        var name = (raw ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            error = "tag name is required";
            return null;
        }
        if (name.Length > NameMaxLength)
        {
            error = $"tag name must be at most {NameMaxLength} characters";
            return null;
        }
        return name;
    }
}
