using System.Text.Json.Serialization;
using OpenList.Core.Models;

namespace OpenList.Media.Domain.Abstractions;

/// <summary>
/// 媒体库管理服务：库的创建/更新/删除，以及对当前用户可见的库与条目查询。
/// 采用"全局库 + 路径过滤"模型：库由管理员定义并全局共享元数据，
/// 普通用户仅能访问其 <see cref="User.BasePath"/> 覆盖范围内的库与条目。
/// </summary>
public interface IMediaLibraryService
{
    /// <summary>创建媒体库（需要媒体库管理权限）。</summary>
    Task<Resp<MediaLibrary>> CreateAsync(CreateMediaLibraryReq req, User user, CancellationToken ct = default);
    /// <summary>更新媒体库（需要媒体库管理权限）。</summary>
    Task<Resp> UpdateAsync(long id, UpdateMediaLibraryReq req, User user, CancellationToken ct = default);
    /// <summary>删除媒体库及其全部条目/文件/关联（需要媒体库管理权限）。个人状态一并清理。</summary>
    Task<Resp> DeleteAsync(long id, User user, CancellationToken ct = default);
    /// <summary>列出当前用户可见的媒体库（按 BasePath 过滤）。</summary>
    Task<Resp<List<MediaLibrary>>> ListAsync(User user, CancellationToken ct = default);
    /// <summary>获取单个媒体库（校验当前用户可见性）。</summary>
    Task<Resp<MediaLibrary>> GetAsync(long id, User user, CancellationToken ct = default);
    /// <summary>分页查询库内媒体条目（校验可见性；可按状态/关键字过滤）。</summary>
    Task<Resp<PageResp<MediaItem>>> ListItemsAsync(MediaItemQuery query, User user, CancellationToken ct = default);
    /// <summary>获取单个媒体条目（校验可见性）。</summary>
    Task<Resp<MediaItem>> GetItemAsync(long itemId, User user, CancellationToken ct = default);
    /// <summary>列出条目下的媒体文件。</summary>
    Task<Resp<List<MediaFile>>> ListItemFilesAsync(long itemId, User user, CancellationToken ct = default);
    /// <summary>校验指定用户对某媒体库路径是否可见（私有库只对登录用户可见）。</summary>
    bool CanSeeLibrary(User user, MediaLibrary library);
    /// <summary>
    /// 校验指定用户对某媒体条目是否可见（库可见 + 条目路径在用户根目录范围内）。
    /// <para>
    /// 同步版**只看路径**：库里是否私有要回表查，所以凡是「拿到的只有条目」的接口
    /// （单条详情 / 文件清单 / 创作者）都应该用 <see cref="CanSeeItemAsync"/>。
    /// </para>
    /// </summary>
    bool CanSeeItem(User user, MediaItem item);
    /// <summary>条目可见性（含所属媒体库的公开/私有）。游客对私有库的条目一律不可见。</summary>
    Task<bool> CanSeeItemAsync(User user, MediaItem item, CancellationToken ct = default);
    /// <summary>
    /// 设置单个视频文件是否参与刮削。条目下全部文件都关闭时，整条不再进入自动/单条刮削。
    /// </summary>
    Task<Resp<MediaFile>> SetFileScrapeEnabledAsync(long itemId, long fileId, bool enabled, User user, CancellationToken ct = default);
}

/// <summary>创建媒体库请求。</summary>
public sealed class CreateMediaLibraryReq
{
    /// <summary>媒体库名称。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>媒体库根路径（VFS 绝对路径）。</summary>
    public string Path { get; set; } = string.Empty;
    /// <summary>媒体库类型。</summary>
    public MediaLibraryType Type { get; set; } = MediaLibraryType.Mixed;
    /// <summary>是否参与定时增量扫描。</summary>
    [JsonPropertyName("auto_scan")]
    public bool AutoScan { get; set; } = true;
    /// <summary>是否私有（私有库只对登录用户可见，游客看不到）。</summary>
    [JsonPropertyName("private")]
    public bool Private { get; set; }
    /// <summary>刮削语言（可选）。</summary>
    [JsonPropertyName("metadata_language")]
    public string? MetadataLanguage { get; set; }
    /// <summary>扫描白名单（一行一个正则，相对库根或完整 VFS 路径匹配）；空表示不限制。</summary>
    [JsonPropertyName("include_regexes")]
    public string? IncludeRegexes { get; set; }
    /// <summary>扫描黑名单（一行一个正则，命中即排除，优先于白名单）。</summary>
    [JsonPropertyName("exclude_regexes")]
    public string? ExcludeRegexes { get; set; }
    /// <summary>混合库自定义刮削规则（仅混合库自动刮削使用；空表示不刮削）。</summary>
    [JsonPropertyName("scrape_rules")]
    public MixedScrapeRule[]? ScrapeRules { get; set; }
}

