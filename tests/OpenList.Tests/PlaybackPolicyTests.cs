using OpenList.Infrastructure.Transcode;

namespace OpenList.Tests;

/// <summary>
/// M2 / §4.2 统一播放决策的纯逻辑测试：ffprobe JSON 解析、DirectPlay → Remux →
/// 仅音频转码 → 视频转码的决策矩阵，以及 Remux / 仅音频转码的 ffmpeg 参数拼装。
/// 不启动真实 ffmpeg（真实编解码链路另由手工 / 端到端验证）。
/// </summary>
public class PlaybackPolicyTests
{
    private const string SampleMkvJson = """
    {
      "format": { "format_name": "matroska,webm", "duration": "120.500000", "bit_rate": "8000000" },
      "streams": [
        { "index": 0, "codec_type": "video", "codec_name": "hevc", "profile": "Main 10", "level": 150,
          "width": 3840, "height": 2160, "sample_aspect_ratio": "4:3", "avg_frame_rate": "24000/1001",
          "pix_fmt": "yuv420p10le", "color_transfer": "smpte2084",
          "side_data_list": [ { "side_data_type": "Display Matrix", "rotation": -90 } ],
          "disposition": { "default": 1 } },
        { "index": 1, "codec_type": "video", "codec_name": "mjpeg", "width": 600, "height": 600,
          "disposition": { "attached_pic": 1 } },
        { "index": 2, "codec_type": "audio", "codec_name": "aac", "channels": 2, "sample_rate": "48000",
          "tags": { "language": "jpn", "title": "Japanese" }, "disposition": { "default": 1 } },
        { "index": 3, "codec_type": "audio", "codec_name": "ac3", "channels": 6, "sample_rate": "48000",
          "disposition": { "default": 0 } },
        { "index": 4, "codec_type": "subtitle", "codec_name": "ass",
          "tags": { "language": "chi", "title": "简体" }, "disposition": { "default": 1, "forced": 1 } }
      ],
      "chapters": [
        { "start_time": "0.000000", "end_time": "10.500000", "tags": { "title": "Opening" } }
      ]
    }
    """;

    // ---- 探测解析 ----

    [Test]
    public async Task Parse_ReadsVideoAudioSubtitleChapters_AndSkipsCoverArt()
    {
        var info = MediaProbeParser.Parse(SampleMkvJson, "movie.mkv");
        await Assert.That(info).IsNotNull();
        await Assert.That(info!.Container).IsEqualTo("mkv");
        await Assert.That(info.DurationSeconds).IsCloseTo(120.5, 0.001);
        await Assert.That(info.Bitrate).IsCloseTo(8_000_000, 1);

        // 封面图（attached_pic）不能算正片，主视频流是 index 0。
        await Assert.That(info.Video.Count).IsEqualTo(1);
        var video = info.PrimaryVideo!;
        await Assert.That(video.Index).IsEqualTo(0);
        await Assert.That(video.Codec).IsEqualTo("hevc");
        await Assert.That(video.Level).IsEqualTo(150);
        await Assert.That(video.Width).IsEqualTo(3840);
        await Assert.That(video.Height).IsEqualTo(2160);
        await Assert.That(video.Rotation).IsEqualTo(270);
        await Assert.That(video.SampleAspect).IsCloseTo(4d / 3d, 0.001);
        await Assert.That(video.Fps).IsCloseTo(24000d / 1001d, 0.0001);
        await Assert.That(video.BitDepth).IsEqualTo(10);
        await Assert.That(video.IsHdr).IsTrue();
        await Assert.That(video.IsDolbyVision).IsFalse();

        await Assert.That(info.Audio.Count).IsEqualTo(2);
        var defaultAudio = info.DefaultAudio!;
        await Assert.That(defaultAudio.Index).IsEqualTo(2);
        await Assert.That(defaultAudio.Codec).IsEqualTo("aac");
        await Assert.That(defaultAudio.Channels).IsEqualTo(2);
        await Assert.That(defaultAudio.Language).IsEqualTo("jpn");
        await Assert.That(defaultAudio.Title).IsEqualTo("Japanese");
        await Assert.That(info.Audio[1].Codec).IsEqualTo("ac3");
        await Assert.That(info.Audio[1].Channels).IsEqualTo(6);

        await Assert.That(info.Subtitle.Count).IsEqualTo(1);
        await Assert.That(info.Subtitle[0].Codec).IsEqualTo("ass");
        await Assert.That(info.Subtitle[0].IsDefault).IsTrue();
        await Assert.That(info.Subtitle[0].IsForced).IsTrue();

        await Assert.That(info.Chapters.Count).IsEqualTo(1);
        await Assert.That(info.Chapters[0].Title).IsEqualTo("Opening");
        await Assert.That(info.Chapters[0].EndSeconds).IsCloseTo(10.5, 0.001);
    }

