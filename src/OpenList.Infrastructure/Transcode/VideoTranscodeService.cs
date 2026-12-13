using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using OpenList.Core.Drivers;
using OpenList.Infrastructure.Services;
using OpenList.Infrastructure.Thumbnails;
using OpenList.Vfs;

namespace OpenList.Infrastructure.Transcode;

/// <summary>「自定义清晰度」的可用性描述。</summary>
/// <param name="Enabled">该文件当前能否转码（挂载开关 + 本地路径 + ffmpeg + 可探测时长）。</param>
/// <param name="Reason">不可用原因（诊断用，可空）。</param>
/// <param name="Qualities">可用档位（从高到低），原画不在此列。</param>
public sealed record VideoTranscodeStatus(bool Enabled, string? Reason, IReadOnlyList<VideoQuality> Qualities);

/// <summary>一次转码请求解析出来的执行参数（播放列表与分片共用）。</summary>
/// <param name="SourcePath">宿主机上的真实文件路径（ffmpeg 的输入）。</param>
/// <param name="FfmpegExecutable">ffmpeg 可执行文件。</param>
/// <param name="Quality">目标档位。</param>
/// <param name="Duration">源片长（秒）。</param>
/// <param name="CacheKey">分片缓存目录名（路径 + 大小 + mtime + 档位）。</param>
public sealed record VideoTranscodePlan(
    string SourcePath,
    string FfmpegExecutable,
    VideoQuality Quality,
    double Duration,
    string CacheKey);

/// <summary>一个已编码的 HLS 分片。</summary>
public sealed record VideoSegmentResult(bool Ok, string? Reason, byte[]? Data);

/// <summary>ffprobe / ffmpeg 探测出来的媒体信息。</summary>
public sealed record VideoProbe(double Duration, int Width, int Height)
{
    /// <summary>短边像素：竖屏视频的「1080P」按宽度算。</summary>
    public int ShortEdge => Math.Min(Width, Height);
}

/// <summary>
/// 视频按需转码服务：把本地视频实时切成 HLS 分片，供播放器的「自定义清晰度」使用。
/// <para>
/// 设计取舍：
/// </para>
/// <list type="bullet">
/// <item>只支持**本地盘**（<see cref="IVideoTranscodeSwitch"/> + <see cref="IFileSystemLocalPath"/>）：
/// ffmpeg 需要可随机读的输入，云盘给的是远端直链或顺序流，按需分片在这种输入上不可靠。</item>
/// <item>无会话状态：播放列表按探测到的时长一次列全，每个分片请求独立 fork 一次 ffmpeg
/// （<c>-ss</c> 定位 + <c>-t</c> 限长），因此拖动进度条不需要重开会话。</item>
/// <item>分片落临时目录缓存，同一片段重复播放不再编码；6 小时未访问的目录在下次请求时清理。</item>
/// <item>全局并发闸门：同时编码的分片数受 CPU 核数约束，排队超时回 <c>busy</c>。</item>
/// </list>
/// </summary>
public sealed class VideoTranscodeService : IDisposable
{
    /// <summary>缓存目录名（位于系统临时目录下）。</summary>
    private const string CacheFolderName = "openlist-transcode";

    /// <summary>参数语义变更时 +1，让老缓存自然失效。</summary>
    private const int GeneratorVersion = 1;

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ProbeSuccessTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ProbeFailureTtl = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SegmentTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan GateWait = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(10);

