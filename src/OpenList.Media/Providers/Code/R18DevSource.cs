using System.Text.Json;

namespace OpenList.Media.Providers.Code;

/// <summary>
/// r18.dev（官方 JSON API）。
/// <para>
/// 唯一免配置就有结构化数据的日本来源：标题、女优、厂牌、系列、发行日、类别、封面一次拿全，
/// 因此它在有码 / 素人 / 无码三条链里都排第一。缺点是只有英文（日文）标题与官方封面，
/// 没有简介 —— 缺的部分由后面的站补。
/// </para>
/// </summary>
public sealed class R18DevSource(IHttpClientFactory httpFactory, ICodeSourceOptions options) : ICodeSource
{
    /// <summary>来源标识。</summary>
    public const string SourceName = "r18";

    private const string DefaultBaseUrl = "https://r18.dev";

    /// <inheritdoc />
    public string Name => SourceName;

    /// <inheritdoc />
    public string DisplayName => "r18.dev";

    /// <inheritdoc />
    public bool Accepts(CodeKind kind) => kind is CodeKind.Censored or CodeKind.Amateur or CodeKind.Uncensored;

    /// <inheritdoc />
    public CodeSourceTier Tier => CodeSourceTier.Official;

    /// <inheritdoc />
    public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);

    /// <inheritdoc />
    public async Task<CodeSourceResult?> LookupAsync(CodeLookup lookup, CancellationToken ct = default)
    {
        var baseUrl = await options.GetAsync(CodeSourceKeys.BaseUrl(SourceName), ct) ?? DefaultBaseUrl;
        var url = $"{baseUrl.TrimEnd('/')}/videos/vod/movies/detail/-/dvd_id={Uri.EscapeDataString(lookup.Code)}/json";

        var body = await CodeHttp.GetStringAsync(httpFactory, url, null, ct);
        if (string.IsNullOrWhiteSpace(body)) return null;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            // 站上没收这部片时接口回的是空对象或全空字段。
            if (!TryString(root, "title", out var title) && !root.TryGetProperty("images", out _)) return null;

            var result = new CodeSourceResult
            {
                Source = SourceName,
                Title = title,
                Studio = Nested(root, "maker", "name") ?? Nested(root, "label", "name"),
                Publisher = Nested(root, "label", "name"),
                Series = Nested(root, "series", "name"),
                ReleaseDate = TryString(root, "release_date", out var date) ? date : null,
                PosterUrl = Nested(root, "images", "jacket_image", "large")
                    ?? Nested(root, "images", "jacket_image", "large2"),
            };
            result.Year = CodePage.YearOf(result.ReleaseDate);

            foreach (var name in ArrayOf(root, "actresses"))
                result.Actresses.Add(name);
            foreach (var name in ArrayOf(root, "categories"))
                result.Genres.Add(name);

            return result.IsEmpty ? null : result;
        }
    }

    /// <summary>取 <c>{"name":"x"}</c> 形式的数组里的 name（actresses / categories）。</summary>
    private static IEnumerable<string> ArrayOf(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out var array) || array.ValueKind != JsonValueKind.Array) yield break;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var text = item.GetString();
                if (!string.IsNullOrWhiteSpace(text)) yield return text.Trim();
            }
            else if (item.ValueKind == JsonValueKind.Object && TryString(item, "name", out var name))
            {
                yield return name;
            }
        }
    }

    private static string? Nested(JsonElement root, params string[] path)
    {
        var current = root;
        foreach (var key in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(key, out current)) return null;
        }
        return current.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(current.GetString())
            ? current.GetString()!.Trim()
            : null;
    }

    private static bool TryString(JsonElement element, string property, out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(property, out var prop) || prop.ValueKind != JsonValueKind.String) return false;
        var text = prop.GetString();
        if (string.IsNullOrWhiteSpace(text)) return false;
        value = text.Trim();
        return true;
    }
}
