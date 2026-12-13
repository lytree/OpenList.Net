using System.Globalization;
using System.Text.RegularExpressions;

namespace OpenList.Infrastructure.Transcode;

/// <summary>
/// 连续编码窗口的纯计算：一个窗口从哪片开始、到哪片结束、预编码多长。
/// <para>
/// 窗口按<b>固定网格</b>切（<c>index / window * window</c>），不是「从请求位置起算」——
/// 这样两个播放器在同一时刻、同一文件上停在相距很远的位置时，各自落的窗口互不重叠，
/// 不会互相把对方正在编的会话顶掉（那会让双方反复重启，谁也播不流畅）。
/// </para>
/// </summary>
internal static class TranscodeWindow
{
    /// <summary>一个窗口最多编多少片（至少 1）。</summary>
    /// <param name="lookaheadSeconds">预编码秒数（来自设置 <c>transcode_lookahead_seconds</c>）。</param>
    public static int Segments(int lookaheadSeconds)
        => Math.Max(1, lookaheadSeconds / HlsLayout.DefaultSegmentSeconds);

    /// <summary>该分片所属窗口的起点（固定网格对齐）。</summary>
    public static int First(int index, int window)
        => Math.Max(0, index) / Math.Max(1, window) * Math.Max(1, window);

    /// <summary>窗口的终点（不超过总片数）。</summary>
    public static int Last(int first, int window, int count)
        => Math.Max(first, Math.Min(first + Math.Max(1, window) - 1, count - 1));
}

/// <summary>
/// 解析 ffmpeg <c>segment</c> muxer 的 <c>-segment_list</c>（<c>csv</c> 格式）。
/// <para>
/// 这个文件是<b>分片写完了</b>的唯一可靠信号：muxer 每关闭一个分片才把这一行写进去。
/// 因此「文件存在」不能当真（可能正在写），「出现在列表里」才可以。
/// 列表每次都是整份重写，所以读到的可能是半截内容 —— 解析不出完整文件名的行一律跳过，
/// 下一个轮询周期再看（最多晚 120 毫秒，代价可以忽略）。
/// </para>
/// </summary>
internal static class SegmentList
{
    private static readonly Regex SegmentName = new(
        @"seg-(\d+)\.ts$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// 从列表内容里取出已经写完的分片下标，按升序去重。
    /// </summary>
    /// <param name="content">列表文件内容（可能是半截，也可能是 null）。</param>
    public static IReadOnlyList<int> Parse(string? content)
    {
        if (string.IsNullOrEmpty(content)) return [];

        var indices = new SortedSet<int>();
        foreach (var line in content.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;

            // csv 的第一列是文件名，后面是起止时间；只认文件名。
            var comma = trimmed.IndexOf(',');
            var name = (comma >= 0 ? trimmed[..comma] : trimmed).Trim().Trim('"');
            var match = SegmentName.Match(name);
            if (!match.Success) continue;
            if (int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
                indices.Add(index);
        }

        return [.. indices];
    }
}
