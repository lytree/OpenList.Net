using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenList.Media.Providers.Code;

/// <summary>
/// 详情页到字段的「够用就好」解析助手。
/// <para>
/// 番号站几乎都是同一套老式 HTML：标题在 <c>h3</c>，字段是「标签: 值」这种成对文本，
/// 封面在 <c>og:image</c>。与其给每家写一堆 class 选择器（站点改版就全废），
/// 不如先把页面压成「一行一个字段」的文本，再按标签取值 —— 中文/繁体/日文三套标签都认。
/// </para>
/// </summary>
internal static partial class CodePage
{
    /// <summary>
    /// 把 HTML 压成文本行：块级标签换行、行内标签留空格、去脚本样式、反转义实体、丢空行。
    /// 于是 <c>&lt;p&gt;&lt;span&gt;發行日期:&lt;/span&gt; 2021-02-19&lt;/p&gt;</c>
    /// 与 <c>&lt;div&gt;&lt;strong&gt;番號:&lt;/strong&gt;&lt;span&gt;SSIS-001&lt;/span&gt;&lt;/div&gt;</c>
    /// 都会变成一行 <c>标签: 值</c>。
    /// </summary>
    public static string ToText(string html)
    {
        if (string.IsNullOrEmpty(html)) return string.Empty;

        var s = InvisibleRegex().Replace(html, " ");
        s = BlockTagRegex().Replace(s, "\n");
        s = InlineTagRegex().Replace(s, " ");
        s = TagRegex().Replace(s, " ");
        s = WebUtility.HtmlDecode(s).Replace('\u00a0', ' ');

        var sb = new StringBuilder(s.Length / 2);
        foreach (var raw in s.Split('\n'))
        {
            var line = WhitespaceRegex().Replace(raw, " ").Trim();
            if (line.Length > 0) sb.Append(line).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>按标签取值（标签必须出现在行首，避免把简介里的同名词当成字段）。</summary>
    public static string? LabelValue(string text, params string[] labels)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var lines = text.Split('\n');
        foreach (var label in labels)
        {
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (!line.StartsWith(label, StringComparison.OrdinalIgnoreCase)) continue;

                var value = line[label.Length..].TrimStart(' ', ':', '：', '　', '-').Trim();
                if (value.Length > 0) return value;
                // 标签与值被分到两行（<dt>标签</dt><dd>值</dd> 一类）时取下一行。
                if (i + 1 < lines.Length)
                {
                    var next = lines[i + 1].Trim();
                    if (next.Length > 0) return next;
                }
            }
        }
        return null;
    }

    /// <summary>取 <c>&lt;meta property="og:image" content="..."&gt;</c> 这类元信息（属性顺序不限）。</summary>
    public static string? MetaContent(string html, string key)
    {
        foreach (Match tag in MetaTagRegex().Matches(html))
        {
            var text = tag.Value;
            var name = AttributeRegex().Match(text) is { Success: true } m1 ? m1.Groups[1].Value
                : PropRegex().Match(text) is { Success: true } m2 ? m2.Groups[1].Value
                : null;
            if (name is null || !string.Equals(name, key, StringComparison.OrdinalIgnoreCase)) continue;
            if (ContentRegex().Match(text) is not { Success: true } c) continue;
            var value = WebUtility.HtmlDecode(c.Groups[1].Value).Trim();
            if (value.Length > 0) return value;
        }
        return null;
    }

    /// <summary>取首个 <c>h1/h2/h3</c> 的纯文本（标题里通常带着番号前缀）。</summary>
    public static string? Heading(string html)
    {
        var m = HeadingRegex().Match(html);
        if (!m.Success) return null;
        // 组 1 是 h 的级别，组 2 才是内容。
        var text = ToText(m.Groups[2].Value).Replace('\n', ' ').Trim();
        return text.Length > 0 ? text : null;
    }

