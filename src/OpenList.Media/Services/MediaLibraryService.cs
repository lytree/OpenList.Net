using Microsoft.Extensions.DependencyInjection;
using OpenList.Media.Endpoints;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;

using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Services;

/// <summary>
/// 媒体库管理服务。采用"全局库 + 路径过滤"模型：
/// 库由管理员（或具备 <see cref="User.CanManageMediaLibrary"/> 的用户）创建并全局共享，
/// 普通用户查询时按 <see cref="User.BasePath"/> 过滤可见范围。
/// </summary>
public sealed class MediaLibraryService : IMediaLibraryService
{
    private readonly OpenListDbContext _db;
    private readonly TimeProvider _time;
    private readonly MountService? _mounts;
    private readonly IServiceProvider? _services;
    internal bool GraphConsumerEnabled => _mounts!=null &&
        _services?.GetService<MediaGraphConsumerRuntime>()?.IsolatedEnabled==true;
    private MediaGraphConsumerAccess GraphAccess => new(_db,_mounts!);
    internal long? GraphLibraryId
    {
        get
        {
            var http=_services?.GetService<IHttpContextAccessor>()?.HttpContext;
            if(http==null)return null;
            if(http.Items.TryGetValue("media_graph_library_scope",out var value)&&value is long library)return library;
            var raw=http.Request.Query["library_id"].ToString();
            if(raw.Length==0)raw=http.Request.Query["libraryId"].ToString();
            return raw.Length==0||raw=="0"?null:long.TryParse(raw,out var id)&&id>0?id:-1;
        }
    }
    internal async Task<long[]> GraphVisibleIdsAsync(User user,long? libraryId,CancellationToken ct)
    {
        var rows=await _db.Set<MediaWorkOwnership>().AsNoTracking().Select(x=>x.ItemId).ToArrayAsync(ct);
        var visible=new List<long>();
        foreach(var id in rows)
            if((await GraphAccess.VisibleMembershipsAsync(user,id,libraryId,ct)).Length>0)visible.Add(id);
        return visible.ToArray();
    }
    internal async Task<IReadOnlyDictionary<long,Guid>?> GraphBindingsAsync(User user,long itemId,CancellationToken ct)
        => GraphConsumerEnabled&&await GraphAccess.IsManagedAsync(itemId,ct)
            ?await GraphAccess.ReadSourcesAsync(user,itemId,GraphLibraryId,ct):null;

    internal async Task<IReadOnlyList<MediaGraphLibraryView>> GraphSourceLibrariesAsync(User user,long itemId,long fileId,CancellationToken ct)
    {
        var ids=await GraphAccess.VisibleMembershipsAsync(user,itemId,null,ct);
        var approved=new List<long>();
        foreach(var id in ids)if((await GraphAccess.ReadSourcesAsync(user,itemId,id,ct)).ContainsKey(fileId))approved.Add(id);
        return await _db.MediaLibraries.AsNoTracking().Where(l=>approved.Contains(l.Id)).OrderBy(l=>l.Name)
            .Select(l=>new MediaGraphLibraryView(l.Id,l.Name)).ToListAsync(ct);
    }    internal async Task<bool> GraphManagedAsync(long itemId,CancellationToken ct)
        => GraphConsumerEnabled&&await GraphAccess.IsManagedAsync(itemId,ct);
    // Personal rows may outlive missing media; only present their historical ID
    // when its current file/link and exact owner/fence remain provable. This is
    // not a playback grant and deliberately does not require physical bytes for
    // ordinary Missing rows.
    internal sealed record PersonalClaimScope(HashSet<long> Allowed,HashSet<long> Available);

