using System.Text.Json.Serialization;
using OpenList.Core.Models;

namespace OpenList.Media.Domain.Abstractions;

/// <summary>
/// RSS 订阅入库服务（0.9.4）：来源配置、只读试读、查重分类、自动下载、整理与扫描核对。
/// <para>
/// 全部管理操作均要求管理员身份（游客 403）。默认模式只记录候选并在页面提示，不创建下载、不移动文件；
/// 自动下载需配置下载工具与暂存目录，自动整理独立开启且需目标库与模板。
/// </para>
/// </summary>
public interface IMediaRssService
{
    /// <summary>试读一个尚未保存（或正在编辑）的订阅地址，不写候选、不下载。</summary>
    Task<Resp<RssPreviewResult>> PreviewAsync(RssPreviewRequest request, User user, CancellationToken ct = default);

    /// <summary>列出全部订阅（含候选计数与下次检查时间）。</summary>
    Task<Resp<List<RssSubscriptionView>>> ListAsync(User user, CancellationToken ct = default);

    /// <summary>读取单个订阅。</summary>
    Task<Resp<RssSubscriptionView>> GetAsync(long id, User user, CancellationToken ct = default);

    /// <summary>新建订阅（校验地址、工具、暂存目录与模板；默认不自动下载）。</summary>
    Task<Resp<RssSubscriptionView>> CreateAsync(RssSubscriptionRequest request, User user, CancellationToken ct = default);

    /// <summary>更新订阅（整体替换配置；可暂停 / 恢复、开启自动下载与自动整理）。</summary>
    Task<Resp<RssSubscriptionView>> UpdateAsync(long id, RssSubscriptionRequest request, User user, CancellationToken ct = default);

    /// <summary>删除订阅及其候选记录（不删除已下载文件与任务中心任务）。</summary>
    Task<Resp> DeleteAsync(long id, User user, CancellationToken ct = default);

    /// <summary>
    /// 检查订阅源。<paramref name="apply"/>=false 为只读试跑（不写候选、不推进游标、不下载）；
    /// <paramref name="apply"/>=true 记录新候选、推进游标，并在订阅开启自动下载时提交下载。
    /// </summary>
    Task<Resp<RssCheckResult>> CheckAsync(long id, bool apply, User user, CancellationToken ct = default);

    /// <summary>分页列出某订阅的候选记录（按 id 倒序，可按状态过滤）。</summary>
    Task<Resp<PageResp<RssCandidateView>>> ListCandidatesAsync(
        long subscriptionId, int page, int perPage, string? state, User user, CancellationToken ct = default);

    /// <summary>确认「等待确认」的候选：按订阅配置提交下载或转为待处理。</summary>
    Task<Resp<RssCandidateView>> ConfirmCandidateAsync(long candidateId, User user, CancellationToken ct = default);

    /// <summary>手动下载一个命中候选（需订阅已配置下载工具与暂存目录）。</summary>
    Task<Resp<RssCandidateView>> DownloadCandidateAsync(long candidateId, User user, CancellationToken ct = default);

    /// <summary>重试候选：扫描失败只重试扫描；整理冲突重新生成计划；失败的下载先查任务再决定是否重投。</summary>
    Task<Resp<RssCandidateView>> RetryCandidateAsync(long candidateId, User user, CancellationToken ct = default);

    /// <summary>宿主定时调用：检查到期的启用订阅（失败记入 LastError，不影响其他订阅）。</summary>
    Task<int> CheckDueAsync(CancellationToken ct = default);

    /// <summary>宿主定时调用：推进已提交候选（下载状态、文件稳定、整理、扫描核对）。</summary>
    Task<int> ReconcileAsync(CancellationToken ct = default);
}

