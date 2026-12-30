using System.Text.RegularExpressions;

namespace OpenList.Media.Providers.Code;

/// <summary>
/// JavBus 系站点的共用实现（JavBus、AVSOX 是同一套模板，连 class 名都一样）。
/// <para>
/// 这三个站提供的是「综合索引」价值：有码、素人、无码三类都能查，字段比官方站糙
/// （标题常带中文译名、封面是转存图），因此排在 r18.dev 之后，只用来补缺。
/// JavBus 有年龄确认页，需要用户在设置里贴 Cookie；AVSOX 一般不需要。
/// </para>
/// </summary>
public abstract partial class JavBusLikeSource(IHttpClientFactory httpFactory, ICodeSourceOptions options) : ICodeSource
{
    /// <summary>来源标识。</summary>
    public abstract string Name { get; }

    /// <inheritdoc />
    public abstract string DisplayName { get; }

    /// <summary>站点根地址的默认值（可在设置项 <c>media_code_{name}_base_url</c> 覆盖）。</summary>
    protected abstract string DefaultBaseUrl { get; }

    /// <summary>详情页路径模板，<c>{code}</c> 会被替换。</summary>
    protected virtual string PathTemplate => "{code}";

    /// <inheritdoc />
    public abstract bool Accepts(CodeKind kind);

    /// <inheritdoc />
    public abstract CodeSourceTier Tier { get; }

    /// <inheritdoc />
    public virtual Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);

    /// <inheritdoc />
    public async Task<CodeSourceResult?> LookupAsync(CodeLookup lookup, CancellationToken ct = default)
    {
        var baseUrl = (await options.GetAsync(CodeSourceKeys.BaseUrl(Name), ct) ?? DefaultBaseUrl).TrimEnd('/');
        var cookie = await options.GetAsync(CodeSourceKeys.Cookie(Name), ct);
        var path = PathTemplate.Replace("{code}", Uri.EscapeDataString(lookup.Code), StringComparison.Ordinal);
        var url = $"{baseUrl}/{path.TrimStart('/')}";

        var html = await CodeHttp.GetStringAsync(httpFactory, url, cookie, ct);
        if (string.IsNullOrWhiteSpace(html)) return null;

        var text = CodePage.ToText(html);
        var title = CodePage.StripCode(CleanTitle(CodePage.Heading(html) ?? CodePage.MetaContent(html, "og:title")), lookup.Code);
        var cover = CodeHttp.Absolute(CodePage.MetaContent(html, "og:image")
            ?? CodePage.ImageIn(html, BigImageRegex()), baseUrl);

        var result = new CodeSourceResult
        {
            Source = Name,
            Title = title,
            Studio = CodePage.LabelValue(text, "製作商", "制作商", "メーカー", "片商", "スタジオ"),
            Publisher = CodePage.LabelValue(text, "發行商", "发行商", "レーベル"),
            Series = CodePage.LabelValue(text, "系列", "シリーズ", "セット"),
            ReleaseDate = CodePage.LabelValue(text, "發行日期", "发行日期", "配信開始日", "発売日", "发售日", "公開日", "日期"),
            PosterUrl = cover,
            Rating = CodePage.LeadingNumber(CodePage.LabelValue(text, "評分", "评分")),
        };
        result.Year = CodePage.YearOf(result.ReleaseDate);

        foreach (var genre in CodePage.LinkTexts(html, GenreLinkRegex())) result.Genres.Add(genre);
        foreach (var actress in CodePage.LinkTexts(html, ActressRegex())) result.Actresses.Add(actress);

        return result.IsEmpty ? null : result;
    }

    /// <summary>去掉标题尾巴上的站点名（<c>SSIS-001 タイトル - JavBus</c>）。</summary>
    private static string? CleanTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var cleaned = SiteSuffixRegex().Replace(title, string.Empty).Trim();
        return cleaned.Length > 0 ? cleaned : null;
    }

    [GeneratedRegex(@"\s*[-|\uFF5C]\s*(?:JavBus|AVSOX|JavDB|JavLibrary)\b.*$", RegexOptions.IgnoreCase)]
    private static partial Regex SiteSuffixRegex();

    [GeneratedRegex(@"class\s*=\s*[""']bigImage[""'][^>]*>[\s\S]{0,400}?<img[^>]+src\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex BigImageRegex();

    [GeneratedRegex(@"href\s*=\s*[""'](?:/genre/|/tag/)[^""']*[""'][^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase)]
    private static partial Regex GenreLinkRegex();

    [GeneratedRegex(@"class\s*=\s*[""']avatar-box[""'][\s\S]{0,600}?<span[^>]*>([^<]{1,40})</span>", RegexOptions.IgnoreCase)]
    private static partial Regex ActressRegex();
}

/// <summary>JavBus：有码 / 素人 / 无码综合索引。年龄确认需要 Cookie。</summary>
public sealed class JavBusSource(IHttpClientFactory httpFactory, ICodeSourceOptions options)
    : JavBusLikeSource(httpFactory, options)
{
    /// <inheritdoc />
    public override string Name => "javbus";

    /// <inheritdoc />
    public override string DisplayName => "JavBus";

    /// <inheritdoc />
    protected override string DefaultBaseUrl => "https://www.javbus.com";

    /// <inheritdoc />
    public override bool Accepts(CodeKind kind) => kind is CodeKind.Censored or CodeKind.Amateur or CodeKind.Uncensored or CodeKind.Unsure;

    /// <inheritdoc />
    public override CodeSourceTier Tier => CodeSourceTier.Fallback;
}

/// <summary>AVSOX：无码为主（无码片商不出封套时，它常是唯一的封面来源）。</summary>
public sealed class AvsoxSource(IHttpClientFactory httpFactory, ICodeSourceOptions options)
    : JavBusLikeSource(httpFactory, options)
{
    /// <inheritdoc />
    public override string Name => "avsox";

    /// <inheritdoc />
    public override string DisplayName => "AVSOX";

    /// <inheritdoc />
    protected override string DefaultBaseUrl => "https://avsox.click";

    /// <inheritdoc />
    protected override string PathTemplate => "cn/{code}";

    /// <inheritdoc />
    public override bool Accepts(CodeKind kind) => kind == CodeKind.Uncensored;

    /// <inheritdoc />
    public override CodeSourceTier Tier => CodeSourceTier.Community;
}
