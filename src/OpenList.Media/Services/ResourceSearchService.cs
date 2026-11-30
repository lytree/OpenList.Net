using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Services;

/// <summary>
/// 「找资源」搜索实现：读取设置项 <c>media_resource_search_sites</c>（JSON 数组），
/// 逐个站点 GET 后合并结果。站点配置形如：
/// <code>[{"name":"站点 A","url":"https://a.example/search?q={query}","format":"json"}]</code>
/// <para>
/// <c>format</c> 取值 <c>json</c> / <c>rss</c>；省略时按 URL 后缀猜（<c>.xml</c>/<c>.rss</c> → rss）。
/// URL 里的 <c>{query}</c> 会被 URL 编码后的关键词替换；不含占位符时按原样请求（适合固定榜单）。
/// </para>
/// <para>
/// JSON 支持根数组，或 <c>items</c> / <c>data</c> / <c>results</c> / <c>list</c> 下的数组；
/// 字段名兼容 <c>title|name</c>、<c>magnet|magnet_link|link</c>、<c>url|download|detail</c>、
/// <c>size|size_bytes|length</c>、<c>seeders|seeds|seed</c>。
/// RSS / Atom 从 <c>item</c> / <c>entry</c> 里取标题、链接与 description 中的 magnet。
/// </para>
/// </summary>
public sealed class ResourceSearchService : IResourceSearchService
{
    /// <summary>单站点响应体上限：索引站偶尔会返回整页 HTML，超过 4 MB 直接丢弃。</summary>
    private const long MaxBodyBytes = 4 * 1024 * 1024;

    /// <summary>一次搜索最多返回多少条：弹层是「挑一个」，不是下载索引全量。</summary>
    private const int MaxResults = 80;

    private readonly IHttpClientFactory _httpFactory;
    private readonly ISettingService _settings;
    private readonly ILogger<ResourceSearchService> _logger;

    /// <summary>创建资源搜索服务。</summary>
    public ResourceSearchService(
        IHttpClientFactory httpFactory,
        ISettingService settings,
        ILogger<ResourceSearchService>? logger = null)
    {
        _httpFactory = httpFactory;
        _settings = settings;
        _logger = logger ?? NullLogger<ResourceSearchService>.Instance;
    }

