using System.Text.Json;

namespace OpenList.Media.Domain;

/// <summary>
/// 人物别名的读写口径：数据库只有一列 JSON 文本（<c>AliasesJson</c>），
/// 调用方按集合处理。与 <see cref="MediaGenres"/> 同一套约定：解析失败返回空集合，
/// 空集合写回 null。
/// </summary>
public static class MediaAliases
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>解析别名 JSON；空值或格式非法时返回空集合。</summary>
    public static IReadOnlyList<string> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            var list = JsonSerializer.Deserialize<List<string>>(json, Options);
            if (list is null) return [];
            return list.Where(a => !string.IsNullOrWhiteSpace(a))
                .Select(a => a.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>把别名集合写成 JSON；空集合返回 null。</summary>
    public static string? Serialize(IEnumerable<string>? aliases)
    {
        if (aliases is null) return null;
        var list = aliases.Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return list.Count == 0 ? null : JsonSerializer.Serialize(list, Options);
    }

    /// <summary>合并两组别名（去重、忽略大小写、排除指定的名称）。</summary>
    public static string? Merge(IEnumerable<string>? current, IEnumerable<string>? extra, string? exclude)
    {
        var result = new List<string>();
        foreach (var alias in (current ?? []).Concat(extra ?? []))
        {
            if (string.IsNullOrWhiteSpace(alias)) continue;
            var trimmed = alias.Trim();
            if (exclude is not null && string.Equals(trimmed, exclude.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;
            result.Add(trimmed);
        }
        return Serialize(result);
    }
}
