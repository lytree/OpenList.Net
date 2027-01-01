using System.Text.Json.Serialization;

namespace OpenList.Media.Domain;

/// <summary>
/// 用户对**单个媒体文件**的观看状态，映射数据库 x_user_media_file_states 表。
///
/// <para>
/// 为什么要有这张表：<see cref="UserMediaState"/> 是按条目存的，一个条目下面可能有多集、
/// 分段影片或同一部片的不同版本 —— 只有条目级进度时，「继续观看」只能给第一个文件续播，
/// 第二集永远从 0 开始；反过来把条目进度抄给每个文件，又会让所有集都从同一个位置起播。
/// </para>
/// <para>
/// 分工（与方案 §3.4 一致）：
/// </para>
/// <list type="bullet">
/// <item><see cref="MediaItem"/> / <see cref="UserMediaState"/>：收藏、评分、聚合观看状态 —— 回答「这部片」。 </item>
/// <item>本表：文件、位置、时长、已看、最后活动时间、首选音字幕轨 —— 回答「这一集」。 </item>
/// <item><see cref="MediaWatchSession"/>：设备、会话、事件、实际观看时长 —— 回答「这一次播放」。 </item>
/// </list>
/// </summary>
public sealed class UserMediaFileState
{
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    [JsonPropertyName("unit_id"),JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public Guid? UnitId { get; set; }
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    [JsonPropertyName("unit_revision"),JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public long? UnitRevision { get; set; }

    /// <summary>主键。</summary>
    public long Id { get; set; }

    /// <summary>用户 id。</summary>
    [JsonPropertyName("user_id")]
    public long UserId { get; set; }

    /// <summary>媒体条目 id（冗余一列，列表按条目一次查完，不必 join media_files）。</summary>
    [JsonPropertyName("item_id")]
    public long ItemId { get; set; }

    /// <summary>媒体文件 id（<see cref="MediaFile.Id"/>）。</summary>
    [JsonPropertyName("file_id")]
    public long FileId { get; set; }

    /// <summary>最后上报的播放位置（秒）。</summary>
    [JsonPropertyName("position_seconds")]
    public long PositionSeconds { get; set; }

    /// <summary>最后上报的片长（秒），可为空。播放器报的比扫描期探测的更可信。</summary>
    [JsonPropertyName("duration_seconds")]
    public long? DurationSeconds { get; set; }

    /// <summary>
    /// 这个文件是否已看完。
    /// <para>
    /// 「播完一集只结束这一集」：条目上的 <see cref="UserMediaState.Watched"/> 仍由前端在整条结束时标记，
    /// 这里的 true 只说明这一集看完了 —— 多集条目据此推荐下一集。
    /// </para>
    /// </summary>
    public bool Watched { get; set; }

    /// <summary>首选音轨（流下标或语言标签，客户端自定），可为空。</summary>
    [JsonPropertyName("audio_track")]
    public string? AudioTrack { get; set; }

    /// <summary>首选字幕轨（同上），可为空。</summary>
    [JsonPropertyName("subtitle_track")]
    public string? SubtitleTrack { get; set; }

    /// <summary>最后一次上报时间，可为空（只有读过状态、没播过的文件不会有值）。</summary>
    [JsonPropertyName("last_played_at")]
    public DateTimeOffset? LastPlayedAt { get; set; }

    /// <summary>更新时间。</summary>
    [JsonPropertyName("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }
}