/// <summary>更新媒体库请求。字段为 null 表示不修改。</summary>
public sealed class UpdateMediaLibraryReq
{
    /// <summary>新名称。</summary>
    public string? Name { get; set; }
    /// <summary>新类型。</summary>
    public MediaLibraryType? Type { get; set; }
    /// <summary>是否参与定时增量扫描。</summary>
    [JsonPropertyName("auto_scan")]
    public bool? AutoScan { get; set; }
    /// <summary>是否私有（null 表示不修改）。</summary>
    [JsonPropertyName("private")]
    public bool? Private { get; set; }
    /// <summary>刮削语言。</summary>
    [JsonPropertyName("metadata_language")]
    public string? MetadataLanguage { get; set; }
    /// <summary>扫描白名单（一行一个正则）；null 表示不修改，空串表示清除。</summary>
    [JsonPropertyName("include_regexes")]
    public string? IncludeRegexes { get; set; }
    /// <summary>扫描黑名单（一行一个正则）；null 表示不修改，空串表示清除。</summary>
    [JsonPropertyName("exclude_regexes")]
    public string? ExcludeRegexes { get; set; }
    /// <summary>混合库自定义刮削规则；null 表示不修改，空数组表示清空（混合库不再刮削）。</summary>
    [JsonPropertyName("scrape_rules")]
    public MixedScrapeRule[]? ScrapeRules { get; set; }
}

/// <summary>媒体条目分页查询。</summary>
public sealed class MediaItemQuery
{
    public string? FieldSort { get; set; }
    public bool FieldDescending { get; set; }
    public Dictionary<string, string>? Filters { get; set; }
    public string? Field { get; set; }
    public string? FieldValue { get; set; }
    /// <summary>媒体库 id。</summary>
    [JsonPropertyName("library_id")]
    public long LibraryId { get; set; }
    /// <summary>
    /// 限定条目类型（空或 null 表示不限）。Jellyfin 兼容层按 <c>IncludeItemTypes</c> 传入
    /// （Movie / TvShow），确保分页与总数在过滤后仍一致。
    /// </summary>
    [JsonPropertyName("types")]
    public List<MediaLibraryType>? Types { get; set; }
    /// <summary>页码，从 1 开始。</summary>
    public int Page { get; set; } = 1;
    /// <summary>每页条数。</summary>
    [JsonPropertyName("per_page")]
    public int PerPage { get; set; } = 30;
    /// <summary>按刮削状态过滤，可为空（全部）。</summary>
    public MediaItemStatus? Status { get; set; }
    /// <summary>
    /// 按<em>当前用户的个人状态</em>过滤，可为空（不限）。取值：
    /// <c>fresh</c>（未看）/ <c>played</c>（看过）/ <c>flagged</c>（已标记）/
    /// <c>later</c>（稍后看）/ <c>favorite</c>（收藏）/ <c>in-progress</c>（在看）。
    /// 口径与 Peach 的 <c>?state=</c> 一致，未知取值视作不限。
    /// </summary>
    [JsonPropertyName("state")]
    public string? State { get; set; }
    /// <summary>标题关键字，可为空。</summary>
    public string? Keyword { get; set; }
    /// <summary>按题材过滤（命中 <see cref="MediaItem.Genres"/> 中任一项即可），可为空。</summary>
    public string? Genre { get; set; }
    /// <summary>
    /// 多选题材（任意命中即可，OR 语义）。筛选条的多选 chips 用它；
    /// 与 <see cref="Genre"/> 同时给出时两者都生效（AND）。
    /// </summary>
    public List<string>? Genres { get; set; }
    /// <summary>多选年份（任意命中即可，OR 语义）；与 <see cref="YearFrom"/> / <see cref="YearTo"/> 同时给出时都生效。</summary>
    public List<int>? Years { get; set; }
    /// <summary>发行年份下界（含），可为空。</summary>
    [JsonPropertyName("year_from")]
    public int? YearFrom { get; set; }
    /// <summary>发行年份上界（含），可为空。</summary>
    [JsonPropertyName("year_to")]
    public int? YearTo { get; set; }
    /// <summary>源站评分下界（含），可为空。</summary>
    [JsonPropertyName("rating_min")]
    public double? RatingMin { get; set; }
    /// <summary>只返回与该创作者关联的条目，可为空。</summary>
    [JsonPropertyName("person_id")]
    public long? PersonId { get; set; }
    /// <summary>只返回属于该片商的条目，可为空。</summary>
    [JsonPropertyName("studio_id")]
    public long? StudioId { get; set; }
    /// <summary>只返回属于该系列的条目，可为空。</summary>
    [JsonPropertyName("series_id")]
    public long? SeriesId { get; set; }
    /// <summary>
    /// 排序字段：<c>title</c>（默认）/ <c>year</c> / <c>rating</c> / <c>created</c> / <c>updated</c> /
    /// <c>favorited</c>（按当前用户收藏时间；未收藏的排后面）。
    /// 认不出的值按 <c>title</c> 处理。
    /// </summary>
    [JsonPropertyName("sort")]
    public string? Sort { get; set; }
    /// <summary>
    /// 是否倒序。未指定时：<c>year</c> / <c>rating</c> / <c>created</c> / <c>updated</c> / <c>favorited</c>
    /// 倒序（最新最高在前），<c>title</c> 升序。
    /// </summary>
    [JsonPropertyName("desc")]
    public bool? Desc { get; set; }
}
