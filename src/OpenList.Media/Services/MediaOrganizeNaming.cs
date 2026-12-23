using System.Text;
using System.Text.RegularExpressions;

namespace OpenList.Media.Services;

/// <summary>
/// 批量整理的命名规则（纯函数、无 IO）：模板白名单字段解析、渲染与校验，
/// 以及从文件名提取版本 / 季集与识别随片子幕 / NFO。
/// <para>
/// 模板语法：普通文本 + <c>{字段}</c>（可带宽度如 <c>{season:2}</c>）+ 可选段 <c>[...]</c>
/// （段内任一字段为空时整段省略）。允许的字段仅 <c>title / year / season / episode / version</c>，
/// 未知字段、非法字符、未闭合括号一律在生成计划前拒绝（400），不会落库半成品计划。
/// </para>
/// <para>
/// 扩展名永远由源文件保留：模板最后一段只决定不含扩展名的目标文件名。
/// </para>
/// </summary>
internal static class MediaOrganizeNaming
{
    internal const string PresetMovie = "movie";
    internal const string PresetSeries = "series";

    internal const string MoviePattern = "{title} ({year})/{title} ({year})[ - {version}]";
    internal const string SeriesPattern =
        "{title} ({year})/Season {season:2}/{title} - S{season:2}E{episode:2}[ - {version}]";

    internal static readonly IReadOnlySet<string> Fields = new HashSet<string>(StringComparer.Ordinal)
    {
        "title", "year", "season", "episode", "version",
    };

