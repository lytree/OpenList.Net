using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;

namespace OpenList.Media.Services;

/// <summary>订阅源里的一条原始条目（抓取与解析结果，不含去重 / 匹配判定）。</summary>
public sealed record RssFeedItem(
    string? Guid,
    string? Link,
    string Title,
    string? EnclosureUrl,
    DateTimeOffset? PublishedAt,
    long? EnclosureLength);

/// <summary>一次抓取解析后的订阅文档。</summary>
public sealed record RssFetchResult(string? Title, IReadOnlyList<RssFeedItem> Items);

/// <summary>订阅源抓取器抽象（测试用替身直接返回固定条目）。</summary>
public interface IRssFeedFetcher
{
    /// <summary>抓取并解析订阅源；限制超时、响应大小与重定向次数，逐跳校验目标地址。</summary>
    Task<RssFetchResult> FetchAsync(string url, CancellationToken ct = default);
}

/// <summary>主机名解析抽象（用于逐跳校验目的地址，测试可注入固定公网 IP）。</summary>
public interface IRssHostResolver
{
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct = default);
}

/// <summary>默认使用系统 DNS 解析。</summary>
public sealed class SystemRssHostResolver : IRssHostResolver
{
    /// <inheritdoc />
    public async Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct = default)
        => await Dns.GetHostAddressesAsync(host, ct);
}

/// <summary>订阅地址被安全规则拒绝（内网 / 本机 / 非法协议 / 无法解析）。</summary>
public sealed class RssUrlBlockedException : Exception
{
    public RssUrlBlockedException(string message) : base(message) { }
}

/// <summary>
/// 订阅地址安全校验：只允许 http / https，拒绝本机、内网、链路本地、多播等目的地址。
/// 每次重定向后的跳转地址都要重新校验（见 <see cref="RssFeedFetcher"/>）。
/// </summary>
public static class RssUrlGuard
{
    /// <summary>仅做语法 / 字面量检查（新建 / 更新订阅时用，不出网）。</summary>
    public static bool TryValidateSyntax(string? url, out Uri? uri, out string error)
    {
        uri = null;
        error = string.Empty;
        var raw = (url ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            error = "feed url is required";
            return false;
        }
        if (raw.Length > 1024)
        {
            error = "feed url is too long";
            return false;
        }
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var parsed))
        {
            error = "feed url must be an absolute http(s) url";
            return false;
        }
        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
        {
            error = "feed url must use http or https";
            return false;
        }
        if (string.IsNullOrWhiteSpace(parsed.Host))
        {
            error = "feed url has no host";
            return false;
        }
        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            error = "feed url must not contain credentials";
            return false;
        }
        if (IsBlockedHostName(parsed.Host))
        {
            error = "feed url targets a local or internal host";
            return false;
        }
        if (IPAddress.TryParse(parsed.Host.Trim('[', ']'), out var literal) && IsBlockedAddress(literal))
        {
            error = "feed url targets a local or private address";
            return false;
        }
        uri = parsed;
        return true;
    }

    /// <summary>
    /// 完整校验：语法 + 主机名校验 + DNS 解析后的全部地址都必须为公网地址。
    /// 解析失败或任一地址被拒绝均抛出 <see cref="RssUrlBlockedException"/>。
    /// </summary>
    public static async Task ValidateAsync(Uri uri, IRssHostResolver resolver, CancellationToken ct = default)
    {
        if (!TryValidateSyntax(uri.AbsoluteUri, out var parsed, out var error) || parsed is null)
            throw new RssUrlBlockedException(error);
        if (IPAddress.TryParse(parsed.Host.Trim('[', ']'), out var literal))
        {
            if (IsBlockedAddress(literal))
                throw new RssUrlBlockedException("feed url targets a local or private address");
            return;
        }

        IPAddress[] addresses;
        try
        {
            addresses = await resolver.ResolveAsync(parsed.Host, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new RssUrlBlockedException("feed host could not be resolved");
        }
        if (addresses.Length == 0)
            throw new RssUrlBlockedException("feed host could not be resolved");
        foreach (var address in addresses)
        {
            if (IsBlockedAddress(address))
                throw new RssUrlBlockedException("feed host resolves to a local or private address");
        }
    }

    /// <summary>主机名字面量黑名单（localhost / .local / .internal 等）。</summary>
    public static bool IsBlockedHostName(string? host)
    {
        var h = (host ?? string.Empty).Trim().TrimEnd('.').ToLowerInvariant();
        if (h.Length == 0) return true;
        if (h == "localhost") return true;
        return h.EndsWith(".localhost", StringComparison.Ordinal)
               || h.EndsWith(".local", StringComparison.Ordinal)
               || h.EndsWith(".internal", StringComparison.Ordinal)
               || h.EndsWith(".home.arpa", StringComparison.Ordinal)
               || h == "local" || h == "internal";
    }

    /// <summary>判断一个 IP 是否属于本机、内网、链路本地、保留或组播地址。</summary>
    public static bool IsBlockedAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 0                                  // 0.0.0.0/8
                   || b[0] == 10                              // 10.0.0.0/8
                   || (b[0] == 100 && b[1] is >= 64 and <= 127) // 100.64.0.0/10 CGNAT
                   || b[0] == 127                             // 127.0.0.0/8 loopback
                   || (b[0] == 169 && b[1] == 254)            // 169.254.0.0/16 link-local
                   || (b[0] == 172 && b[1] is >= 16 and <= 31) // 172.16.0.0/12
                   || (b[0] == 192 && b[1] == 168)            // 192.168.0.0/16
                   || (b[0] == 192 && b[1] == 0 && b[2] == 0) // 192.0.0.0/24
                   || (b[0] == 192 && b[1] == 0 && b[2] == 2) // 192.0.2.0/24 TEST-NET-1
                   || (b[0] == 198 && b[1] is 18 or 19)       // 198.18.0.0/15 benchmark
                   || (b[0] == 198 && b[1] == 51 && b[2] == 100) // 198.51.100.0/24 TEST-NET-2
                   || (b[0] == 203 && b[1] == 0 && b[2] == 113) // 203.0.113.0/24 TEST-NET-3
                   || b[0] >= 224;                            // 224.0.0.0/4 multicast + 240/4 reserved
        }

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            if (address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.IPv6Loopback)) return true;
            var b = address.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return true;                       // fc00::/7 unique local
            if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return true;       // fe80::/10 link-local
            if (b[0] == 0xFF) return true;                                // ff00::/8 multicast
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8) return true; // 2001:db8::/32
            return false;
        }
        return true;
    }
}

