using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Services;

/// <summary>
/// 弹幕服务：本地弹幕文件与 B 站在线拉取。
/// <para>
/// 本地这一半与 <see cref="SubtitleService"/> 同构：只认条目文件所在目录、只认白名单扩展名，
/// 避免变成任意路径读取接口。区别是弹幕文件不在 <c>media_files</c> 里（扫描只收视频），
/// 所以不能借 <c>/stream</c> 代理，必须像字幕一样由服务层读文本。
/// </para>
/// </summary>
public sealed class DanmakuService : IDanmakuService
{
    private static readonly User ReaderUser = User.System("media-danmaku");

    /// <summary>弹幕文件扩展名（B 站导出的是 XML，自己整理的多半是 JSON）。</summary>
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".xml", ".json",
    };

    /// <summary>单个弹幕文件读取上限：热门视频的 XML 也就几 MB，16 MB 足够兜底。</summary>
    private const long MaxBytes = 16 * 1024 * 1024;

    /// <summary>目录列举每页条数（VFS 默认 30 条/页）。</summary>
    private const int ListPageSize = 200;

    private static readonly Regex BvPattern = new("BV[0-9A-Za-z]{10}", RegexOptions.Compiled);
    private static readonly Regex AvPattern = new(@"av(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PagePattern = new(@"[\?&]p=(\d+)", RegexOptions.Compiled);

    private readonly OpenListDbContext _db;
    private readonly IMediaLibraryService _libraries;
    private readonly IFileSystemService _fs;
    private readonly IHttpClientFactory _http;
    private readonly MountService? _mounts;

    /// <summary>创建弹幕服务实例。</summary>
    public DanmakuService(OpenListDbContext db, IMediaLibraryService libraries, IFileSystemService fs,
        IHttpClientFactory http, MountService? mounts = null)
    {
        _db = db;
        _libraries = libraries;
        _fs = fs;
        _http = http;
        _mounts = mounts;
    }

    /// <inheritdoc />
    public async Task<Resp<List<ItemDanmakuFile>>> ListFilesAsync(
        long itemId, User user, CancellationToken ct = default)
    {
        var item = await _db.MediaItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null) return Resp<List<ItemDanmakuFile>>.Fail("item not found", RespCodes.NotFound);
        if (!await _libraries.CanSeeItemAsync(user, item, ct))
            return Resp<List<ItemDanmakuFile>>.Fail("item not found", RespCodes.NotFound);

        var files = await _db.MediaFiles.AsNoTracking()
            .Where(f => f.ItemId == itemId)
            .OrderBy(f => f.Path)
            .ToListAsync(ct);
        var readable = await MediaRootReadScope.CaptureAsync(_db, _mounts, ct);
        var allowedPaths=await PluginLandingQuarantine.AllowedReadPathsAsync(_db,_mounts,files.Select(f=>f.Path),ct);
        files = files.Where(f => readable.AllowsOwnedFile(item.LibraryId, f.Path)&&allowedPaths?.Contains(f.Path)==true).ToList();
        if (files.Count == 0) return Resp<List<ItemDanmakuFile>>.Ok([]);

        var result = new List<ItemDanmakuFile>();
        foreach (var dir in files.Select(f => DirectoryOf(f.Path)).Distinct(StringComparer.Ordinal))
        {
            var videos = files.Where(f => string.Equals(DirectoryOf(f.Path), dir, StringComparison.Ordinal)).ToList();
            var entries=await ListDirectoryAsync(dir,ct);
            var entryPaths=await PluginLandingQuarantine.AllowedReadPathsAsync(_db,_mounts,entries.Where(e=>!e.IsDir&&Extensions.Contains(Path.GetExtension(e.Name))).Select(e=>JoinPath(dir,e.Name)),ct);
            foreach (var entry in entries)
            {
                if (entry.IsDir || !readable.AllowsOwnedFile(item.LibraryId, JoinPath(dir, entry.Name))||entryPaths?.Contains(JoinPath(dir,entry.Name))!=true) continue;
                var extension = Path.GetExtension(entry.Name);
                if (!Extensions.Contains(extension)) continue;

                // 同目录里可能有 NFO / 元数据 XML，只收「名字以某个视频名开头」或明说是弹幕的。
                var stem = Path.GetFileNameWithoutExtension(entry.Name);
                var video = videos.FirstOrDefault(v => StartsWithVideoName(stem, v.Path));
                if (video is null && !LooksLikeDanmaku(entry.Name)) continue;

                result.Add(new ItemDanmakuFile
                {
                    Path = JoinPath(dir, entry.Name),
                    Name = entry.Name,
                    Format = extension.TrimStart('.').ToLowerInvariant(),
                    VideoPath = video?.Path,
                });
            }
        }

        return Resp<List<ItemDanmakuFile>>.Ok(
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
        var files = await _db.MediaFiles.AsNoTracking()
            .Where(f => f.ItemId == itemId)
            .Select(f => f.Path)
            .ToListAsync(ct);
        var readable = await MediaRootReadScope.CaptureAsync(_db, _mounts, ct);
        var allowedPaths=await PluginLandingQuarantine.AllowedReadPathsAsync(_db,_mounts,files.Append(normalized),ct);
        if (!readable.AllowsOwnedFile(item.LibraryId, normalized)||allowedPaths?.Contains(normalized)!=true)
            return Resp<byte[]>.Fail("danmaku not found", RespCodes.NotFound);
        var allowedDirs = files.Where(f => readable.AllowsOwnedFile(item.LibraryId, f)&&allowedPaths?.Contains(f)==true).Select(DirectoryOf).ToHashSet(StringComparer.Ordinal);
        if (!allowedDirs.Contains(DirectoryOf(normalized))
            || !Extensions.Contains(Path.GetExtension(normalized)))
            return Resp<byte[]>.Fail("danmaku not found", RespCodes.NotFound);

        var read = await _fs.ReadFileAsync(normalized, MaxBytes, ReaderUser, ct);
        if (read.Code != 200 || read.Data is null)
            return Resp<byte[]>.Fail("danmaku not found", RespCodes.NotFound);
        return Resp<byte[]>.Ok(read.Data);
    }

    /// <inheritdoc />
    public async Task<Resp<string>> FetchBiliAsync(string input, int page, CancellationToken ct = default)
    {
        var target = input?.Trim() ?? "";
        if (target.Length == 0) return Resp<string>.Fail("input is required", RespCodes.BadRequest);

        var bv = BvPattern.Match(target);
        var av = AvPattern.Match(target);
        if (!bv.Success && !av.Success)
            return Resp<string>.Fail("未能识别 BV 号或 av 号", RespCodes.BadRequest);

        // 链接里的 `?p=2` 就是分 P：调用方没显式给页码时以链接为准。
        if (page <= 1)
        {
            var fromQuery = PagePattern.Match(target);
            if (fromQuery.Success && int.TryParse(fromQuery.Groups[1].Value, out var parsed)) page = parsed;
        }
        if (page < 1) page = 1;

        var client = _http.CreateClient("bilibili");
        var query = bv.Success ? $"bvid={bv.Value}" : $"aid={av.Groups[1].Value}";

        string title;
        long cid;
        try
        {
            var viewJson = await client.GetStringAsync(
                $"https://api.bilibili.com/x/web-interface/view?{query}", ct);
            using var doc = JsonDocument.Parse(viewJson);
            var root = doc.RootElement;
            if (root.GetProperty("code").GetInt32() != 0)
                return Resp<string>.Fail(
                    root.TryGetProperty("message", out var m) ? m.GetString() ?? "拉取失败" : "拉取失败", 502);

            var data = root.GetProperty("data");
            title = data.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
            var pages = data.GetProperty("pages");
            var index = Math.Min(page, pages.GetArrayLength()) - 1;
            if (index < 0) return Resp<string>.Fail("该视频没有分 P", RespCodes.NotFound);
            cid = pages[index].GetProperty("cid").GetInt64();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Resp<string>.Fail($"拉取失败：{ex.Message}", 502);
        }

        string xml;
        try
        {
            xml = await client.GetStringAsync($"https://comment.bilibili.com/{cid}.xml", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Resp<string>.Fail($"拉取弹幕失败：{ex.Message}", 502);
        }

        if (!xml.Contains("<d ", StringComparison.Ordinal))
            return Resp<string>.Fail($"《{title}》这一集没有弹幕", RespCodes.NotFound);

        return Resp<string>.Ok(xml);
    }

    /// <inheritdoc />
    public async Task<Resp<string>> SaveBiliAsync(
        long itemId, string input, int page, string? videoPath, User user, CancellationToken ct = default)
    {
        var item = await _db.MediaItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == itemId, ct);
        if (item is null) return Resp<string>.Fail("item not found", RespCodes.NotFound);
        if (!await _libraries.CanSeeItemAsync(user, item, ct))
            return Resp<string>.Fail("item not found", RespCodes.NotFound);

        var files = await _db.MediaFiles.AsNoTracking()
            .Where(f => f.ItemId == itemId)
            .Select(f => f.Path)
            .ToListAsync(ct);
        var readable = await MediaRootReadScope.CaptureAsync(_db, _mounts, ct);
        var sourcePaths=await PluginLandingQuarantine.AllowedReadPathsAsync(_db,_mounts,files,ct);
        files = files.Where(f => readable.AllowsOwnedFile(item.LibraryId, f)&&sourcePaths?.Contains(f)==true).ToList();
        if (files.Count == 0 || !string.IsNullOrWhiteSpace(videoPath) && !files.Contains(videoPath.Trim(), StringComparer.Ordinal))
            return Resp<string>.Fail("no media file for this item", RespCodes.NotFound);

        // 正在播的那个文件优先（多文件条目里弹幕必须挂在对应那一集上），
        // 没传或者不在清单里就退回字典序第一个。
        var trimmed = videoPath?.Trim();
        var target = !string.IsNullOrWhiteSpace(trimmed) && files.Contains(trimmed!, StringComparer.Ordinal)
            ? trimmed!
            : files.OrderBy(f => f, StringComparer.Ordinal).First();

        var stem = Path.GetFileNameWithoutExtension(target);
        if (stem.Length == 0) return Resp<string>.Fail("invalid media path", RespCodes.BadRequest);
        var path = JoinPath(DirectoryOf(target), $"{stem}.danmaku.xml");

        var fetched = await FetchBiliAsync(input, page, ct);
        if (fetched.Code != 200 || fetched.Data is null) return fetched;

        // 用调用者身份写盘：没有写权限的账号在这一步被 IFileSystemService 拦住。
        using var rootLease = MediaRootOwnershipLease.TryRead(_db);
        if (rootLease is null || !(await MediaRootReadScope.CaptureAsync(_db, _mounts, ct)).AllowsOwnedFile(item.LibraryId, path)||
            !await PluginLandingQuarantine.AllowsReadPathAsync(_db,_mounts,path,ct))
            return Resp<string>.Fail("source unavailable", RespCodes.NotFound);
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(fetched.Data));
        var written = await _fs.PutStreamAsync(path, ms, user, ct);
        if (written.Code != 200) return Resp<string>.Fail(written.Message, written.Code);
        return Resp<string>.Ok(path);
    }

    /// <summary>视频名与弹幕文件主名是否同源（`影片.xml` / `影片.danmaku.xml` 都算）。</summary>
    private static bool StartsWithVideoName(string stem, string videoPath)
    {
        var videoStem = Path.GetFileNameWithoutExtension(videoPath);
        if (videoStem.Length == 0) return false;
        return stem.StartsWith(videoStem, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>名字里明说是弹幕的（与视频名不同源时也认，例如 `弹幕.xml`）。</summary>
    private static bool LooksLikeDanmaku(string name)
        => name.Contains("danmaku", StringComparison.OrdinalIgnoreCase)
           || name.Contains("弹幕", StringComparison.Ordinal);

    /// <summary>逐页列举目录（VFS 列表默认 30 条/页）。</summary>
    private async Task<List<Obj>> ListDirectoryAsync(string dir, CancellationToken ct)
    {
        var all = new List<Obj>();
        var page = 1;
        while (true)
        {
            var resp = await _fs.ListAsync(
                new FsListReq { Path = dir, Page = page, PerPage = ListPageSize }, ReaderUser, ct);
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