    /// <summary>取第一张匹配的图片地址（<c>&lt;a class="bigImage"&gt;&lt;img src=".."&gt;</c> 一类）。</summary>
    public static string? ImageIn(string html, Regex anchor)
    {
        var m = anchor.Match(html);
        return m.Success && m.Groups.Count > 1 ? WebUtility.HtmlDecode(m.Groups[1].Value).Trim() : null;
    }

    /// <summary>取一组链接的可见文本（类别、演员都用它）。</summary>
    public static List<string> LinkTexts(string html, Regex link)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in link.Matches(html))
        {
            var text = WebUtility.HtmlDecode(TagRegex().Replace(m.Groups[1].Value, " ")).Trim();
            if (text.Length == 0) continue;
            if (seen.Add(text)) list.Add(text);
        }
        return list;
    }

    /// <summary>去掉标题开头的番号（<c>SSIS-001 タイトル</c> → <c>タイトル</c>）。</summary>
    public static string? StripCode(string? title, string code)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var text = title.Trim().TrimStart('[', '【', '（', '(', ' ').Trim();
        foreach (var prefix in CodePrefixes(code))
        {
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            text = text[prefix.Length..].TrimStart(' ', '-', '_', ':', '：', ']', '】', ')');
        }
        return text.Length > 0 ? text : null;
    }

    /// <summary>常见的番号写法：带连字符、不带连字符、下划线分隔。</summary>
    private static IEnumerable<string> CodePrefixes(string code)
    {
        yield return code;
        yield return code.Replace("-", string.Empty, StringComparison.Ordinal);
        yield return code.Replace("-", "_", StringComparison.Ordinal);
        // FC2-PPV-123 这类多段番号，标题里常只带前两段。
        var parts = code.Split('-');
        if (parts.Length > 2) yield return string.Join('-', parts[..^1]);
    }

    /// <summary>从 <c>2021-02-19</c> / <c>2021/02/19</c> / <c>2021年2月19日</c> 里取年份。</summary>
    public static int? YearOf(string? date)
    {
        if (string.IsNullOrWhiteSpace(date)) return null;
        var m = YearRegex().Match(date);
        return m.Success && int.TryParse(m.Groups[1].Value, out var year) && year is >= 1900 and <= 2100
            ? year
            : null;
    }

    /// <summary>取字符串开头的数字（评分常写成 <c>4.35分, 由123人評分</c>）。</summary>
    public static double? LeadingNumber(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = NumberRegex().Match(text);
        return m.Success && double.TryParse(m.Groups[1].Value, out var value) && value is >= 0 and <= 10
            ? value
            : null;
    }

    // --- 正则 ---

    [GeneratedRegex(@"<script\b[^>]*>[\s\S]*?</script>|<style\b[^>]*>[\s\S]*?</style>|<!--[\s\S]*?-->", RegexOptions.IgnoreCase)]
    private static partial Regex InvisibleRegex();

    [GeneratedRegex(@"</?(?:br|p|div|tr|li|h[1-6]|table|thead|tbody|tfoot|ul|ol|dl|dt|dd|section|article|header|footer|nav|form)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockTagRegex();

    [GeneratedRegex(@"</?(?:td|th|span|label|strong|b|em|i|a|img|font|small|time)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex InlineTagRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"[ \t\r\f\v]+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"<meta\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex MetaTagRegex();

    [GeneratedRegex(@"\bname\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex AttributeRegex();

    [GeneratedRegex(@"\bproperty\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex PropRegex();

    [GeneratedRegex(@"\bcontent\s*=\s*[""']([^""']*)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex ContentRegex();

    [GeneratedRegex(@"<h([1-3])\b[^>]*>([\s\S]*?)</h\1>", RegexOptions.IgnoreCase)]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"(?<!\d)(1[89]\d{2}|20\d{2}|21\d{2})(?!\d)")]
    private static partial Regex YearRegex();

    [GeneratedRegex(@"(\d+(?:\.\d+)?)")]
    private static partial Regex NumberRegex();
}