    [Test]
    public async Task Parse_UsesFileExtension_ToTellWebmFromMkv()
    {
        await Assert.That(MediaProbeParser.Parse(SampleMkvJson, "clip.webm")!.Container).IsEqualTo("webm");
        await Assert.That(MediaProbeParser.Parse(SampleMkvJson, "clip.mkv")!.Container).IsEqualTo("mkv");
    }

    [Test]
    public async Task Parse_ReturnsNull_ForInvalidOrNoAudioVideo()
    {
        await Assert.That(MediaProbeParser.Parse("not json")).IsNull();
        await Assert.That(MediaProbeParser.Parse("")).IsNull();
        const string onlyCover = """
        { "format": { "format_name": "mp3", "duration": "10" },
          "streams": [ { "index": 0, "codec_type": "video", "codec_name": "mjpeg",
                         "width": 100, "height": 100, "disposition": { "attached_pic": 1 } } ] }
        """;
        await Assert.That(MediaProbeParser.Parse(onlyCover)).IsNull();
    }

    [Test]
    public async Task NormalizeCodec_MapsClientAndProbeAliases()
    {
        await Assert.That(MediaNaming.NormalizeCodec("avc1")).IsEqualTo("h264");
        await Assert.That(MediaNaming.NormalizeCodec("H265")).IsEqualTo("hevc");
        await Assert.That(MediaNaming.NormalizeCodec("hev1")).IsEqualTo("hevc");
        await Assert.That(MediaNaming.NormalizeCodec("av01")).IsEqualTo("av1");
        await Assert.That(MediaNaming.NormalizeCodec("easy")).IsEqualTo("easy");
        await Assert.That(MediaNaming.NormalizeContainerAlias("matroska")).IsEqualTo("mkv");
        await Assert.That(MediaNaming.NormalizeContainerAlias("mov")).IsEqualTo("mp4");
    }

    [Test]
    public async Task Interlaced_OnlyBrowserRequiresProgressive_AndMountSwitchIsRespected()
    {
        const string json = """
        {"format":{"format_name":"mp4","duration":"10"},"streams":[
        {"index":0,"codec_type":"video","codec_name":"h264","width":1920,"height":1080,"avg_frame_rate":"30000/1001","field_order":"tt"},
        {"index":1,"codec_type":"audio","codec_name":"aac","channels":2}]}
        """;
        var media = MediaProbeParser.Parse(json, "sample.mp4")!;
        await Assert.That(media.PrimaryVideo!.FieldOrder).IsEqualTo("tt");
        await Assert.That(media.PrimaryVideo.IsInterlaced).IsTrue();
        var web = PlaybackPolicy.Decide(media, PlaybackCapabilities.BrowserDefault, AllResources);
        await Assert.That(web.Mode).IsEqualTo(PlaybackMode.VideoTranscode);
        await Assert.That(web.Available).IsTrue();
        await Assert.That(web.Reasons).Contains("video-interlaced");
        var unavailable = PlaybackPolicy.Decide(media, PlaybackCapabilities.BrowserDefault, new(false, false, false));
        await Assert.That(unavailable.Available).IsFalse();
        await Assert.That(unavailable.Reasons).Contains("video-interlaced");
        var local = PlaybackPolicy.Decide(media, PlaybackCapabilities.BrowserDefault with { RequiresProgressiveVideo = false }, AllResources);
        await Assert.That(local.Mode).IsEqualTo(PlaybackMode.DirectPlay);
        foreach (var value in new[] { "progressive", "unknown", "" })
        {
            var ordinary = MediaProbeParser.Parse(json.Replace("tt", value), "sample.mp4")!;
            await Assert.That(ordinary.PrimaryVideo!.IsInterlaced).IsFalse();
            await Assert.That(PlaybackPolicy.Decide(ordinary, PlaybackCapabilities.BrowserDefault, AllResources).Mode).IsEqualTo(PlaybackMode.DirectPlay);
        }
    }

    // ---- 播放决策矩阵 ----

