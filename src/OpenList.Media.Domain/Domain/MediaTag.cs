namespace OpenList.Media.Domain;

/// <summary>
/// 媒体标签（用户自定义的横向分类，映射 x_media_tags）。
/// <para>
/// 与 <see cref="MediaGenres"/>（刮削来的题材，只读）不同：标签由用户手工维护，
/// 同一标签可以挂到任意库、任意类型的条目上，因此是独立的实体 + 关联表，
/// 而不是 <see cref="MediaItem.GenresJson"/> 那样的 JSON 列。
/// </para>
/// <para>名称即自然键：建标签按名称去重，合并也按名称解析目标。</para>
/// </summary>
public sealed class MediaTag
{
    /// <summary>标签主键。</summary>
    public long Id { get; set; }
    /// <summary>标签名（全局唯一，最长 128 字符）。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>创建时间。</summary>
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>更新时间。</summary>
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// 媒体条目与标签的多对多关联（映射 x_media_item_tags）。
/// </summary>
public sealed class MediaItemTag
{
    /// <summary>关联主键。</summary>
    public long Id { get; set; }
    /// <summary>媒体条目 id。</summary>
    public long ItemId { get; set; }
    /// <summary>标签 id。</summary>
    public long TagId { get; set; }
}
