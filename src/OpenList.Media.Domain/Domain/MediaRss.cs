using System.Text.Json.Serialization;

namespace OpenList.Media.Domain;

/// <summary>
/// RSS / Atom 订阅来源（0.9.4），映射数据库 <c>x_media_rss_subscriptions</c> 表。
/// <para>
/// 与人物关注（<see cref="MediaFollow"/>）并存：人物关注是「谁有新作品」的更新流，
/// 本表是「订阅源新条目 → 候选 → 下载 → 整理 → 扫描入库」的独立流水。
/// 默认只做只读发现（<see cref="AutoDownload"/> 默认关闭），配置了下载工具与暂存目录后才自动下载，
/// <see cref="AutoOrganize"/> 独立开启并要求目标媒体库与命名模板。
/// </para>
/// </summary>
public sealed class MediaRssSubscription
{
    /// <summary>主键。</summary>
    public long Id { get; set; }

    /// <summary>展示名称；为空时用订阅源标题或主机名。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>订阅地址（http/https；可能含订阅密钥，日志中必须脱敏）。</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>是否启用定时检查；暂停后不再产生新候选与新下载（已启动任务仍在任务中心管理）。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>检查间隔（分钟），默认 60，范围 5–10080。</summary>
    [JsonPropertyName("check_interval_minutes")]
    public int CheckIntervalMinutes { get; set; } = 60;

    /// <summary>包含关键词（逗号 / 换行分隔，空表示不过滤）；标题须命中任一关键词。</summary>
    [JsonPropertyName("include_keywords")]
    public string? IncludeKeywords { get; set; }

    /// <summary>排除关键词（逗号 / 换行分隔）；命中任一关键词的条目记为排除。</summary>
    [JsonPropertyName("exclude_keywords")]
    public string? ExcludeKeywords { get; set; }

    /// <summary>是否自动下载命中条目；默认关闭（仅页面提示）。</summary>
    [JsonPropertyName("auto_download")]
    public bool AutoDownload { get; set; }

    /// <summary>下载工具键（aria2 / qbit / transmission / simplehttp 等）。</summary>
    [JsonPropertyName("download_tool")]
    public string? DownloadTool { get; set; }

    /// <summary>暂存目录（VFS 绝对路径）；每个候选在其下使用独立子目录。</summary>
    [JsonPropertyName("staging_directory")]
    public string? StagingDirectory { get; set; }

    /// <summary>是否自动整理；独立于自动下载，开启时须指定目标库与模板。</summary>
    [JsonPropertyName("auto_organize")]
    public bool AutoOrganize { get; set; }

    /// <summary>目标媒体库 id（自动整理 / 下载后扫描核对入库用）。</summary>
    [JsonPropertyName("library_id")]
    public long? LibraryId { get; set; }

    /// <summary>整理模板预设：<c>movie</c> 或 <c>series</c>。</summary>
    public string Preset { get; set; } = "movie";

    /// <summary>自定义路径模板；为空时使用预设默认模板。</summary>
    public string? Pattern { get; set; }

    /// <summary>检查游标：最近一次检查见到的条目键（GUID 或规范化链接）。</summary>
    [JsonPropertyName("cursor_key")]
    public string? CursorKey { get; set; }

    /// <summary>检查游标：最近一次检查见到的条目发布时间。</summary>
    [JsonPropertyName("cursor_published_at")]
    public DateTimeOffset? CursorPublishedAt { get; set; }

    /// <summary>最近一次检查时间（含试读？仅成功应用检查时更新）。</summary>
    [JsonPropertyName("last_checked_at")]
    public DateTimeOffset? LastCheckedAt { get; set; }