    [Test]
    public async Task Decide_DirectPlay_WhenEverythingSupported()
    {
        var info = MakeInfo(container: "mp4", videoCodec: "h264", audioCodec: "aac");
        var decision = PlaybackPolicy.Decide(info, PlaybackCapabilities.BrowserDefault, AllResources);

        await Assert.That(decision.Mode).IsEqualTo(PlaybackMode.DirectPlay);
        await Assert.That(decision.Available).IsTrue();
        await Assert.That(decision.Container).IsEqualTo("mp4");
        await Assert.That(decision.Audio!.Index).IsEqualTo(1);
        await Assert.That(decision.QualityId).IsNull();
    }

    [Test]
    public async Task Decide_Remux_WhenOnlyContainerUnsupported()
    {
        var info = MakeInfo(container: "mkv", videoCodec: "h264", audioCodec: "aac");
        var decision = PlaybackPolicy.Decide(info, PlaybackCapabilities.BrowserDefault, AllResources);

        await Assert.That(decision.Mode).IsEqualTo(PlaybackMode.Remux);
        await Assert.That(decision.Available).IsTrue();
        await Assert.That(decision.Container).IsEqualTo("mp4");
        await Assert.That(decision.Reasons).Contains("container-unsupported");
    }

    [Test]
    public async Task Decide_AudioTranscode_WhenVideoCopyableButAudioCodecUnsupported()
    {
        var info = MakeInfo(container: "mkv", videoCodec: "h264", audioCodec: "dts");
        var caps = PlaybackCapabilities.BrowserDefault;
        var decision = PlaybackPolicy.Decide(info, caps, AllResources);

        await Assert.That(decision.Mode).IsEqualTo(PlaybackMode.AudioTranscode);
        await Assert.That(decision.Container).IsEqualTo("mp4");
        await Assert.That(decision.Audio!.Codec).IsEqualTo("dts");
        await Assert.That(decision.Reasons).Contains("audio-codec-unsupported");
        await Assert.That(decision.Reasons).Contains("audio-transcode");
    }

    [Test]
    public async Task Decide_VideoTranscode_WhenVideoCodecUnsupported_AndPicksQualityForBitrate()
    {
        var info = MakeInfo(container: "mp4", videoCodec: "hevc", audioCodec: "aac", bitrate: 8_000_000);
        var caps = PlaybackCapabilities.BrowserDefault with { MaxBitrate = 3_000_000 };
        var decision = PlaybackPolicy.Decide(info, caps, AllResources);

        await Assert.That(decision.Mode).IsEqualTo(PlaybackMode.VideoTranscode);
        await Assert.That(decision.Available).IsTrue();
        await Assert.That(decision.QualityId).IsEqualTo("720p");
        await Assert.That(decision.Reasons).Contains("video-codec-unsupported");
        await Assert.That(decision.Reasons).Contains("bitrate-too-high");
    }

    [Test]
    public async Task Decide_VideoTranscode_WhenBitrateOverLimitEvenIfCodecsSupported()
    {
        var info = MakeInfo(container: "mp4", videoCodec: "h264", audioCodec: "aac", bitrate: 20_000_000);
        var caps = PlaybackCapabilities.BrowserDefault with { MaxBitrate = 5_000_000 };
        var decision = PlaybackPolicy.Decide(info, caps, AllResources);

        await Assert.That(decision.Mode).IsEqualTo(PlaybackMode.VideoTranscode);
        await Assert.That(decision.QualityId).IsEqualTo("1080p");
    }

    [Test]
    public async Task Decide_Hdr_RequiresClientSupport_ElseTranscode()
    {
        var info = MakeInfo(container: "mp4", videoCodec: "hevc", audioCodec: "aac", hdr: true);
        // 客户端能解 HEVC 但不支持 HDR：不能直放，需要视频转码（不做色调映射，交给整路转码）。
        var sdrCaps = PlaybackCapabilities.BrowserDefault with { VideoCodecs = ["h264", "hevc"] };
        var hdrDecision = PlaybackPolicy.Decide(info, sdrCaps, AllResources);
        await Assert.That(hdrDecision.Mode).IsEqualTo(PlaybackMode.VideoTranscode);
        await Assert.That(hdrDecision.Reasons).Contains("video-hdr-unsupported");

        var hdrCaps = sdrCaps with { SupportsHdr = true };
        var direct = PlaybackPolicy.Decide(info, hdrCaps, AllResources);
        await Assert.That(direct.Mode).IsEqualTo(PlaybackMode.DirectPlay);
    }

