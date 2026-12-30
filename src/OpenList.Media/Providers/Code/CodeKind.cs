using System.Text.RegularExpressions;

namespace OpenList.Media.Providers.Code;

/// <summary>
/// 番号作品的类别。决定「该问哪些站、按什么顺序问、什么时候停」——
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
    /// <summary>认得出形态、但不是日本体系的番号（国产 / 欧美）：内置来源一家都不问。</summary>
    Other,
    /// <summary>
    /// 形状像有码、本机证据却对不上它的写法（文件名被读错了号，如 <c>UWFr85dczsVeysGg.mp4</c> 读成
    /// <c>UWFR-085</c>）：只问综合索引一档一遍，不碰官方源。
    /// </summary>
    Unsure,
    /// <summary>认不出番号形态（空值或不符合任何番号写法）。</summary>
    Unknown,
}

/// <summary>
/// 番号形态分类。只做「形状判断 + 本机线索判断」，不联网
/// （对齐 Peach <c>metadata_routes.classify</c> 与 <c>_censored_or_other</c>）。
/// </summary>
public static partial class CodeClassifier
{
    /// <summary>素人厂牌的字母段（番号被规范成 <c>LABEL-1234</c> 后，只剩字母段可认）。</summary>
    private static readonly HashSet<string> AmateurLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "SIRO", "STP", "STN", "MIUM", "LUXU", "GANA", "MAAN", "ORECO", "S-CUTE",
    };

    /// <summary>国产 / 欧美体系的路径与文件名标记（Peach <c>OTHER_SYSTEM_MARKS</c>）。</summary>
    private static readonly string[] OtherSystemMarks = ["国产", "國產", "网红", "網紅", "兔子先生", "麻豆"];

    /// <summary>把番号规范成比较用的形态：大写、下划线归一到连字符、去掉首尾空白。</summary>
    public static string Normalize(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return string.Empty;
        var text = code.Trim().ToUpperInvariant().Replace('_', '-');
        while (text.Contains("--", StringComparison.Ordinal)) text = text.Replace("--", "-");
        return text;
    }

    /// <summary>只看番号形状判断类别（没有本机线索时用）。</summary>
    public static CodeKind Classify(string? code) => Classify(code, null);

    /// <summary>
    /// 判断番号属于哪一类作品。<paramref name="hints"/> 是本机证据（文件名、路径、条目标题）：
    /// 用来把「有码形状」再分成素人（三位数字前缀的同一个号）、国产/欧美（体系标记或欧美片站写法）、
    /// 有码（证据里写得出完整番号）与读错号（证据里有字母段却写不出完整番号，归 <see cref="CodeKind.Unsure"/>）。
    /// </summary>
    public static CodeKind Classify(string? code, IEnumerable<string>? hints)
    {
        var c = Normalize(code);
        if (c.Length == 0) return CodeKind.Unknown;

        if (c.StartsWith("FC2", StringComparison.Ordinal) || Fc2ShortRegex().IsMatch(c)) return CodeKind.Fc2;
        if (KoreanRegex().IsMatch(c)) return CodeKind.Korean;

        var label = c.Split('-')[0];
        if (AmateurLabels.Contains(label)) return CodeKind.Amateur;
        // 300MIUM-1239：番号本体带三位数字前缀，规范化后前缀可能已被剥掉，
        // 因此「字母段在素人名单里」这条才是主力判据，这条只兜底完整写法。
        if (AmateurPrefixRegex().IsMatch(c)) return CodeKind.Amateur;

        if (HeyzoRegex().IsMatch(c) || TokyoHotRegex().IsMatch(c) || DateStyleRegex().IsMatch(c))
            return CodeKind.Uncensored;

        if (CensoredRegex().IsMatch(c)) return CensoredOrOther(c, hints);

        return CodeKind.Unknown;
    }

    /// <summary>有码形状的番号按本机证据再分一次（Peach <c>_censored_or_other</c>）。</summary>
    private static CodeKind CensoredOrOther(string code, IEnumerable<string>? hints)
    {
        if (hints is null) return CodeKind.Censored;
        var parts = new List<string>();
        foreach (var hint in hints)
            if (!string.IsNullOrWhiteSpace(hint)) parts.Add(hint);
        if (parts.Count == 0) return CodeKind.Censored;
        var text = string.Join('\n', parts);

        var match = CensoredPartsRegex().Match(code);
        if (!match.Success) return CodeKind.Censored;
        var letters = match.Groups["letters"].Value;
        var number = match.Groups["number"].Value.TrimStart('0');
        if (number.Length == 0) number = "0";

        // 证据里写着带三位数字前缀的同一个号（LUXU-688 的文件是 259LUXU-688.mp4）是素人。
        var amateur = new Regex(
            $@"(?<![A-Z0-9])\d{{3}}{Regex.Escape(letters)}-0*{number}(?!\d)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (amateur.IsMatch(text)) return CodeKind.Amateur;

        // 路径带国产标记，或文件名是欧美片站的写法（站名 + 演员名用连字符/下划线连写）。
        if (OtherSystemMarks.Any(mark => text.Contains(mark, StringComparison.Ordinal))) return CodeKind.Other;

        var written = new Regex(
            $@"(?<![A-Z]){Regex.Escape(letters)}[-_ ]?0*{number}(?!\d)[A-Z]{{0,3}}(?![A-Z])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (WesternSlugRegex().IsMatch(text) && written.IsMatch(text)) return CodeKind.Other;

        // 证据里写得出这个番号的完整写法：就是有码。
        if (written.IsMatch(text)) return CodeKind.Censored;

        // 证据里有这个号的字母段、却找不到完整写法：文件名被读错了号。
        var lettersOnly = new Regex(
            $@"(?<![A-Z]){Regex.Escape(letters)}",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return lettersOnly.IsMatch(text) ? CodeKind.Unsure : CodeKind.Censored;
    }

    /// <summary>韩国 MIB：<c>MIB-123</c> / <c>KMIB-123</c> / <c>MIB123</c>。</summary>
    [GeneratedRegex(@"^K?MIB-?\d{2,6}$")]
    private static partial Regex KoreanRegex();

    /// <summary>FC2 的短写法：<c>FC-43768</c>（未归一成 <c>FC2-PPV-…</c>）。</summary>
    [GeneratedRegex(@"^FC-\d{5,}$")]
    private static partial Regex Fc2ShortRegex();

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

    /// <summary>有码番号拆成字母段与数字段（数字段去掉前导零后再比对写法）。</summary>
    [GeneratedRegex(@"^(?<letters>[A-Z][A-Z0-9]{1,9})-0*(?<number>\d+)$")]
    private static partial Regex CensoredPartsRegex();

    /// <summary>欧美片站文件名写法：番号前面挂着至少两个用连字符/下划线连起来的拉丁词。</summary>
    [GeneratedRegex(@"(?<![a-z])(?:[a-z]{2,}[-_]){2,}", RegexOptions.IgnoreCase)]
    private static partial Regex WesternSlugRegex();
}

/// <summary>
/// 每种番号类型在刮削上的差异规则（集中一处，避免各调用点自己写 switch）：
/// 哪些类型有内置来源可问、补齐必填标量要不要片商、不参与自动刮削时给什么原因。
/// </summary>
public static class CodeKindPolicy
{
    /// <summary>这类番号有没有可问的内置来源（韩国 MIB、国产/欧美、认不出的番号没有）。</summary>
    public static bool HasBuiltinSources(CodeKind kind)
        => kind is CodeKind.Censored or CodeKind.Amateur or CodeKind.Uncensored or CodeKind.Fc2 or CodeKind.Unsure;

    /// <summary>补齐必填标量时是否要求片商：FC2 商品页没有片商栏（只有卖家）。</summary>
    public static bool RequiresStudio(CodeKind kind) => kind != CodeKind.Fc2;

    /// <summary>
    /// 这类番号不参与自动刮削的原因（作为 <c>MediaItem.ScrapeIssue</c> 与接口提示带回前端）；
    /// null 表示可以刮削。
    /// </summary>
    public static string? SkipReason(CodeKind kind) => kind switch
    {
        CodeKind.Korean => "korean_mib_unsupported",
        CodeKind.Other => "non_japanese_code_system",
        CodeKind.Unknown => "unknown_code_kind",
        _ => null,
    };

    /// <summary>类型的展示名（日志与提示文案用）。</summary>
    public static string DisplayName(CodeKind kind) => kind switch
    {
        CodeKind.Censored => "censored",
        CodeKind.Amateur => "amateur",
        CodeKind.Uncensored => "uncensored",
        CodeKind.Fc2 => "fc2",
        CodeKind.Korean => "kmib",
        CodeKind.Other => "other",
        CodeKind.Unsure => "unsure",
        _ => "unknown",
    };
}
