using OpenList.Core.Drivers;
using OpenList.Drivers.Local;
using OpenList.Infrastructure.Transcode;

namespace OpenList.Tests;

/// <summary>
/// 「自定义清晰度」的纯逻辑测试：档位筛选、分片数学、播放列表拼装，
/// 以及本地驱动挂载级转码开关的默认值与显式关闭。
/// 真正的 ffmpeg 编码由外部环境决定，不在这里断言像素结果。
/// </summary>
public class VideoTranscodeTests
{
    [Test]
    public async Task Interlaced_TranscodePreservesBothFields_AndOnlyChangesKnownInterlacedSources()
    {
        var probe = new VideoProbe(30, 1920, 1080, Fps: 30000d / 1001) { FieldOrder = "tt" };
        var period = HlsLayout.SegmentSecondsFor(probe.OutputFps);
        var plan = new VideoTranscodePlan("synthetic.mp4", "ffmpeg", VideoQualities.Find("720p")!, 30, probe, "qa", period);
        var args = VideoTranscodeService.BuildSessionArguments(plan, 0, 1, "qa");
        await Assert.That(probe.OutputFps).IsCloseTo(60000d / 1001, 0.0001);
        await Assert.That(ArgsAt(args, "-vf")!).Contains("bwdif=mode=send_field:parity=auto:deint=interlaced,scale=");
        var sub = VideoTranscodeService.BuildSessionArguments(plan with { SubtitleIndex = 0 }, 0, 1, "qa");
        await Assert.That(ArgsAt(sub, "-filter_complex")!).Contains("[deint][0:s:0]overlay");
        var progressive = probe with { FieldOrder = "progressive" };
        var ordinary = VideoTranscodeService.BuildSessionArguments(plan with { Probe = progressive }, 0, 1, "qa");
        await Assert.That(progressive.OutputFps).IsCloseTo(probe.Fps, 0.0001);
        await Assert.That(ArgsAt(ordinary, "-vf")!).DoesNotContain("bwdif");
    }

    // ---- 档位 ----

    [Test]
    public async Task ForSource_FiltersQualitiesAboveSource()
    {
        var qualities = VideoQualities.ForSource(1080);
        await Assert.That(qualities.Select(q => q.Id).ToArray())
            .IsEquivalentTo(new[] { "1080p", "720p", "480p", "360p" });
    }

    [Test]
    public async Task ForSource_ReturnsEmptyForTinySource()
    {
        await Assert.That(VideoQualities.ForSource(240).Count).IsEqualTo(0);
        await Assert.That(VideoQualities.CanTranscode(240)).IsFalse();
    }

    [Test]
    public async Task Find_IsCaseInsensitive_AndRejectsUnknown()
    {
        await Assert.That(VideoQualities.Find("720P")?.Id).IsEqualTo("720p");
        await Assert.That(VideoQualities.Find(" 480p ")?.Id).IsEqualTo("480p");
        await Assert.That(VideoQualities.Find("garbage")).IsNull();
        await Assert.That(VideoQualities.Find(null)).IsNull();
    }

    // ---- 分片 ----

    [Test]
    public async Task SegmentCount_RoundsUp_AndHandlesZero()
    {
        await Assert.That(HlsLayout.SegmentCount(0)).IsEqualTo(0);
        await Assert.That(HlsLayout.SegmentCount(6)).IsEqualTo(1);
        await Assert.That(HlsLayout.SegmentCount(6.1)).IsEqualTo(2);
        await Assert.That(HlsLayout.SegmentCount(60)).IsEqualTo(10);
    }

    [Test]
    public async Task SegmentDuration_LastSegmentIsRemainder()
    {
        await Assert.That(HlsLayout.SegmentDuration(20, 0)).IsEqualTo(6d);
        await Assert.That(HlsLayout.SegmentDuration(20, 2)).IsEqualTo(6d);
        // 20s → 4 片，最后一片只剩 2s
        await Assert.That(HlsLayout.SegmentDuration(20, 3)).IsEqualTo(2d);
    }

