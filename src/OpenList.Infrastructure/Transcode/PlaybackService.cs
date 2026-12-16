using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;
using OpenList.Core.Drivers;
using OpenList.Infrastructure.Services;
using OpenList.Infrastructure.Thumbnails;
using OpenList.Vfs;

namespace OpenList.Infrastructure.Transcode;

/// <summary>一次播放决策的结果：失败时 <see cref="Reason"/> 说明为什么无法给出计划。</summary>
public sealed record PlaybackPlanResult(bool Ok, string? Reason, MediaInfo? Media, PlaybackDecision? Decision);

/// <summary>按流式方式产出 Remux / 仅音频转码的结果。</summary>
public sealed record PlaybackStreamOutcome(bool Started, int ExitCode, string? Reason);

/// <summary>
/// 统一播放服务（M2 / §4.2）：探测媒体 → 结合客户端能力做播放决策；
/// 并在需要时用 ffmpeg 把「无损转封装 / 仅音频转码」边产出边流给客户端。
/// <para>
/// 与 <see cref="VideoTranscodeService"/> 的分工：本服务负责 <b>Direct Play / Remux / 仅音频转码</b>
/// 的决策与流式输出；<b>视频转码</b> 仍复用已有的按需 HLS 服务（由决策结果指向 <c>?type=hls</c>）。
/// </para>
/// </summary>
public sealed class PlaybackService
{
    private const int MaxProbeOutputChars = 2 * 1024 * 1024;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ProbeSuccessTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ProbeFailureTtl = TimeSpan.FromMinutes(1);
    /// <summary>流式转码进程的最长存活时间（防止僵尸进程）。</summary>
    private static readonly TimeSpan StreamingTimeout = TimeSpan.FromHours(6);
    /// <summary>仅音频转码的输出码率与声道（AAC，兼容性优先）。</summary>
    private const string AudioTranscodeBitrate = "192k";
    private const int AudioTranscodeChannels = 2;

    private readonly MountService _mount;
    private readonly TranscodeOptionsProvider _options;
    private readonly FfmpegTool _ffmpeg;
    private readonly FfmpegProcessRunner _runner;
    private readonly VideoTranscodeService _transcodes;
    private readonly ILogger<PlaybackService> _log;
    private readonly ConcurrentDictionary<string, ProbeEntry> _probes = new(StringComparer.Ordinal);

    /// <summary>创建统一播放服务。</summary>
    public PlaybackService(
        MountService mount,
        TranscodeOptionsProvider options,
        FfmpegTool ffmpeg,
        FfmpegProcessRunner runner,
        VideoTranscodeService transcodes,
        ILogger<PlaybackService> log)
    {
        _mount = mount;
        _options = options;
        _ffmpeg = ffmpeg;
        _runner = runner;
        _transcodes = transcodes;
        _log = log;
    }

    /// <summary>
    /// 为某个文件生成统一播放计划：探测技术元数据，按客户端能力与当前服务端资源决策。
    /// </summary>
    public async Task<PlaybackPlanResult> PlanAsync(
        string fullPath, PlaybackCapabilities? capabilities, CancellationToken ct)
    {
        var caps = capabilities ?? PlaybackCapabilities.BrowserDefault;

        var driver = _mount.FindDriverForPath(fullPath);
        if (driver is null) return new PlaybackPlanResult(false, "not-found", null, null);
        if (driver is not IFileSystemLocalPath local)
            return new PlaybackPlanResult(false, "not-local", null, null);

        var upath = new UPath(Normalize(fullPath));
        if (!_mount.Root.FileExists(upath)) return new PlaybackPlanResult(false, "not-found", null, null);
        var entry = _mount.Root.GetFileEntry(upath);
        if (!local.TryGetLocalPath(_mount.ToDriverRelativePath(fullPath), out var physical))
            return new PlaybackPlanResult(false, "not-local", null, null);

        var ffmpeg = await _ffmpeg.ResolveAsync(_options.Current.FfmpegPath, ct).ConfigureAwait(false);
        if (ffmpeg is null) return new PlaybackPlanResult(false, "ffmpeg-unavailable", null, null);

        var media = await ProbeAsync(fullPath, physical, entry, ffmpeg, ct).ConfigureAwait(false);
        if (media is null) return new PlaybackPlanResult(false, "probe-unavailable", null, null);

        // 挂载开关关掉或驱动不支持时，ffmpeg 相关的三种模式都不可用（Direct Play 仍可能成立）。
        var transcodeSwitchedOn = driver is IVideoTranscodeSwitch sw && sw.VideoTranscodeEnabled;
        var videoAvailable = false;
        if (transcodeSwitchedOn)
        {
            var status = await _transcodes.GetStatusAsync(fullPath, ct).ConfigureAwait(false);
            videoAvailable = status.Enabled;
        }

        var resources = new PlaybackResources(
            RemuxAvailable: transcodeSwitchedOn,
            AudioTranscodeAvailable: transcodeSwitchedOn,
            VideoTranscodeAvailable: videoAvailable);
        var decision = PlaybackPolicy.Decide(media, caps, resources);
        return new PlaybackPlanResult(true, null, media, decision);
    }

