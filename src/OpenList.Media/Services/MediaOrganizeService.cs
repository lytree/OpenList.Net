using System.Text.Json;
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

/// <summary>批量整理里分组 / 明细使用的冲突与失败原因码（前端按码本地化）。</summary>
internal static class MediaOrganizeReasons
{
    internal const string MissingValue = "missing_value";
    internal const string InvalidName = "invalid_name";
    internal const string OutOfBounds = "out_of_bounds";
    internal const string CrossMount = "cross_mount";
    internal const string MissingSource = "missing_source";
    internal const string TargetExists = "target_exists";
    internal const string DuplicateTarget = "duplicate_target";
    internal const string SharedNfo = "shared_nfo";
    internal const string AmbiguousSubtitle = "ambiguous_subtitle";
    internal const string Unchanged = "unchanged";
    internal const string SourceChanged = "source_changed";
    internal const string NotSelected = "not_selected";
    internal const string GroupFailed = "group_failed";
    internal const string MkdirFailed = "mkdir_failed";
    internal const string Interrupted = "interrupted";
    internal const string TargetChanged = "target_changed";
    internal const string SourceOccupied = "source_occupied";
    internal const string UndoFailed = "undo_failed";
}

/// <summary>
/// 批量整理服务实现：预览只落库不碰文件；确认后逐组复查、记录写入意图并移动；
/// 撤销逆序复核目标身份与原路径占用后回滚。
/// <para>
/// 所有写操作串行（进程内 <see cref="Gate"/>）并在批次 <c>Revision</c> 上做乐观守卫，
/// 避免重复确认 / 过期界面操作；重启后的收敛由 <see cref="RecoverAsync"/> 完成，
/// 只做「能确认身份」的补记或转人工核对，绝不自动重放移动。
/// </para>
/// </summary>
public sealed class MediaOrganizeService : IMediaOrganizeService
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly User Actor = User.System("media-organize");

    private readonly OpenListDbContext _db;
    private readonly MountService _mount;
    private readonly IFileSystemService _fs;
    private readonly ILogger<MediaOrganizeService> _logger;
    private readonly IOperationMaintenanceGate? _maintenance;

    public MediaOrganizeService(
        OpenListDbContext db,
        MountService mount,
        IFileSystemService fs,
        ILogger<MediaOrganizeService>? logger = null,
        IOperationMaintenanceGate? maintenance = null)
    {
        _db = db;
        _mount = mount;
        _fs = fs;
        _logger = logger ?? NullLogger<MediaOrganizeService>.Instance;
        _maintenance = maintenance;
    }

    // ==================================================================
    // 计划生成（只读文件系统）
    // ==================================================================

    public async Task<Resp<OrganizeBatchView>> PlanAsync(
        long libraryId, OrganizePlanRequest request, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<OrganizeBatchView>.Fail("permission denied", RespCodes.Forbidden);
        var preset = (request.Preset ?? string.Empty).Trim().ToLowerInvariant();
        if (!MediaOrganizeNaming.IsKnownPreset(preset))
            return Resp<OrganizeBatchView>.Fail("unknown preset", RespCodes.BadRequest);
        var pattern = string.IsNullOrWhiteSpace(request.Pattern)
            ? MediaOrganizeNaming.DefaultPattern(preset)
            : request.Pattern.Trim();
        if (!MediaOrganizeNaming.TryParse(pattern, out var template, out var templateError) || template is null)
            return Resp<OrganizeBatchView>.Fail(templateError, RespCodes.BadRequest);

        using var maintenance = _maintenance?.TryEnterBackgroundOperation();
        if (_maintenance is not null && maintenance is null) return Resp<OrganizeBatchView>.Fail("maintenance", RespCodes.Conflict);
        using var rootLease = MediaRootOwnershipLease.TryRead(_db);
        if (rootLease is null) return Resp<OrganizeBatchView>.Fail("library roots busy", RespCodes.Conflict);
        using var libraryLease = MediaLibraryLease.TryAcquire(_db, libraryId);
        if (libraryLease is null) return Resp<OrganizeBatchView>.Fail("library busy", RespCodes.Conflict);
        var roots = await MediaActiveRootResolver.CaptureAsync(_db, ct);
        var lib = await _db.MediaLibraries.FindAsync([libraryId], ct);
        if (lib is null) return Resp<OrganizeBatchView>.Fail("library not found", RespCodes.NotFound);
        var libRoot = NormalizeDir(lib.Path);
        if (!IsSafePath(lib.Path) || libRoot.Length == 0 && lib.Path != "/")
            return Resp<OrganizeBatchView>.Fail("invalid library path", RespCodes.BadRequest);
        var binding = await MediaRootOperationBinding.CaptureAsync(_db, _mount, libraryId, false, [], ct);
        if (binding == null) return Resp<OrganizeBatchView>.Fail(MediaRootOperationBinding.Conflict, RespCodes.Conflict);
        var bindingJson = binding.Encode();

        // 范围：先校验请求里出现的 id 都属于该库（越权 / 不存在直接拒绝）。
        var candidates = await (
            from f in _db.MediaFiles.AsNoTracking()
            join i in _db.MediaItems.AsNoTracking() on f.ItemId equals i.Id
            where i.LibraryId == libraryId
            select new FileRow(f.Id, f.ItemId, f.Path, f.Size, i.Title, i.Year)).ToListAsync(ct);

        var itemFilter = request.ItemIds is { Length: > 0 } ? request.ItemIds.Distinct().ToHashSet() : null;
        var fileFilter = request.FileIds is { Length: > 0 } ? request.FileIds.Distinct().ToHashSet() : null;
        if (itemFilter is not null && itemFilter.Any(id => candidates.All(c => c.ItemId != id)))
            return Resp<OrganizeBatchView>.Fail("scope contains unknown items", RespCodes.BadRequest);
        if (fileFilter is not null && fileFilter.Any(id => candidates.All(c => c.FileId != id)))
            return Resp<OrganizeBatchView>.Fail("scope contains unknown files", RespCodes.BadRequest);

        var inScope = candidates
            .Where(c => fileFilter is null || fileFilter.Contains(c.FileId))
            .Where(c => itemFilter is null || itemFilter.Contains(c.ItemId))
            .Where(c => MediaOrganizeNaming.IsVideoFile(Path.GetFileName(c.Path)))
            .OrderBy(c => c.Path, StringComparer.Ordinal)
            .ToList();

        // 存储版本标识：mountPath → "id:updatedTicks"（仅作记录，不参与判定）。
        var storages = await _db.Storages.AsNoTracking()
            .Select(s => new { s.Id, s.MountPath, s.UpdatedAt }).ToListAsync(ct);
        var storageVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in storages)
            storageVersions[NormalizeDir(s.MountPath)] = $"{s.Id}:{s.UpdatedAt.ToUnixTimeMilliseconds()}";

        var drafts = new List<GroupDraft>();
        foreach (var dirGroup in inScope.GroupBy(c => DirOf(c.Path), StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var owned = new List<FileRow>();
            foreach (var row in dirGroup)
            {
                if (roots.OwnsForMutation(libraryId, dirGroup.Key) && roots.OwnsForMutation(libraryId, row.Path))
                {
                    owned.Add(row);
                    continue;
                }
                var blocked = new GroupDraft { Label = Truncate(row.Title, 300) };
                blocked.Items.Add(new DraftItem { FileId = row.FileId, Source = row.Path, Size = row.Size });
                MarkConflict(blocked, MediaOrganizeReasons.OutOfBounds, "root_conflict: " + row.Path);
                drafts.Add(blocked);
            }
            if (owned.Count > 0)
                BuildDirectoryDrafts(dirGroup.Key, owned, template, libRoot, storageVersions, drafts);
        }

        foreach (var draft in drafts.Where(d => d.State is "ready" or "skipped"))
        {
            var foreign = draft.Items.FirstOrDefault(i => !roots.OwnsForMutation(libraryId, i.Source) ||
                !roots.OwnsForMutation(libraryId, i.Target));
            if (foreign is not null)
                MarkConflict(draft, MediaOrganizeReasons.OutOfBounds, $"root_conflict: {foreign.Source} -> {foreign.Target}");
        }

        // 同批目标重名：跨组（以及组内）目标路径重复 → 涉及的可执行组全部标冲突。
        var targetOwners = new Dictionary<string, HashSet<GroupDraft>>(StringComparer.OrdinalIgnoreCase);
        foreach (var draft in drafts)
        foreach (var item in draft.Items)
        {
            if (string.IsNullOrEmpty(item.Target)) continue;
            if (string.Equals(item.Target, item.Source, StringComparison.OrdinalIgnoreCase)) continue;
            if (!targetOwners.TryGetValue(item.Target, out var owners))
                targetOwners[item.Target] = owners = [];
            owners.Add(draft);
        }
        foreach (var draft in drafts)
        {
            if (draft.State is not ("ready" or "skipped")) continue;
            var clash = draft.Items
                .Where(i => !string.IsNullOrEmpty(i.Target) &&
                    !string.Equals(i.Target, i.Source, StringComparison.OrdinalIgnoreCase))
                .GroupBy(i => i.Target, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault(g => g.Count() > 1 ||
                    targetOwners.TryGetValue(g.Key, out var owners) && owners.Count > 1);
            if (clash is null) continue;
            MarkConflict(draft, MediaOrganizeReasons.DuplicateTarget, $"target shared in batch: {clash.Key}");
        }

        // 落库：旧 preview 计划作废（superseded），新计划独立成批。
        await Gate.WaitAsync(ct);
        try
        {
            if (!await MediaRootOperationBinding.MatchesAsync(_db, _mount, libraryId, bindingJson, false,
                drafts.Where(d => d.State is "ready" or "skipped").SelectMany(d => d.Items)
                    .SelectMany(i => new[] { i.Source, i.Target }).ToArray(), ct))
                return Resp<OrganizeBatchView>.Fail(MediaRootOperationBinding.Conflict, RespCodes.Conflict);
            var now = DateTimeOffset.UtcNow;
            var previous = await _db.Set<MediaOrganizeBatch>()
                .Where(b => b.LibraryId == libraryId && b.State == "preview").ToListAsync(ct);
            foreach (var old in previous)
            {
                old.State = "superseded";
                old.Revision++;
                old.UpdatedAt = now;
            }

            string? scopeJson = null;
            if (itemFilter is not null || fileFilter is not null)
            {
                scopeJson = JsonSerializer.Serialize(new
                {
                    itemIds = itemFilter?.OrderBy(x => x).ToArray(),
                    fileIds = fileFilter?.OrderBy(x => x).ToArray(),
                });
            }
            var batch = new MediaOrganizeBatch
            {
                LibraryId = libraryId,
                Preset = preset,
                Pattern = pattern,
                ScopeJson = scopeJson,
                RootBindingJson = bindingJson,
                Revision = 1,
                State = "preview",
                CreatedAt = now,
                UpdatedAt = now,
            };
            _db.Add(batch);
            await _db.SaveChangesAsync(ct);

            var groups = new List<MediaOrganizeGroup>();
            for (var g = 0; g < drafts.Count; g++)
            {
                var draft = drafts[g];
                var group = new MediaOrganizeGroup
                {
                    BatchId = batch.Id,
                    Ordinal = g + 1,
                    Label = Truncate(draft.Label, 300),
                    State = draft.State,
                    Reason = draft.Reason,
                    Detail = Truncate(draft.Detail, 1024),
                    UpdatedAt = now,
                };
                groups.Add(group);
                _db.Add(group);
            }
            await _db.SaveChangesAsync(ct);

            var entities = new List<MediaOrganizeItem>();
            for (var g = 0; g < groups.Count; g++)
            {
                foreach (var item in drafts[g].Items)
                {
                    var entity = new MediaOrganizeItem
                    {
                        BatchId = batch.Id,
                        GroupId = groups[g].Id,
                        FileId = item.FileId,
                        Role = item.Role,
                        Source = item.Source,
                        Target = item.Target,
                        Size = item.Size,
                        Stamp = item.Stamp,
                        Storage = item.Storage,
                        StorageVersion = item.StorageVersion,
                        State = item.State,
                        Error = Truncate(item.Error, 300),
                        UpdatedAt = now,
                    };
                    entities.Add(entity);
                    _db.Add(entity);
                }
            }
            await _db.SaveChangesAsync(ct);
            return Resp<OrganizeBatchView>.Ok(ToView(batch, groups, entities));
        }
        catch (DbUpdateConcurrencyException)
        {
            return Resp<OrganizeBatchView>.Fail("plan changed concurrently, retry", RespCodes.Conflict);
        }
        finally
        {
            Gate.Release();
        }
    }

    private sealed record FileRow(long FileId, long ItemId, string Path, long Size, string Title, int? Year);

    private sealed class DraftItem
    {
        internal long? FileId { get; init; }
        internal string Role { get; init; } = "video";
        internal string Source { get; init; } = string.Empty;
        internal string Target { get; set; } = string.Empty;
        internal long Size { get; set; }
        internal long Stamp { get; set; }
        internal string? Storage { get; init; }
        internal string? StorageVersion { get; init; }
        internal string State { get; set; } = "pending";
        internal string? Error { get; set; }
    }

    private sealed class GroupDraft
    {
        internal string Label { get; init; } = string.Empty;
        internal string State { get; set; } = "ready";
        internal string? Reason { get; set; }
        internal string? Detail { get; set; }
        internal List<DraftItem> Items { get; } = [];
        internal string TargetStem { get; set; } = string.Empty;
    }

    private sealed record DirEntry(string Name, string Path, bool IsDirectory, long Length, long Stamp);

    /// <summary>为一个目录里的在范围视频生成分组草稿，并把同目录随片子幕 / NFO 归入对应版本。</summary>
    private void BuildDirectoryDrafts(
        string dir,
        List<FileRow> rows,
        MediaOrganizeNaming.OrganizeTemplate template,
        string libRoot,
        Dictionary<string, string> storageVersions,
        List<GroupDraft> drafts)
    {
        List<DirEntry> entries;
        try
        {
            entries = _mount.Root.EnumerateItems(new UPath(dir), SearchDepth.TopDirectoryOnly)
                .Where(e => !e.IsDirectory)
                .Select(e => new DirEntry(
                    Path.GetFileName(e.Path.ToString()),
                    e.Path.ToString(),
                    false,
                    e.Length,
                    e.LastWriteTime.ToUniversalTime().Ticks))
                .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cannot enumerate organize directory {Dir}", dir);
            entries = [];
        }

        var allVideos = entries.Where(e => MediaOrganizeNaming.IsVideoFile(e.Name)).ToList();
        var knownVideos = rows.ToDictionary(r => r.Path, StringComparer.OrdinalIgnoreCase);

        // 目录里可能有不在本次范围的视频：它们参与「归属」判定（避免把别人的字母幕抢走）。
        var videoBases = allVideos.Select(v => (v.Path, Base: MediaOrganizeNaming.Stem(v.Name))).ToList();

        var localDrafts = new List<GroupDraft>();
        foreach (var row in rows)
        {
            var fileName = Path.GetFileName(row.Path);
            var stem = MediaOrganizeNaming.Stem(fileName);
            var ext = Path.GetExtension(fileName);
            var entry = entries.FirstOrDefault(e => string.Equals(e.Path, row.Path, StringComparison.OrdinalIgnoreCase));

            var (season, episode) = MediaOrganizeNaming.DetectSeasonEpisode(stem);
            var version = MediaOrganizeNaming.DetectVersion(stem);
            var values = new MediaOrganizeNaming.Values(row.Title, row.Year?.ToString(), season, episode, version);
            var rendered = MediaOrganizeNaming.Render(template, values);

            var group = new GroupDraft
            {
                Label = Truncate(
                    string.IsNullOrWhiteSpace(row.Title) ? stem : $"{row.Title}{(row.Year is int y ? $" ({y})" : "")}{(version.Length > 0 ? $" - {version}" : "")}",
                    300),
            };

            var videoItem = new DraftItem
            {
                FileId = row.FileId,
                Role = "video",
                Source = row.Path,
                Size = entry?.Length ?? row.Size,
                Stamp = entry?.Stamp ?? 0,
                Storage = StorageOf(row.Path),
                StorageVersion = VersionOf(row.Path, storageVersions),
            };

            if (rendered.Path is not null)
            {
                var target = libRoot + "/" + rendered.Path + ext;
                videoItem.Target = target;
                group.TargetStem = target[..^ext.Length];
                group.Items.Add(videoItem);
            }
            else
            {
                group.State = "conflict";
                group.Reason = rendered.Reason;
                group.Detail = rendered.Detail;
                videoItem.State = "conflict";
                videoItem.Error = rendered.Reason;
                group.Items.Add(videoItem);
            }

            if (entry is null)
            {
                group.State = "conflict";
                group.Reason ??= MediaOrganizeReasons.MissingSource;
                group.Detail ??= "source file is missing on disk";
                videoItem.State = "conflict";
                videoItem.Error ??= MediaOrganizeReasons.MissingSource;
            }
            localDrafts.Add(group);
        }

        // ---- 随片子幕 / NFO 归属 -------------------------------------------------
        var sharedNfo = new List<string>();
        var sharedNfoDirs = false;
        foreach (var sidecar in entries.Where(e => MediaOrganizeNaming.IsSubtitleFile(e.Name) || MediaOrganizeNaming.IsNfoFile(e.Name)))
        {
            var isNfo = MediaOrganizeNaming.IsNfoFile(sidecar.Name);
            var baseName = MediaOrganizeNaming.Stem(sidecar.Name);

            // 1) 精确 / 前缀匹配视频基名（多版本时取最长基名，如 A.1080p.zh.srt 归 A.1080p.mkv）。
            var owner = videoBases
                .Where(v => baseName.Equals(v.Base, StringComparison.OrdinalIgnoreCase)
                    || baseName.StartsWith(v.Base + ".", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(v => v.Base.Length)
                .FirstOrDefault();

            string? ownerPath = owner.Path;
            if (ownerPath is null)
            {
                if (allVideos.Count == 1)
                {
                    ownerPath = allVideos[0].Path;
                }
                else if (isNfo)
                {
                    // 多视频目录里无法按基名归属的 NFO（movie.nfo / tvshow.nfo / 共享 NFO）→ 人工确认。
                    sharedNfoDirs = true;
                    sharedNfo.Add(sidecar.Path);
                    continue;
                }
                else
                {
                    // 归属不清的字幕：单独成冲突组，不挂到任何一个版本上。
                    var orphan = new GroupDraft
                    {
                        Label = Truncate($"? {sidecar.Name}", 300),
                        State = "conflict",
                        Reason = MediaOrganizeReasons.AmbiguousSubtitle,
                        Detail = sidecar.Path,
                    };
                    orphan.Items.Add(new DraftItem
                    {
                        FileId = null,
                        Role = "subtitle",
                        Source = sidecar.Path,
                        Size = sidecar.Length,
                        Stamp = sidecar.Stamp,
                        Storage = StorageOf(sidecar.Path),
                        StorageVersion = VersionOf(sidecar.Path, storageVersions),
                        State = "conflict",
                        Error = MediaOrganizeReasons.AmbiguousSubtitle,
                    });
                    drafts.Add(orphan);
                    continue;
                }
            }

            if (!knownVideos.TryGetValue(ownerPath!, out var ownerRow)) continue; // 归属到范围外的视频：不处理
            var ownerDraft = localDrafts.FirstOrDefault(d => d.Items.Any(i => i.Role == "video" && string.Equals(i.Source, ownerPath, StringComparison.OrdinalIgnoreCase)));
            if (ownerDraft is null) continue;
            var ownerBase = MediaOrganizeNaming.Stem(Path.GetFileName(ownerPath!));
            var suffix = SidecarSuffix(sidecar.Name, ownerBase);
            var sidecarItem = new DraftItem
            {
                FileId = null,
                Role = isNfo ? "nfo" : "subtitle",
                Source = sidecar.Path,
                Target = ownerDraft.TargetStem.Length > 0 && ownerDraft.State != "conflict" ? ownerDraft.TargetStem + suffix : string.Empty,
                Size = sidecar.Length,
                Stamp = sidecar.Stamp,
                Storage = StorageOf(sidecar.Path),
                StorageVersion = VersionOf(sidecar.Path, storageVersions),
            };
            if (ownerDraft.State == "conflict")
            {
                sidecarItem.State = "conflict";
                sidecarItem.Error = ownerDraft.Reason;
            }
            ownerDraft.Items.Add(sidecarItem);
        }

        if (sharedNfoDirs)
        {
            foreach (var draft in localDrafts)
            {
                if (draft.State is "ready" or "skipped")
                {
                    draft.State = "conflict";
                    draft.Reason = MediaOrganizeReasons.SharedNfo;
                    draft.Detail = "shared NFO requires manual confirmation: " + string.Join(", ", sharedNfo);
                }
                else
                {
                    draft.Detail = string.IsNullOrEmpty(draft.Detail)
                        ? "shared NFO: " + string.Join(", ", sharedNfo)
                        : draft.Detail + "; shared NFO: " + string.Join(", ", sharedNfo);
                }
                foreach (var item in draft.Items)
                {
                    if (item.State == "pending")
                    {
                        item.State = "conflict";
                        item.Error = draft.Reason ?? MediaOrganizeReasons.SharedNfo;
                    }
                }
            }
        }

        // ---- 组级校验：越界 / 跨挂载 / 已有目标 / 无需变更 -------------------------
        foreach (var draft in localDrafts)
        {
            if (draft.State == "conflict") continue;
            var target = draft.TargetStem.Length > 0 ? draft.Items.First(i => i.Role == "video").Target : string.Empty;

            if (target.Length == 0)
            {
                MarkConflict(draft, MediaOrganizeReasons.InvalidName, "empty target");
                continue;
            }
            if (!IsSafePath(target) || !Under(target, libRoot))
            {
                MarkConflict(draft, MediaOrganizeReasons.OutOfBounds, target);
                continue;
            }
            var invalidItem = draft.Items.FirstOrDefault(i =>
                !string.IsNullOrEmpty(i.Target) && !IsSafePath(i.Target));
            if (invalidItem is not null)
            {
                MarkConflict(draft, MediaOrganizeReasons.InvalidName, invalidItem.Target);
                continue;
            }
            var crossMount = draft.Items.FirstOrDefault(i =>
                !string.Equals(StorageOf(i.Source), StorageOf(i.Target), StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrEmpty(StorageOf(i.Source)));
            if (crossMount is not null)
            {
                MarkConflict(draft, MediaOrganizeReasons.CrossMount,
                    $"{crossMount.Source} -> {crossMount.Target}");
                continue;
            }
            var occupied = draft.Items.FirstOrDefault(i =>
                !string.IsNullOrEmpty(i.Target) &&
                !string.Equals(i.Target, i.Source, StringComparison.OrdinalIgnoreCase) &&
                (_mount.Root.FileExists(new UPath(i.Target)) || _mount.Root.DirectoryExists(new UPath(i.Target))));
            if (occupied is not null)
            {
                MarkConflict(draft, MediaOrganizeReasons.TargetExists, occupied.Target);
                continue;
            }
            var changed = draft.Items.Any(i => !string.Equals(i.Source, i.Target, StringComparison.OrdinalIgnoreCase));
            if (!changed)
            {
                draft.State = "skipped";
                draft.Reason = MediaOrganizeReasons.Unchanged;
                foreach (var item in draft.Items)
                {
                    item.State = "skipped";
                    item.Error = null;
                }
            }
        }

        // 空目录（只有范围外的视频）时 localDrafts 为空；不产生空组。
        drafts.AddRange(localDrafts);
    }

    /// <summary>随片文件相对视频基名的后缀（.zh.srt / .nfo），保证以点开头。</summary>
    private static string SidecarSuffix(string sidecarName, string videoBase)
    {
        if (sidecarName.Length > videoBase.Length &&
            sidecarName.StartsWith(videoBase, StringComparison.OrdinalIgnoreCase))
        {
            var suffix = sidecarName[videoBase.Length..];
            if (suffix.StartsWith('.')) return suffix;
        }
        var dot = sidecarName.IndexOf('.');
        if (dot >= 0) return sidecarName[dot..];
        return Path.GetExtension(sidecarName);
    }

    private static void MarkConflict(GroupDraft draft, string reason, string detail)
    {
        draft.State = "conflict";
        draft.Reason = reason;
        draft.Detail = detail;
        foreach (var item in draft.Items)
        {
            item.State = "conflict";
            item.Error ??= reason;
        }
    }

    private string? StorageOf(string path) => _mount.FindDriverForPath(path)?.MountPath;

    private string? VersionOf(string path, Dictionary<string, string> storageVersions)
    {
        var driver = _mount.FindDriverForPath(path);
        if (driver is null) return null;
        return storageVersions.GetValueOrDefault(NormalizeDir(driver.MountPath));
    }

    // ==================================================================
    // 查询
    // ==================================================================

    public async Task<Resp<List<OrganizeBatchSummary>>> ListAsync(long libraryId, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<List<OrganizeBatchSummary>>.Fail("permission denied", RespCodes.Forbidden);
        var lib = await _db.MediaLibraries.AsNoTracking().FirstOrDefaultAsync(l => l.Id == libraryId, ct);
        if (lib is null) return Resp<List<OrganizeBatchSummary>>.Fail("library not found", RespCodes.NotFound);

        var batches = await _db.Set<MediaOrganizeBatch>().AsNoTracking()
            .Where(b => b.LibraryId == libraryId).OrderByDescending(b => b.Id).Take(100).ToListAsync(ct);
        var ids = batches.Select(b => b.Id).ToList();
        var groups = await _db.Set<MediaOrganizeGroup>().AsNoTracking()
            .Where(g => ids.Contains(g.BatchId)).ToListAsync(ct);
        var itemCounts = await _db.Set<MediaOrganizeItem>().AsNoTracking()
            .Where(i => ids.Contains(i.BatchId)).GroupBy(i => i.BatchId)
            .Select(x => new { x.Key, Count = x.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var byBatch = groups.GroupBy(g => g.BatchId).ToDictionary(g => g.Key, g => g.ToList());
        using var rootLease = MediaRootOwnershipLease.TryRead(_db);
        var binding = rootLease != null && batches.Any(ReviewableBatch)
            ? await MediaRootOperationBinding.CaptureAsync(_db, _mount, libraryId, false, [], ct) : null;
        var result = batches.Select(b =>
        {
            var summary = ToSummary(b, byBatch.GetValueOrDefault(b.Id) ?? [], itemCounts.GetValueOrDefault(b.Id));
            summary.ReviewRequired = ReviewableBatch(b) && binding?.EquivalentTo(b.RootBindingJson) != true;
            return summary;
        }).ToList();
        return Resp<List<OrganizeBatchSummary>>.Ok(result);
    }

    public async Task<Resp<OrganizeBatchView>> GetAsync(long batchId, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<OrganizeBatchView>.Fail("permission denied", RespCodes.Forbidden);
        var data = await LoadAsync(batchId, ct);
        if (data is null) return Resp<OrganizeBatchView>.Fail("batch not found", RespCodes.NotFound);
        var (batchView, groupViews, itemViews) = data.Value;
        var view = ToView(batchView, groupViews, itemViews);
        using var rootLease = MediaRootOwnershipLease.TryRead(_db);
        view.ReviewRequired = ReviewableBatch(batchView) &&
            (rootLease is null || !await BindingMatchesAsync(batchView, [], ct));
        return Resp<OrganizeBatchView>.Ok(view);
    }

    private static bool ReviewableBatch(MediaOrganizeBatch batch) =>
        batch.State is "preview" or "completed" or "partial" or "undo_partial" or "failed" or "interrupted";

    private async Task<(MediaOrganizeBatch Batch, List<MediaOrganizeGroup> Groups, List<MediaOrganizeItem> Items)?> LoadAsync(long batchId, CancellationToken ct)
    {
        var batch = await _db.Set<MediaOrganizeBatch>().FirstOrDefaultAsync(b => b.Id == batchId, ct);
        if (batch is null) return null;
        var groups = await _db.Set<MediaOrganizeGroup>().Where(g => g.BatchId == batchId).OrderBy(g => g.Ordinal).ToListAsync(ct);
        var items = await _db.Set<MediaOrganizeItem>().Where(i => i.BatchId == batchId).OrderBy(i => i.Id).ToListAsync(ct);
        return (batch, groups, items);
    }

    // ==================================================================
    // 确认执行
    // ==================================================================

    public async Task<Resp<OrganizeBatchView>> ConfirmAsync(
        long batchId, OrganizeConfirmRequest request, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<OrganizeBatchView>.Fail("permission denied", RespCodes.Forbidden);
        if (request.GroupIds is null || request.GroupIds.Length == 0)
            return Resp<OrganizeBatchView>.Fail("no groups selected", RespCodes.BadRequest);

        using var maintenance = _maintenance?.TryEnterBackgroundOperation();
        if (_maintenance is not null && maintenance is null) return Resp<OrganizeBatchView>.Fail("maintenance", RespCodes.Conflict);
        using var rootLease = MediaRootOwnershipLease.TryRead(_db);
        if (rootLease is null) return Resp<OrganizeBatchView>.Fail("library roots busy", RespCodes.Conflict);
        await Gate.WaitAsync(ct);
        try
        {
            var data = await LoadAsync(batchId, ct);
            if (data is null) return Resp<OrganizeBatchView>.Fail("batch not found", RespCodes.NotFound);
            var (batch, groups, items) = data.Value;
            using var libraryLease = MediaLibraryLease.TryAcquire(_db, batch.LibraryId);
            if (libraryLease is null) return Resp<OrganizeBatchView>.Fail("library busy", RespCodes.Conflict);
            var roots = await MediaActiveRootResolver.CaptureAsync(_db, ct);
            if (batch.State != "preview") return Resp<OrganizeBatchView>.Fail("batch is not a preview", RespCodes.Conflict);
            if (batch.Revision != request.Revision) return Resp<OrganizeBatchView>.Fail("revision mismatch", RespCodes.Conflict);

            var lib = await _db.MediaLibraries.AsNoTracking().FirstOrDefaultAsync(l => l.Id == batch.LibraryId, ct);
            if (lib is null) return Resp<OrganizeBatchView>.Fail("library not found", RespCodes.NotFound);
            if (!await BindingMatchesAsync(batch, [], ct))
                return Resp<OrganizeBatchView>.Fail(MediaRootOperationBinding.Conflict, RespCodes.Conflict);

            var selectedIds = request.GroupIds.Distinct().ToHashSet();
            if (selectedIds.Any(id => groups.All(g => g.Id != id)))
                return Resp<OrganizeBatchView>.Fail("group not in batch", RespCodes.BadRequest);
            var selected = groups.Where(g => selectedIds.Contains(g.Id)).OrderBy(g => g.Ordinal).ToList();
            var blocked = selected.FirstOrDefault(g => g.State != "ready");
            if (blocked is not null)
                return Resp<OrganizeBatchView>.Fail($"group {blocked.Id} is not executable ({blocked.Reason ?? blocked.State})", RespCodes.Conflict);

            var now = DateTimeOffset.UtcNow;
            batch.State = "running";
            batch.Error = null;
            batch.Revision++;
            batch.UpdatedAt = now;
            foreach (var group in groups.Where(g => !selectedIds.Contains(g.Id) && g.State == "ready"))
            {
                group.State = "skipped";
                group.Reason = MediaOrganizeReasons.NotSelected;
                group.UpdatedAt = now;
                foreach (var item in items.Where(i => i.GroupId == group.Id))
                {
                    item.State = "skipped";
                    item.UpdatedAt = now;
                }
            }
            await _db.SaveChangesAsync(ct);

            var fileIds = items.Where(i => i.GroupId != 0 && i.FileId is not null).Select(i => i.FileId!.Value).Distinct().ToList();
            var mediaFiles = await _db.MediaFiles.Where(f => fileIds.Contains(f.Id) &&
                    _db.MediaItems.Any(i => i.Id == f.ItemId && i.LibraryId == batch.LibraryId))
                    .ToDictionaryAsync(f => f.Id, ct);

            foreach (var group in selected)
            {
                ct.ThrowIfCancellationRequested();
                var groupItems = items.Where(i => i.GroupId == group.Id).OrderBy(i => i.Role == "video" ? 0 : 1).ThenBy(i => i.Id).ToList();
                group.State = "running";
                group.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(ct);

                var reason = await RecheckGroupAsync(group, groupItems, mediaFiles, roots, batch.LibraryId, ct);
                if (reason == null && !await BindingMatchesAsync(batch,
                    groupItems.SelectMany(i => new[] { i.Source, i.Target }).ToArray(), ct))
                    reason = (MediaOrganizeReasons.OutOfBounds, MediaRootOperationBinding.Conflict);
                if (reason is not null)
                {
                    var (failReason, failDetail) = reason.Value;
                    group.State = "conflict";
                    group.Reason = failReason;
                    group.Detail = Truncate(failDetail, 1024);
                    group.UpdatedAt = DateTimeOffset.UtcNow;
                    foreach (var item in groupItems)
                    {
                        if (item.State is "completed" or "failed" or "stopped") continue;
                        item.State = "conflict";
                        item.Error = Truncate(failReason, 300);
                        item.UpdatedAt = DateTimeOffset.UtcNow;
                    }
                    await _db.SaveChangesAsync(ct);
                    continue;
                }

                // 建目标目录（幂等）；失败则整组不执行。
                var mkdirError = await EnsureDirectoriesAsync(batch, groupItems, ct);
                if (mkdirError is not null)
                {
                    group.State = "failed";
                    group.Reason = mkdirError.StartsWith("root_conflict", StringComparison.Ordinal)
                        ? MediaOrganizeReasons.OutOfBounds : MediaOrganizeReasons.MkdirFailed;
                    group.Detail = Truncate(mkdirError, 1024);
                    group.UpdatedAt = DateTimeOffset.UtcNow;
                    foreach (var item in groupItems)
                    {
                        item.State = "stopped";
                        item.Error = group.Reason;
                        item.UpdatedAt = DateTimeOffset.UtcNow;
                    }
                    await _db.SaveChangesAsync(ct);
                    continue;
                }

                var groupFailed = false;
                foreach (var item in groupItems)
                {
                    if (groupFailed)
                    {
                        item.State = "stopped";
                        item.Error = MediaOrganizeReasons.GroupFailed;
                        item.UpdatedAt = DateTimeOffset.UtcNow;
                        continue;
                    }
                    item.State = "moving";
                    item.Error = null;
                    item.UpdatedAt = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(ct); // 写入意图先落库，崩溃后据此对账

                    Resp moved;
                    if (!await BindingMatchesAsync(batch, [item.Source, item.Target], CancellationToken.None))
                        moved = Resp.Fail(MediaRootOperationBinding.Conflict, RespCodes.Conflict);
                    else
                    {
                        moved = await _fs.RenameAsync(item.Source, item.Target, Actor, CancellationToken.None);
                        // If a live mount changes during I/O, don't claim that the old indexed
                        // source moved to this newly mounted destination. Preserve for review.
                        if (!await BindingMatchesAsync(batch, [item.Source, item.Target], CancellationToken.None))
                            moved = Resp.Fail("root_conflict; move outcome requires manual verification", RespCodes.Conflict);
                    }
                    if (moved.Code != 200)
                    {
                        item.State = "failed";
                        item.Error = Truncate(string.IsNullOrWhiteSpace(moved.Message) ? MediaOrganizeReasons.UndoFailed : moved.Message, 300);
                        item.UpdatedAt = DateTimeOffset.UtcNow;
                        group.State = "failed";
                        group.Reason = moved.Message?.StartsWith("root_conflict", StringComparison.Ordinal) == true
                            ? MediaOrganizeReasons.OutOfBounds : "move_failed";
                        group.Detail = Truncate(moved.Message, 1024);
                        group.UpdatedAt = DateTimeOffset.UtcNow;
                        await _db.SaveChangesAsync(ct);
                        groupFailed = true;
                        continue;
                    }
                    if (item.Role == "video" && item.FileId is long fid && mediaFiles.TryGetValue(fid, out var file))
                        file.Path = item.Target;
                    // 记录移动后目标身份（大小 / 修改时间）：撤销复核以它为准，
                    // 这样即使驱动 MoveFile 走「复制后删源」改变了修改时间也不会误判 target_changed。
                    try
                    {
                        item.Size = _mount.Root.GetFileLength(new UPath(item.Target));
                        item.Stamp = _mount.Root.GetLastWriteTime(new UPath(item.Target)).ToUniversalTime().Ticks;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Cannot stat moved target {Target}", item.Target);
                    }
                    item.State = "completed";
                    item.Error = null;
                    item.UpdatedAt = DateTimeOffset.UtcNow;
                    group.UpdatedAt = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(ct);
                }

                if (!groupFailed)
                {
                    group.State = "completed";
                    group.Reason = null;
                    group.Detail = null;
                    group.UpdatedAt = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(ct);
                }
            }

            FinalizeBatchAfterConfirm(batch, groups, selectedIds);
            await _db.SaveChangesAsync(ct);
            return Resp<OrganizeBatchView>.Ok(ToView(batch, groups, items));
        }
        catch (DbUpdateConcurrencyException)
        {
            return Resp<OrganizeBatchView>.Fail("batch changed concurrently", RespCodes.Conflict);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static void FinalizeBatchAfterConfirm(MediaOrganizeBatch batch, List<MediaOrganizeGroup> groups, HashSet<long> selectedIds)
    {
        var selected = groups.Where(g => selectedIds.Contains(g.Id)).ToList();
        var completed = selected.Count(g => g.State == "completed");
        var failed = selected.Where(g => g.State is "failed" or "conflict").ToList();
        var now = DateTimeOffset.UtcNow;
        batch.State = failed.Count == 0 ? "completed" : completed > 0 ? "partial" : "failed";
        batch.Error = failed.Count == 0 ? null : failed.Select(g => g.Detail ?? g.Reason).FirstOrDefault();
        batch.UpdatedAt = now;
    }

    private async Task<(string Reason, string Detail)?> RecheckGroupAsync(
        MediaOrganizeGroup group,
        List<MediaOrganizeItem> items,
        Dictionary<long, MediaFile> mediaFiles,
        MediaActiveRootResolver roots, long libraryId,
        CancellationToken ct)
    {
        foreach (var item in items)
        {
            if (item.State != "pending") continue;
            if (!roots.OwnsForMutation(libraryId, item.Source) || !roots.OwnsForMutation(libraryId, item.Target))
                return (MediaOrganizeReasons.OutOfBounds, $"root_conflict: {item.Source} -> {item.Target}");
            if (!_mount.Root.FileExists(new UPath(item.Source)))
                return (MediaOrganizeReasons.MissingSource, item.Source);
            long size, stamp;
            try
            {
                size = _mount.Root.GetFileLength(new UPath(item.Source));
                stamp = _mount.Root.GetLastWriteTime(new UPath(item.Source)).ToUniversalTime().Ticks;
            }
            catch (Exception ex)
            {
                return (MediaOrganizeReasons.MissingSource, ex.Message);
            }
            if (size != item.Size || stamp != item.Stamp)
                return (MediaOrganizeReasons.SourceChanged, $"{item.Source} changed since preview");
            if (item.Role == "video")
            {
                if (item.FileId is not long fid || !mediaFiles.TryGetValue(fid, out var file) ||
                    !string.Equals(file.Path, item.Source, StringComparison.OrdinalIgnoreCase))
                    return (MediaOrganizeReasons.SourceChanged, $"{item.Source} is no longer indexed at this path");
            }
            if (string.IsNullOrEmpty(item.Target) || !IsSafePath(item.Target))
                return (MediaOrganizeReasons.InvalidName, "invalid target");
            if (!string.Equals(item.Target, item.Source, StringComparison.OrdinalIgnoreCase) &&
                (_mount.Root.FileExists(new UPath(item.Target)) || _mount.Root.DirectoryExists(new UPath(item.Target))))
                return (MediaOrganizeReasons.TargetExists, item.Target);
            if (item.Role == "video" && item.FileId is long vid &&
                await _db.MediaFiles.AsNoTracking().AnyAsync(f => f.Path == item.Target && f.Id != vid, ct))
                return (MediaOrganizeReasons.TargetExists, item.Target);
            var sourceStorage = StorageOf(item.Source);
            var targetStorage = StorageOf(item.Target);
            if (string.IsNullOrEmpty(sourceStorage) || !string.Equals(sourceStorage, targetStorage, StringComparison.OrdinalIgnoreCase))
                return (MediaOrganizeReasons.CrossMount, $"{item.Source} -> {item.Target}");
        }
        _ = group;
        _ = ct;
        return null;
    }

    private Task<bool> BindingMatchesAsync(MediaOrganizeBatch batch, IReadOnlyCollection<string> paths, CancellationToken ct) =>
        MediaRootOperationBinding.MatchesAsync(_db, _mount, batch.LibraryId, batch.RootBindingJson, false, paths, ct);

    private async Task<string?> EnsureDirectoriesAsync(MediaOrganizeBatch batch, List<MediaOrganizeItem> items, CancellationToken ct)
    {
        var dirs = items
            .Where(i => !string.IsNullOrEmpty(i.Target))
            .Select(i => DirOf(i.Target))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(d => d.Length).ToList();
        foreach (var dir in dirs)
        {
            if (string.IsNullOrEmpty(dir) || _mount.Root.DirectoryExists(new UPath(dir))) continue;
            try
            {
                if (!await BindingMatchesAsync(batch, [dir], ct)) return MediaRootOperationBinding.Conflict;
                var result = await _fs.MkdirAsync(dir, Actor, ct);
                if (result.Code != 200) return result.Message;
                if (!await BindingMatchesAsync(batch, [dir], CancellationToken.None)) return MediaRootOperationBinding.Conflict;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }
        return null;
    }

    // ==================================================================
    // 取消
    // ==================================================================

    public async Task<Resp<OrganizeBatchView>> CancelAsync(
        long batchId, OrganizeRevisionRequest request, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<OrganizeBatchView>.Fail("permission denied", RespCodes.Forbidden);
        await Gate.WaitAsync(ct);
        try
        {
            var data = await LoadAsync(batchId, ct);
            if (data is null) return Resp<OrganizeBatchView>.Fail("batch not found", RespCodes.NotFound);
            var (batch, groups, items) = data.Value;
            if (batch.Revision != request.Revision) return Resp<OrganizeBatchView>.Fail("revision mismatch", RespCodes.Conflict);
            if (batch.State != "preview") return Resp<OrganizeBatchView>.Fail("only a preview batch can be cancelled", RespCodes.Conflict);
            batch.State = "cancelled";
            batch.Revision++;
            batch.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            return Resp<OrganizeBatchView>.Ok(ToView(batch, groups, items));
        }
        finally
        {
            Gate.Release();
        }
    }

    // ==================================================================
    // 撤销
    // ==================================================================

    public async Task<Resp<OrganizeBatchView>> UndoAsync(
        long batchId, OrganizeRevisionRequest request, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<OrganizeBatchView>.Fail("permission denied", RespCodes.Forbidden);
        using var maintenance = _maintenance?.TryEnterBackgroundOperation();
        if (_maintenance is not null && maintenance is null) return Resp<OrganizeBatchView>.Fail("maintenance", RespCodes.Conflict);
        using var rootLease = MediaRootOwnershipLease.TryRead(_db);
        if (rootLease is null) return Resp<OrganizeBatchView>.Fail("library roots busy", RespCodes.Conflict);
        await Gate.WaitAsync(ct);
        try
        {
            var data = await LoadAsync(batchId, ct);
            if (data is null) return Resp<OrganizeBatchView>.Fail("batch not found", RespCodes.NotFound);
            var (batch, groups, items) = data.Value;
            using var libraryLease = MediaLibraryLease.TryAcquire(_db, batch.LibraryId);
            if (libraryLease is null) return Resp<OrganizeBatchView>.Fail("library busy", RespCodes.Conflict);
            var roots = await MediaActiveRootResolver.CaptureAsync(_db, ct);
            if (batch.Revision != request.Revision) return Resp<OrganizeBatchView>.Fail("revision mismatch", RespCodes.Conflict);
            if (batch.State is not ("completed" or "partial" or "undo_partial"))
                return Resp<OrganizeBatchView>.Fail("batch cannot be undone in its current state", RespCodes.Conflict);
            if (!await BindingMatchesAsync(batch, [], ct))
                return Resp<OrganizeBatchView>.Fail(MediaRootOperationBinding.Conflict, RespCodes.Conflict);

            batch.State = "undoing";
            batch.Revision++;
            batch.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);

            var fileIds = items.Where(i => i.FileId is not null).Select(i => i.FileId!.Value).Distinct().ToList();
            var mediaFiles = await _db.MediaFiles.Where(f => fileIds.Contains(f.Id) &&
                    _db.MediaItems.Any(i => i.Id == f.ItemId && i.LibraryId == batch.LibraryId))
                    .ToDictionaryAsync(f => f.Id, ct);
            var allPaths = await _db.MediaFiles.AsNoTracking()
                .Select(f => new PathRow(f.Id, f.Path)).ToListAsync(ct);

            foreach (var group in groups
                .Where(g => g.State is "completed" or "failed" or "partial" or "undo_blocked")
                .OrderByDescending(g => g.Ordinal))
            {
                var groupItems = items.Where(i => i.GroupId == group.Id).OrderByDescending(i => i.Id).ToList();
                var completedItems = groupItems.Where(i => i.State is "completed" or "undo_blocked").ToList();
                if (completedItems.Count == 0) continue;

                foreach (var item in completedItems)
                {
                    ct.ThrowIfCancellationRequested();
                    var blocked = !roots.OwnsForMutation(batch.LibraryId, item.Source) ||
                        !roots.OwnsForMutation(batch.LibraryId, item.Target)
                        ? MediaOrganizeReasons.OutOfBounds : UndoCheck(item, mediaFiles, allPaths);
                    if (blocked == null && !await BindingMatchesAsync(batch, [item.Source, item.Target], ct))
                        blocked = MediaOrganizeReasons.OutOfBounds;
                    if (blocked is not null)
                    {
                        item.State = "undo_blocked";
                        item.Error = blocked;
                        item.UpdatedAt = DateTimeOffset.UtcNow;
                        await _db.SaveChangesAsync(ct);
                        continue;
                    }
                    item.State = "restoring";
                    item.Error = null;
                    item.UpdatedAt = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(ct); // 记录回滚意图

                    Resp moved;
                    if (!await BindingMatchesAsync(batch, [item.Source, item.Target], CancellationToken.None))
                        moved = Resp.Fail(MediaRootOperationBinding.Conflict, RespCodes.Conflict);
                    else
                    {
                        moved = await _fs.RenameAsync(item.Target, item.Source, Actor, CancellationToken.None);
                        if (!await BindingMatchesAsync(batch, [item.Source, item.Target], CancellationToken.None))
                            moved = Resp.Fail("root_conflict; undo outcome requires manual verification", RespCodes.Conflict);
                    }
                    if (moved.Code != 200)
                    {
                        item.State = "undo_blocked";
                        item.Error = Truncate(MediaOrganizeReasons.UndoFailed + ": " + moved.Message, 300);
                        item.UpdatedAt = DateTimeOffset.UtcNow;
                        await _db.SaveChangesAsync(ct);
                        continue;
                    }
                    if (item.Role == "video" && item.FileId is long fid && mediaFiles.TryGetValue(fid, out var file))
                        file.Path = item.Source;
                    item.State = "undone";
                    item.Error = null;
                    item.UpdatedAt = DateTimeOffset.UtcNow;
                    await _db.SaveChangesAsync(ct);
                }

                var remainingCompleted = groupItems.Any(i => i.State == "completed");
                var blockedItems = groupItems.Any(i => i.State == "undo_blocked");
                if (!remainingCompleted && !blockedItems) group.State = "undone";
                else if (blockedItems) group.State = "undo_blocked";
                group.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(ct);
            }

            var anyBlocked = groups.Any(g => g.State == "undo_blocked");
            var anyCompleted = items.Any(i => i.State == "completed");
            batch.State = anyBlocked ? "undo_partial" : anyCompleted ? "completed" : "undone";
            batch.Error = anyBlocked ? "some items could not be undone" : null;
            batch.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            return Resp<OrganizeBatchView>.Ok(ToView(batch, groups, items));
        }
        catch (DbUpdateConcurrencyException)
        {
            return Resp<OrganizeBatchView>.Fail("batch changed concurrently", RespCodes.Conflict);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>撤销前复核：目标身份未变（存在、大小、修改时间、媒体文件路径仍指向目标）且原路径空闲。</summary>
    private sealed record PathRow(long Id, string Path);

    private string? UndoCheck(
        MediaOrganizeItem item,
        Dictionary<long, MediaFile> mediaFiles,
        List<PathRow> allPaths)
    {
        if (!_mount.Root.FileExists(new UPath(item.Target)))
            return MediaOrganizeReasons.TargetChanged;
        long size, stamp;
        try
        {
            size = _mount.Root.GetFileLength(new UPath(item.Target));
            stamp = _mount.Root.GetLastWriteTime(new UPath(item.Target)).ToUniversalTime().Ticks;
        }
        catch (Exception)
        {
            return MediaOrganizeReasons.TargetChanged;
        }
        if (size != item.Size || stamp != item.Stamp) return MediaOrganizeReasons.TargetChanged;
        if (item.Role == "video")
        {
            if (item.FileId is not long fid || !mediaFiles.TryGetValue(fid, out var file) ||
                !string.Equals(file.Path, item.Target, StringComparison.OrdinalIgnoreCase))
                return MediaOrganizeReasons.TargetChanged;
        }
        if (!string.Equals(item.Source, item.Target, StringComparison.OrdinalIgnoreCase))
        {
            if (_mount.Root.FileExists(new UPath(item.Source)) || _mount.Root.DirectoryExists(new UPath(item.Source)))
                return MediaOrganizeReasons.SourceOccupied;
            var other = allPaths.FirstOrDefault(p => p.Id != (item.FileId ?? -1) &&
                string.Equals(p.Path, item.Source, StringComparison.OrdinalIgnoreCase));
            if (other is not null) return MediaOrganizeReasons.SourceOccupied;
        }
        return null;
    }

    // ==================================================================
    // 启动对账
    // ==================================================================

    public async Task RecoverAsync(CancellationToken ct = default)
    {
        using var maintenance = _maintenance?.TryEnterBackgroundOperation();
        if (_maintenance is not null && maintenance is null) throw new InvalidOperationException("maintenance; defer organize recovery");
        using var rootLease = MediaRootOwnershipLease.TryRead(_db);
        if (rootLease is null) throw new InvalidOperationException("library roots busy; defer organize recovery");
        var roots = await MediaActiveRootResolver.CaptureAsync(_db, ct);
        await Gate.WaitAsync(ct);
        try
        {
            var batches = await _db.Set<MediaOrganizeBatch>()
                .Where(b => b.State == "running" || b.State == "undoing").ToListAsync(ct);
            foreach (var batch in batches)
            {
                using var libraryLease = MediaLibraryLease.TryAcquire(_db, batch.LibraryId);
                if (libraryLease is null) throw new InvalidOperationException("library busy; defer organize recovery");
                var batchBound = await BindingMatchesAsync(batch, [], ct);
                var groups = await _db.Set<MediaOrganizeGroup>().Where(g => g.BatchId == batch.Id).OrderBy(g => g.Ordinal).ToListAsync(ct);
                var items = await _db.Set<MediaOrganizeItem>().Where(i => i.BatchId == batch.Id).OrderBy(i => i.Id).ToListAsync(ct);
                var fileIds = items.Where(i => i.FileId is not null).Select(i => i.FileId!.Value).Distinct().ToList();
                var mediaFiles = await _db.MediaFiles.Where(f => fileIds.Contains(f.Id) &&
                    _db.MediaItems.Any(i => i.Id == f.ItemId && i.LibraryId == batch.LibraryId))
                    .ToDictionaryAsync(f => f.Id, ct);

                if (batch.State == "running")
                {
                    foreach (var group in groups.Where(g => g.State is "running" or "ready"))
                    {
                        foreach (var item in items.Where(i => i.GroupId == group.Id))
                        {
                            if (item.State == "moving")
                            {
                                if (batchBound && await BindingMatchesAsync(batch, [item.Source, item.Target], ct) &&
                                    roots.OwnsForMutation(batch.LibraryId, item.Source) &&
                                    roots.OwnsForMutation(batch.LibraryId, item.Target) &&
                                    (item.Role != "video" || item.FileId is long vid &&
                                        mediaFiles.TryGetValue(vid, out var indexed) &&
                                        (indexed.Path == item.Source || indexed.Path == item.Target)) &&
                                    ConfirmMovedIdentity(item))
                                {
                                    if (item.Role == "video" && item.FileId is long fid && mediaFiles.TryGetValue(fid, out var file))
                                        file.Path = item.Target;
                                    item.State = "completed";
                                    item.Error = null;
                                }
                                else
                                {
                                    item.State = "failed";
                                    item.Error = MediaOrganizeReasons.Interrupted;
                                }
                            }
                            else if (item.State == "pending")
                            {
                                item.State = "stopped";
                                item.Error = MediaOrganizeReasons.Interrupted;
                            }
                            item.UpdatedAt = DateTimeOffset.UtcNow;
                        }
                        var allDone = items.Where(i => i.GroupId == group.Id).All(i => i.State == "completed");
                        group.State = allDone ? "completed" : "failed";
                        group.Reason = allDone ? null : MediaOrganizeReasons.Interrupted;
                        group.Detail = allDone ? null : "interrupted; verify files before retrying";
                        group.UpdatedAt = DateTimeOffset.UtcNow;
                    }
                    var completed = groups.Count(g => g.State == "completed");
                    var failed = groups.Count(g => g.State == "failed");
                    batch.State = failed == 0 ? "completed" : completed > 0 ? "partial" : "failed";
                    batch.Error = failed == 0 ? null : MediaOrganizeReasons.Interrupted;
                }
                else // undoing
                {
                    foreach (var group in groups.Where(g => g.State is "completed" or "failed" or "partial" or "undo_blocked"))
                    {
                        var touched = false;
                        foreach (var item in items.Where(i => i.GroupId == group.Id && i.State == "restoring"))
                        {
                            touched = true;
                            if (batchBound && await BindingMatchesAsync(batch, [item.Source, item.Target], ct) &&
                                roots.OwnsForMutation(batch.LibraryId, item.Source) &&
                                roots.OwnsForMutation(batch.LibraryId, item.Target) &&
                                (item.Role != "video" || item.FileId is long vid &&
                                        mediaFiles.TryGetValue(vid, out var indexed) &&
                                        (indexed.Path == item.Source || indexed.Path == item.Target)) &&
                                ConfirmRestoredIdentity(item))
                            {
                                if (item.Role == "video" && item.FileId is long fid && mediaFiles.TryGetValue(fid, out var file))
                                    file.Path = item.Source;
                                item.State = "undone";
                                item.Error = null;
                            }
                            else
                            {
                                item.State = "undo_blocked";
                                item.Error = MediaOrganizeReasons.Interrupted;
                            }
                            item.UpdatedAt = DateTimeOffset.UtcNow;
                        }
                        if (!touched) continue;
                        var groupItems = items.Where(i => i.GroupId == group.Id).ToList();
                        var remaining = groupItems.Any(i => i.State == "completed");
                        var blocked = groupItems.Any(i => i.State == "undo_blocked");
                        group.State = blocked ? "undo_blocked" : remaining ? group.State : "undone";
                        group.UpdatedAt = DateTimeOffset.UtcNow;
                    }
                    batch.State = groups.Any(g => g.State == "undo_blocked") ? "undo_partial"
                        : items.Any(i => i.State == "completed") ? "completed" : "undone";
                }
                batch.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(ct);
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    private bool ConfirmMovedIdentity(MediaOrganizeItem item)
    {
        try
        {
            if (!_mount.Root.FileExists(new UPath(item.Target))) return false;
            if (_mount.Root.FileExists(new UPath(item.Source))) return false;
            return _mount.Root.GetFileLength(new UPath(item.Target)) == item.Size &&
                _mount.Root.GetLastWriteTime(new UPath(item.Target)).ToUniversalTime().Ticks == item.Stamp;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private bool ConfirmRestoredIdentity(MediaOrganizeItem item)
    {
        try
        {
            if (!_mount.Root.FileExists(new UPath(item.Source))) return false;
            if (_mount.Root.FileExists(new UPath(item.Target))) return false;
            return _mount.Root.GetFileLength(new UPath(item.Source)) == item.Size &&
                _mount.Root.GetLastWriteTime(new UPath(item.Source)).ToUniversalTime().Ticks == item.Stamp;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ==================================================================
    // 映射与路径工具
    // ==================================================================

    private static OrganizeBatchView ToView(MediaOrganizeBatch batch, List<MediaOrganizeGroup> groups, List<MediaOrganizeItem> items)
    {
        var itemViews = items.Select(i => new OrganizeItemView
        {
            Id = i.Id,
            BatchId = i.BatchId,
            GroupId = i.GroupId,
            FileId = i.FileId,
            Role = i.Role,
            Source = i.Source,
            Target = i.Target,
            Size = i.Size,
            Stamp = i.Stamp,
            Storage = i.Storage,
            StorageVersion = i.StorageVersion,
            State = i.State,
            Error = i.Error,
            UpdatedAt = i.UpdatedAt,
        }).ToList();
        var byGroup = itemViews.GroupBy(i => i.GroupId).ToDictionary(g => g.Key, g => g.ToList());
        var groupViews = groups.OrderBy(g => g.Ordinal).Select(g => new OrganizeGroupView
        {
            Id = g.Id,
            BatchId = g.BatchId,
            Ordinal = g.Ordinal,
            Label = g.Label,
            State = g.State,
            Reason = g.Reason,
            Detail = g.Detail,
            UpdatedAt = g.UpdatedAt,
            Items = byGroup.GetValueOrDefault(g.Id) ?? [],
        }).ToList();
        return new OrganizeBatchView
        {
            Id = batch.Id,
            LibraryId = batch.LibraryId,
            Preset = batch.Preset,
            Pattern = batch.Pattern,
            Revision = batch.Revision,
            State = batch.State,
            Error = batch.Error,
            CreatedAt = batch.CreatedAt,
            UpdatedAt = batch.UpdatedAt,
            ReadyGroups = groupViews.Count(g => g.State == "ready"),
            ConflictGroups = groupViews.Count(g => g.State == "conflict"),
            SkippedGroups = groupViews.Count(g => g.State == "skipped"),
            ItemCount = itemViews.Count,
            Groups = groupViews,
        };
    }

    private static OrganizeBatchSummary ToSummary(MediaOrganizeBatch batch, List<MediaOrganizeGroup> groups, int itemCount)
        => new()
        {
            Id = batch.Id,
            LibraryId = batch.LibraryId,
            Preset = batch.Preset,
            Pattern = batch.Pattern,
            Revision = batch.Revision,
            State = batch.State,
            Error = batch.Error,
            CreatedAt = batch.CreatedAt,
            UpdatedAt = batch.UpdatedAt,
            ReadyGroups = groups.Count(g => g.State == "ready"),
            ConflictGroups = groups.Count(g => g.State == "conflict"),
            SkippedGroups = groups.Count(g => g.State == "skipped"),
            ItemCount = itemCount,
        };

    private static string NormalizeDir(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        var norm = path.Replace('\\', '/').TrimEnd('/');
        if (norm.Length == 0) return string.Empty;
        return norm.StartsWith('/') ? norm : "/" + norm;
    }

    private static string DirOf(string path)
    {
        var idx = path.LastIndexOf('/');
        return idx <= 0 ? "/" : path[..idx];
    }

    private static bool IsSafePath(string path)
        => path.StartsWith('/') && !path.Contains('\\') &&
            (path == "/" || path.Split('/').Skip(1).All(part =>
                part.Length > 0 && part is not ("." or "..") && !part.Contains(':') && part == part.Trim()));

    private static bool Under(string path, string root)
    {
        var cleanRoot = root.TrimEnd('/');
        if (cleanRoot.Length == 0) return path.StartsWith('/');
        return path.Equals(cleanRoot, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(cleanRoot + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static string Truncate(string? value, int max)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return value.Length <= max ? value : value[..max];
    }
}
