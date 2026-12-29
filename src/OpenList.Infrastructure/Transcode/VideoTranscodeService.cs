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

public interface IRemoteVideoInput
{
    string? Register(long size, ProxyRangeReader reader);
}

/// <summary>「自定义清晰度」的可用性描述。</summary>
/// <param name="Enabled">该文件当前能否转码（挂载开关 + 本地路径 + ffmpeg + 可探测时长）。</param>
/// <param name="Reason">不可用原因（诊断用，可空）。</param>
/// <param name="Qualities">可用档位（从高到低），原画不在此列。</param>
public sealed record VideoTranscodeStatus(bool Enabled, string? Reason, IReadOnlyList<VideoQuality> Qualities)
{
    public VideoProbe? Probe { get; init; }
    public string Mode { get; init; } = "original";
}

public sealed record AudioStreamInfo(int Index, string Codec, string Language, string Title);
public sealed record ChapterInfo(double Start, string Title);

/// <summary>一次转码请求解析出来的执行参数（播放列表与分片共用）。</summary>
/// <param name="SourcePath">宿主机上的真实文件路径（ffmpeg 的输入）。</param>
/// <param name="FfmpegExecutable">ffmpeg 可执行文件。</param>
/// <param name="Quality">目标档位。</param>
/// <param name="Duration">源片长（秒）。</param>
/// <param name="Probe">探测到的源信息（宽高 / 旋转 / 像素宽高比 / 帧率），输出尺寸与分片周期由它推出来。</param>
/// <param name="CacheKey">分片缓存目录名（路径 + 大小 + mtime + 档位 + 分片周期 + 生成器版本）。</param>
/// <param name="SegmentSeconds">
/// 单片时长（秒）：按源帧率吸附到整帧。清单的 <c>#EXTINF</c> 与编码的切点都用它。
/// </param>
public sealed record VideoTranscodePlan(
    string SourcePath,
    string FfmpegExecutable,
    VideoQuality Quality,
    double Duration,
    VideoProbe Probe,
    string CacheKey,
    double SegmentSeconds = HlsLayout.DefaultSegmentSeconds)
{
    public int AudioIndex { get; init; }
    public int SubtitleIndex { get; init; } = -1;
    public string Encoder { get; init; } = "libx264";

    /// <summary>该档位实际要编出来的画面尺寸（方形像素，偶数）。</summary>
    public VideoGeometry.FrameSize FrameSize => VideoGeometry.Fit(
        Probe.Width, Probe.Height, Quality.Height, Probe.Rotation, Probe.SampleAspect);

    /// <summary>分片总数。</summary>
    public int SegmentCount => HlsLayout.SegmentCount(Duration, SegmentSeconds);
}

/// <summary>一个已编码的 HLS 分片。</summary>
public sealed record VideoSegmentResult(bool Ok, string? Reason, byte[]? Data);

/// <summary>ffprobe / ffmpeg 探测出来的媒体信息。</summary>
/// <param name="Duration">片长（秒）。</param>
/// <param name="Width">编码宽。</param>
/// <param name="Height">编码高。</param>
/// <param name="Rotation">显示旋转角度（0/90/180/270，来自显示矩阵或 <c>rotate</c> 标记）。</param>
/// <param name="SampleAspect">像素宽高比（1 = 方形像素）。</param>
/// <param name="Fps">平均帧率（0 表示探测不到）：分片周期按它吸附到整帧。</param>
public sealed record VideoProbe(
    double Duration, int Width, int Height, int Rotation = 0, double SampleAspect = 1d, double Fps = 0d)
{
    public List<AudioStreamInfo> Subtitles { get; init; } = [];
    public List<AudioStreamInfo> Audio { get; init; } = [];
    public List<ChapterInfo> Chapters { get; init; } = [];
    public string Codec { get; init; } = "";
    public string? FieldOrder { get; init; }
    public bool IsInterlaced => MediaNaming.IsInterlacedFieldOrder(FieldOrder);
    // 双场反交错保留 50/59.94Hz 运动采样；按实际输出帧率吸附 HLS 切点。
    public double OutputFps => IsInterlaced ? Fps * 2 : Fps;
    /// <summary>整体容器码率（bit/s，来自 ffprobe format.bit_rate；探测不到时为 0）。</summary>
    public long Bitrate { get; init; }

    /// <summary>方形像素下的显示尺寸（已考虑旋转与像素宽高比）。</summary>
    public VideoGeometry.FrameSize DisplaySize
        => VideoGeometry.DisplaySize(Width, Height, Rotation, SampleAspect);

    /// <summary>短边像素：竖屏视频的「1080P」按宽度算。</summary>
    public int ShortEdge => Math.Min(DisplaySize.Width, DisplaySize.Height);
}