/// <summary>
/// 订阅地址脱敏：保留 scheme、主机与路径，隐藏查询串、用户信息与疑似令牌路径段。
/// 写入日志与 LastError 前必须经过这里，避免订阅密钥落盘 / 入日志。
/// </summary>
public static class RssUrlMasker
{
    private static readonly Regex TokenSegment = new(@"^[A-Za-z0-9_\-]{16,}$", RegexOptions.Compiled);

    /// <summary>返回脱敏后的地址。</summary>
    public static string Mask(string? url)
    {
        var raw = (url ?? string.Empty).Trim();
        if (raw.Length == 0) return string.Empty;
        if (raw.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase)) return "magnet:?***";
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)) return "***";

        var builder = new StringBuilder();
        builder.Append(uri.Scheme).Append("://").Append(uri.Host);
        if (!uri.IsDefaultPort) builder.Append(':').Append(uri.Port);

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.None);
        for (var i = 0; i < segments.Length; i++)
        {
            if (i > 0) builder.Append('/');
            var segment = segments[i];
            builder.Append(TokenSegment.IsMatch(segment) ? "***" : segment);
        }
        if (!string.IsNullOrEmpty(uri.Query)) builder.Append("?***");
        if (!string.IsNullOrEmpty(uri.Fragment)) builder.Append("#***");
        return builder.ToString();
    }

    /// <summary>替换消息中出现的原始地址与查询串，并截断到最大长度。</summary>
    public static string SanitizeMessage(string? message, string? rawUrl, int maxLength = 500)
    {
        var text = message ?? string.Empty;
        var raw = (rawUrl ?? string.Empty).Trim();
        if (raw.Length > 0)
        {
            text = text.Replace(raw, Mask(raw), StringComparison.OrdinalIgnoreCase);
            if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.Query.Length > 1)
                text = text.Replace(uri.Query, "?***", StringComparison.OrdinalIgnoreCase);
        }
        if (text.Length > maxLength) text = text[..maxLength];
        return text;
    }
}

/// <summary>RSS 2.0 / Atom / RDF 订阅解析（禁用 DTD 与 XML 外部实体）。</summary>
public static class RssFeedParser
{
    /// <summary>解析上限：单文档字符数（与响应字节上限配套，防止解析炸弹）。</summary>
    public const long MaxCharactersInDocument = 5_000_000;

    private static readonly Regex HtmlTag = new("<[^>]+>", RegexOptions.Compiled);

