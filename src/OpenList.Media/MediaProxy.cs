using System.Net;
using System.Text.RegularExpressions;

namespace OpenList.Media;

/// <summary>
/// 媒体域的出站代理：刮削（番号站 / TMDB）、封面转存、字幕、找资源共用一份。
/// <para>
/// <b>为什么是进程级参数而不是数据库设置。</b>代理属于「这台机器怎么出网」，
/// 与库、条目、用户无关；放在 <c>appsettings.json</c> / <c>OpenList__Proxy</c> 环境变量 /
/// 命令行 <c>--proxy</c> 里，谁能读到配置谁就能决定，且改完重启即生效，
/// 不需要在数据库里为「换了个梯子」写迁移。桌面端（<c>OpenList.Desktop</c>）正是把
/// 设置页里的值拼成 <c>--proxy</c> 传给核心子进程的。
/// </para>
/// <para>
/// <b>预留逐源。</b>今天所有来源共用一个地址（<see cref="Resolve"/> 恒返回全局值）。
/// 将来若要「r18 直连、JavDB 走另一条线」，只需让 <see cref="Parse"/> 多读一张
/// 「来源 → 地址」表，再给每个来源注册各自命名的 HttpClient —— <see cref="Resolve"/>
/// 的签名已经按「按来源取」留好了，调用点不用改。
/// </para>
/// </summary>
public sealed class MediaProxy
{
    /// <summary>未配置代理（直连 / 沿用系统默认代理）。</summary>
    public static MediaProxy Disabled { get; } = new(null, null);

    /// <summary><see cref="System.Net.Http.SocketsHttpHandler"/> 支持的代理协议。</summary>
    private static readonly string[] SupportedSchemes = ["http", "https", "socks4", "socks4a", "socks5"];

    private MediaProxy(string? url, string? bypass)
    {
        Url = url;
        Bypass = string.IsNullOrWhiteSpace(bypass) ? null : bypass.Trim();
    }

    /// <summary>代理地址（已规范化，形如 <c>http://127.0.0.1:7890</c>）；null 表示不配置。</summary>
    public string? Url { get; }

    /// <summary>直连名单原始串（逗号/分号/空格分隔），可为空。</summary>
    public string? Bypass { get; }

    /// <summary>是否配置了代理。false 时媒体域完全不碰代理设置，行为与引入本类型之前一致。</summary>
    public bool Enabled => Url is not null;

    /// <summary>
    /// 解析一份代理配置。<paramref name="url"/> 为空、<c>none</c>、<c>direct</c>、<c>off</c>
    /// 均视为「不配置」。
    /// </summary>
    /// <exception cref="FormatException">
    /// 地址不是绝对 URI、或协议不在 http / https / socks4 / socks4a / socks5 之内。
    /// 由宿主转成启动期错误 —— 配错代理就启动失败，好过悄悄直连然后刮不到东西。
    /// </exception>
    public static MediaProxy Parse(string? url, string? bypass = null)
    {
        var trimmed = url?.Trim();
        if (string.IsNullOrEmpty(trimmed)
            || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("direct", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("off", StringComparison.OrdinalIgnoreCase))
            return Disabled;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            throw new FormatException(
                $"'{trimmed}' is not an absolute proxy URL (expected e.g. http://127.0.0.1:7890).");

        if (!SupportedSchemes.Contains(uri.Scheme, StringComparer.OrdinalIgnoreCase))
            throw new FormatException(
                $"Unsupported proxy scheme '{uri.Scheme}' (expected http, https, socks4 or socks5).");

        if (string.IsNullOrEmpty(uri.Host))
            throw new FormatException($"Proxy URL '{trimmed}' has no host.");

        // 去掉尾部斜杠：WebProxy 只关心 scheme://host:port，留着会让日志读起来别扭。
        return new MediaProxy(uri.GetLeftPart(UriPartial.Authority), bypass);
    }

    /// <summary>
    /// 某个来源该走哪个代理（逐源预留口）。今天一律返回全局地址；
    /// 未配置代理时返回 null，调用方据此决定是否配置 handler。
    /// </summary>
    public string? Resolve(string? source) => Url;

    /// <summary>一行日志用的描述。</summary>
    public string Describe() => Enabled
        ? Bypass is null ? Url! : $"{Url} (bypass: {Bypass})"
        : "direct";

    /// <summary>
    /// 造一个带代理的 <see cref="SocketsHttpHandler"/>。仅当 <see cref="Enabled"/> 时由
    /// <c>MediaModule</c> 挂到命名客户端上；未配置代理时保持框架默认 handler，
    /// 这样系统代理 / <c>HTTPS_PROXY</c> 环境变量的既有行为不受影响。
    /// </summary>
    internal HttpMessageHandler CreatePrimaryHandler()
    {
        var handler = new SocketsHttpHandler
        {
            // 字幕站与 TMDB 会回 gzip/br，自动解压省去逐处处理。
            AutomaticDecompression = DecompressionMethods.All,
            // 与番号链的 12s/20s 预算配套：死代理快速失败，而不是耗到整体超时。
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };

        if (Url is not null)
        {
            handler.UseProxy = true;
            handler.Proxy = new WebProxy(new Uri(Url), BypassOnLocal: true, BuildBypassList());
        }

        return handler;
    }

    /// <summary>
    /// 直连名单 → <see cref="WebProxy.BypassList"/> 需要的正则数组。
    /// 支持 <c>localhost</c> / <c>example.com</c> / <c>*.example.com</c> / <c>.example.com</c>
    /// （后两者连同子域一起直连）。
    /// </summary>
    private string[] BuildBypassList()
    {
        if (Bypass is null) return [];

        var list = new List<string>();
        foreach (var entry in Bypass.Split([',', ';', ' '],
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // 允许直接贴完整 URL，只取主机部分参与匹配。
            var host = entry;
            if (host.Contains("://", StringComparison.Ordinal)
                && Uri.TryCreate(host, UriKind.Absolute, out var parsed))
                host = parsed.Authority;

            // *.example.com / .example.com：本域与所有子域都直连。
            var prefix = "";
            if (host.StartsWith("*.", StringComparison.Ordinal)) { prefix = @"(?:[^/]+\.)?"; host = host[2..]; }
            else if (host.StartsWith('.')) { prefix = @"(?:[^/]+\.)?"; host = host[1..]; }

            if (host.Length == 0) continue;

            var pattern = Regex.Escape(host).Replace("\\*", ".*");
            // 同时对「纯主机名」与「完整 URL」两种匹配输入成立：WebProxy 的实现细节不该外泄到配置里。
            list.Add($@"^(?:[a-z0-9+.-]+://)?(?:[^/@]*@)?{prefix}{pattern}(?::\d+)?(?:/|$)");
        }

        return [.. list];
    }
}
