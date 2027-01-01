using System.Text.Json.Serialization;
using OpenList.Core.Models;

namespace OpenList.Media.Domain.Abstractions;

/// <summary>
/// 文件级观看状态服务：回答「这一集看到哪了、看完没」。
///
/// <para>
/// 与 <see cref="IUserMediaStateService"/> 的区别只在粒度：条目级状态用于收藏/评分/聚合进度，
/// 文件级状态用于**按文件续播**（多集、分段影片、同片多版本）。两者不是派生关系 ——
/// 条目进度是「这部片看到哪」，文件进度是「这一集看到哪」，一条多集条目上它们天然不同。
/// </para>
/// </summary>
public interface IUserMediaFileStateService
{
    /// <summary>取某个条目下当前用户的全部文件状态（没有播过的文件不会出现在结果里）。</summary>
    Task<Resp<List<UserMediaFileState>>> ListAsync(long itemId, User user, CancellationToken ct = default);

    /// <summary>
    /// 显式写回某个文件的观看状态（位置 / 已看 / 首选音字幕轨）。
    /// 心跳也会更新位置（见 <see cref="IWatchSessionService.ReportAsync"/>），
    /// 这个接口用于「手动标记已看」「换轨后记住选择」这类没有心跳的场合。
    /// </summary>
    Task<Resp<UserMediaFileState>> UpdateAsync(
        long fileId, UpdateFileWatchStateReq req, User user, CancellationToken ct = default);
}

/// <summary>显式写回文件观看状态。所有字段可空：只改传了的那些。</summary>
public sealed class UpdateFileWatchStateReq
{
    // Required for experimental unit progress changes; zero means no existing unit progress.
    [JsonPropertyName("expected_unit_revision")]
    public long? ExpectedUnitRevision { get; set; }

    /// <summary>播放位置（秒）。</summary>
    [JsonPropertyName("position_seconds")]
    public long? PositionSeconds { get; set; }

    /// <summary>片长（秒）。</summary>
    [JsonPropertyName("duration_seconds")]
    public long? DurationSeconds { get; set; }

    /// <summary>是否已看完。</summary>
    public bool? Watched { get; set; }

    /// <summary>首选音轨（流下标或语言标签）。</summary>
    [JsonPropertyName("audio_track")]
    public string? AudioTrack { get; set; }

    /// <summary>首选字幕轨（流下标或语言标签）。</summary>
    [JsonPropertyName("subtitle_track")]
    public string? SubtitleTrack { get; set; }
}
