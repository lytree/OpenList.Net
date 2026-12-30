using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Vfs;

namespace OpenList.Media.Services;

/// <summary>
/// 媒体库数据清理：孤儿条目、重复文件、单条删除与回收站。
/// <para>
/// **所有写操作都幂等**：id 不存在、库不可见、文件早已消失，一律跳过而不是报错 ——
/// 清理页天然是「预览 → 停一会 → 执行」，中间很可能有一次扫描把行顺手清掉了，
/// 这时候回 404 只会让用户看到一个莫名其妙的失败。真正的失败（文件删不掉、
/// 磁盘只读）才返回错误，并且**保留对应的数据库行**，避免出现「文件还在、记录没了」。
/// </para>
/// <para>
/// 文件操作统一走 <see cref="IFileSystemService"/> + 内部系统身份（<see cref="User.System"/>）：
/// 清理是后台语义，不该被当前请求用户的 BasePath 或密码目录规则挡住。
/// 是否碰文件由调用方决定：孤儿只删行；重复 / 单条删除才按所属库的
/// <see cref="MediaLibrary.TrashDirectory"/> 决定「移进回收站」还是「直接删」。
/// </para>
/// </summary>
public sealed partial class MediaCleanupService : IMediaCleanupService
{
    /// <summary>文件操作使用的内部身份（<see cref="User.IsAdmin"/> 对负数 id 为真，可绕过路径过滤）。</summary>
    private static readonly User CleanerUser = User.System("media-cleanup");

    /// <summary>一次请求最多确认多少组候选（按体积倒序取）。防止几十万文件时把请求拖住。</summary>
    private const int MaxDuplicateGroups = 200;

    /// <summary>一次请求最多算多少个文件的哈希。</summary>
    private const int MaxCandidateFiles = 2000;

    private readonly OpenListDbContext _db;
    private readonly IMediaLibraryService _libraries;
    private readonly MountService _mount;
    private readonly IFileSystemService _fs;
    private readonly ILogger<MediaCleanupService> _logger;
    private readonly IOperationMaintenanceGate? _maintenance;

    /// <summary>创建清理服务。</summary>
    /// <param name="db">EF Core 上下文。</param>
    /// <param name="libraries">库服务，只借用它的可见性判定。</param>
    /// <param name="mount">挂载根，用于存在性判断与哈希前缀读取。</param>
    /// <param name="fs">文件系统服务，用于删除 / 移动 / 建目录。</param>
    /// <param name="logger">可选日志。</param>
    public MediaCleanupService(
        OpenListDbContext db,
        IMediaLibraryService libraries,
        MountService mount,
        IFileSystemService fs,
        ILogger<MediaCleanupService>? logger = null,
        IOperationMaintenanceGate? maintenance = null)
    {
        _db = db;
        _libraries = libraries;
        _mount = mount;
        _fs = fs;
        _logger = logger ?? NullLogger<MediaCleanupService>.Instance;
        _maintenance = maintenance;
    }

    // ------------------------------------------------------------------
    // 孤儿条目
    // ------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<Resp<List<OrphanItem>>> ListOrphansAsync(long libraryId, User user, CancellationToken ct = default)
    {
        var (libs, error) = await ResolveLibrariesAsync(libraryId, user, ct);
        if (error != RespCodes.Ok) return Resp<List<OrphanItem>>.Fail("library not found", error);
        if (libs.Count == 0) return Resp<List<OrphanItem>>.Ok([]);

        var libIds = libs.Select(l => l.Id).ToList();
        var libNames = libs.ToDictionary(l => l.Id, l => l.Name);
        var items = await _db.MediaItems.AsNoTracking()
            .Where(i => libIds.Contains(i.LibraryId))
            .ToListAsync(ct);
        if (items.Count == 0) return Resp<List<OrphanItem>>.Ok([]);

        // 旧清理入口只返回「整条目可清理」（文件确认缺失、无个人/人工数据、来源可证明为自动）。
        // 受保护与来源不明的记录不在此列出，改由待确认/确认流程处理。
        // 库根不可访问（离线/未挂载）时无法确认缺失，按来源不可读保守处理，不进入清理清单。
        var libById = libs.ToDictionary(l => l.Id);
        var roots = await MediaActiveRootResolver.CaptureAsync(_db, ct);
        var itemIds = items.Select(i => i.Id).ToList();
        var files = await _db.MediaFiles.AsNoTracking()
            .Where(f => itemIds.Contains(f.ItemId))
            .Select(f => new { f.ItemId, f.Path })
            .ToListAsync(ct);
        var pathsByItem = files.ToLookup(f => f.ItemId);
        items.RemoveAll(i => !roots.OwnsForMutation(i.LibraryId, i.DirectoryPath) ||
            pathsByItem[i.Id].Any(f => !roots.OwnsForMutation(i.LibraryId, f.Path)));
        var verdicts = await MediaRetentionPolicy.EvaluateAsync(_db, items, FileExists,
            item => libById.TryGetValue(item.LibraryId, out var lib) && SourceRootExists(lib.Path), ct);
        var filesByItem = files.GroupBy(f => f.ItemId).ToDictionary(g => g.Key, g => g.Count());

        var orphans = new List<OrphanItem>();
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            if (!verdicts.TryGetValue(item.Id, out var verdict)
                || verdict.Disposition != MediaRetentionDisposition.Eligible) continue;

            orphans.Add(new OrphanItem
            {
                ItemId = item.Id,
                Title = item.Title,
                DirectoryPath = item.DirectoryPath,
                LibraryId = item.LibraryId,
                LibraryName = libNames.GetValueOrDefault(item.LibraryId, string.Empty),
                MissingFiles = filesByItem.GetValueOrDefault(item.Id),
            });
        }

