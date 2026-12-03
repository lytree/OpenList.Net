using System.Net;
using OpenList.Media;

namespace OpenList.Tests;

/// <summary>
/// 媒体出站代理配置：解析、协议白名单、直连名单与「未配置时代不碰 handler」。
/// 只验证配置语义，不真的连代理。
/// </summary>
public class MediaProxyTests
{
    // ------------------------------------------------------------------
    // 解析：空值与关键字等同「不配置」
    // ------------------------------------------------------------------

    [Test]
    public async Task Parse_Empty_Or_Keyword_Disables_Proxy()
    {
        await Assert.That(MediaProxy.Parse(null).Enabled).IsFalse();
        await Assert.That(MediaProxy.Parse("   ").Enabled).IsFalse();
        await Assert.That(MediaProxy.Parse("none").Enabled).IsFalse();
        await Assert.That(MediaProxy.Parse("direct").Enabled).IsFalse();
        await Assert.That(MediaProxy.Parse("OFF").Enabled).IsFalse();

        // 关闭状态下 Resolve 也必须是 null：调用方据此决定不挂 handler。
        await Assert.That(MediaProxy.Parse("none").Resolve("javbus")).IsNull();
        await Assert.That(MediaProxy.Parse("none").Describe()).IsEqualTo("direct");
    }

    [Test]
    public async Task Parse_Keeps_Scheme_Host_Port_And_Drops_Trailing_Slash()
    {
        var proxy = MediaProxy.Parse("  http://127.0.0.1:7890/  ", " localhost, *.example.com ");

        await Assert.That(proxy.Enabled).IsTrue();
        await Assert.That(proxy.Url).IsEqualTo("http://127.0.0.1:7890");
        await Assert.That(proxy.Bypass).IsEqualTo("localhost, *.example.com");
        await Assert.That(proxy.Describe()).IsEqualTo("http://127.0.0.1:7890 (bypass: localhost, *.example.com)");
    }

    [Test]
    public async Task Parse_Accepts_Socks()
    {
        await Assert.That(MediaProxy.Parse("socks5://127.0.0.1:1080").Enabled).IsTrue();
        await Assert.That(MediaProxy.Parse("socks4://127.0.0.1:1080").Enabled).IsTrue();
        await Assert.That(MediaProxy.Parse("https://proxy.example.com:8443").Enabled).IsTrue();
    }

    [Test]
    public async Task Parse_Rejects_Missing_Scheme_And_Unsupported_Scheme()
    {
        // 少了协议头是最常见的填错方式：必须报错，而不是当成相对地址悄悄忽略。
        await Assert.That(() => MediaProxy.Parse("127.0.0.1:7890")).Throws<FormatException>();
        await Assert.That(() => MediaProxy.Parse("ftp://127.0.0.1:21")).Throws<FormatException>();
        await Assert.That(() => MediaProxy.Parse("http://")).Throws<FormatException>();
    }

    // ------------------------------------------------------------------
    // 逐源预留口：今天恒返回全局地址
    // ------------------------------------------------------------------

    [Test]
    public async Task Resolve_Returns_Global_For_Every_Source()
    {
        var proxy = MediaProxy.Parse("http://127.0.0.1:7890");

        // 逐源分流还没做，但调用点已经按「按来源取」写好：今天一律拿全局值。
        foreach (var source in new[] { "r18", "javbus", "javdb", "avsox", "custom" })
            await Assert.That(proxy.Resolve(source)).IsEqualTo("http://127.0.0.1:7890");
    }

    // ------------------------------------------------------------------
    // handler 与直连名单
    // ------------------------------------------------------------------

    [Test]
    public async Task Enabled_Proxy_Produces_Handler_That_Routes_And_Bypasses()
    {
        var proxy = MediaProxy.Parse("http://127.0.0.1:7890", "localhost,*.example.com");
        using var handler = (SocketsHttpHandler)proxy.CreatePrimaryHandler();

        await Assert.That(handler.UseProxy).IsTrue();
        await Assert.That(handler.Proxy).IsNotNull();

        var webProxy = handler.Proxy!;
        // 正常站点交给代理。
        await Assert.That(webProxy.GetProxy(new Uri("https://www.javbus.com/SSIS-001")))
            .IsEqualTo(new Uri("http://127.0.0.1:7890"));
        // 通配名单里的子域直连。
        await Assert.That(webProxy.IsBypassed(new Uri("https://api.example.com/x"))).IsTrue();
        await Assert.That(webProxy.IsBypassed(new Uri("http://example.com/x"))).IsTrue();
        // 同名后缀但不是同一域，不应被名单命中。
        await Assert.That(webProxy.IsBypassed(new Uri("https://notexample.com/x"))).IsFalse();
        // 回环始终直连（WebProxy 的既有行为）。
        await Assert.That(webProxy.IsBypassed(new Uri("http://localhost:5244/ping"))).IsTrue();
    }
}
