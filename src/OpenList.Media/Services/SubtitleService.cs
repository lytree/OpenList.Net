using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;

using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Services;

/// <summary>
/// 字幕服务：汇总所有已配置的字幕 provider 搜索结果，并把选中的字幕写回媒体目录。
/// 字幕文件名与视频同名（<c>影片.zh-cn.srt</c>），Jellyfin/Kodi/播放器均可自动加载。
/// </summary>
public sealed class SubtitleService : ISubtitleService
{
    private static readonly User WriterUser = User.System("media-subtitle");

    private readonly OpenListDbContext _db;
    private readonly IMediaLibraryService _libraries;
    private readonly IFileSystemService _fs;
    private readonly IEnumerable<ISubtitleProvider> _providers;
    private readonly MountService? _mounts;

    /// <summary>创建字幕服务实例。</summary>
    public SubtitleService(OpenListDbContext db, IMediaLibraryService libraries, IFileSystemService fs,
        IEnumerable<ISubtitleProvider> providers, MountService? mounts = null)
    {
        _db = db;
        _libraries = libraries;
        _fs = fs;
        _providers = providers;
        _mounts = mounts;
    }

    /// <inheritdoc />
    public async Task<Resp<List<SubtitleCandidate>>> SearchAsync(string title, int? year, string language, CancellationToken ct = default)
    {
        var results = new List<SubtitleCandidate>();
        foreach (var provider in _providers)
        {
            if (!await provider.IsConfiguredAsync(ct)) continue;
            try
            {
                results.AddRange(await provider.SearchAsync(title, year, language, ct));
            }
            catch (Exception)
            {
                // 单个字幕源失败不影响其他源。
            }
        }
        return Resp<List<SubtitleCandidate>>.Ok(results.OrderByDescending(c => c.Downloads).Take(50).ToList());
    }

    /// <inheritdoc />
    public async Task<Resp<string>> DownloadToMediaAsync(long itemId, SubtitleCandidate candidate, User user, CancellationToken ct = default)
    {
        var item = await _db.MediaItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null) return Resp<string>.Fail("item not found", RespCodes.NotFound);
        if (!_libraries.CanSeeItem(user, item)) return Resp<string>.Fail("permission denied", 403);
        if (!user.IsAdmin())
            return Resp<string>.Fail("permission denied", 403);

        var readable = await MediaRootReadScope.CaptureAsync(_db, _mounts, ct);
        var files = await _db.MediaFiles.AsNoTracking().Where(f => f.ItemId == itemId).OrderBy(f => f.Path).ToListAsync(ct);
        var sourcePaths=await PluginLandingQuarantine.AllowedReadPathsAsync(_db,_mounts,files.Select(f=>f.Path),ct);
        var file = files.FirstOrDefault(f => readable.AllowsOwnedFile(item.LibraryId, f.Path)&&sourcePaths?.Contains(f.Path)==true);
        if (file is null) return Resp<string>.Fail("no media file for this item", RespCodes.NotFound);

        var provider = _providers.FirstOrDefault(p => p.Name == InferProvider(candidate));
        if (provider is null) return Resp<string>.Fail("subtitle provider not available", RespCodes.BadRequest);

        var bytes = await provider.DownloadAsync(candidate, ct);
        if (bytes is null || bytes.Length == 0) return Resp<string>.Fail("subtitle download failed", 502);

        var dir = file.Path[..file.Path.LastIndexOf('/')];
        var baseName = Path.GetFileNameWithoutExtension(file.Path);
        var lang = string.IsNullOrWhiteSpace(candidate.Language) ? "und" : candidate.Language.ToLowerInvariant();
        var path = $"{dir}/{baseName}.{lang}.{candidate.Format}";

