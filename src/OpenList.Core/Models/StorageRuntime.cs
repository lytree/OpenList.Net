namespace OpenList.Core.Models;

/// <summary>存储挂载状态（运行时快照，不落库）。</summary>
public static class StorageMountStates
{
    /// <summary>尚未加载，或已卸载、等待重新加载。</summary>
    public const string Pending = "pending";
    /// <summary>驱动初始化完成、提供了文件系统并已成功挂入 VFS。</summary>
    public const string Mounted = "mounted";
    /// <summary>配置里的驱动名无法解析。</summary>
    public const string UnknownDriver = "unknown_driver";
    /// <summary>驱动初始化完成但没有提供文件系统。</summary>
    public const string NoFilesystem = "no_filesystem";
    /// <summary>驱动初始化抛错或被取消。</summary>
    public const string Failed = "failed";
}

/// <summary>最近一次访问结果（运行时快照，不落库）。</summary>
public static class StorageAccessStates
{
    /// <summary>自本次挂载代次以来从未访问过：不得据此认定空盘。</summary>
    public const string Unknown = "unknown";
    /// <summary>最近一次访问成功。</summary>
    public const string Ok = "ok";
    /// <summary>最近一次访问失败。</summary>
    public const string Failed = "failed";
}

/// <summary>
/// 挂载/访问失败原因码（稳定、脱敏，不回传原始异常消息或驱动 Addition）。
/// </summary>
public static class StorageRuntimeReasonCodes
{
    /// <summary>驱动初始化失败。</summary>
    public const string InitFailed = "init_failed";
    /// <summary>驱动配置无法解析或无效。</summary>
    public const string InvalidConfig = "invalid_config";
    /// <summary>初始化或访问超时。</summary>
    public const string Timeout = "timeout";
    /// <summary>认证或权限被拒。</summary>
    public const string AccessDenied = "access_denied";
    /// <summary>网络请求失败。</summary>
    public const string NetworkError = "network_error";
    /// <summary>操作被取消。</summary>
    public const string Cancelled = "cancelled";
    /// <summary>目录/文件不存在。</summary>
    public const string NotFound = "not_found";
    /// <summary>访问失败（未细分）。</summary>
    public const string AccessFailed = "access_failed";
}

/// <summary>
/// 单个存储的运行时快照，由管理员批量端点一次返回（不主动访问远程盘，也不持久化）。
/// </summary>
public sealed class StorageRuntimeSnapshot
{
    /// <summary>存储 id。</summary>
    public long StorageId { get; set; }
    /// <summary>挂载路径（与配置保持一致）。</summary>
    public string MountPath { get; set; } = string.Empty;
    /// <summary>配置维度：是否启用。</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>挂载维度：pending / mounted / unknown_driver / no_filesystem / failed。</summary>
    public string MountState { get; set; } = StorageMountStates.Pending;
    /// <summary>挂载代次：重载、卸载、替换、路径归属变化时递增。</summary>
    public long Generation { get; set; }
    /// <summary>挂载状态最近一次变化时间（UTC）。</summary>
    public DateTimeOffset? ChangedAt { get; set; }
    /// <summary>挂载失败原因码（脱敏，可为空）。</summary>
    public string? MountReasonCode { get; set; }
    /// <summary>访问维度：unknown / ok / failed。</summary>
    public string LastAccessState { get; set; } = StorageAccessStates.Unknown;
    /// <summary>最近一次访问检查时间（UTC）。</summary>
    public DateTimeOffset? CheckedAt { get; set; }
    /// <summary>最近一次访问失败原因码（脱敏，可为空）。</summary>
    public string? ReasonCode { get; set; }
}

/// <summary>配置中已启用的存储挂载（用于扫描范围核对）。</summary>
/// <param name="StorageId">存储 id。</param>
/// <param name="MountPath">挂载路径。</param>
public sealed record ConfiguredMount(long StorageId, string MountPath, string? ConfigurationIdentity = null);

/// <summary>挂载范围快照中的单个挂载点。</summary>
/// <param name="StorageId">存储 id。</param>
/// <param name="MountPath">挂载路径（规整后）。</param>
/// <param name="Generation">抓取时的挂载代次。</param>
public sealed record MountScopeEntry(long StorageId, string MountPath, long Generation);

/// <summary>挂载范围核对结果状态。</summary>
public static class MountScopeStates
{
    /// <summary>范围内全部配置挂载都处于有效挂载状态。</summary>
    public const string Ok = "ok";
    /// <summary>扫描范围内存在未成功挂载的配置子挂载。</summary>
    public const string SubmountMissing = "submount_missing";
    /// <summary>扫描期间挂载代次、路径归属或配置集合发生变化。</summary>
    public const string SourceChanged = "source_changed";
}

/// <summary>
/// 扫描/清理在开始时抓取的挂载范围快照。
/// </summary>
public sealed class MountScopeSnapshot
{
    // Process-local generations repeat after restart; a snapshot must never cross epochs.
    public string? RuntimeEpoch { get; init; }
    // Opaque digests; no mount driver settings or credentials are persisted in media logs.
    public string? ConfigurationDigest { get; init; }
    public string? RuntimeDigest { get; init; }
    /// <summary>被检查的根路径。</summary>
    public string RootPath { get; set; } = "/";
    /// <summary>抓取结果：ok / submount_missing。</summary>
    public string State { get; set; } = MountScopeStates.Ok;
    /// <summary>失败时首个有问题的挂载路径。</summary>
    public string? FailurePath { get; set; }
    /// <summary>涉及的已挂载挂载点及代次。</summary>
    public IReadOnlyList<MountScopeEntry> Mounts { get; set; } = [];
    /// <summary>抓取时范围内已启用的配置挂载集合。</summary>
    public IReadOnlyList<ConfiguredMount> Configured { get; set; } = [];
}

/// <summary>挂载范围复核结果。</summary>
public sealed class MountScopeValidation
{
    /// <summary>复核状态：ok / submount_missing / source_changed。</summary>
    public string State { get; set; } = MountScopeStates.Ok;
    /// <summary>失败路径（可为空）。</summary>
    public string? Path { get; set; }

    /// <summary>通过。</summary>
    public static MountScopeValidation Ok { get; } = new() { State = MountScopeStates.Ok };
}