    [Test]
    public async Task BuildPlaylist_ListsEverySegment_WithSignedUrls()
    {
        var playlist = HlsLayout.BuildPlaylist(14, index => $"/p/a.mp4?sign=s&type=hls&q=720p&seg={index}");

        await Assert.That(playlist).Contains("#EXTM3U");
        await Assert.That(playlist).Contains("#EXT-X-PLAYLIST-TYPE:VOD");
        await Assert.That(playlist).Contains("#EXT-X-TARGETDURATION:6");
        await Assert.That(playlist).Contains("#EXTINF:6.000,");
        await Assert.That(playlist).Contains("#EXTINF:2.000,");
        await Assert.That(playlist).Contains("seg=0");
        await Assert.That(playlist).Contains("seg=2");
        await Assert.That(playlist.EndsWith("#EXT-X-ENDLIST\n", StringComparison.Ordinal)).IsTrue();
        // 14s → 3 片（6 + 6 + 2），不应出现第 4 片
        await Assert.That(playlist).DoesNotContain("seg=3");
    }

    // ---- 输出尺寸与分片时间线 ----

    [Test]
    public async Task Fit_Landscape_KeepsSixteenByNine_AndHitsShortEdge()
    {
        // 旧实现在这一档编出 720×406（正方形盒子约束），这里必须回到 1280×720。
        var size = VideoGeometry.Fit(1920, 1080, 720);
        await Assert.That(size.Width).IsEqualTo(1280);
        await Assert.That(size.Height).IsEqualTo(720);
    }

    [Test]
    public async Task Fit_Portrait_ShortEdgeIsWidth()
    {
        var size = VideoGeometry.Fit(1080, 1920, 720);
        await Assert.That(size.Width).IsEqualTo(720);
        await Assert.That(size.Height).IsEqualTo(1280);
    }

    [Test]
    public async Task Fit_RotatedSource_UsesDisplayOrientation()
    {
        // 手机素材：编码 1920×1080 + 90° 显示矩阵 → 屏幕上是 1080×1920，720P 应为 720×1280。
        var size = VideoGeometry.Fit(1920, 1080, 720, rotation: 90);
        await Assert.That(size.Width).IsEqualTo(720);
        await Assert.That(size.Height).IsEqualTo(1280);
        // 270°（-90°）同理；180° 不换宽高
        await Assert.That(VideoGeometry.Fit(1920, 1080, 720, rotation: 270).Width).IsEqualTo(720);
        await Assert.That(VideoGeometry.Fit(1920, 1080, 720, rotation: 180).Width).IsEqualTo(1280);
    }

    [Test]
    public async Task Fit_AnamorphicSource_UsesSquarePixelDisplaySize()
    {
        // 720×480 标着 4:3 → 方形像素显示尺寸 960×480，480P（短边 480）应为 854×480 附近，
        // 而不是按编码比例算出来的 640×480（那样画面会被压扁）。
        var size = VideoGeometry.Fit(720, 480, 360, sampleAspect: 4d / 3d);
        await Assert.That(size.Height).IsEqualTo(360);
        await Assert.That(size.Width).IsEqualTo(720);
    }

    [Test]
    public async Task Fit_NeverUpscales()
    {
        var size = VideoGeometry.Fit(960, 540, 1080);
        await Assert.That(size.Width).IsEqualTo(960);
        await Assert.That(size.Height).IsEqualTo(540);
    }

    [Test]
    public async Task Fit_AlwaysProducesEvenEdges()
    {
        foreach (var source in new[] { (1919, 1079), (1081, 1921), (1920, 806) })
        {
            var size = VideoGeometry.Fit(source.Item1, source.Item2, 720);
            await Assert.That(size.Width % 2).IsEqualTo(0);
            await Assert.That(size.Height % 2).IsEqualTo(0);
            await Assert.That(Math.Min(size.Width, size.Height) <= 720).IsTrue();
        }
    }

