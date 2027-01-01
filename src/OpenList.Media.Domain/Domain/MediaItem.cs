using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;

namespace OpenList.Media.Domain;

public enum MediaAvailability { Unverified, Available, Missing }

/// <summary>Directory work has its existing path; schema-only Standalone has none.
/// Standalone is not a creation or read capability by itself.</summary>
public enum MediaWorkOrigin { Directory = 0, Standalone = 1 }

public sealed class MediaMaintenanceEvidence
{
    public long Id { get; set; }
    public long ItemId { get; set; }
    public string Kind { get; set; } = "";
    public string? FieldKey { get; set; }
    public DateTimeOffset RecordedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// 媒体条目的刮削匹配状态。
/// </summary>
public enum MediaItemStatus : int
{
    /// <summary>待刮削（扫描发现，尚未匹配元数据）。</summary>
    Pending = 0,
    /// <summary>已匹配（已有元数据 provider 的确认结果）。</summary>
    Matched = 1,
    /// <summary>未匹配（刮削过但没有可靠结果，可人工修正）。</summary>
    Unmatched = 2,
    /// <summary>已忽略（用户标记不再刮削）。</summary>
    Ignored = 3,
    /// <summary>
    /// 候选（番号来源链只拿到单源社区结果，置信度低于复核阈值）：
    /// 元数据未写入条目、未写盘，只存 <see cref="MediaItem.CandidateJson"/> 等待人工通过或拒绝。
    /// </summary>
    Candidate = 4,
}

/// <summary>
/// 媒体条目（一部电影或一部剧集），映射数据库 x_media_items 表。
/// 元数据全局共享：同一媒体库内所有用户看到同一份刮削结果，
/// 个人收藏/进度等状态存于 <see cref="UserMediaState"/>。
/// </summary>
public sealed class MediaItem
{
    [NotMapped,JsonPropertyName("graph_managed"),JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public bool? GraphManaged { get; set; }
    [NotMapped,JsonPropertyName("graph_libraries"),JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<MediaGraphLibraryView>? GraphLibraries { get; set; }

    // Additional source records are canonical identities, but read-only until every consumer is migrated.
    [JsonIgnore] public long? SourceRootDraftId { get; set; }
    [JsonIgnore] public string? SourceRootIdentity { get; set; }
    [JsonIgnore] public long? SourceRootVersion { get; set; }
    [JsonIgnore] public string? SourceRootGeneration { get; set; }
    [NotMapped, JsonPropertyName("additional_read_only")] public bool AdditionalReadOnly => SourceRootDraftId.HasValue;
    // 撤销归类时恢复原类型和原条目，保留手工资料、收藏及播放列表关联。
    [JsonIgnore] public MediaLibraryType? TypeBeforeGrouping { get; set; }
    [JsonIgnore] public bool Folded { get; set; }
    [JsonIgnore] public string? ScrapeIssue { get; set; }
    /// <summary>
    /// 待确认的刮削候选（JSON，<see cref="Abstractions.MediaScrapeCandidate"/>）。
    /// 只有 <see cref="MediaItemStatus.Candidate"/> 状态有值；通过后清空。
    /// </summary>
    [JsonIgnore] public string? CandidateJson { get; set; }
    [JsonIgnore] public Abstractions.MediaProvenance Provenance { get; set; }
    [JsonIgnore] public long Revision { get; set; }
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    [JsonPropertyName("card_title")]
    public string? CardTitle { get; set; }

    /// <summary>媒体条目主键。</summary>
    public long Id { get; set; }
    /// <summary>所属媒体库 id。</summary>
    [JsonPropertyName("library_id")]
    public long LibraryId { get; set; }
    /// <summary>条目类型（与 <see cref="MediaLibraryType"/> 对齐，Mixed 库在扫描时判定）。</summary>
    public MediaLibraryType Type { get; set; }
    /// <summary>标题（刮削后为规范标题）。</summary>
    public string Title { get; set; } = string.Empty;
    /// <summary>原始标题（原文名），可为空。</summary>
    [JsonPropertyName("original_title")]
    public string? OriginalTitle { get; set; }
    /// <summary>发行年份，可为空。</summary>
    public int? Year { get; set; }
    /// <summary>TMDB id（字符串形态存储，便于后续兼容其他 provider）。</summary>
    [JsonPropertyName("tmdb_id")]
    public string? TmdbId { get; set; }
    /// <summary>
    /// 番号（生产编号，如 <c>MIDE-883</c>），可为空。
    /// 扫描期从目录/文件名解析（Media 域的 MediaNaming.ExtractCode），
    /// 刮削期由 code provider 确认；是番号域的主要检索键。
    /// </summary>
    [JsonPropertyName("code")]
    public string? Code { get; set; }
    /// <summary>所属片商 id（x_media_studios），可为空。</summary>
    [JsonPropertyName("studio_id")]
    public long? StudioId { get; set; }
    /// <summary>所属系列 id（x_media_series），可为空。</summary>
    [JsonPropertyName("series_id")]
    public long? SeriesId { get; set; }
    /// <summary>
    /// 元数据来源：扫描期 NFO/海报识别为 <c>local</c>，TMDB 刮削为 <c>tmdb</c>；
    /// 尚无元数据时为空。后续接入新 provider 时新增取值。
    /// </summary>
    [JsonPropertyName("metadata_provider")]
    public string? MetadataProvider { get; set; }
    /// <summary>简介。</summary>
    public string? Overview { get; set; }
    /// <summary>海报路径（VFS 内写回的 poster 文件路径，或外部 URL）。</summary>
    [JsonPropertyName("poster_path")]
    public string? PosterPath { get; set; }
    /// <summary>背景图路径（fanart/backdrop）。</summary>
    [JsonPropertyName("backdrop_path")]
    public string? BackdropPath { get; set; }
    [NotMapped, JsonPropertyName("poster_available"), JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public bool? PosterAvailable { get; set; }
    [NotMapped, JsonPropertyName("backdrop_available"), JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public bool? BackdropAvailable { get; set; }
    // Presentation hints only; raw reads still prove current evidence and ACL.
    [NotMapped, JsonPropertyName("content_protected"), JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public bool? ContentProtected { get; set; }
    [NotMapped, JsonPropertyName("published_subtitles_available"), JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public bool? PublishedSubtitlesAvailable { get; set; }
    [NotMapped, JsonPropertyName("published_danmaku_available"), JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public bool? PublishedDanmakuAvailable { get; set; }
    /// <summary>源站评分（0-10），可为空。</summary>
    public double? Rating { get; set; }
    /// <summary>
    /// 类型标签的落库列（JSON 数组字符串，如 <c>["剧情","科幻"]</c>）。
    /// 对外仍是字符串形态（API 字段 <c>genres</c>），集合语义走 <see cref="Genres"/>。
    /// </summary>
    [JsonPropertyName("genres")]
    public string? GenresJson { get; set; }
    /// <summary>
    /// 题材标签的强类型只读视图。不映射成列（见 Infrastructure 的
    /// <c>MediaModelConfiguration</c>），避免每个调用方各自解析 JSON。
    /// </summary>
    [NotMapped]
    [JsonIgnore]
    public IReadOnlyList<string> Genres => MediaGenres.Parse(GenresJson);
    /// <summary>是否含有指定题材（忽略大小写）。</summary>
    public bool HasGenre(string genre) => MediaGenres.Matches(GenresJson, genre);
    /// <summary>整体替换题材集合；空集合会把列置空。</summary>
    public void SetGenres(IEnumerable<string>? genres) => GenresJson = MediaGenres.Serialize(genres);
    /// <summary>
    /// 字段所有权账本（JSON 对象字符串，如 <c>{"title":"manual","year":"nfo"}</c>）。
    /// 刮削只覆盖优先级不高于自己的字段，见 <see cref="MediaFieldOwners"/>。
    /// </summary>
    [JsonPropertyName("field_owners")]
    public string? FieldOwnersJson { get; set; }
    /// <summary>所有权账本的只读视图（不映射成列）。</summary>
    [NotMapped]
    [JsonIgnore]
    public IReadOnlyDictionary<string, string> FieldOwners => MediaFieldOwners.Parse(FieldOwnersJson);
    /// <summary>刮削匹配置信度（0–1）；人工匹配为 1，自动匹配按标题相似度计算，空表示未知。</summary>
    [JsonPropertyName("match_confidence")]
    public double? MatchConfidence { get; set; }
    /// <summary>待确认候选的只读视图（不映射成列），管理台复核页据此展示与通过/拒绝。</summary>
    [NotMapped]
    [JsonPropertyName("candidate")]
    public Abstractions.MediaScrapeCandidate? Candidate
        => string.IsNullOrWhiteSpace(CandidateJson)
            ? null
            : System.Text.Json.JsonSerializer.Deserialize<Abstractions.MediaScrapeCandidate>(CandidateJson);
    /// <summary>刮削匹配状态。</summary>
    public MediaItemStatus Status { get; set; } = MediaItemStatus.Pending;
    /// <summary>条目根目录（VFS 标准化绝对路径）。同一库内唯一。</summary>
    [JsonPropertyName("directory_path")]
    public string? DirectoryPath { get; set; } = string.Empty;
    // Schema-only marker: existing DTO and directory behavior stay unchanged.
    // No public creation API or setter exposes standalone work at this stage.
    [JsonIgnore] public MediaWorkOrigin WorkOrigin { get; private set; } = MediaWorkOrigin.Directory;
    // Domain factory only: no public setter and no VFS path inference. The
    // isolated management command owns authorization and history-ID checks.
    public static MediaItem NewStandaloneMetadata(long libraryId,MediaLibraryType type,string title,string? originalTitle,int? year,string? overview,DateTimeOffset now)
    {
        // Only fields explicitly supplied on creation receive manual ownership.
        var owners = new Dictionary<string,string>(StringComparer.Ordinal) { ["title"] = MediaFieldOwners.Manual };
        if (originalTitle != null) owners["original_title"] = MediaFieldOwners.Manual;
        if (year != null) owners["year"] = MediaFieldOwners.Manual;
        if (overview != null) owners["overview"] = MediaFieldOwners.Manual;
        return new(){LibraryId=libraryId,Type=type,Title=title,OriginalTitle=originalTitle,Year=year,Overview=overview,
            WorkOrigin=MediaWorkOrigin.Standalone,DirectoryPath=null,Status=MediaItemStatus.Ignored,
            Revision=1,CreatedAt=now,UpdatedAt=now,FieldOwnersJson=MediaFieldOwners.Serialize(owners)};
    }
    /// <summary>创建时间。</summary>
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>更新时间。</summary>
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// 媒体文件（条目下的具体视频文件），映射数据库 x_media_files 表。
/// 一个条目可含多个文件（多版本、多集）。
/// </summary>
public sealed class MediaFile
{
    [NotMapped,JsonPropertyName("unit_id"),JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public Guid? UnitId { get; set; }
    [NotMapped,JsonPropertyName("version_label"),JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? VersionLabel { get; set; }
    [NotMapped,JsonPropertyName("segment"),JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public int? Segment { get; set; }

    // Additional source records are canonical identities, but read-only until every consumer is migrated.
    [JsonIgnore] public long? SourceRootDraftId { get; set; }
    [JsonIgnore] public string? SourceRootIdentity { get; set; }
    [JsonIgnore] public long? SourceRootVersion { get; set; }
    [JsonIgnore] public string? SourceRootGeneration { get; set; }
    [NotMapped, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Season { get; set; }
    [NotMapped, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Episode { get; set; }
    [NotMapped, JsonPropertyName("published_sprite_available"), JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public bool? PublishedSpriteAvailable { get; set; }
    [NotMapped, JsonPropertyName("published_transport_available"), JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public bool? PublishedTransportAvailable { get; set; }
    [NotMapped, JsonPropertyName("published_transcode_available"), JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public bool? PublishedTranscodeAvailable { get; set; }
    [NotMapped, JsonPropertyName("published_hls_available"), JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public bool? PublishedHlsAvailable { get; set; }
    public MediaAvailability Availability { get; set; }
    public DateTimeOffset? MissingSince { get; set; }
    [JsonIgnore] public string? LastVerifiedRunId { get; set; }
    [JsonIgnore] public long Revision { get; set; }
    [JsonIgnore] public Abstractions.MediaRetentionDisposition? Disposition { get; set; }
    [JsonIgnore] public string? RetentionReasons { get; set; }
    /// <summary>媒体文件主键。</summary>
    public long Id { get; set; }
    /// <summary>所属媒体条目 id。</summary>
    [JsonPropertyName("item_id")]
    public long ItemId { get; set; }
    /// <summary>文件 VFS 标准化绝对路径（全局唯一，用于增量扫描判定）。</summary>
    public string Path { get; set; } = string.Empty;
    /// <summary>文件大小（字节）。</summary>
    public long Size { get; set; }
    /// <summary>时长（秒），可为空（未探测）。</summary>
    [JsonPropertyName("duration_seconds")]
    public int? DurationSeconds { get; set; }
    /// <summary>分辨率描述（如 "1920x1080"），可为空（未探测）。</summary>
    public string? Resolution { get; set; }
    /// <summary>
    /// 是否参与刮削（默认 true）。关闭后该视频文件不再进入自动刮削的候选；
    /// 当条目下全部文件都关闭时，整条不再被批量/单条刮削。
    /// </summary>
    [JsonPropertyName("scrape_enabled")]
    public bool ScrapeEnabled { get; set; } = true;
    /// <summary>创建时间。</summary>
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed record MediaGraphLibraryView(long Id,string Name);
