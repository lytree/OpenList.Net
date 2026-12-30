using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using OpenList.Core.Interfaces;

namespace OpenList.Media.Providers.Code;

/// <summary>
/// 来源在采集链上的档位（对齐 Peach <c>metadata_policy.SourceSpec.kind</c> 与 <c>metadata_routes.stage_name</c>）：
/// 官方档逐个成档、补齐必填标量就短路；社区索引合为一档整档一起问（最多 3 家），保证两家一致与封面互证；
/// 兜底来源（JavBus）在合并与置信度里降权 —— 有别家可用时它的取值不当证据。
/// </summary>
public enum CodeSourceTier
{
    /// <summary>发行方 / 官方镜像 / 用户自建 API：单源可信，补齐必填标量即停。</summary>
    Official,
    /// <summary>综合索引 / 社区转载站：整档一起问，单源结果不自动落库。</summary>
    Community,
    /// <summary>兜底来源：只在一家都没有时才算证据。</summary>
    Fallback,
}

/// <summary>一次番号查询的输入：规范化后的番号 + 作品类别。</summary>
/// <param name="Code">规范化番号（大写、连字符分隔）。</param>
/// <param name="Kind">作品类别，决定来源链顺序。</param>
public sealed record CodeLookup(string Code, CodeKind Kind);

/// <summary>
/// 单个来源的查询结果。字段全部可空：来源只负责「它知道的那部分」，
/// 缺失由来源链从下一家补齐 —— 这也是 Peach 那条「还缺什么就继续往下问」的规则。
/// </summary>
public sealed class CodeSourceResult
{
    /// <summary>产出这份结果的来源标识（<c>r18</c> / <c>javbus</c> / ...）。</summary>
    public required string Source { get; init; }

    /// <summary>标题。</summary>
    public string? Title { get; set; }
    /// <summary>原始语言标题（日文原名）。</summary>
    public string? OriginalTitle { get; set; }
    /// <summary>简介。</summary>
    public string? Overview { get; set; }
    /// <summary>片商（制作商）。</summary>
    public string? Studio { get; set; }
    /// <summary>发行商 / 厂牌；片商缺失时当片商用。</summary>
    public string? Publisher { get; set; }
    /// <summary>系列。</summary>
    public string? Series { get; set; }
    /// <summary>封面绝对地址。</summary>
    public string? PosterUrl { get; set; }
    /// <summary>背景图绝对地址。</summary>
    public string? BackdropUrl { get; set; }
    /// <summary>发行日期原始串（<c>yyyy-MM-dd</c> 为主，部分站点只给年月）。</summary>
    public string? ReleaseDate { get; set; }
    /// <summary>发行年份。</summary>
    public int? Year { get; set; }
    /// <summary>站方评分（0-10）。</summary>
    public double? Rating { get; set; }
    /// <summary>类别 / 标签。</summary>
    public List<string> Genres { get; } = [];
    /// <summary>女优名。</summary>
    public List<string> Actresses { get; } = [];

    /// <summary>女优 → 饰演角色（番号域极少填，只有自定义 API 会给）。</summary>
    public Dictionary<string, string?> Characters { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>有没有拿到任何可用内容（全空的结果按「没命中」处理）。</summary>
    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(Title) && string.IsNullOrWhiteSpace(PosterUrl)
        && Genres.Count == 0 && Actresses.Count == 0 && Year is null;
}

/// <summary>
/// 番号来源（Peach 的「来源解析器」）。实现类只管「怎么从这一家取到一部片」，
/// 不问顺序、不做合并、不碰数据库 —— 那三件事都在 <see cref="CodeSourceChain"/> 里。
/// </summary>
public interface ICodeSource
{
    /// <summary>稳定标识，同时是设置项后缀与日志字段（<c>r18</c> / <c>javbus</c> / ...）。</summary>
    string Name { get; }

    /// <summary>展示名。</summary>
    string DisplayName { get; }

    /// <summary>这一类作品要不要问它。韩国 MIB 一家都不问，就是靠这里返回 false。</summary>
    bool Accepts(CodeKind kind);