    private static readonly Regex DurationRegex = new(
        @"Duration:\s*(\d{2}):(\d{2}):(\d{2}(?:\.\d+)?)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex VideoSizeRegex = new(
        @",\s*(\d{2,5})x(\d{2,5})\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly MountService _mount;
    private readonly ThumbnailOptionsProvider _options;
    private readonly FfmpegTool _ffmpeg;
    private readonly FfmpegProcessRunner _runner;
    private readonly ILogger<VideoTranscodeService> _log;

    private readonly ConcurrentDictionary<string, ProbeEntry> _probes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<VideoSegmentResult>>> _inflight = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(Math.Max(1, Environment.ProcessorCount / 2));
    private long _lastSweepTicks;

    /// <summary>创建服务。</summary>
    public VideoTranscodeService(
        MountService mount,
        ThumbnailOptionsProvider options,
        FfmpegTool ffmpeg,
        FfmpegProcessRunner runner,
        ILogger<VideoTranscodeService> log)
    {
        _mount = mount;
        _options = options;
        _ffmpeg = ffmpeg;
        _runner = runner;
        _log = log;
        CacheRoot = Path.Combine(Path.GetTempPath(), CacheFolderName);
    }

    /// <summary>分片缓存根目录。</summary>
    public string CacheRoot { get; }

    /// <summary>
    /// 查询某个文件的可用清晰度。任何一环不满足都返回 <c>Enabled = false</c> 并附原因，
    /// 前端据此完全不渲染「清晰度」入口。
    /// </summary>
    public async Task<VideoTranscodeStatus> GetStatusAsync(string fullPath, CancellationToken ct)
    {
        var resolved = await ResolveAsync(fullPath, ct).ConfigureAwait(false);
        if (resolved.Probe is null) return new VideoTranscodeStatus(false, resolved.Reason ?? "unavailable", []);
        var qualities = VideoQualities.ForSource(resolved.Probe.ShortEdge);
        if (qualities.Count == 0) return new VideoTranscodeStatus(false, "source-too-small", []);
        return new VideoTranscodeStatus(true, null, qualities);
    }

    /// <summary>
    /// 解析一次转码请求；返回 <c>null</c> 时 <paramref name="reason"/> 说明不可用原因。
    /// </summary>
    public async Task<(VideoTranscodePlan? Plan, string? Reason)> PlanAsync(
        string fullPath, string? qualityId, CancellationToken ct)
    {
        var resolved = await ResolveAsync(fullPath, ct).ConfigureAwait(false);
        if (resolved.Probe is not { } probe || resolved.Entry is not { } entry ||
            resolved.Physical is not { } physical || resolved.Ffmpeg is not { } ffmpeg)
            return (null, resolved.Reason ?? "unavailable");

        var quality = VideoQualities.Find(qualityId);
        if (quality is null) return (null, "unknown-quality");
        if (quality.Height > probe.ShortEdge) return (null, "quality-not-applicable");

        var key = BuildCacheKey(fullPath, entry.Length, entry.LastWriteTime.ToUniversalTime().Ticks, quality);
        return (new VideoTranscodePlan(
            physical,
            ffmpeg.Executable,
            quality,
            probe.Duration,
            key), null);
    }

    /// <summary>
    /// 取第 <paramref name="index"/> 个分片：命中磁盘缓存直接返回，否则编码一次并落盘。
    /// </summary>
    public async Task<VideoSegmentResult> GetSegmentAsync(
        VideoTranscodePlan plan, int index, CancellationToken ct)
    {
        var count = HlsLayout.SegmentCount(plan.Duration);
        if (index < 0 || index >= count) return new VideoSegmentResult(false, "segment-out-of-range", null);

        SweepIfDue();

        var directory = Path.Combine(CacheRoot, plan.CacheKey);
        var file = Path.Combine(directory, $"seg-{index}.ts");
        if (File.Exists(file))
        {
            try
            {
                return new VideoSegmentResult(true, null, await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false));
            }
            catch (IOException)
            {
                // 缓存被并发清理掉了：走下面的编码路径重新生成。
            }
        }

        var lazy = _inflight.GetOrAdd(
            file,
            _ => new Lazy<Task<VideoSegmentResult>>(
                () => EncodeAsync(plan, index, directory, file),
                LazyThreadSafetyMode.ExecutionAndPublication));
        try
        {
            return await lazy.Value.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (lazy.IsValueCreated && lazy.Value.IsCompleted)
                _inflight.TryRemove(new KeyValuePair<string, Lazy<Task<VideoSegmentResult>>>(file, lazy));
        }
    }

    // ---- 解析与探测 ----