        var ordered = orphans
            .OrderBy(o => o.LibraryId)
            .ThenBy(o => o.Title, StringComparer.CurrentCulture)
            .ToList();
        return Resp<List<OrphanItem>>.Ok(ordered);
    }

    /// <inheritdoc />
    public async Task<Resp> DeleteOrphansAsync(IReadOnlyList<long> itemIds, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp.Fail("permission denied", RespCodes.Forbidden);

        // 幂等入口：去重、丢弃非法 id，空集合直接成功（预览页可能一个都没勾）。
        var ids = itemIds.Where(id => id > 0).Distinct().ToList();
        if (ids.Count == 0) return Resp.Ok();

        using var maintenance = _maintenance?.TryEnterBackgroundOperation();
        if (_maintenance is not null && maintenance is null) return Resp.Fail("maintenance", RespCodes.Conflict);
        using var rootLease = MediaRootOwnershipLease.TryRead(_db);
        if (rootLease is null) return Resp.Fail("library roots busy", RespCodes.Conflict);
        var libraryIds = await _db.MediaItems.AsNoTracking().Where(i => ids.Contains(i.Id))
            .Select(i => i.LibraryId).Distinct().ToListAsync(ct);
        using var libraryLeases = MediaLibraryLeaseSet.TryAcquire(_db, libraryIds);
        if (libraryLeases is null) return Resp.Fail("library busy", RespCodes.Conflict);
        var roots = await MediaActiveRootResolver.CaptureAsync(_db, ct);
        var libs = await _db.MediaLibraries.AsNoTracking().ToListAsync(ct);
        var byLib = libs.ToDictionary(l => l.Id);
        var items = await _db.MediaItems.Where(i => ids.Contains(i.Id)).ToListAsync(ct);
        var visible = items
            .Where(i => byLib.TryGetValue(i.LibraryId, out var lib) && _libraries.CanSeeLibrary(user, lib))
            .ToList();
        if (visible.Count == 0) return Resp.Ok();
        if (visible.Any(i => !libraryIds.Contains(i.LibraryId))) return Resp.Fail("library changed", RespCodes.Conflict);
        if (!await ItemsOwnedAsync(visible, roots, ct))
            return Resp.Fail("root_conflict; refresh and retry", RespCodes.Conflict);

        // 旧接口的响应无法表达逐项跳过：提交前逐项重查，只要任一条不再符合
        // 「整条目可清理」（文件恢复、新增收藏/人工资料、来源不明或来源不可读等），就整批拒绝且不写入，
        // 提示刷新后重试 —— 避免按过期列表误删刚刚受保护的记录。
        var verdicts = await MediaRetentionPolicy.EvaluateAsync(_db, visible, FileExists,
            item => byLib.TryGetValue(item.LibraryId, out var lib) && SourceRootExists(lib.Path), ct);
        var rejected = visible
            .Where(i => verdicts[i.Id].Disposition != MediaRetentionDisposition.Eligible)
            .ToList();
        if (rejected.Count > 0)
        {
            var detail = string.Join("; ", rejected.Select(i =>
            {
                var verdict = verdicts[i.Id];
                return $"item {i.Id}: {verdict.Disposition.ToString().ToLowerInvariant()} ({string.Join(",", verdict.Reasons)})";
            }));
            return Resp.Fail($"orphan cleanup rejected: {detail}; refresh and retry", RespCodes.Conflict);
        }

        // 清理确认时再次核对来源挂载：库根范围内任一已启用配置挂载未处于有效挂载状态时，
        // 无法证明「文件确实不存在」，整批拒绝且不写入。
        // A legacy scan or an old mount epoch cannot prove that files are still absent.
        var bindings = new Dictionary<long, (string Json, string Run)>();
        foreach (var id in visible.Select(i => i.LibraryId).Distinct())
        {
            var scope = _mount.CaptureScope(byLib[id].Path, await MountsAsync(ct));
            if (scope.State != MountScopeStates.Ok)
                return Resp.Fail($"orphan cleanup rejected: source_unavailable ({scope.State}: {scope.FailurePath}); refresh and retry",
                    RespCodes.Conflict);
            var binding = await MediaRootOperationBinding.CaptureAsync(_db, _mount, id, false, [], ct);
            var latest = await _db.MediaScanLogs.AsNoTracking().Where(l => l.LibraryId == id)
                .OrderByDescending(l => l.Id).FirstOrDefaultAsync(ct);
            if (binding == null || !binding.HasScanProof(latest))
                return Resp.Fail("orphan cleanup rejected: source_unavailable or root_proof_missing; refresh and retry",
                    RespCodes.Conflict);
            bindings[id] = (binding.Encode(), latest!.RunId!);
        }
        foreach (var (id, binding) in bindings)
        {
            var selectedItems = visible.Where(i => i.LibraryId == id).Select(i => i.Id).ToArray();
            var paths = await _db.MediaFiles.AsNoTracking().Where(f => selectedItems.Contains(f.ItemId))
                .Select(f => f.Path).ToArrayAsync(ct);
            var latest = await _db.MediaScanLogs.AsNoTracking().Where(l => l.LibraryId == id)
                .OrderByDescending(l => l.Id).FirstOrDefaultAsync(ct);
            if (latest?.RunId != binding.Run ||
                !await MediaRootOperationBinding.MatchesAsync(_db, _mount, id, binding.Json, false, paths, ct) ||
                paths.Any(FileExists))
                return Resp.Fail("orphan cleanup rejected: root_conflict or restored file; refresh and retry", RespCodes.Conflict);
        }
        await DeleteItemRowsAsync(visible, ct);
        return Resp.Ok();
    }

    // ------------------------------------------------------------------
    // 重复文件
    // ------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<Resp<List<DuplicateGroup>>> ListDuplicatesAsync(long libraryId, User user, CancellationToken ct = default)
    {
        var (libs, error) = await ResolveLibrariesAsync(libraryId, user, ct);
        if (error != RespCodes.Ok) return Resp<List<DuplicateGroup>>.Fail("library not found", error);
        if (libs.Count == 0) return Resp<List<DuplicateGroup>>.Ok([]);

        var libIds = libs.Select(l => l.Id).ToList();
        // 疑似重复只查数据库，不打开挂载上的任何文件。
        var rows = await (
            from f in _db.MediaFiles.AsNoTracking()
            join i in _db.MediaItems.AsNoTracking() on f.ItemId equals i.Id
            where libIds.Contains(i.LibraryId) && f.Size > 0
            select new CandidateRow
            {
                FileId = f.Id,
                ItemId = i.Id,
                LibraryId = i.LibraryId,
                Title = i.Title,
                DirectoryPath = i.DirectoryPath,
                FilePath = f.Path,
                Size = f.Size,
                DurationSeconds = f.DurationSeconds,
                Resolution = f.Resolution,
            }).ToListAsync(ct);
        if (rows.Count < 2) return Resp<List<DuplicateGroup>>.Ok([]);

        var roots = await MediaActiveRootResolver.CaptureAsync(_db, ct);
        var reviewed = 0;
        var groups = new List<DuplicateGroup>();
        var candidates = rows
            .GroupBy(r => (r.Size, r.DurationSeconds))
            .Where(g => g.Count() > 1)
            .OrderByDescending(g => g.Key.Size)
            .Take(MaxDuplicateGroups);

        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (reviewed >= MaxCandidateFiles) break;

            var bucket = candidate.Take(MaxCandidateFiles - reviewed).ToList();
            reviewed += bucket.Count;
            if (bucket.Count > 1)
            {
                var items = bucket
                    .Select(first =>
                    {
                        return new DuplicateItem
                        {
                            FileId = first.FileId,
                            LocalCandidate = roots.OwnsForMutation(first.LibraryId, first.FilePath) && LocalCandidate(first.FilePath),
                            ItemId = first.ItemId,
                            Title = first.Title,
                            DirectoryPath = first.DirectoryPath,
                            LibraryId = first.LibraryId,
                            FilePath = first.FilePath,
                            DurationSeconds = first.DurationSeconds,
                            Resolution = first.Resolution,
                        };
                    })
                    .OrderBy(i => i.Title, StringComparer.CurrentCulture)
                    .ToList();

                groups.Add(new DuplicateGroup
                {
                    SizeBytes = bucket[0].Size,
                    Count = bucket.Count,
                    Items = items,
                });
            }
        }

        var ordered = groups
            .OrderByDescending(g => g.SizeBytes)
            .ThenBy(g => g.Items.Count > 0 ? g.Items[0].Title : string.Empty, StringComparer.CurrentCulture)
            .ToList();
        return Resp<List<DuplicateGroup>>.Ok(ordered);
    }

    /// <inheritdoc />
    public Task<Resp> DeleteDuplicatesAsync(IReadOnlyList<long> itemIds, User user, CancellationToken ct = default)
        => Task.FromResult(user.IsAdmin()
            ? Resp.Fail("File-level verification required. Item deletion is disabled.", RespCodes.Conflict)
            : Resp.Fail("permission denied", RespCodes.Forbidden));

    // ------------------------------------------------------------------
    // 单条删除 / 回收站
    // ------------------------------------------------------------------

    /// <inheritdoc />
    public Task<Resp> DeleteItemAsync(long itemId, bool deleteFiles, User user, CancellationToken ct = default)
        => DeleteItemsCoreAsync([itemId], deleteFiles, user, ct);

    /// <inheritdoc />
    public async Task<Resp> EmptyTrashAsync(long libraryId, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp.Fail("permission denied", RespCodes.Forbidden);

        using var maintenance = _maintenance?.TryEnterBackgroundOperation();
        if (_maintenance is not null && maintenance is null) return Resp.Fail("maintenance", RespCodes.Conflict);
        using var rootLease = MediaRootOwnershipLease.TryWrite(_db);
        if (rootLease is null) return Resp.Fail("library roots busy", RespCodes.Conflict);
        using var libraryLease = MediaLibraryLease.TryAcquire(_db, libraryId);
        if (libraryLease is null) return Resp.Fail("library busy", RespCodes.Conflict);
        var lib = await _db.MediaLibraries.AsNoTracking().FirstOrDefaultAsync(l => l.Id == libraryId, ct);
        if (lib is null || !_libraries.CanSeeLibrary(user, lib))
            return Resp.Fail("library not found", RespCodes.NotFound);

        if (string.IsNullOrWhiteSpace(lib.TrashDirectory))
            return Resp.Fail("trash directory not configured", RespCodes.BadRequest);

        var trash = lib.TrashDirectory;
        var activeRoots = await MediaActiveRootResolver.CaptureAsync(_db, ct);
        // 防御：禁止与任何有效媒体根或挂载点相交。
        if (!await MediaRootOperationGuard.TrashSafeAsync(_db, _mount, activeRoots, trash, ct))
            return Resp.Fail("trash directory must not be the storage root", RespCodes.BadRequest);

        var otherTrash = await _db.MediaLibraries.AsNoTracking().Where(l => l.Id != libraryId && l.TrashDirectory != null && l.TrashDirectory != "" && l.TrashDirectory != "/")
            .Select(l => l.TrashDirectory!).ToListAsync(ct);
        if (otherTrash.Any(p => MediaActiveRootResolver.ContainsIgnoringCase(trash, p) ||
            MediaActiveRootResolver.ContainsIgnoringCase(p, trash)))
            return Resp.Fail("shared or overlapping trash directory; review each library separately", RespCodes.Conflict);
        var binding = await MediaRootOperationBinding.CaptureAsync(_db, _mount, libraryId, true, [], ct);
        if (binding == null) return Resp.Fail("source_unavailable", RespCodes.Conflict);
        var bindingJson = binding.Encode();
        async Task<bool> StillBound()
        {
            var others = await _db.MediaLibraries.AsNoTracking().Where(l => l.Id != libraryId && l.TrashDirectory != null && l.TrashDirectory != "" && l.TrashDirectory != "/")
                .Select(l => l.TrashDirectory!).ToListAsync(CancellationToken.None);
            return !others.Any(p => MediaActiveRootResolver.ContainsIgnoringCase(trash, p) ||
                    MediaActiveRootResolver.ContainsIgnoringCase(p, trash)) &&
                await MediaRootOperationBinding.MatchesAsync(_db, _mount, libraryId, bindingJson, true, [], CancellationToken.None);
        }
        var trashScope = _mount.CaptureScope(trash, await MountsAsync(ct));
        if (trashScope.State != MountScopeStates.Ok)
            return Resp.Fail("source_unavailable", RespCodes.Conflict);
        var upath = new UPath(trash);
        if (!_mount.Root.DirectoryExists(upath)) return Resp.Ok(); // 已经空了，幂等

        var children = _mount.Root.EnumeratePaths(upath).Select(p => p.ToString()).ToList();
        if (children.Any(p => !MediaScanRootPlan.IsCanonicalPath(p) || p == trash ||
            !MediaRootPath.Contains(trash, p)))
            return Resp.Fail("unsafe trash entry", RespCodes.Conflict);
        if (children.Count == 0) return Resp.Ok();
        if (!await StillBound() || _mount.ValidateScope(trashScope, await MountsAsync(ct)).State != MountScopeStates.Ok ||
            !await MediaRootOperationGuard.TrashSafeAsync(_db, _mount, activeRoots, trash, ct))
            return Resp.Fail("source_unavailable", RespCodes.Conflict);

        var resp = await _fs.RemoveAsync(children, CleanerUser, ct);
        if (!await StillBound()) return Resp.Fail("root_conflict; trash cleanup outcome requires manual verification", RespCodes.Conflict);
        return resp.Code == RespCodes.Ok
            ? Resp.Ok()
            : Resp.Fail($"trash cleanup failed: {resp.Message}", resp.Code);
    }

    /// <inheritdoc />
    public async Task<int> PurgeTrashAsync(int retentionDays, CancellationToken ct = default)
    {
        if (retentionDays <= 0) return 0;
        using var maintenance = _maintenance?.TryEnterBackgroundOperation();
        if (_maintenance is not null && maintenance is null) return 0;
        using var rootLease = MediaRootOwnershipLease.TryWrite(_db);
        if (rootLease is null) return 0;
        var activeRoots = await MediaActiveRootResolver.CaptureAsync(_db, ct);

        var configured = await _db.MediaLibraries.AsNoTracking()
            .Where(l => l.TrashDirectory != null && l.TrashDirectory != "" && l.TrashDirectory != "/")
            .Select(l => new { l.Id, Path = l.TrashDirectory! })
            .ToListAsync(ct);

        // 多个库可能共用同一个回收站目录；按规整后的路径去重，避免同一批文件被删两次。
        var roots = new Dictionary<string, List<(long Id, string Json)>>(StringComparer.Ordinal);
        foreach (var group in configured.GroupBy(l => l.Path, StringComparer.Ordinal))
        {
            var dir = group.Key;
            if (string.IsNullOrWhiteSpace(dir) || configured.Any(l => l.Path != dir &&
                (MediaActiveRootResolver.ContainsIgnoringCase(dir, l.Path) ||
                    MediaActiveRootResolver.ContainsIgnoringCase(l.Path, dir)))) continue;
            if (!await MediaRootOperationGuard.TrashSafeAsync(_db, _mount, activeRoots, dir, ct)) continue;
            var owners = new List<(long Id, string Json)>();
            foreach (var owner in group)
            {
                var binding = await MediaRootOperationBinding.CaptureAsync(_db, _mount, owner.Id, true, [], ct);
                if (binding == null) break;
                owners.Add((owner.Id, binding.Encode()));
            }
            if (owners.Count == group.Count()) roots.Add(dir, owners);
        }
        if (roots.Count == 0) return 0;

        var cutoff = DateTime.UtcNow.AddDays(-retentionDays);
        static DateTime ToUtc(DateTime value) => value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            // 驱动返回的 Unspecified 时间按本地时间解释（与 Local 驱动一致）。
            _ => DateTime.SpecifyKind(value, DateTimeKind.Local).ToUniversalTime(),
        };

        var removed = 0;
        foreach (var (root, owners) in roots)
        {
            ct.ThrowIfCancellationRequested();
            async Task<bool> StillBound()
            {
                var current = await _db.MediaLibraries.AsNoTracking().Where(l => l.TrashDirectory != null && l.TrashDirectory != "" && l.TrashDirectory != "/")
                    .Select(l => new { l.Id, Path = l.TrashDirectory! }).ToListAsync(ct);
                if (current.Any(l => l.Path != root &&
                    (MediaActiveRootResolver.ContainsIgnoringCase(root, l.Path) ||
                        MediaActiveRootResolver.ContainsIgnoringCase(l.Path, root))) ||
                    !current.Where(l => l.Path == root).Select(l => l.Id).Order().SequenceEqual(owners.Select(o => o.Id).Order()))
                    return false;
                foreach (var owner in owners)
                    if (!await MediaRootOperationBinding.MatchesAsync(_db, _mount, owner.Id, owner.Json, true, [], ct))
                        return false;
                return true;
            }
            var trashScope = _mount.CaptureScope(root, await MountsAsync(ct));
            if (trashScope.State != MountScopeStates.Ok) continue;
            var upath = new UPath(root);
            if (!_mount.Root.DirectoryExists(upath)) continue;

            // 逐层枚举而不是一次递归：MountFileSystem 的递归枚举会把子路径拍平成
            // 「当前目录 + 文件名」，跨目录时拿到的路径并不存在（旧实现因此在这里静默失败）。
            // 按目录栈遍历一次拿到「文件 + 目录」，远程驱动也只多几次 list。
            var expired = new List<UPath>();
            var directories = new List<UPath>();
            var stack = new Stack<UPath>();
            stack.Push(upath);
            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var dir = stack.Pop();
                List<FileSystemItem> children;
                try
                {
                    children = _mount.Root.EnumerateItems(dir, SearchDepth.TopDirectoryOnly).ToList();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "failed to enumerate trash directory {Dir}", dir);
                    continue;
                }

                foreach (var item in children)
                {
                    var candidate = item.Path.ToString();
                    if (!MediaScanRootPlan.IsCanonicalPath(candidate) || candidate == root ||
                        !MediaRootPath.Contains(root, candidate) || candidate == dir.ToString() ||
                        !MediaRootPath.Contains(dir.ToString(), candidate)) continue;
                    if (item.IsDirectory)
                    {
                        directories.Add(item.Path);
                        stack.Push(item.Path);
                    }
                    else if (ToUtc(item.LastWriteTime) < cutoff)
                    {
                        expired.Add(item.Path);
                    }
                }
            }

            // 分批删除：一次几千个路径会让远程驱动超时，且部分失败时前面几批已经生效。
            foreach (var chunk in expired.Chunk(200))
            {
                if (!await StillBound() || _mount.ValidateScope(trashScope, await MountsAsync(ct)).State != MountScopeStates.Ok ||
                    !await MediaRootOperationGuard.TrashSafeAsync(_db, _mount, activeRoots, root, ct)) break;
                var resp = await _fs.RemoveAsync(
                    chunk.Select(path => path.ToString()).ToList(), CleanerUser, ct);
                if (resp.Code != RespCodes.Ok)
                {
                    _logger.LogWarning(
                        "trash purge removed {Removed}/{Total} files under {Trash}: {Message}",
                        removed, expired.Count, root, resp.Message);
                    continue;
                }
                if (!await StillBound()) break;
                removed += chunk.Length;
            }

            // 文件删完后，回收站里的空目录也该走 —— 否则「已过期」的目录结构会一直留着。
            // 由深到浅移除：先清叶子，父目录才可能变空。
            foreach (var dir in directories.OrderByDescending(path => path.ToString().Length))
            {
                if (!await StillBound() || _mount.ValidateScope(trashScope, await MountsAsync(ct)).State != MountScopeStates.Ok ||
                    !await MediaRootOperationGuard.TrashSafeAsync(_db, _mount, activeRoots, root, ct)) break;
                try
                {
                    await _fs.RemoveEmptyDirectoryAsync(dir.ToString(), CleanerUser, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "failed to remove empty trash directory {Dir}", dir);
                }
            }
        }

        return removed;
    }

    // ------------------------------------------------------------------
    // 内部实现
    // ------------------------------------------------------------------

    /// <summary>
    /// 解析「要扫描/操作的库集合」：<paramref name="libraryId"/> 为 0 表示全部可见库；
    /// 指定了不存在或不可见的库时返回 404（与媒体门面同口径，不泄露私有库存在性）。
    /// </summary>
    private async Task<(List<MediaLibrary> Libraries, int ErrorCode)> ResolveLibrariesAsync(
        long libraryId, User user, CancellationToken ct)
    {
        if (libraryId > 0)
        {
            var lib = await _db.MediaLibraries.AsNoTracking().FirstOrDefaultAsync(l => l.Id == libraryId, ct);
            if (lib is null || !_libraries.CanSeeLibrary(user, lib))
                return ([], RespCodes.NotFound);
            return ([lib], RespCodes.Ok);
        }

        var all = await _db.MediaLibraries.AsNoTracking().OrderBy(l => l.Id).ToListAsync(ct);
        return (all.Where(l => _libraries.CanSeeLibrary(user, l)).ToList(), RespCodes.Ok);
    }

    /// <summary>
    /// 批量删除条目（数据库行 + 可选文件）。这是三条删除入口的共同实现：
    /// 孤儿（不碰文件）、重复（碰文件）、单条（由参数决定）。
    /// </summary>
    private async Task<Resp> DeleteItemsCoreAsync(
        IReadOnlyList<long> itemIds, bool deleteFiles, User user, CancellationToken ct)
    {
        if (!user.IsAdmin()) return Resp.Fail("permission denied", RespCodes.Forbidden);

        // 幂等入口：去重、丢弃非法 id，空集合直接成功（预览页可能一个都没勾）。
        var ids = itemIds.Where(id => id > 0).Distinct().ToList();
        if (ids.Count == 0) return Resp.Ok();

        using var maintenance = _maintenance?.TryEnterBackgroundOperation();
        if (_maintenance is not null && maintenance is null) return Resp.Fail("maintenance", RespCodes.Conflict);
        using var rootLease = MediaRootOwnershipLease.TryRead(_db);
        if (rootLease is null) return Resp.Fail("library roots busy", RespCodes.Conflict);
        var libraryIds = await _db.MediaItems.AsNoTracking().Where(i => ids.Contains(i.Id))
            .Select(i => i.LibraryId).Distinct().ToListAsync(ct);
        using var libraryLeases = MediaLibraryLeaseSet.TryAcquire(_db, libraryIds);
        if (libraryLeases is null) return Resp.Fail("library busy", RespCodes.Conflict);
        var roots = await MediaActiveRootResolver.CaptureAsync(_db, ct);
        var libs = await _db.MediaLibraries.AsNoTracking().ToListAsync(ct);
        var byLib = libs.ToDictionary(l => l.Id);
        var items = await _db.MediaItems.Where(i => ids.Contains(i.Id)).ToListAsync(ct);

        var doomed = new List<MediaItem>();
        foreach (var item in items)
        {
            // 不可见库里的条目当作不存在：直接跳过。
            if (byLib.TryGetValue(item.LibraryId, out var lib) && !_libraries.CanSeeLibrary(user, lib)) continue;
            doomed.Add(item);
        }
        if (doomed.Count == 0) return Resp.Ok();
        if (doomed.Any(i => !libraryIds.Contains(i.LibraryId))) return Resp.Fail("library changed", RespCodes.Conflict);
        if (!await ItemsOwnedAsync(doomed, roots, ct))
            return Resp.Fail("root_conflict; refresh and retry", RespCodes.Conflict);
        // Preflight every selected item before any physical write.
        var scopes = new Dictionary<long, (MountScopeSnapshot Source, MountScopeSnapshot? Trash, string Binding)>();
        if (deleteFiles)
        {
            foreach (var lib in doomed.Select(i => byLib.GetValueOrDefault(i.LibraryId)).Distinct())
            {
                if (lib is null || !SourceRootExists(lib.Path))
                    return Resp.Fail("source_unavailable; refresh and retry", RespCodes.Conflict);
                var mounts = await MountsAsync(ct);
                var sourceScope = _mount.CaptureScope(lib.Path, mounts);
                if (sourceScope.State != MountScopeStates.Ok)
                    return Resp.Fail("source_unavailable; refresh and retry", RespCodes.Conflict);
                MountScopeSnapshot? trashScope = null;
                if (!string.IsNullOrWhiteSpace(lib.TrashDirectory))
                {
                    if (!await MediaRootOperationGuard.TrashSafeAsync(_db, _mount, roots, lib.TrashDirectory, ct))
                        return Resp.Fail("unsafe trash directory", RespCodes.Conflict);
                    trashScope = _mount.CaptureScope(lib.TrashDirectory, mounts);
                    if (trashScope.State != MountScopeStates.Ok)
                        return Resp.Fail("trash unavailable; refresh and retry", RespCodes.Conflict);
                }
                var binding = await MediaRootOperationBinding.CaptureAsync(_db, _mount, lib.Id,
                    !string.IsNullOrWhiteSpace(lib.TrashDirectory), [], ct);
                if (binding == null) return Resp.Fail("source_unavailable; refresh and retry", RespCodes.Conflict);
                scopes[lib.Id] = (sourceScope, trashScope, binding.Encode());
            }
        }

        var failures = new List<string>();
        if (deleteFiles)
        {
            var kept = new List<MediaItem>();
            foreach (var item in doomed)
            {
                ct.ThrowIfCancellationRequested();
                byLib.TryGetValue(item.LibraryId, out var lib);
                var error = await DeleteItemFilesAsync(item, lib, roots, scopes[item.LibraryId], ct);
                if (error is null) continue;
                // 文件没处理干净就不删行：否则磁盘上留下孤儿文件，下次扫描又把它捞回来。
                kept.Add(item);
                failures.Add($"{item.Title}: {error}");
            }
            if (kept.Count > 0)
                doomed = doomed.Where(i => !kept.Contains(i)).ToList();
        }

        if (deleteFiles && doomed.Count > 0)
        {
            var uncertain = new List<MediaItem>();
            foreach (var item in doomed)
            {
                var paths = await _db.MediaFiles.AsNoTracking().Where(f => f.ItemId == item.Id).Select(f => f.Path).ToArrayAsync(ct);
                var scope = scopes[item.LibraryId];
                if (!await MediaRootOperationBinding.MatchesAsync(_db, _mount, item.LibraryId, scope.Binding,
                    scope.Trash != null, paths, ct))
                {
                    uncertain.Add(item);
                    failures.Add($"{item.Title}: root_conflict; review file outcomes");
                }
            }
            doomed = doomed.Where(i => !uncertain.Contains(i)).ToList();
        }
        var currentRoots = await MediaActiveRootResolver.CaptureAsync(_db, ct);
        if (doomed.Count > 0 && (!roots.SameAs(currentRoots) || !await ItemsOwnedAsync(doomed, currentRoots, ct)))
            return Resp.Fail("root_conflict; refresh and review file outcomes", RespCodes.Conflict);
        if (doomed.Count > 0)
            await DeleteItemRowsAsync(doomed, ct);

        if (failures.Count > 0)
        {
            _logger.LogWarning("media cleanup: {Failed} item(s) kept because file ops failed: {First}",
                failures.Count, failures[0]);
            return Resp.Fail(
                $"deleted {doomed.Count} item(s), {failures.Count} kept because their files could not be removed: {failures[0]}",
                RespCodes.InternalError);
        }
        return Resp.Ok();
    }

    private async Task<bool> ItemsOwnedAsync(IReadOnlyList<MediaItem> items, MediaActiveRootResolver roots, CancellationToken ct)
    {
        if (items.Any(i => !roots.OwnsForMutation(i.LibraryId, i.DirectoryPath))) return false;
        var owners = items.ToDictionary(i => i.Id, i => i.LibraryId);
        var ids = owners.Keys.ToArray();
        var paths = await _db.MediaFiles.AsNoTracking().Where(f => ids.Contains(f.ItemId))
            .Select(f => new { f.ItemId, f.Path }).ToListAsync(ct);
        return paths.All(f => roots.OwnsForMutation(owners[f.ItemId], f.Path));
    }

    /// <summary>
    /// 移除条目及其从属行（文件、演职员关联、个人状态、观看会话、播放列表成员），
    /// 并保留独立记录（想看/下载只把失效关联置空）。**不碰任何源文件。**
    /// </summary>
    private async Task DeleteItemRowsAsync(List<MediaItem> doomed, CancellationToken ct)
    {
        var delIds = doomed.Select(i => i.Id).ToList();

        _db.MediaFiles.RemoveRange(await _db.MediaFiles.Where(f => delIds.Contains(f.ItemId)).ToListAsync(ct));
        _db.MediaItemPersons.RemoveRange(await _db.MediaItemPersons.Where(r => delIds.Contains(r.ItemId)).ToListAsync(ct));
        _db.UserMediaStates.RemoveRange(await _db.UserMediaStates.Where(s => delIds.Contains(s.ItemId)).ToListAsync(ct));
        _db.MediaWatchSessions.RemoveRange(await _db.MediaWatchSessions.Where(s => delIds.Contains(s.ItemId)).ToListAsync(ct));
        _db.MediaPlaylistItems.RemoveRange(await _db.MediaPlaylistItems.Where(p => delIds.Contains(p.ItemId)).ToListAsync(ct));

        // 想看 / 下载记录保留（它们记的是「曾经想要」这件事），只把指向已删条目的回填写空，
        // 否则想看页会显示一条「已入库」但点进去 404 的记录。
        foreach (var want in await _db.MediaWants
                     .Where(w => w.ItemId != null && delIds.Contains(w.ItemId.Value)).ToListAsync(ct))
            want.ItemId = null;
        foreach (var download in await _db.MediaDownloads
                     .Where(d => d.ItemId != null && delIds.Contains(d.ItemId.Value)).ToListAsync(ct))
            download.ItemId = null;

        _db.MediaItems.RemoveRange(doomed);
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// 处理一个条目下的文件：配了回收站就移进去，否则直接删。
    /// 返回 null 表示成功；返回字符串表示失败原因（调用方据此保留数据库行）。
    /// </summary>
    private async Task<string?> DeleteItemFilesAsync(MediaItem item, MediaLibrary? lib,
        MediaActiveRootResolver roots, (MountScopeSnapshot Source, MountScopeSnapshot? Trash, string Binding) scopes, CancellationToken ct)
    {
        var paths = await _db.MediaFiles.AsNoTracking()
            .Where(f => f.ItemId == item.Id).Select(f => f.Path).ToListAsync(ct);
        async Task<bool> ScopeStillValid()
        {
            var mounts = await MountsAsync(ct);
            return await MediaRootOperationBinding.MatchesAsync(_db, _mount, item.LibraryId, scopes.Binding,
                    scopes.Trash != null, paths, ct) && SourceRootExists(scopes.Source.RootPath) &&
                _mount.ValidateScope(scopes.Source, mounts).State == MountScopeStates.Ok &&
                (scopes.Trash is null ||
                    _mount.ValidateScope(scopes.Trash, mounts).State == MountScopeStates.Ok &&
                    await MediaRootOperationGuard.TrashSafeAsync(_db, _mount, roots, scopes.Trash.RootPath, ct));
        }
        if (!await ScopeStillValid()) return "source_unavailable";
        var live = paths.Where(FileExists).ToList();
        if (!await ScopeStillValid()) return "source_unavailable";
        if (live.Count == 0) return null; // 文件早没了：只剩删行

        var trash = lib?.TrashDirectory;
        if (string.IsNullOrWhiteSpace(trash))
        {
            var resp = await _fs.RemoveAsync(live, CleanerUser, ct);
            return resp.Code != RespCodes.Ok ? resp.Message :
                await ScopeStillValid() ? null : "source_unavailable";
        }

        var trashRoot = trash;
        foreach (var path in live)
        {
            ct.ThrowIfCancellationRequested();
            if (!await ScopeStillValid()) return "source_unavailable";
            var source = path;

            // 目标镜像源文件的完整路径：/trash + /media/movies/x/a.mkv。
            // 这样不会因为两个库各有同名条目而互相覆盖，回收站里也能看出原位置。
            var dest = UniqueTrashPath(trashRoot + source);
            var dir = dest[..dest.LastIndexOf('/')];
            var mkdirError = await EnsureDirectoryAsync(dir, ScopeStillValid, ct);
            if (mkdirError is not null) return mkdirError;
            if (!await ScopeStillValid()) return "source_unavailable";

            var moved = await _fs.RenameAsync(source, dest, CleanerUser, ct);
            if (moved.Code != RespCodes.Ok) return moved.Message;
        }
        return await ScopeStillValid() ? null : "source_unavailable";
    }

    /// <summary>文件在 VFS 上是否存在。查询失败按「存在」处理：宁可漏报孤儿，也不误删记录。</summary>
    private bool FileExists(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            return _mount.Root.FileExists(new UPath(MediaLibraryService.NormalizePath(path)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "media cleanup: stat {Path} failed, treating it as existing", path);
            return true;
        }
    }

    /// <summary>
    /// 库根目录当前是否可访问。目录不存在或探测异常都按「来源不可读」处理：
    /// 此时不能把「查不到文件」当成文件已消失，否则一次离线/卸载就会把整库记录判成孤儿。
    /// </summary>
    private bool SourceRootExists(string libraryPath)
    {
        if (string.IsNullOrWhiteSpace(libraryPath)) return false;
        try
        {
            return _mount.Root.DirectoryExists(new UPath(MediaLibraryService.NormalizePath(libraryPath)));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "media cleanup: probe library root failed, treating source as unavailable");
            return false;
        }
    }

    /// <summary>逐级创建目录（<c>MkdirAsync</c> 只建一级，回收站的镜像路径可能有很多级）。</summary>
    private async Task<string?> EnsureDirectoryAsync(string path, Func<Task<bool>> scopeStillValid, CancellationToken ct)
    {
        var norm = MediaLibraryService.NormalizePath(path);
        if (norm == "/") return null;

        var current = string.Empty;
        foreach (var part in norm.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current += "/" + part;
            if (_mount.Root.DirectoryExists(new UPath(current))) continue;
            if (!await scopeStillValid()) return "source_unavailable";
            var resp = await _fs.MkdirAsync(current, CleanerUser, ct);
            if (!await scopeStillValid()) return "source_unavailable";
            if (resp.Code != RespCodes.Ok && !_mount.Root.DirectoryExists(new UPath(current)))
                return resp.Message;
        }
        return null;
    }

    /// <summary>回收站里已有同名文件时补 <c>(2)</c>、<c>(3)</c>…，避免覆盖上一次删掉的同名文件。</summary>
    private string UniqueTrashPath(string path)
    {
        if (!Occupied(path)) return path;

        var slash = path.LastIndexOf('/');
        var dir = slash > 0 ? path[..slash] : string.Empty;
        var name = slash >= 0 ? path[(slash + 1)..] : path;
        var dot = name.LastIndexOf('.');
        var stem = dot > 0 ? name[..dot] : name;
        var ext = dot > 0 ? name[dot..] : string.Empty;

        for (var i = 2; i < 1000; i++)
        {
            var candidate = $"{dir}/{stem} ({i}){ext}";
            if (!Occupied(candidate)) return candidate;
        }
        return $"{dir}/{stem}-{Guid.NewGuid():N}{ext}";
    }

    private bool Occupied(string path)
    {
        try
        {
            var upath = new UPath(path);
            return _mount.Root.FileExists(upath) || _mount.Root.DirectoryExists(upath);
        }
        catch { return false; }
    }

    /// <summary>路径是否等于 <paramref name="basePath"/> 或位于其下（与库路径判定同一口径）。</summary>
    private static bool IsUnder(string path, string basePath)
        => basePath == "/"
           || string.Equals(path, basePath, StringComparison.OrdinalIgnoreCase)
           || path.StartsWith(basePath + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 重复判定的候选行。用可变类而不是匿名类型：EF 投影到 <c>new { }</c> 后
    /// 还要在内存里分组、排序、二次哈希，具名类型读起来更清楚。
    /// </summary>
    private sealed class CandidateRow
    {
        public long FileId { get; init; }
        public long ItemId { get; init; }
        public long LibraryId { get; init; }
        public string Title { get; init; } = string.Empty;
        public string DirectoryPath { get; init; } = string.Empty;
        public string FilePath { get; init; } = string.Empty;
        public long Size { get; init; }
        public int? DurationSeconds { get; init; }
        public string? Resolution { get; init; }
    }
}
