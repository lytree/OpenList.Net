using System.Text.RegularExpressions;

namespace OpenList.Media.Providers.Code;

/// <summary>
/// JavDB：覆盖有码 / 素人 / 无码 / FC2 的综合索引，也是 FC2 那条链的第一站。
/// <para>
/// 与 JavBus 不同，它的详情页地址是内部 id（<c>/v/2AkJE</c>），所以要先搜索再进详情，一次查询两个请求。
/// 站方按出口 IP 计配额，遇到登录墙时用设置里的 Cookie；正文里带水印的封面只用来比对，
/// 真要用作封面得用户自己开（本实现的封面取值优先级里它就排在最后）。
/// </para>
/// </summary>
public sealed partial class JavDbSource(IHttpClientFactory httpFactory, ICodeSourceOptions options) : ICodeSource
{
    /// <summary>来源标识。</summary>
    public const string SourceName = "javdb";

    private const string DefaultBaseUrl = "https://javdb.com";

    /// <inheritdoc />
    public string Name => SourceName;

    /// <inheritdoc />
    public string DisplayName => "JavDB";

    /// <inheritdoc />
    public bool Accepts(CodeKind kind) => kind is not (CodeKind.Korean or CodeKind.Other);

    /// <inheritdoc />
    public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);

    /// <inheritdoc />
    public async Task<CodeSourceResult?> LookupAsync(CodeLookup lookup, CancellationToken ct = default)
    {
        var baseUrl = (await options.GetAsync(CodeSourceKeys.BaseUrl(SourceName), ct) ?? DefaultBaseUrl).TrimEnd('/');
        var cookie = await options.GetAsync(CodeSourceKeys.Cookie(SourceName), ct);

        var detailUrl = await ResolveDetailUrlAsync(baseUrl, cookie, lookup.Code, ct);
        if (detailUrl is null) return null;

        var html = await CodeHttp.GetStringAsync(httpFactory, detailUrl, cookie, ct);
        if (string.IsNullOrWhiteSpace(html)) return null;

        var text = CodePage.ToText(html);
        var result = new CodeSourceResult
        {
            Source = SourceName,
            Title = CodePage.StripCode(CleanTitle(CodePage.MetaContent(html, "og:title") ?? CodePage.Heading(html)), lookup.Code),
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

    /// <summary>搜索页里挑出「番号对得上」的第一个详情链接（避免把同系列的另一部当命中）。</summary>
    private async Task<string?> ResolveDetailUrlAsync(string baseUrl, string? cookie, string code, CancellationToken ct)
    {
        var searchUrl = $"{baseUrl}/search?q={Uri.EscapeDataString(code)}&f=all";
        var html = await CodeHttp.GetStringAsync(httpFactory, searchUrl, cookie, ct);
        if (string.IsNullOrWhiteSpace(html)) return null;

        var compactCode = code.Replace("-", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        foreach (Match match in DetailLinkRegex().Matches(html))
        {
            var id = match.Groups[1].Value;
            // 搜索结果卡片的标题就在链接附近，取一段窗口做番号比对。
            var start = Math.Max(0, match.Index - 200);
            var window = html[start..Math.Min(html.Length, match.Index + 800)].ToUpperInvariant();
            if (window.Replace("-", string.Empty, StringComparison.Ordinal).Contains(compactCode, StringComparison.Ordinal))
                return $"{baseUrl}/v/{id}";
        }
        return null;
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

    [GeneratedRegex(@"\s*[-|\uFF5C]\s*(?:JavBus|AVSOX|JavDB|JavLibrary)\b.*$", RegexOptions.IgnoreCase)]
    private static partial Regex SiteSuffixRegex();

    [GeneratedRegex(@"href\s*=\s*[""']/v/([A-Za-z0-9]+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex DetailLinkRegex();

    [GeneratedRegex(@"href\s*=\s*[""']/tags[^""']*[""'][^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase)]
    private static partial Regex TagLinkRegex();

    [GeneratedRegex(@"href\s*=\s*[""']/actors/[^""']*[""'][^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase)]
    private static partial Regex ActorLinkRegex();
}
