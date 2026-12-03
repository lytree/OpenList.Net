using System.Text.RegularExpressions;

namespace OpenList.Media.Providers.Code;

/// <summary>
/// 番号作品的类别。决定「该问哪些站、按什么顺序问」——
/// 这是 Peach <c>docs/zh-CN/guide/SOURCES.md</c> 那张路由表的 .NET 版：
/// 有码与素人、无码、FC2 各自有完全不同的来源链，问错一家会答回同一天发行的另一部片。
/// </summary>
public enum CodeKind
{
    /// <summary>有码（普通厂牌番号）。</summary>
    Censored,
    /// <summary>素人（三位数字前缀番号，或 SIRO / STP / STN 这类素人厂牌）。</summary>
    Amateur,
    /// <summary>无码（日期式番号、HEYZO、Tokyo-Hot 的 n0780 写法）。</summary>
    Uncensored,
    /// <summary>FC2 商品号。</summary>
    Fc2,
    /// <summary>韩国 MIB：番号与日本片同形，但日本目录站会答回别的作品，因此一家都不问。</summary>
    Korean,
    /// <summary>认不出的番号形态。</summary>
    Other,
}

/// <summary>
/// 番号形态分类。只做「形状判断」，不联网、不看路径线索
/// （Peach 还会用路径/文件名里的「一本道」「1pon」兜底，那部分属于扫描期线索，不在这里）。
/// </summary>
public static partial class CodeClassifier
{
    /// <summary>素人厂牌的字母段（番号被规范成 <c>LABEL-1234</c> 后，只剩字母段可认）。</summary>
    private static readonly HashSet<string> AmateurLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "SIRO", "STP", "STN", "MIUM", "LUXU", "GANA", "MAAN", "ORECO", "S-CUTE",
    };

    /// <summary>把番号规范成比较用的形态：大写、下划线归一到连字符、去掉首尾空白。</summary>
    public static string Normalize(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return string.Empty;
        var text = code.Trim().ToUpperInvariant().Replace('_', '-');
        while (text.Contains("--", StringComparison.Ordinal)) text = text.Replace("--", "-");
        return text;
    }

    /// <summary>判断番号属于哪一类作品。</summary>
    public static CodeKind Classify(string? code)
    {
        var c = Normalize(code);
        if (c.Length == 0) return CodeKind.Other;

        if (c.StartsWith("FC2", StringComparison.Ordinal)) return CodeKind.Fc2;
        if (KoreanRegex().IsMatch(c)) return CodeKind.Korean;

        var label = c.Split('-')[0];
        if (AmateurLabels.Contains(label)) return CodeKind.Amateur;
        // 300MIUM-1239：番号本体带三位数字前缀，规范化后前缀可能已被剥掉，
        // 因此「字母段在素人名单里」这条才是主力判据，这条只兜底完整写法。
        if (AmateurPrefixRegex().IsMatch(c)) return CodeKind.Amateur;

        if (HeyzoRegex().IsMatch(c) || TokyoHotRegex().IsMatch(c) || DateStyleRegex().IsMatch(c))
            return CodeKind.Uncensored;

        return CensoredRegex().IsMatch(c) ? CodeKind.Censored : CodeKind.Other;
    }

    /// <summary>韩国 MIB：<c>MIB-123</c> / <c>KMIB-123</c> / <c>MIB123</c>。</summary>
    [GeneratedRegex(@"^K?MIB-?\d{2,6}$")]
    private static partial Regex KoreanRegex();

    /// <summary>带三位数字前缀的素人番号：<c>300MIUM-1239</c>。</summary>
    [GeneratedRegex(@"^\d{3}[A-Z]{2,6}-\d{2,7}$")]
    private static partial Regex AmateurPrefixRegex();

    /// <summary>HEYZO 无码：<c>HEYZO-1380</c>。</summary>
    [GeneratedRegex(@"^HEYZO-?\d{3,5}$")]
    private static partial Regex HeyzoRegex();

    /// <summary>Tokyo-Hot 无码：<c>N0780</c> / <c>TOKYO-HOT-N0780</c>。</summary>
    [GeneratedRegex(@"^(?:TOKYO-?HOT-?)?N\d{3,4}$")]
    private static partial Regex TokyoHotRegex();

    /// <summary>日期式无码番号：<c>123123-001</c>（MMDDYY_nnn，一本道 / カリビアンコム共用）。</summary>
    [GeneratedRegex(@"^\d{6}-\d{2,4}$")]
    private static partial Regex DateStyleRegex();

    /// <summary>普通有码番号：字母段 + 数字段。</summary>
    [GeneratedRegex(@"^[A-Z][A-Z0-9]{1,9}-\d{2,7}$")]
    private static partial Regex CensoredRegex();
}