    /// <inheritdoc />
    public async Task<Resp<List<ResourceSearchResult>>> SearchAsync(
        string query, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<List<ResourceSearchResult>>.Fail("permission denied", RespCodes.Forbidden);

        var keyword = (query ?? string.Empty).Trim();
        if (keyword.Length == 0)
            return Resp<List<ResourceSearchResult>>.Fail("query is required", RespCodes.BadRequest);
        if (keyword.Length > 200)
            return Resp<List<ResourceSearchResult>>.Fail("query is too long", RespCodes.BadRequest);

        var resp = await _settings.GetAsync("media_resource_search_sites", ct);
        var sites = ResourceSearchParser.ParseSites(resp.Code == 200 ? resp.Data?.Value : null);
        if (sites.Count == 0)
            return Resp<List<ResourceSearchResult>>.Fail(
                "no resource search site configured", RespCodes.BadRequest);

        var client = _httpFactory.CreateClient("resource_search");
        var results = new List<ResourceSearchResult>();
        var failures = new List<string>();

        foreach (var site in sites)
        {
            ct.ThrowIfCancellationRequested();
            var url = site.Url.Replace("{query}", Uri.EscapeDataString(keyword), StringComparison.Ordinal);
            try
            {
                using var response = await client.GetAsync(url, ct);
                if (!response.IsSuccessStatusCode)
                {
                    failures.Add($"{site.Name}: HTTP {(int)response.StatusCode}");
                    continue;
                }
                if (response.Content.Headers.ContentLength > MaxBodyBytes)
                {
                    failures.Add($"{site.Name}: response too large");
                    continue;
                }

                var body = await response.Content.ReadAsStringAsync(ct);
                if (body.Length > MaxBodyBytes)
                {
                    failures.Add($"{site.Name}: response too large");
                    continue;
                }

                var hits = site.Format == "rss"
                    ? ResourceSearchParser.ParseRss(body, site.Name)
                    : ResourceSearchParser.ParseJson(body, site.Name);
                results.AddRange(hits);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 单个站点失败不影响其它站点；全部失败时下面统一报错。
                _logger.LogWarning(ex, "resource search site {Site} failed", site.Name);
                failures.Add($"{site.Name}: {ex.Message}");
            }
        }

        if (results.Count == 0 && failures.Count == sites.Count)
            return Resp<List<ResourceSearchResult>>.Fail(
                "resource search failed: " + string.Join("; ", failures.Take(3)), RespCodes.InternalError);

        var deduped = results
            .Where(hit => !string.IsNullOrWhiteSpace(hit.DownloadUrl))
            .GroupBy(hit => hit.DownloadUrl!, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderByDescending(hit => hit.Seeders ?? 0)
            .ThenBy(hit => hit.Title, StringComparer.OrdinalIgnoreCase)
            .Take(MaxResults)
            .ToList();

        return Resp<List<ResourceSearchResult>>.Ok(deduped);
    }
}

/// <summary>站点配置（<c>media_resource_search_sites</c> 数组元素）。</summary>
internal sealed class ResourceSearchSite
{
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    /// <summary>显式值 <c>json</c> / <c>rss</c>；空串表示按 URL 后缀推断。</summary>
    public string Format { get; set; } = string.Empty;
}

/// <summary>
/// 资源搜索的纯解析逻辑：站点配置、JSON / RSS 响应、体积字符串。
/// 独立成静态类是为了能脱离 HTTP 单测；服务只负责调度与合并。
/// </summary>
internal static class ResourceSearchParser
{
    private static readonly Regex SizePattern = new(
        @"(?<value>\d+(?:\.\d+)?)\s*(?<unit>TB|GB|MB|KB|B)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MagnetPattern = new(
        @"magnet:\?[^\s""'<>]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>解析站点列表；非法条目（缺 URL / 非 http(s)）直接跳过。</summary>
    internal static List<ResourceSearchSite> ParseSites(string? json)
    {
        var sites = new List<ResourceSearchSite>();
        if (string.IsNullOrWhiteSpace(json)) return sites;

        List<ResourceSearchSite>? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<List<ResourceSearchSite>>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return sites;
        }

        foreach (var site in parsed ?? [])
        {
            if (!Uri.TryCreate(site.Url, UriKind.Absolute, out var uri)) continue;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) continue;

            var format = site.Format?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(format))
                format = uri.AbsolutePath.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ||
                         uri.AbsolutePath.EndsWith(".rss", StringComparison.OrdinalIgnoreCase)
                    ? "rss"
                    : "json";

            sites.Add(new ResourceSearchSite
            {
                Name = string.IsNullOrWhiteSpace(site.Name) ? uri.Host : site.Name.Trim(),
                Url = site.Url.Trim(),
                Format = format == "rss" ? "rss" : "json",
            });
        }

