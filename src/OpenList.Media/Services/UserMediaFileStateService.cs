using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;

using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Services;

/// <summary>
/// 文件级观看状态：按 (用户, 文件) 一行，记录位置、片长、是否看完与首选音字幕轨。
///
/// <para>
/// 写入有两条路，口径必须一致，所以两处共用 <see cref="Fold"/>：
/// </para>
/// <list type="bullet">
/// <item>播放心跳（<see cref="WatchSessionService.ReportAsync"/>）：顺带把位置/片长/播完折进来，
/// 与条目级聚合落同一个事务 —— 不额外发请求，也不会出现「会话记了但续播点没动」。</item>
/// <item>显式写回（<see cref="UpdateAsync"/>）：手动标记已看、换轨记忆这类没有心跳的场合。</item>
/// </list>
/// <para>
/// 刻意**不改** <see cref="UserMediaState.ProgressSeconds"/>：条目级进度仍由前端显式写回，
/// 两个粒度各记各的，避免一条多集条目的「条目进度」被某一集的位置反复覆盖。
/// </para>
/// </summary>
public sealed class UserMediaFileStateService : IUserMediaFileStateService
{
    private readonly OpenListDbContext _db;
    private readonly IMediaLibraryService _libraries;
    private readonly TimeProvider _time;

    /// <summary>创建服务。</summary>
    public UserMediaFileStateService(OpenListDbContext db, IMediaLibraryService libraries, TimeProvider? time = null)
    {
        _db = db;
        _libraries = libraries;
        _time = time ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task<Resp<List<UserMediaFileState>>> ListAsync(
        long itemId, User user, CancellationToken ct = default)
    {
        var item = await _db.MediaItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null) return Resp<List<UserMediaFileState>>.Fail("item not found", RespCodes.NotFound);
        if (!_libraries.CanSeeItem(user, item))
            return Resp<List<UserMediaFileState>>.Fail("permission denied", 403);

        var states = await _db.UserMediaFileStates.AsNoTracking()
            .Where(s => s.UserId == user.Id && s.ItemId == itemId)
            .ToListAsync(ct);
        if (item.AdditionalReadOnly || ContentPersonalScope.Protected(_db,item))
        {
            if (!await _libraries.CanSeeItemAsync(user, item, ct))
                return Resp<List<UserMediaFileState>>.Fail("item not found", RespCodes.NotFound);
            var current = await _libraries.ListItemFilesAsync(itemId, user, ct);
            if (current.Code != 200 || current.Data == null)
                return Resp<List<UserMediaFileState>>.Fail("item not found", RespCodes.NotFound);
            var ids = current.Data.Select(f => f.Id).ToHashSet();
            states = states.Where(s => ids.Contains(s.FileId)).ToList();
        }
        // SQLite 不支持 DateTimeOffset 的 ORDER BY（EF Core 明确列出的限制），排序放到内存里。
        // 行数上限是「这个条目下的文件数」，与库大小无关。
        states.Sort((a, b) => (b.LastPlayedAt ?? DateTimeOffset.MinValue)
            .CompareTo(a.LastPlayedAt ?? DateTimeOffset.MinValue));
        return Resp<List<UserMediaFileState>>.Ok(states);
    }

    /// <inheritdoc />
    public async Task<Resp<UserMediaFileState>> UpdateAsync(
        long fileId, UpdateFileWatchStateReq req, User user, CancellationToken ct = default)
    {
        var file = await _db.MediaFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == fileId, ct);
        if (file is null) return Resp<UserMediaFileState>.Fail("file not found", RespCodes.NotFound);

