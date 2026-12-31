using OpenList.Core.Models;
using System.Text.Json.Serialization;

namespace OpenList.Media.Domain.Abstractions;

/// <summary>
/// 媒体元数据服务：调度刮削（搜索→确认→写回），把 provider 结果落到
/// x_media_items / x_media_persons，并生成 Kodi 兼容 NFO 与海报文件写回 VFS
/// （与 Jellyfin 等媒体中心直接互通）。
/// </summary>
public interface IMediaMetadataService
{
    /// <summary>
    /// 刮削单个条目（自动搜索最佳匹配并写回）。
    /// <paramref name="providerName"/> 显式指定 provider（如 <c>tmdb</c> / <c>code</c>）；
    /// 省略时按所属库类型自动选择：Movie / TvShow 恒走 TMDB，Code 恒走番号来源链，
    /// Mixed 按库上自定义刮削规则（<c>ScrapeRules</c>）路由，未命中规则或命中 none 规则时不刮削（返回 400）。
    /// <paramref name="fileId"/> 指定「只针对这一个视频文件」时，检索用的标题/年份/番号改从
    /// 文件名解析（目录名是「新建文件夹」这类垃圾名、文件名才靠谱时，这是唯一的修正入口）。
    /// </summary>
    Task<Resp<MediaItem>> ScrapeItemAsync(
        long itemId, User user, string? providerName = null, long? fileId = null, CancellationToken ct = default);

    /// <summary>
    /// 刮削「手动选中的若干条目」（后台任务化，立即返回批次键）。
    /// <para>
    /// 与 <see cref="ScrapeLibraryAsync"/> 的区别：库批量只挑 Pending 条目，选中批次**不看状态**
    /// —— 用户明确点了几条就是想重刮它们（复核页发现匹配错了正是这个场景）。
    /// 同一批内的条目逐条处理、间隔 250ms，进度用 <see cref="GetScrapeRunAsync"/> 轮询。
    /// </para>
    /// </summary>
    Task<Resp<MediaScrapeLaunch>> ScrapeItemsAsync(
        IReadOnlyList<long> itemIds, User user, string? providerName = null, CancellationToken ct = default);

    /// <summary>查一次选中批次的运行态（前端提交后轮询进度）。</summary>
    Task<Resp<MediaScrapeRunStatus>> GetScrapeRunAsync(string runKey, CancellationToken ct = default);

    /// <summary>
    /// 可用的刮削源及其配置状态。
    /// <para>
    /// 「能选哪些源」必须由后端回答而不是前端写死：TMDB 要 api key、番号域要至少启用一家来源，
    /// 没配置的源在下拉框里应当置灰并说明原因，而不是让用户选完才收到 400。
    /// </para>
    /// </summary>
    Task<Resp<List<MediaScrapeSource>>> ListScrapeSourcesAsync(User user, CancellationToken ct = default);
    /// <summary>用人工指定的 provider 条目 id 修正匹配并写回。</summary>
    Task<Resp<MediaItem>> MatchItemAsync(long itemId, string providerId, User user, CancellationToken ct = default);

    /// <summary>
    /// 通过待确认的刮削候选：把 <see cref="MediaItem.CandidateJson"/> 里的候选快照正式写入条目、
    /// 写回 NFO 与图片，置信度记 1（人工确认），状态置为已匹配。
    /// </summary>
    Task<Resp<MediaItem>> ApproveCandidateAsync(long itemId, User user, CancellationToken ct = default);
    /// <summary>
    /// 批量刮削库内所有待处理条目（后台任务化，立即返回）。
    /// 同一库同时只允许一轮：已在跑时返回 409，没有待刮削条目时返回 400。
    /// </summary>
    Task<Resp> ScrapeLibraryAsync(long libraryId, User user, CancellationToken ct = default);
    /// <summary>
    /// 中止正在跑的一轮整库刮削。
    /// <para>
    /// 已刮削的条目都已在 <see cref="ScrapeLibraryAsync"/> 的循环里逐条落库，
    /// 剩下的仍为 Pending —— 之后再点「整库刮削」会自然从断点继续。
    /// 没有正在跑的一轮时返回 400。
    /// </para>
    /// </summary>
    Task<Resp> CancelScrapeAsync(long libraryId, User user, CancellationToken ct = default);
    /// <summary>
    /// 各库的刮削状态（管理台「整库刮削」按钮的数据源）。
    /// 一次返回全部可见库，而不是按库逐个查 —— 管理台 2.5 秒轮询一次，
    /// 逐库请求会有 N 倍开销。
    /// </summary>
    Task<Resp<List<MediaScrapeStatus>>> ListScrapeTasksAsync(User user, CancellationToken ct = default);
    /// <summary>列出条目的创作者（聚合视图数据源）。</summary>
    Task<Resp<List<MediaItemPersonCredit>>> ListItemCreditsAsync(long itemId, User user, CancellationToken ct = default);
    /// <summary>创作者聚合：按创作者列出其名下条目（当前用户可见范围内）。</summary>
    Task<Resp<PersonAggregate>> GetPersonAsync(long personId, User user, CancellationToken ct = default);
}

