using OpenList.Media.Services;

namespace OpenList.Tests;

/// <summary>
/// 「找资源」的解析层：站点配置、JSON / RSS 响应与体积换算。
/// 这里不碰 HTTP —— 服务层的调度（并发、失败合并、去重排序）由端点冒烟覆盖。
/// </summary>
public class ResourceSearchParserTests
{
    [Test]
    public async Task ParseJson_Reads_Root_Array_And_Common_Field_Aliases()
    {
        const string body = """
            [
              {"name":"Example.2024.1080p","magnet_link":"magnet:?xt=urn:btih:AAA","size":"1.5 GB","seeds":"12"},
              {"title":"Other","url":"https://e.example/1","size_bytes":734003200,"seed":3}
            ]
            """;

        var results = ResourceSearchParser.ParseJson(body, "站点 A");

        await Assert.That(results.Count).IsEqualTo(2);
        await Assert.That(results[0].Title).IsEqualTo("Example.2024.1080p");
        await Assert.That(results[0].Magnet).IsEqualTo("magnet:?xt=urn:btih:AAA");
        await Assert.That(results[0].SizeBytes).IsEqualTo(1610612736L);
        await Assert.That(results[0].Seeders).IsEqualTo(12);
        await Assert.That(results[0].Source).IsEqualTo("站点 A");
        await Assert.That(results[1].DownloadUrl).IsEqualTo("https://e.example/1");
        await Assert.That(results[1].Seeders).IsEqualTo(3);
    }

    [Test]
    public async Task ParseJson_Accepts_Wrapped_Arrays_And_Description_Magnet()
    {
        const string body = """
            {"data":[{"title":"Wrapped","description":"download: magnet:?xt=urn:btih:BBB&dn=x","size":"700 MB"}]}
            """;

        var results = ResourceSearchParser.ParseJson(body, "B");

        await Assert.That(results.Count).IsEqualTo(1);
        await Assert.That(results[0].Magnet).IsEqualTo("magnet:?xt=urn:btih:BBB&dn=x");
        await Assert.That(results[0].SizeBytes).IsEqualTo(734003200L);
    }

    [Test]
    public async Task ParseRss_Reads_Items_And_Magnet_From_Description()
    {
        const string body = """
            <?xml version="1.0"?>
            <rss><channel>
              <item>
                <title>RSS.Example</title>
                <link>https://e.example/detail/1</link>
                <description><![CDATA[<a href="magnet:?xt=urn:btih:CCC">magnet</a>]]></description>
                <size>2 GB</size>
                <seeders>9</seeders>
              </item>
            </channel></rss>
            """;

        var results = ResourceSearchParser.ParseRss(body, "C");

        await Assert.That(results.Count).IsEqualTo(1);
        await Assert.That(results[0].Title).IsEqualTo("RSS.Example");
        await Assert.That(results[0].Magnet).IsEqualTo("magnet:?xt=urn:btih:CCC");
        await Assert.That(results[0].Url).IsEqualTo("https://e.example/detail/1");
        await Assert.That(results[0].SizeBytes).IsEqualTo(2147483648L);
        await Assert.That(results[0].Seeders).IsEqualTo(9);
    }

    [Test]
    public async Task ParseSites_Skips_Invalid_And_Infers_Rss_From_Extension()
    {
        const string json = """
            [
              {"name":"A","url":"https://a.example/search?q={query}","format":"json"},
              {"name":"R","url":"https://r.example/feed.xml"},
              {"name":"bad","url":"ftp://x.example/search"},
              {"name":"","url":"not-a-url"}
            ]
            """;

        var sites = ResourceSearchParser.ParseSites(json);

        await Assert.That(sites.Count).IsEqualTo(2);
        await Assert.That(sites[0].Name).IsEqualTo("A");
        await Assert.That(sites[0].Format).IsEqualTo("json");
        await Assert.That(sites[1].Format).IsEqualTo("rss");
        await Assert.That(ResourceSearchParser.ParseSites("not json").Count).IsEqualTo(0);
    }

    [Test]
    public async Task ParseSize_Handles_Units_And_Plain_Bytes()
    {
        await Assert.That(ResourceSearchParser.ParseSize("1024")).IsEqualTo(1024L);
        await Assert.That(ResourceSearchParser.ParseSize("1 KB")).IsEqualTo(1024L);
        await Assert.That(ResourceSearchParser.ParseSize("1.5 GB")).IsEqualTo(1610612736L);
        await Assert.That(ResourceSearchParser.ParseSize("2 TB")).IsEqualTo(2199023255552L);
        await Assert.That(ResourceSearchParser.ParseSize("unknown")).IsNull();
    }
}
