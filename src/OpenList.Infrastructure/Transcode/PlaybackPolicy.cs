namespace OpenList.Infrastructure.Transcode;

/// <summary>统一播放决策的输出模式（按优先级从高到低）。</summary>
public enum PlaybackMode
{
    /// <summary>直接播放源文件（容器、视频编码、音频编码、码率与显示能力都满足）。</summary>
    DirectPlay,

    /// <summary>无损转封装：只换容器，视频音频都直拷贝。</summary>
    Remux,

    /// <summary>仅音频转码：视频直拷贝，音频转 AAC，封装进客户端支持的容器。</summary>
    AudioTranscode,

    /// <summary>视频转码：走已有的按需 HLS（libx264 + AAC）。</summary>
    VideoTranscode,
}

/// <summary>客户端声明的播放能力（由调用方从设备 / 浏览器 / 客户端配置传入）。</summary>
public sealed record PlaybackCapabilities
{
    /// <summary>能直接播的容器名（<c>mp4</c> / <c>mkv</c> / <c>webm</c> ...）；空集合表示都不支持。</summary>
    public IReadOnlyList<string> Containers { get; init; } = [];

    /// <summary>能直接解码的视频编码（<c>h264</c> / <c>hevc</c> / <c>vp9</c> / <c>av1</c> ...）。</summary>
    public IReadOnlyList<string> VideoCodecs { get; init; } = [];

    /// <summary>能直接解码的音频编码（<c>aac</c> / <c>mp3</c> / <c>opus</c> ...）。</summary>
    public IReadOnlyList<string> AudioCodecs { get; init; } = [];

    /// <summary>最大码率（bit/s）；0 或负数表示不限制。</summary>
    public double MaxBitrate { get; init; }

    /// <summary>最大显示宽度；0 表示不限制。</summary>
    public int MaxWidth { get; init; }

    /// <summary>最大显示高度；0 表示不限制。</summary>
    public int MaxHeight { get; init; }

    /// <summary>最大声道数；0 表示不限制。</summary>
    public int MaxChannels { get; init; }

    /// <summary>是否支持 HDR（PQ / HLG / Dolby Vision）直出。</summary>
    public bool SupportsHdr { get; init; }

    /// <summary>浏览器要求逐行视频；原生客户端可继续直接解码交错源。</summary>
    public bool RequiresProgressiveVideo { get; init; }

    /// <summary>选中的音轨（ffprobe 的绝对流下标）；空表示用源默认轨。</summary>
    public int? SelectedAudioStream { get; init; }

    /// <summary>选中的字幕轨（绝对流下标）；空表示不选。</summary>
    public int? SelectedSubtitleStream { get; init; }

    /// <summary>浏览器 / 常见 Web 播放器的默认能力（未显式传能力时使用）。</summary>
    public static PlaybackCapabilities BrowserDefault { get; } = new()
    {
        Containers = ["mp4", "webm"],
        VideoCodecs = ["h264", "vp8", "vp9", "av1"],
        AudioCodecs = ["aac", "mp3", "opus", "vorbis", "flac"],
        MaxChannels = 2,
        RequiresProgressiveVideo = true,
    };
}

/// <summary>服务端当前可用于播放的资源能力。</summary>
public sealed record PlaybackResources(
    bool RemuxAvailable,
    bool AudioTranscodeAvailable,
    bool VideoTranscodeAvailable);

/// <summary>统一播放决策结果。</summary>
/// <param name="Mode">选定的播放模式。</param>
/// <param name="Available">服务端是否能兑现该模式（视频转码关闭时可能为 false）。</param>
/// <param name="Container">输出容器（DirectPlay 为源容器；Remux/AudioTranscode 为目标容器；VideoTranscode 为 <c>hls</c>）。</param>
/// <param name="Video">选中的视频流（源第一条，无视频时为 null）。</param>
/// <param name="Audio">选中的音频流（客户端指定的优先，其次默认轨）；无音频时为 null。</param>
/// <param name="Subtitle">选中的字幕流（仅透传选择，不影响模式）；未选或找不到时为 null。</param>
/// <param name="QualityId">VideoTranscode 时建议的清晰度档位 id（如 <c>720p</c>）；不可用或未知时为 null。</param>
/// <param name="Reasons">决策依据 / 降级原因（面向诊断与播放信息面板）。</param>
public sealed record PlaybackDecision(
    PlaybackMode Mode,
    bool Available,
    string Container,
    MediaVideoStream? Video,
    MediaAudioStream? Audio,
    MediaSubtitleStream? Subtitle,
    string? QualityId,
    IReadOnlyList<string> Reasons);