    // Return only items whose known file evidence meets the permanent claim fence.
    // An unrelated ordinary item (including a historical item with no files) retains
    // its existing semantics. Raw identifiers establish denial, never a new grant.
    internal async Task<Dictionary<long,PersonalClaimScope>> PersonalClaimScopesAsync(User user,IEnumerable<long> itemIds,CancellationToken ct)
    {
        var result=new Dictionary<long,PersonalClaimScope>();
        foreach(var batch in itemIds.Where(x=>x>0).Distinct().Chunk(64))
            await Check(batch);
        return result;
        async Task Check(long[] batch)
        {
            var files=await _db.MediaFiles.IgnoreQueryFilters().AsNoTracking().Where(f=>batch.Contains(f.ItemId))
                .Select(f=>new {f.Id,f.ItemId,f.Path,f.Availability}).Take(20001).ToListAsync(ct);
            if(files.Count>20000)
            {
                if(batch.Length>1){foreach(var id in batch)await Check([id]);}
                else result[batch[0]]=new([],[]);
                return;
            }
            if(files.Count==0)return;
            var paths=await PluginLandingQuarantine.AllowedReadPathsAsync(_db,_mounts,files.Select(f=>f.Path),ct);
            var safe=paths==null?new HashSet<long>():await PluginLandingQuarantine.FilterMediaFileIdsAsync(_db,
                files.Where(f=>paths.Contains(f.Path)).Select(f=>f.Id),ct);
            foreach(var group in files.GroupBy(f=>f.ItemId))
            {
                if(group.All(f=>safe.Contains(f.Id)))continue;
                var allowed=await PersonalFileIdsAsync(user,group.Key,group.Where(f=>safe.Contains(f.Id)).Select(f=>f.Id),ct);
                result[group.Key]=new(allowed,group.Where(f=>allowed.Contains(f.Id)&&f.Availability!=MediaAvailability.Missing).Select(f=>f.Id).ToHashSet());
            }
        }
    }
    internal async Task<HashSet<long>> PersonalFileIdsAsync(User user,long itemId,IEnumerable<long> input,CancellationToken ct)
    {
        var ids=input.Where(x=>x>0).Distinct().Take(20001).ToArray();
        if(ids.Length==0||ids.Length>20000)return [];
        var item=await _db.MediaItems.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==itemId,ct);
        if(item==null||!await CanSeeItemAsync(user,item,ct))return [];
        var files=await _db.MediaFiles.AsNoTracking().Where(f=>f.ItemId==itemId&&ids.Contains(f.Id)).ToListAsync(ct);
        if(item.AdditionalReadOnly||ContentPersonalScope.Protected(_db,item)||await GraphManagedAsync(itemId,ct))
        {
            var current=await ListItemFilesAsync(itemId,user,ct);
            if(current.Code!=200||current.Data==null)return [];
            var approved=current.Data.Select(f=>f.Id).ToHashSet();
            files=files.Where(f=>approved.Contains(f.Id)).ToList();
        }
        else
        {
            var scope=await MediaRootReadScope.CaptureAsync(_db,_mounts,ct);
            if(!scope.AllowsOwnedMetadata(item.LibraryId,item.DirectoryPath))return [];
            files=files.Where(f=>f.SourceRootDraftId==null&&f.SourceRootIdentity==null&&f.SourceRootVersion==null&&
                f.SourceRootGeneration==null&&scope.AllowsOwnedFile(item.LibraryId,f.Path)).ToList();
        }
        var paths=await PluginLandingQuarantine.AllowedReadPathsAsync(_db,_mounts,files.Select(f=>f.Path),ct);
        if(paths==null)return [];
        var candidateIds=files.Where(f=>paths.Contains(f.Path)).Select(f=>f.Id).ToArray();
        return await PluginLandingQuarantine.FilterMediaFileIdsAsync(_db,candidateIds,ct);
    }

    internal Task<string?> GraphArtworkAsync(User user,long itemId,string kind,CancellationToken ct)
        => GraphAccess.ArtworkAsync(user,itemId,GraphLibraryId,kind,ct);
    internal async Task<(string Path,byte[] Bytes)?> GraphArtworkBytesAsync(User user,long itemId,string kind,CancellationToken ct)
    {
        using var permit=_services?.GetService<IOperationMaintenanceGate>()?.TryEnterBackgroundOperation();
        if(permit==null)return null;
        using var lease=MediaRootOwnershipLease.TryRead(_db);
        if(lease==null)return null;
        var path=await GraphArtworkAsync(user,itemId,kind,ct);
        if(path==null||_mounts==null)return null;
        try
        {
            await using var opened=_mounts.Root.OpenFile(new OpenList.Vfs.UPath(path),FileMode.Open,FileAccess.Read,FileShare.Read);
            if(opened.Length<0||opened.Length>MediaImages.MaxBytes||await GraphArtworkAsync(user,itemId,kind,ct)!=path)return null;
            using var bytes=new MemoryStream();
            await opened.CopyToAsync(bytes,ct);
            return (path,bytes.ToArray());
        }
        catch(Exception e)when(e is IOException or UnauthorizedAccessException or ArgumentException){return null;}
    }
    internal async Task MaskGraphMetadataAsync(MediaItem item,User user,CancellationToken ct)
    {
        if(!GraphConsumerEnabled||!await GraphAccess.IsManagedAsync(item.Id,ct))return;
        item.GraphManaged=true;
        var ids=await GraphAccess.VisibleMembershipsAsync(user,item.Id,null,ct);
        item.GraphLibraries=await _db.MediaLibraries.AsNoTracking().Where(l=>ids.Contains(l.Id)).OrderBy(l=>l.Name).Select(l=>new MediaGraphLibraryView(l.Id,l.Name)).ToListAsync(ct);
        var poster=string.IsNullOrEmpty(item.PosterPath)?null:await GraphAccess.ArtworkAsync(user,item.Id,GraphLibraryId,"poster",ct);
        var backdrop=string.IsNullOrEmpty(item.BackdropPath)?null:await GraphAccess.ArtworkAsync(user,item.Id,GraphLibraryId,"backdrop",ct);
        item.LibraryId=GraphLibraryId is long current && ids.Contains(current)?current:ids.Contains(item.LibraryId)?item.LibraryId:ids.FirstOrDefault();
        item.CandidateJson=null;item.FieldOwnersJson=null;
        item.DirectoryPath="";
        item.PosterPath=null; item.BackdropPath=null;
        item.PosterAvailable=poster!=null;item.BackdropAvailable=backdrop!=null;
        item.PublishedSubtitlesAvailable=false;item.PublishedDanmakuAvailable=false;
    }

    /// <summary>创建媒体库管理服务实例。</summary>
    /// <param name="db">EF Core 数据库上下文。</param>
    /// <param name="time">时间源（可选，默认系统时钟）。</param>
    public MediaLibraryService(OpenListDbContext db, TimeProvider? time = null, MountService? mounts = null, IServiceProvider? services = null)
    {
        _db = db;
        _time = time ?? TimeProvider.System;
        _mounts = mounts;
        _services = services;
    }

    /// <inheritdoc />
    public async Task<Resp<MediaLibrary>> CreateAsync(CreateMediaLibraryReq req, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<MediaLibrary>.Fail("permission denied", 403);
        if (string.IsNullOrWhiteSpace(req.Name)) return Resp<MediaLibrary>.Fail("name is required", RespCodes.BadRequest);
        if (string.IsNullOrWhiteSpace(req.Path) || !req.Path.StartsWith('/'))
            return Resp<MediaLibrary>.Fail("path must be an absolute virtual path", RespCodes.BadRequest);

        var path = NormalizePath(req.Path);
        if (!MediaScanRootPlan.IsCanonicalPath(path))
            return Resp<MediaLibrary>.Fail("invalid virtual root path", RespCodes.BadRequest);
        using var rootLease = MediaRootOwnershipLease.TryWrite(_db);
        if (rootLease is null) return Resp<MediaLibrary>.Fail("library roots busy", RespCodes.Conflict);
        var existingPaths = await _db.MediaLibraries.AsNoTracking().Select(l => l.Path).ToListAsync(ct);
        if (await MediaRootReservations.OverlapsAsync(_db, path, ct, _mounts))
            return Resp<MediaLibrary>.Fail("root_conflict: path overlaps a reserved additional root", RespCodes.Conflict);
        if (existingPaths.Any(p => p.Equals(path, StringComparison.OrdinalIgnoreCase)))
            return Resp<MediaLibrary>.Fail("library path already exists", RespCodes.Conflict);
        if (await MediaDownloadTargetGuard.BlocksCreationAsync(_db, path, ct))
            return Resp<MediaLibrary>.Fail("root_conflict: pending media download destination", RespCodes.Conflict);
        var trashDirectories = await _db.MediaLibraries.AsNoTracking()
            .Where(l => l.TrashDirectory != null && l.TrashDirectory != "").Select(l => l.TrashDirectory!).ToListAsync(ct);
        if (trashDirectories.Any(t => MediaScanRootPlan.IsCanonicalPath(t) && t != "/" &&
            (MediaActiveRootResolver.ContainsIgnoringCase(t, path) || MediaActiveRootResolver.ContainsIgnoringCase(path, t))))
            return Resp<MediaLibrary>.Fail("library path overlaps configured trash", RespCodes.Conflict);

        if (!MediaLibraryFilter.TryCreate(req.IncludeRegexes, req.ExcludeRegexes, path, out _, out var filterError))
            return Resp<MediaLibrary>.Fail(filterError!, RespCodes.BadRequest);
        if (MixedScrapeRules.Validate(req.ScrapeRules) is { } ruleError)
            return Resp<MediaLibrary>.Fail(ruleError, RespCodes.BadRequest);

        var now = _time.GetUtcNow();
        var lib = new MediaLibrary
        {
            Name = req.Name.Trim(),
            Path = path,
            Type = req.Type,
            AutoScan = req.AutoScan,
            Private = req.Private,
            MetadataLanguage = req.MetadataLanguage,
            IncludeRegexes = MediaLibraryFilter.Normalize(req.IncludeRegexes),
            ExcludeRegexes = MediaLibraryFilter.Normalize(req.ExcludeRegexes),
            ScrapeRulesJson = MixedScrapeRules.Serialize(req.ScrapeRules),
            CreatedBy = user.Id,
            CreatedAt = now,
            UpdatedAt = now,
        };
        _db.MediaLibraries.Add(lib);
        await _db.SaveChangesAsync(ct);
        return Resp<MediaLibrary>.Ok(lib);
    }

    /// <inheritdoc />
    public async Task<Resp> UpdateAsync(long id, UpdateMediaLibraryReq req, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp.Fail("permission denied", 403);
        var mayChangeCoverage = req.Type is not null || req.IncludeRegexes is not null || req.ExcludeRegexes is not null;
        using var rootLease = mayChangeCoverage ? MediaRootOwnershipLease.TryWrite(_db) : null;
        if (mayChangeCoverage && rootLease == null) return Resp.Fail("library roots busy", 409);
        using var libraryLease = MediaLibraryLease.TryAcquire(_db, id);
        if (libraryLease is null) return Resp.Fail("library busy", RespCodes.Conflict);
        var lib = await _db.MediaLibraries.FindAsync([id], ct);
        if (lib is null) return Resp.Fail("library not found", RespCodes.NotFound);
        if (await AdditionalRenameExecutionLedger.BlocksLibraryAsync(_db,id,ct)) return Resp.Fail("rename execution requires manual review",409);

        // A private read-only pilot is a current, positive access grant. Do not
        // allow a public/private round trip to silently re-enable an old grant.
        if (req.Private == false && await _db.MediaRootPilots.AsNoTracking().AnyAsync(p => p.LibraryId == id && p.Enabled, ct))
            return Resp.Fail("disable read-only pilot before making the library public", 409);

        var nextType = req.Type ?? lib.Type;
        var nextInclude = req.IncludeRegexes is null ? lib.IncludeRegexes : MediaLibraryFilter.Normalize(req.IncludeRegexes);
        var nextExclude = req.ExcludeRegexes is null ? lib.ExcludeRegexes : MediaLibraryFilter.Normalize(req.ExcludeRegexes);
        if (!MediaLibraryFilter.TryCreate(nextInclude, nextExclude, lib.Path, out _, out var filterError))
            return Resp.Fail(filterError!, RespCodes.BadRequest);
        if (req.ScrapeRules is not null && MixedScrapeRules.Validate(req.ScrapeRules) is { } ruleError)
            return Resp.Fail(ruleError, RespCodes.BadRequest);
        var coverageChanged = nextType != lib.Type || nextInclude != lib.IncludeRegexes || nextExclude != lib.ExcludeRegexes;
        if (coverageChanged)
        {
            if (await MediaRootReservations.Query(_db).AnyAsync(r => r.LibraryId == id, ct))
                return Resp.Fail("release the additional root reservation before changing coverage", 409);
            if (!MediaRootPath.HasValidIdentity(lib.RootIdentity, lib.RootVersion) || lib.RootVersion == long.MaxValue ||
                await MediaDownloadTargetGuard.BlocksDeletionAsync(_db, id, ct))
                return Resp.Fail("root_conflict: effective root has pending or invalid authorization", 409);
            lib.RootVersion++;
        }
        if (req.Name is not null) lib.Name = req.Name.Trim();
        lib.Type = nextType;
        if (req.AutoScan is not null) lib.AutoScan = req.AutoScan.Value;
        if (req.Private is not null) lib.Private = req.Private.Value;
        if (req.MetadataLanguage is not null) lib.MetadataLanguage = req.MetadataLanguage;
        lib.IncludeRegexes = nextInclude;
        lib.ExcludeRegexes = nextExclude;
        if (req.ScrapeRules is not null) lib.ScrapeRulesJson = MixedScrapeRules.Serialize(req.ScrapeRules);
        lib.UpdatedAt = _time.GetUtcNow();
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return Resp.Fail("root_conflict: library root changed", 409); }
        return Resp.Ok();
    }

    /// <inheritdoc />
    public async Task<Resp> DeleteAsync(long id, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp.Fail("permission denied", 403);
        using var rootLease = MediaRootOwnershipLease.TryWrite(_db);
        if (rootLease is null) return Resp.Fail("library roots busy", RespCodes.Conflict);
        using var libraryLease = MediaLibraryLease.TryAcquire(_db, id);
        if (libraryLease is null) return Resp.Fail("library busy", RespCodes.Conflict);
        var lib = await _db.MediaLibraries.FindAsync([id], ct);
        if (lib is null) return Resp.Fail("library not found", RespCodes.NotFound);
        if (await AdditionalRenameExecutionLedger.BlocksLibraryAsync(_db,id,ct)) return Resp.Fail("rename execution requires manual review",409);

        if (await MediaRootReservations.Query(_db).AnyAsync(r => r.LibraryId == id, ct))
            return Resp.Fail("release the additional root reservation before deleting the library", 409);
        if (await MediaDownloadTargetGuard.BlocksDeletionAsync(_db, id, ct))
            return Resp.Fail("root_conflict: pending media download destination", RespCodes.Conflict);

        // 级联清理：条目 → 文件/创作者关联/个人状态 → 扫描历史 → 库本身。
        // Keep the full raw library index; filtering away an unknown origin would
        // silently leave its history or ownership behind during a library removal.
        var libraryItems = await _db.MediaItems.IgnoreQueryFilters().Where(i => i.LibraryId == id).ToListAsync(ct);
        if (libraryItems.Any(i => !DirectoryWork.IsDirectory(i)))
            return Resp.Fail("directory-origin library cleanup requires manual review", RespCodes.Conflict);
        var itemIds = libraryItems.Select(i => i.Id).ToList();
        if (itemIds.Count > 0)
        {
            var states = await _db.UserMediaStates.Where(s => itemIds.Contains(s.ItemId)).ToListAsync(ct);
            var credits = await _db.MediaItemPersons.Where(r => itemIds.Contains(r.ItemId)).ToListAsync(ct);
            var files = await _db.MediaFiles.Where(f => itemIds.Contains(f.ItemId)).ToListAsync(ct);
            _db.UserMediaStates.RemoveRange(states);
            _db.MediaItemPersons.RemoveRange(credits);
            _db.MediaFiles.RemoveRange(files);
            _db.MediaItems.RemoveRange(libraryItems);
        }
        _db.MediaScanLogs.RemoveRange(await _db.MediaScanLogs.Where(l => l.LibraryId == id).ToListAsync(ct));
        _db.MediaLibraries.Remove(lib);
        await _db.SaveChangesAsync(ct);
        return Resp.Ok();
    }

    /// <inheritdoc />
    public async Task<Resp<List<MediaLibrary>>> ListAsync(User user, CancellationToken ct = default)
    {
        var all = await _db.MediaLibraries.AsNoTracking().OrderBy(l => l.Id).ToListAsync(ct);
        var visible = all.Where(l => CanSeeLibrary(user, l)).ToList();
        return Resp<List<MediaLibrary>>.Ok(visible);
    }

    /// <inheritdoc />
    public async Task<Resp<MediaLibrary>> GetAsync(long id, User user, CancellationToken ct = default)
    {
        var lib = await _db.MediaLibraries.AsNoTracking().FirstOrDefaultAsync(l => l.Id == id, ct);
        if (lib is null) return Resp<MediaLibrary>.Fail("library not found", RespCodes.NotFound);
        // 私有库对游客同样按「不存在」处理（口径见 GetItemAsync / ListItemsAsync）。
        return CanSeeLibrary(user, lib)
            ? Resp<MediaLibrary>.Ok(lib)
            : Resp<MediaLibrary>.Fail("library not found", RespCodes.NotFound);
    }

    /// <inheritdoc />
    public async Task<Resp<PageResp<MediaItem>>> ListItemsAsync(MediaItemQuery query, User user, CancellationToken ct = default)
    {
        // LibraryId == 0 表示跨库浏览（媒体页的「全部」页签）：
        // 先解析出该用户可见的库集合，再按库 id 集合过滤；一个库都看不见时直接空页。
        IQueryable<MediaItem> q;
        if (query.LibraryId == 0)
        {
            var libs = await _db.MediaLibraries.AsNoTracking().ToListAsync(ct);
            var visibleIds = libs.Where(l => CanSeeLibrary(user, l)).Select(l => l.Id).ToList();
            q = DirectoryWork.Query(_db.MediaItems.AsNoTracking()).Where(i => visibleIds.Contains(i.LibraryId));
        }
        else
        {
            var lib = await _db.MediaLibraries.AsNoTracking().FirstOrDefaultAsync(l => l.Id == query.LibraryId, ct);
            if (lib is null) return Resp<PageResp<MediaItem>>.Fail("library not found", RespCodes.NotFound);
            // 私有库对游客按「不存在」处理（口径同 GetItemAsync）：列库时它本来就不在列表里，
            // 直接带 id 访问也不该得到「permission denied」这种存在性信号。
            if (!CanSeeLibrary(user, lib))
                return Resp<PageResp<MediaItem>>.Fail("library not found", RespCodes.NotFound);
            q = DirectoryWork.Query(_db.MediaItems.AsNoTracking()).Where(i => i.LibraryId == query.LibraryId);
        }

        if(GraphConsumerEnabled)
        {
            long? requested=query.LibraryId>0?query.LibraryId:GraphLibraryId;
            var graphVisible=await GraphVisibleIdsAsync(user,requested,ct);
            var managed=_db.Set<MediaWorkOwnership>().Select(w=>w.ItemId);
            var ordinary=q.Where(i=>!managed.Contains(i.Id));
            q=ordinary.Union(DirectoryWork.Query(_db.MediaItems.AsNoTracking()).Where(i=>graphVisible.Contains(i.Id)));
        }
        if (query.Status is not null) q = q.Where(i => i.Status == query.Status);
        if (query.Types is { Count: > 0 } types) q = q.Where(i => types.Contains(i.Type));

        // 个人状态过滤：全部用 EXISTS 子查询下推到 SQL，避免把整库拉到内存再筛。
        if (!string.IsNullOrWhiteSpace(query.State))
        {
            var uid = user.Id;
            q = query.State.Trim().ToLowerInvariant() switch
            {
                "fresh" => q.Where(i => !_db.UserMediaStates.Any(s =>
                    s.UserId == uid && s.ItemId == i.Id && s.Watched)),
                "played" => q.Where(i => _db.UserMediaStates.Any(s =>
                    s.UserId == uid && s.ItemId == i.Id && s.Watched)),
                "flagged" => q.Where(i => _db.UserMediaStates.Any(s =>
                    s.UserId == uid && s.ItemId == i.Id && s.Flagged)),
                "later" => q.Where(i => _db.UserMediaStates.Any(s =>
                    s.UserId == uid && s.ItemId == i.Id && s.WatchLater)),
                "favorite" => q.Where(i => _db.UserMediaStates.Any(s =>
                    s.UserId == uid && s.ItemId == i.Id && s.Favorite)),
                "in-progress" => q.Where(i => _db.MediaFiles.Any(f => f.ItemId == i.Id && f.Availability != MediaAvailability.Missing)
                    && _db.UserMediaStates.Any(s =>
                    s.UserId == uid && s.ItemId == i.Id && s.ProgressSeconds > 0 && !s.Watched)),
                _ => q,
            };
        }

        var fields = _db.Set<LibraryFieldValue>().Where(v => user.Id != 0 || v.Guest);
        var profile = query.LibraryId > 0 ? await _db.Set<LibraryProfile>().AsNoTracking()
            .FirstOrDefaultAsync(p => p.LibraryId == query.LibraryId, ct) : null;
        var rules = profile is null ? [] : LibraryExtraction.Fields(profile)
            .Where(f => f.Enabled && (user.Id != 0 || f.Guest)).ToArray();
        foreach (var (key, raw) in query.Filters ?? [])
        {
            var expected = raw.Trim().ToLowerInvariant();
            var rule = rules.FirstOrDefault(r => r.Key == key && r.Filterable);
            if (rule?.Type is "number" or "date" && expected.Contains(".."))
            {
                var range = expected.Split("..", 2);
                foreach (var lower in new[] { true, false })
                {
                    var input = range[lower ? 0 : 1].Trim();
                    if (input == "") continue;
                    string bound;
                    try { bound = LibraryExtraction.Normalize(input, rule.Type); }
                    catch (FormatException) { return Resp<PageResp<MediaItem>>.Fail("Invalid range", 400); }
                    if (rule.Type == "number")
                    {
                        var number = double.Parse(bound, System.Globalization.CultureInfo.InvariantCulture);
                        q = q.Where(i => fields.Any(v => v.ItemId == i.Id && v.Filterable && v.Key == key &&
                            (lower ? v.Numeric >= number : v.Numeric <= number)));
                    }
                    else q = q.Where(i => fields.Any(v => v.ItemId == i.Id && v.Filterable && v.Key == key && v.Value != "" &&
                        (lower ? string.Compare(v.Value, bound) >= 0 : string.Compare(v.Value, bound) <= 0)));
                }
                continue;
            }
            if (rule?.Type is "multi" or "list")
            {
                foreach (var choice in expected.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var token = ", " + choice + ", ";
                    q = q.Where(i => fields.Any(v => v.ItemId == i.Id && v.Filterable && v.Key == key &&
                        (", " + v.Value.ToLower() + ", ").Contains(token)));
                }
                continue;
            }
            q = q.Where(i => fields.Any(v => v.ItemId == i.Id && v.Filterable &&
                v.Key == key && v.Value.ToLower() == expected));
        }
        if (!string.IsNullOrEmpty(query.Field) && !string.IsNullOrWhiteSpace(query.FieldValue))
        {
            var value = query.FieldValue.Trim().ToLowerInvariant();
            q = q.Where(i => fields.Any(v => v.ItemId == i.Id && v.Filterable &&
                v.Key == query.Field && v.Value.ToLower() == value));
        }
        if (!string.IsNullOrWhiteSpace(query.Keyword))
        {
            q = q.Match(_db, query.Keyword, user.Id == 0);
        }
        // 能在 SQL 里收窄的条件先收窄，剩下的（题材 JSON、排序的 DateTimeOffset）留到内存。
        if (query.YearFrom is not null) q = q.Where(i => i.Year != null && i.Year >= query.YearFrom);
        if (query.YearTo is not null) q = q.Where(i => i.Year != null && i.Year <= query.YearTo);
        if (query.RatingMin is not null) q = q.Where(i => i.Rating != null && i.Rating >= query.RatingMin);
        if (query.StudioId is not null) q = q.Where(i => i.StudioId == query.StudioId);
        if (query.SeriesId is not null) q = q.Where(i => i.SeriesId == query.SeriesId);
        if (query.PersonId is not null)
        {
            var personId = query.PersonId.Value;
            q = q.Where(i => _db.MediaItemPersons.Any(r => r.ItemId == i.Id && r.PersonId == personId));
        }

        if (query.Years is { Count: > 0 } yearFilter)
            q = q.Where(i => i.Year.HasValue && yearFilter.Contains(i.Year.Value));
        async Task Decorate(List<MediaItem> page)
        {
            foreach(var item in page) { MaskUnauditedArt(_db,item); await MaskGraphMetadataAsync(item,user,ct); }
            if (profile is null || page.Count == 0) return;
            var template = LibraryExtraction.Preferences(profile).Card;
            var keys = rules.Where(r => r.Visible && r.Placement is "card" or "both").Select(r => r.Key).ToArray();
            if (template == "{title}" && keys.Length == 0) return;
            var ids = page.Select(i => i.Id).ToArray();
            var values = await fields.Where(v => ids.Contains(v.ItemId) && keys.Contains(v.Key) && v.Visible)
                .ToDictionaryAsync(v => (v.ItemId, v.Key), v => v.Value, ct);
            foreach (var item in page)
            {
                string Value(string key) => key switch
                {
                    "title" => item.Title, "year" => item.Year?.ToString() ?? "",
                    _ => values.GetValueOrDefault((item.Id, key)) ?? ""
                };
                item.CardTitle = System.Text.RegularExpressions.Regex.Replace(template, @"\{([a-z0-9_]+)\}", m => Value(m.Groups[1].Value));
                if (template == "{title}") item.CardTitle = string.Join(" · ", keys.Select(Value).Prepend(item.Title).Where(v => v.Length > 0));
            }
        }
        if (query.FieldSort is { Length: > 0 } sortKey && rules.Any(r => r.Key == sortKey && r.Sortable))
        {
            var values = fields.Where(v => v.Key == sortKey);
            var joined = from item in q
                         join v in values on item.Id equals v.ItemId into matches
                         from value in matches.DefaultIfEmpty()
                         select new { item, value };
            var orderedFields = joined.OrderBy(x => x.value == null);
            var sortedFields = query.FieldDescending
                ? orderedFields.ThenByDescending(x => x.value.Numeric).ThenByDescending(x => x.value.Value)
                : orderedFields.ThenBy(x => x.value.Numeric).ThenBy(x => x.value.Value);
            var matched = sortedFields.ThenBy(x => x.item.Id).Select(x => x.item);
            var size = Math.Clamp(query.PerPage, 1, 200);
            var skip = (int)Math.Clamp(((long)query.Page - 1) * size, 0, int.MaxValue);
            List<MediaItem> pageRows;
            int count;
            if (query.Genres is { Count: > 0 } || !string.IsNullOrWhiteSpace(query.Genre))
            {
                var rows = (await matched.ToListAsync(ct)).Where(i =>
                    (string.IsNullOrWhiteSpace(query.Genre) || i.HasGenre(query.Genre)) &&
                    (query.Genres is not { Count: > 0 } || query.Genres.Any(i.HasGenre))).ToList();
                count = rows.Count;
                pageRows = rows.Skip(skip).Take(size).ToList();
            }
            else
            {
                count = await q.CountAsync(ct);
                pageRows = await matched.Skip(skip).Take(size).ToListAsync(ct);
            }
            await Decorate(pageRows);
            return Resp<PageResp<MediaItem>>.Ok(new() { Content = pageRows, Total = count });
        }
        if (string.IsNullOrWhiteSpace(query.Genre) && query.Genres is not { Count: > 0 } &&
            query.Sort is "title" or "rating" or "year" or "created" or "updated")
        {
            var size = Math.Clamp(query.PerPage, 1, 200);
            var skip = (int)Math.Clamp(((long)query.Page - 1) * size, 0, int.MaxValue);
            var descending = query.Desc ?? query.Sort != "title";
            var total = await q.CountAsync(ct);
            List<MediaItem> content;
            if (query.Sort is "created" or "updated" && _db.Database.IsSqlite())
            {
                // SQLite 不支持 DateTimeOffset 排序，先只加载键和时间。
                var keys = await q.Select(i => new { i.Id, Stamp = query.Sort == "created" ? i.CreatedAt : i.UpdatedAt }).ToListAsync(ct);
                var ids = (descending ? keys.OrderByDescending(i => i.Stamp) : keys.OrderBy(i => i.Stamp))
                    .ThenBy(i => i.Id).Skip(skip).Take(size).Select(i => i.Id).ToArray();
                var rows = await q.Where(i => ids.Contains(i.Id)).ToDictionaryAsync(i => i.Id, ct);
                content = ids.Where(rows.ContainsKey).Select(id => rows[id]).ToList();
            }
            else
            {
                var sorted = query.Sort switch
                {
                    "rating" => (descending ? q.OrderByDescending(i => i.Rating ?? 0) : q.OrderBy(i => i.Rating ?? 0)).ThenBy(i => i.Title),
                    "year" => (descending ? q.OrderByDescending(i => i.Year ?? 0) : q.OrderBy(i => i.Year ?? 0)).ThenBy(i => i.Title),
                    "created" => descending ? q.OrderByDescending(i => i.CreatedAt) : q.OrderBy(i => i.CreatedAt),
                    "updated" => descending ? q.OrderByDescending(i => i.UpdatedAt) : q.OrderBy(i => i.UpdatedAt),
                    _ => descending ? q.OrderByDescending(i => i.Title) : q.OrderBy(i => i.Title)
                };
                content = await sorted.ThenBy(i => i.Id).Skip(skip).Take(size).ToListAsync(ct);
            }
            await Decorate(content);
            return Resp<PageResp<MediaItem>>.Ok(new() { Content = content, Total = total });
        }
        var items = await q.ToListAsync(ct);
        var visible = items.Where(i => DirectoryWork.IsDirectory(i) && IsPathVisible(user, i.DirectoryPath));
        if (!string.IsNullOrWhiteSpace(query.Genre))
        {
            var genre = query.Genre.Trim();
            visible = visible.Where(i => i.HasGenre(genre));
        }
        // 多选题材 / 年份（筛选条的多选 chips）：OR 语义 —— 命中任一选中项即可。
        if (query.Genres is { Count: > 0 } genres)
            visible = visible.Where(i => genres.Any(i.HasGenre));


        // 「按收藏时间」排序需要用户状态行的时间戳：只有该排序键才多查一次状态表。
        // 未收藏 / 没有状态行的条目不在字典里，由 ApplySort 统一排到已收藏之后。
        var favorited = (query.Sort ?? "").Trim().ToLowerInvariant() == "favorited"
            ? await LoadFavoriteTimesAsync(user.Id, ct)
            : NoFavoriteTimes;

        var ordered = ApplySort(visible, query.Sort, query.Desc, favorited);

        var page = Math.Max(1, query.Page);
        var perPage = Math.Clamp(query.PerPage, 1, 200);
        var all = ordered.ToList();
        var slice = all.Skip((page - 1) * perPage).Take(perPage).ToList();
        await Decorate(slice);
        return Resp<PageResp<MediaItem>>.Ok(new PageResp<MediaItem> { Content = slice, Total = all.Count });
    }

    /// <summary>没有收藏状态行时的空时间表（<c>sort=favorited</c> 之外的排序都复用它）。</summary>
    private static readonly Dictionary<long, DateTimeOffset> NoFavoriteTimes = [];

    /// <summary>
    /// 取当前用户的全部收藏时间（状态行 <c>UpdatedAt</c>）。
    /// 只查 <c>Favorite = true</c> 的行：没有状态行或未收藏的条目查不到，排序时归入"尾部组"。
    /// 不按待排条目 id 过滤 —— 收藏量天然有限，而一个超大媒体库的 id 集合会撑爆 SQL 参数上限。
    /// </summary>
    private async Task<Dictionary<long, DateTimeOffset>> LoadFavoriteTimesAsync(long userId, CancellationToken ct)
    {
        var rows = await _db.UserMediaStates.AsNoTracking()
            .Where(s => s.UserId == userId && s.Favorite)
            .Select(s => new { s.ItemId, s.UpdatedAt })
            .ToListAsync(ct);
        return rows.ToDictionary(r => r.ItemId, r => r.UpdatedAt);
    }

    /// <summary>
    /// 按请求的字段排序。认不出的字段按标题升序。<c>year</c>/<c>rating</c>/<c>created</c>/<c>updated</c>/<c>favorited</c>
    /// 未显式指定方向时默认倒序（年份最新的、评分最高的、最近入库的、最近收藏的都在前），标题默认升序。
    /// <c>favorited</c> 用 <paramref name="favoriteTimes"/> 里的收藏时间，缺项（未收藏 / 无状态行）
    /// 恒排在已收藏之后，尾部组按入库时间倒序 —— 与首页「最近入库」同序，降/升序都一样。
    /// </summary>
    private static IEnumerable<MediaItem> ApplySort(
        IEnumerable<MediaItem> items, string? sort, bool? desc,
        IReadOnlyDictionary<long, DateTimeOffset> favoriteTimes)
    {
        var key = (sort ?? "title").Trim().ToLowerInvariant();
        var descOrder = desc ?? key is "year" or "rating" or "created" or "updated" or "favorited";
        return key switch
        {
            "year" => descOrder
                ? items.OrderByDescending(i => i.Year ?? 0).ThenBy(i => i.Title)
                : items.OrderBy(i => i.Year ?? 0).ThenBy(i => i.Title),
            "rating" => descOrder
                ? items.OrderByDescending(i => i.Rating ?? 0).ThenBy(i => i.Title)
                : items.OrderBy(i => i.Rating ?? 0).ThenBy(i => i.Title),
            "created" => descOrder
                ? items.OrderByDescending(i => i.CreatedAt).ThenBy(i => i.Title)
                : items.OrderBy(i => i.CreatedAt).ThenBy(i => i.Title),
            "updated" => descOrder
                ? items.OrderByDescending(i => i.UpdatedAt).ThenBy(i => i.Title)
                : items.OrderBy(i => i.UpdatedAt).ThenBy(i => i.Title),
            "favorited" => SortByFavoriteTime(items, favoriteTimes, descOrder),
            "title" => descOrder
                ? items.OrderByDescending(i => i.Title, StringComparer.CurrentCulture)
                : items.OrderBy(i => i.Title, StringComparer.CurrentCulture),
            _ => items.OrderBy(i => i.Title, StringComparer.CurrentCulture),
        };
    }

    /// <summary>
    /// <c>sort=favorited</c>：已收藏的按收藏时间（<see cref="UserMediaState.UpdatedAt"/>）排在前，
    /// 未收藏 / 没有状态行的恒排在后面。尾部组与降/升序无关，一律按入库时间倒序，避免
    /// 用户取消收藏后条目在列表里乱跳。
    /// </summary>
    private static IEnumerable<MediaItem> SortByFavoriteTime(
        IEnumerable<MediaItem> items, IReadOnlyDictionary<long, DateTimeOffset> favoriteTimes, bool desc)
    {
        var grouped = items.OrderBy(i => favoriteTimes.ContainsKey(i.Id) ? 0 : 1);
        var ordered = desc
            ? grouped.ThenByDescending(i => favoriteTimes.GetValueOrDefault(i.Id))
            : grouped.ThenBy(i => favoriteTimes.GetValueOrDefault(i.Id));
        return ordered
            .ThenByDescending(i => i.CreatedAt)
            .ThenBy(i => i.Title, StringComparer.CurrentCulture);
    }

    /// <inheritdoc />
    public async Task<Resp<MediaItem>> GetItemAsync(long itemId, User user, CancellationToken ct = default)
    {
        var item = await _db.MediaItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null) return Resp<MediaItem>.Fail("item not found", RespCodes.NotFound);
        // 私有库里的条目对游客按「不存在」处理：403 等于确认这条 id 是真的，
        // 猜 id 的枚举者就能据此把私有库的规模摸出来（与图片端点同一口径）。
        if (!await CanSeeItemAsync(user, item, ct))
            return Resp<MediaItem>.Fail("item not found", RespCodes.NotFound);
        MaskUnauditedArt(_db,item);
        await MaskGraphMetadataAsync(item,user,ct);
        return Resp<MediaItem>.Ok(item);
    }

    // Presentation hints only: authorized bytes still require independent
    // source/ACL evidence. Mask raw artwork paths and leave legacy DTOs unchanged.
    internal static void MaskUnauditedArt(OpenListDbContext db,MediaItem item)
    {
        if(!db.FilterContentDisplay||!db.ContentProtectedLibraries.Contains(item.LibraryId))return;
        item.PosterAvailable=db.ContentPosterEvidence.ContainsKey(item.Id);
        item.BackdropAvailable=db.ContentBackdropEvidence.ContainsKey(item.Id);
        item.ContentProtected=true;
        item.PublishedSubtitlesAvailable=db.ContentSubtitleItems.Contains(item.Id);
        item.PublishedDanmakuAvailable=db.ContentDanmakuItems.Contains(item.Id);
        item.PosterPath=null;item.BackdropPath=null;
    }

    /// <inheritdoc />
    public async Task<Resp<List<MediaFile>>> ListItemFilesAsync(long itemId, User user, CancellationToken ct = default)
    {
        var item = await _db.MediaItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null) return Resp<List<MediaFile>>.Fail("item not found", RespCodes.NotFound);
        // 文件清单带的是真实 VFS 路径，比元数据更敏感：私有库对游客同样按「不存在」处理。
        if (!await CanSeeItemAsync(user, item, ct))
            return Resp<List<MediaFile>>.Fail("item not found", RespCodes.NotFound);

        var files = await _db.MediaFiles.AsNoTracking()
            .Where(f => f.ItemId == itemId && f.Availability != MediaAvailability.Missing)
            .OrderBy(f => f.Path)
            .ToListAsync(ct);
        if (item.AdditionalReadOnly)
            files = await LibraryRootDraftEndpoints.CanonicalFilesAsync(item, files, user.Id, _db, _mounts, ct);
        else
        {
            var readable = await MediaRootReadScope.CaptureAsync(_db, _mounts, ct);
            if (!readable.AllowsOwnedMetadata(item.LibraryId, item.DirectoryPath))
                return Resp<List<MediaFile>>.Fail("item not found", RespCodes.NotFound);
            files = files.Where(f => readable.AllowsOwnedFile(item.LibraryId, f.Path)).ToList();
        }
        // All old, graph and explicitly canonical paths use a fresh exact-key
        // lookup. Missing or malformed key evidence cannot be a consumer grant.
        var landingPaths=await PluginLandingQuarantine.AllowedReadPathsAsync(_db,_mounts,files.Select(f=>f.Path),ct);
        if(landingPaths==null)return Resp<List<MediaFile>>.Fail("file visibility unavailable",404);
        files=files.Where(f=>landingPaths.Contains(f.Path)).ToList();
        if(GraphConsumerEnabled && await GraphAccess.IsManagedAsync(item.Id,ct))
        {
            var allowed=await GraphAccess.ReadSourcesAsync(user,item.Id,GraphLibraryId,ct);
            files=files.Where(f=>allowed.ContainsKey(f.Id)).ToList();
            var unitIds=allowed.Values.Distinct().ToArray();
            var units=await _db.Set<MediaPlaybackUnit>().AsNoTracking().Where(u=>unitIds.Contains(u.Id)).ToDictionaryAsync(u=>u.Id,ct);
            foreach(var file in files)
            {
                var unit=units[allowed[file.Id]]; file.UnitId=unit.Id;file.VersionLabel=unit.VersionLabel;
                file.Season=unit.Season;file.Episode=unit.Episode;file.Segment=unit.Segment;
            }
        }
        if (item.TypeBeforeGrouping.HasValue)
        {
            foreach (var file in files) if(file.UnitId==null)SeriesFolders.Identify(file, item.DirectoryPath);
            files = SeriesFolders.Ordered(files);
        }
        if(_db.FilterContentDisplay && _db.ContentProtectedLibraries.Contains(item.LibraryId))
            foreach(var file in files)
            {
                file.PublishedSpriteAvailable=_db.ContentSpriteEvidence.ContainsKey(file.Id);
                file.PublishedTransportAvailable=_db.ContentTransportEvidence.ContainsKey(file.Id);
                file.PublishedTranscodeAvailable=_db.ContentTranscodeFiles.Contains(file.Id);
                file.PublishedHlsAvailable=_db.ContentHlsFiles.Contains(file.Id);
            }
        return Resp<List<MediaFile>>.Ok(files);
    }

    /// <inheritdoc />
    public async Task<Resp<MediaFile>> SetFileScrapeEnabledAsync(
        long itemId, long fileId, bool enabled, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<MediaFile>.Fail("permission denied", 403);
        var item = await _db.MediaItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null) return Resp<MediaFile>.Fail("item not found", RespCodes.NotFound);
        if (!await CanSeeItemAsync(user, item, ct))
            return Resp<MediaFile>.Fail("item not found", RespCodes.NotFound);

        // 必须同时校验 file.Id 与 itemId：只按文件 id 查会让任意条目 id 命中别人的文件。
        var file = await _db.MediaFiles.FirstOrDefaultAsync(f => f.Id == fileId && f.ItemId == itemId, ct);
        if (file is null) return Resp<MediaFile>.Fail("file not found", RespCodes.NotFound);

        file.ScrapeEnabled = enabled;
        await _db.SaveChangesAsync(ct);
        return Resp<MediaFile>.Ok(file);
    }

    /// <summary>
    /// 库可见性：**私有库只对已登录用户开放**，其余（单用户产品下就是「所有已登录用户」）全部可见。
    /// <para>
    /// 判定放在服务层而不是端点过滤器里，是因为所有读路径（条目列表、首页聚合、facets、人物 /
    /// 片商 / 系列、统计）最后都会汇到 <see cref="ListAsync"/> —— 在这一处收口，游客不可能
    /// 从任何一条聚合口径里看到私有库的影子（例如「题材计数里多出 12 条私有条目」）。
    /// </para>
    /// </summary>
    public bool CanSeeLibrary(User user, MediaLibrary library) => (!library.Private || user.Id != 0) &&
        (!GraphConsumerEnabled || !_db.Set<MediaLibraryItemLink>().Any(x=>x.LibraryId==library.Id) ||
            _db.Set<MediaGraphConsumerGrant>().Any(g=>g.UserId==user.Id&&g.LibraryId==library.Id&&g.ItemId==0&&g.UnitId==Guid.Empty&&g.FileId==0&&g.Allowed)) &&
        (!_db.FilterContentDisplay||!_db.ContentProtectedLibraries.Contains(library.Id)||_db.ContentReadableLibraries.Contains(library.Id));

    /// <summary>判断条目路径是否在用户根目录范围内（单用户产品下恒可见）。</summary>
    public bool CanSeeItem(User user, MediaItem item) =>
        DirectoryWork.IsDirectory(item) &&
        (!GraphConsumerEnabled||!_db.Set<MediaWorkOwnership>().Any(x=>x.ItemId==item.Id)) &&
        (!_db.FilterContentDisplay||!_db.ContentProtectedLibraries.Contains(item.LibraryId)||_db.ContentReadableItems.Contains(item.Id)) &&
        (item.AdditionalReadOnly
            ? user.Id > 0 && user.Id == _db.ReadableAdditionalOwnerId && _db.FilterMediaDisplay &&
                item.SourceRootGeneration is string generation && _db.ReadableAdditionalGenerations.Contains(generation)
            : IsPathVisible(user,item.DirectoryPath));

    /// <summary>
    /// 条目级可见性：库可见性与路径可见性都要满足。
    /// <para>
    /// 单条 / 文件清单 / 海报这些接口拿到的只有 <c>item.LibraryId</c>，必须先回到库上问一句
    /// —— 否则一个私有库里的条目 id 被猜到（或从旧收藏、旧分享链接里留下）就能绕开列表
    /// 直接读元数据与文件路径。
    /// </para>
    /// </summary>
    public async Task<bool> CanSeeItemAsync(User user, MediaItem item, CancellationToken ct = default)
    {
        // A pathless origin has no legacy directory, root, or graph grant.
        // Do not substitute library.Path or rely on the current path-visible stub.
        if(!DirectoryWork.IsDirectory(item)) return false;
        if(GraphConsumerEnabled && await GraphAccess.IsManagedAsync(item.Id,ct))
            return (await GraphAccess.VisibleMembershipsAsync(user,item.Id,GraphLibraryId,ct)).Length>0;
        if (_db.FilterContentDisplay && _db.ContentProtectedLibraries.Contains(item.LibraryId) &&
            !_db.ContentReadableItems.Contains(item.Id)) return false;
        if (item.AdditionalReadOnly) return await LibraryRootDraftEndpoints.CanReadCanonicalItemAsync(item, user.Id, _db, _mounts, ct);
        if (!IsPathVisible(user, item.DirectoryPath)) return false;
        if (_db.FilterMediaDisplay)
        {
            var readable = await MediaRootReadScope.CaptureAsync(_db, _mounts, ct);
            if (!readable.AllowsOwnedMetadata(item.LibraryId, item.DirectoryPath)) return false;
        }
        // 已登录用户不需要再查库：CanSeeLibrary 对登录态恒真，省掉一次往返。
        if (user.Id != 0) return true;
        var lib = await _db.MediaLibraries.AsNoTracking().FirstOrDefaultAsync(l => l.Id == item.LibraryId, ct);
        return lib is not null && CanSeeLibrary(user, lib);
    }

    /// <summary>判断条目路径是否在用户根目录范围内（单用户产品下恒可见）。</summary>
    internal static bool IsPathVisible(User user, string path) => true;

    /// <summary>判断 <paramref name="path"/> 是否等于 <paramref name="basePath"/> 或位于其下。</summary>
    internal static bool IsUnder(string path, string basePath)
    {
        if (basePath == "/") return true;
        if (path == basePath) return true;
        return path.StartsWith(basePath + "/", StringComparison.Ordinal);
    }

    /// <summary>标准化虚拟路径：补前导斜杠、去尾斜杠、折叠重复斜杠。</summary>
    internal static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        var p = path.Trim().Replace('\\', '/');
        while (p.Contains("//", StringComparison.Ordinal)) p = p.Replace("//", "/", StringComparison.Ordinal);
        if (!p.StartsWith('/')) p = "/" + p;
        if (p.Length > 1) p = p.TrimEnd('/');
        return p.Length == 0 ? "/" : p;
    }
}
