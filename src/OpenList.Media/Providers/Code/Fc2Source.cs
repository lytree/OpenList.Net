using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenList.Media.Providers.Code;

/// <summary>
/// FC2 内容市场（adult.contents.fc2.com）的商品页（移植自 Peach <c>sources/fc2.py</c>）。
/// <para>
/// FC2 不是 JAV：番号是卖家自己的投稿号，JAV 目录站按它去查要么没有、要么撞上别的片；
/// 发行方自己那一页才是正批，不要凭据、一次请求给全标题、说明、卖家、商品标签、販売日与封面原图。
/// 页面主体在 <c>&lt;script type="application/ld+json"&gt;</c> 的 Product 里，正文 DOM 只补它没有的几项。
/// </para>
/// <para>
/// 下架商品仍回 200，靠正文里没有 Product（或 sku 对不上）判定为「没有」，不当成抓取失败。
/// 带分段后缀的番号（<c>FC2-PPV-3312576-1</c>）认不出商品号，一处都不问。
/// </para>
/// </summary>
public sealed partial class Fc2Source(IHttpClientFactory httpFactory, ICodeSourceOptions options) : ICodeSource
{
    /// <summary>来源标识。</summary>
    public const string SourceName = "fc2";

    private const string DefaultBaseUrl = "https://adult.contents.fc2.com";

    /// <summary>账本里 FC2 一律记在这个厂牌下。</summary>
    private const string Studio = "FC2-PPV";

    /// <inheritdoc />
    public string Name => SourceName;

    /// <inheritdoc />
    public string DisplayName => "FC2";

    /// <inheritdoc />
    public bool Accepts(CodeKind kind) => kind == CodeKind.Fc2;

    /// <inheritdoc />
    public CodeSourceTier Tier => CodeSourceTier.Official;