    [Test]
    public async Task ParseSampleAspect_HandlesProbeForms()
    {
        await Assert.That(VideoGeometry.ParseSampleAspect("1:1")).IsEqualTo(1d);
        await Assert.That(VideoGeometry.ParseSampleAspect("4:3") > 1.3 && VideoGeometry.ParseSampleAspect("4:3") < 1.4).IsTrue();
        await Assert.That(VideoGeometry.ParseSampleAspect("0:1")).IsEqualTo(1d);
        await Assert.That(VideoGeometry.ParseSampleAspect("N/A")).IsEqualTo(1d);
        await Assert.That(VideoGeometry.ParseSampleAspect(null)).IsEqualTo(1d);
    }

    // ---- 连续编码会话：一个进程编一整个窗口 ----

    [Test]
    public async Task BuildSessionArguments_EmitsSegmentMuxerRun_ForWholeWindow()
    {
        // 30 秒 / 25fps：分片周期正好 6 秒，窗口 0..1 不是尾窗。
        var probe = new VideoProbe(30, 1920, 1080, Fps: 25);
        var plan = new VideoTranscodePlan("C:/v/a.mp4", "ffmpeg", VideoQualities.Find("720p")!, 30, probe, "key");

        var args = VideoTranscodeService.BuildSessionArguments(plan, 0, 1, "C:/cache/.staging/x");

        // 一次进程连续出片：segment muxer 按周期切片，文件名用绝对下标（不用每个窗口从 0 换算）。
        await Assert.That(ArgsAt(args, "-f")).IsEqualTo("segment");
        await Assert.That(ArgsAt(args, "-segment_time")).IsEqualTo("5.999");
        await Assert.That(ArgsAt(args, "-segment_format")).IsEqualTo("mpegts");
        await Assert.That(ArgsAt(args, "-segment_start_number")).IsEqualTo("0");
        await Assert.That(ArgsAt(args, "-segment_list_type")).IsEqualTo("csv");
        await Assert.That(args[^1]).IsEqualTo(Path.Combine("C:/cache/.staging/x", "seg-%d.ts"));

        // 切点必须落在周期边界上：不强制关键帧的话 muxer 只能等源里下一个关键帧，
        // 片长会变成 6.4 秒这种值，跟清单里的 #EXTINF 对不上。
        await Assert.That(ArgsAt(args, "-force_key_frames")).IsEqualTo("expr:gte(t,n_forced*6-0.001)");

        // 时间线：窗口钉在 firstIndex*周期 + 固定保护偏移（避免 mpegts 只给首窗整体后移）。
        await Assert.That(ArgsAt(args, "-output_ts_offset")).IsEqualTo("0.1");
        await Assert.That(ArgsAt(args, "-muxdelay")).IsEqualTo("0");
        await Assert.That(ArgsAt(args, "-muxpreload")).IsEqualTo("0");

        // 非尾窗按窗口长度截断（2 片 × 6 秒）。
        await Assert.That(ArgsAt(args, "-t")).IsEqualTo("12");
        await Assert.That(ArgsAt(args, "-vf")).IsEqualTo("scale=1280:720:flags=bicubic,setsar=1");
    }

