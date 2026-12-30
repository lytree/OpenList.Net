using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace OpenList.Media.Domain;

/// <summary>
/// 混合库（<see cref="MediaLibraryType.Mixed"/>）的自定义刮削规则。
/// <para>
/// 混合库不再按「目录判电影/剧集 + 有番号走番号」自动刮削：只有按顺序命中某条已启用规则、
/// 且规则 <see cref="Provider"/> 不是 <c>none</c> 时才刮削；未配置规则或全部未命中时不刮削。
/// </para>
/// </summary>
public sealed class MixedScrapeRule
{
    /// <summary>规则备注名（可选，仅用于展示）。</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>是否启用（默认启用）。</summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>匹配方式：<c>prefix</c>（相对路径前缀，忽略大小写）/ <c>contains</c>（相对路径包含，忽略大小写）/ <c>regex</c>（正则）。</summary>
    [JsonPropertyName("match")]
    public string Match { get; set; } = "prefix";

    /// <summary>匹配表达式，作用于相对库根的路径（以 <c>/</c> 开头，如 <c>/Movies</c>）；点名文件刮削时也匹配文件相对路径。</summary>
    [JsonPropertyName("pattern")]
    public string Pattern { get; set; } = string.Empty;

    /// <summary>目标来源：<c>tmdb</c>（TMDB）/ <c>code</c>（番号来源链）/ <c>none</c>（命中即不刮削，用于排除特定目录）。</summary>
    [JsonPropertyName("provider")]
    public string Provider { get; set; } = "tmdb";

    /// <summary>TMDB 检索类型覆盖：<c>movie</c> / <c>tv</c> / 空（跟随条目自身类型）。仅 <see cref="Provider"/> 为 <c>tmdb</c> 时生效。</summary>
    [JsonPropertyName("media_type")]
    public string? MediaType { get; set; }
}

/// <summary>混合库刮削规则的解析、序列化、校验与匹配（纯函数，无 IO）。</summary>
public static class MixedScrapeRules
{
    /// <summary>单库最多配置的规则条数。</summary>
    public const int MaxRules = 32;

    /// <summary>单条规则匹配串最大长度。</summary>
    public const int MaxPatternLength = 512;

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly ConcurrentDictionary<string, Regex> RegexCache = new(StringComparer.Ordinal);

    /// <summary>校验规则数组；合法返回 <c>null</c>，否则返回错误说明（直接作为 400 message）。</summary>
    public static string? Validate(IReadOnlyList<MixedScrapeRule>? rules)
    {
        if (rules is null) return null;
        if (rules.Count > MaxRules) return $"Too many scrape rules (max {MaxRules})";
        for (var i = 0; i < rules.Count; i++)
        {
            var r = rules[i];
            if (r is null) return $"Scrape rule #{i + 1} is invalid";
            if (r.Name is { Length: > 80 }) return $"Scrape rule #{i + 1}: name is too long (max 80)";
            if (r.Match is not ("prefix" or "contains" or "regex"))
                return $"Scrape rule #{i + 1}: match must be prefix, contains or regex";
            if (r.Provider is not ("tmdb" or "code" or "none"))
                return $"Scrape rule #{i + 1}: provider must be tmdb, code or none";
            if (r.MediaType is not (null or "" or "movie" or "tv"))
                return $"Scrape rule #{i + 1}: media_type must be movie or tv";
            if (string.IsNullOrWhiteSpace(r.Pattern) || r.Pattern.Length > MaxPatternLength)
                return $"Scrape rule #{i + 1}: pattern is required (max {MaxPatternLength} chars)";
            if (r.Match == "regex")
            {
                try { _ = BuildRegex(r.Pattern); }
                catch (ArgumentException) { return $"Scrape rule #{i + 1}: invalid regular expression"; }
            }
        }
        return null;
    }

    /// <summary>序列化为数据库存储 JSON；空规则返回 <c>null</c>（库里不留空壳 JSON）。</summary>
    public static string? Serialize(MixedScrapeRule[]? rules)
        => rules is { Length: > 0 } ? JsonSerializer.Serialize(rules, Json) : null;

    /// <summary>从数据库 JSON 解析规则；空或损坏 JSON 一律回退为空数组（不抛异常，保证列表接口可读）。</summary>
    public static MixedScrapeRule[] Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<MixedScrapeRule[]>(json, Json) ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>是否存在「已启用且会发起刮削（tmdb / code）」的规则；混合库整库刮削的前置条件。</summary>
    public static bool HasActiveRules(IReadOnlyList<MixedScrapeRule>? rules)
        => rules is not null && rules.Any(r => r is { Enabled: true } && IsScrapingProvider(r.Provider));

    /// <summary>该规则是否会把条目送去刮削（启用且 provider 不是 none）。</summary>
    public static bool IsScrapingRule(MixedScrapeRule? rule)
        => rule is { Enabled: true } && IsScrapingProvider(rule.Provider);

    /// <summary>
    /// 按顺序取第一条已启用且命中条目的规则；未配置或全部未命中返回 <c>null</c>（调用方据此不刮削）。
    /// 匹配路径为相对库根路径（以 <c>/</c> 开头）；传入 <paramref name="filePath"/> 时也一并匹配文件相对路径。
    /// </summary>
    public static MixedScrapeRule? Match(
        IReadOnlyList<MixedScrapeRule>? rules, string libraryRoot, string itemDirectoryPath, string? filePath = null)
    {
        if (rules is not { Count: > 0 }) return null;
        var dirRel = RelativePath(libraryRoot, itemDirectoryPath);
        var fileRel = string.IsNullOrWhiteSpace(filePath) ? null : RelativePath(libraryRoot, filePath);

        foreach (var rule in rules)
        {
            if (rule is not { Enabled: true }) continue;
            if (Matches(rule, dirRel) || (fileRel is not null && Matches(rule, fileRel)))
                return rule;
        }
        return null;
    }

    /// <summary>把条目内绝对 VFS 路径换算成以 <c>/</c> 开头的相对库根路径（兼容 <see cref="MediaLibrary.Path"/> 为 "/" 的根库）。</summary>
    public static string RelativePath(string libraryRoot, string path)
    {
        if (string.IsNullOrEmpty(path)) return "/";
        var root = (libraryRoot ?? string.Empty).TrimEnd('/');
        if (root.Length == 0) return path.StartsWith('/') ? path : "/" + path;
        if (path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)) return path[root.Length..];
        if (path.Equals(root, StringComparison.OrdinalIgnoreCase)) return "/";
        return path.StartsWith('/') ? path : "/" + path;
    }

    private static bool IsScrapingProvider(string? provider)
        => string.Equals(provider, "tmdb", StringComparison.Ordinal) || string.Equals(provider, "code", StringComparison.Ordinal);

    private static bool Matches(MixedScrapeRule rule, string candidate)
    {
        switch (rule.Match)
        {
            case "prefix":
                return candidate.StartsWith(rule.Pattern, StringComparison.OrdinalIgnoreCase);
            case "contains":
                return candidate.Contains(rule.Pattern, StringComparison.OrdinalIgnoreCase);
            case "regex":
                try { return BuildRegex(rule.Pattern).IsMatch(candidate); }
                catch (ArgumentException) { return false; }
                catch (RegexMatchTimeoutException) { return false; }
            default:
                return false;
        }
    }

    private static Regex BuildRegex(string pattern)
    {
        if (RegexCache.Count > 256) RegexCache.Clear();
        return RegexCache.GetOrAdd(pattern, p =>
            new Regex(p, RegexOptions.CultureInvariant, RegexTimeout));
    }
}
