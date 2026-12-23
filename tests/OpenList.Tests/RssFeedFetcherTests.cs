using System.Net;
using System.Text;
using OpenList.Media.Services;

namespace OpenList.Tests;

/// <summary>
/// 0.9.4 RSS 抓取安全：RSS / Atom / RDF 解析、DTD 与外部实体禁用、地址脱敏、
/// 私网 / 本机地址拒绝、重定向逐跳校验、重定向次数与响应大小上限。
/// </summary>
public sealed class RssFeedFetcherTests
{
    private const string RssXml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <rss version="2.0">
          <channel>
            <title>Demo Feed</title>
            <item>
              <title>Show.Name.S01E02.1080p.WEB-DL</title>
              <link>https://tracker.example/details.php?id=42&amp;utm_source=rss</link>
              <guid isPermaLink="false">entry-1</guid>
              <pubDate>Mon, 22 Dec 2025 10:00:00 GMT</pubDate>
              <enclosure url="https://cdn.example/Show.Name.S01E02.1080p.WEB-DL.mkv" length="123456" type="video/x-matroska" />
            </item>
            <item>
              <title>Movie.2024.2160p</title>
              <link>https://tracker.example/details.php?id=43</link>
              <enclosure url="https://cdn.example/Movie.2024.2160p.mkv" length="999" type="video/x-matroska" />
            </item>
          </channel>
        </rss>
        """;

    private const string AtomXml = """
        <?xml version="1.0" encoding="utf-8"?>
        <feed xmlns="http://www.w3.org/2005/Atom">
          <title>Atom Demo</title>
          <entry>
            <id>urn:entry:1</id>
            <title>Show.S02E01.720p</title>
            <link rel="alternate" href="https://example.org/post/1" />
            <link rel="enclosure" href="https://example.org/files/Show.S02E01.720p.mkv" length="555" />
            <published>2025-12-22T12:00:00Z</published>
          </entry>
        </feed>
        """;

    [Test]
    public async Task Parser_Reads_Rss_Atom_And_Rdf()
    {
        var rss = RssFeedParser.Parse(RssXml);
        await Assert.That(rss.Title).IsEqualTo("Demo Feed");
        await Assert.That(rss.Items.Count).IsEqualTo(2);
        await Assert.That(rss.Items[0].Guid).IsEqualTo("entry-1");
        await Assert.That(rss.Items[0].EnclosureUrl).IsEqualTo("https://cdn.example/Show.Name.S01E02.1080p.WEB-DL.mkv");
        await Assert.That(rss.Items[0].EnclosureLength).IsEqualTo(123456L);
        await Assert.That(rss.Items[0].PublishedAt).IsEqualTo(new DateTimeOffset(2025, 12, 22, 10, 0, 0, TimeSpan.Zero));
        await Assert.That(rss.Items[1].Guid is null).IsTrue();

        var atom = RssFeedParser.Parse(AtomXml);
        await Assert.That(atom.Title).IsEqualTo("Atom Demo");
        await Assert.That(atom.Items.Count).IsEqualTo(1);
        await Assert.That(atom.Items[0].Guid).IsEqualTo("urn:entry:1");
        await Assert.That(atom.Items[0].Link).IsEqualTo("https://example.org/post/1");
        await Assert.That(atom.Items[0].EnclosureUrl).IsEqualTo("https://example.org/files/Show.S02E01.720p.mkv");
        await Assert.That(atom.Items[0].EnclosureLength).IsEqualTo(555L);
    }

    [Test]
    public async Task Parser_Rejects_Dtd_And_External_Entities()
    {
        var xxe = """
            <?xml version="1.0"?>
            <!DOCTYPE rss [<!ENTITY xxe SYSTEM "file:///etc/passwd">]>
            <rss version="2.0"><channel><item><title>&xxe;</title><link>https://example.org/1</link></item></channel></rss>
            """;
        await Assert.That(() => RssFeedParser.Parse(xxe)).Throws<System.Xml.XmlException>();
    }

    [Test]
    public async Task Url_Guard_Blocks_Local_And_Private_Targets()
    {
        await Assert.That(RssUrlGuard.IsBlockedAddress(IPAddress.Parse("127.0.0.1"))).IsTrue();
        await Assert.That(RssUrlGuard.IsBlockedAddress(IPAddress.Parse("10.1.2.3"))).IsTrue();
        await Assert.That(RssUrlGuard.IsBlockedAddress(IPAddress.Parse("172.16.5.5"))).IsTrue();
        await Assert.That(RssUrlGuard.IsBlockedAddress(IPAddress.Parse("192.168.1.10"))).IsTrue();
        await Assert.That(RssUrlGuard.IsBlockedAddress(IPAddress.Parse("169.254.169.254"))).IsTrue();
        await Assert.That(RssUrlGuard.IsBlockedAddress(IPAddress.Parse("100.64.0.1"))).IsTrue();
        await Assert.That(RssUrlGuard.IsBlockedAddress(IPAddress.IPv6Loopback)).IsTrue();
        await Assert.That(RssUrlGuard.IsBlockedAddress(IPAddress.Parse("fc00::1"))).IsTrue();
        await Assert.That(RssUrlGuard.IsBlockedAddress(IPAddress.Parse("fe80::1"))).IsTrue();
        await Assert.That(RssUrlGuard.IsBlockedAddress(IPAddress.Parse("::ffff:127.0.0.1"))).IsTrue();
        await Assert.That(RssUrlGuard.IsBlockedAddress(IPAddress.Parse("93.184.216.34"))).IsFalse();

        await Assert.That(RssUrlGuard.TryValidateSyntax("http://127.0.0.1/rss", out _, out _)).IsFalse();
        await Assert.That(RssUrlGuard.TryValidateSyntax("http://localhost/rss", out _, out _)).IsFalse();
        await Assert.That(RssUrlGuard.TryValidateSyntax("http://[::1]/rss", out _, out _)).IsFalse();
        await Assert.That(RssUrlGuard.TryValidateSyntax("file:///etc/passwd", out _, out _)).IsFalse();
        await Assert.That(RssUrlGuard.TryValidateSyntax("https://user:pass@example.org/rss", out _, out _)).IsFalse();
        await Assert.That(RssUrlGuard.TryValidateSyntax("https://feeds.example/rss?passkey=secret", out var okUri, out _)).IsTrue();
        await Assert.That(okUri).IsNotNull();

        // DNS 解析到内网同样拒绝（逐跳校验的基础）。
        await Assert.That(async () => await RssUrlGuard.ValidateAsync(
                new Uri("https://rebind.example/rss"), new FixedResolver(IPAddress.Parse("10.0.0.8"))))
            .Throws<RssUrlBlockedException>();
    }

    [Test]
    public async Task Masker_Hides_Query_And_Token_Segments()
    {
        await Assert.That(RssUrlMasker.Mask("https://feeds.example/rss?passkey=SECRET&user=abc"))
            .IsEqualTo("https://feeds.example/rss?***");
        await Assert.That(RssUrlMasker.Mask("https://feeds.example/api/ABCDEFGHIJKLMNOPQRSTUV123/rss"))
            .IsEqualTo("https://feeds.example/api/***/rss");
        await Assert.That(RssUrlMasker.Mask("magnet:?xt=urn:btih:ABC")).IsEqualTo("magnet:?***");
        var msg = RssUrlMasker.SanitizeMessage(
            "request failed for https://feeds.example/rss?passkey=SECRET", "https://feeds.example/rss?passkey=SECRET");
        await Assert.That(msg.Contains("SECRET")).IsFalse();
        await Assert.That(msg.Contains("?***")).IsTrue();
    }

    [Test]
    public async Task Fetcher_Follows_Valid_Redirect_And_Rejects_Private_Redirect_Hop()
    {
        var publicResolver = new FixedResolver(IPAddress.Parse("93.184.216.34"));
        var handler = new StubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/rss")
                return Redirect("https://feed.example/v2/rss");
            if (path == "/v2/rss")
                return Xml(RssXml);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var fetcher = new RssFeedFetcher(new StubHttpClientFactory(handler), publicResolver);
        var result = await fetcher.FetchAsync("https://feed.example/rss?key=SECRET");
        await Assert.That(result.Items.Count).IsEqualTo(2);
        await Assert.That(handler.Requested.Count).IsEqualTo(2);

        var bad = new StubHandler(req => Redirect("http://127.0.0.1/internal.xml"));
        var blockedFetcher = new RssFeedFetcher(new StubHttpClientFactory(bad), publicResolver);
        await Assert.That(async () => await blockedFetcher.FetchAsync("https://feed.example/rss"))
            .Throws<RssUrlBlockedException>();

        await Assert.That(async () => await new RssFeedFetcher(new StubHttpClientFactory(bad), publicResolver)
                .FetchAsync("http://192.168.1.5/rss"))
            .Throws<RssUrlBlockedException>();
    }

    [Test]
    public async Task Fetcher_Enforces_Redirect_Limit_And_Size_Limit_And_Rejects_Dtd()
    {
        var resolver = new FixedResolver(IPAddress.Parse("93.184.216.34"));
        var loop = new StubHandler(req => Redirect("https://feed.example/next"));
        await Assert.That(async () => await new RssFeedFetcher(new StubHttpClientFactory(loop), resolver)
                .FetchAsync("https://feed.example/rss"))
            .Throws<InvalidOperationException>();

        var huge = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[RssFeedFetcher.MaxResponseBytes + 1]),
        });
        await Assert.That(async () => await new RssFeedFetcher(new StubHttpClientFactory(huge), resolver)
                .FetchAsync("https://feed.example/rss"))
            .Throws<InvalidOperationException>();

        var dtd = new StubHandler(_ => Xml("""
            <?xml version="1.0"?>
            <!DOCTYPE rss [<!ENTITY xxe SYSTEM "file:///etc/passwd">]>
            <rss version="2.0"><channel><item><title>&xxe;</title></item></channel></rss>
            """));
        await Assert.That(async () => await new RssFeedFetcher(new StubHttpClientFactory(dtd), resolver)
                .FetchAsync("https://feed.example/rss"))
            .Throws<InvalidOperationException>();
    }

    // ------------------------------------------------------------------

    private static HttpResponseMessage Redirect(string location)
    {
        var resp = new HttpResponseMessage(HttpStatusCode.Found);
        resp.Headers.Location = new Uri(location);
        return resp;
    }

    private static HttpResponseMessage Xml(string xml)
        => new(HttpStatusCode.OK) { Content = new StringContent(xml, Encoding.UTF8, "application/xml") };

    private sealed class FixedResolver(IPAddress address) : IRssHostResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct = default)
            => Task.FromResult(new[] { address });
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Requested { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requested.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(respond(request));
        }
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