    [Test]
    public async Task BuildSessionArguments_SnapsPeriodToWholeFrames_AndReadsTailToEnd()
    {
        // 23.976fps：6 秒处没有帧，周期吸附到 144 帧 = 6.006 秒。
        var fps = VideoTranscodeService.ParseFrameRate("24000/1001");
        var period = HlsLayout.SegmentSecondsFor(fps);
        await Assert.That(Math.Abs(period - 6.006) < 1e-9).IsTrue();

        var probe = new VideoProbe(90, 1920, 1080, Fps: fps);
        var plan = new VideoTranscodePlan("C:/v/a.mp4", "ffmpeg", VideoQualities.Find("720p")!, 90, probe, "key", period);

        // 尾窗（10..14）：偏移跟周期走；不给 -t，让它读到片尾，最后一片才不会被提前截断。
        var args = VideoTranscodeService.BuildSessionArguments(plan, 10, 14, "/tmp/st");

        await Assert.That(ArgsAt(args, "-ss")).IsEqualTo("60.06");
        await Assert.That(ArgsAt(args, "-output_ts_offset")).IsEqualTo("60.16");
        await Assert.That(ArgsAt(args, "-segment_time")).IsEqualTo("6.005");
        await Assert.That(ArgsAt(args, "-force_key_frames")).IsEqualTo("expr:gte(t,n_forced*6.006-0.001)");
        await Assert.That(ArgsAt(args, "-segment_start_number")).IsEqualTo("10");
        await Assert.That(IndexOf(args, "-t")).IsEqualTo(-1);
    }

    [Test]
    public async Task SegmentSecondsFor_UsesWholeFrames_AndFallsBackWhenUnknown()
    {
        await Assert.That(HlsLayout.SegmentSecondsFor(25)).IsEqualTo(6d);
        await Assert.That(HlsLayout.SegmentSecondsFor(24)).IsEqualTo(6d);
        await Assert.That(Math.Abs(HlsLayout.SegmentSecondsFor(24000d / 1001d) - 6.006) < 1e-9).IsTrue();
        await Assert.That(Math.Abs(HlsLayout.SegmentSecondsFor(30000d / 1001d) - 6.006) < 1e-6).IsTrue();
        // 探测不到 / 明显不合理的帧率：退回 6 秒，不能把分片周期算成 0。
        await Assert.That(HlsLayout.SegmentSecondsFor(0)).IsEqualTo(6d);
        await Assert.That(HlsLayout.SegmentSecondsFor(1000)).IsEqualTo(6d);
    }

    [Test]
    public async Task ParseFrameRate_HandlesProbeForms()
    {
        await Assert.That(VideoTranscodeService.ParseFrameRate("25")).IsEqualTo(25d);
        await Assert.That(Math.Abs(VideoTranscodeService.ParseFrameRate("24000/1001") - 23.976023976) < 1e-6).IsTrue();
        await Assert.That(VideoTranscodeService.ParseFrameRate("0/0")).IsEqualTo(0d);
        await Assert.That(VideoTranscodeService.ParseFrameRate(null)).IsEqualTo(0d);
        await Assert.That(VideoTranscodeService.ParseFrameRate("garbage")).IsEqualTo(0d);
    }

    [Test]
    public async Task BuildPlaylist_WritesSnappedExtInf()
    {
        var playlist = HlsLayout.BuildPlaylist(12.5, index => $"/p/a.mp4?seg={index}", 6.006);

        await Assert.That(playlist).Contains("#EXTINF:6.006,");
        // 12.5 秒 → 3 片（6.006 + 6.006 + 0.488）
        await Assert.That(playlist).Contains("seg=2");
        await Assert.That(playlist).DoesNotContain("seg=3");
        // 目标时长是「向上取整的最近整数」，6.006 → 6
        await Assert.That(playlist).Contains("#EXT-X-TARGETDURATION:6");
    }

    // ---- 窗口网格（拖动命中窗口的地基） ----

    [Test]
    public async Task TranscodeWindow_SnapsToFixedGrid()
    {
        var window = TranscodeWindow.Segments(60);
        await Assert.That(window).IsEqualTo(10);

        // 同一窗口内的任意片都落到同一个起点 —— 顺序播放才会复用同一个会话。
        await Assert.That(TranscodeWindow.First(0, window)).IsEqualTo(0);
        await Assert.That(TranscodeWindow.First(3, window)).IsEqualTo(0);
        await Assert.That(TranscodeWindow.First(10, window)).IsEqualTo(10);
        await Assert.That(TranscodeWindow.First(19, window)).IsEqualTo(10);

        // 两个播放器停在相距很远的位置时窗口不重叠：否则会互相把对方正在编的会话顶掉。
        await Assert.That(TranscodeWindow.First(300, window)).IsEqualTo(300);
        await Assert.That(TranscodeWindow.First(305, window)).IsEqualTo(300);
    }

