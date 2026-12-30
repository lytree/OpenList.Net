using System.Text.Json.Serialization;
using OpenList.Core.Models;

namespace OpenList.Media.Domain.Abstractions;

/// <summary>
/// 元数据人工复核：挑出自动匹配置信度低的条目，并允许管理台手工修正关键字段。
/// <para>
/// 修正过的字段所有权记为 <see cref="MediaFieldOwners.Manual"/>，后续刮削不会再覆盖；
/// 同时把匹配置信度置 1（视为已由人确认）。
/// </para>
/// </summary>
public interface IMediaReviewService
{
    /// <summary>
    /// 列出「已匹配但置信度低于阈值」的可见条目，按置信度升序（最可疑的在前）。
    /// </summary>
    Task<Resp<PageResp<MediaItem>>> ListAsync(
        double threshold, int page, int perPage, User user, CancellationToken ct = default);

    /// <summary>人工修正条目的关键字段（未提供的字段保持原值）。</summary>
    Task<Resp<MediaItem>> CorrectAsync(
        long itemId, MediaCorrectReq req, User user, CancellationToken ct = default);

    /// <summary>
    /// 拒绝待确认的刮削候选：丢弃候选快照，条目置为未匹配（可之后重刮或人工修正）。
    /// </summary>
    Task<Resp<MediaItem>> RejectCandidateAsync(long itemId, User user, CancellationToken ct = default);
}

/// <summary>批量人工修正请求：对选中条目应用同一组字段修正。</summary>
public sealed class BatchCorrectReq
{
    /// <summary>目标条目 id 集合。</summary>
    [JsonPropertyName("item_ids")]
    public List<long> ItemIds { get; set; } = [];
    /// <summary>要应用的字段修正（至少一个字段非空）。</summary>
    public MediaCorrectReq? Patch { get; set; }
}

/// <summary>人工修正请求；字段为 null 表示不改。</summary>
public sealed class MediaCorrectReq
{
    /// <summary>修正后的标题。</summary>
    public string? Title { get; set; }
    /// <summary>修正后的年份。</summary>
    public int? Year { get; set; }
    /// <summary>修正后的评分（0–10）。</summary>
    public double? Rating { get; set; }
    /// <summary>修正后的简介。</summary>
    public string? Overview { get; set; }
}
