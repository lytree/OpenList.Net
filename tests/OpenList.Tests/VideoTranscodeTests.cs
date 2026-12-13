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