    /// <summary>
    /// 按既定模式流式输出：<see cref="PlaybackMode.Remux"/>（音视频直拷贝）或
    /// <see cref="PlaybackMode.AudioTranscode"/>（视频直拷贝 + 音频转 AAC）。
    /// </summary>
    /// <param name="fullPath">文件的完整挂载路径。</param>
    /// <param name="mode">仅支持 Remux / AudioTranscode。</param>
    /// <param name="container">输出容器（<c>mp4</c> / <c>mkv</c> / <c>webm</c>）。</param>
    /// <param name="audioStream">选中的音频流下标（ffprobe 绝对下标）；空表示默认轨。</param>
    /// <param name="startSeconds">起播偏移（秒）；0 表示从头。</param>
    /// <param name="output">输出目标（HTTP 响应体）。</param>
    /// <param name="ct">请求取消令牌（客户端断开时终止 ffmpeg）。</param>
    public async Task<PlaybackStreamOutcome> StreamAsync(
        string fullPath,
        PlaybackMode mode,
        string? container,
        int? audioStream,
        double startSeconds,
        Stream output,
        CancellationToken ct)
    {
        if (mode is not (PlaybackMode.Remux or PlaybackMode.AudioTranscode))
            return new PlaybackStreamOutcome(false, -1, "unsupported-mode");

        var driver = _mount.FindDriverForPath(fullPath);
        if (driver is not IFileSystemLocalPath local)
            return new PlaybackStreamOutcome(false, -1, "not-local");

        var upath = new UPath(Normalize(fullPath));
        if (!_mount.Root.FileExists(upath)) return new PlaybackStreamOutcome(false, -1, "not-found");
        var entry = _mount.Root.GetFileEntry(upath);
        if (!local.TryGetLocalPath(_mount.ToDriverRelativePath(fullPath), out var physical))
            return new PlaybackStreamOutcome(false, -1, "not-local");

        var ffmpeg = await _ffmpeg.ResolveAsync(_options.Current.FfmpegPath, ct).ConfigureAwait(false);
        if (ffmpeg is null) return new PlaybackStreamOutcome(false, -1, "ffmpeg-unavailable");

        var media = await ProbeAsync(fullPath, physical, entry, ffmpeg, ct).ConfigureAwait(false);
        if (media is null) return new PlaybackStreamOutcome(false, -1, "probe-unavailable");

        var target = string.IsNullOrWhiteSpace(container) ? "mp4" : MediaNaming.NormalizeContainerAlias(container);
        var arguments = BuildStreamArguments(
            physical, media, mode, target, audioStream, Math.Max(0, startSeconds));
        var result = await _runner.StreamAsync(ffmpeg.Executable, arguments, output, StreamingTimeout, ct)
            .ConfigureAwait(false);
        if (!result.Success && !ct.IsCancellationRequested)
        {
            _log.LogDebug("playback: stream ffmpeg failed mode={Mode} code={Code} err={Err}",
                mode, result.ExitCode, result.StandardError);
        }
        return new PlaybackStreamOutcome(
            result.Started,
            result.ExitCode,
            result.Success || ct.IsCancellationRequested ? null : "ffmpeg-failed");
    }