/// <summary>
/// 统一播放决策的纯逻辑：输入源探测信息、客户端能力、轨道选择、码率上限与服务端资源，
/// 按「Direct Play → Remux → 仅音频转码 → 视频转码」顺序给出结论。
/// <para>
/// 这条顺序对应 §4.2：能直放就直放；只是容器不兼容就无损转封装；
/// 视频能解但音频解不了就只转音频（<b>不要</b>把所有 MKV 统一转成 H.264）；都不行才整路转码。
/// </para>
/// </summary>
public static class PlaybackPolicy
{
    /// <summary>做一次播放决策。</summary>
    public static PlaybackDecision Decide(
        MediaInfo info, PlaybackCapabilities capabilities, PlaybackResources resources)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(capabilities);
        ArgumentNullException.ThrowIfNull(resources);

        var containers = new HashSet<string>(
            capabilities.Containers.Select(MediaNaming.NormalizeContainerAlias), StringComparer.Ordinal);
        var videoCodecs = new HashSet<string>(
            capabilities.VideoCodecs.Select(MediaNaming.NormalizeCodec), StringComparer.Ordinal);
        var audioCodecs = new HashSet<string>(
            capabilities.AudioCodecs.Select(MediaNaming.NormalizeCodec), StringComparer.Ordinal);

        var video = info.PrimaryVideo;
        var audio = SelectAudio(info, capabilities.SelectedAudioStream);
        var subtitle = SelectSubtitle(info, capabilities.SelectedSubtitleStream);

        var reasons = new List<string>();

        // ---- 1. Direct Play ----
        var containerOk = containers.Contains(info.Container);
        if (!containerOk) reasons.Add("container-unsupported");

        var videoWhy = CheckVideoCopy(video, videoCodecs, capabilities);
        if (videoWhy is not null) reasons.Add(videoWhy);

        var audioWhy = CheckAudioCopy(audio, audioCodecs, capabilities);
        if (audioWhy is not null) reasons.Add(audioWhy);

        var bitrateTooHigh = IsBitrateOverLimit(info, capabilities);
        if (bitrateTooHigh) reasons.Add("bitrate-too-high");

        if (containerOk && videoWhy is null && audioWhy is null && !bitrateTooHigh)
        {
            return new PlaybackDecision(
                PlaybackMode.DirectPlay, true, info.Container, video, audio, subtitle, null, reasons);
        }

        // ---- 2. Remux：只换容器，音视频直拷贝 ----
        // 码率上限只能靠视频转码解决；HDR / 分辨率 / 视频编码不满足同样只能转码。
        var videoCopyOk = videoWhy is null;
        if (resources.RemuxAvailable && videoCopyOk && audioWhy is null && !bitrateTooHigh)
        {
            var target = PickOutputContainer(containers, video?.Codec, audio?.Codec);
            if (target is not null)
            {
                return new PlaybackDecision(
                    PlaybackMode.Remux, true, target, video, audio, subtitle, null,
                    reasons.Count > 0 ? reasons : ["remux"]);
            }
            reasons.Add("remux-container-unsupported");
        }
        else if (!resources.RemuxAvailable && videoCopyOk && audioWhy is null && !bitrateTooHigh)
        {
            reasons.Add("remux-unavailable");
        }

        // ---- 3. 仅音频转码：视频直拷贝，音频转 AAC ----
        // 只在「音频确实需要转（编码不支持 / 声道超限）」时使用；客户端还需支持 AAC 与目标容器。
        if (audioWhy is not null && videoCopyOk && !bitrateTooHigh &&
            resources.AudioTranscodeAvailable && audioCodecs.Contains("aac"))
        {
            var target = PickOutputContainer(containers, video?.Codec, "aac");
            if (target is not null)
            {
                reasons.Add("audio-transcode");
                return new PlaybackDecision(
                    PlaybackMode.AudioTranscode, true, target, video, audio, subtitle, null, reasons);
            }
        }
        else if (audioWhy is not null && !resources.AudioTranscodeAvailable)
        {
            reasons.Add("audio-transcode-unavailable");
        }

        // ---- 4. 视频转码（按需 HLS） ----
        if (resources.VideoTranscodeAvailable)
        {
            var quality = PickQuality(info, capabilities.MaxBitrate);
            if (!reasons.Contains("video-transcode", StringComparer.Ordinal)) reasons.Add("video-transcode");
            return new PlaybackDecision(
                PlaybackMode.VideoTranscode, true, "hls", video, audio, subtitle, quality, reasons);
        }

