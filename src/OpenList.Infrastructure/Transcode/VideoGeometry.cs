using System.Globalization;

namespace OpenList.Infrastructure.Transcode;

/// <summary>
/// 分辨率换算：把「编码尺寸 + 显示旋转 + 像素宽高比」折算成**方形像素的显示尺寸**，
/// 再按目标短边求输出尺寸。
///
/// <para>
/// 为什么单独拎出来做纯函数：档位（<see cref="VideoQuality.Height"/>）说的是**短边**，
/// 而真实文件的尺寸有三层干扰 ——
/// </para>
/// <list type="number">
/// <item>旋转：手机/相机拍的 1920×1080 + 90° 显示矩阵，屏幕上是 1080×1920，短边是宽度。</item>
/// <item>像素宽高比（SAR）：DVD/老素材的 720×480 可能标着 4:3，方形像素显示尺寸是 960×480，
/// 直接按编码尺寸算会把画面压扁。</item>
/// <item>编码器要求：<c>libx264 + yuv420p</c> 只吃偶数边长，奇数会直接失败。</item>
/// </list>
/// <para>
/// 旧实现用 <c>scale={h}:{h}:force_original_aspect_ratio=decrease</c> 把画面塞进正方形盒子，
/// 于是 16:9 的 1080P 在「720P」档只编出 720×406 —— 短边对了，正片却只有一半像素。
/// 这里改成「先折算出显示尺寸，再让短边精确命中档位、长边按显示宽高比推出来」。
/// </para>
/// <para>
/// 旋转不需要在这里做翻转：ffmpeg 的 <c>-autorotate</c>（默认开）会在用户滤镜之前插入
/// transpose，所以 <c>scale</c> 看到的 <c>iw/ih</c> 已经是显示方向 —— 我们给出的宽高
/// 必须与显示方向一致，否则会被二次拉伸。
/// </para>
/// </summary>
public static class VideoGeometry
{
    /// <summary>输出尺寸最小边长（yuv420p 下限，也避免 0 宽高）。</summary>
    public const int MinEdge = 2;

    /// <summary>一对方形像素的宽高。</summary>
    /// <param name="Width">宽（偶数，≥ <see cref="MinEdge"/>）。</param>
    /// <param name="Height">高（偶数，≥ <see cref="MinEdge"/>）。</param>
    public readonly record struct FrameSize(int Width, int Height)
    {
        /// <inheritdoc />
        public override string ToString()
            => string.Create(CultureInfo.InvariantCulture, $"{Width}x{Height}");
    }

    /// <summary>
    /// 显示尺寸：先按 90°/270° 交换宽高（显示矩阵），再把像素宽高比折算成方形像素。
    /// </summary>
    /// <param name="width">编码宽。</param>
    /// <param name="height">编码高。</param>
    /// <param name="rotation">显示旋转角度（任意整数度，取模 180 判定是否需要交换）。</param>
    /// <param name="sampleAspect">像素宽高比（宽度方向缩放系数；1 表示方形像素）。</param>
    public static FrameSize DisplaySize(int width, int height, int rotation, double sampleAspect)
    {
        var w = Math.Max(1, width);
        var h = Math.Max(1, height);
        if (Normalize(rotation) % 180 != 0) (w, h) = (h, w);

        var sar = IsUsableAspect(sampleAspect) ? sampleAspect : 1d;
        return new FrameSize(Even(w * sar), Even(h));
    }

    /// <summary>
    /// 目标尺寸：短边精确等于 <paramref name="targetShortEdge"/>，长边按显示宽高比推出，
    /// 两边都取偶数；源短边本来就不大于档位时**不放大**，返回原显示尺寸。
    /// </summary>
    /// <param name="width">编码宽。</param>
    /// <param name="height">编码高。</param>
    /// <param name="targetShortEdge">档位短边像素（<see cref="VideoQuality.Height"/>）。</param>
    /// <param name="rotation">显示旋转角度。</param>
    /// <param name="sampleAspect">像素宽高比。</param>
    public static FrameSize Fit(
        int width, int height, int targetShortEdge, int rotation = 0, double sampleAspect = 1d)
    {
        var display = DisplaySize(width, height, rotation, sampleAspect);
        if (targetShortEdge < MinEdge) return display;

        var shortEdge = Math.Min(display.Width, display.Height);
        // 不放大：源短边已经不大于档位时，保持原显示尺寸（方形像素）。
        if (shortEdge <= targetShortEdge) return display;

        if (display.Width <= display.Height)
        {
            // 竖屏（含旋转过的手机素材）：短边是宽
            var tall = Even((double)targetShortEdge * display.Height / display.Width);
            return new FrameSize(Even(targetShortEdge), Math.Min(tall, display.Height));
        }
        else
        {
            var wide = Even((double)targetShortEdge * display.Width / display.Height);
            return new FrameSize(Math.Min(wide, display.Width), Even(targetShortEdge));
        }
    }

    /// <summary>
    /// <c>-vf</c> 的值：显式宽高 + 方形像素标记。
    /// <para>
    /// 必须给**显式**尺寸而不是 <c>-2</c> 自动推算：<c>-2</c> 是按输入 SAR 推宽度的，
    /// 遇到非方形像素素材会算回一个「按编码比例」的宽度，画面依旧被压扁；
    /// 而 <c>setsar=1</c> 把像素比例写清楚，播放器才不会再把我们的像素二次拉伸。
    /// </para>
    /// </summary>
    public static string BuildScaleFilter(FrameSize size)
        => string.Create(CultureInfo.InvariantCulture, $"scale={size.Width}:{size.Height}:flags=bicubic,setsar=1");

    /// <summary>解析 ffprobe 的 <c>sample_aspect_ratio</c>（形如 <c>4:3</c>）；无法解析时给 1。</summary>
    public static double ParseSampleAspect(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 1d;
        var raw = text.Trim();
        var colon = raw.IndexOf(':');
        if (colon <= 0) return 1d;
        if (!double.TryParse(raw[..colon], NumberStyles.Float, CultureInfo.InvariantCulture, out var w)) return 1d;
        if (!double.TryParse(raw[(colon + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out var h)) return 1d;
        if (!IsUsableAspect(w) || !IsUsableAspect(h)) return 1d;
        var ratio = w / h;
        return IsUsableAspect(ratio) ? ratio : 1d;
    }

    /// <summary>旋转角度归一到 [0,360)；负角度（显示矩阵的逆时针表示）同样适用。</summary>
    public static int Normalize(int rotation)
    {
        var value = rotation % 360;
        return value < 0 ? value + 360 : value;
    }

    /// <summary>取偶数边长（向下取偶），并保证不小于 <see cref="MinEdge"/>。</summary>
    private static int Even(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return MinEdge;
        var rounded = (int)Math.Round(value, MidpointRounding.AwayFromZero);
        if (rounded % 2 != 0) rounded -= 1;
        return Math.Max(MinEdge, rounded);
    }

    private static bool IsUsableAspect(double value)
        => double.IsFinite(value) && value > 0 && value < 1000;
}
