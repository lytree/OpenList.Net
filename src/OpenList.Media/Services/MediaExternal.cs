using OpenList.Media.Domain;

namespace OpenList.Media.Services;

/// <summary>
/// 关注 / 想看 / 下载三块共用的外部作品工具：媒体类型归一、类型映射、落盘目录名清洗。
/// <para>
/// 放在一处是因为这三块必须用同一套口径：更新流里的 <c>media_type</c> 是 TMDB 的
/// <c>movie</c>/<c>tv</c>，而库里是 <see cref="MediaLibraryType"/>，一旦两处各写一份
/// switch，movie/tv 撞号时就会出现「更新流里还显示未入库、库里其实已经有了」。
/// </para>
/// </summary>
internal static class MediaExternal
{
    /// <summary>目录名长度上限：留够空间给库根路径与文件系统 255 字节的限制。</summary>
    private const int DirectoryNameMaxLength = 80;

    /// <summary>
    /// 文件名 / 目录名里一律不许出现的字符。
    /// <para>
    /// 不能直接用 <see cref="Path.GetInvalidFileNameChars"/>：那个集合随平台变化（Linux 上只有
    /// <c>\0</c> 与 <c>/</c>），同一个标题在 Windows 与 Linux 上的 CI 会洗出不同的名字，测试自然
    /// 一边过一边挂。更实际的问题是：宿主跑在 Linux、存储驱动却是 SMB / WebDAV / OneDrive 时，
    /// 带着 <c>*</c> <c>?</c> <c>:</c> 的名字到对端根本写不进去。
    /// 所以这里固定按最严格的并集来：Windows 保留字符 + 控制字符 + 平台自身口径。
    /// </para>
    /// </summary>
    private static readonly HashSet<char> InvalidNameChars = BuildInvalidNameChars();

    private static HashSet<char> BuildInvalidNameChars()
    {
        var set = new HashSet<char> { '/', '\\', ':', '*', '?', '"', '<', '>', '|' };
        for (var c = '\0'; c < ' '; c++) set.Add(c);
        set.Add('\u007f');
        foreach (var c in Path.GetInvalidFileNameChars()) set.Add(c);
        return set;
    }

    /// <summary>这个字符能不能出现在落盘的名字里（跨平台口径，见 <see cref="InvalidNameChars"/>）。</summary>
    internal static bool IsInvalidNameChar(char c) => InvalidNameChars.Contains(c);

    /// <summary>把数据源的类型字符串归一成 <c>movie</c> / <c>tv</c>（认不出按 movie）。</summary>
    public static string NormalizeType(string? mediaType)
        => string.Equals((mediaType ?? string.Empty).Trim(), "tv", StringComparison.OrdinalIgnoreCase)
            ? "tv"
            : "movie";

    /// <summary>数据源类型 → 媒体库类型。</summary>
    public static MediaLibraryType ToLibraryType(string? mediaType)
        => NormalizeType(mediaType) == "tv" ? MediaLibraryType.TvShow : MediaLibraryType.Movie;

    /// <summary>
    /// 把作品标题变成可以安全拼进 VFS 路径的目录名。
    /// <para>
    /// 只做「不越界 + 合法」这一件事，不改写业务命名：下载目录最终会当扫描根目录用，
    /// 一旦出现 <c>/</c> 或 <c>..</c>，下载器就会往库外写文件。非法字符统一换成下划线
    /// （按 <see cref="InvalidNameChars"/> 的跨平台口径，宿主是 Linux 也一样洗掉 <c>*</c> <c>?</c>），
    /// 连续空白压成一个空格，首尾的点与空格去掉（Windows 上尾点会被静默吞掉）。
    /// </para>
    /// </summary>
    public static string SanitizeDirectoryName(string? title)
    {
        var text = (title ?? string.Empty).Trim();
        if (text.Length == 0) return "media";

        var chars = new char[text.Length];
        var len = 0;
        var lastWasSpace = false;
        foreach (var c in text)
        {
            var ch = IsInvalidNameChar(c) ? '_' : c;
            if (ch == ' ')
            {
                if (lastWasSpace) continue;
                lastWasSpace = true;
            }
            else
            {
                lastWasSpace = false;
            }
            chars[len++] = ch;
        }

        var name = new string(chars, 0, len).Trim(' ', '.');
        if (name.Length > DirectoryNameMaxLength) name = name[..DirectoryNameMaxLength].Trim(' ', '.');
        // 全是非法字符时上面的结果会是 "____" 之类，仍有名字可用；只有真的空了才兜底。
        return name.Length == 0 ? "media" : name;
    }
}