/// <summary>
/// 视频按需转码服务：把本地视频实时切成 HLS 分片，供播放器的「自定义清晰度」使用。
/// <para>
/// 设计取舍：
/// </para>
/// <list type="bullet">
/// <item>只支持**本地盘**（<see cref="IVideoTranscodeSwitch"/> + <see cref="IFileSystemLocalPath"/>）：
/// ffmpeg 需要可随机读的输入，云盘给的是远端直链或顺序流，按需分片在这种输入上不可靠。</item>
/// <item><b>连续编码会话</b>（<see cref="TranscodeSession"/>）：一次 ffmpeg 进程连续编出一个窗口
/// （默认 60 秒 / 10 片）的分片，顺序播放时播放器要的下一片基本都已在缓存里，
/// 不必每片都付一次「开容器 + 定位 + 预滚解码器」的启动开销。</item>
/// <item><b>拖动命中窗口</b>：窗口按固定网格切（<c>index / 窗口长度 * 窗口长度</c>），
/// 落回已编过的位置直接读缓存；跳到窗口外则停掉旧会话、在目标窗口新开一个 ——
/// 旧会话写一半的分片随 staging 目录一起丢弃，不会混进缓存。</item>
/// <item>分片落缓存目录，同一片段重复播放不再编码；按「容量上限 LRU + 未访问 TTL」淘汰，
/// 正在编码的目录（含会话 staging）不参与淘汰。</item>
/// <item>同一窗口的并发请求合并到同一个会话：某个请求取消不影响其它消费者；
/// 最后一个消费者离开后按宽限期回收进程，服务停止时立刻取消全部会话并清理临时文件。</item>
/// </list>
/// </summary>
public sealed class VideoTranscodeService : IDisposable
{
    /// <summary>参数语义变更时 +1，让老缓存自然失效。</summary>
    /// <remarks>
    /// v2：缩放改为「短边精确命中档位」（旧的 <c>scale=h:h</c> 盒子约束会编出 720×406 这种半尺寸画面），
    /// 同时分片开始带绝对时间偏移（<c>-output_ts_offset</c>）。<br/>
    /// v3：从「每片一个 ffmpeg」改为「一个窗口一个 ffmpeg 连续出片」（segment muxer + 强制关键帧），
    /// 分片边界与时间戳口径都变了，必须换目录。
    /// </remarks>
    private const int GeneratorVersion = 4; // v4: 已确认交错源使用逐场反交错，老分片不可混用。

    /// <summary>会话 staging 的目录名（放在缓存根下，清理时整目录跳过）。</summary>
    private const string StagingFolder = ".staging";



    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ProbeSuccessTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ProbeFailureTtl = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan GateWait = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(10);

