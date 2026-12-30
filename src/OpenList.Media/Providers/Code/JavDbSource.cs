using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace OpenList.Media.Providers.Code;

/// <summary>
/// JavDB：覆盖有码 / 素人 / 无码 / FC2 的综合索引，也是 FC2 那条链的唯一一站。
/// <para>
/// 与 JavBus 不同，它的详情页地址是内部 id（<c>/v/2AkJE</c>），所以要先搜索再进详情，一次查询两个请求。
/// 站方按出口 IP 计配额，遇到登录墙时用设置里的 Cookie；正文里带水印的封面只用来比对，
/// 真要用作封面得用户自己开（本实现的封面取值优先级里它就排在最后）。
/// </para>
/// <para>
/// <b>FC2 详情页强制登录。</b>未登录访问 <c>/v/{id}</c> 会被 302 到 <c>/login</c>（登录页同样是 200，
/// 只看状态码会把登录页当详情页解析、结果全空）。此时搜索页仍然可用，因此退回搜索结果卡片的
/// 标题/封面/发行日/评分 —— 这也是没有 Cookie 时能拿到的最多字段；填写
/// <c>media_code_javdb_cookie</c> 后才走完整详情页。
/// </para>
/// </summary>
public sealed partial class JavDbSource(
    IHttpClientFactory httpFactory, ICodeSourceOptions options, ILogger<JavDbSource>? logger = null) : ICodeSource
{
    /// <summary>来源标识。</summary>
    public const string SourceName = "javdb";

    private const string DefaultBaseUrl = "https://javdb.com";

    /// <inheritdoc />
    public string Name => SourceName;

    /// <inheritdoc />
    public string DisplayName => "JavDB";

    /// <inheritdoc />
    public bool Accepts(CodeKind kind) => kind is not (CodeKind.Korean or CodeKind.Other or CodeKind.Unknown);

    /// <inheritdoc />
    public CodeSourceTier Tier => CodeSourceTier.Community;

    /// <inheritdoc />
    public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);

    /// <inheritdoc />
    public async Task<CodeSourceResult?> LookupAsync(CodeLookup lookup, CancellationToken ct = default)
    {
        var baseUrl = (await options.GetAsync(CodeSourceKeys.BaseUrl(SourceName), ct) ?? DefaultBaseUrl).TrimEnd('/');
        var cookie = await options.GetAsync(CodeSourceKeys.Cookie(SourceName), ct);

        var card = await FindCardAsync(baseUrl, cookie, lookup, ct);
        if (card is null) return null;

        var page = await CodeHttp.GetPageAsync(httpFactory, $"{baseUrl}/v/{card.Id}", cookie, ct);
        if (page.Html is null)
        {
            logger?.LogDebug("JavDB 详情页读取失败，改用搜索结果卡片字段（{Code}）", lookup.Code);
        }
        else if (IsLoginWall(page.Html, page.FinalUri))
        {
            // 这一步不能静默：FC2 的每条都会走到这里，日志里要能直接看出「缺 Cookie」。
            logger?.LogWarning(
                "JavDB 详情页要求登录（{Code}），本次只用搜索结果卡片字段；在设置项 {Setting} 填写登录 Cookie 可拿到完整信息",
                lookup.Code, CodeSourceKeys.Cookie(SourceName));
        }
        else
        {
            var result = ParseDetail(page.Html, baseUrl, lookup.Code);
            if (result is not null && !result.IsEmpty)
            {
                FillGapsFromCard(result, card, baseUrl);
                return result;
            }
        }

        var fallback = card.ToResult(baseUrl);
        return fallback.IsEmpty ? null : fallback;
    }

    /// <summary>在搜索页里挑出「番号对得上」的第一个结果卡片（避免把同系列的另一部当命中）。</summary>
    private async Task<SearchCard?> FindCardAsync(
        string baseUrl, string? cookie, CodeLookup lookup, CancellationToken ct)
    {
        var searchUrl = $"{baseUrl}/search?q={Uri.EscapeDataString(lookup.Code)}&f=all";
        var html = await CodeHttp.GetStringAsync(httpFactory, searchUrl, cookie, ct);
        if (string.IsNullOrWhiteSpace(html)) return null;

        foreach (Match anchor in AnchorRegex().Matches(html))
        {
            var attrs = anchor.Groups["attrs"].Value;
            if (!IsCardAnchor(attrs)) continue;

            var href = HrefRegex().Match(attrs);
            if (!href.Success) continue;

            var inner = anchor.Groups["inner"].Value;
            var cardCode = VideoTitleCodeRegex().Match(inner) is { Success: true } code
                ? Text(code.Groups["code"].Value)
                : null;
            // 卡片的 title 属性是「不带番号的片名」，比 video-title 里拼在一起的文本更好用。
            var attrTitle = TitleAttrRegex().Match(attrs) is { Success: true } title
                ? WebUtility.HtmlDecode(title.Groups["title"].Value).Trim()
                : null;

            if (!CodeMatches(lookup, cardCode, attrTitle, inner)) continue;

            var cardTitle = CodePage.StripCode(attrTitle, lookup.Code) ?? attrTitle;
            if (string.IsNullOrWhiteSpace(cardTitle))
                cardTitle = CodePage.StripCode(Text(inner), lookup.Code);

            var cover = ImgSrcRegex().Match(inner) is { Success: true } img
                ? WebUtility.HtmlDecode(img.Groups["src"].Value).Trim()
                : null;
            var date = MetaDateRegex().Match(inner) is { Success: true } meta ? meta.Groups["date"].Value : null;
            var scoreText = ScoreRegex().Match(inner) is { Success: true } score ? Text(score.Groups["text"].Value) : null;

            return new SearchCard(href.Groups["id"].Value, cardCode, cardTitle, cover, date,
                CodePage.LeadingNumber(scoreText));
        }
        return null;
    }

    /// <summary>详情页 → 字段（登录墙之外的正常路径）。</summary>
    private static CodeSourceResult? ParseDetail(string html, string baseUrl, string code)
    {
        var text = CodePage.ToText(html);
        var result = new CodeSourceResult
        {
            Source = SourceName,
            Title = CodePage.StripCode(CleanTitle(CodePage.MetaContent(html, "og:title") ?? CodePage.Heading(html)), code),
            Studio = CodePage.LabelValue(text, "片商", "製作商", "制作商", "メーカー"),
            Publisher = CodePage.LabelValue(text, "發行商", "发行商", "レーベル"),
            Series = CodePage.LabelValue(text, "系列", "シリーズ", "セット"),
            ReleaseDate = CodePage.LabelValue(text, "日期", "發行日期", "发行日期", "配信開始日"),
            PosterUrl = CodeHttp.Absolute(CodePage.MetaContent(html, "og:image"), baseUrl),
            Rating = CodePage.LeadingNumber(CodePage.LabelValue(text, "評分", "评分")),
        };
        result.Year = CodePage.YearOf(result.ReleaseDate);

        foreach (var genre in BlockLinkTexts(html, TagLinkRegex(), "類別", "类别", "标签")) result.Genres.Add(genre);
        foreach (var actress in BlockLinkTexts(html, ActorLinkRegex(), "演員", "演员", "出演者")) result.Actresses.Add(actress);

        return result.IsEmpty ? null : result;
    }

    /// <summary>详情页缺的字段由卡片补（FC2 卡片有标题/封面/日期/评分，但没人可解析类别/演员）。</summary>
    private static void FillGapsFromCard(CodeSourceResult result, SearchCard card, string baseUrl)
    {
        result.Title ??= card.Title;
        result.PosterUrl ??= CodeHttp.Absolute(card.CoverUrl, baseUrl);
        result.ReleaseDate ??= card.ReleaseDate;
        result.Year ??= CodePage.YearOf(card.ReleaseDate);
        result.Rating ??= card.Rating;
    }

    /// <summary>
    /// 页面是不是被踢到了登录页：跟随跳转后的地址以 <c>/login</c> 开头，
    /// 或者正文里带着登录页专属标记（<c>data-auth-page-value="true"</c>）。
    /// </summary>
    private static bool IsLoginWall(string html, Uri? finalUri)
    {
        if (finalUri is not null
            && finalUri.AbsolutePath.StartsWith("/login", StringComparison.OrdinalIgnoreCase))
            return true;
        return html.Contains("data-auth-page-value=\"true\"", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>链接是不是搜索结果卡片（<c>&lt;a class="box"&gt;</c>）。</summary>
    private static bool IsCardAnchor(string attrs)
    {
        if (ClassAttrRegex().Match(attrs) is not { Success: true } cls) return false;
        return cls.Groups["class"].Value
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Contains("box", StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 卡片上的番号与查询番号是否同一部。两套写法都要认：
    /// <list type="bullet">
    /// <item>普通番号直接比连写形态（SSIS-001 ↔ SSIS001）；</item>
    /// <item>FC2 在站上常写作 <c>FC2-5003435</c>（省掉 PPV），按数字段比 ——
    /// 数字段必须完全相等，避免把 <c>FC2-453062</c> 当成 <c>FC2-PPV-4530624</c>。</item>
    /// </list>
    /// </summary>
    private static bool CodeMatches(CodeLookup lookup, string? cardCode, string? attrTitle, string inner)
    {
        var target = Compact(lookup.Code);
        if (target.Length == 0) return false;

        foreach (var candidate in new[] { cardCode, attrTitle, Text(inner) })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            var compact = Compact(candidate);
            if (compact.Length == 0) continue;
            if (ContainsCode(compact, target)) return true;
            if (lookup.Kind == CodeKind.Fc2 && Fc2DigitsEqual(compact, target)) return true;
        }
        return false;
    }

    /// <summary>在连写文本里找番号，前后不得再紧邻数字（SSIS-001 不能命中 SSIS-0010）。</summary>
    private static bool ContainsCode(string text, string target)
    {
        for (var i = text.IndexOf(target, StringComparison.Ordinal); i >= 0;
             i = text.IndexOf(target, i + 1, StringComparison.Ordinal))
        {
            var end = i + target.Length;
            var leftOk = i == 0 || !char.IsDigit(text[i - 1]);
            var rightOk = end == text.Length || !char.IsDigit(text[end]);
            if (leftOk && rightOk) return true;
        }
        return false;
    }

    /// <summary>FC2 番号只比数字段：<c>FC2PPV5003435</c> 与 <c>FC25003435</c> 视为同一部。</summary>
    private static bool Fc2DigitsEqual(string candidate, string target)
    {
        if (!candidate.StartsWith("FC2", StringComparison.Ordinal)
            || !target.StartsWith("FC2", StringComparison.Ordinal)) return false;
        // 跳过 "FC2" 本身（它含一个数字 2），只看后半段的数字。
        var a = Digits(candidate[3..]);
        var b = Digits(target[3..]);
        return a.Length >= 5 && b.Length >= 5 && string.Equals(a, b, StringComparison.Ordinal);
    }

    private static string Digits(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (var ch in text)
            if (char.IsDigit(ch)) sb.Append(ch);
        return sb.ToString();
    }

    /// <summary>只留字母数字并大写（半角/全角标点、空格都不参与比较）。</summary>
    private static string Compact(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (var ch in text)
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToUpperInvariant(ch));
        return sb.ToString();
    }

    /// <summary>只取某个字段区块里的链接，避免把「相关作品」「相似演员」也算进来。</summary>
    private static List<string> BlockLinkTexts(string html, Regex link, params string[] labels)
    {
        var index = -1;
        foreach (var label in labels)
        {
            index = html.IndexOf(label, StringComparison.OrdinalIgnoreCase);
            if (index >= 0) break;
        }
        if (index < 0) return [];

        var window = html[index..Math.Min(html.Length, index + 4000)];
        return CodePage.LinkTexts(window, link);
    }

    private static string? CleanTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var cleaned = SiteSuffixRegex().Replace(title, string.Empty).Trim();
        return cleaned.Length > 0 ? cleaned : null;
    }

    /// <summary>去掉标签、反转义实体、压掉多余空白。</summary>
    private static string Text(string html)
        => WhitespaceRegex().Replace(WebUtility.HtmlDecode(StripTagsRegex().Replace(html, " ")), " ").Trim();

    /// <summary>搜索结果卡片上的字段（详情页拿不到时的兜底）。</summary>
    private sealed record SearchCard(
        string Id, string? Code, string? Title, string? CoverUrl, string? ReleaseDate, double? Rating)
    {
        public CodeSourceResult ToResult(string baseUrl) => new()
        {
            Source = SourceName,
            Title = Title,
            PosterUrl = CodeHttp.Absolute(CoverUrl, baseUrl),
            ReleaseDate = ReleaseDate,
            Year = CodePage.YearOf(ReleaseDate),
            Rating = Rating,
        };
    }

    // --- 正则 ---

    [GeneratedRegex(@"<a\b(?<attrs>[^>]*)>(?<inner>[\s\S]*?)</a>", RegexOptions.IgnoreCase)]
    private static partial Regex AnchorRegex();

    [GeneratedRegex(@"\bclass\s*=\s*[""'](?<class>[^""']*)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex ClassAttrRegex();

    [GeneratedRegex(@"\bhref\s*=\s*[""']/v/(?<id>[A-Za-z0-9]+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex HrefRegex();

    [GeneratedRegex(@"\btitle\s*=\s*[""'](?<title>[^""']*)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex TitleAttrRegex();

    [GeneratedRegex(@"class\s*=\s*[""'][^""']*video-title[^""']*[""'][^>]*>\s*<strong>(?<code>[^<]*)</strong>", RegexOptions.IgnoreCase)]
    private static partial Regex VideoTitleCodeRegex();

    [GeneratedRegex(@"<img\b[^>]*\bsrc\s*=\s*[""'](?<src>[^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex ImgSrcRegex();

    [GeneratedRegex(@"class\s*=\s*[""'][^""']*\bmeta\b[^""']*[""'][^>]*>\s*(?<date>\d{4}-\d{2}-\d{2})", RegexOptions.IgnoreCase)]
    private static partial Regex MetaDateRegex();

    [GeneratedRegex(@"class\s*=\s*[""'][^""']*\bscore\b[^""']*[""'][^>]*>(?<text>[\s\S]*?)</div>", RegexOptions.IgnoreCase)]
    private static partial Regex ScoreRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex StripTagsRegex();

    [GeneratedRegex(@"[ \t\r\f\v]+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"\s*[-|\uFF5C]\s*(?:JavBus|AVSOX|JavDB|JavLibrary)\b.*$", RegexOptions.IgnoreCase)]
    private static partial Regex SiteSuffixRegex();

    [GeneratedRegex(@"href\s*=\s*[""']/tags[^""']*[""'][^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase)]
    private static partial Regex TagLinkRegex();

    [GeneratedRegex(@"href\s*=\s*[""']/actors/[^""']*[""'][^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase)]
    private static partial Regex ActorLinkRegex();
}
