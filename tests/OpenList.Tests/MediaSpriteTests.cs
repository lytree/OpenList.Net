using OpenList.Media.Services;

namespace OpenList.Tests;

/// <summary>
/// 时间轴精灵图的 ffmpeg 参数拼装。
/// <para>
/// 不真的起 ffmpeg（那依赖安装与磁盘上的视频）：这里守的是最容易回归的两点 ——
/// 网格/单帧尺寸固定为 10×10 / 160×90，以及整条 `-vf` 必须是**一个** argv 元素。
/// 后者一旦被拆开，ffmpeg 会把 `scale=160:90` 当成独立参数而整条命令失败。
/// </para>
/// </summary>
public class MediaSpriteTests
{
    [Test]
    public async Task BuildArguments_Uses_Fixed_Grid_And_Computed_Fps()
    {
        // 600 秒 / 100 帧 → 每 6 秒一帧 → fps = 0.166667
        var args = MediaSpriteService.BuildArguments("/videos/a.mkv", "/tmp/out.jpg", 6);

        var index = args.IndexOf("-vf");
        await Assert.That(index).IsGreaterThan(-1);
        var filter = args[index + 1];

        await Assert.That(filter).Contains("fps=0.166667");
        await Assert.That(filter).Contains("scale=160:90");
        await Assert.That(filter).Contains("tile=10x10");
        // 输出文件是最后一个参数，且输入只出现一次。
        await Assert.That(args[^1]).IsEqualTo("/tmp/out.jpg");
        await Assert.That(args.Count(a => a == "-i")).IsEqualTo(1);
    }

    [Test]
    public async Task BuildArguments_Keeps_The_Filter_As_A_Single_Argument()
    {
        var args = MediaSpriteService.BuildArguments("/videos/a.mkv", "/tmp/out.jpg", 1.5);

        // 只有一个元素以 fps= 开头；没有哪个参数是 filter 被空格/逗号拆出来的残片。
        await Assert.That(args.Count(a => a.StartsWith("fps=", StringComparison.Ordinal))).IsEqualTo(1);
        await Assert.That(args.Any(a => a == "scale=160:90")).IsFalse();
        await Assert.That(args.Any(a => a == ",")).IsFalse();
        // 音频/字幕流不需要解码。
        await Assert.That(args).Contains("-an");
        await Assert.That(args).Contains("-sn");
    }
}