/// <summary>新建 / 更新订阅请求。</summary>
public sealed class RssSubscriptionRequest
{
    public string? Name { get; set; }
    public string Url { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    [JsonPropertyName("check_interval_minutes")]
    public int CheckIntervalMinutes { get; set; } = 60;
    [JsonPropertyName("include_keywords")]
    public string? IncludeKeywords { get; set; }
    [JsonPropertyName("exclude_keywords")]
    public string? ExcludeKeywords { get; set; }
    [JsonPropertyName("auto_download")]
    public bool AutoDownload { get; set; }
    [JsonPropertyName("download_tool")]
    public string? DownloadTool { get; set; }
    [JsonPropertyName("staging_directory")]
    public string? StagingDirectory { get; set; }
    [JsonPropertyName("auto_organize")]
    public bool AutoOrganize { get; set; }
    [JsonPropertyName("library_id")]
    public long? LibraryId { get; set; }
    public string? Preset { get; set; }
    public string? Pattern { get; set; }
}

/// <summary>试读请求（不落库）。</summary>
public sealed class RssPreviewRequest
{
    public string Url { get; set; } = string.Empty;
    [JsonPropertyName("include_keywords")]
    public string? IncludeKeywords { get; set; }
    [JsonPropertyName("exclude_keywords")]
    public string? ExcludeKeywords { get; set; }
    [JsonPropertyName("library_id")]
    public long? LibraryId { get; set; }
    /// <summary>编辑已有订阅时带上其 id，用于把该订阅已记录的候选算作重复。</summary>
    [JsonPropertyName("subscription_id")]
    public long? SubscriptionId { get; set; }
}

/// <summary>订阅视图（含候选计数与下次检查时间）。</summary>
public sealed class RssSubscriptionView
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    /// <summary>脱敏后的地址（用于页面列表展示，避免订阅密钥直接暴露）。</summary>
    [JsonPropertyName("masked_url")]
    public string MaskedUrl { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    [JsonPropertyName("check_interval_minutes")]
    public int CheckIntervalMinutes { get; set; }
    [JsonPropertyName("include_keywords")]
    public string? IncludeKeywords { get; set; }
    [JsonPropertyName("exclude_keywords")]
    public string? ExcludeKeywords { get; set; }
    [JsonPropertyName("auto_download")]
    public bool AutoDownload { get; set; }
    [JsonPropertyName("download_tool")]
    public string? DownloadTool { get; set; }
    [JsonPropertyName("staging_directory")]
    public string? StagingDirectory { get; set; }
    [JsonPropertyName("auto_organize")]
    public bool AutoOrganize { get; set; }
    [JsonPropertyName("library_id")]
    public long? LibraryId { get; set; }
    [JsonPropertyName("library_name")]
    public string? LibraryName { get; set; }
    public string Preset { get; set; } = "movie";
    public string? Pattern { get; set; }
    [JsonPropertyName("cursor_key")]
    public string? CursorKey { get; set; }
    [JsonPropertyName("cursor_published_at")]
    public DateTimeOffset? CursorPublishedAt { get; set; }
    [JsonPropertyName("last_checked_at")]
    public DateTimeOffset? LastCheckedAt { get; set; }
    [JsonPropertyName("last_error")]
    public string? LastError { get; set; }
    [JsonPropertyName("next_check_at")]
    public DateTimeOffset? NextCheckAt { get; set; }
    [JsonPropertyName("created_at")]
    public DateTimeOffset CreatedAt { get; set; }
    [JsonPropertyName("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }
    [JsonPropertyName("candidate_count")]
    public int CandidateCount { get; set; }
    [JsonPropertyName("pending_count")]
    public int PendingCount { get; set; }
    [JsonPropertyName("ingested_count")]
    public int IngestedCount { get; set; }
    [JsonPropertyName("excluded_count")]
    public int ExcludedCount { get; set; }
    [JsonPropertyName("duplicate_count")]
    public int DuplicateCount { get; set; }
    [JsonPropertyName("awaiting_count")]
    public int AwaitingCount { get; set; }
    [JsonPropertyName("in_progress_count")]
    public int InProgressCount { get; set; }
    [JsonPropertyName("failed_count")]
    public int FailedCount { get; set; }
}

/// <summary>试读 / 检查结果里的单条条目分类。</summary>
public sealed class RssPreviewEntry
{
    public string Title { get; set; } = string.Empty;
    public string? Link { get; set; }
    [JsonPropertyName("enclosure_url")]
    public string? EnclosureUrl { get; set; }
    public string? Guid { get; set; }
    [JsonPropertyName("published_at")]
    public DateTimeOffset? PublishedAt { get; set; }
    /// <summary><c>hit</c> / <c>duplicate</c> / <c>ingested</c> / <c>excluded</c> / <c>awaiting_confirmation</c>。</summary>
    public string Status { get; set; } = "hit";
    public string? Reason { get; set; }
    [JsonPropertyName("media_title")]
    public string? MediaTitle { get; set; }
    public int? Season { get; set; }
    public int? Episode { get; set; }
    public string? Version { get; set; }
    [JsonPropertyName("item_id")]
    public long? ItemId { get; set; }
    [JsonPropertyName("candidate_id")]
    public long? CandidateId { get; set; }
}

/// <summary>试读结果。</summary>
public sealed class RssPreviewResult
{
    [JsonPropertyName("feed_title")]
    public string? FeedTitle { get; set; }
    public int Total { get; set; }
    public int Hits { get; set; }
    public int Duplicates { get; set; }
    public int Ingested { get; set; }
    public int Excluded { get; set; }
    public int Awaiting { get; set; }
    public List<RssPreviewEntry> Entries { get; set; } = [];
}

/// <summary>应用检查的结果。</summary>
public sealed class RssCheckResult
{
    [JsonPropertyName("subscription_id")]
    public long SubscriptionId { get; set; }
    public bool Applied { get; set; }
    [JsonPropertyName("feed_title")]
    public string? FeedTitle { get; set; }
    public int Total { get; set; }
    public int Hits { get; set; }
    public int Duplicates { get; set; }
    public int Ingested { get; set; }
    public int Excluded { get; set; }
    public int Awaiting { get; set; }
    /// <summary>本次新提交下载的数量（仅 applied=true 且配置了自动下载时可能大于 0）。</summary>
    [JsonPropertyName("downloads_submitted")]
    public int DownloadsSubmitted { get; set; }
    public List<RssPreviewEntry> Entries { get; set; } = [];
}

/// <summary>候选视图。</summary>
public sealed class RssCandidateView
{
    public long Id { get; set; }
    [JsonPropertyName("subscription_id")]
    public long SubscriptionId { get; set; }
    [JsonPropertyName("entry_guid")]
    public string? EntryGuid { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Link { get; set; }
    [JsonPropertyName("enclosure_url")]
    public string? EnclosureUrl { get; set; }
    [JsonPropertyName("published_at")]
    public DateTimeOffset? PublishedAt { get; set; }
    public long? Size { get; set; }
    public string? State { get; set; }
    public string? Reason { get; set; }
    public string? Error { get; set; }
    [JsonPropertyName("media_title")]
    public string? MediaTitle { get; set; }
    public int? Season { get; set; }
    public int? Episode { get; set; }
    public string? Version { get; set; }
    [JsonPropertyName("media_key")]
    public string? MediaKey { get; set; }
    [JsonPropertyName("download_tool")]
    public string? DownloadTool { get; set; }
    [JsonPropertyName("download_task_id")]
    public string? DownloadTaskId { get; set; }
    [JsonPropertyName("organize_batch_id")]
    public long? OrganizeBatchId { get; set; }
    [JsonPropertyName("library_id")]
    public long? LibraryId { get; set; }
    [JsonPropertyName("item_id")]
    public long? ItemId { get; set; }
    [JsonPropertyName("stage_directory")]
    public string? StageDirectory { get; set; }
    [JsonPropertyName("completed_at")]
    public DateTimeOffset? CompletedAt { get; set; }
    [JsonPropertyName("created_at")]
    public DateTimeOffset CreatedAt { get; set; }
    [JsonPropertyName("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }
}
