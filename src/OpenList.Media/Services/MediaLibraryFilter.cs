using System.Text.RegularExpressions;

namespace OpenList.Media.Services;

/// <summary>
/// 媒体库扫描过滤：白名单 / 黑名单都是「一行一个正则」，同时按**相对库根**的路径
/// （例如 <c>/Movies/foo/sample.mkv</c>）与**完整 VFS 路径**（例如 <c>/media/Movies/foo/sample.mkv</c>）
/// 匹配，任一命中即算命中，方便用户直接粘贴条目文件列表里的完整路径。
/// <para>
/// 语义：黑名单优先，命中即排除；白名单非空时只有命中任一白名单的文件才会入库。
/// 被排除的文件不会进入本次扫描的「已见集合」，因此重新扫描后对应条目会像源文件消失一样
/// 被收尾清理（连同个人状态与演职员关联）。
/// </para>
/// <para>
/// 正则大小写不敏感（Windows 存储更常见），并带匹配超时，避免用户写出灾难性回溯把扫描挂住。
/// </para>
/// </summary>
public sealed class MediaLibraryFilter
{
    /// <summary>不做任何过滤的空过滤器。</summary>
    public static readonly MediaLibraryFilter Empty = new("/", [], []);

    /// <summary>单条正则的匹配上限；超时按「不匹配」处理，一个坏模式不应拖垮整轮扫描。</summary>
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    private readonly string _rootPath;
    private readonly Regex[] _include;
    private readonly Regex[] _exclude;

    private MediaLibraryFilter(string rootPath, Regex[] include, Regex[] exclude)
    {
        _rootPath = rootPath;
        _include = include;
        _exclude = exclude;
    }

    /// <summary>是否配置了白名单（黑名单为空但有白名单时，未命中的文件同样被排除）。</summary>
    public bool HasInclude => _include.Length > 0;

    /// <summary>创建过滤器；模式非法时返回 <see cref="Empty"/>（保存入口已做校验，这里只是兜底）。</summary>
    public static MediaLibraryFilter Create(string? includeText, string? excludeText, string rootPath) =>
        TryCreate(includeText, excludeText, rootPath, out var filter, out _) ? filter : Empty;

    /// <summary>尝试创建过滤器；任一正则非法时返回 false 并给出可读错误。</summary>
    public static bool TryCreate(
        string? includeText, string? excludeText, string rootPath,
        out MediaLibraryFilter filter, out string? error)
    {
        filter = Empty;
        var include = Compile(includeText, "include", out error);
        if (include is null) return false;
        var exclude = Compile(excludeText, "exclude", out error);
        if (exclude is null) return false;
        filter = new MediaLibraryFilter(rootPath, include, exclude);
        return true;
    }

    /// <summary>拆行、去空白与重复项（保持用户书写顺序）。</summary>
    public static IReadOnlyList<string> ParsePatterns(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? []
            : text
                .Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(line => line.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();

    /// <summary>把多行文本规整为落库形态；空/全空白返回 null（表示清除配置）。</summary>
    public static string? Normalize(string? text)
    {
        var patterns = ParsePatterns(text);
        return patterns.Count == 0 ? null : string.Join('\n', patterns);
    }

    /// <summary>判断某个视频文件是否允许入库（<paramref name="fullPath"/> 为 VFS 绝对路径）。</summary>
    public bool IsIncluded(string fullPath)
    {
        if (_include.Length == 0 && _exclude.Length == 0) return true;

        var relative = RelativePath(fullPath, _rootPath);
        if (_exclude.Length > 0 && _exclude.Any(regex => MatchesPath(regex, fullPath, relative))) return false;
        if (_include.Length > 0 && !_include.Any(regex => MatchesPath(regex, fullPath, relative))) return false;
        return true;
    }

    /// <summary>把绝对路径换算成相对库根的路径（保证以 <c>/</c> 开头）。</summary>
    public static string RelativePath(string fullPath, string rootPath)
    {
        if (string.IsNullOrEmpty(rootPath) || rootPath == "/")
            return fullPath.StartsWith('/') ? fullPath : "/" + fullPath;

        if (!fullPath.StartsWith(rootPath, StringComparison.Ordinal)) return fullPath;
        var rest = fullPath[rootPath.Length..];
        if (rest.Length == 0) return "/";
        return rest[0] == '/' ? rest : "/" + rest;
    }

    private static Regex[]? Compile(string? text, string label, out string? error)
    {
        error = null;
        var compiled = new List<Regex>();
        foreach (var pattern in ParsePatterns(text))
        {
            try
            {
                compiled.Add(new Regex(
                    pattern,
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
                    MatchTimeout));
            }
            catch (ArgumentException ex)
            {
                error = $"invalid {label} regex \"{pattern}\": {ex.Message}";
                return null;
            }
        }
        return compiled.ToArray();
    }

    private static bool MatchesPath(Regex regex, string fullPath, string relative)
        => Matches(regex, relative) || (relative != fullPath && Matches(regex, fullPath));

    private static bool Matches(Regex regex, string path)
    {
        try
        {
            return regex.IsMatch(path);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}