        return sites;
    }

    /// <summary>解析 JSON 响应（根数组或常见包裹字段）。</summary>
    internal static List<ResourceSearchResult> ParseJson(string body, string source)
    {
        var results = new List<ResourceSearchResult>();
        if (string.IsNullOrWhiteSpace(body)) return results;

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return results;
        }

        using (document)
        {
            var array = FindArray(document.RootElement);
            if (!array.HasValue) return results;

            foreach (var element in array.Value.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object) continue;

                var title = GetString(element, "title", "name") ?? string.Empty;
                var magnet = FirstMagnet(GetString(element, "magnet", "magnet_link", "link"),
                    GetString(element, "description", "summary"));
                var url = GetString(element, "url", "download", "detail", "link");
                if (string.IsNullOrWhiteSpace(url) || url.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
                {
                    url = magnet is null ? url : null;
                }

                if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(magnet) &&
                    string.IsNullOrWhiteSpace(url))
                    continue;

                results.Add(new ResourceSearchResult
                {
                    Title = title,
                    Magnet = magnet,
                    Url = url,
                    SizeBytes = GetSize(element),
                    Seeders = GetInt(element, "seeders", "seeds", "seed"),
                    Source = source,
                });
            }
        }

        return results;
    }

    /// <summary>解析 RSS 2.0 / Atom：namespace 无关，按本地名匹配。</summary>
    internal static List<ResourceSearchResult> ParseRss(string body, string source)
    {
        var results = new List<ResourceSearchResult>();
        if (string.IsNullOrWhiteSpace(body)) return results;

        XDocument document;
        try
        {
            document = XDocument.Parse(body);
        }
        catch (System.Xml.XmlException)
        {
            return results;
        }

        foreach (var element in document.Descendants()
                     .Where(node => node.Name.LocalName is "item" or "entry"))
        {
            string? Child(string localName) => element.Elements()
                .FirstOrDefault(child => child.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase))
                ?.Value?.Trim();

            var link = element.Elements()
                .FirstOrDefault(child => child.Name.LocalName.Equals("link", StringComparison.OrdinalIgnoreCase));
            var href = link?.Attribute("href")?.Value?.Trim() ?? link?.Value?.Trim();
            // Atom 的 <link> 常带 rel="enclosure"，URL 在 href 属性上；RSS 的 <enclosure url=...> 同理。
            var enclosure = element.Elements()
                .FirstOrDefault(child => child.Name.LocalName.Equals("enclosure", StringComparison.OrdinalIgnoreCase))
                ?.Attribute("url")?.Value?.Trim();

            var description = Child("description") ?? Child("summary") ?? Child("content");
            var magnet = FirstMagnet(link?.Value, enclosure, description);
            var url = href ?? enclosure;

            var title = Child("title") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(title) && magnet is null && url is null) continue;

            var sizeText = Child("size") ?? Child("length");
            results.Add(new ResourceSearchResult
            {
                Title = title,
                Magnet = magnet,
                Url = magnet is null ? url : (string.IsNullOrWhiteSpace(url) ? null : url),
                SizeBytes = ParseSize(sizeText),
                Seeders = ParseInt(Child("seeders") ?? Child("seeds")),
                Source = source,
            });
        }

        return results;
    }

    /// <summary>把 <c>1.2 GB</c> / <c>734003200</c> 之类的体积转成字节。</summary>
    internal static long? ParseSize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var raw = text.Trim();

        if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes))
            return bytes > 0 ? bytes : null;

        var match = SizePattern.Match(raw);
        if (!match.Success) return null;
        if (!double.TryParse(match.Groups["value"].Value, NumberStyles.Float,
                CultureInfo.InvariantCulture, out var value)) return null;

        var unit = match.Groups["unit"].Value.ToUpperInvariant();
        var multiplier = unit switch
        {
            "TB" => 1024d * 1024 * 1024 * 1024,
            "GB" => 1024d * 1024 * 1024,
            "MB" => 1024d * 1024,
            "KB" => 1024d,
            _ => 1d,
        };
        var result = (long)(value * multiplier);
        return result > 0 ? result : null;
    }

    /// <summary>从多个文本里找第一个磁力链接（大小写不敏感）。</summary>
    private static string? FirstMagnet(params string?[] texts)
    {
        foreach (var text in texts)
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            var match = MagnetPattern.Match(text);
            if (match.Success) return match.Value;
        }
        return null;
    }

    private static JsonElement? FindArray(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array) return root;
        if (root.ValueKind != JsonValueKind.Object) return null;

        foreach (var name in new[] { "items", "data", "results", "list" })
        {
            if (root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array)
                return value;
        }
        return null;
    }

    private static string? GetString(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (!element.TryGetProperty(name, out var value)) continue;
            if (value.ValueKind == JsonValueKind.String)
            {
                var text = value.GetString()?.Trim();
                if (!string.IsNullOrEmpty(text)) return text;
            }
            else if (value.ValueKind == JsonValueKind.Number)
            {
                return value.GetRawText();
            }
        }
        return null;
    }

    private static int? GetInt(JsonElement element, params string[] names)
    {
        var raw = GetString(element, names);
        return ParseInt(raw);
    }

    private static int? ParseInt(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            return value;
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            return (int)d;
        return null;
    }

    private static long? GetSize(JsonElement element)
    {
        foreach (var name in new[] { "size_bytes", "size", "length" })
        {
            if (!element.TryGetProperty(name, out var value)) continue;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
                return number > 0 ? number : null;
            if (value.ValueKind == JsonValueKind.String)
                return ParseSize(value.GetString());
        }
        return null;
    }
}