/// <summary>条目的创作者条目（含创作者信息）。</summary>
public sealed class MediaItemPersonCredit
{
    /// <summary>创作者 id。</summary>
    public long PersonId { get; set; }
    /// <summary>姓名。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>头像路径。</summary>
    public string? ProfilePath { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public bool? ProfileAvailable { get; set; }
    /// <summary>角色类型。</summary>
    public string Role { get; set; } = string.Empty;
    /// <summary>饰演角色名。</summary>
    public string? Character { get; set; }
    /// <summary>演员表排序。</summary>
    public int Order { get; set; }
}

/// <summary>创作者聚合视图。</summary>
public sealed class PersonAggregate
{
    /// <summary>创作者信息。</summary>
    public MediaPerson Person { get; set; } = new();
    /// <summary>名下条目（含参与角色）。</summary>
    public List<PersonAggregateItem> Items { get; set; } = [];
}

/// <summary>创作者名下的一条作品。</summary>
public sealed class PersonAggregateItem
{
    /// <summary>媒体条目。</summary>
    public MediaItem Item { get; set; } = new();
    /// <summary>参与角色类型。</summary>
    public string Role { get; set; } = string.Empty;
    /// <summary>饰演角色名。</summary>
    public string? Character { get; set; }
}

/// <summary>
/// 一个可选的刮削源（元数据 provider）。
///
/// <see cref="Configured"/> 为 false 时前端把这一项置灰并显示 <see cref="Detail"/> 的说明 ——
/// 「为什么不能选」比「选了之后报错」早一步到达用户。
/// </summary>
public sealed class MediaScrapeSource
{
    /// <summary>provider 名（请求里回传这个值：<c>tmdb</c> / <c>code</c>）。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>是否是默认源（省略 provider 时走它）。</summary>
    public bool Default { get; set; }
    /// <summary>是否已配置（未配置的源不可提交）。</summary>
    public bool Configured { get; set; }
    /// <summary>补充说明：番号域列出已启用的站点名，未配置时给出要改哪个设置项。</summary>
    public string? Detail { get; set; }
    /// <summary>番号源已启用的站点名（品牌名不翻译，原样透传给前端展示）。</summary>
    [System.Text.Json.Serialization.JsonPropertyName("sites")]
    public List<string> Sites { get; set; } = [];
}

/// <summary>选中批次提交之后的凭据：用 <see cref="RunKey"/> 轮询进度。</summary>
public sealed class MediaScrapeLaunch
{
    /// <summary>一次性批次键。</summary>
    [System.Text.Json.Serialization.JsonPropertyName("run_key")]
    public string RunKey { get; set; } = string.Empty;
    /// <summary>本批实际处理的条目数（已剔除不可见/不存在的 id）。</summary>
    public int Total { get; set; }
}

/// <summary>选中批次的一次运行快照。</summary>
public sealed class MediaScrapeRunStatus
{
    /// <summary>是否仍在跑。</summary>
    public bool Running { get; set; }
    /// <summary>本批总条目数。</summary>
    public int Total { get; set; }
    /// <summary>已处理条目数（成功与失败都算）。</summary>
    public int Done { get; set; }
    /// <summary>批内失败条目数。</summary>
    public int Failed { get; set; }
    /// <summary>最近一次失败/说明文本。</summary>
    public string? Error { get; set; }
}

/// <summary>单个媒体库的刮削状态。
///
/// 三个计数不是同一件事，管理台必须分开看：
/// <see cref="Pending"/> 会被批量任务消费；<see cref="Unmatched"/> 表示自动匹配失败过，
/// 批量任务**不会**再碰它们（重试只能逐条走详情页）；<see cref="Matched"/> 才是真正完成的。
/// 只报「总数」的话，「点完刮削没反应」和「都已经刮完了」在界面上长得一模一样。
/// </summary>
public sealed class MediaScrapeStatus
{
    /// <summary>媒体库 id。</summary>
    [System.Text.Json.Serialization.JsonPropertyName("library_id")]
    public long LibraryId { get; set; }
    /// <summary>媒体库名称。</summary>
    [System.Text.Json.Serialization.JsonPropertyName("library_name")]
    public string LibraryName { get; set; } = string.Empty;
    /// <summary>等待刮削的条目数（批量任务的取数范围）。</summary>
    public int Pending { get; set; }
    /// <summary>自动匹配失败、批量任务不会再处理的条目数。</summary>
    public int Unmatched { get; set; }
    /// <summary>已写入元数据的条目数。</summary>
    public int Matched { get; set; }
    /// <summary>是否有批量刮削正在运行。</summary>
    public bool Running { get; set; }
    /// <summary>本轮计划处理的条目数；未运行时为 0。</summary>
    [System.Text.Json.Serialization.JsonPropertyName("batch_size")]
    public int BatchSize { get; set; }
    /// <summary>本轮已处理条目数；未运行时为 0。</summary>
    [System.Text.Json.Serialization.JsonPropertyName("batch_done")]
    public int BatchDone { get; set; }
    /// <summary>本轮累计失败条目数；未运行时为 0。</summary>
    public int Failed { get; set; }
    /// <summary>本轮最近一次失败的错误信息，可为空。</summary>
    public string? Error { get; set; }
    /// <summary>整库自动刮削是否被禁用（混合库未配置任何可刮削规则时为 true，前端据此置灰按钮）。</summary>
    [System.Text.Json.Serialization.JsonPropertyName("scrape_disabled")]
    public bool ScrapeDisabled { get; set; }
}
