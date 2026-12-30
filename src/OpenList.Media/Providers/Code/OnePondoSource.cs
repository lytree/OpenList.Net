using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenList.Media.Providers.Code;

/// <summary>
/// 一本道（1pondo.tv）官网的作品 JSON（移植自 Peach <c>sources/onepondo.py</c>）。
/// <para>
/// 无码日期式番号（<c>MMDDYY_nnn</c>，一本道写 <c>112312_478</c>、カリビアンコム 写 <c>040221-001</c>）
/// 在 JAV 目录站上要么没有、要么给的是转售商的上架日；发行方自己那一页才是正主，
/// 而且不用解析 HTML：站点前端读的就是 <c>dyn/phpauto/movie_details/movie_id/&lt;id&gt;.json</c>，
/// 一次请求给标题、说明、女优、系列、发行日与站内标签，不要凭据。下架的作品直接回 404。
/// </para>
/// <para>
/// 两家共用日期式编号，光看番号分不出是谁家的：返回的 <c>MovieID</c> 与查询番号不一致时按
/// 「站上没有」处理（<c>null</c>）—— 否则会把同一天发行的另一部片的资料写到这个番号头上。
/// </para>
/// </summary>
public sealed partial class OnePondoSource(IHttpClientFactory httpFactory, ICodeSourceOptions options) : ICodeSource
{
    /// <summary>来源标识。</summary>
    public const string SourceName = "1pondo";

    private const string DefaultBaseUrl = "https://www.1pondo.tv";

    /// <summary>账本里这批作品的厂牌名（与 Peach 一致，避免同一家分裂成两个实体）。</summary>
    private const string Studio = "一本道";

    /// <inheritdoc />
    public string Name => SourceName;

    /// <inheritdoc />
    public string DisplayName => "1pondo";

    /// <inheritdoc />
    public bool Accepts(CodeKind kind) => kind == CodeKind.Uncensored;

    /// <inheritdoc />
    public CodeSourceTier Tier => CodeSourceTier.Official;

    /// <inheritdoc />
    public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);

    /// <inheritdoc />
    public async Task<CodeSourceResult?> LookupAsync(CodeLookup lookup, CancellationToken ct = default)
    {
        var movieId = MovieId(lookup.Code);
        if (movieId is null) return null;

        var baseUrl = (await options.GetAsync(CodeSourceKeys.BaseUrl(SourceName), ct) ?? DefaultBaseUrl).TrimEnd('/');
        var url = $"{baseUrl}/dyn/phpauto/movie_details/movie_id/{movieId}.json";
        var body = await CodeHttp.GetStringAsync(httpFactory, url, null, ct);
        if (string.IsNullOrWhiteSpace(body)) return null;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            // 页面在、结构对不上：解析不出就按「没有可用资料」处理。
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            // 作品号必须与查询番号一致：日期式番号同形的另一家片子问到这里时，
            // 官网答的是同一天发行的另一部片，那份资料一个字都不能用。
            if (!TryString(root, "MovieID", out var returned)
                || !string.Equals(returned, movieId, StringComparison.OrdinalIgnoreCase))
                return null;

            var result = new CodeSourceResult
            {
                Source = SourceName,
                Title = Str(root, "Title"),
                Overview = Str(root, "Desc"),
                Studio = Studio,
                Series = Str(root, "Series"),
                ReleaseDate = Str(root, "Release"),
                PosterUrl = Cover(root),
            };
            result.Year = CodePage.YearOf(result.ReleaseDate);

            foreach (var name in ArrayOf(root, "ActressesJa")) result.Actresses.Add(name);
            if (result.Actresses.Count == 0 && Str(root, "Actor") is { } actor) result.Actresses.Add(actor);
            foreach (var name in ArrayOf(root, "UCNAME")) result.Genres.Add(name);

            return result.IsEmpty ? null : result;
        }
    }

    /// <summary>账本番号 → 官网作品号；不是日期式番号的回 null。</summary>
    internal static string? MovieId(string? code)
    {
        var match = DatedRegex().Match((code ?? string.Empty).Trim());
        return match.Success ? $"{match.Groups[1].Value}_{match.Groups[2].Value}" : null;
    }

    /// <summary>
    /// 本机线索是否指着一本道：日期式番号不带片商，カリビアンコム 与一本道同形，
    /// 只有路径、文件名或标题里写着「一本道 / 1pondo」时才去问这本家（对齐 Peach <c>names_this_studio</c>）。
    /// </summary>
    public static bool NamesThisStudio(IEnumerable<string>? hints)
    {
        if (hints is null) return false;
        foreach (var hint in hints)
        {
            if (string.IsNullOrWhiteSpace(hint)) continue;
            foreach (var mark in StudioMarks)
                if (hint.Contains(mark, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>认一本道的路径/文件名标记。</summary>
    private static readonly string[] StudioMarks = ["一本道", "1pondo", "1pon", "onepondo"];

    /// <summary>站上那张 16:9 剧照，按大到小取第一个给出来的字段。</summary>
    private static string? Cover(JsonElement root)
    {
        foreach (var field in new[] { "ThumbUltra", "ThumbHigh", "ThumbMed", "ThumbLow", "MovieThumb" })
            if (Str(root, field) is { } url) return url;
        return null;
    }

    private static IEnumerable<string> ArrayOf(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out var array) || array.ValueKind != JsonValueKind.Array) yield break;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                yield return item.GetString()!.Trim();
        }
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

    [GeneratedRegex(@"^(\d{6})[-_](\d{2,4})$")]
    private static partial Regex DatedRegex();
}