    private async Task<Resolved> ResolveAsync(string fullPath, CancellationToken ct)
    {
        var driver = _mount.FindDriverForPath(fullPath);
        if (driver is null) return new Resolved(null, null, null, null, "not-found");
        if (driver is not IVideoTranscodeSwitch sw)
            return new Resolved(null, null, null, null, "unsupported-driver");
        if (!sw.VideoTranscodeEnabled) return new Resolved(null, null, null, null, "mount-disabled");
        if (driver is not IFileSystemLocalPath local)
            return new Resolved(null, null, null, null, "not-local");

        var upath = new UPath(Normalize(fullPath));
        if (!_mount.Root.FileExists(upath)) return new Resolved(null, null, null, null, "not-found");
        var entry = _mount.Root.GetFileEntry(upath);
        if (!local.TryGetLocalPath(_mount.ToDriverRelativePath(fullPath), out var physical))
            return new Resolved(null, null, null, null, "not-local");

        var ffmpeg = await _ffmpeg.ResolveAsync(_options.Current.FfmpegPath, ct).ConfigureAwait(false);
        if (ffmpeg is null) return new Resolved(null, null, null, null, "ffmpeg-unavailable");

        var probe = await ProbeAsync(fullPath, physical, entry, ffmpeg, ct).ConfigureAwait(false);
        if (probe is null) return new Resolved(null, entry, physical, ffmpeg, "probe-unavailable");
        return new Resolved(probe, entry, physical, ffmpeg, null);
    }

    /// <summary>
    /// 探测时长与分辨率。结果按「路径 + 大小 + mtime」缓存：同一文件被覆盖后会重新探测。
    /// </summary>
    private async Task<VideoProbe?> ProbeAsync(
        string fullPath, string physical, FileEntry entry, FfmpegInfo ffmpeg, CancellationToken ct)
    {
        var size = entry.Length;
        var mtime = entry.LastWriteTime.ToUniversalTime().Ticks;
        if (_probes.TryGetValue(fullPath, out var cached) &&
            cached.Size == size && cached.Mtime == mtime && cached.ExpireAt > DateTimeOffset.UtcNow)
            return cached.Probe;

        var probe = await ProbeCoreAsync(physical, ffmpeg, ct).ConfigureAwait(false);
        _probes[fullPath] = new ProbeEntry(
            size, mtime, probe, DateTimeOffset.UtcNow + (probe is null ? ProbeFailureTtl : ProbeSuccessTtl));
        return probe;
    }

    private async Task<VideoProbe?> ProbeCoreAsync(string physical, FfmpegInfo ffmpeg, CancellationToken ct)
    {
        // 首选 ffprobe（JSON 好解析）；没有 ffprobe 时退回 ffmpeg -i 的 stderr 文本。
        if (!string.IsNullOrEmpty(ffmpeg.ProbeExecutable))
        {
            var run = await _runner.RunAsync(
                ffmpeg.ProbeExecutable,
                [
                    "-v", "error",
                    "-select_streams", "v:0",
                    "-show_entries", "stream=width,height",
                    "-show_entries", "format=duration",
                    "-of", "json",
                    physical,
                ],
                ProbeTimeout,
                ct).ConfigureAwait(false);
            if (run.Success && TryParseProbeJson(run.StandardOutput, out var fromJson)) return fromJson;
        }

        var fallback = await _runner.RunAsync(
            ffmpeg.Executable,
            ["-hide_banner", "-nostdin", "-i", physical],
            ProbeTimeout,
            ct).ConfigureAwait(false);
        return TryParseProbeText(fallback.StandardError);
    }

    private static bool TryParseProbeJson(string json, out VideoProbe probe)
    {
        probe = null!;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            double duration = 0;
            if (root.TryGetProperty("format", out var format) &&
                format.TryGetProperty("duration", out var durationElement) &&
                durationElement.ValueKind == JsonValueKind.String &&
                double.TryParse(durationElement.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedDuration))
                duration = parsedDuration;

            var width = 0;
            var height = 0;
            if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                foreach (var stream in streams.EnumerateArray())
                {
                    if (stream.TryGetProperty("width", out var w) && w.TryGetInt32(out var wv) && wv > 0) width = wv;
                    if (stream.TryGetProperty("height", out var h) && h.TryGetInt32(out var hv) && hv > 0) height = hv;
                    if (width > 0 && height > 0) break;
                }
            }

