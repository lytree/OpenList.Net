using System.Text.Json.Serialization;

namespace OpenList.Media.Domain;

/// <summary>
/// 媒体库类型。数值需与前端/数据库约定一致。
/// </summary>
public enum MediaLibraryType : int
{
    /// <summary>电影库（自动刮削恒走 TMDB movie 接口）。</summary>
    Movie = 0,
    /// <summary>剧集库（自动刮削恒走 TMDB tv 接口）。</summary>
    TvShow = 1,
    /// <summary>混合库（按目录结构判定条目类型；自动刮削仅走自定义 <see cref="MediaLibrary.ScrapeRules"/>，未命中规则不刮削）。</summary>
    Mixed = 2,
    /// <summary>番号库（条目按番号走来源链，不走 TMDB）。</summary>
    Code = 3,
}

/// <summary>
/// 媒体库实体，映射数据库 x_media_libraries 表。
/// 媒体库是全局资源：仅管理员（或具有媒体库管理权限位的用户）可创建/删除，
/// 普通用户按各自 <see cref="User.BasePath"/> 过滤后看到子集（全局库 + 路径过滤模型）。
/// </summary>
public sealed class MediaLibrary
{
    [JsonIgnore] public string? SeriesFoldersJson { get; set; }
    /// <summary>混合库自定义刮削规则的数据库存储 JSON（对 API 暴露结构化 <see cref="ScrapeRules"/>）。</summary>
    [JsonIgnore] public string? ScrapeRulesJson { get; set; }
    /// <summary>
    /// 混合库自定义刮削规则（有序，首条命中生效；仅混合库自动刮削使用）。
    /// 非持久化属性，EF 映射在 MediaModelConfiguration 中 Ignore。
    /// </summary>
    [JsonPropertyName("scrape_rules")]
    public MixedScrapeRule[] ScrapeRules
    {
        get => MixedScrapeRules.Parse(ScrapeRulesJson);
        set => ScrapeRulesJson = MixedScrapeRules.Serialize(value);
    }
    /// <summary>媒体库主键。</summary>
    public long Id { get; set; }
    /// <summary>媒体库名称（展示用）。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>媒体库根路径（VFS 标准化绝对路径，例如 "/media/movies"）。</summary>
    public string Path { get; set; } = string.Empty;
    /// <summary>Non-reusable identity of this primary root. The public library DTO deliberately hides it.</summary>
    [JsonIgnore] public string RootIdentity { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>Version of the effective primary-root indexing contract; independent of UI metadata.</summary>
    [JsonIgnore] public long RootVersion { get; set; } = 1;
    /// <summary>媒体库类型。</summary>
    public MediaLibraryType Type { get; set; } = MediaLibraryType.Mixed;
    /// <summary>是否参与定时增量扫描。</summary>
    [JsonPropertyName("auto_scan")]
    public bool AutoScan { get; set; } = true;
    /// <summary>
    /// 是否私有：私有库（含其下全部条目、海报、文件清单）**只对已登录用户可见**，
    /// 游客在列表 / 首页 / 聚合统计里都看不到它，直接访问条目 id 也给 404。
    /// <para>
    /// 为什么把开关放在「库」这一级而不是单个条目：媒体库天然就是「一批资源的集合」
    /// （家庭录像 / 私人收藏 / 需要上锁的分区），逐个条目打勾既没有界面承载，也会出现
    /// 「同一个库里公开一半私有一半」这种谁也说不清的口径。默认 false = 公开，
    /// 与站点「媒体门面默认对外开放」的定位一致，升级后既有库的行为不变。
    /// </para>
    /// </summary>
    [JsonPropertyName("private")]
    public bool Private { get; set; }
    /// <summary>
    /// 回收站目录（VFS 路径，可为空 = 直接删除）。开启后，从这个库里删除**文件**默认走
    /// <c>移动</c> 而不是 <c>删除</c>，由留存任务按 <c>media_trash_retention_days</c> 定期清空。
    /// 只影响文件操作；数据库行的删除不受它约束。
    /// </summary>
    [JsonPropertyName("trash_directory")]
    public string? TrashDirectory { get; set; }
    /// <summary>刮削元数据语言（如 "zh-CN"），为空时使用全局设置。</summary>
    [JsonPropertyName("metadata_language")]
    public string? MetadataLanguage { get; set; }
    /// <summary>
    /// 扫描白名单：每行一个正则，按**相对库根**或**完整 VFS 路径**匹配视频文件
    /// （例如 <c>^/Movies/</c> 或 <c>^/media/Movies/</c>），任一命中即可。
    /// 非空时只有命中任一白名单的视频文件才会入库；为空表示不限制。非法正则会在保存时被拒绝。
    /// </summary>
    [JsonPropertyName("include_regexes")]
    public string? IncludeRegexes { get; set; }
    /// <summary>
    /// 扫描黑名单：每行一个正则，匹配口径同上；命中即排除，优先于白名单。
    /// 重新扫描后被排除的既有条目会与其他「已消失文件」一样被清理。
    /// </summary>
    [JsonPropertyName("exclude_regexes")]
    public string? ExcludeRegexes { get; set; }
    /// <summary>创建者用户 id。</summary>
    [JsonPropertyName("created_by")]
    public long CreatedBy { get; set; }
    /// <summary>最近一次扫描完成时间，可为空（从未扫描）。</summary>
    [JsonPropertyName("last_scan_at")]
    public DateTimeOffset? LastScanAt { get; set; }
    /// <summary>创建时间。</summary>
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>更新时间。</summary>
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// 媒体库扫描历史，映射数据库 x_media_scan_logs 表。
/// 每次扫描（全量/增量）写一行，用于管理界面展示与增量游标排查。
/// </summary>
public sealed class MediaScanLog
{
    public string? RunId { get; set; }
    /// <summary>Primary-root identity/version actually traversed; legacy logs deliberately remain null.</summary>
    [JsonPropertyName("root_identity")] public string? RootIdentity { get; set; }
    [JsonPropertyName("root_version")] public long? RootVersion { get; set; }
    /// <summary>Per-root completed traversal evidence. Never synthesize this for legacy logs.</summary>
    [JsonIgnore] public string? RootCoverageJson { get; set; }
    public string? Scope { get; set; }
    public string? Coverage { get; set; }
    public string? FailureCode { get; set; }
    public string? FailurePath { get; set; }
    public int MissingCount { get; set; }
    public int ProtectedCount { get; set; }
    public int ReviewCount { get; set; }
    /// <summary>扫描记录主键。</summary>
    public long Id { get; set; }
    /// <summary>所属媒体库 id。</summary>
    [JsonPropertyName("library_id")]
    public long LibraryId { get; set; }
    /// <summary>关联的后台任务 id（<c>ITaskService</c> 任务），可为空（同步小扫描）。</summary>
    [JsonPropertyName("task_id")]
    public string? TaskId { get; set; }
    /// <summary>本次新增的媒体文件数。</summary>
    public int Added { get; set; }
    /// <summary>本次更新的媒体文件数。</summary>
    public int Updated { get; set; }
    /// <summary>本次移除的媒体文件数（源文件已不存在）。</summary>
    public int Removed { get; set; }
    /// <summary>错误信息，可为空（成功）。</summary>
    public string? Error { get; set; }
    /// <summary>扫描开始时间。</summary>
    [JsonPropertyName("started_at")]
    public DateTimeOffset StartedAt { get; set; }
    /// <summary>扫描结束时间，可为空（进行中）。</summary>
    [JsonPropertyName("finished_at")]
    public DateTimeOffset? FinishedAt { get; set; }
}