    [Test]
    public async Task TranscodeWindow_ClampsLastToSegmentCount_AndKeepsAtLeastOne()
    {
        var window = TranscodeWindow.Segments(60);
        await Assert.That(TranscodeWindow.Last(0, window, 14)).IsEqualTo(9);
        await Assert.That(TranscodeWindow.Last(10, window, 14)).IsEqualTo(13);
        await Assert.That(TranscodeWindow.Last(0, 1, 3)).IsEqualTo(0);

        // 预编码窗口再小也至少一片（设置里写成 1 秒不该让转码彻底不出片）。
        await Assert.That(TranscodeWindow.Segments(1)).IsEqualTo(1);
        await Assert.That(TranscodeWindow.Segments(120)).IsEqualTo(20);
    }

    [Test]
    public async Task SegmentList_ParsesClosedSegments_AndSkipsPartialLines()
    {
        // 列表每次整份重写：读到的可能是半截内容，解析不出完整文件名就跳过（下一个周期再看）。
        const string partial = "seg-0.ts,0.000000,3.080000\nseg-1.ts,3.080000,6.080000\nseg-2.t";

        var parsed = SegmentList.Parse(partial);
        await Assert.That(parsed.Count).IsEqualTo(2);
        await Assert.That(parsed[0]).IsEqualTo(0);
        await Assert.That(parsed[1]).IsEqualTo(1);

        await Assert.That(SegmentList.Parse(null).Count).IsEqualTo(0);
        await Assert.That(SegmentList.Parse(string.Empty).Count).IsEqualTo(0);

        // 乱序、重复、带引号都要收拾干净
        var messy = "seg-12.ts,9,12\nseg-2.ts,0,3\nseg-12.ts,9,12\n\"seg-7.ts\",3,6\n";
        await Assert.That(SegmentList.Parse(messy)).IsEquivalentTo(new[] { 2, 7, 12 });
    }

    private static int IndexOf(IReadOnlyList<string> values, string value)
    {
        for (var i = 0; i < values.Count; i++)
            if (values[i] == value) return i;
        return -1;
    }

    private static string ArgsAt(IReadOnlyList<string> values, string name) => values[IndexOf(values, name) + 1];


    // ---- 配置快照 ----

    [Test]
    public async Task TranscodeOptions_FallsBackToDefaults_AndDataDirCacheFolder()
    {
        var options = TranscodeOptions.FromSettings(new Dictionary<string, string>(), "C:/data");
        await Assert.That(options.CacheFolder).IsEqualTo(Path.Combine("C:/data", "transcode"));
        await Assert.That(options.CacheMaxBytes).IsEqualTo(10240L * 1024 * 1024);
        await Assert.That(options.CacheTtl).IsEqualTo(TimeSpan.FromHours(6));
        await Assert.That(options.EffectiveConcurrency).IsGreaterThan(0);
        await Assert.That(options.IdleGrace).IsEqualTo(TimeSpan.FromSeconds(60));
        await Assert.That(options.LookaheadSeconds).IsEqualTo(60);
        await Assert.That(options.FfmpegPath).IsNull();
    }

    [Test]
    public async Task TranscodeOptions_ReusesThumbnailFfmpegPath_WhenOwnIsEmpty()
    {
        var withThumb = TranscodeOptions.FromSettings(
            new Dictionary<string, string> { ["thumb_ffmpeg_path"] = "C:/ff/ffmpeg.exe" }, "C:/data");
        await Assert.That(withThumb.FfmpegPath).IsEqualTo("C:/ff/ffmpeg.exe");

        var own = TranscodeOptions.FromSettings(
            new Dictionary<string, string>
            {
                ["thumb_ffmpeg_path"] = "C:/ff/ffmpeg.exe",
                ["transcode_ffmpeg_path"] = "C:/trans/ffmpeg.exe",
            }, "C:/data");
        await Assert.That(own.FfmpegPath).IsEqualTo("C:/trans/ffmpeg.exe");
    }

