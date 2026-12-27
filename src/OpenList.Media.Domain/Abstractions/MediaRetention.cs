namespace OpenList.Media.Domain.Abstractions;

/// <summary>
/// 一个条目/文件的保留判定结果（扫描收尾、列表展示、清理预检与提交共用同一口径）。
/// </summary>
public enum MediaRetentionDisposition
{
    /// <summary>仍有可用文件：条目正常可用，不进入清理。</summary>
    Available = 0,
    /// <summary>存在个人数据或人工维护资料：任何清理都不得移除，只能查看原因或重新关联。</summary>
    Protected = 1,
    /// <summary>无法证明资料为纯自动来源：默认保留，仅在待确认视图由管理员明确选择。</summary>
    Review = 2,
    /// <summary>确认缺失、资料可证明为自动且无个人/人工数据：可列为待清理。</summary>
    Eligible = 3,
}

/// <summary>资料链路的来源判定（区分字段值来源与是否存在人工操作证据）。</summary>
public enum MediaProvenance
{
    /// <summary>无法判定（旧库记录、人工匹配与自动匹配在旧字段上不可区分）。</summary>
    Unknown = 0,
    /// <summary>可证明由扫描/刮削自动产生，且链路中没有人工操作。</summary>
    Automatic = 1,
    /// <summary>存在明确的人工维护证据（手工修改、导入、锁定、标签、人工状态等）。</summary>
    Manual = 2,
}

/// <summary>保留判定的稳定原因码（不随界面语言变化，前端按码映射文案）。</summary>
public static class MediaRetentionReasons
{
    /// <summary>至少一个文件仍可读/存在。</summary>
    public const string FileAvailable = "file_available";
    /// <summary>来源暂时不可读，无法判断文件是否存在。</summary>
    public const string AvailabilityUnknown = "availability_unknown";

    /// <summary>收藏。</summary>
    public const string Favorite = "favorite";
    /// <summary>标记已看。</summary>
    public const string Watched = "watched";
    /// <summary>稍后看。</summary>
    public const string WatchLater = "watch_later";
    /// <summary>标记。</summary>
    public const string Flagged = "flagged";
    /// <summary>标记备注。</summary>
    public const string FlagNote = "flag_note";
    /// <summary>个人评分。</summary>
    public const string UserRating = "user_rating";
    /// <summary>条目播放进度。</summary>
    public const string Progress = "progress";
    /// <summary>观看/播放历史。</summary>
    public const string PlayHistory = "play_history";
    /// <summary>播放列表成员关系。</summary>
    public const string Playlist = "playlist";

    /// <summary>分集进度。</summary>
    public const string FileProgress = "file_progress";
    /// <summary>分集已看。</summary>
    public const string FileWatched = "file_watched";
    /// <summary>音轨/字幕偏好。</summary>
    public const string TrackPreference = "track_preference";
    /// <summary>时间点书签。</summary>
    public const string Bookmarks = "bookmarks";
    /// <summary>片头片尾设置。</summary>
    public const string IntroOutro = "intro_outro";

    /// <summary>字段所有权账本含 manual 标记（手填或刻意清空）。</summary>
    public const string ManualMetadata = "manual_metadata";
    /// <summary>条目关联了用户自建标签。</summary>
    public const string ManualTags = "manual_tags";
    /// <summary>自定义字段存在手工填写或导入值。</summary>
    public const string ManualFields = "manual_fields";
    /// <summary>自定义字段被锁定。</summary>
    public const string LockedFields = "locked_fields";
    /// <summary>用户把条目设为忽略（人工状态）。</summary>
    public const string ManualStatus = "manual_status";

    /// <summary>旧库/历史来源无法证明为自动资料。</summary>
    public const string ProvenanceUnknown = "provenance_unknown";
}

/// <summary>
/// 保留判定所需只读事实。由调用方批量读取（文件存在性、个人数据、人工证据、来源推断），
/// 判定本身保持纯函数便于单测与跨入口复用。
/// </summary>
/// <param name="AnyFileAvailable">至少一个文件在来源中存在/可读。</param>
/// <param name="AnyFileUnknown">存在无法确认存在性的文件（来源不可读）。</param>
/// <param name="PersonalReasons">个人数据证据（收藏、进度、历史、偏好等）。</param>
/// <param name="ManualReasons">人工维护证据（手填、导入、锁定、标签等）。</param>
/// <param name="Provenance">资料链路来源判定。</param>
public sealed record MediaRetentionFacts(
    bool AnyFileAvailable,
    bool AnyFileUnknown,
    IReadOnlyList<string> PersonalReasons,
    IReadOnlyList<string> ManualReasons,
    MediaProvenance Provenance);

/// <summary>保留判定的输出：状态、原因码与允许动作。</summary>
/// <param name="Disposition">判定结果。</param>
/// <param name="Reasons">原因码（稳定的英文常量，不随界面语言变化）。</param>
/// <param name="AllowedActions">当前状态下允许的操作标识。</param>
public sealed record MediaRetentionVerdict(
    MediaRetentionDisposition Disposition,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<string> AllowedActions);
