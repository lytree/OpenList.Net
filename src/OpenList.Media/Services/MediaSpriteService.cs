using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenList.Core.Drivers;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Services;
using OpenList.Infrastructure.Thumbnails;
using OpenList.Vfs;
using SkiaSharp;

namespace OpenList.Media.Services;

/// <summary>时间轴精灵图的状态。</summary>
public enum SpriteStatus
{
    /// <summary>生成成功。</summary>
    Ok = 0,
    /// <summary>条目 / 文件不存在或不可见。</summary>
    NotFound = 1,
    /// <summary>视频缩略图被关闭 / 类型不支持。</summary>
    Unsupported = 2,
    /// <summary>生成失败（ffmpeg 缺失 / 解码错 / 时长未知）。</summary>
    Failed = 3,
}

/// <summary>精灵图元数据。<paramref name="IntervalSeconds"/> 是相邻两帧的时间间隔（秒）。</summary>
public sealed record SpriteMeta(int Columns, int Rows, int FrameWidth, int FrameHeight, double IntervalSeconds);

/// <summary>精灵图生成结果。</summary>
public sealed record SpriteResult(SpriteStatus Status, string? Reason, byte[]? Data, SpriteMeta? Meta, bool FromCache)
{
    /// <summary>成功。</summary>
    public static SpriteResult Ok(byte[] data, SpriteMeta meta, bool fromCache)
        => new(SpriteStatus.Ok, null, data, meta, fromCache);

    /// <summary>文件不存在。</summary>
    public static SpriteResult NotFound(string reason) => new(SpriteStatus.NotFound, reason, null, null, false);

    /// <summary>不支持。</summary>
    public static SpriteResult Unsupported(string reason) => new(SpriteStatus.Unsupported, reason, null, null, false);

    /// <summary>生成失败。</summary>
    public static SpriteResult Failed(string reason) => new(SpriteStatus.Failed, reason, null, null, false);
}

/// <summary>
/// 时间轴预览精灵图的对外元数据（API 字段为 snake_case）。
/// </summary>
public sealed class SpriteMetaResponse
{
    /// <summary>列数。</summary>
    public int Columns { get; set; }
    /// <summary>行数。</summary>
    public int Rows { get; set; }
    /// <summary>单帧宽度（像素）。</summary>
    [JsonPropertyName("frame_width")]
    public int FrameWidth { get; set; }
    /// <summary>单帧高度（像素）。</summary>
    [JsonPropertyName("frame_height")]
    public int FrameHeight { get; set; }
    /// <summary>相邻帧的间隔（秒）。</summary>
    [JsonPropertyName("interval_seconds")]
    public double IntervalSeconds { get; set; }
    /// <summary>精灵图地址（含访问令牌）。</summary>
    public string Url { get; set; } = string.Empty;
}

