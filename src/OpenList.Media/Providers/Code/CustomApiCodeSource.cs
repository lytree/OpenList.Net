using System.Text.Json;

namespace OpenList.Media.Providers.Code;

/// <summary>
/// 自定义 JSON API 模板（设置项 <c>media_code_api_url</c>，含 <c>{code}</c> 占位符）。
/// <para>
/// 这是合并前的唯一实现，现在变成来源链里的一家：用户自建聚合服务或任意兼容端点仍然管用，
/// 而且一旦配置就排在最前 —— 自己搭的源应该比别人更可信。
/// </para>
/// <para>
/// 响应按宽松映射解析（字段缺失即留空），可用字段：
/// <c>title / original_title / year / overview / rating / studio / series /
/// genres[](字符串数组) / poster / backdrop(URL) / actors[](对象或字符串数组)</c>。
/// </para>
/// </summary>
public sealed class CustomApiCodeSource(IHttpClientFactory httpFactory, ICodeSourceOptions options) : ICodeSource
{
    /// <summary>来源标识。</summary>
    public const string SourceName = "custom";

    /// <inheritdoc />
    public string Name => SourceName;

    /// <inheritdoc />
    public string DisplayName => "自定义 API";

    /// <inheritdoc />
    public bool Accepts(CodeKind kind) => true;

    /// <inheritdoc />
    public CodeSourceTier Tier => CodeSourceTier.Official;

    /// <inheritdoc />
    public async Task<bool> IsAvailableAsync(CancellationToken ct = default)
        => await TemplateAsync(ct) is not null;

    /// <inheritdoc />
    public async Task<CodeSourceResult?> LookupAsync(CodeLookup lookup, CancellationToken ct = default)
    {
        var template = await TemplateAsync(ct);
        if (template is null) return null;

        var url = template.Replace("{code}", Uri.EscapeDataString(lookup.Code), StringComparison.OrdinalIgnoreCase);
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

            var result = new CodeSourceResult
            {
                Source = SourceName,
                Title = Str(root, "title"),
                OriginalTitle = Str(root, "original_title"),
                Overview = Str(root, "overview", "plot", "description"),
                Rating = Num(root, "rating", "score"),
                Studio = Str(root, "studio", "label", "maker"),
                Series = Str(root, "series", "set"),
                PosterUrl = Str(root, "poster", "cover", "poster_url"),
                BackdropUrl = Str(root, "backdrop", "fanart"),
                ReleaseDate = Str(root, "release_date", "premiered", "date"),
            };
            result.Year = Int(root, "year") ?? CodePage.YearOf(result.ReleaseDate);

            if (root.TryGetProperty("genres", out var genres) && genres.ValueKind == JsonValueKind.Array)
                foreach (var g in genres.EnumerateArray())
                    if (g.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(g.GetString()))
                        result.Genres.Add(g.GetString()!.Trim());

            if (root.TryGetProperty("actors", out var actors) && actors.ValueKind == JsonValueKind.Array)
                foreach (var a in actors.EnumerateArray())
                {
                    var name = a.ValueKind == JsonValueKind.String
                        ? a.GetString()
                        : Str(a, "name", "actor");
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    name = name.Trim();
                    if (!result.Actresses.Contains(name, StringComparer.OrdinalIgnoreCase)) result.Actresses.Add(name);
                    if (a.ValueKind == JsonValueKind.Object)
                    {
                        var character = Str(a, "character", "role");
                        if (character is not null) result.Characters[name] = character;
                    }
                }

            return result.IsEmpty ? null : result;
        }
    }

    private async Task<string?> TemplateAsync(CancellationToken ct)
    {
        var template = await options.GetAsync(CodeSourceKeys.CustomApiUrl, ct);
        return template is null || !template.Contains("{code}", StringComparison.OrdinalIgnoreCase) ? null : template;
    }

    private static string? Str(JsonElement e, params string[] names)
    {
        foreach (var name in names)
            if (e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String)
            {
                var s = v.GetString();
                if (!string.IsNullOrWhiteSpace(s)) return s.Trim();
            }
        return null;
    }

    private static double? Num(JsonElement e, params string[] names)
    {
        foreach (var name in names)
            if (e.TryGetProperty(name, out var v))
            {
                if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && d >= 0) return d;
                if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), out var p) && p >= 0) return p;
            }
        return null;
    }

    private static int? Int(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString()?[..Math.Min(4, v.GetString()!.Length)], out var p)) return p;
        return null;
    }
}