        using var rootLease = MediaRootOwnershipLease.TryRead(_db);
        if (rootLease is null || !(await MediaRootReadScope.CaptureAsync(_db, _mounts, ct)).AllowsOwnedFile(item.LibraryId, path)||
            !await PluginLandingQuarantine.AllowsReadPathAsync(_db,_mounts,path,ct))
            return Resp<string>.Fail("source unavailable", RespCodes.NotFound);
        try
        {
            using var ms = new MemoryStream(bytes);
            var resp = await _fs.PutStreamAsync(path, ms, WriterUser, ct);
            return resp.Code == 200
                ? Resp<string>.Ok(path)
                : Resp<string>.Fail("failed to write subtitle file", 500);
        }
        catch (Exception ex)
        {
            return Resp<string>.Fail(ex.Message, 500);
        }
    }

    /// <summary>根据候选标识推断 provider（当前约定 id 为纯数字时属于 OpenSubtitles）。</summary>
    private static string InferProvider(SubtitleCandidate candidate)
        => long.TryParse(candidate.Id, out _) ? "opensubtitles" : "opensubtitles";

    /// <summary>可播放的字幕扩展名（小写无点判定前先补齐点）。</summary>
    private static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".srt", ".ass", ".ssa", ".vtt", ".sub",
    };

    /// <summary>单个字幕文件读取上限（正常字幕远小于 1 MB）。</summary>
    private const long MaxSubtitleBytes = 10 * 1024 * 1024;

    /// <summary>目录列举每页条数。</summary>
    private const int ListPageSize = 200;

    /// <inheritdoc />
    public async Task<Resp<List<ItemSubtitleFile>>> ListFilesAsync(
        long itemId, User user, CancellationToken ct = default)
    {
        var item = await _db.MediaItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null) return Resp<List<ItemSubtitleFile>>.Fail("item not found", RespCodes.NotFound);
        if (!await _libraries.CanSeeItemAsync(user, item, ct))
            return Resp<List<ItemSubtitleFile>>.Fail("item not found", RespCodes.NotFound);

        var files = await _db.MediaFiles.AsNoTracking()
            .Where(f => f.ItemId == itemId)
            .OrderBy(f => f.Path)
            .ToListAsync(ct);
        var readable = await MediaRootReadScope.CaptureAsync(_db, _mounts, ct);
        var bindings=_libraries is MediaLibraryService graph?await graph.GraphBindingsAsync(user,itemId,ct):null;
        var registered=files.ToList();
        var sourcePaths=await PluginLandingQuarantine.AllowedReadPathsAsync(_db,_mounts,files.Select(f=>f.Path),ct);
        files = files.Where(f => readable.AllowsOwnedFile(item.LibraryId, f.Path) && sourcePaths?.Contains(f.Path)==true && (bindings==null || bindings.ContainsKey(f.Id))).ToList();
        if (files.Count == 0) return Resp<List<ItemSubtitleFile>>.Ok([]);

        var result = new List<ItemSubtitleFile>();
        foreach (var dir in files.Select(f => DirectoryOf(f.Path)).Distinct(StringComparer.Ordinal))
        {
            var videos = files.Where(f => string.Equals(DirectoryOf(f.Path), dir, StringComparison.Ordinal)).ToList();
            var entries = await ListDirectoryAsync(dir, ct);
            var entryPaths=await PluginLandingQuarantine.AllowedReadPathsAsync(_db,_mounts,entries.Where(e=>!e.IsDir&&SubtitleExtensions.Contains(Path.GetExtension(e.Name))).Select(e=>JoinPath(dir,e.Name)),ct);
            foreach (var entry in entries)
            {
                if (entry.IsDir || !readable.AllowsOwnedFile(item.LibraryId, JoinPath(dir, entry.Name))||entryPaths?.Contains(JoinPath(dir,entry.Name))!=true) continue;
                var extension = Path.GetExtension(entry.Name);
                if (!SubtitleExtensions.Contains(extension)) continue;

                var subtitleBase = Path.GetFileNameWithoutExtension(entry.Name);
                // 同名字幕优先；否则「字幕名以视频名开头」（影片.zh-CN.srt）；再否则同目录第一个视频。
                var video = videos.FirstOrDefault(v =>
                        string.Equals(Path.GetFileNameWithoutExtension(v.Path), subtitleBase, StringComparison.OrdinalIgnoreCase))
                    ?? videos.FirstOrDefault(v =>
                        subtitleBase.StartsWith(Path.GetFileNameWithoutExtension(v.Path), StringComparison.OrdinalIgnoreCase))
                    ?? videos.FirstOrDefault();

                if(bindings!=null)
                {
                    var path=JoinPath(dir,entry.Name);
                    if(_mounts==null||!MediaScanRootPlan.IsCanonicalPath(path)||!MediaCleanupService.NoLocalLink(_mounts,path,false))continue;
                    var owners=registered.Where(v=>DirectoryOf(v.Path)==dir &&
                        (string.Equals(Path.GetFileNameWithoutExtension(v.Path),subtitleBase,StringComparison.OrdinalIgnoreCase) ||
                        subtitleBase.StartsWith(Path.GetFileNameWithoutExtension(v.Path)+".",StringComparison.OrdinalIgnoreCase))).ToList();
                    if(owners.Count!=1||!bindings.ContainsKey(owners[0].Id))continue;
                    video=owners[0];
                }
                result.Add(new ItemSubtitleFile
                {
                    Path = JoinPath(dir, entry.Name),
                    Name = entry.Name,
                    Format = extension.TrimStart('.').ToLowerInvariant(),
                    VideoPath = video?.Path,
                });
            }
        }

        return Resp<List<ItemSubtitleFile>>.Ok(
            result.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <inheritdoc />
    public async Task<Resp<byte[]>> ReadFileAsync(
        long itemId, string path, User user, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Resp<byte[]>.Fail("file is required", RespCodes.BadRequest);

        var item = await _db.MediaItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null) return Resp<byte[]>.Fail("item not found", RespCodes.NotFound);
        if (!await _libraries.CanSeeItemAsync(user, item, ct))
            return Resp<byte[]>.Fail("item not found", RespCodes.NotFound);

        var normalized = path.Trim();
        if(_libraries is MediaLibraryService graph&&await graph.GraphManagedAsync(itemId,ct))
        {
            if(_mounts==null||!MediaScanRootPlan.IsCanonicalPath(normalized)||!MediaCleanupService.NoLocalLink(_mounts,normalized,false))
                return Resp<byte[]>.Fail("subtitle not found",RespCodes.NotFound);
            using var lease=MediaRootOwnershipLease.TryRead(_db);
            if(lease==null)return Resp<byte[]>.Fail("subtitle not found",RespCodes.NotFound);
            var approved=(await ListFilesAsync(itemId,user,ct)).Data;
            if(approved?.Any(s=>s.Path==normalized)!=true)return Resp<byte[]>.Fail("subtitle not found",RespCodes.NotFound);
            try
            {
                await using var opened=_mounts.Root.OpenFile(new OpenList.Vfs.UPath(normalized),FileMode.Open,FileAccess.Read,FileShare.Read);
                if(opened.Length>MaxSubtitleBytes||opened.Length<0)return Resp<byte[]>.Fail("subtitle not found",RespCodes.NotFound);
                var fresh=(await ListFilesAsync(itemId,user,ct)).Data;
                if(fresh?.Any(s=>s.Path==normalized)!=true)return Resp<byte[]>.Fail("subtitle not found",RespCodes.NotFound);
                using var bytes=new MemoryStream();
                await opened.CopyToAsync(bytes,ct);
                return Resp<byte[]>.Ok(bytes.ToArray());
            }
            catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or ArgumentException)
            {return Resp<byte[]>.Fail("subtitle not found",RespCodes.NotFound);}
        }
        var files = await _db.MediaFiles.AsNoTracking()
            .Where(f => f.ItemId == itemId)
            .Select(f => f.Path)
            .ToListAsync(ct);
        var readable = await MediaRootReadScope.CaptureAsync(_db, _mounts, ct);
        var allowedPaths=await PluginLandingQuarantine.AllowedReadPathsAsync(_db,_mounts,files.Append(normalized),ct);
        if (!readable.AllowsOwnedFile(item.LibraryId, normalized)||allowedPaths?.Contains(normalized)!=true)
            return Resp<byte[]>.Fail("subtitle not found", RespCodes.NotFound);
        var allowedDirs = files.Where(f => readable.AllowsOwnedFile(item.LibraryId, f)&&allowedPaths?.Contains(f)==true)
            .Select(DirectoryOf)
            .ToHashSet(StringComparer.Ordinal);
        if (!allowedDirs.Contains(DirectoryOf(normalized)) || !SubtitleExtensions.Contains(Path.GetExtension(normalized)))
            return Resp<byte[]>.Fail("subtitle not found", RespCodes.NotFound);

        var read = await _fs.ReadFileAsync(normalized, MaxSubtitleBytes, WriterUser, ct);
        if (read.Code != 200 || read.Data is null)
            return Resp<byte[]>.Fail("subtitle not found", RespCodes.NotFound);
        return Resp<byte[]>.Ok(read.Data);
    }

    /// <summary>逐页列举目录（VFS 列表默认 30 条/页，字幕目录往往不止一页）。</summary>
    private async Task<List<Obj>> ListDirectoryAsync(string dir, CancellationToken ct)
    {
        var all = new List<Obj>();
        var page = 1;
        while (true)
        {
            var resp = await _fs.ListAsync(
                new FsListReq { Path = dir, Page = page, PerPage = ListPageSize }, WriterUser, ct);
            if (resp.Code != 200 || resp.Data is null) break;
            all.AddRange(resp.Data.Content);
            if (resp.Data.Content.Count == 0 || page * ListPageSize >= resp.Data.Total) break;
            page++;
        }
        return all;
    }

    /// <summary>路径的所在目录（VFS 用 <c>/</c> 分隔）。</summary>
    private static string DirectoryOf(string path)
    {
        var index = path.LastIndexOf('/');
        return index <= 0 ? "/" : path[..index];
    }

    /// <summary>拼接目录与文件名（避免根目录出现双斜杠）。</summary>
    private static string JoinPath(string dir, string name)
        => dir == "/" ? "/" + name : dir.TrimEnd('/') + "/" + name;
}