            if (duration <= 0 || width <= 0 || height <= 0) return false;
            probe = new VideoProbe(duration, width, height);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static VideoProbe? TryParseProbeText(string stderr)
    {
        if (string.IsNullOrEmpty(stderr)) return null;

        var durationMatch = DurationRegex.Match(stderr);
        if (!durationMatch.Success) return null;
        var hours = int.Parse(durationMatch.Groups[1].Value, CultureInfo.InvariantCulture);
        var minutes = int.Parse(durationMatch.Groups[2].Value, CultureInfo.InvariantCulture);
        var seconds = double.Parse(durationMatch.Groups[3].Value, CultureInfo.InvariantCulture);
        var duration = hours * 3600 + minutes * 60 + seconds;
        if (duration <= 0) return null;

        var sizeMatch = VideoSizeRegex.Match(stderr);
        if (!sizeMatch.Success) return null;
        var width = int.Parse(sizeMatch.Groups[1].Value, CultureInfo.InvariantCulture);
        var height = int.Parse(sizeMatch.Groups[2].Value, CultureInfo.InvariantCulture);
        if (width <= 0 || height <= 0) return null;

        return new VideoProbe(duration, width, height);
    }

    // ---- 编码 ----

    private async Task<VideoSegmentResult> EncodeAsync(
        VideoTranscodePlan plan, int index, string directory, string file)
    {
        if (!await _gate.WaitAsync(GateWait, CancellationToken.None).ConfigureAwait(false))
            return new VideoSegmentResult(false, "busy", null);

        var temp = file + ".tmp-" + Guid.NewGuid().ToString("N");
        var started = DateTimeOffset.UtcNow;
        try
        {
            // 排队期间别的请求可能已经生成好了，先再查一次。
            if (File.Exists(file))
                return new VideoSegmentResult(true, null, await File.ReadAllBytesAsync(file).ConfigureAwait(false));

            Directory.CreateDirectory(directory);
            var run = await _runner.RunToFileAsync(
                plan.FfmpegExecutable,
                BuildArguments(plan, index),
                temp,
                SegmentTimeout,
                CancellationToken.None).ConfigureAwait(false);

            if (!run.Success || !File.Exists(temp) || new FileInfo(temp).Length == 0)
            {
                _log.LogWarning(
                    "transcode: segment failed path={Path} quality={Quality} index={Index} exit={Exit} detail={Detail}",
                    plan.SourcePath, plan.Quality.Id, index, run.ExitCode, Shorten(run.StandardError));
                TryDelete(temp);
                return new VideoSegmentResult(false, run.TimedOut ? "timeout" : "encode-failed", null);
            }

            File.Move(temp, file, overwrite: true);
            var data = await File.ReadAllBytesAsync(file).ConfigureAwait(false);
            _log.LogDebug("transcode: segment ok quality={Quality} index={Index} bytes={Bytes} elapsed={Elapsed}ms",
                plan.Quality.Id, index, data.Length, (DateTimeOffset.UtcNow - started).TotalMilliseconds);
            return new VideoSegmentResult(true, null, data);
        }
        catch (Exception ex)
        {
            TryDelete(temp);
            _log.LogWarning(ex, "transcode: segment failed path={Path} index={Index}", plan.SourcePath, index);
            return new VideoSegmentResult(false, "encode-failed", null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 拼 ffmpeg 参数。缩放用「短边见方」的盒子约束（<c>{h}:{h}</c>）——
    /// 横屏得 480p 高、竖屏得 480p 宽，且 <c>force_original_aspect_ratio=decrease</c> 保证不裁不变形。
    /// 注意不能把宽写成 <c>-2</c> 再叠加 <c>force_original_aspect_ratio</c>：ffmpeg 会直接报
    /// 「Generic error in an external library」且一帧都编不出来。
    /// 产物写 stdout（<c>pipe:1</c>），由 <see cref="FfmpegProcessRunner.RunToFileAsync"/> 落盘 ——
    /// 让 ffmpeg 自己写文件会和我们持有的文件句柄抢同一路径（Windows 上直接 Permission denied）。
    /// </summary>
    private static IReadOnlyList<string> BuildArguments(VideoTranscodePlan plan, int index)
    {
        var quality = plan.Quality;
        var start = index * (double)HlsLayout.DefaultSegmentSeconds;
        var length = HlsLayout.SegmentDuration(plan.Duration, index);
        var scale = $"scale={quality.Height}:{quality.Height}:force_original_aspect_ratio=decrease:force_divisible_by=2";

        return
        [
            "-hide_banner",
            "-nostdin",
            "-loglevel", "error",
            "-ss", start.ToString("0.###", CultureInfo.InvariantCulture),
            "-t", length.ToString("0.###", CultureInfo.InvariantCulture),
            "-i", plan.SourcePath,
            "-map", "0:v:0",
            "-map", "0:a:0?",
            "-sn", "-dn",
            "-vf", scale,
            "-c:v", "libx264",
            "-preset", "veryfast",
            "-pix_fmt", "yuv420p",
            "-b:v", $"{quality.VideoBitrateKbps}k",
            "-maxrate", $"{quality.VideoBitrateKbps}k",
            "-bufsize", $"{quality.VideoBitrateKbps * 2}k",
            "-c:a", "aac",
            "-b:a", $"{quality.AudioBitrateKbps}k",
            "-ac", "2",
            "-f", "mpegts",
            "pipe:1",
        ];
    }

    // ---- 缓存治理 ----

    /// <summary>缓存键：路径 / 大小 / mtime / 档位任一变化都会换目录，不需要主动失效。</summary>
    private static string BuildCacheKey(string path, long size, long mtimeTicks, VideoQuality quality)
    {
        var raw = string.Create(
            CultureInfo.InvariantCulture,
            $"v{GeneratorVersion}|{path}|{size}|{mtimeTicks}|{quality.Id}|{HlsLayout.DefaultSegmentSeconds}");
        return Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(raw)));
    }

    /// <summary>定期清理长期未访问的分片目录（最多每 10 分钟扫一次，失败静默）。</summary>
    private void SweepIfDue()
    {
        var now = DateTime.UtcNow.Ticks;
        var last = Interlocked.Read(ref _lastSweepTicks);
        if (now - last < SweepInterval.Ticks) return;
        if (Interlocked.CompareExchange(ref _lastSweepTicks, now, last) != last) return;

        try
        {
            if (!Directory.Exists(CacheRoot)) return;
            var threshold = DateTime.UtcNow - CacheTtl;
            foreach (var directory in Directory.EnumerateDirectories(CacheRoot))
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(directory) < threshold) Directory.Delete(directory, recursive: true);
                }
                catch
                {
                    // 正在被别的请求使用：下一轮再清。
                }
            }
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "transcode: cache sweep failed");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 临时文件删不掉不影响结果。
        }
    }

    private static string Shorten(string text)
        => string.IsNullOrEmpty(text) ? string.Empty
            : text.Length <= 400 ? text.Trim()
            : text[^400..].Trim();

    private static string Normalize(string path)
        => string.IsNullOrEmpty(path) ? "/" : path.StartsWith('/') ? path : "/" + path;

    /// <inheritdoc />
    public void Dispose()
    {
        _gate.Dispose();
        _inflight.Clear();
    }

    private sealed record ProbeEntry(long Size, long Mtime, VideoProbe? Probe, DateTimeOffset ExpireAt);

    private sealed record Resolved(
        VideoProbe? Probe, FileEntry? Entry, string? Physical, FfmpegInfo? Ffmpeg, string? Reason);
}