        var item = await _db.MediaItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == file.ItemId, ct);
        if (item is null) return Resp<UserMediaFileState>.Fail("item not found", RespCodes.NotFound);
        if (item.AdditionalReadOnly || ContentPersonalScope.Protected(_db,item))
        {
            var current = await _libraries.ListItemFilesAsync(item.Id, user, ct);
            if (current.Code != 200 || current.Data?.Any(f => f.Id == fileId) != true)
                return Resp<UserMediaFileState>.Fail("file not found", RespCodes.NotFound);
        }
        else if (file.SourceRootDraftId.HasValue)
            return Resp<UserMediaFileState>.Fail("file not found", RespCodes.NotFound);
        if (!_libraries.CanSeeItem(user, item))
            return Resp<UserMediaFileState>.Fail("permission denied", 403);

        if (req.PositionSeconds is < 0)
            return Resp<UserMediaFileState>.Fail("position_seconds must be non-negative", RespCodes.BadRequest);
        if (req.DurationSeconds is < 0)
            return Resp<UserMediaFileState>.Fail("duration_seconds must be non-negative", RespCodes.BadRequest);

        var state = await _db.UserMediaFileStates
            .FirstOrDefaultAsync(s => s.UserId == user.Id && s.FileId == fileId, ct);
        if(ContentPersonalScope.Protected(_db,item)&&state!=null&&state.ItemId!=file.ItemId)
            return Resp<UserMediaFileState>.Fail("file state source changed",409);
        state ??= AddNew(_db, user.Id, file.ItemId, fileId);

        // 显式写回是「整段覆盖」语义：传了才改，没传保持原值。
        if (req.PositionSeconds is { } position) state.PositionSeconds = position;
        if (req.DurationSeconds is { } duration) state.DurationSeconds = duration;
        if (req.Watched is { } watched) state.Watched = watched;
        if (req.AudioTrack is not null) state.AudioTrack = Trim(req.AudioTrack);
        if (req.SubtitleTrack is not null) state.SubtitleTrack = Trim(req.SubtitleTrack);

        var now = _time.GetUtcNow();
        state.LastPlayedAt = now;
        state.UpdatedAt = now;

        if (item.AdditionalReadOnly && !await _libraries.CanSeeItemAsync(user, item, ct))
        {
            _db.ChangeTracker.Clear();
            return Resp<UserMediaFileState>.Fail("file not found", RespCodes.NotFound);
        }
        await _db.SaveChangesAsync(ct);
        return Resp<UserMediaFileState>.Ok(state);
    }

    /// <summary>
    /// 把一次播放的事实折进文件级状态（由观看会话在同一个事务里调用）。
    ///
    /// <para>
    /// 三条规则，改动前先想清楚：
    /// </para>
    /// <list type="number">
    /// <item>位置以最后一次上报为准（<paramref name="position"/> 已经过调用方校验）；
    /// 重看一遍会让它后退，这正是「继续观看」该有的语义。</item>
    /// <item>片长只在给了有效值（&gt;0）时覆盖：客户端换源后可能先报 0。</item>
    /// <item>已看是**只升不降**的布尔（<paramref name="watched"/> 为 null 时不改）：
    /// 播完那一发心跳之后还有几帧心跳会带着片尾位置进来，不能把刚标记的已看又抹掉。</item>
    /// </list>
    /// </summary>
    /// <param name="db">数据库上下文。</param>
    /// <param name="state">已查出的状态行（为空时新建）。</param>
    /// <param name="itemId">条目 id。</param>
    /// <param name="position">当前位置（秒）。</param>
    /// <param name="duration">片长（秒），空或 ≤0 表示沿用原值。</param>
    /// <param name="watched">是否看完；null 表示不改。</param>
    /// <param name="now">当前时间。</param>
    internal static UserMediaFileState Fold(
        OpenListDbContext db,
        UserMediaFileState? state,
        long userId,
        long itemId,
        long fileId,
        long position,
        long? duration,
        bool? watched,
        DateTimeOffset now)
    {
        state ??= AddNew(db, userId, itemId, fileId);
        state.PositionSeconds = position;
        if (duration is > 0) state.DurationSeconds = duration;
        if (watched == true) state.Watched = true;
        state.LastPlayedAt = now;
        state.UpdatedAt = now;
        return state;
    }

    private static UserMediaFileState AddNew(long userId, long itemId, long fileId)
        => new()
        {
            UserId = userId,
            ItemId = itemId,
            FileId = fileId,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

    private static UserMediaFileState AddNew(OpenListDbContext db, long userId, long itemId, long fileId)
    {
        var state = AddNew(userId, itemId, fileId);
        db.UserMediaFileStates.Add(state);
        return state;
    }

    private static string? Trim(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