/// <summary>
/// 视频时间轴预览精灵图服务。
/// <para>
/// 一次 ffmpeg 调用把整段视频抽成 <b>10×10</b> 的缩略图网格（每帧 160×90），
/// 前端在播放器进度条上悬停时按 `background-position` 取其中一格 —— 一次请求换 100 个预览点，
/// 比逐点向后端要帧省得多。
/// </para>
/// <para>
/// 生成复用缩略图那套外部 ffmpeg 流水线（<see cref="FfmpegTool"/> + <see cref="FfmpegProcessRunner"/>）：
/// 进程内不链接 native 解码器；结果按 `路径+大小+mtime` 缓存在内存里，文件一旦变化自然失效。
/// </para>
/// </summary>
public sealed class MediaSpriteService
{
    /// <summary>网格边长（10×10 = 100 帧）。</summary>
    private const int GridSize = 10;
    /// <summary>单帧宽度。</summary>
    private const int FrameWidth = 160;
    /// <summary>单帧高度。</summary>
    private const int FrameHeight = 90;
    /// <summary>内存缓存条数上限（一张 1600×900 的 JPEG 约 100–200KB）。</summary>
    private const int CacheLimit = 64;
    /// <summary>生成超时。</summary>
    private static readonly TimeSpan GenerateTimeout = TimeSpan.FromSeconds(120);
    /// <summary>从 ffmpeg 的信息输出里抓 <c>Duration: HH:MM:SS.ss</c>。</summary>
    private static readonly Regex DurationRegex = new(
        @"Duration:\s*(\d{2}):(\d{2}):(\d{2}(?:\.\d+)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly IServiceScopeFactory _scopes;
    private readonly MountService _mount;
    private readonly FfmpegTool _ffmpeg;
    private readonly FfmpegProcessRunner _runner;
    private readonly ILogger<MediaSpriteService> _log;

    private readonly ConcurrentDictionary<string, SpriteResult> _cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<SpriteResult>>> _inflight = new(StringComparer.Ordinal);

    /// <summary>创建精灵图服务。</summary>
    public MediaSpriteService(
        IServiceScopeFactory scopes,
        MountService mount,
        FfmpegTool ffmpeg,
        FfmpegProcessRunner runner,
        ILogger<MediaSpriteService> log)
    {
        _scopes = scopes;
        _mount = mount;
        _ffmpeg = ffmpeg;
        _runner = runner;
        _log = log;
    }

    /// <summary>
    /// 生成（或命中缓存）指定视频文件的精灵图。
    /// </summary>
    /// <param name="filePath">文件在 VFS 上的绝对路径。</param>
    /// <param name="knownDurationSeconds">扫描期探测到的时长（秒）；未知时服务自己用 ffprobe 探。</param>
    /// <param name="ct">取消令牌。</param>
    public async Task<SpriteResult> GetAsync(string filePath, int? knownDurationSeconds, CancellationToken ct)
    {
        var options = await ReadOptionsAsync(ct);
        if (!options.Enabled || !options.VideoEnabled) return SpriteResult.Unsupported("disabled");

        if (string.IsNullOrWhiteSpace(filePath)) return SpriteResult.NotFound("not-found");
        var upath = new UPath(filePath);
        if (!_mount.Root.FileExists(upath)) return SpriteResult.NotFound("not-found");
        var entry = _mount.Root.GetFileEntry(upath);

        var key = string.Create(CultureInfo.InvariantCulture,
            $"{entry.Path}|{entry.Length}|{entry.LastWriteTime.ToUniversalTime().Ticks}|{knownDurationSeconds ?? 0}");
        if (_cache.TryGetValue(key, out var cached)) return cached with { FromCache = true };

        var lazy = _inflight.GetOrAdd(
            key,
            _ => new Lazy<Task<SpriteResult>>(
                () => GenerateAsync(key, entry, knownDurationSeconds, options.FfmpegPath),
                LazyThreadSafetyMode.ExecutionAndPublication));
        try
        {
            return await lazy.Value.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (lazy.IsValueCreated && lazy.Value.IsCompleted)
                _inflight.TryRemove(new KeyValuePair<string, Lazy<Task<SpriteResult>>>(key, lazy));
        }
    }

    // Separate experimental path: exact immutable, fast-start MP4 bytes from
    // a verified publication, never the legacy path/URL or shared cache.
    internal async Task<SpriteResult> GetPublishedAsync(byte[] snapshot,int durationSeconds,CancellationToken ct)
    {
        var options=await ReadOptionsAsync(ct);
        if(!options.Enabled||!options.VideoEnabled)return SpriteResult.Unsupported("disabled");
        if(snapshot.Length is <=0 or >32*1024*1024||durationSeconds is <=0 or >1800)
            return SpriteResult.Unsupported("bounded-source");
        var ffmpeg=await _ffmpeg.ResolveAsync(options.FfmpegPath,ct);
        if(ffmpeg==null)return SpriteResult.Failed("ffmpeg-unavailable");
        var interval=Math.Max(0.1,durationSeconds/(double)(GridSize*GridSize));
        var data=await _runner.RunBoundedPipeAsync(ffmpeg.Executable,BuildPublishedArguments(interval),snapshot,
            4*1024*1024,TimeSpan.FromSeconds(30),ct);
        if(data==null||data.Length<5||!data.AsSpan().StartsWith(new byte[]{255,216,255})||
            !data.AsSpan().EndsWith(new byte[]{255,217}))return SpriteResult.Failed("decode-failed");
        using var skData=SKData.CreateCopy(data);
        using var codec=SKCodec.Create(skData);
        if(codec==null||codec.EncodedFormat!=SKEncodedImageFormat.Jpeg||
            codec.Info.Width!=GridSize*FrameWidth||codec.Info.Height!=GridSize*FrameHeight)
            return SpriteResult.Failed("invalid-raster");
        if(codec.FrameCount>1)return SpriteResult.Failed("invalid-raster");
        var info=new SKImageInfo(codec.Info.Width,codec.Info.Height,SKColorType.Bgra8888,SKAlphaType.Premul);
        using var bitmap=new SKBitmap(info);
        if(bitmap.GetPixels()==IntPtr.Zero||codec.GetPixels(info,bitmap.GetPixels())!=SKCodecResult.Success)
            return SpriteResult.Failed("invalid-raster");
        return SpriteResult.Ok(data,new(GridSize,GridSize,FrameWidth,FrameHeight,interval),false);
    }

    internal static List<string> BuildPublishedArguments(double intervalSeconds)
    {
        var fps=(1d/intervalSeconds).ToString("0.######",CultureInfo.InvariantCulture);
        var filter=string.Create(CultureInfo.InvariantCulture,
            $"fps={fps},scale={FrameWidth}:{FrameHeight}:force_original_aspect_ratio=decrease:flags=lanczos,"+
            $"pad={FrameWidth}:{FrameHeight}:(ow-iw)/2:(oh-ih)/2,tile={GridSize}x{GridSize}");
        // Pipe is the only permitted protocol; MOV references and absolute
        // references are disabled, no playlist/auto detection or network input.
        return ["-hide_banner","-nostdin","-loglevel","error","-protocol_whitelist","pipe",
            "-f","mov","-enable_drefs","0","-use_absolute_path","0","-max_alloc","67108864",
            "-threads","1","-max_pixels","16777216","-i","pipe:0","-map","0:v:0","-an","-sn","-dn",
            "-filter_threads","1","-vf",filter,"-frames:v","1","-threads","1","-q:v","5",
            "-f","image2pipe","-vcodec","mjpeg","pipe:1"];
    }

    // ---- 生成 ----

    private async Task<SpriteResult> GenerateAsync(
        string key, FileEntry entry, int? knownDurationSeconds, string? ffmpegPath)
    {
        try
        {
            var ffmpeg = await _ffmpeg.ResolveAsync(ffmpegPath, CancellationToken.None).ConfigureAwait(false);
            if (ffmpeg is null) return SpriteResult.Failed("ffmpeg-unavailable");

            var source = await ResolveVideoSourceAsync(entry).ConfigureAwait(false);
            if (source is null) return SpriteResult.Failed("no-seekable-source");

            var duration = knownDurationSeconds is > 0
                ? knownDurationSeconds.Value
                : await ProbeDurationAsync(ffmpeg, source, CancellationToken.None).ConfigureAwait(false);
            if (duration is null or <= 0) return SpriteResult.Failed("no-duration");

            var interval = Math.Max(0.1, duration.Value / (GridSize * GridSize));
            var tempDir = Path.Combine(Path.GetTempPath(), "openlist-sprite");
            Directory.CreateDirectory(tempDir);
            var output = Path.Combine(tempDir, Guid.NewGuid().ToString("N") + ".jpg");
            try
            {
                var args = BuildArguments(source, output, interval);
                var run = await _runner.RunAsync(ffmpeg.Executable, args, GenerateTimeout, CancellationToken.None)
                    .ConfigureAwait(false);
                if (!run.Success || !File.Exists(output))
                {
                    var reason = !run.Started ? "ffmpeg-unavailable" : run.TimedOut ? "timeout" : "decode-failed";
                    _log.LogWarning("sprite failed: path={Path} reason={Reason} stderr={Stderr}",
                        entry.Path, reason, Shorten(run.StandardError));
                    return SpriteResult.Failed(reason);
                }

                var data = await File.ReadAllBytesAsync(output).ConfigureAwait(false);
                if (data.Length == 0) return SpriteResult.Failed("empty-output");

                var meta = new SpriteMeta(GridSize, GridSize, FrameWidth, FrameHeight, interval);
                var result = SpriteResult.Ok(data, meta, false);
                Remember(key, result);
                return result;
            }
            finally
            {
                try { if (File.Exists(output)) File.Delete(output); } catch { /* 临时文件删不掉不影响请求 */ }
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "sprite failed: path={Path}", entry.Path);
            return SpriteResult.Failed("exception");
        }
    }

    /// <summary>
    /// 拼 ffmpeg 参数：`fps=100/时长` 均匀取 100 帧，缩放补边到 160×90，再用 tile 拼成 10×10。
    /// </summary>
    /// <remarks>
    /// 整个 `-vf` 串必须作为<b>一个</b> argv 元素传递，否则逗号与冒号会被子进程按空格拆开。
    /// </remarks>
    internal static List<string> BuildArguments(string source, string output, double intervalSeconds)
    {
        var fps = (1d / intervalSeconds).ToString("0.######", CultureInfo.InvariantCulture);
        var filter = string.Create(CultureInfo.InvariantCulture,
            $"fps={fps},scale={FrameWidth}:{FrameHeight}:force_original_aspect_ratio=decrease:flags=lanczos," +
            $"pad={FrameWidth}:{FrameHeight}:(ow-iw)/2:(oh-ih)/2,tile={GridSize}x{GridSize}");
        return
        [
            "-hide_banner",
            "-nostdin",
            "-loglevel", "error",
            "-y",
            "-i", source,
            "-an",
            "-sn",
            "-vf", filter,
            "-frames:v", "1",
            "-q:v", "5",
            "-f", "image2",
            output,
        ];
    }

    private void Remember(string key, SpriteResult result)
    {
        // 简单的容量控制：超过上限直接清空（精灵图只影响悬停预览，重建代价可接受）。
        if (_cache.Count >= CacheLimit) _cache.Clear();
        _cache[key] = result;
    }

    private async Task<(bool Enabled, bool VideoEnabled, string? FfmpegPath)> ReadOptionsAsync(CancellationToken ct)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var settings = scope.ServiceProvider.GetService<ISettingService>();
            if (settings is null) return (false, true, null);
            var resp = await settings.ListAsync(ct).ConfigureAwait(false);
            if (resp.Code != 200 || resp.Data is null) return (false, true, null);
            var dict = resp.Data.ToDictionary(s => s.Key, s => s.Value ?? string.Empty, StringComparer.Ordinal);
            var enabled = dict.TryGetValue("thumb_enable", out var e) && bool.TryParse(e, out var ev) && ev;
            var videoEnabled = !dict.TryGetValue("thumb_video_enable", out var v)
                || (bool.TryParse(v, out var vv) && vv);
            var ffmpegPath = dict.TryGetValue("thumb_ffmpeg_path", out var p) && !string.IsNullOrWhiteSpace(p)
                ? p.Trim()
                : null;
            return (enabled, videoEnabled, ffmpegPath);
        }
        catch
        {
            // 设置读不出来时按关闭处理：不在不确定的时候起解码进程。
            return (false, true, null);
        }
    }

    /// <summary>
    /// 视频输入源：本地物理路径 &gt; 驱动直链 &gt; 放弃（与 <c>ThumbnailService</c> 同口径）。
    /// 不把 VFS 上的顺序流喂给 ffmpeg —— mp4 的 moov 常在文件尾，抽帧需要随机读。
    /// </summary>
    private async Task<string?> ResolveVideoSourceAsync(FileEntry entry)
    {
        var fullPath = entry.Path.ToString();
        var driver = _mount.FindDriverForPath(fullPath);

        if (driver is IFileSystemLocalPath local)
        {
            var relative = _mount.ToDriverRelativePath(fullPath);
            if (local.TryGetLocalPath(relative, out var physical) && File.Exists(physical)) return physical;
        }

        if (driver is IFileSystemLinkProvider linkProvider)
        {
            try
            {
                var link = await linkProvider.GetFileLinkAsync(_mount.ToDriverRelativePath(fullPath), proxy: false, CancellationToken.None)
                    .ConfigureAwait(false);
                if (!string.IsNullOrEmpty(link?.Url)) return link.Url;
            }
            catch { /* 取直链失败就当作没有可用源 */ }
        }

        return null;
    }

    /// <summary>用 ffprobe 取容器时长（秒）；不可用时退一步用 ffmpeg 读头部。</summary>
    private async Task<double?> ProbeDurationAsync(FfmpegInfo ffmpeg, string source, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(ffmpeg.ProbeExecutable))
        {
            try
            {
                var run = await _runner.RunAsync(
                        ffmpeg.ProbeExecutable,
                        ["-v", "error", "-show_entries", "format=duration", "-of", "default=nw=1:nk=1", source],
                        TimeSpan.FromSeconds(10),
                        ct)
                    .ConfigureAwait(false);
                if (run.Success && TryParseSeconds(run.StandardOutput.Trim()) is { } seconds) return seconds;
            }
            catch { /* 退到下面的 ffmpeg 兜底 */ }
        }

        try
        {
            // 刻意不给输出文件：ffmpeg 读完头部就报错退出，不会解码整段。
            var header = await _runner.RunAsync(
                    ffmpeg.Executable,
                    ["-hide_banner", "-nostdin", "-i", source],
                    TimeSpan.FromSeconds(10),
                    ct)
                .ConfigureAwait(false);
            var match = DurationRegex.Match(header.StandardError);
            if (!match.Success) return null;
            var hours = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var minutes = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            return TryParseSeconds(match.Groups[3].Value) is { } tail
                ? hours * 3600 + minutes * 60 + tail
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static double? TryParseSeconds(string text)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds > 0
            ? seconds
            : null;

    private static string Shorten(string text)
        => string.IsNullOrEmpty(text) ? string.Empty
            : text.Length <= 400 ? text.Trim()
            : text[^400..].Trim();
}