    private static readonly Regex DurationRegex = new(
        @"Duration:\s*(\d{2}):(\d{2}):(\d{2}(?:\.\d+)?)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex VideoSizeRegex = new(
        @",\s*(\d{2,5})x(\d{2,5})\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex RotationRegex = new(
        @"rotation of (-?\d+(?:\.\d+)?) degrees", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SampleAspectRegex = new(
        @"\bSAR (\d+):(\d+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex FpsRegex = new(
        @"([\d.]+) fps", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly MountService _mount;
    private readonly IRemoteVideoInput? _remote;
    private readonly TranscodeOptionsProvider _options;
    private readonly FfmpegTool _ffmpeg;
    private readonly FfmpegProcessRunner _runner;
    private readonly ILogger<VideoTranscodeService> _log;

    private readonly ConcurrentDictionary<string, ProbeEntry> _probes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TranscodeSession> _sessions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate;
    private readonly ConcurrentDictionary<string, string> _encoders = new();
    public object Snapshot() => new {
        FreeSlots = _gate.CurrentCount,
        Sessions = _sessions.Values.Select(s => new { s.FirstIndex, s.LastIndex, s.Window, s.IsFinished }).ToArray(),
        Encoders = _encoders.Values.Distinct().ToArray()
    };

    internal void FallbackToSoftware(VideoTranscodePlan plan)
    {
        if (plan.Encoder != "libx264") _encoders[plan.FfmpegExecutable] = "libx264";
    }

    private async Task<string> ChooseEncoderAsync(string exe, CancellationToken ct)
    {
        if (_encoders.TryGetValue(exe, out var selected)) return selected;
        var choice = Environment.GetEnvironmentVariable("OPENLIST_VIDEO_ENCODER");
        if (choice is "auto" or "h264_nvenc" or "h264_qsv" or "h264_amf")
        {
            foreach (var codec in new[] { "h264_nvenc", "h264_qsv", "h264_amf" })
            {
                if (choice != "auto" && choice != codec) continue;
                var test = await _runner.RunAsync(exe, ["-v", "error", "-nostdin", "-f", "lavfi", "-i",
                    "color=size=640x360:rate=24", "-frames:v", "2", "-c:v", codec, "-f", "null", "-"],
                    TimeSpan.FromSeconds(5), ct);
                if (test.Success) return _encoders[exe] = codec;
            }
        }
        return _encoders[exe] = "libx264";
    }
    private readonly CancellationTokenSource _stop = new();
    private long _lastSweepTicks;
    private int _disposed;

    /// <summary>创建服务。</summary>
    public VideoTranscodeService(
        MountService mount,
        TranscodeOptionsProvider options,
        FfmpegTool ffmpeg,
        FfmpegProcessRunner runner,
        ILogger<VideoTranscodeService> log, IRemoteVideoInput? remote = null)
    {
        _remote = remote;
        _mount = mount;
        _options = options;
        _ffmpeg = ffmpeg;
        _runner = runner;
        _log = log;
        _gate = new SemaphoreSlim(Math.Max(1, options.Current.EffectiveConcurrency));
    }

    /// <summary>分片缓存根目录（来自设置快照，缺省为数据目录下的 <c>transcode</c>）。</summary>
    public string CacheRoot => _options.Current.CacheFolder;

    /// <summary>编码会话的 staging 根目录（写一半的产物放这里，会话结束即删）。</summary>
    internal string StagingRoot => Path.Combine(_options.Current.CacheFolder, StagingFolder);

    /// <summary>当前配置快照。</summary>
    internal TranscodeOptions Options => _options.Current;

    /// <summary>ffmpeg 子进程执行器。</summary>
    internal FfmpegProcessRunner Runner => _runner;

    /// <summary>日志器。</summary>
    internal ILogger<VideoTranscodeService> Log => _log;

    /// <summary>服务停止令牌：会话以它为根令牌，服务 Dispose 时所有会话一起取消。</summary>
    internal CancellationToken StopToken => _stop.Token;

    /// <summary>
    /// 查询某个文件的可用清晰度。任何一环不满足都返回 <c>Enabled = false</c> 并附原因，
    /// 前端据此完全不渲染「清晰度」入口。
    /// </summary>
    public async Task<VideoTranscodeStatus> GetStatusAsync(string fullPath, CancellationToken ct)
    {
        var resolved = await ResolveAsync(fullPath, ct).ConfigureAwait(false);
        if (resolved.Probe is null) return new VideoTranscodeStatus(false, resolved.Reason ?? "unavailable", []);
        var qualities = VideoQualities.ForSource(resolved.Probe.ShortEdge);
        if (qualities.Count == 0) return new VideoTranscodeStatus(false, "source-too-small", []) { Probe = resolved.Probe };
        var ext = Path.GetExtension(fullPath).ToLowerInvariant();
        var probe = resolved.Probe;
        var mode = probe.IsInterlaced ? "auto" : probe.Codec switch
        {
            "h264" when probe.Audio.FirstOrDefault()?.Codec is not (null or "aac" or "mp3") => "audio",
            "h264" when ext is not (".mp4" or ".m4v" or ".mov") => "remux",
            "hevc" or "mpeg2video" or "mpeg4" or "vc1" => "auto",
            _ => "original"
        };
        return new VideoTranscodeStatus(true, null, qualities) { Probe = probe, Mode = mode };
    }

    /// <summary>
    /// 解析一次转码请求；返回 <c>null</c> 时 <paramref name="reason"/> 说明不可用原因。
    /// </summary>
    public async Task<(VideoTranscodePlan? Plan, string? Reason)> PlanAsync(
        string fullPath, string? qualityId, CancellationToken ct, int audioIndex = 0, int subtitleIndex = -1)
    {
        var resolved = await ResolveAsync(fullPath, ct).ConfigureAwait(false);
        if (resolved.Probe is not { } probe || resolved.Entry is not { } entry ||
            resolved.Physical is not { } physical || resolved.Ffmpeg is not { } ffmpeg)
            return (null, resolved.Reason ?? "unavailable");

        if (audioIndex < 0 || audioIndex > 0 && audioIndex >= probe.Audio.Count) return (null, "invalid-audio");
        if (subtitleIndex < -1 || subtitleIndex >= probe.Subtitles.Count ||
            subtitleIndex >= 0 && probe.Subtitles[subtitleIndex].Codec is not ("hdmv_pgs_subtitle" or "dvd_subtitle" or "dvb_subtitle"))
            return (null, "invalid-subtitle");
        var quality = VideoQualities.Find(qualityId);
        if (quality is null) return (null, "unknown-quality");
        if (quality.Height > probe.ShortEdge) return (null, "quality-not-applicable");

        // 分片周期按帧率吸附到整帧，清单与切点共用同一个值（见 HlsLayout.SegmentSecondsFor）。
        var segmentSeconds = HlsLayout.SegmentSecondsFor(probe.OutputFps);
        var encoder = await ChooseEncoderAsync(ffmpeg.Executable, ct);
        var key = BuildCacheKey(
            fullPath, entry.Length, entry.LastWriteTime.ToUniversalTime().Ticks, quality, segmentSeconds, audioIndex);
        return (new VideoTranscodePlan(
            physical,
            ffmpeg.Executable,
            quality,
            probe.Duration,
            probe,
            key + (encoder == "libx264" ? "" : "-" + encoder) + (subtitleIndex < 0 ? "" : "-s" + subtitleIndex),
            segmentSeconds) { AudioIndex = audioIndex, SubtitleIndex = subtitleIndex, Encoder = encoder }, null);
    }

    /// <summary>
    /// 取第 <paramref name="index"/> 个分片：命中磁盘缓存直接返回，否则挂到该片所属窗口的编码会话上等它写完。
    /// </summary>
    /// <remarks>
    /// 三次尝试是有意为之：窗口会话可能被别人取代、进程可能提前退出、刚搬好的文件可能被清理掉。
    /// 前两次按正常窗口重来，第三次退化成「只编这一片」—— 单片起编虽然慢，但几乎不会再失败。
    /// </remarks>
    public async Task<VideoSegmentResult> GetSegmentAsync(
        VideoTranscodePlan plan, int index, CancellationToken ct, string player = "")
    {
        var count = plan.SegmentCount;
        if (index < 0 || index >= count) return new VideoSegmentResult(false, "segment-out-of-range", null);

        var options = _options.Current;
        SweepIfDue(options);

        var directory = Path.Combine(options.CacheFolder, plan.CacheKey);
        var file = Path.Combine(directory, $"seg-{index}.ts");
        var window = TranscodeWindow.Segments(options.LookaheadSeconds);

        VideoSegmentResult? last = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var cached = await TryReadAsync(file, ct).ConfigureAwait(false);
            if (cached is not null)
            {
                Touch(directory);
                return new VideoSegmentResult(true, null, cached);
            }

            var session = await AttachAsync(
                plan, index, attempt >= 2 ? 1 : window, count, directory, ct).ConfigureAwait(false);

            if (!session.Enter(player)) continue;
            try
            {
                last = await session.WaitAsync(index, ct).ConfigureAwait(false);
            }
            finally
            {
                session.Leave();
            }

            if (last.Ok) return last;

            // 请求本身被取消（播放器拖动时 hls.js 会中止上一个分片）：不要再开新会话。
            if (ct.IsCancellationRequested) return last;
            // 并发槽排不到 / 会话超时：重试只会更糟，把原因交给端点映射状态码（503）。
            if (last.Reason is "busy" or "timeout") return last;
            // 会话已结束却没产出这一片：从表里摘掉，下一轮按新会话重来。
            if (session.IsFinished) Forget(session);
        }

        return last ?? new VideoSegmentResult(false, "unavailable", null);
    }

    /// <summary>
    /// 找到覆盖 <paramref name="index"/> 的会话，没有就开一个；旧会话的窗口对不上时先把它停干净。
    /// </summary>
    /// <remarks>
    /// 窗口按固定网格切，所以「同一个窗口」的键是稳定的：顺序播放会一直命中同一个会话，
    /// 两个播放器停在不同位置时各自落在不同窗口，不会把对方顶掉。
    /// </remarks>
    private async Task<TranscodeSession> AttachAsync(
        VideoTranscodePlan plan, int index, int window, int count, string directory, CancellationToken ct)
    {
        var first = TranscodeWindow.First(index, window);

        while (true)
        {
            var session = _sessions.GetOrAdd(
                plan.CacheKey + "#" + first.ToString(CultureInfo.InvariantCulture),
                _ => new TranscodeSession(this, plan, first, window, count, directory));

            if (session.Covers(index)) return session;

            // 只在「片长变了 / 设置里窗口长度变了」时才会落到这里：停掉旧会话再重开一个。
            if (!_sessions.TryRemove(new KeyValuePair<string, TranscodeSession>(session.Key, session))) continue;
            await session.StopAsync("superseded").WaitAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>把会话从表里摘掉（只摘自己，别误伤同键的新会话）。</summary>
    internal void Forget(TranscodeSession session)
        => _sessions.TryRemove(new KeyValuePair<string, TranscodeSession>(session.Key, session));

    /// <summary>
    /// 释放当前播放器独占的按需转码会话（播放器卸载 / 切换源时由端点调用，不必等空闲宽限）。
    /// </summary>
    /// <remarks>
    /// 只停编码进程并清理 staging；已经搬进缓存的分片保持不变，下次播放仍可命中。
    /// 没有活动会话时直接返回 0，不做文件探测。返回实际停止的会话数。
    /// </remarks>
    public async Task<int> ReleaseAsync(string fullPath, CancellationToken ct, string player = "")
    {
        if (_sessions.IsEmpty) return 0;
        var resolved = await ResolveAsync(fullPath, ct).ConfigureAwait(false);
        var physical = resolved.Physical;
        if (string.IsNullOrEmpty(physical)) return 0;

        var stopped = 0;
        foreach (var candidate in _sessions.Values.ToArray())
        {
            if (!string.Equals(candidate.SourcePath, physical, StringComparison.Ordinal)) continue;
            if (!candidate.ReleasePlayer(player)) continue;
            if (!_sessions.TryRemove(new KeyValuePair<string, TranscodeSession>(candidate.Key, candidate))) continue;
            await candidate.StopAsync("released").ConfigureAwait(false);
            stopped++;
        }
        return stopped;
    }

    /// <summary>取一个并发槽；等不到返回 false（端点据此回 503）。</summary>
    internal async Task<bool> TryAcquireSlotAsync(CancellationToken ct)
    {
        try
        {
            return await _gate.WaitAsync(GateWait, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>归还并发槽（服务停止时闸门可能已释放，忽略）。</summary>
    internal void ReleaseSlot()
    {
        try
        {
            _gate.Release();
        }
        catch (ObjectDisposedException)
        {
            // 服务已 Dispose
        }
    }

    private static async Task<byte[]?> TryReadAsync(string file, CancellationToken ct)
    {
        if (!File.Exists(file)) return null;
        try
        {
            return await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 缓存刚被并发清理：当作没命中，下面的会话会重新编。
            return null;
        }
    }

    public async Task<bool> PipeAsync(string path, string mode, int index, Stream destination, CancellationToken ct)
    {
        var resolved = await ResolveAsync(path, ct);
        if (resolved.Probe is not { } probe || resolved.Ffmpeg is not { } tool || resolved.Physical is not { } input ||
            index < 0 || mode is not ("remux" or "audio" or "vtt")) return false;
        var args = new List<string> { "-nostdin", "-v", "error", "-i", input };
        if (mode == "vtt")
        {
            if (index >= probe.Subtitles.Count || probe.Subtitles[index].Codec is not ("ass" or "ssa" or "subrip" or "webvtt" or "mov_text")) return false;
            args.AddRange(["-map", $"0:s:{index}", "-f", "webvtt", "pipe:1"]);
        }
        else
        {
            if (probe.Codec != "h264" || index > 0 && index >= probe.Audio.Count) return false;
            args.AddRange(["-map", "0:v:0", "-map", $"0:a:{index}?", "-c:v", "copy", "-c:a",
                mode == "audio" ? "aac" : "copy", "-movflags", "frag_keyframe+empty_moov+default_base_moof", "-f", "mp4", "pipe:1"]);
        }
        if (!await TryAcquireSlotAsync(ct)) return false;
        try { return await _runner.PipeAsync(tool.Executable, args, destination, ct); }
        finally { ReleaseSlot(); }
    }

    // ---- 解析与探测 ----

    private async Task<Resolved> ResolveAsync(string fullPath, CancellationToken ct)
    {
        var driver = _mount.FindDriverForPath(fullPath);
        if (driver is null) return new Resolved(null, null, null, null, "not-found");
        if (driver is IVideoTranscodeSwitch { VideoTranscodeEnabled: false })
            return new Resolved(null, null, null, null, "mount-disabled");
        var upath = new UPath(Normalize(fullPath));
        if (!_mount.Root.FileExists(upath)) return new Resolved(null, null, null, null, "not-found");
        var entry = _mount.Root.GetFileEntry(upath);
        var relative = _mount.ToDriverRelativePath(fullPath);
        string? physical;
        if (driver is IVideoTranscodeSwitch && driver is IFileSystemLocalPath local)
        {
            if (!local.TryGetLocalPath(relative, out physical)) return new Resolved(null, null, null, null, "not-local");
        }
        else if (_remote is not null && driver is IFileSystemLinkProvider provider)
        {
            var link = await provider.GetFileLinkAsync(relative, true, ct);
            physical = link?.RangeReader is { } reader ? _remote.Register(entry.Length, reader) : null;
            if (physical is null) return new Resolved(null, null, null, null, "range-unavailable");
        }
        else return new Resolved(null, null, null, null, "unsupported-driver");

        var ffmpeg = await _ffmpeg.ResolveAsync(_options.Current.FfmpegPath, ct).ConfigureAwait(false);
        if (ffmpeg is null) return new Resolved(null, null, null, null, "ffmpeg-unavailable");

        var probe = await ProbeAsync(fullPath, physical, entry, ffmpeg, ct).ConfigureAwait(false);
        if (probe is null) return new Resolved(null, entry, physical, ffmpeg, "probe-unavailable");
        return new Resolved(probe, entry, physical, ffmpeg, null);
    }

    /// <summary>
    /// 探测时长、分辨率、旋转与像素宽高比。结果按「路径 + 大小 + mtime」缓存：同一文件被覆盖后会重新探测。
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
                    // 宽高 + 像素宽高比（显示比例）在 stream；旋转在 side_data（显示矩阵）或 tag（老式 rotate）；
                    // 帧率用于把分片周期吸附到整帧；片长在 format 段。四处一次取全，避免为一个字段多跑一次 ffprobe。
                    "-show_entries",
                    "stream=codec_type,codec_name,width,height,sample_aspect_ratio,avg_frame_rate,r_frame_rate,field_order:stream_side_data=rotation:stream_tags=rotate,language,title:chapter=start_time:chapter_tags=title:format=duration,bit_rate",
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
            long bitrate = 0;
            if (root.TryGetProperty("format", out var format) &&
                format.TryGetProperty("duration", out var durationElement) &&
                durationElement.ValueKind == JsonValueKind.String &&
                double.TryParse(durationElement.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedDuration))
                duration = parsedDuration;
            if (root.TryGetProperty("format", out var bitrateFormat) &&
                bitrateFormat.TryGetProperty("bit_rate", out var bitrateElement) &&
                bitrateElement.ValueKind == JsonValueKind.String &&
                long.TryParse(bitrateElement.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedBitrate))
                bitrate = parsedBitrate;

            var audio = new List<AudioStreamInfo>();
            var subtitles = new List<AudioStreamInfo>();
            var chapters = new List<ChapterInfo>();
            var codec = "";
            string? fieldOrder = null;
            static string Text(JsonElement e, string key) =>
                e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var node) && node.ValueKind == JsonValueKind.String ? node.GetString() ?? "" : "";
            if (root.TryGetProperty("chapters", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var chapter in list.EnumerateArray())
                {
                    chapter.TryGetProperty("tags", out var tags);
                    if (double.TryParse(Text(chapter, "start_time"), NumberStyles.Float, CultureInfo.InvariantCulture, out var start) && start >= 0 && start < duration)
                        chapters.Add(new(start, Text(tags, "title")));
                }
            var width = 0;
            var height = 0;
            var rotation = 0;
            var sampleAspect = 1d;
            var fps = 0d;
            if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                foreach (var stream in streams.EnumerateArray())
                {
                    var type = Text(stream, "codec_type");
                    if (type is "audio" or "subtitle")
                    {
                        stream.TryGetProperty("tags", out var tags);
                        var target = type == "audio" ? audio : subtitles;
                        target.Add(new(target.Count, Text(stream, "codec_name"), Text(tags, "language"), Text(tags, "title")));
                        continue;
                    }
                    if (type is not ("" or "video") || width > 0 && height > 0) continue;
                    codec = Text(stream, "codec_name");
                    fieldOrder = Text(stream, "field_order");
                    if (stream.TryGetProperty("width", out var w) && w.TryGetInt32(out var wv) && wv > 0) width = wv;
                    if (stream.TryGetProperty("height", out var h) && h.TryGetInt32(out var hv) && hv > 0) height = hv;
                    if (stream.TryGetProperty("sample_aspect_ratio", out var sar) && sar.ValueKind == JsonValueKind.String)
                        sampleAspect = VideoGeometry.ParseSampleAspect(sar.GetString());

                    rotation = ReadRotation(stream);
                    fps = ReadFrameRate(stream);


                }
            }

            if (duration <= 0 || width <= 0 || height <= 0) return false;
            probe = new VideoProbe(duration, width, height, VideoGeometry.Normalize(rotation), sampleAspect, fps)
            { Audio = audio, Subtitles = subtitles, Chapters = chapters, Codec = codec, Bitrate = bitrate, FieldOrder = fieldOrder };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>从一条 stream 里读帧率：优先平均帧率，其次标称帧率；都解不出返回 0。</summary>
    private static double ReadFrameRate(JsonElement stream)
    {
        foreach (var name in new[] { "avg_frame_rate", "r_frame_rate" })
        {
            if (!stream.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String) continue;
            var fps = ParseFrameRate(element.GetString());
            if (fps > 0) return fps;
        }

        return 0;
    }

    /// <summary>解析 ffprobe 的帧率写法（<c>24000/1001</c> 或 <c>25</c>）；解不出返回 0。</summary>
    internal static double ParseFrameRate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return 0;
        var text = value.Trim();
        var slash = text.IndexOf('/');
        if (slash < 0)
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var plain) && plain > 0 ? plain : 0;

        if (!double.TryParse(text[..slash], NumberStyles.Float, CultureInfo.InvariantCulture, out var numerator) ||
            !double.TryParse(text[(slash + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out var denominator) ||
            numerator <= 0 || denominator <= 0)
            return 0;

        return numerator / denominator;
    }

    /// <summary>从一条 stream 里读旋转：优先显示矩阵（side_data），其次老式 <c>rotate</c> 标记。</summary>
    private static int ReadRotation(JsonElement stream)
    {
        if (stream.TryGetProperty("side_data_list", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                if (!item.TryGetProperty("rotation", out var rotation)) continue;
                if (rotation.ValueKind == JsonValueKind.Number && rotation.TryGetDouble(out var value))
                    return (int)Math.Round(value);
                if (rotation.ValueKind == JsonValueKind.String &&
                    double.TryParse(rotation.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var text))
                    return (int)Math.Round(text);
            }
        }

        if (stream.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Object &&
            tags.TryGetProperty("rotate", out var tag) && tag.ValueKind == JsonValueKind.String &&
            double.TryParse(tag.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var tagValue))
            return (int)Math.Round(tagValue);

        return 0;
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

        var rotation = 0;
        var rotationMatch = RotationRegex.Match(stderr);
        if (rotationMatch.Success &&
            double.TryParse(rotationMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var degrees))
            rotation = (int)Math.Round(degrees);

        var sampleAspect = 1d;
        var sarMatch = SampleAspectRegex.Match(stderr);
        if (sarMatch.Success)
            sampleAspect = VideoGeometry.ParseSampleAspect($"{sarMatch.Groups[1].Value}:{sarMatch.Groups[2].Value}");

        // ffmpeg -i 的输出形如「23.98 fps, 23.98 tbr, ...」，拿第一个就够了。
        var fps = 0d;
        var fpsMatch = FpsRegex.Match(stderr);
        if (fpsMatch.Success &&
            double.TryParse(fpsMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedFps))
            fps = parsedFps;

        var field = Regex.Match(stderr, @"(?im)^[^\r\n]*Video:[^\r\n]*\b(top|bottom) first\b");
        return new VideoProbe(duration, width, height, VideoGeometry.Normalize(rotation), sampleAspect, fps)
        { FieldOrder = field.Success ? (field.Groups[1].Value.Equals("top", StringComparison.OrdinalIgnoreCase) ? "tt" : "bb") : null };
    }

    // ---- 编码 ----

    /// <summary>
    /// 会话输出的时间偏移保护量（秒）。
    /// </summary>
    /// <remarks>
    /// mpegts 复用器碰到负 DTS 会把整份输出整体后移（AAC 编码器的预滚让首帧音频落在 0 之前），
    /// 实测是 +0.08 秒。若只有「从 0 开始的窗口」被后移、后面的窗口不动，
    /// 两个窗口的内容就会重叠 0.08 秒，播放器每分钟要丢/重放一小段音频。
    /// 给每个窗口垫一个固定的前导偏移，所有窗口被移的量就完全一致 ——
    /// 播放器把首片对齐到清单起点时会把这段整体偏移吃掉（hls.js / 原生 HLS 都这么做）。
    /// </remarks>
    internal const double TimelineGuardSeconds = 0.1;

    /// <summary>
    /// 拼一个窗口会话的 ffmpeg 参数。五件事各自解决一个已知问题：
    /// <list type="number">
    /// <item><b>尺寸</b>：用 <see cref="VideoGeometry.Fit"/> 算出的显式宽高 + <c>setsar=1</c>，
    /// 让「720P」真的是 1280×720，而不是被正方形盒子压成 720×406。</item>
    /// <item><b>时间线</b>：<c>-muxdelay 0 -muxpreload 0</c> 去掉 mpegts 默认的 1.4s 复用延迟，
    /// 再用 <c>-output_ts_offset</c> 把整个窗口钉在 <c>firstIndex * 分片周期 + 保护量</c> 上。
    /// 窗口内是同一个进程的连续时间戳，分片之间不会回绕；下一个窗口从自己的绝对偏移接着来。</item>
    /// <item><b>切片</b>：<c>-f segment</c> 让一个进程连续写多个文件，<c>-segment_time</c> 定长度，
    /// <c>-force_key_frames</c> 保证每个周期边界正好有关键帧 —— 否则 muxer 只能在「下一个原有关键帧」
    /// 处切，片长会变成 6.4 秒这种值，和清单里的 <c>#EXTINF</c> 对不上。
    /// <c>-segment_list</c> 写出「这一片已经关掉了」的凭据，供会话搬运分片时判断完整性。</item>
    /// <item><b>整帧</b>：周期取的是「整帧时长」（23.976fps → 6.006 秒），且判定式各减去 1 毫秒，
    /// 免得浮点误差让切点滑到下一帧、把一片变成两片长。</item>
    /// <item><b>编号</b>：<c>-segment_start_number</c> 让文件名直接用绝对下标，免得每个窗口都从
    /// <c>seg-0</c> 开始再换算；尾窗不给 <c>-t</c>，让它读到片尾，避免把最后几百毫秒截掉。</item>
    /// </list>
    /// </summary>
    internal static IReadOnlyList<string> BuildSessionArguments(
        VideoTranscodePlan plan, int firstIndex, int lastIndex, string stagingDirectory)
    {
        var quality = plan.Quality;
        var period = plan.SegmentSeconds;
        var start = firstIndex * period;
        var epsilon = 0.001;
        var size = plan.FrameSize;
        const string deinterlace = "bwdif=mode=send_field:parity=auto:deint=interlaced";
        var scale = VideoGeometry.BuildScaleFilter(size);
        var videoFilter = plan.Probe.IsInterlaced ? $"{deinterlace},{scale}" : scale;

        var arguments = new List<string>
        {
            "-hide_banner",
            "-nostdin",
            "-loglevel", "error",
            "-ss", Format(start),
        };

        // 尾窗不设上限：让它读到片尾，最后一片的时长才不会因为 -t 提前截断而和 #EXTINF 差出一帧。
        if (lastIndex < plan.SegmentCount - 1)
            arguments.AddRange(["-t", Format((lastIndex - firstIndex + 1) * period)]);

        arguments.AddRange(
        [
            "-i", plan.SourcePath,
            "-map", "0:v:0",
            "-map", $"0:a:{plan.AudioIndex}?",
            "-sn", "-dn",
            "-vf", videoFilter,
            "-c:v", plan.Encoder,
            "-pix_fmt", "yuv420p",
            "-b:v", $"{quality.VideoBitrateKbps}k",
            "-maxrate", $"{quality.VideoBitrateKbps}k",
            "-bufsize", $"{quality.VideoBitrateKbps * 2}k",
            // 每个周期一个关键帧：让 segment muxer 的切点落在与清单一致的帧上。
            "-force_key_frames", $"expr:gte(t,n_forced*{Format(period)}-{Format(epsilon)})",
            "-c:a", "aac",
            "-b:a", $"{quality.AudioBitrateKbps}k",
            "-ac", "2",
            "-muxdelay", "0",
            "-muxpreload", "0",
            "-output_ts_offset", Format(start + TimelineGuardSeconds),
            "-f", "segment",
            // 略小于周期：关键帧正好在周期上时，浮点比较也能可靠命中。
            "-segment_time", Format(period - epsilon),
            "-segment_start_number", firstIndex.ToString(CultureInfo.InvariantCulture),
            "-segment_format", "mpegts",
            "-segment_list", Path.Combine(stagingDirectory, "list.csv"),
            "-segment_list_type", "csv",
            Path.Combine(stagingDirectory, "seg-%d.ts"),
        ]);

        if (plan.SubtitleIndex >= 0)
        {
            var filter = arguments.IndexOf("-vf");
            arguments[filter] = "-filter_complex";
            arguments[filter + 1] = plan.Probe.IsInterlaced
                ? $"[0:v:0]{deinterlace}[deint];[deint][0:s:{plan.SubtitleIndex}]overlay,{scale}[out]"
                : $"[0:v:0][0:s:{plan.SubtitleIndex}]overlay,{scale}[out]";
            arguments[arguments.IndexOf("-map") + 1] = "[out]";
        }
        if (plan.Encoder == "libx264") arguments.InsertRange(arguments.IndexOf("-pix_fmt"), ["-preset", "veryfast"]);
        return arguments;

        static string Format(double seconds) => seconds.ToString("0.###", CultureInfo.InvariantCulture);
    }

    // ---- 缓存治理 ----

    /// <summary>缓存键：路径 / 大小 / mtime / 档位 / 分片周期 / 音轨 / 生成器版本任一变化都会换目录，不需要主动失效。</summary>
    private static string BuildCacheKey(
        string path, long size, long mtimeTicks, VideoQuality quality, double segmentSeconds, int audioIndex)
    {
        var raw = string.Create(
            CultureInfo.InvariantCulture,
            $"v{GeneratorVersion}|{path}|{size}|{mtimeTicks}|{quality.Id}|{quality.VideoBitrateKbps}|a{audioIndex}|{segmentSeconds:0.000000}");
        return Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(raw)));
    }

    /// <summary>把目录的最后写入时间推到「现在」，作为 LRU 的访问记录（1 分钟内不重复写）。</summary>
    private static void Touch(string directory)
    {
        try
        {
            if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(directory) < TimeSpan.FromMinutes(1)) return;
            Directory.SetLastWriteTimeUtc(directory, DateTime.UtcNow);
        }
        catch
        {
            // 目录刚被清掉时忽略：下一次编码会重建。
        }
    }

    /// <summary>按需清理（最多每 10 分钟一次）：先删过期的，再按容量 LRU 淘汰。</summary>
    private void SweepIfDue(TranscodeOptions options)
    {
        var now = DateTime.UtcNow.Ticks;
        var last = Interlocked.Read(ref _lastSweepTicks);
        if (now - last < SweepInterval.Ticks) return;
        if (Interlocked.CompareExchange(ref _lastSweepTicks, now, last) != last) return;

        try
        {
            Sweep(options);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "transcode: cache sweep failed");
        }
    }

    /// <summary>
    /// 一轮缓存治理。
    /// <para>
    /// 三条规则按顺序执行：<b>TTL</b> 先删「超过 <see cref="TranscodeOptions.CacheTtl"/> 没被访问」的目录
    /// （长时间没人看的片子不该占着盘），<b>容量</b> 再按 LRU 从最久未访问的开始删到上限以下，
    /// <b>staging</b> 最后清掉不属于任何活跃会话的残留（进程崩溃留下的半成品）。
    /// 正在编码的目录（有活跃会话）一律跳过 —— 删掉会让我们往一个已消失的目录里写文件。
    /// </para>
    /// </summary>
    private void Sweep(TranscodeOptions options)
    {
        var root = options.CacheFolder;
        if (!Directory.Exists(root)) return;

        var active = ActiveDirectories();
        var stagingRoot = Path.Combine(root, StagingFolder);
        var activeStaging = ActiveStagingDirectories();
        var cutoff = DateTime.UtcNow - options.CacheTtl;
        var entries = new List<CacheEntry>();
        long total = 0;

        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            // staging 根目录本身不参与 LRU：它的大小是「正在写的东西」，删了等于把编码中的会话连根拔掉。
            if (string.Equals(directory, stagingRoot, StringComparison.OrdinalIgnoreCase)) continue;
            if (active.Contains(directory)) continue;
            try
            {
                var lastWrite = Directory.GetLastWriteTimeUtc(directory);
                var size = DirectorySize(directory);
                if (lastWrite < cutoff)
                {
                    DeleteDirectory(directory);
                    continue;
                }
                entries.Add(new CacheEntry(directory, lastWrite, size));
                total += size;
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "transcode: cache entry scan failed dir={Dir}", directory);
            }
        }