    internal static readonly IReadOnlySet<string> SubtitleExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".srt", ".ass", ".ssa", ".vtt", ".sup", ".idx", ".sub",
    };

    private static readonly char[] InvalidNameChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    private static readonly string[] ReservedNames =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    ];

    private static readonly Regex VersionRegex = new(
        @"(?i)(?:^|[^a-z0-9])(2160p|1080p|1080i|720p|576p|480p|4k|8k|uhd)(?=$|[^a-z0-9])",
        RegexOptions.Compiled);

    private static readonly Regex SeasonEpisodeRegex = new(
        @"(?i)(?:^|[^a-z0-9])s(\d{1,2})[ ._-]?e(\d{1,3})(?=$|[^a-z0-9])",
        RegexOptions.Compiled);

    private static readonly Regex AltEpisodeRegex = new(
        @"(?i)(?:^|[^0-9])(\d{1,2})x(\d{1,3})(?=$|[^0-9])",
        RegexOptions.Compiled);

    private static readonly Regex MultiSpace = new(@"\s+", RegexOptions.Compiled);

    internal static string DefaultPattern(string preset)
        => string.Equals(preset, PresetSeries, StringComparison.OrdinalIgnoreCase) ? SeriesPattern : MoviePattern;

    internal static bool IsKnownPreset(string? preset)
        => string.Equals(preset, PresetMovie, StringComparison.OrdinalIgnoreCase)
            || string.Equals(preset, PresetSeries, StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------
    // 文件名规则
    // ------------------------------------------------------------------

    /// <summary>是否视频文件（沿用扫描器的扩展名白名单）。</summary>
    internal static bool IsVideoFile(string fileName) => MediaNaming.IsVideoFile(fileName);

    /// <summary>是否字幕文件。</summary>
    internal static bool IsSubtitleFile(string fileName)
        => SubtitleExtensions.Contains(Path.GetExtension(fileName));

    /// <summary>是否 NFO 文件。</summary>
    internal static bool IsNfoFile(string fileName)
        => string.Equals(Path.GetExtension(fileName), ".nfo", StringComparison.OrdinalIgnoreCase);

    /// <summary>不含扩展名的文件名。</summary>
    internal static string Stem(string fileName)
    {
        var ext = Path.GetExtension(fileName);
        return ext.Length == 0 ? fileName : fileName[..^ext.Length];
    }

    /// <summary>
    /// 从文件名提取版本标签（分辨率档位），如 <c>Movie.2024.1080p.BluRay.mkv</c> → <c>1080p</c>。
    /// 无匹配返回空串；4K / UHD 统一记为 2160p，8K 记为 4320p。
    /// </summary>
    internal static string DetectVersion(string fileNameWithoutExtension)
    {
        var match = VersionRegex.Match(fileNameWithoutExtension);
        if (!match.Success) return string.Empty;
        var token = match.Groups[1].Value.ToLowerInvariant();
        return token switch
        {
            "4k" or "uhd" => "2160p",
            "8k" => "4320p",
            _ => token,
        };
    }

    /// <summary>从文件名解析季集，如 <c>S01E02</c> / <c>1x02</c>；解析不到时返回 (null, null)。</summary>
    internal static (int? Season, int? Episode) DetectSeasonEpisode(string fileNameWithoutExtension)
    {
        var match = SeasonEpisodeRegex.Match(fileNameWithoutExtension);
        if (!match.Success) match = AltEpisodeRegex.Match(fileNameWithoutExtension);
        if (!match.Success) return (null, null);
        return (int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value));
    }

    /// <summary>
    /// 清洗元数据值成为文件名片段：折叠空白，非法文件名字符替换为空格，去掉首尾空白与尾随点。
    /// 清洗后为空表示「必填值缺失」。
    /// </summary>
    internal static string SanitizeValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (char.IsControl(ch) || Array.IndexOf(InvalidNameChars, ch) >= 0) builder.Append(' ');
            else builder.Append(ch);
        }
        var result = MultiSpace.Replace(builder.ToString(), " ").Trim();
        return result.TrimEnd('.', ' ');
    }

    /// <summary>Windows 保留设备名检查（不区分大小写，忽略扩展名）。</summary>
    internal static bool IsReservedName(string segment)
    {
        var stem = Stem(segment).TrimEnd(' ');
        return ReservedNames.Any(n => string.Equals(n, stem, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>校验一个目标路径段是否合法（非空、无非法字符、非保留名、不以点/空格结尾）。</summary>
    internal static bool IsValidSegment(string segment)
    {
        if (string.IsNullOrEmpty(segment) || segment.Length > 200) return false;
        if (segment is "." or "..") return false;
        if (segment.EndsWith('.') || segment.EndsWith(' ')) return false;
        if (segment.IndexOfAny(InvalidNameChars) >= 0) return false;
        if (segment.Any(ch => char.IsControl(ch))) return false;
        return !IsReservedName(segment);
    }

    // ------------------------------------------------------------------
    // 模板解析
    // ------------------------------------------------------------------

    internal enum TokenKind { Literal, Field, OptionalStart, OptionalEnd }

    internal sealed record Token(TokenKind Kind, string Text = "", string Field = "", int Width = 0);

    internal sealed class OrganizeTemplate
    {
        public List<List<Token>> Segments { get; } = [];
    }

    /// <summary>
    /// 解析模板。失败时 <paramref name="error"/> 给出可读原因（端点直接回 400）。
    /// 允许的非法点：模板本身写了绝对路径、空段、非法字符或未知字段。
    /// </summary>
    internal static bool TryParse(string? pattern, out OrganizeTemplate? template, out string error)
    {
        template = null;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(pattern))
        {
            error = "template is empty";
            return false;
        }
        if (pattern.Length > 400)
        {
            error = "template is too long";
            return false;
        }
        if (pattern.StartsWith('/') || pattern.EndsWith('/'))
        {
            error = "template must be relative and must not start or end with '/'";
            return false;
        }

        var parsed = new OrganizeTemplate();
        foreach (var segment in pattern.Split('/'))
        {
            if (segment.Length == 0)
            {
                error = "template contains an empty path segment";
                return false;
            }
            if (!TryParseSegment(segment, out var tokens, out error)) return false;
            parsed.Segments.Add(tokens!);
        }
        if (parsed.Segments.Count == 0)
        {
            error = "template is empty";
            return false;
        }
        template = parsed;
        return true;
    }

    private static bool TryParseSegment(string segment, out List<Token>? tokens, out string error)
    {
        tokens = null;
        error = string.Empty;
        var list = new List<Token>();
        var depth = 0;
        var literal = new StringBuilder();

        void FlushLiteral()
        {
            if (literal.Length > 0)
            {
                list.Add(new Token(TokenKind.Literal, Text: literal.ToString()));
                literal.Clear();
            }
        }

        for (var i = 0; i < segment.Length; i++)
        {
            var ch = segment[i];
            if (ch == '[')
            {
                FlushLiteral();
                depth++;
                list.Add(new Token(TokenKind.OptionalStart));
            }
            else if (ch == ']')
            {
                FlushLiteral();
                if (depth == 0)
                {
                    error = "template has an unmatched ']'";
                    return false;
                }
                depth--;
                list.Add(new Token(TokenKind.OptionalEnd));
            }
            else if (ch == '{')
            {
                FlushLiteral();
                var close = segment.IndexOf('}', i + 1);
                if (close < 0)
                {
                    error = "template has an unmatched '{'";
                    return false;
                }
                var body = segment[(i + 1)..close].Trim();
                if (body.Length == 0)
                {
                    error = "template has an empty placeholder";
                    return false;
                }
                var width = 0;
                var name = body;
                var colon = body.IndexOf(':');
                if (colon >= 0)
                {
                    name = body[..colon].Trim();
                    var spec = body[(colon + 1)..].Trim();
                    if (spec.Length is 0 or > 2 || !spec.All(char.IsDigit))
                    {
                        error = $"invalid placeholder width in '{{{body}}}'";
                        return false;
                    }
                    width = int.Parse(spec);
                    if (width is < 1 or > 9)
                    {
                        error = $"invalid placeholder width in '{{{body}}}'";
                        return false;
                    }
                }
                if (!Fields.Contains(name))
                {
                    error = $"unknown template field '{name}'";
                    return false;
                }
                list.Add(new Token(TokenKind.Field, Field: name, Width: width));
                i = close;
            }
            else if (ch is '}' or '>')
            {
                error = $"template contains an invalid character '{ch}'";
                return false;
            }
            else if (ch == '<' || ch == ':' || ch == '"' || ch == '|' || ch == '?' || ch == '*' || ch == '\\' || char.IsControl(ch))
            {
                error = $"template contains an invalid character '{ch}'";
                return false;
            }
            else
            {
                literal.Append(ch);
            }
        }
        FlushLiteral();
        if (depth != 0)
        {
            error = "template has an unmatched '['";
            return false;
        }
        if (list.Count == 0)
        {
            error = "template contains an empty path segment";
            return false;
        }
        // 纯字面量段不允许是 "." / ".."（避免越界模板）。
        if (list.All(t => t.Kind == TokenKind.Literal) && list[0].Text is "." or "..")
        {
            error = "template contains a relative path segment";
            return false;
        }
        tokens = list;
        return true;
    }

    // ------------------------------------------------------------------
    // 模板渲染
    // ------------------------------------------------------------------

    /// <summary>模板字段取值（已经过清洗的标题 / 年份文本，季集数字与版本标签）。</summary>
    internal sealed record Values(string? Title, string? Year, int? Season, int? Episode, string? Version)
    {
        internal bool HasField(string field, out string formatted, int width)
        {
            formatted = string.Empty;
            switch (field)
            {
                case "title":
                    formatted = SanitizeValue(Title);
                    break;
                case "year":
                    formatted = string.IsNullOrWhiteSpace(Year) ? string.Empty : Year.Trim();
                    break;
                case "season":
                    if (Season is not int s) return false;
                    formatted = width > 0 ? s.ToString($"D{width}") : s.ToString();
                    break;
                case "episode":
                    if (Episode is not int e) return false;
                    formatted = width > 0 ? e.ToString($"D{width}") : e.ToString();
                    break;
                case "version":
                    formatted = SanitizeValue(Version);
                    break;
                default:
                    return false;
            }
            return formatted.Length > 0;
        }
    }

    /// <summary>
    /// 渲染目标相对路径（相对库根，已含目录与不含扩展名的文件名）。
    /// 返回的 <c>Reason</c> 为冲突原因码：<c>missing_value</c>（必填字段为空）或
    /// <c>invalid_name</c>（渲染结果非法 / 段为空）。
    /// </summary>
    internal static (string? Path, string? Reason, string? Detail) Render(OrganizeTemplate template, Values values)
    {
        var segments = new List<string>(template.Segments.Count);
        foreach (var tokens in template.Segments)
        {
            var index = 0;
            var (text, missing) = RenderTokens(tokens, ref index, values);
            if (missing is not null)
                return (null, "missing_value", $"missing value for '{missing}'");
            var cleaned = MultiSpace.Replace(text ?? string.Empty, " ").Trim().TrimEnd('.', ' ');
            if (!IsValidSegment(cleaned))
                return (null, "invalid_name", $"invalid target segment '{Truncate(cleaned, 80)}'");
            segments.Add(cleaned);
        }
        return (string.Join('/', segments), null, null);
    }

    /// <summary>
    /// 渲染一段 token 序列。可选段先检查其中全部占位符是否都有非空值：
    /// 全部可用才展开，否则整段省略（连同段内字面量分隔符）。
    /// </summary>
    private static (string? Text, string? Missing) RenderTokens(
        List<Token> tokens, ref int index, Values values)
    {
        var builder = new StringBuilder();
        while (index < tokens.Count)
        {
            var token = tokens[index];
            if (token.Kind == TokenKind.OptionalEnd)
            {
                index++;
                continue;
            }
            if (token.Kind == TokenKind.OptionalStart)
            {
                var start = index;
                var end = FindOptionalEnd(tokens, start);
                var inner = tokens.GetRange(start + 1, end - start - 1);
                if (OptionalAvailable(inner, values))
                {
                    var innerIndex = 0;
                    var (text, missing) = RenderTokens(inner, ref innerIndex, values);
                    if (missing is not null) return (null, missing);
                    builder.Append(text);
                }
                index = end + 1;
                continue;
            }
            if (token.Kind == TokenKind.Field)
            {
                if (!values.HasField(token.Field, out var formatted, token.Width))
                    return (null, token.Field);
                builder.Append(formatted);
                index++;
                continue;
            }
            builder.Append(token.Text);
            index++;
        }
        return (builder.ToString(), null);
    }

    private static int FindOptionalEnd(List<Token> tokens, int start)
    {
        var depth = 0;
        for (var i = start; i < tokens.Count; i++)
        {
            if (tokens[i].Kind == TokenKind.OptionalStart) depth++;
            else if (tokens[i].Kind == TokenKind.OptionalEnd)
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return tokens.Count - 1;
    }

    private static bool OptionalAvailable(List<Token> tokens, Values values)
    {
        var hasField = false;
        foreach (var token in tokens)
        {
            if (token.Kind != TokenKind.Field) continue;
            hasField = true;
            if (!values.HasField(token.Field, out _, token.Width)) return false;
        }
        // 纯字面量的可选段没有可判断的值，按「不展开」处理，避免产生不可预期的输出。
        return hasField;
    }

    private static string Truncate(string value, int max)
        => value.Length <= max ? value : value[..max] + "…";
}
