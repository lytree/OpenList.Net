using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;

using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Services;

/// <summary>
/// 用户媒体状态服务：收藏/看过/评分/播放进度的读写，以及口味画像统计。
/// 状态按 (UserId, ItemId) 隔离，多用户互不影响；条目与元数据全局共享。
/// </summary>
public sealed class UserMediaStateService : IUserMediaStateService
{
    private readonly OpenListDbContext _db;
    private readonly IMediaLibraryService _libraries;
    private readonly TimeProvider _time;
    private readonly IOperationMaintenanceGate? _maintenance;

    /// <summary>创建用户媒体状态服务实例。</summary>
    public UserMediaStateService(OpenListDbContext db, IMediaLibraryService libraries, TimeProvider? time = null,IOperationMaintenanceGate? maintenance=null)
    {
        _db = db;
        _libraries = libraries;
        _time = time ?? TimeProvider.System;
        _maintenance=maintenance;
    }

    private async Task<Dictionary<long,MediaLibraryService.PersonalClaimScope>> ClaimScopesAsync(User user,IEnumerable<long> ids,CancellationToken ct)
        =>_libraries is MediaLibraryService real?await real.PersonalClaimScopesAsync(user,ids,ct):new();

    // Mixed historical work: item-level choices survive; playback values without an exact
    // currently readable FileId cannot be reused. Never persist this projection.
    private Task ProjectClaimProgressAsync(UserMediaState state,MediaLibraryService.PersonalClaimScope scope,CancellationToken ct)
        =>ProjectClaimProgressAsync(_db,state,scope,ct);
    internal static async Task ProjectClaimProgressAsync(OpenListDbContext db,UserMediaState state,MediaLibraryService.PersonalClaimScope scope,CancellationToken ct)
    {
        var files=await db.UserMediaFileStates.AsNoTracking().Where(f=>f.UserId==state.UserId&&f.ItemId==state.ItemId&&scope.Allowed.Contains(f.FileId)).ToListAsync(ct);
        var last=files.Where(f=>f.LastPlayedAt.HasValue).OrderByDescending(f=>f.LastPlayedAt).ThenBy(f=>f.FileId).FirstOrDefault();
        var sessions=await db.MediaWatchSessions.AsNoTracking().Where(s=>s.UserId==state.UserId&&s.ItemId==state.ItemId&&s.FileId.HasValue&&scope.Allowed.Contains(s.FileId.Value)).ToListAsync(ct);
        state.ProgressSeconds=last?.PositionSeconds??0;
        state.LastPlayedAt=last?.LastPlayedAt;
        state.Watched=scope.Allowed.Count>0&&files.Count==scope.Allowed.Count&&files.All(f=>f.Watched);
        state.DurationSeconds=last?.DurationSeconds;
        state.PlayCount=sessions.Count;
        state.PlaySeconds=sessions.Sum(s=>s.WatchedSeconds);
        state.MaxReached=sessions.Count==0?0:sessions.Max(s=>s.MaxReached);
        state.LeaveRatio=sessions.Where(s=>s.LeaveRatio.HasValue).OrderByDescending(s=>s.LastAt).FirstOrDefault()?.LeaveRatio;
        state.SeekCount=sessions.Sum(s=>s.SeekCount);
        // The original item update timestamp can have originated from an isolated playback.
        state.UpdatedAt=files.Count==0?DateTimeOffset.UnixEpoch:files.Max(f=>f.UpdatedAt);
    }
    private async Task ProjectGraphProgressAsync(UserMediaState state,User user,CancellationToken ct)
    {
        var bindings=await ((MediaLibraryService)_libraries).GraphBindingsAsync(user,state.ItemId,ct);
        var units=bindings?.Values.Distinct().ToArray()??[];
        var progress=await _db.Set<MediaUnitProgress>().AsNoTracking().Where(p=>p.UserId==user.Id&&units.Contains(p.UnitId)).ToListAsync(ct);
        state.ProgressSeconds=progress.OrderByDescending(x=>x.LastPlayedAt).FirstOrDefault()?.PositionSeconds??0;
        state.Watched=units.Length>0&&progress.Count==units.Length&&progress.All(x=>x.Watched);
        state.LastPlayedAt=progress.OrderByDescending(x=>x.LastPlayedAt).FirstOrDefault()?.LastPlayedAt;
    }
    /// <inheritdoc />
    public async Task<Resp<UserMediaState>> GetAsync(long itemId, User user, CancellationToken ct = default)
    {
        var item = await _db.MediaItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null) return Resp<UserMediaState>.Fail("item not found", RespCodes.NotFound);
        if (item.AdditionalReadOnly && !await _libraries.CanSeeItemAsync(user, item, ct))
            return Resp<UserMediaState>.Fail("item not found", RespCodes.NotFound);
        var graphManaged=_libraries is MediaLibraryService graph&&await graph.GraphManagedAsync(item.Id,ct);
        if(graphManaged ? !await _libraries.CanSeeItemAsync(user,item,ct) : !_libraries.CanSeeItem(user,item))
            return Resp<UserMediaState>.Fail("permission denied",403);