    /// <summary>安全解析订阅 XML；DTD 一律禁止（<c>DtdProcessing.Prohibit</c>，解析器为 null）。</summary>
    public static RssFetchResult Parse(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) throw new InvalidOperationException("feed body is empty");

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxCharactersInDocument,
            IgnoreComments = true,
            IgnoreWhitespace = true,
            IgnoreProcessingInstructions = true,
        };
        XDocument doc;
        using (var reader = XmlReader.Create(new StringReader(xml), settings))
        {
            doc = XDocument.Load(reader, LoadOptions.None);
        }

        var root = doc.Root ?? throw new InvalidOperationException("feed xml has no root element");
        var rootName = root.Name.LocalName;

        if (string.Equals(rootName, "rss", StringComparison.OrdinalIgnoreCase))
        {
            var channel = Child(root, "channel");
            if (channel is null) throw new InvalidOperationException("rss feed has no channel");
            var title = CleanTitle(ChildValue(channel, "title"));
            var items = Children(channel, "item").Select(ParseRssItem).Where(i => i is not null).Select(i => i!).ToList();
            return new RssFetchResult(title, items);
        }

        if (string.Equals(rootName, "feed", StringComparison.OrdinalIgnoreCase))
        {
            var title = CleanTitle(ChildValue(root, "title"));
            var items = Children(root, "entry").Select(ParseAtomEntry).Where(i => i is not null).Select(i => i!).ToList();
            return new RssFetchResult(title, items);
        }

        if (string.Equals(rootName, "RDF", StringComparison.OrdinalIgnoreCase))
        {
            var channel = Child(root, "channel");
            var title = CleanTitle(ChildValue(channel, "title"));
            var items = Children(root, "item").Select(ParseRssItem).Where(i => i is not null).Select(i => i!).ToList();
            return new RssFetchResult(title, items);
        }

        throw new InvalidOperationException("unsupported feed format (expected RSS, Atom or RDF)");
    }

    private static RssFeedItem? ParseRssItem(XElement item)
    {
        var title = CleanTitle(ChildValue(item, "title"));
        var guid = TrimOrNull(ChildValue(item, "guid"));
        var link = TrimOrNull(ChildValue(item, "link"));
        var enclosure = Child(item, "enclosure");
        var enclosureUrl = TrimOrNull(enclosure?.Attribute("url")?.Value);
        var lengthRaw = TrimOrNull(enclosure?.Attribute("length")?.Value);
        long? length = long.TryParse(lengthRaw, out var l) && l > 0 ? l : null;
        var published = ParseDate(ChildValue(item, "pubDate") ?? ChildValue(item, "date") ?? ChildValue(item, "published"));
        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(link) && string.IsNullOrWhiteSpace(enclosureUrl))
            return null;
        return new RssFeedItem(guid, link ?? enclosureUrl, title ?? link ?? enclosureUrl ?? string.Empty, enclosureUrl, published, length);
    }

    private static RssFeedItem? ParseAtomEntry(XElement entry)
    {
        var title = CleanTitle(ChildValue(entry, "title"));
        var guid = TrimOrNull(ChildValue(entry, "id"));
        string? link = null;
        string? enclosure = null;
        long? length = null;
        foreach (var candidate in Children(entry, "link"))
        {
            var rel = (candidate.Attribute("rel")?.Value ?? "alternate").Trim().ToLowerInvariant();
            var href = TrimOrNull(candidate.Attribute("href")?.Value);
            if (href is null) continue;
            var lengthRaw = TrimOrNull(candidate.Attribute("length")?.Value);
            if (rel == "enclosure")
            {
                enclosure = href;
                if (long.TryParse(lengthRaw, out var l) && l > 0) length = l;
            }
            else if (rel == "alternate" && link is null)
            {
                link = href;
            }
        }
        link ??= enclosure;
        var published = ParseDate(ChildValue(entry, "published") ?? ChildValue(entry, "updated"));
        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(link) && string.IsNullOrWhiteSpace(enclosure))
            return null;
        return new RssFeedItem(guid, link, title ?? link ?? enclosure ?? string.Empty, enclosure, published, length);
    }

    private static XElement? Child(XElement? parent, string localName)
        => parent?.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<XElement> Children(XElement? parent, string localName)
        => parent?.Elements().Where(e => string.Equals(e.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase)) ?? [];

    private static string? ChildValue(XElement? parent, string localName)
        => Child(parent, localName)?.Value;

    private static string? TrimOrNull(string? value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    private static string? CleanTitle(string? raw)
    {
        var text = (raw ?? string.Empty).Trim();
        if (text.Length == 0) return null;
        if (text.Contains('<')) text = HtmlTag.Replace(text, " ");
        text = WebUtility.HtmlDecode(text);
        text = Regex.Replace(text, @"\s+", " ").Trim();
        return text.Length == 0 ? null : (text.Length > 500 ? text[..500] : text);
    }

    private static DateTimeOffset? ParseDate(string? raw)
    {
        var text = TrimOrNull(raw);
        if (text is null) return null;
        if (DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AllowWhiteSpaces, out var parsed))
            return parsed;
        return null;
    }
}