    [Test]
    public async Task Decide_HonorsSelectedAudioAndSubtitleTracks()
    {
        var info = MakeInfo(container: "mp4", videoCodec: "h264", audioCodec: "aac", extraAc3: true);
        var directCaps = PlaybackCapabilities.BrowserDefault with { SelectedAudioStream = 3, SelectedSubtitleStream = 4 };
        // 选中的 ac3 不在客户端能力里 → 仅音频转码，且保留选中的流下标。
        var transcode = PlaybackPolicy.Decide(info, directCaps, AllResources);
        await Assert.That(transcode.Mode).IsEqualTo(PlaybackMode.AudioTranscode);
        await Assert.That(transcode.Audio!.Index).IsEqualTo(3);

        // 选中客户端支持的 aac 轨 → 直放，字幕选择原样透传。
        var okCaps = directCaps with { SelectedAudioStream = 1 };
        var direct = PlaybackPolicy.Decide(info, okCaps, AllResources);
        await Assert.That(direct.Mode).IsEqualTo(PlaybackMode.DirectPlay);
        await Assert.That(direct.Audio!.Index).IsEqualTo(1);
        await Assert.That(direct.Subtitle!.Index).IsEqualTo(4);
    }

    [Test]
    public async Task Decide_AudioOnly_WorksWithoutVideoStream()
    {
        var info = MakeInfo(container: "mkv", videoCodec: "h264", audioCodec: "dts", video: false);
        var decision = PlaybackPolicy.Decide(info, PlaybackCapabilities.BrowserDefault, AllResources);

        await Assert.That(decision.Video).IsNull();
        await Assert.That(decision.Mode).IsEqualTo(PlaybackMode.AudioTranscode);
        await Assert.That(decision.Container).IsEqualTo("mp4");
    }

    [Test]
    public async Task Decide_FallsBackToVideoTranscode_WhenNoContainerFitsCopiedCodecs()
    {
        // 客户端只认 webm，而源是 mp4 + h264：webm 装不下 h264，既不能 Remux 也不能只转音频。
        var info = MakeInfo(container: "mp4", videoCodec: "h264", audioCodec: "aac");
        var caps = new PlaybackCapabilities
        {
            Containers = ["webm"],
            VideoCodecs = ["h264"],
            AudioCodecs = ["aac"],
        };
        var decision = PlaybackPolicy.Decide(info, caps, AllResources);

        await Assert.That(decision.Mode).IsEqualTo(PlaybackMode.VideoTranscode);
        await Assert.That(decision.Reasons).Contains("remux-container-unsupported");
    }

    [Test]
    public async Task Decide_ReportsUnavailable_WhenFallbackTranscodeDisabled()
    {
        var info = MakeInfo(container: "mkv", videoCodec: "h264", audioCodec: "aac");
        var decision = PlaybackPolicy.Decide(
            info,
            PlaybackCapabilities.BrowserDefault,
            new PlaybackResources(RemuxAvailable: false, AudioTranscodeAvailable: false, VideoTranscodeAvailable: false));

        await Assert.That(decision.Available).IsFalse();
        await Assert.That(decision.Mode).IsEqualTo(PlaybackMode.VideoTranscode);
        await Assert.That(decision.QualityId).IsNull();
        await Assert.That(decision.Reasons).Contains("video-transcode-unavailable");
    }

    [Test]
    public async Task Decide_RemuxUnavailable_SkipsRemuxToVideoTranscode()
    {
        var info = MakeInfo(container: "mkv", videoCodec: "h264", audioCodec: "aac");
        var decision = PlaybackPolicy.Decide(
            info,
            PlaybackCapabilities.BrowserDefault,
            new PlaybackResources(RemuxAvailable: false, AudioTranscodeAvailable: true, VideoTranscodeAvailable: true));

        // 仅 Remux 关闭时，不应当退而求其次地「凭空」转音频（源音频本来能直拷），而是走视频转码并说明原因。
        await Assert.That(decision.Mode).IsEqualTo(PlaybackMode.VideoTranscode);
        await Assert.That(decision.Reasons).Contains("remux-unavailable");
    }

    // ---- ffmpeg 参数 ----