    [Test]
    public async Task TranscodeOptions_HonoursExplicitSettings_AndIgnoresGarbage()
    {
        var options = TranscodeOptions.FromSettings(new Dictionary<string, string>
        {
            ["transcode_cache_max_mb"] = "512",
            ["transcode_cache_ttl_hours"] = "48",
            ["transcode_concurrency"] = "4",
            ["transcode_idle_grace_seconds"] = "0",
            ["transcode_lookahead_seconds"] = "30",
            ["transcode_cache_folder"] = "cache/transcode",
        }, "C:/data");

        await Assert.That(options.CacheMaxBytes).IsEqualTo(512L * 1024 * 1024);
        await Assert.That(options.CacheTtl).IsEqualTo(TimeSpan.FromHours(48));
        await Assert.That(options.EffectiveConcurrency).IsEqualTo(4);
        await Assert.That(options.IdleGrace).IsEqualTo(TimeSpan.Zero);
        await Assert.That(options.LookaheadSeconds).IsEqualTo(30);
        await Assert.That(options.CacheFolder).IsEqualTo(Path.GetFullPath(Path.Combine("C:/data", "cache/transcode")));

        var garbage = TranscodeOptions.FromSettings(
            new Dictionary<string, string>
            {
                ["transcode_cache_max_mb"] = "abc",
                ["transcode_concurrency"] = "-3",
                // 太小的预编码窗口会让转码退化成「每片一个进程」，夹到下限；非数字退回默认值。
                ["transcode_lookahead_seconds"] = "1",
            }, "C:/data");
        await Assert.That(garbage.CacheMaxBytes).IsEqualTo(10240L * 1024 * 1024);
        await Assert.That(garbage.Concurrency).IsEqualTo(0);
        await Assert.That(garbage.LookaheadSeconds).IsEqualTo(6);

        var notANumber = TranscodeOptions.FromSettings(
            new Dictionary<string, string> { ["transcode_lookahead_seconds"] = "abc" }, "C:/data");
        await Assert.That(notANumber.LookaheadSeconds).IsEqualTo(60);
    }

    // ---- 挂载级开关 ----

    [Test]
    public async Task LocalDriver_TranscodeEnabledByDefault()
    {
        var tempDir = CreateTempDir();
        try
        {
            var driver = new LocalDriver();
            await driver.InitAsync(new DriverConfig
            {
                MountPath = "/local",
                Driver = "Local",
                Addition = "{\"root_folder_path\":\"" + tempDir.Replace("\\", "\\\\") + "\"}",
            });
            await Assert.That(driver.VideoTranscodeEnabled).IsTrue();
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Test]
    public async Task LocalDriver_HonorsExplicitTranscodeOff()
    {
        var tempDir = CreateTempDir();
        try
        {
            var driver = new LocalDriver();
            await driver.InitAsync(new DriverConfig
            {
                MountPath = "/local",
                Driver = "Local",
                Addition = "{\"root_folder_path\":\"" + tempDir.Replace("\\", "\\\\") + "\",\"transcode\":false}",
            });
            await Assert.That(driver.VideoTranscodeEnabled).IsFalse();
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Test]
    public async Task LocalDriver_ExposesTranscodeConfigItem()
    {
        var driver = new LocalDriver();
        var item = driver.ConfigItems.FirstOrDefault(entry => entry.Name == "transcode");
        await Assert.That(item).IsNotNull();
        await Assert.That(item!.ValueType).IsEqualTo(typeof(bool));
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "OpenListTranscodeTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
}