    /// <summary>最近一次检查失败原因（成功清空；已脱敏并截断）。</summary>
    [JsonPropertyName("last_error")]
    public string? LastError { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>RSS 候选状态取值（API 与前端按字符串识别）。</summary>
public static class MediaRssCandidateStates
{
    /// <summary>命中但未开启自动下载：仅页面提示。</summary>
    public const string Pending = "pending";
    /// <summary>被过滤规则排除，或缺少可下载链接 / 有效标识。</summary>
    public const string Excluded = "excluded";
    /// <summary>库内已有相同媒体、季集与版本。</summary>
    public const string Ingested = "ingested";
    /// <summary>跨源 / 跨版本匹配不明确，等待管理员确认。</summary>
    public const string AwaitingConfirmation = "awaiting_confirmation";
    /// <summary>已写入提交意图，正在调用下载器（结果不明时保持此态，先查任务中心）。</summary>
    public const string Submitting = "submitting";
    /// <summary>下载任务进行中。</summary>
    public const string Downloading = "downloading";
    /// <summary>下载任务完成，等待文件稳定后进入整理 / 扫描。</summary>
    public const string Downloaded = "downloaded";
    /// <summary>已下载但未配置目标库，仅落暂存目录。</summary>
    public const string Stored = "stored";
    /// <summary>自动整理：等待扫描先把暂存文件索引进媒体库。</summary>
    public const string Indexing = "indexing";
    /// <summary>自动整理：已生成 0.9.0 整理计划并确认执行中。</summary>
    public const string Organizing = "organizing";
    /// <summary>整理已完成，触发扫描核对入库。</summary>
    public const string Scanning = "scanning";
    /// <summary>整理完成（或下载完成）后扫描失败；只重试扫描，不重放下载 / 移动。</summary>
    public const string ScanFailed = "scan_failed";
    /// <summary>整理计划存在冲突，已暂停等待管理员处理。</summary>
    public const string Conflict = "conflict";
    /// <summary>下载 / 整理 / 提交失败。</summary>
    public const string Failed = "failed";
    /// <summary>跨源在途任务已有相同媒体与版本，记为重复。</summary>
    public const string Duplicate = "duplicate";

    /// <summary>处于「已有下载或后续处理在途」的状态集合。</summary>
    public static readonly IReadOnlySet<string> InFlight = new HashSet<string>(StringComparer.Ordinal)
    {
        Submitting, Downloading, Downloaded, Indexing, Organizing, Organized, Scanning, ScanFailed, Conflict,
    };

    /// <summary>与 <see cref="InFlight"/> 同口径的数组形式（EF Core 查询里需要 <c>Contains</c> 可翻译）。</summary>
    public static readonly string[] InFlightStates =
    [
        Submitting, Downloading, Downloaded, Indexing, Organizing, Organized, Scanning, ScanFailed, Conflict,
    ];

    /// <summary>整理完成中间态（在扫描核对前）。</summary>
    public const string Organized = "organized";

    /// <summary>终态（不再由后台推进）。</summary>
    public static readonly IReadOnlySet<string> Terminal = new HashSet<string>(StringComparer.Ordinal)
    {
        Excluded, Ingested, Stored, Failed, Duplicate, Pending, AwaitingConfirmation,
    };
}

/// <summary>RSS 候选原因码（前端按码本地化）。</summary>
public static class MediaRssReasons
{
    public const string FilteredOut = "filtered_out";
    public const string NoLink = "no_link";
    public const string MissingIdentity = "missing_identity";
    public const string UnsupportedUrl = "unsupported_url";
    public const string DuplicateEntry = "duplicate_entry";
    public const string InFlightDuplicate = "in_flight_duplicate";
    public const string LibraryDuplicate = "library_duplicate";
    public const string AmbiguousMatch = "ambiguous_match";
    public const string AmbiguousInFlight = "ambiguous_in_flight";
    public const string DownloadNotConfigured = "download_not_configured";
    public const string StagingUnavailable = "staging_unavailable";
    public const string SubmitUnknown = "submit_unknown";
    public const string RootConflict = "root_conflict";
    public const string TransferEvidenceMissing = "transfer_evidence_missing";
    public const string SubmitFailed = "submit_failed";
    public const string DownloadFailed = "download_failed";
    public const string DownloadCancelled = "download_cancelled";
    public const string TaskMissing = "task_missing";
    public const string DownloadEmpty = "download_empty";
    public const string NotIndexed = "not_indexed";
    public const string OrganizePlanFailed = "organize_plan_failed";
    public const string OrganizeConflict = "organize_conflict";
    public const string OrganizeConfirmFailed = "organize_confirm_failed";
    public const string OrganizePartial = "organize_partial";
    public const string IngestFailed = "ingest_failed";
    public const string NoLibrary = "no_library";
    public const string ScanFailed = "scan_failed";
    public const string IngestVerifyFailed = "ingest_verify_failed";
}

/// <summary>
/// RSS 候选记录（一条订阅条目在本地的一生），映射数据库 <c>x_media_rss_candidates</c> 表。
/// <para>
/// 唯一约束 <c>(SubscriptionId, DedupeKey)</c>：优先用条目 GUID，缺失时用规范化链接，
/// 保证重复拉取 / 并发检查只落一行。下载、整理批次与入库条目 id 都记在本行，便于从候选追到任务中心。
/// </para>
/// </summary>
public sealed class MediaRssCandidate
{
    public long Id { get; set; }

    [JsonPropertyName("subscription_id")]
    public long SubscriptionId { get; set; }

    /// <summary>来源条目 GUID（原始值，可为空）。</summary>
    [JsonPropertyName("entry_guid")]
    public string? EntryGuid { get; set; }

    /// <summary>去重键：<c>guid:...</c> / <c>link:...</c> / <c>enc:...</c>；同订阅内唯一。</summary>
    [JsonPropertyName("dedupe_key")]
    public string DedupeKey { get; set; } = string.Empty;

    /// <summary>条目链接（原始链接）。</summary>
    public string Link { get; set; } = string.Empty;

    /// <summary>条目标题（原始标题）。</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>下载地址（enclosure / magnet）。</summary>
    [JsonPropertyName("enclosure_url")]
    public string? EnclosureUrl { get; set; }

    [JsonPropertyName("published_at")]
    public DateTimeOffset? PublishedAt { get; set; }

    public long? Size { get; set; }

    /// <summary>规范化标题键（仅字母数字与 CJK，用于跨源 / 库内比对）。</summary>
    [JsonPropertyName("title_key")]
    public string? TitleKey { get; set; }

    /// <summary>解析出的媒体标题（展示用）。</summary>
    [JsonPropertyName("media_title")]
    public string? MediaTitle { get; set; }

    public int? Season { get; set; }

    public int? Episode { get; set; }

    /// <summary>版本标签（分辨率档位，如 1080p / 2160p）。</summary>
    public string? Version { get; set; }

    /// <summary>媒体指纹：标题键 + 季集 + 版本。</summary>
    [JsonPropertyName("media_key")]
    public string? MediaKey { get; set; }

    /// <summary>候选状态，见 <see cref="MediaRssCandidateStates"/>。</summary>
    public string State { get; set; } = MediaRssCandidateStates.Pending;

    /// <summary>状态原因码，见 <see cref="MediaRssReasons"/>。</summary>
    public string? Reason { get; set; }

    /// <summary>失败 / 冲突说明（本地化由前端做，服务端只存原始信息）。</summary>
    public string? Error { get; set; }

    /// <summary>提交时使用的下载工具快照。</summary>
    [JsonPropertyName("download_tool")]
    public string? DownloadTool { get; set; }

    /// <summary>提交时使用的暂存目录快照。</summary>
    [JsonPropertyName("staging_directory")]
    public string? StagingDirectory { get; set; }

    /// <summary>该候选实际使用的暂存子目录（<c>暂存目录/rss-{id}</c>）。</summary>
    [JsonPropertyName("stage_directory")]
    public string? StageDirectory { get; set; }

    /// <summary>下载器任务 id（任务中心按工具类型查询）。</summary>
    [JsonPropertyName("download_task_id")]
    public string? DownloadTaskId { get; set; }

    /// <summary>关联的 0.9.0 批量整理批次 id。</summary>
    [JsonPropertyName("organize_batch_id")]
    public long? OrganizeBatchId { get; set; }

    /// <summary>目标媒体库 id。</summary>
    [JsonPropertyName("library_id")]
    public long? LibraryId { get; set; }

    /// <summary>最终入库的媒体条目 id。</summary>
    [JsonPropertyName("item_id")]
    public long? ItemId { get; set; }

    /// <summary>下载完成后文件快照签名（哈希，等待两次稳定确认）。</summary>
    [JsonPropertyName("stage_signature")]
    public string? StageSignature { get; set; }

    /// <summary>连续稳定的确认次数（达到 2 视为文件稳定）。</summary>
    [JsonPropertyName("stable_checks")]
    public int StableChecks { get; set; }

    /// <summary>当前扫描阶段：<c>index</c>（先索引暂存文件）或 <c>verify</c>（整理后核对入库）。</summary>
    [JsonPropertyName("scan_purpose")]
    public string? ScanPurpose { get; set; }

    /// <summary>本次扫描开始时间（用于超时判断）。</summary>
    [JsonPropertyName("scan_started_at")]
    public DateTimeOffset? ScanStartedAt { get; set; }
    public DateTimeOffset? ReadyAt { get; set; }
    public string? VerifiedRunId { get; set; }

    [JsonPropertyName("downloaded_at")]
    public DateTimeOffset? DownloadedAt { get; set; }

    [JsonPropertyName("completed_at")]
    public DateTimeOffset? CompletedAt { get; set; }

    [JsonPropertyName("created_at")]
    public DateTimeOffset CreatedAt { get; set; }

    [JsonPropertyName("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; }
}