        using var lease=MediaRootOwnershipLease.TryRead(_db);
        if(lease==null)return Resp<UserMediaState>.Fail("state unavailable",404);
        var scope=(await ClaimScopesAsync(user,[itemId],ct)).GetValueOrDefault(itemId);
        if(scope?.Allowed.Count==0)return Resp<UserMediaState>.Fail("item not found",404);
        var state = await _db.UserMediaStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.UserId == user.Id && s.ItemId == itemId, ct);
        var result=state??new UserMediaState{UserId=user.Id,ItemId=itemId};
        if(scope!=null)await ProjectClaimProgressAsync(result,scope,ct);
        if(graphManaged) await ProjectGraphProgressAsync(result,user,ct);
        return Resp<UserMediaState>.Ok(result);
    }

    /// <inheritdoc />
    public async Task<Resp<List<UserMediaState>>> GetStatesAsync(
        IReadOnlyList<long> itemIds, User user, CancellationToken ct = default)
    {
        if (itemIds.Count > BatchStatesReq.MaxItems)
            return Resp<List<UserMediaState>>.Fail(
                $"at most {BatchStatesReq.MaxItems} item_ids per request", RespCodes.BadRequest);

        // 去重但保留请求顺序：调用方通常按自己的列表顺序渲染，乱序返回等于让前端再排一次。
        var ids = itemIds.Distinct().ToList();
        if (ids.Count == 0) return Resp<List<UserMediaState>>.Ok([]);

        var items = await _db.MediaItems.AsNoTracking()
            .Where(i => ids.Contains(i.Id))
            .ToListAsync(ct);
        using var lease=MediaRootOwnershipLease.TryRead(_db);
        if(lease==null)return Resp<List<UserMediaState>>.Ok([]);
        var scopes=await ClaimScopesAsync(user,items.Select(i=>i.Id),ct);
        var visible=new HashSet<long>();
        foreach(var item in items)
        {
            var graphManaged=_libraries is MediaLibraryService graph&&await graph.GraphManagedAsync(item.Id,ct);
            if(scopes.GetValueOrDefault(item.Id)?.Allowed.Count==0)continue;
            if(graphManaged?await _libraries.CanSeeItemAsync(user,item,ct):_libraries.CanSeeItem(user,item)) visible.Add(item.Id);
        }
        if (visible.Count == 0) return Resp<List<UserMediaState>>.Ok([]);

        var states = await _db.UserMediaStates.AsNoTracking()
            .Where(s => s.UserId == user.Id && visible.Contains(s.ItemId))
            .ToDictionaryAsync(s => s.ItemId, ct);

        // 没有状态行的条目也给一条默认值：前端拿到的永远是"每个可见 id 都有一份状态"，
        // 不必在渲染路径上写 `state?.[id]?.watched ?? false` 这种二次判空。
        var result = new List<UserMediaState>(visible.Count);
        foreach (var id in ids)
        {
            if (!visible.Contains(id)) continue;
            var state=states.GetValueOrDefault(id)??new UserMediaState{UserId=user.Id,ItemId=id};
            if(scopes.TryGetValue(id,out var scope))await ProjectClaimProgressAsync(state,scope,ct);
            if(_libraries is MediaLibraryService graph && await graph.GraphManagedAsync(id,ct))await ProjectGraphProgressAsync(state,user,ct);

            result.Add(state);
        }
        return Resp<List<UserMediaState>>.Ok(result);
    }

    /// <inheritdoc />
    public async Task<Resp<UserMediaState>> UpdateAsync(long itemId, UpdateUserMediaStateReq req, User user, CancellationToken ct = default)
    {
        var item = await _db.MediaItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null) return Resp<UserMediaState>.Fail("item not found", RespCodes.NotFound);
        if (item.AdditionalReadOnly && !await _libraries.CanSeeItemAsync(user, item, ct))
            return Resp<UserMediaState>.Fail("item not found", RespCodes.NotFound);
        var graphManaged=_libraries is MediaLibraryService graph&&await graph.GraphManagedAsync(item.Id,ct);
        if(graphManaged ? !await _libraries.CanSeeItemAsync(user,item,ct) : !_libraries.CanSeeItem(user,item))
            return Resp<UserMediaState>.Fail("permission denied",403);
        if(graphManaged&&(req.Watched.HasValue||req.ProgressSeconds.HasValue))
            return Resp<UserMediaState>.Fail("unit progress requires exact file and revision",409);

        if (req.UserRating is not null && (req.UserRating < 1 || req.UserRating > 10))
            return Resp<UserMediaState>.Fail("user_rating must be between 1 and 10", RespCodes.BadRequest);
        if (req.ProgressSeconds is < 0)
            return Resp<UserMediaState>.Fail("progress_seconds must be non-negative", RespCodes.BadRequest);

        using var permit=_maintenance?.TryEnterBackgroundOperation();
        using var lease=(_maintenance==null||permit!=null)?MediaRootOwnershipLease.TryRead(_db):null;
        if(lease==null)return Resp<UserMediaState>.Fail("source unavailable",404);
        try
        {
        await using var tx=_libraries is MediaLibraryService&&_db.Database.CurrentTransaction==null?
            await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable,ct):null;
        var scope=(await ClaimScopesAsync(user,[itemId],ct)).GetValueOrDefault(itemId);
        if(scope?.Allowed.Count==0)return Resp<UserMediaState>.Fail("item not found",404);
        if(scope!=null&&req.ProgressSeconds.HasValue&&!(req.ProgressSeconds==0&&req.Watched==false))
            return Resp<UserMediaState>.Fail("progress requires an exact file",409);
        HashSet<long>? touched=null;
        var state = await _db.UserMediaStates.FirstOrDefaultAsync(s => s.UserId == user.Id && s.ItemId == itemId, ct);
        if (state is null)
        {
            state = new UserMediaState { UserId = user.Id, ItemId = itemId, UpdatedAt = _time.GetUtcNow() };
            _db.UserMediaStates.Add(state);
        }

        if (req.Favorite is not null) state.Favorite = req.Favorite.Value;
        if (req.Watched is { } watched)
        {
            state.Watched = watched;
            List<long> fileIds;
            if (item.AdditionalReadOnly || ContentPersonalScope.Protected(_db,item))
            {
                var current = await _libraries.ListItemFilesAsync(itemId, user, ct);
                if (current.Code != 200 || current.Data == null)
                {
                    _db.ChangeTracker.Clear();
                    return Resp<UserMediaState>.Fail("item not found", RespCodes.NotFound);
                }
                fileIds = current.Data.Select(f => f.Id).ToList();
            }
            else fileIds = await _db.MediaFiles.Where(f => f.ItemId == itemId).Select(f => f.Id).ToListAsync(ct);
            if(_libraries is MediaLibraryService real)
            {
                touched=await real.PersonalFileIdsAsync(user,itemId,fileIds,ct);
                if(fileIds.Count>0&&touched.Count==0)
                {_db.ChangeTracker.Clear();return Resp<UserMediaState>.Fail("file not found",404);}
                fileIds=fileIds.Where(touched.Contains).ToList();
                if(await _db.UserMediaFileStates.AnyAsync(s=>s.UserId==user.Id&&fileIds.Contains(s.FileId)&&s.ItemId!=itemId,ct))
                {_db.ChangeTracker.Clear();return Resp<UserMediaState>.Fail("file state source changed",409);}
            }
            var existing = await _db.UserMediaFileStates.Where(f => f.UserId == user.Id && f.ItemId == itemId)
                .ToDictionaryAsync(f => f.FileId, ct);
            foreach (var id in fileIds)
            {
                if(ContentPersonalScope.Protected(_db,item)&&existing.TryGetValue(id,out var former)&&former.ItemId!=itemId)
                {
                    _db.ChangeTracker.Clear();
                    return Resp<UserMediaState>.Fail("file state source changed",409);
                }
                var file = UserMediaFileStateService.Fold(_db, existing.GetValueOrDefault(id), user.Id,
                    itemId, id, 0, null, watched, _time.GetUtcNow());
                file.Watched = watched;
            }
        }
        if (req.WatchLater is not null) state.WatchLater = req.WatchLater.Value;
        if (req.Flagged is not null) state.Flagged = req.Flagged.Value;
        if (req.FlagNote is not null) state.FlagNote = req.FlagNote.Length == 0 ? null : req.FlagNote.Trim();
        if (req.UserRating is not null) state.UserRating = req.UserRating;
        if (req.ProgressSeconds is not null)
        {
            state.ProgressSeconds = req.ProgressSeconds.Value;
            state.LastPlayedAt = _time.GetUtcNow();
        }
        state.UpdatedAt = _time.GetUtcNow();
        if (item.AdditionalReadOnly && !await _libraries.CanSeeItemAsync(user, item, ct))
        {
            _db.ChangeTracker.Clear();
            return Resp<UserMediaState>.Fail("item not found", RespCodes.NotFound);
        }
        if(touched!=null&&_libraries is MediaLibraryService fresh&&
            !(await fresh.PersonalFileIdsAsync(user,itemId,touched,ct)).SetEquals(touched))
        {_db.ChangeTracker.Clear();return Resp<UserMediaState>.Fail("file not found",404);}
        var freshScope=(await ClaimScopesAsync(user,[itemId],ct)).GetValueOrDefault(itemId);
        if((scope==null)!=(freshScope==null)||scope!=null&&freshScope!=null&&!scope.Allowed.SetEquals(freshScope.Allowed))
        {_db.ChangeTracker.Clear();return Resp<UserMediaState>.Fail("item scope changed",409);}
        await _db.SaveChangesAsync(ct);
        if(tx!=null)await tx.CommitAsync(ct);
        if(scope!=null){_db.Entry(state).State=EntityState.Detached;await ProjectClaimProgressAsync(state,scope,ct);}
        if(graphManaged){_db.Entry(state).State=EntityState.Detached;await ProjectGraphProgressAsync(state,user,ct);}
        return Resp<UserMediaState>.Ok(state);
        }
        catch(Exception e)when(e is DbUpdateException or System.Data.Common.DbException or InvalidOperationException)
        {_db.ChangeTracker.Clear();return Resp<UserMediaState>.Fail("state conflict",409);}
    }

    /// <inheritdoc />
    public async Task<Resp<PageResp<MediaItem>>> ListFavoritesAsync(int page, int perPage, User user, CancellationToken ct = default)
        => await ListByStateAsync(user, s => s.Favorite, page, perPage, ct);

    /// <inheritdoc />
    public async Task<Resp<PageResp<MediaItem>>> ListInProgressAsync(int page, int perPage, User user, CancellationToken ct = default)
        => await ListByStateAsync(user, s => s.ProgressSeconds > 0 && !s.Watched &&
            (!_db.MediaFiles.Any(f => f.ItemId == s.ItemId) ||
                _db.MediaFiles.Any(f => f.ItemId == s.ItemId && f.Availability != MediaAvailability.Missing)), page, perPage, ct,graphProgress:true);

    /// <inheritdoc />
    public async Task<Resp<PageResp<MediaItem>>> ListWatchLaterAsync(int page, int perPage, User user, CancellationToken ct = default)
        => await ListByStateAsync(user, s => s.WatchLater, page, perPage, ct);

    /// <inheritdoc />
    public async Task<Resp<PageResp<MediaItem>>> ListFlaggedAsync(int page, int perPage, User user, CancellationToken ct = default)
        => await ListByStateAsync(user, s => s.Flagged, page, perPage, ct);

    /// <inheritdoc />
    public async Task<Resp<PageResp<MediaItem>>> ListUnseenAsync(
        int page, int perPage, long? libraryId, User user, CancellationToken ct = default)
    {
        var q = _db.MediaItems.AsNoTracking();
        var graphService=_libraries as MediaLibraryService;
        var graphVisible=graphService?.GraphConsumerEnabled==true?await graphService.GraphVisibleIdsAsync(user,libraryId,ct):[];
        if (libraryId is not null) q = q.Where(i => i.LibraryId == libraryId.Value||graphVisible.Contains(i.Id));
        var candidates = await q.ToListAsync(ct);
        using var lease=MediaRootOwnershipLease.TryRead(_db);
        if(lease==null)return Resp<PageResp<MediaItem>>.Ok(new(){Content=[],Total=0});
        var scopes=await ClaimScopesAsync(user,candidates.Select(i=>i.Id),ct);

        // "未看"没有状态行可 join，只能先取出"看过"的 id 集合再排除。
        var watchedIds = await _db.UserMediaStates.AsNoTracking()
            .Where(s => s.UserId == user.Id && s.Watched)
            .Select(s => s.ItemId)
            .ToListAsync(ct);
        var watched = watchedIds.ToHashSet();

        // 新入库的排在前面——"未看"列表的阅读顺序是"最近加的还没看"。
        var eligible=new List<MediaItem>();
        foreach(var item in candidates)
        {
            if(scopes.GetValueOrDefault(item.Id)?.Allowed.Count==0)continue;
            if(graphService?.GraphConsumerEnabled==true&&await graphService.GraphManagedAsync(item.Id,ct))
            {
                if(!graphVisible.Contains(item.Id))continue;
                var state=new UserMediaState{ItemId=item.Id,UserId=user.Id};
                await ProjectGraphProgressAsync(state,user,ct);
                if(!state.Watched)eligible.Add(item);
            }
            else if(_libraries.CanSeeItem(user,item))
            {
                if(scopes.TryGetValue(item.Id,out var scope))
                {
                    var state=new UserMediaState{UserId=user.Id,ItemId=item.Id};
                    await ProjectClaimProgressAsync(state,scope,ct);
                    if(!state.Watched)eligible.Add(item);
                }
                else if(!watched.Contains(item.Id))eligible.Add(item);
            }
        }
        var unseen=eligible.OrderByDescending(i=>i.CreatedAt).ThenBy(i=>i.Title).ToList();

        var p = Math.Max(1, page);
        var size = Math.Clamp(perPage, 1, 200);
        var pageItems=unseen.Skip((p - 1) * size).Take(size).ToList();
        foreach(var item in pageItems)
        {
            MediaLibraryService.MaskUnauditedArt(_db,item);
            if(_libraries is MediaLibraryService graph)await graph.MaskGraphMetadataAsync(item,user,ct);
        }
        return Resp<PageResp<MediaItem>>.Ok(new PageResp<MediaItem>
        {
            Content = pageItems,
            Total = unseen.Count,
        });
    }

    /// <inheritdoc />
    public async Task<Resp<TasteProfile>> GetTasteProfileAsync(User user, int? days = null, CancellationToken ct = default)
    {
        var rows = await (from s in _db.UserMediaStates.AsNoTracking()
                          join i in _db.MediaItems.AsNoTracking() on s.ItemId equals i.Id
                          where s.UserId == user.Id
                          select new { State = s, Item = i }).ToListAsync(ct);

        // 会话表是"真实看过"的唯一来源。SQLite 无法下推 DateTimeOffset 的比较，
        // 所以整批取回后在内存里按条目合并；行数上限是"这个用户自己的会话"。
        var sessions = await _db.MediaWatchSessions.AsNoTracking()
            .Where(s => s.UserId == user.Id)
            .ToListAsync(ct);

        using var lease=MediaRootOwnershipLease.TryRead(_db);
        if(lease==null)return Resp<TasteProfile>.Fail("state unavailable",404);
        var scopes=await ClaimScopesAsync(user,rows.Select(r=>r.Item.Id),ct);
        rows=rows.Where(r=>scopes.GetValueOrDefault(r.Item.Id)?.Allowed.Count!=0).ToList();
        foreach(var r in rows)
        {
            if(_libraries is MediaLibraryService graph&&await graph.GraphManagedAsync(r.Item.Id,ct))await ProjectGraphProgressAsync(r.State,user,ct);
            else if(scopes.TryGetValue(r.Item.Id,out var scope))await ProjectClaimProgressAsync(r.State,scope,ct);
        }
        var before=sessions.ToList();
        sessions=await ContentPersonalScope.FilterSessionsAsync(_db,sessions,rows.Select(r=>r.Item),ct,_libraries,user);
        var retained=sessions.Select(x=>x.Id).ToHashSet();
        var reduced=before.Where(x=>!retained.Contains(x.Id)).Select(x=>x.ItemId).ToHashSet();
        var cutoff = TasteWindow.Cutoff(days, _time.GetUtcNow());
        var sessionWindows = sessions
            .GroupBy(s => s.ItemId)
            .ToDictionary(g => g.Key, g => TasteWindow.MergeSessions(g, cutoff));

        // 有会话的条目按会话判定窗口；没有任何会话的旧条目回退到状态行时间，
        // 免得接通会话表之后老库的口味页直接变空。
        var visible = rows
            .Where(r => _libraries.CanSeeItem(user, r.Item))
            .Where(r =>
            {
                var w = sessionWindows.TryGetValue(r.Item.Id, out var found) ? found : default;
                return TasteWindow.InWindow(
                    w.HasAny, w.HasInWindow, r.State.LastPlayedAt, r.State.UpdatedAt, cutoff);
            })
            .ToList();

        var profile = new TasteProfile
        {
            WindowDays = TasteWindow.Normalize(days),
            FavoriteCount = visible.Count(r => r.State.Favorite),
            WatchedCount = visible.Count(r => r.State.Watched),
            // 时长也切到会话：窗口内所有会话累加；没有会话的旧条目退回进度秒数。
            // 两者按条目互斥，不会重复计。
            TotalWatchSeconds = visible.Sum(r =>
                sessionWindows.TryGetValue(r.Item.Id, out var w) && w.HasAny
                    ? w.WatchedSeconds
                    : ContentPersonalScope.Protected(_db,r.Item)||reduced.Contains(r.Item.Id)||scopes.ContainsKey(r.Item.Id)?0:r.State.ProgressSeconds),
        };

        // 类型权重：收藏 +2、看过 +1、高分（≥8）+2。
        var genreWeights = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in visible)
        {
            var weight = (r.State.Favorite ? 2 : 0) + (r.State.Watched ? 1 : 0) + (r.State.UserRating >= 8 ? 2 : 0);
            if (weight == 0) continue;
            foreach (var g in r.Item.Genres)
                genreWeights[g] = genreWeights.GetValueOrDefault(g) + weight;
        }
        profile.Genres = genreWeights
            .OrderByDescending(kv => kv.Value)
            .Take(10)
            .Select(kv => new TasteGenreWeight { Genre = kv.Key, Weight = kv.Value })
            .ToList();

        // 创作者权重：同样按条目权重累计。
        var itemWeights = visible
            .Select(r => new
            {
                r.Item.Id,
                Weight = (r.State.Favorite ? 2 : 0) + (r.State.Watched ? 1 : 0) + (r.State.UserRating >= 8 ? 2 : 0),
            })
            .Where(x => x.Weight > 0)
            .ToDictionary(x => x.Id, x => x.Weight);

        if (itemWeights.Count > 0)
        {
            var ids = itemWeights.Keys.ToList();
            var credits = await (from c in _db.MediaItemPersons.AsNoTracking()
                                 join p in _db.MediaPersons.AsNoTracking() on c.PersonId equals p.Id
                                 where ids.Contains(c.ItemId)
                                 select new { c.ItemId, p.Id, p.Name, p.ProfilePath }).ToListAsync(ct);

            profile.Persons = credits
                .GroupBy(c => new { c.Id, c.Name, c.ProfilePath })
                .Select(g => new TastePersonWeight
                {
                    PersonId = g.Key.Id,
                    Name = g.Key.Name,
                    ProfilePath = _db.FilterContentDisplay?null:g.Key.ProfilePath,
                    ProfileAvailable = _db.FilterContentDisplay?_db.ContentPersonArtworkEvidence.ContainsKey(g.Key.Id):null,
                    Weight = g.Sum(x => itemWeights.GetValueOrDefault(x.ItemId)),
                })
                .OrderByDescending(p => p.Weight)
                .Take(10)
                .ToList();
        }

        return Resp<TasteProfile>.Ok(profile);
    }

    /// <summary>按状态条件查询条目（分页 + 可见性过滤）。</summary>
    private async Task<Resp<PageResp<MediaItem>>> ListByStateAsync(
        User user, System.Linq.Expressions.Expression<Func<UserMediaState, bool>> predicate,
        int page, int perPage, CancellationToken ct,bool graphProgress=false)
    {
        // SQLite 不支持在 ORDER BY 中对 DateTimeOffset 生成表达式（EF 会抛
        // NotSupportedException），所以先把 (状态, 条目) 取回内存再按更新时间排序。
        // 单个用户的收藏/在看记录量级很小，客户端排序无性能顾虑。
        var matching=_db.UserMediaStates.AsNoTracking().Where(predicate);
        var legacyMatches=graphProgress?(await matching.Where(s=>s.UserId==user.Id).Select(s=>s.ItemId).ToListAsync(ct)).ToHashSet():null;
        var candidates=graphProgress?_db.UserMediaStates.AsNoTracking():matching;
        var rows = await (from s in candidates
                          join i in _db.MediaItems.AsNoTracking() on s.ItemId equals i.Id
                          where s.UserId == user.Id
                          select new { State = s, Item = i }).ToListAsync(ct);

        using var lease=MediaRootOwnershipLease.TryRead(_db);
        if(lease==null)return Resp<PageResp<MediaItem>>.Ok(new(){Content=[],Total=0});
        var scopes=await ClaimScopesAsync(user,rows.Select(r=>r.Item.Id),ct);
        var visibleRows=new List<(MediaItem Item,DateTimeOffset Time)>();
        foreach(var row in rows)
        {
            if(scopes.GetValueOrDefault(row.Item.Id)?.Allowed.Count==0)continue;
            if(_libraries is MediaLibraryService graph&&await graph.GraphManagedAsync(row.Item.Id,ct))
            {
                if(graphProgress||!await _libraries.CanSeeItemAsync(user,row.Item,ct))continue;
                visibleRows.Add((row.Item,row.State.UpdatedAt));
            }
            else if(_libraries.CanSeeItem(user,row.Item))
            {
                if(graphProgress&&scopes.TryGetValue(row.Item.Id,out var scope))
                {
                    await ProjectClaimProgressAsync(row.State,new(scope.Available,scope.Available),ct);
                    if(scope.Available.Count>0&&row.State.ProgressSeconds>0&&!row.State.Watched&&row.State.LastPlayedAt.HasValue)
                        visibleRows.Add((row.Item,row.State.LastPlayedAt.Value));
                }
                else if(!graphProgress||legacyMatches!.Contains(row.Item.Id))
                {
                    if(scopes.TryGetValue(row.Item.Id,out var claim))await ProjectClaimProgressAsync(row.State,claim,ct);
                    visibleRows.Add((row.Item,row.State.UpdatedAt));
                }
            }
        }
        if(graphProgress&&_libraries is MediaLibraryService graphService&&graphService.GraphConsumerEnabled)
        {
            var ids=await graphService.GraphVisibleIdsAsync(user,graphService.GraphLibraryId,ct);
            var graphItems=await _db.MediaItems.AsNoTracking().Where(i=>ids.Contains(i.Id)).ToListAsync(ct);
            var graphScopes=await ClaimScopesAsync(user,graphItems.Select(i=>i.Id),ct);
            foreach(var item in graphItems)
            {
                if(graphScopes.GetValueOrDefault(item.Id)?.Allowed.Count==0)continue;
                var state=new UserMediaState{ItemId=item.Id,UserId=user.Id};
                await ProjectGraphProgressAsync(state,user,ct);
                if(state.ProgressSeconds>0&&!state.Watched&&state.LastPlayedAt is DateTimeOffset last)
                    visibleRows.Add((item,last));
            }
        }
        var visible=visibleRows.OrderByDescending(x=>x.Time).Select(x=>x.Item).ToList();
        var p = Math.Max(1, page);
        var size = Math.Clamp(perPage, 1, 200);
        var pageItems=visible.Skip((p - 1) * size).Take(size).ToList();
        foreach(var item in pageItems)
        {
            MediaLibraryService.MaskUnauditedArt(_db,item);
            if(_libraries is MediaLibraryService graph)await graph.MaskGraphMetadataAsync(item,user,ct);
        }
        return Resp<PageResp<MediaItem>>.Ok(new PageResp<MediaItem>
        {
            Content = pageItems,
            Total = visible.Count,
        });
    }
}
