using OpenList.Plugin.Abstractions;

namespace OpenList.Plugin.Scraper;

/// <summary>
/// 元数据刮削插件契约。宿主决定来源优先级与是否采纳；插件只返回候选、详情和图片。
/// 无文件作品也能调用（不要求先绑定播放源）。
/// </summary>
public interface IScraperPlugin : IOpenListPlugin
{
    /// <summary>按标题、年份、类型、季集、语言与可选编号搜索候选。</summary>
    Task<ScraperSearchResult> SearchAsync(ScraperSearchRequest request, CancellationToken cancellationToken);

    /// <summary>按来源编号获取作品详情。</summary>
    Task<ScraperDetails> GetDetailsAsync(ScraperDetailsRequest request, CancellationToken cancellationToken);

    /// <summary>按图片标识读取图片内容。</summary>
    Task<ScraperArtworkContent> OpenArtworkAsync(ScraperArtworkRequest request, CancellationToken cancellationToken);
}

/// <summary>搜索请求。</summary>
public sealed class ScraperSearchRequest
{
    /// <summary>调用上下文。</summary>
    public PluginInvocationContext Context { get; init; } = new();

    /// <summary>片名。</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>可选年份。</summary>
    public int? Year { get; init; }

    /// <summary>作品类型：movie / tv。</summary>
    public string MediaType { get; init; } = "movie";

    /// <summary>季（剧集）。</summary>
    public int? Season { get; init; }

    /// <summary>集（剧集）。</summary>
    public int? Episode { get; init; }

    /// <summary>元数据语言（如 zh-CN）。</summary>
    public string? Language { get; init; }

    /// <summary>可选的外部编号（来源 → 编号）。</summary>
    public IReadOnlyDictionary<string, string>? ExternalIds { get; init; }
}

/// <summary>搜索结果。</summary>
public sealed class ScraperSearchResult
{
    /// <summary>候选列表；宿主按来源单独比较，不直接混用不同插件的分数。</summary>
    public IReadOnlyList<ScraperCandidate> Candidates { get; init; } = [];
}

/// <summary>候选作品。</summary>
public sealed class ScraperCandidate
{
    /// <summary>来源类型（如 tmdb / code / 插件自定义来源名，用于按来源保存外部编号）。</summary>
    public string Source { get; init; } = string.Empty;

    /// <summary>该来源下的作品编号。</summary>
    public string SourceId { get; init; } = string.Empty;

    /// <summary>标题。</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>原始标题。</summary>
    public string? OriginalTitle { get; init; }

    /// <summary>年份。</summary>
    public int? Year { get; init; }

    /// <summary>简介。</summary>
    public string? Overview { get; init; }

    /// <summary>匹配理由（人类可读，用于复核界面）。</summary>
    public string? MatchReason { get; init; }

    /// <summary>置信度（0–1）。不同插件/来源的分数不可直接比较。</summary>
    public double? Confidence { get; init; }
}

/// <summary>详情请求。</summary>
public sealed class ScraperDetailsRequest
{
    /// <summary>调用上下文。</summary>
    public PluginInvocationContext Context { get; init; } = new();

    /// <summary>来源类型。</summary>
    public string Source { get; init; } = string.Empty;

    /// <summary>来源编号。</summary>
    public string SourceId { get; init; } = string.Empty;

    /// <summary>作品类型：movie / tv。</summary>
    public string MediaType { get; init; } = "movie";

    /// <summary>语言。</summary>
    public string? Language { get; init; }
}

/// <summary>
/// 刮削详情。未指定的字段表示未知，宿主不得据此清空既有值。
/// </summary>
public sealed class ScraperDetails
{
    /// <summary>来源类型。</summary>
    public string Source { get; init; } = string.Empty;

    /// <summary>来源编号。</summary>
    public string SourceId { get; init; } = string.Empty;

    /// <summary>字段集合（如 title / originalTitle / year / overview / releaseDate / runtimeMinutes / rating）。</summary>
    public IReadOnlyDictionary<string, ScraperFieldValue> Fields { get; init; } =
        new Dictionary<string, ScraperFieldValue>(StringComparer.OrdinalIgnoreCase);

    /// <summary>类型标签。</summary>
    public IReadOnlyList<string>? Genres { get; init; }

    /// <summary>人员列表。</summary>
    public IReadOnlyList<ScraperPerson>? People { get; init; }

    /// <summary>图片描述列表（实际字节通过 OpenArtworkAsync 获取）。</summary>
    public IReadOnlyList<ScraperArtworkDescriptor>? Artworks { get; init; }
}

/// <summary>详情中的单个字段值。空值/缺省表示未知。</summary>
public sealed class ScraperFieldValue
{
    public string? Text { get; init; }
    public double? Number { get; init; }
    public int? Integer { get; init; }

    public static ScraperFieldValue FromText(string? text) => new() { Text = text };
    public static ScraperFieldValue FromNumber(double? number) => new() { Number = number };
    public static ScraperFieldValue FromInteger(int? integer) => new() { Integer = integer };
}

/// <summary>演职员条目。</summary>
public sealed class ScraperPerson
{
    /// <summary>姓名。</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Optional provider-local identity; not a host or cross-provider ID.</summary>
    public string? SourceId { get; init; }

    /// <summary>角色类别：actor / director / writer / producer 等。</summary>
    public string Role { get; init; } = "actor";

    /// <summary>饰演角色名。</summary>
    public string? Character { get; init; }

    /// <summary>排序（越小越靠前）。</summary>
    public int Order { get; init; }

    /// <summary>可选头像标识（可通过 OpenArtworkAsync 读取）。</summary>
    public string? ArtworkId { get; init; }
}

/// <summary>图片描述。</summary>
public sealed class ScraperArtworkDescriptor
{
    /// <summary>图片标识（插件内唯一，用于 OpenArtworkAsync）。</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>种类：poster / backdrop / logo / still / person。</summary>
    public string Kind { get; init; } = "poster";

    /// <summary>语言。</summary>
    public string? Language { get; init; }

    /// <summary>宽度（像素），未知为 null。</summary>
    public int? Width { get; init; }

    /// <summary>高度（像素），未知为 null。</summary>
    public int? Height { get; init; }

    /// <summary>描述。</summary>
    public string? Description { get; init; }
}

/// <summary>图片读取请求。</summary>
public sealed class ScraperArtworkRequest
{
    /// <summary>调用上下文。</summary>
    public PluginInvocationContext Context { get; init; } = new();

    /// <summary>来源类型。</summary>
    public string Source { get; init; } = string.Empty;

    /// <summary>来源编号（可为空，person 图片可能只需 ArtworkId）。</summary>
    public string SourceId { get; init; } = string.Empty;

    /// <summary>图片标识。</summary>
    public string ArtworkId { get; init; } = string.Empty;
}

/// <summary>图片内容流（由宿主校验大小并持久化）。</summary>
public sealed class ScraperArtworkContent : IAsyncDisposable
{
    /// <summary>内容类型（如 image/jpeg）。</summary>
    public string ContentType { get; init; } = "application/octet-stream";

    /// <summary>图片内容流，由宿主负责释放。</summary>
    public Stream Content { get; init; } = Stream.Null;

    /// <summary>内容摘要或版本（可选）。</summary>
    public string? Version { get; init; }

    public ValueTask DisposeAsync() => Content.DisposeAsync();
}
