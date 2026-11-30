using System.Text.Json.Serialization;
using OpenList.Core.Models;

namespace OpenList.Media.Domain.Abstractions;

/// <summary>
/// 「找资源」搜索：按标题 / 番号到配置的索引站（RSS / JSON）里找下载地址。
/// <para>
/// 与刮削 / 字幕 provider 的区别：那些按 id 精确取一份数据，这里按**关键词**取一批候选，
/// 结果只用于填充离线下载的 URL 输入框，不入库、不落表。因此没有缓存层：
/// 索引站的结果本来就在变，缓存反而会让用户点「下载」时拿到已经失效的种子。
/// </para>
/// </summary>
public interface IResourceSearchService
{
    /// <summary>
    /// 并发查询全部已配置站点，合并去重后按做种数倒序返回。
    /// 单个站点失败只记录日志；全部站点都失败时才返回错误。
    /// </summary>
    /// <param name="query">关键词（通常是「标题 + 年份」或番号）。</param>
    /// <param name="user">调用者；单用户产品下要求已登录。</param>
    /// <param name="ct">取消令牌。</param>
    Task<Resp<List<ResourceSearchResult>>> SearchAsync(
        string query, User user, CancellationToken ct = default);
}

/// <summary>「找资源」的一条结果。</summary>
public sealed class ResourceSearchResult
{
    /// <summary>种子标题。</summary>
    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    /// <summary>大小（字节），站点未提供时为 null。</summary>
    [JsonPropertyName("size_bytes")]
    public long? SizeBytes { get; set; }

    /// <summary>磁力链接；与 <see cref="Url"/> 至少有一个非空。</summary>
    [JsonPropertyName("magnet")]
    public string? Magnet { get; set; }

    /// <summary>普通下载 / 详情页地址（非磁力）。</summary>
    [JsonPropertyName("url")]
    public string? Url { get; set; }

    /// <summary>做种数，站点未提供时为 null。</summary>
    [JsonPropertyName("seeders")]
    public int? Seeders { get; set; }

    /// <summary>来源站点名（配置项里的 <c>name</c>）。</summary>
    [JsonPropertyName("source")]
    public string Source { get; set; } = string.Empty;

    /// <summary>可交给离线下载的地址：优先磁力，其次普通 URL。</summary>
    [JsonIgnore]
    public string? DownloadUrl => !string.IsNullOrWhiteSpace(Magnet) ? Magnet : Url;
}