    /// <summary>在采集链上的档位，决定停法与置信度里的权重。</summary>
    CodeSourceTier Tier { get; }

    /// <summary>这一家当前能不能用（有 Cookie / 有 API 模板 / 内置默认地址）。</summary>
    Task<bool> IsAvailableAsync(CancellationToken ct = default);

    /// <summary>
    /// 按番号取一部片。约定：返回 null 表示「站上没有这部片」（来源链记 7 天 MISS，期内不再问）；
    /// 站点取不到（网络失败、超时、401/403/429/5xx）应抛 <see cref="CodeSourceUnavailableException"/>，
    /// 由来源链记站点冷却 —— 取不到不等于站上没有，不记 MISS。
    /// </summary>
    Task<CodeSourceResult?> LookupAsync(CodeLookup lookup, CancellationToken ct = default);
}

/// <summary>来源的配置读取口（设置项 / 环境变量 / 测试用的字典都实现它）。</summary>
public interface ICodeSourceOptions
{
    /// <summary>读一个配置值；没有该键返回 null。</summary>
    Task<string?> GetAsync(string key, CancellationToken ct = default);
}

/// <summary>把设置表适配成 <see cref="ICodeSourceOptions"/>。</summary>
public sealed class SettingCodeSourceOptions(ISettingService settings) : ICodeSourceOptions
{
    /// <inheritdoc />
    public async Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        var resp = await settings.GetAsync(key, ct);
        var value = resp.Code == 200 ? resp.Data?.Value : null;
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

/// <summary>番号来源的设置项键名（集中一处，前后端文案按这里对齐）。</summary>
public static class CodeSourceKeys
{
    /// <summary>启用的内置来源，逗号分隔；<c>none</c> 表示只用自定义 API。</summary>
    public const string Enabled = "media_code_sources";

    /// <summary>自定义 JSON API 模板（含 <c>{code}</c>）。配置后总是参与，且排在最前。</summary>
    public const string CustomApiUrl = "media_code_api_url";

    /// <summary>
    /// 内置来源的默认启用列表：r18.dev 免配置且字段最全，索引站做补充，
    /// 1pondo / fc2 是发行方自己的页面（只在对应番号形态才会被问到）。
    /// </summary>
    public const string DefaultEnabled = "r18,javbus,javdb,1pondo,fc2";

    /// <summary>某一家的 Cookie 设置项（JavBus 的年龄确认、JavDB 的登录墙）。</summary>
    public static string Cookie(string source) => $"media_code_{source}_cookie";

    /// <summary>某一家的站点地址设置项（站点换域名时改这里，不用发版）。</summary>
    public static string BaseUrl(string source) => $"media_code_{source}_base_url";

    /// <summary>「站上没有」记忆的保留天数（来源链记 7 天，期内不再问同一家同一番号）。</summary>
    public static readonly TimeSpan MissTtl = TimeSpan.FromDays(7);

    /// <summary>站点取不到（403/429/网络失败）时的冷却时长：限流/挡门外挡得更久，临时抖动短一些。</summary>
    public static readonly TimeSpan BlockedCooldown = TimeSpan.FromMinutes(30);

    /// <summary>网络失败 / 超时 / 5xx 的短冷却，避免同轮每条都卡在同一家坏站上。</summary>
    public static readonly TimeSpan TransientCooldown = TimeSpan.FromMinutes(5);
}

/// <summary>
/// 站点「取不到」：网络失败、超时、401/403/429/5xx。与「站上没有」（返回 null）严格区分 ——
/// 取不到只让这家短暂冷却，绝不记成「没有」压 7 天。
/// </summary>
public sealed class CodeSourceUnavailableException(string source, string message, int? status = null)
    : Exception(message)
{
    /// <summary>出问题的来源标识。</summary>
    public string Source { get; } = source;

    /// <summary>HTTP 状态码（网络失败/超时为 null）。</summary>
    public int? Status { get; } = status;
}

/// <summary>来源共用的 HTTP 读取：统一 UA / Accept / Cookie，失败返回 null 由调用方决定重试或跳过。</summary>
internal static class CodeHttp
{
    /// <summary>媒体域共用的命名 HttpClient（与自定义 API 走同一个，方便统一配代理与超时）。</summary>
    public const string ClientName = "code";

    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36";