/// <summary>
/// 订阅源抓取实现：手动跟随重定向（每一跳都调用 <see cref="RssUrlGuard.ValidateAsync"/>），
/// 限制重定向次数（5）、响应大小（5 MB）与整体超时（20 秒），解析时禁用 DTD / 外部实体。
/// </summary>
public sealed class RssFeedFetcher : IRssFeedFetcher
{
    /// <summary>最大重定向跳数。</summary>
    public const int MaxRedirects = 5;
    /// <summary>响应体最大字节数。</summary>
    public const long MaxResponseBytes = 5 * 1024 * 1024;
    /// <summary>单次抓取整体超时。</summary>
    public static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(20);

    private readonly IHttpClientFactory _httpFactory;
    private readonly IRssHostResolver _resolver;
    private readonly ILogger<RssFeedFetcher>? _logger;

    /// <summary>创建抓取器。</summary>
    public RssFeedFetcher(
        IHttpClientFactory httpFactory,
        IRssHostResolver? resolver = null,
        ILogger<RssFeedFetcher>? logger = null)
    {
        _httpFactory = httpFactory;
        _resolver = resolver ?? new SystemRssHostResolver();
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<RssFetchResult> FetchAsync(string url, CancellationToken ct = default)
    {
        if (!RssUrlGuard.TryValidateSyntax(url, out var current, out var error) || current is null)
            throw new RssUrlBlockedException(error);

        var masked = RssUrlMasker.Mask(url);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(FetchTimeout);
        var token = timeout.Token;

        try
        {
            var client = _httpFactory.CreateClient("rss");
            for (var hop = 0; hop <= MaxRedirects; hop++)
            {
                await RssUrlGuard.ValidateAsync(current, _resolver, token);
                _logger?.LogDebug("fetch rss feed {Url} (hop {Hop})", RssUrlMasker.Mask(current.AbsoluteUri), hop);

                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                request.Headers.TryAddWithoutValidation("Accept", "application/rss+xml, application/atom+xml, application/xml, text/xml, */*");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);

                var status = (int)response.StatusCode;
                if (status is 301 or 302 or 303 or 307 or 308)
                {
                    var location = response.Headers.Location?.ToString();
                    if (string.IsNullOrWhiteSpace(location))
                        throw new InvalidOperationException($"feed redirect ({status}) has no location");
                    if (hop == MaxRedirects)
                        throw new InvalidOperationException($"too many redirects (max {MaxRedirects})");
                    if (!Uri.TryCreate(current, location, out var next))
                        throw new InvalidOperationException("feed redirect location is invalid");
                    current = next;
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                    throw new InvalidOperationException($"feed returned HTTP {status}");

                if (response.Content.Headers.ContentLength is long declared && declared > MaxResponseBytes)
                    throw new InvalidOperationException($"feed response exceeds {MaxResponseBytes} bytes");

                var bytes = await ReadLimitedAsync(response.Content, MaxResponseBytes, token);
                var text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
                var result = RssFeedParser.Parse(text);
                _logger?.LogInformation("rss feed {Url} fetched: {Count} items", masked, result.Items.Count);
                return result;
            }
            throw new InvalidOperationException($"too many redirects (max {MaxRedirects})");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"feed fetch timed out after {FetchTimeout.TotalSeconds:0}s");
        }
        catch (RssUrlBlockedException)
        {
            throw;
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (XmlException ex)
        {
            throw new InvalidOperationException("invalid feed xml: " + ex.Message);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("feed request failed: " + RssUrlMasker.SanitizeMessage(ex.Message, current.AbsoluteUri, 300));
        }
    }

    private static async Task<byte[]> ReadLimitedAsync(HttpContent content, long limit, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        long total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(), ct);
            if (read == 0) break;
            total += read;
            if (total > limit)
                throw new InvalidOperationException($"feed response exceeds {limit} bytes");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}