        reasons.Add("video-transcode-unavailable");
        return new PlaybackDecision(
            PlaybackMode.VideoTranscode, false, "hls", video, audio, subtitle, null, reasons);
    }

    /// <summary>客户端显式选择的音轨；未选或找不到时回落到默认轨。</summary>
    public static MediaAudioStream? SelectAudio(MediaInfo info, int? selectedIndex)
    {
        if (selectedIndex is { } index)
        {
            var selected = info.Audio.FirstOrDefault(a => a.Index == index);
            if (selected is not null) return selected;
        }
        return info.DefaultAudio;
    }

    /// <summary>客户端显式选择的字幕轨；未选或找不到时为 null。</summary>
    public static MediaSubtitleStream? SelectSubtitle(MediaInfo info, int? selectedIndex)
    {
        if (selectedIndex is not { } index) return null;
        return info.Subtitle.FirstOrDefault(s => s.Index == index);
    }

    /// <summary>检查视频流能否直拷贝（不支持时返回原因码）。</summary>
    private static string? CheckVideoCopy(
        MediaVideoStream? video, HashSet<string> supportedCodecs, PlaybackCapabilities capabilities)
    {
        if (video is null) return null;
        if (!supportedCodecs.Contains(video.Codec)) return "video-codec-unsupported";
        if (video.IsInterlaced && capabilities.RequiresProgressiveVideo) return "video-interlaced";
        if (video.IsHdr && !capabilities.SupportsHdr) return "video-hdr-unsupported";
        if (capabilities.MaxWidth > 0 || capabilities.MaxHeight > 0)
        {
            var size = video.DisplaySize;
            if (capabilities.MaxWidth > 0 && size.Width > capabilities.MaxWidth) return "video-resolution-too-high";
            if (capabilities.MaxHeight > 0 && size.Height > capabilities.MaxHeight) return "video-resolution-too-high";
        }
        return null;
    }

    /// <summary>检查音频流能否直拷贝（不支持时返回原因码）。</summary>
    private static string? CheckAudioCopy(
        MediaAudioStream? audio, HashSet<string> supportedCodecs, PlaybackCapabilities capabilities)
    {
        if (audio is null) return null;
        if (!supportedCodecs.Contains(audio.Codec)) return "audio-codec-unsupported";
        if (capabilities.MaxChannels > 0 && audio.Channels > capabilities.MaxChannels) return "audio-channels-unsupported";
        return null;
    }

    private static bool IsBitrateOverLimit(MediaInfo info, PlaybackCapabilities capabilities)
        => capabilities.MaxBitrate > 0 && info.Bitrate > capabilities.MaxBitrate;

    /// <summary>
    /// 在客户端支持的容器里挑一个能装下给定视频/音频编码的封装容器。
    /// 顺序：mp4 → mkv → webm；同一容器对编码的兼容约束见 <see cref="ContainerAccepts"/>。
    /// </summary>
    internal static string? PickOutputContainer(
        HashSet<string> supportedContainers, string? videoCodec, string? audioCodec)
    {
        foreach (var candidate in new[] { "mp4", "mkv", "webm" })
        {
            if (!supportedContainers.Contains(candidate)) continue;
            if (!ContainerAccepts(candidate, "video", videoCodec)) continue;
            if (!ContainerAccepts(candidate, "audio", audioCodec)) continue;
            return candidate;
        }
        // 客户端只支持 mpegts 等其它容器：不作为转封装目标（ffmpeg 流式输出不稳定），留给视频转码。
        return null;
    }

    /// <summary>某个输出容器能否装下给定编码（null 表示该类型没有流，直接放行）。</summary>
    internal static bool ContainerAccepts(string container, string kind, string? codec)
    {
        if (string.IsNullOrEmpty(codec)) return true;
        var normalized = MediaNaming.NormalizeCodec(codec);
        if (kind == "video")
        {
            return container switch
            {
                "mp4" => normalized is "h264" or "hevc" or "av1" or "vp9" or "mpeg4",
                "mkv" => true,
                "webm" => normalized is "vp8" or "vp9" or "av1",
                _ => false,
            };
        }

        return container switch
        {
            "mp4" => normalized is "aac" or "mp3" or "ac3" or "eac3" or "alac" or "opus" or "flac",
            "mkv" => true,
            "webm" => normalized is "opus" or "vorbis",
            _ => false,
        };
    }

    /// <summary>视频转码时按码率上限（和源分辨率）挑一个建议档位；没有可用档位时返回 null。</summary>
    internal static string? PickQuality(MediaInfo info, double maxBitrate)
    {
        var video = info.PrimaryVideo;
        if (video is null) return null;
        var qualities = VideoQualities.ForSource(Math.Min(video.DisplaySize.Width, video.DisplaySize.Height));
        if (qualities.Count == 0) return null;
        if (maxBitrate <= 0) return qualities[0].Id;
        foreach (var quality in qualities)
        {
            if (quality.VideoBitrateKbps * 1000d <= maxBitrate) return quality.Id;
        }
        // 码率上限比最低档还低：给最低档（总比不转好，由播放器/用户再决定）。
        return qualities[^1].Id;
    }
}
