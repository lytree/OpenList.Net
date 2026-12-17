using System.Text.Json.Serialization;
using OpenList.Core.Models;

namespace OpenList.Media.Domain.Abstractions;

/// <summary>
/// 用户自定义标签服务。
/// <para>
/// 标签是**全局共享**的横向分类（不归属某个用户，与媒体元数据同口径）：任何登录用户都能建、
/// 改、合并、挂到条目上。读取时按「可见条目」统计数量，游客看不到私有库条目贡献的计数。
/// </para>
/// <para>
/// 与播放列表这类私有资源的区别：这里所有写操作只要求登录，不做归属校验；
/// 读取是公开的（聚合维度与人物 / 片商同层），但只会统计当前用户可见的条目。
/// </para>
/// </summary>
public interface IMediaTagService
{
    /// <summary>列出全部标签及其可见条目数（按数量降序、名称升序）。</summary>
    Task<Resp<List<MediaTagSummary>>> ListAsync(User user, CancellationToken ct = default);

    /// <summary>新建标签（按名称幂等：已存在时直接返回已有标签）。</summary>
    Task<Resp<MediaTagSummary>> CreateAsync(string name, User user, CancellationToken ct = default);

    /// <summary>删除标签（只删标签与关联，不动条目本身）。</summary>
    Task<Resp> DeleteAsync(long id, User user, CancellationToken ct = default);

    /// <summary>取某个条目挂的全部标签。</summary>
    Task<Resp<List<MediaTag>>> ListItemTagsAsync(long itemId, User user, CancellationToken ct = default);

    /// <summary>整体替换条目的标签集合：缺失的标签按名称自动创建，多余的关联删除。</summary>
    Task<Resp<List<MediaTag>>> SetItemTagsAsync(long itemId, IReadOnlyList<string> tags, User user, CancellationToken ct = default);

    /// <summary>
    /// 合并标签：把 <see cref="MergeMediaTagsReq.SourceIds"/> 的关联全部迁到目标标签上，
    /// 去重后删除来源标签。目标可以是已有标签（<c>target_id</c>）或按名称新建（<c>name</c>）。
    /// </summary>
    Task<Resp<MediaTagSummary>> MergeAsync(MergeMediaTagsReq req, User user, CancellationToken ct = default);

    /// <summary>分页列出挂了某标签、且当前用户可见的条目（按入库时间倒序）。</summary>
    Task<Resp<PageResp<MediaItem>>> ListItemsAsync(long tagId, int page, int perPage, User user, CancellationToken ct = default);
}

/// <summary>标签摘要（列表页 / 合并结果）。</summary>
public sealed class MediaTagSummary
{
    /// <summary>标签 id。</summary>
    public long Id { get; set; }
    /// <summary>标签名。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>当前用户可见条目的数量。</summary>
    [JsonPropertyName("item_count")]
    public int ItemCount { get; set; }
    /// <summary>创建时间。</summary>
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>新建标签请求。</summary>
public sealed class CreateMediaTagReq
{
    /// <summary>标签名（必填，最长 128 字符）。</summary>
    public string Name { get; set; } = string.Empty;
}

/// <summary>设置条目标签请求。</summary>
public sealed class SetItemTagsReq
{
    /// <summary>标签名集合（整体替换；不存在按名称自动创建）。</summary>
    public List<string> Tags { get; set; } = [];
}

/// <summary>批量标签请求：给一批条目同时加/减若干标签，其余已有标签保持不变。</summary>
public sealed class BatchItemTagsReq
{
    /// <summary>目标条目 id 集合。</summary>
    [JsonPropertyName("item_ids")]
    public List<long> ItemIds { get; set; } = [];
    /// <summary>要追加的标签名（不存在时自动创建）。</summary>
    public List<string> Add { get; set; } = [];
    /// <summary>要移除的标签名（忽略大小写）。</summary>
    public List<string> Remove { get; set; } = [];
}

/// <summary>合并标签请求。</summary>
public sealed class MergeMediaTagsReq
{
    /// <summary>被合并掉的标签 id 集合（至少一个）。</summary>
    [JsonPropertyName("source_ids")]
    public List<long> SourceIds { get; set; } = [];
    /// <summary>目标标签 id；为空时按 <see cref="Name"/> 查找或新建。</summary>
    [JsonPropertyName("target_id")]
    public long? TargetId { get; set; }
    /// <summary>目标标签名（<see cref="TargetId"/> 为空时使用）。</summary>
    public string? Name { get; set; }
}