    /// <inheritdoc />
    public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);

    /// <inheritdoc />
    public async Task<CodeSourceResult?> LookupAsync(CodeLookup lookup, CancellationToken ct = default)
    {
        var videoId = VideoId(lookup.Code);
        if (videoId is null) return null;

        var baseUrl = (await options.GetAsync(CodeSourceKeys.BaseUrl(SourceName), ct) ?? DefaultBaseUrl).TrimEnd('/');
        var html = await CodeHttp.GetStringAsync(httpFactory, $"{baseUrl}/article/{videoId}/", null, ct);
        if (string.IsNullOrWhiteSpace(html)) return null;

        var product = FindProduct(html);
        if (product is null) return null;

        using (product)
        {
            var root = product.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            // 番号必须核：article/<id>/ 取不到商品时 FC2 回的是 200 的「見つかりませんでした」页，
            // 而站上的商品号会被复用给别的投稿，不核就会把另一部片的资料写到这个番号头上。
            if (!TryString(root, "sku", out var sku) || !string.Equals(sku, videoId, StringComparison.OrdinalIgnoreCase))
                return null;

            var text = CodePage.ToText(html);
            var result = new CodeSourceResult
            {
                Source = SourceName,
                Title = Str(root, "name"),
                Overview = Str(root, "description"),
                Studio = Studio,
                Publisher = SellerName(html),
                ReleaseDate = SoldDate(html, text),
                PosterUrl = Cover(root),
            };
            result.Year = CodePage.YearOf(result.ReleaseDate);

            foreach (var tag in Tags(html)) result.Genres.Add(tag);
            return result.IsEmpty ? null : result;
        }
    }

    /// <summary>账本番号 → 商品号；带分段后缀（-1）或认不出的回 null。</summary>
    internal static string? VideoId(string? code)
    {
        var match = CodeRegex().Match((code ?? string.Empty).Trim());
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>页面里那份 JSON-LD Product；下架商品的这一段整个不出现。</summary>
    private static JsonDocument? FindProduct(string html)
    {
        foreach (Match block in JsonLdRegex().Matches(html))
        {
            var raw = block.Groups[1].Value.Trim();
            if (raw.Length == 0) continue;
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(raw);
            }
            catch (JsonException)
            {
                continue;
            }
            if (IsProduct(doc.RootElement)) return doc;
            doc.Dispose();
        }
        return null;
    }

    private static bool IsProduct(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("@type", out var type))
            {
                if (type.ValueKind == JsonValueKind.String && type.GetString() == "Product") return true;
                if (type.ValueKind == JsonValueKind.Array
                    && type.EnumerateArray().Any(t => t.ValueKind == JsonValueKind.String && t.GetString() == "Product"))
                    return true;
            }
            return false;
        }
        if (root.ValueKind == JsonValueKind.Array)
            return root.EnumerateArray().Any(IsProduct);
        return false;
    }

    /// <summary>商品图：优先 Product.image 的存储原件（缩略图包装地址还原成原件）。</summary>
    private static string? Cover(JsonElement root)
    {
        if (!root.TryGetProperty("image", out var image)) return null;
        string? raw = image.ValueKind switch
        {
            JsonValueKind.String => image.GetString(),
            JsonValueKind.Object when image.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String
                => url.GetString(),
            _ => null,
        };
        return StorageOriginal(raw);
    }

    /// <summary>缩略图地址 → 原件地址；站方占位件（no-image）回 null。</summary>
    internal static string? StorageOriginal(string? url)
    {
        var address = (url ?? string.Empty).Trim();
        if (address.Length == 0) return null;
        if (NoImageRegex().IsMatch(address)) return null;
        var wrapped = ThumbnailWrapperRegex().Match(address);
        return wrapped.Success ? $"https://{wrapped.Groups[1].Value}" : address;
    }

    /// <summary>卖家名：头部指向用户页的链接文本。</summary>
    private static string? SellerName(string html)
    {
        var match = SellerRegex().Match(html);
        if (!match.Success) return null;
        var name = WebUtility.HtmlDecode(StripTagsRegex().Replace(match.Groups[1].Value, " ")).Trim();
        return name.Length > 0 ? WhitespaceRegex().Replace(name, " ") : null;
    }

    /// <summary>販売日：页面上「販売日」后面跟的日期（yyyy-MM-dd 或 yyyy/MM/dd）。</summary>
    private static string? SoldDate(string html, string text)
    {
        var match = SoldDateRegex().Match(text);
        if (!match.Success) match = SoldDateRegex().Match(WebUtility.HtmlDecode(html));
        if (!match.Success) return null;
        return $"{match.Groups[1].Value}-{int.Parse(match.Groups[2].Value):00}-{int.Parse(match.Groups[3].Value):00}";
    }

    /// <summary>商品标签：<c>.items_article_TagArea a</c> 的链接文本。</summary>
    private static List<string> Tags(string html)
    {
        var tags = new List<string>();
        var area = html.IndexOf("items_article_TagArea", StringComparison.OrdinalIgnoreCase);
        if (area < 0) return tags;
        var window = html[area..Math.Min(html.Length, area + 4000)];
        foreach (Match link in AnchorRegex().Matches(window))
        {
            var label = WebUtility.HtmlDecode(StripTagsRegex().Replace(link.Groups[1].Value, " ")).Trim();
            label = WhitespaceRegex().Replace(label, " ");
            if (label.Length == 0 || tags.Contains(label, StringComparer.OrdinalIgnoreCase)) continue;
            tags.Add(label);
            if (tags.Count >= 24) break;
        }
        return tags;
    }

    private static string? Str(JsonElement root, string property)
        => root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
           && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!.Trim()
            : null;

    private static bool TryString(JsonElement root, string property, out string value)
    {
        value = string.Empty;
        if (root.TryGetProperty(property, out var prop))
        {
            if (prop.ValueKind == JsonValueKind.String) value = prop.GetString()?.Trim() ?? string.Empty;
            else if (prop.ValueKind == JsonValueKind.Number) value = prop.GetRawText();
        }
        return value.Length > 0;
    }

    [GeneratedRegex(@"^FC2(?:[-_. ]?PPV)?[-_. ]?(\d{5,})$", RegexOptions.IgnoreCase)]
    private static partial Regex CodeRegex();

    [GeneratedRegex(@"<script\b[^>]*type\s*=\s*[""']application/ld\+json[""'][^>]*>([\s\S]*?)</script>", RegexOptions.IgnoreCase)]
    private static partial Regex JsonLdRegex();

    [GeneratedRegex(@"^https?://contents-thumbnail\d*\.fc2\.com/w\d+/(storage[\w.-]+\.fc2\.com/.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex ThumbnailWrapperRegex();

    [GeneratedRegex(@"/no-image\.\w+$", RegexOptions.IgnoreCase)]
    private static partial Regex NoImageRegex();

    [GeneratedRegex(@"class\s*=\s*[""'][^""']*items_article_headerInfo[^""']*[""'][\s\S]{0,800}?<a\b[^>]*href\s*=\s*[""'][^""']*/users/[^""']*[""'][^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase)]
    private static partial Regex SellerRegex();

    [GeneratedRegex(@"(?:販売日|販売開始日|販売開始)[^\d]{0,24}(\d{4})[/-](\d{1,2})[/-](\d{1,2})")]
    private static partial Regex SoldDateRegex();

    [GeneratedRegex(@"<a\b[^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase)]
    private static partial Regex AnchorRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex StripTagsRegex();

    [GeneratedRegex(@"[ \t\r\f\v]+")]
    private static partial Regex WhitespaceRegex();
}