    /// <summary>
    /// 拼出 Remux / 仅音频转码的 ffmpeg 参数（纯函数，便于测试）。
    /// <list type="bullet">
    /// <item><b>映射</b>：只显式映射选中的视频/音频流（<c>-map 0:idx</c>），不带字幕与数据流 ——
    /// 字幕由播放器另行加载，带进来会让 mp4 封装失败。</item>
    /// <item><b>拷贝</b>：Remux 音视频都 <c>copy</c>；仅音频转码只把音频转 AAC（192k / 双声道），
    /// 视频 <c>copy</c>，不解码视频。</item>
    /// <item><b>流式封装</b>：mp4 用 <c>frag_keyframe+empty_moov+default_base_moof</c>，
    /// 首片立刻可播、不需要等整部影片写完；输出到 <c>pipe:1</c> 直通 HTTP 响应。</item>
    /// </list>
    /// </summary>
    internal static IReadOnlyList<string> BuildStreamArguments(
        string sourcePath,
        MediaInfo info,
        PlaybackMode mode,
        string container,
        int? audioStream,
        double startSeconds = 0)
    {
        var video = info.PrimaryVideo;
        var audio = SelectAudioForStream(info, audioStream);

        var arguments = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error" };
        if (startSeconds > 0)
            arguments.AddRange(["-ss", Format(startSeconds)]);

        arguments.AddRange(["-i", sourcePath]);

        if (video is not null) arguments.AddRange(["-map", $"0:{video.Index}"]);
        if (audio is not null) arguments.AddRange(["-map", $"0:{audio.Index}"]);
        arguments.AddRange(["-sn", "-dn"]);

        if (mode == PlaybackMode.Remux)
        {
            if (video is not null) arguments.AddRange(["-c:v", "copy"]);
            if (audio is not null) arguments.AddRange(["-c:a", "copy"]);
            else arguments.Add("-an");
        }
        else
        {
            if (video is not null) arguments.AddRange(["-c:v", "copy"]);
            if (audio is not null)
            {
                arguments.AddRange([
                    "-c:a", "aac",
                    "-b:a", AudioTranscodeBitrate,
                    "-ac", AudioTranscodeChannels.ToString(CultureInfo.InvariantCulture),
                ]);
            }
            else
            {
                // 没有音轨可转：只保留视频（并禁止 ffmpeg 去找不存在的音轨）。
                arguments.Add("-an");
            }
        }

        arguments.AddRange(["-avoid_negative_ts", "make_zero"]);

        switch (container)
        {
            case "mp4":
                arguments.AddRange(["-movflags", "frag_keyframe+empty_moov+default_base_moof", "-f", "mp4"]);
                break;
            case "mkv":
                arguments.AddRange(["-f", "matroska"]);
                break;
            case "webm":
                arguments.AddRange(["-f", "webm"]);
                break;
            default:
                arguments.AddRange(["-f", container]);
                break;
        }

        arguments.Add("pipe:1");
        return arguments;

        static string Format(double seconds) => seconds.ToString("0.###", CultureInfo.InvariantCulture);
    }

    private static MediaAudioStream? SelectAudioForStream(MediaInfo info, int? audioStreamIndex)
    {
        if (audioStreamIndex is { } index)
        {
            var selected = info.Audio.FirstOrDefault(a => a.Index == index);
            if (selected is not null) return selected;
        }
        return info.DefaultAudio;
    }

    // ---- 探测 ----

    private async Task<MediaInfo?> ProbeAsync(
        string fullPath, string physical, FileEntry entry, FfmpegInfo ffmpeg, CancellationToken ct)
    {
        var size = entry.Length;
        var mtime = entry.LastWriteTime.ToUniversalTime().Ticks;
        if (_probes.TryGetValue(fullPath, out var cached) &&
            cached.Size == size && cached.Mtime == mtime && cached.ExpireAt > DateTimeOffset.UtcNow)
            return cached.Media;

        var media = await ProbeCoreAsync(physical, ffmpeg, ct).ConfigureAwait(false);
        _probes[fullPath] = new ProbeEntry(
            size, mtime, media, DateTimeOffset.UtcNow + (media is null ? ProbeFailureTtl : ProbeSuccessTtl));
        return media;
    }

    private async Task<MediaInfo?> ProbeCoreAsync(string physical, FfmpegInfo ffmpeg, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(ffmpeg.ProbeExecutable)) return null;
        var run = await _runner.RunAsync(
            ffmpeg.ProbeExecutable,
            [
                "-v", "error",
                "-print_format", "json",
                "-show_format",
                "-show_streams",
                "-show_chapters",
                physical,
            ],
            ProbeTimeout,
            ct,
            MaxProbeOutputChars).ConfigureAwait(false);
        if (!run.Success) return null;
        return MediaProbeParser.Parse(run.StandardOutput, physical);
    }

    private static string Normalize(string path)
        => string.IsNullOrEmpty(path) ? "/" : path.StartsWith('/') ? path : "/" + path;

    private sealed record ProbeEntry(long Size, long Mtime, MediaInfo? Media, DateTimeOffset ExpireAt);
}