    [Test]
    public async Task BuildStreamArguments_Remux_CopiesBothAndFragmentsMp4()
    {
        var info = MakeInfo(container: "mkv", videoCodec: "h264", audioCodec: "aac");
        var args = PlaybackService.BuildStreamArguments("C:/v/a.mkv", info, PlaybackMode.Remux, "mp4", audioStream: 1, startSeconds: 12.5);

        await Assert.That(ArgsAt(args, "-c:v")).IsEqualTo("copy");
        await Assert.That(ArgsAt(args, "-c:a")).IsEqualTo("copy");
        await Assert.That(ArgsAt(args, "-f")).IsEqualTo("mp4");
        await Assert.That(ArgsAt(args, "-movflags")).IsEqualTo("frag_keyframe+empty_moov+default_base_moof");
        await Assert.That(args[^1]).IsEqualTo("pipe:1");

        // 只映射选中的音视频流，不带字幕 / 数据流。
        await Assert.That(Maps(args).ToArray()).IsEquivalentTo(new[] { "0:0", "0:1" });
        await Assert.That(args).Contains("-sn");
        await Assert.That(args).Contains("-dn");

        // -ss 必须在 -i 之前（快速定位）。
        await Assert.That(ArgsAt(args, "-ss")).IsEqualTo("12.5");
        await Assert.That(IndexOf(args, "-ss") < IndexOf(args, "-i")).IsTrue();
    }

    [Test]
    public async Task BuildStreamArguments_AudioTranscode_CopiesVideoAndConvertsAudioToAac()
    {
        var info = MakeInfo(container: "mkv", videoCodec: "h264", audioCodec: "dts");
        var args = PlaybackService.BuildStreamArguments("C:/v/a.mkv", info, PlaybackMode.AudioTranscode, "mp4", audioStream: 1);

        await Assert.That(ArgsAt(args, "-c:v")).IsEqualTo("copy");
        await Assert.That(ArgsAt(args, "-c:a")).IsEqualTo("aac");
        await Assert.That(ArgsAt(args, "-b:a")).IsEqualTo("192k");
        await Assert.That(ArgsAt(args, "-ac")).IsEqualTo("2");
        await Assert.That(ArgsAt(args, "-movflags")).IsEqualTo("frag_keyframe+empty_moov+default_base_moof");
        await Assert.That(IndexOf(args, "-ss")).IsEqualTo(-1);
    }

    [Test]
    public async Task BuildStreamArguments_Matroska_OmitsMp4Flags_AndHandlesNoAudio()
    {
        var info = MakeInfo(container: "mp4", videoCodec: "h264", audioCodec: null);
        var args = PlaybackService.BuildStreamArguments("C:/v/a.mp4", info, PlaybackMode.Remux, "mkv", audioStream: null);

        await Assert.That(ArgsAt(args, "-f")).IsEqualTo("matroska");
        await Assert.That(IndexOf(args, "-movflags")).IsEqualTo(-1);
        await Assert.That(args).Contains("-an");
        await Assert.That(IndexOf(args, "-c:a")).IsEqualTo(-1);
        await Assert.That(Maps(args).ToArray()).IsEquivalentTo(new[] { "0:0" });
    }

    // ---- 测试夹具 ----

    private static readonly PlaybackResources AllResources = new(true, true, true);

    private static MediaInfo MakeInfo(
        string container,
        string videoCodec,
        string? audioCodec,
        bool hdr = false,
        double bitrate = 5_000_000,
        bool extraAc3 = false,
        bool video = true)
    {
        var videos = video
            ? new List<MediaVideoStream>
            {
                new(0, MediaNaming.NormalizeCodec(videoCodec), "High", 41, 1920, 1080, 0, 1d, 25d, 8, "yuv420p", hdr, false, bitrate)
            }
            : [];
        var audios = new List<MediaAudioStream>();
        if (audioCodec is not null)
            audios.Add(new MediaAudioStream(1, MediaNaming.NormalizeCodec(audioCodec), null, 2, 48000, "eng", null, true, 192_000));
        if (extraAc3)
            audios.Add(new MediaAudioStream(3, "ac3", null, 6, 48000, "jpn", null, false, 384_000));
        var subtitles = new List<MediaSubtitleStream>
        {
            new(4, "subrip", "chi", "简体", false, false),
        };
        return new MediaInfo(container, container, 120d, bitrate, videos, audios, subtitles, []);
    }

    private static string? ArgsAt(IReadOnlyList<string> args, string flag)
    {
        var index = IndexOf(args, flag);
        return index >= 0 && index + 1 < args.Count ? args[index + 1] : null;
    }

    private static int IndexOf(IReadOnlyList<string> args, string flag)
    {
        for (var i = 0; i < args.Count; i++)
            if (args[i] == flag) return i;
        return -1;
    }

    private static IEnumerable<string> Maps(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count - 1; i++)
            if (args[i] == "-map") yield return args[i + 1];
    }
}