        SweepStaging(stagingRoot, activeStaging, cutoff);

        if (total <= options.CacheMaxBytes) return;

        // 最久未访问的优先淘汰（LRU）；正好等于上限时不动，避免把热缓存全清。
        foreach (var entry in entries.OrderBy(e => e.LastWrite))
        {
            if (total <= options.CacheMaxBytes) break;
            if (DeleteDirectory(entry.Directory))
            {
                total -= entry.Size;
                _log.LogDebug("transcode: evicted {Dir} ({Mb} MB)", entry.Directory, entry.Size / (1024 * 1024));
            }
        }
    }

    /// <summary>清掉没有活跃会话认领的 staging 目录（崩溃残留）。</summary>
    private void SweepStaging(string stagingRoot, HashSet<string> active, DateTime cutoff)
    {
        if (!Directory.Exists(stagingRoot)) return;
        foreach (var directory in Directory.EnumerateDirectories(stagingRoot))
        {
            if (active.Contains(directory)) continue;
            try
            {
                if (Directory.GetLastWriteTimeUtc(directory) < cutoff) DeleteDirectory(directory);
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "transcode: staging scan failed dir={Dir}", directory);
            }
        }
    }

    /// <summary>当前有会话在用的缓存目录（绝对路径集合，大小写不敏感）。</summary>
    private HashSet<string> ActiveDirectories()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var session in _sessions.Values) set.Add(session.FinalDirectory);
        return set;
    }

    /// <summary>当前有会话在用的 staging 目录。</summary>
    private HashSet<string> ActiveStagingDirectories()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var session in _sessions.Values) set.Add(session.StagingDirectory);
        return set;
    }

    private static long DirectorySize(string directory)
    {
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            try
            {
                total += new FileInfo(file).Length;
            }
            catch (IOException)
            {
                // 正在写的临时文件可能刚被移走，忽略。
            }
        }
        return total;
    }

    private bool DeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
            return true;
        }
        catch (Exception ex)
        {
            // 正在被别的请求使用：下一轮再清。
            _log.LogDebug(ex, "transcode: delete cache dir failed dir={Dir}", directory);
            return false;
        }
    }

    private static string Normalize(string path)
        => string.IsNullOrEmpty(path) ? "/" : path.StartsWith('/') ? path : "/" + path;

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        // 先停会话：取消令牌会经由 FfmpegProcessHandle 强杀进程树，再由各流水线删掉自己的 staging。
        _stop.Cancel();
        foreach (var session in _sessions.Values) session.Stop("stopped");
        _sessions.Clear();
        _gate.Dispose();
        _stop.Dispose();
    }

    private sealed record ProbeEntry(long Size, long Mtime, VideoProbe? Probe, DateTimeOffset ExpireAt);

    private sealed record CacheEntry(string Directory, DateTime LastWrite, long Size);

    private sealed record Resolved(
        VideoProbe? Probe, FileEntry? Entry, string? Physical, FfmpegInfo? Ffmpeg, string? Reason);
}
