using System.Text.Json.Serialization;

namespace OpenList.Media.Domain;

/// <summary>
/// 一次批量整理计划的批次头，映射 <c>x_media_organize_batches</c>。
/// <para>
/// 计划（<see cref="State"/>=<c>preview</c>）只保存模板快照与分组，不建目录、不移动文件；
/// 用户确认后才进入执行态。批次与旧的单项 <see cref="MediaOperation"/> 互不影响，
/// 单项重命名 / 回收站恢复仍走原接口与历史。
/// </para>
/// </summary>
public sealed class MediaOrganizeBatch
{
    public long Id { get; set; }

    [JsonPropertyName("library_id")]
    public long LibraryId { get; set; }

    /// <summary>模板预设：<c>movie</c> 或 <c>series</c>。</summary>
    public string Preset { get; set; } = "movie";

    /// <summary>生成计划时的路径模板快照（相对库根，最后一段为不含扩展名的文件名）。</summary>
    public string Pattern { get; set; } = string.Empty;

    /// <summary>生成计划时的范围快照（JSON，记录仅选中的条目 / 文件 id；空表示整库）。</summary>
    public string? ScopeJson { get; set; }

    /// <summary>Original root and physical mount binding for this preview; old plans remain unbound.</summary>
    [JsonIgnore] public string? RootBindingJson { get; set; }

    /// <summary>修订号：每次状态变化递增，确认 / 撤销必须带当前修订号。</summary>
    public int Revision { get; set; } = 1;

    /// <summary>
    /// 批次状态：<c>preview</c>（计划）→ <c>running</c> → <c>completed</c> / <c>partial</c> / <c>failed</c>；
    /// 另有 <c>cancelled</c>（取消计划）、<c>superseded</c>（被新计划替换）、<c>undone</c> / <c>undo_partial</c>。
    /// </summary>
    public string State { get; set; } = "preview";

    public string? Error { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// 整理计划里的一个文件组（一个视频及其同版本字幕 / NFO），映射 <c>x_media_organize_groups</c>。
/// 组是执行与撤销的最小单位：组内任一文件失败即停止该组。
/// </summary>
public sealed class MediaOrganizeGroup
{
    public long Id { get; set; }

    [JsonPropertyName("batch_id")]
    public long BatchId { get; set; }

    public int Ordinal { get; set; }

    /// <summary>展示用分组标题（媒体标题 + 版本）。</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>
    /// <c>ready</c>（可执行）/<c>conflict</c>（冲突）/<c>skipped</c>（无需变更）/
    /// <c>running</c>/<c>completed</c>/<c>partial</c>（部分成功）/ <c>failed</c>/
    /// <c>undone</c>/<c>undo_blocked</c>（撤销受阻）。
    /// </summary>
    public string State { get; set; } = "ready";

    /// <summary>冲突或失败原因码（见 <c>MediaOrganizeReasons</c>）；正常为空。</summary>
    public string? Reason { get; set; }

    /// <summary>补充说明（例如具体路径或系统错误，不保证本地化）。</summary>
    public string? Detail { get; set; }

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// 整理计划里的一条文件明细（视频或随片子幕 / NFO），映射 <c>x_media_organize_items</c>。
/// 预览即记录源 / 目标 / 大小 / 修改时间；确认后逐项写「写入意图」与结果，供执行与撤销复核。
/// </summary>
public sealed class MediaOrganizeItem
{
    public long Id { get; set; }

    [JsonPropertyName("batch_id")]
    public long BatchId { get; set; }

    [JsonPropertyName("group_id")]
    public long GroupId { get; set; }

    /// <summary>关联的 <see cref="MediaFile"/> id；字幕 / NFO 不在媒体文件表中，为空。</summary>
    [JsonPropertyName("file_id")]
    public long? FileId { get; set; }

    /// <summary>文件角色：<c>video</c> / <c>subtitle</c> / <c>nfo</c>。</summary>
    public string Role { get; set; } = "video";

    public string Source { get; set; } = string.Empty;

    public string Target { get; set; } = string.Empty;

    public long Size { get; set; }

    /// <summary>源文件修改时间（UTC ticks），用于确认 / 撤销时复核身份。</summary>
    public long Stamp { get; set; }

    /// <summary>所在存储的挂载路径（跨挂载检测与展示用）。</summary>
    public string? Storage { get; set; }

    /// <summary>可用的存储版本标识（存储记录 id + 更新时间）；存储记录不可用时为空。</summary>
    [JsonPropertyName("storage_version")]
    public string? StorageVersion { get; set; }

    /// <summary>
    /// 明细状态：<c>pending</c> / <c>conflict</c> / <c>skipped</c> / <c>moving</c>（已写意图、移动中）/
    /// <c>completed</c> / <c>failed</c> / <c>stopped</c>（组内前项失败未执行）/ <c>restoring</c>（撤销中）/
    /// <c>undone</c> / <c>undo_blocked</c>。
    /// </summary>
    public string State { get; set; } = "pending";

    /// <summary>冲突 / 失败原因码或说明。</summary>
    public string? Error { get; set; }

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
