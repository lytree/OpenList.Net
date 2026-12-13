using System.Globalization;
using System.Text;

namespace OpenList.Infrastructure.Transcode;

/// <summary>
/// 一档可选的转码清晰度（对齐 Jellyfin 的「自定义清晰度」：按分辨率 + 码率描述）。
/// </summary>
/// <param name="Id">稳定的档位标识（URL 参数 <c>q</c> 的值）。</param>
/// <param name="Label">给用户看的短标签（<c>1080P</c>）。</param>
/// <param name="Height">档位对应的**短边**像素（竖屏视频按宽算）。</param>
/// <param name="VideoBitrateKbps">视频目标码率（kbps）。</param>
/// <param name="AudioBitrateKbps">音频目标码率（kbps）。</param>
public sealed record VideoQuality(string Id, string Label, int Height, int VideoBitrateKbps, int AudioBitrateKbps);

/// <summary>内置清晰度档位，从高到低排列；原画（不转码）由前端单独表示，不在此列表。</summary>
public static class VideoQualities
{
    /// <summary>全部档位。</summary>
    public static readonly IReadOnlyList<VideoQuality> All =
    [
        new("2160p", "4K", 2160, 12000, 192),
        new("1440p", "2K", 1440, 8000, 160),
        new("1080p", "1080P", 1080, 5000, 128),
        new("720p", "720P", 720, 2500, 128),
        new("480p", "480P", 480, 1200, 96),
        new("360p", "360P", 360, 640, 64),
    ];

    /// <summary>按标识找档位；未知标识返回 <c>null</c>。</summary>
    public static VideoQuality? Find(string? id)
        => string.IsNullOrWhiteSpace(id)
            ? null
            : All.FirstOrDefault(q => q.Id.Equals(id.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 只保留不高于源分辨率的档位：源 720P 时不再提供 1080P/2K/4K，
    /// 避免「选了更高清晰度反而更糊」的放大转码。
    /// </summary>
    /// <param name="shortEdge">源文件的短边像素（竖屏视频取宽度）。</param>
    public static IReadOnlyList<VideoQuality> ForSource(int shortEdge)
        => All.Where(q => q.Height <= shortEdge).ToArray();

    /// <summary>源分辨率是否真的能转码（至少有一档可用）。</summary>
    public static bool CanTranscode(int shortEdge) => ForSource(shortEdge).Count > 0;
}

/// <summary>
/// HLS 分片布局与播放列表拼装。
/// <para>
/// 分片时长取「整帧」而不是硬编码 6.000 秒：23.976 / 29.97 这类非整数帧率下，
/// 6 秒位置上根本没有帧，只能在 6.006 秒处切。若清单按 6.000 秒写、实际按 6.006 秒切，
/// 一个 60 秒窗口就会多出 0.06 秒 —— 相邻窗口一重叠，播放器每分钟都要丢/重放一小段音频。
/// 所以按帧率把周期吸附到整帧（25fps → 6.000，23.976fps → 6.006），清单与媒体时间线才真正一致。
/// </para>
/// </summary>
public static class HlsLayout
{
    /// <summary>单个分片的时长（秒）。6 秒是 HLS / hls.js 的通用折中。</summary>
    public const int DefaultSegmentSeconds = 6;

    /// <summary>
    /// 按源帧率把分片周期吸附到整帧；帧率未知或不合理时退回 <see cref="DefaultSegmentSeconds"/>。
    /// </summary>
    /// <param name="fps">源平均帧率（0 表示探测不到）。</param>
    public static double SegmentSecondsFor(double fps)
    {
        if (fps < 5 || fps > 120) return DefaultSegmentSeconds;
        var frames = Math.Max(1, (int)Math.Round(DefaultSegmentSeconds * fps, MidpointRounding.AwayFromZero));
        return frames / fps;
    }

    /// <summary>分片总数（至少 1）。</summary>
    public static int SegmentCount(double duration, double segmentSeconds = DefaultSegmentSeconds)
    {
        if (duration <= 0 || segmentSeconds <= 0) return 0;
        return Math.Max(1, (int)Math.Ceiling(duration / segmentSeconds));
    }

    /// <summary>第 <paramref name="index"/> 个分片的时长：最后一篇是余数。</summary>
    public static double SegmentDuration(double duration, int index, double segmentSeconds = DefaultSegmentSeconds)
    {
        var start = index * segmentSeconds;
        return Math.Max(0.001, Math.Min(segmentSeconds, duration - start));
    }

    /// <summary>
    /// 拼播放列表。分片 URL 由调用方提供（端点需要把原请求的签名一并带上）。
    /// </summary>
    /// <param name="duration">片长（秒）。</param>
    /// <param name="segmentUrl">按下标生成分片 URL。</param>
    /// <param name="segmentSeconds">单片时长（秒，已按帧率吸附）。</param>
    public static string BuildPlaylist(
        double duration,
        Func<int, string> segmentUrl,
        double segmentSeconds = DefaultSegmentSeconds)
    {
        var count = SegmentCount(duration, segmentSeconds);
        var sb = new StringBuilder(256 + count * 80);
        sb.Append("#EXTM3U\n");
        sb.Append("#EXT-X-VERSION:3\n");
        sb.Append("#EXT-X-PLAYLIST-TYPE:VOD\n");
        sb.Append("#EXT-X-TARGETDURATION:")
            .Append(((int)Math.Round(segmentSeconds, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture))
            .Append('\n');
        sb.Append("#EXT-X-MEDIA-SEQUENCE:0\n");
        // 每个分片的第一帧都保证是关键帧（-force_key_frames 定在整周期上），
        // 所以可以声明独立分片：播放器切档、拖动到任意位置都能直接从分片边界起播。
        sb.Append("#EXT-X-INDEPENDENT-SEGMENTS\n");
        for (var i = 0; i < count; i++)
        {
            var length = SegmentDuration(duration, i, segmentSeconds);
            sb.Append("#EXTINF:").Append(length.ToString("0.000", CultureInfo.InvariantCulture)).Append(",\n");
            sb.Append(segmentUrl(i)).Append('\n');
        }
        sb.Append("#EXT-X-ENDLIST\n");
        return sb.ToString();
    }
}
