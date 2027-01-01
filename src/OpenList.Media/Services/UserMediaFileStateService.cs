using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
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
    private readonly IOperationMaintenanceGate? _maintenance;

    /// <summary>创建服务。</summary>
    public UserMediaFileStateService(OpenListDbContext db, IMediaLibraryService libraries, TimeProvider? time = null,IOperationMaintenanceGate? maintenance=null)
    {
        _db = db;
        _libraries = libraries;
        _time = time ?? TimeProvider.System;
        _maintenance=maintenance;
    }

    /// <inheritdoc />
    public async Task<Resp<List<UserMediaFileState>>> ListAsync(
        long itemId, User user, CancellationToken ct = default)
    {
        using var lease=MediaRootOwnershipLease.TryRead(_db);
        if(lease==null)return Resp<List<UserMediaFileState>>.Fail("item not found",404);
        var item = await _db.MediaItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null) return Resp<List<UserMediaFileState>>.Fail("item not found", RespCodes.NotFound);
        var graph = _libraries is MediaLibraryService real ? await real.GraphBindingsAsync(user,item.Id,ct) : null;
        if(graph!=null)
        {
            if(user.Id<=0||!await _libraries.CanSeeItemAsync(user,item,ct))
                return Resp<List<UserMediaFileState>>.Fail("item not found",404);
            var approved=await ((MediaLibraryService)_libraries).PersonalFileIdsAsync(user,item.Id,graph.Keys,ct);
            graph=graph.Where(x=>approved.Contains(x.Key)).ToDictionary(x=>x.Key,x=>x.Value);
            return Resp<List<UserMediaFileState>>.Ok(await GraphStatesAsync(item.Id,user.Id,graph,ct));
        }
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
        if(_libraries is MediaLibraryService currentLibrary)
        {
            var ids=await currentLibrary.PersonalFileIdsAsync(user,itemId,states.Select(s=>s.FileId),ct);
            states=states.Where(s=>ids.Contains(s.FileId)).ToList();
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
        using var permit=_maintenance?.TryEnterBackgroundOperation();
        using var lease=_maintenance!=null&&permit==null?null:MediaRootOwnershipLease.TryRead(_db);
        if(lease==null)return Resp<UserMediaFileState>.Fail("file not found",404);
        var file = await _db.MediaFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == fileId, ct);
        if (file is null) return Resp<UserMediaFileState>.Fail("file not found", RespCodes.NotFound);

        var item = await _db.MediaItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == file.ItemId, ct);
        if (item is null) return Resp<UserMediaFileState>.Fail("item not found", RespCodes.NotFound);
        var graph = _libraries is MediaLibraryService real ? await real.GraphBindingsAsync(user,item.Id,ct) : null;
        if(graph!=null)
        {
            if(user.Id<=0||!graph.TryGetValue(fileId,out var unitId)||
                !(await ((MediaLibraryService)_libraries).PersonalFileIdsAsync(user,item.Id,[fileId],ct)).Contains(fileId))
                return Resp<UserMediaFileState>.Fail("file not found",404);
            return await UpdateGraphAsync(item.Id,fileId,unitId,req,user,ct);
        }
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

        try
        {
        await using var tx=_libraries is MediaLibraryService&&_db.Database.CurrentTransaction==null?await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable,ct):null;
        if(_libraries is MediaLibraryService currentLibrary&&
            !(await currentLibrary.PersonalFileIdsAsync(user,item.Id,[fileId],ct)).Contains(fileId))
            return Resp<UserMediaFileState>.Fail("file not found",404);
        var state = await _db.UserMediaFileStates
            .FirstOrDefaultAsync(s => s.UserId == user.Id && s.FileId == fileId, ct);
        if(state!=null&&state.ItemId!=file.ItemId)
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
        if(_libraries is MediaLibraryService freshLibrary&&
            !(await freshLibrary.PersonalFileIdsAsync(user,item.Id,[fileId],ct)).Contains(fileId))
        {_db.ChangeTracker.Clear();return Resp<UserMediaFileState>.Fail("file not found",404);}
        await _db.SaveChangesAsync(ct);
        if(tx!=null)await tx.CommitAsync(ct);
        return Resp<UserMediaFileState>.Ok(state);
        }
        catch(Exception e)when(e is DbUpdateException or System.Data.Common.DbException or InvalidOperationException)
        {_db.ChangeTracker.Clear();return Resp<UserMediaFileState>.Fail("file state conflict",409);}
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

    private async Task<List<UserMediaFileState>> GraphStatesAsync(long itemId,long uid,IReadOnlyDictionary<long,Guid> bindings,CancellationToken ct)
    {
        var files=bindings.Keys.ToArray();
        var units=bindings.Values.Distinct().ToArray();
        var old=await _db.UserMediaFileStates.AsNoTracking().Where(s=>s.UserId==uid&&s.ItemId==itemId&&files.Contains(s.FileId)).ToDictionaryAsync(s=>s.FileId,ct);
        var progress=await _db.Set<MediaUnitProgress>().AsNoTracking().Where(s=>s.UserId==uid&&units.Contains(s.UnitId)).ToDictionaryAsync(s=>s.UnitId,ct);
        return bindings.Select(binding=>
        {
            var state=old.GetValueOrDefault(binding.Key)??new UserMediaFileState{UserId=uid,ItemId=itemId,FileId=binding.Key};
            state.UnitId=binding.Value;state.UnitRevision=0;
            if(progress.TryGetValue(binding.Value,out var current))
            {
                state.PositionSeconds=current.PositionSeconds;state.DurationSeconds=current.DurationSeconds;
                state.Watched=current.Watched;state.LastPlayedAt=current.LastPlayedAt;state.UpdatedAt=current.UpdatedAt;
                state.UnitRevision=current.Revision;
            }
            return state;
        }).OrderByDescending(s=>s.LastPlayedAt).ToList();
    }

    private async Task<Resp<UserMediaFileState>> UpdateGraphAsync(long itemId,long fileId,Guid unitId,UpdateFileWatchStateReq req,User user,CancellationToken ct)
    {
        if(req.PositionSeconds is <0||req.DurationSeconds is <0||req.ExpectedUnitRevision is <0)
            return Resp<UserMediaFileState>.Fail("invalid progress",400);
        var changes=req.PositionSeconds.HasValue||req.DurationSeconds.HasValue||req.Watched.HasValue;
        try
        {
            await using var tx=await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable,ct);
            var current=await _db.Set<MediaUnitProgress>().SingleOrDefaultAsync(s=>s.UserId==user.Id&&s.UnitId==unitId,ct);
            if(changes&&req.ExpectedUnitRevision!=(current?.Revision??0))return Resp<UserMediaFileState>.Fail("unit progress changed; refresh",409);
            if(changes)
            {
                if(current==null){current=new(){UserId=user.Id,UnitId=unitId};_db.Add(current);}
                else current.Revision++;
                if(req.PositionSeconds.HasValue)current.PositionSeconds=req.PositionSeconds.Value;
                if(req.DurationSeconds.HasValue)current.DurationSeconds=req.DurationSeconds.Value;
                if(req.Watched.HasValue)current.Watched=req.Watched.Value;
                current.LastPlayedAt=current.UpdatedAt=_time.GetUtcNow();
            }
            if(req.AudioTrack!=null||req.SubtitleTrack!=null)
            {
                // Only source preference changes touch the legacy row; never rewrite historical progress.
                var state=await _db.UserMediaFileStates.SingleOrDefaultAsync(s=>s.UserId==user.Id&&s.ItemId==itemId&&s.FileId==fileId,ct);
                if(state==null)state=AddNew(_db,user.Id,itemId,fileId);
                if(req.AudioTrack!=null)state.AudioTrack=Trim(req.AudioTrack);
                if(req.SubtitleTrack!=null)state.SubtitleTrack=Trim(req.SubtitleTrack);
            }
            var fresh=await ((MediaLibraryService)_libraries).GraphBindingsAsync(user,itemId,ct);
            if(fresh==null||!fresh.TryGetValue(fileId,out var freshUnit)||freshUnit!=unitId||
                !(await ((MediaLibraryService)_libraries).PersonalFileIdsAsync(user,itemId,[fileId],ct)).Contains(fileId))
            {_db.ChangeTracker.Clear();return Resp<UserMediaFileState>.Fail("source changed",409);}
            await _db.SaveChangesAsync(ct);
            var projected=await GraphStatesAsync(itemId,user.Id,fresh,ct);
            await tx.CommitAsync(ct);
            return Resp<UserMediaFileState>.Ok(projected.Single(x=>x.FileId==fileId));
        }
        catch(Exception e) when(e is DbUpdateException or System.Data.Common.DbException or InvalidOperationException)
        {_db.ChangeTracker.Clear();return Resp<UserMediaFileState>.Fail("unit progress conflict",409);}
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