    /// <summary>
    /// 一次 GET 的结果：正文 + 跟随跳转之后的最终地址。
    /// 最终地址是「站点有没有把我们踢到登录页」的唯一可靠信号 ——
    /// 登录页本身返回 200，只看状态码会把登录页当成详情页来解析。
    /// </summary>
    /// <param name="Html">响应正文；非 2xx 或网络失败时为 null。</param>
    /// <param name="FinalUri">跟随跳转后的地址；无法确定时为 null。</param>
    public readonly record struct CodePageResponse(string? Html, Uri? FinalUri);

    /// <summary>
    /// GET 一段文本。404/410 等「站上没有」返回 null；
    /// 401/403/429/5xx、网络失败与超时抛 <see cref="CodeSourceUnavailableException"/>（source 由链补上）。
    /// </summary>
    public static async Task<string?> GetStringAsync(
        IHttpClientFactory factory, string url, string? cookie, CancellationToken ct)
        => (await GetPageAsync(factory, url, cookie, ct)).Html;

    /// <summary>
    /// GET 一个页面，同时带回最终地址（用于识别登录墙重定向）。
    /// 失败语义同 <see cref="GetStringAsync"/>：404/410 返回 (null, finalUri)；取不到抛异常。
    /// </summary>
    public static async Task<CodePageResponse> GetPageAsync(
        IHttpClientFactory factory, string url, string? cookie, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json", 0.9));
        request.Headers.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9,ja;q=0.8,en;q=0.7");
        if (!string.IsNullOrWhiteSpace(cookie))
            request.Headers.TryAddWithoutValidation("Cookie", cookie);

        var client = factory.CreateClient(ClientName);
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // HttpClient.Timeout 触发：这一家超时，算「取不到」而不是「没有」。
            throw new CodeSourceUnavailableException(string.Empty, "timeout");
        }
        catch (HttpRequestException ex)
        {
            throw new CodeSourceUnavailableException(string.Empty, ex.Message);
        }

        using (response)
        {
            var finalUri = response.RequestMessage?.RequestUri;
            var status = (int)response.StatusCode;
            // 401/403/429/5xx 是「站方不让问 / 暂时问不了」，必须与「没有这部片」区分开：
            // 前者只让站点短暂冷却，后者记 7 天 MISS。其余 4xx（404/410 等）按「没有」处理。
            if (status is 401 or 403 or 429 or >= 500)
                throw new CodeSourceUnavailableException(string.Empty, $"HTTP {status}", status);
            if (!response.IsSuccessStatusCode) return new CodePageResponse(null, finalUri);
            return new CodePageResponse(await response.Content.ReadAsStringAsync(ct), finalUri);
        }
    }

    /// <summary>把相对地址补成绝对地址（各站的封面既有 <c>/pics/..</c> 也有完整 URL）。</summary>
    public static string? Absolute(string? url, string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var trimmed = url.Trim();
        if (trimmed.StartsWith("//", StringComparison.Ordinal)) return "https:" + trimmed;
        // 只认 http(s)：Unix 上 "/pics/x.jpg" 会被 Uri 当成绝对 file 路径（Windows 不会），
        // 不限定 scheme 的话站点根的相对封面会变成 file:///pics/x.jpg。
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var abs)
            && (abs.Scheme == Uri.UriSchemeHttp || abs.Scheme == Uri.UriSchemeHttps))
            return abs.ToString();
        return Uri.TryCreate(new Uri(baseUrl.TrimEnd('/') + "/"), trimmed, out var combined)
            ? combined.ToString()
            : null;
    }

    /// <summary>从一段 HTML 里取第一个捕获组。</summary>
    public static string? FirstMatch(string html, Regex pattern)
    {
        var m = pattern.Match(html);
        return m.Success && m.Groups.Count > 1 ? WebUtility.HtmlDecode(m.Groups[1].Value).Trim() : null;
    }
}
