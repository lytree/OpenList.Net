using System.Text.Json;

namespace OpenList.Media.Domain;

/// <summary>
/// 条目字段的所有权账本（<c>MediaItem.FieldOwnersJson</c>）。
/// <para>
/// 刮削结果与本地 NFO / 人工修正会写同一批字段，必须能回答「这个值是谁写的」：
/// 人工 &gt; nfo &gt; provider。低优先级来源不得覆盖高优先级来源已经写下的字段，
/// 否则一次整库刮削就会把用户手工改过的标题打回原样。
/// </para>
/// </summary>
public static class MediaFieldOwners
{
    /// <summary>人工修正（管理台复核 / 手动匹配）。</summary>
    public const string Manual = "manual";

    /// <summary>扫描期从本地 NFO / 图片识别得到。</summary>
    public const string Nfo = "nfo";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>来源优先级：manual=3、nfo=2、任一 provider=1、无来源=0。</summary>
    public static int Rank(string? owner)
    {
        if (string.IsNullOrWhiteSpace(owner)) return 0;
        if (string.Equals(owner, Manual, StringComparison.OrdinalIgnoreCase)) return 3;
        if (string.Equals(owner, Nfo, StringComparison.OrdinalIgnoreCase)) return 2;
        return 1;
    }

    /// <summary>解析所有权账本；空值或脏数据返回空字典。</summary>
    public static IReadOnlyDictionary<string, string> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, string>();
        try
        {
            var map = JsonSerializer.Deserialize<Dictionary<string, string>>(json, Options);
            return map is null
                ? new Dictionary<string, string>()
                : map.Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                    .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>();
        }
    }

    /// <summary>把所有权账本写成 JSON；空字典返回 null。</summary>
    public static string? Serialize(IReadOnlyDictionary<string, string>? owners)
    {
        if (owners is null || owners.Count == 0) return null;
        return JsonSerializer.Serialize(owners, Options);
    }

    /// <summary>
    /// 判断来源能否写某个字段：没有记录、或已有来源优先级不高于自己。
    /// </summary>
    public static bool CanWrite(IReadOnlyDictionary<string, string> owners, string field, string source)
        => Rank(owners.GetValueOrDefault(field)) <= Rank(source);
}
