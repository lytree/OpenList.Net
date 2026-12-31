using OpenList.Plugin.Abstractions;

namespace OpenList.Plugin.Storage;

/// <summary>
/// 云盘（存储）插件契约。宿主负责 ResourceId、路径校验、重试与回执，插件只负责与存储交互。
/// </summary>
public interface IStoragePlugin : IOpenListPlugin
{
    /// <summary>
    /// 以实例配置打开一个挂载会话。宿主按挂载实例调用一次并在生命周期内复用，
    /// 释放会话时插件应释放底层连接。
    /// </summary>
    Task<IStorageMountSession> OpenMountAsync(StorageMountRequest request, CancellationToken cancellationToken);
}

/// <summary>打开挂载会话的请求。</summary>
public sealed class StorageMountRequest
{
    /// <summary>调用上下文（实例 ID、配置、关联 ID、取消信号）。</summary>
    public PluginInvocationContext Context { get; init; } = new();

    /// <summary>根目录配置（插件内部路径；空表示使用配置默认值）。</summary>
    public string RootPath { get; init; } = string.Empty;
}

/// <summary>
/// 已打开的挂载会话。基础能力为列目录、查询元数据与按范围读取；
/// 写入、移动等通过实现可选接口声明，未声明即视为只读。
/// </summary>
public interface IStorageMountSession : IAsyncDisposable
{
    /// <summary>可选：存储实例在该账号内的稳定标识，用于资源身份归属。</summary>
    string? StableStorageId => null;

    /// <summary>列出父目录下的直接子项。</summary>
    Task<StorageListResult> ListAsync(StorageListRequest request, CancellationToken cancellationToken);

    /// <summary>查询单个对象的元数据、版本与可选稳定 ID。</summary>
    Task<StorageObjectInfo> StatAsync(string path, CancellationToken cancellationToken);

    /// <summary>
    /// 打开只读内容流，支持范围读取。<paramref name="length"/> 为 null 表示直到末尾。
    /// 返回的流由调用方释放。
    /// </summary>
    Task<Stream> OpenReadAsync(string path, long? offset, long? length, CancellationToken cancellationToken);
}

/// <summary>列目录请求。</summary>
public sealed class StorageListRequest
{
    /// <summary>父目录路径。</summary>
    public string ParentPath { get; init; } = string.Empty;

    /// <summary>分页游标（由插件解释，首页为空）。</summary>
    public string? Cursor { get; init; }

    /// <summary>建议单页条数；插件可返回更少。</summary>
    public int Limit { get; init; } = 200;

    /// <summary>调用上下文（便于将本次分页请求关联到同一操作）。</summary>
    public PluginInvocationContext? Context { get; init; }
}

/// <summary>列目录结果。</summary>
public sealed class StorageListResult
{
    /// <summary>当前页条目。</summary>
    public IReadOnlyList<StorageObjectInfo> Entries { get; init; } = [];

    /// <summary>下一页游标；为空表示没有更多。</summary>
    public string? NextCursor { get; init; }

    /// <summary>
    /// 本次列举是否完整。为 false 表示分页未走完、上游超时或权限不足，
    /// 宿主不得据此把未列出的已关联资源标记为缺失。
    /// </summary>
    public bool Complete { get; init; } = true;
}

/// <summary>存储对象元数据。</summary>
public sealed class StorageObjectInfo
{
    /// <summary>规范路径（以 / 分隔，插件负责返回规范形式）。</summary>
    public string Path { get; init; } = string.Empty;

    /// <summary>显示名称（最后一段）。</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>是否目录。</summary>
    public bool IsDirectory { get; init; }

    /// <summary>文件大小（字节）；目录为 0。</summary>
    public long Size { get; init; }

    /// <summary>修改时间（UTC），未知为 null。</summary>
    public DateTimeOffset? ModifiedAt { get; init; }

    /// <summary>对象版本 / ETag / 内容摘要；用于条件写入与变更判定。未知为 null。</summary>
    public string? Version { get; init; }

    /// <summary>
    /// 可选：驱动可证明稳定且不变的原生对象 ID（必须限定在同一存储身份与账号内）。
    /// 宿主只在该 ID 存在时才据此跟随外部改名/移动。
    /// </summary>
    public string? StableId { get; init; }
}

/// <summary>条件写入模式。</summary>
public enum StorageWriteMode
{
    /// <summary>只允许创建新文件；目标已存在时返回冲突。</summary>
    CreateOnly = 0,
    /// <summary>仅当目标当前版本与期望版本一致时更新；不一致返回冲突。</summary>
    MatchVersion = 1,
    /// <summary>无条件覆盖（仅用于用户显式确认后的写入）。</summary>
    Overwrite = 2,
}

/// <summary>写入请求。</summary>
public sealed class StorageWriteRequest
{
    /// <summary>目标路径。</summary>
    public string Path { get; init; } = string.Empty;

    /// <summary>写入内容。</summary>
    public Stream Content { get; init; } = Stream.Null;

    /// <summary>写入模式。</summary>
    public StorageWriteMode Mode { get; init; } = StorageWriteMode.CreateOnly;

    /// <summary>MatchVersion 模式下期望的当前版本。</summary>
    public string? ExpectedVersion { get; init; }

    /// <summary>内容长度（未知为 null）。</summary>
    public long? Length { get; init; }

    /// <summary>调用上下文。</summary>
    public PluginInvocationContext? Context { get; init; }
}

/// <summary>写入结果状态。</summary>
public enum StorageWriteOutcome
{
    Created = 0,
    Updated = 1,
    Conflict = 2,
    NotSupported = 3,
}

/// <summary>写入结果。</summary>
public sealed class StorageWriteResult
{
    /// <summary>结果状态。</summary>
    public StorageWriteOutcome Outcome { get; init; }

    /// <summary>写入后的对象信息（成功时返回实际路径与版本）。</summary>
    public StorageObjectInfo? Object { get; init; }

    /// <summary>补充说明（例如冲突原因）。</summary>
    public string? Message { get; init; }
}

/// <summary>可选能力：支持写入与条件写入的会话。只读插件无需实现。</summary>
public interface IStorageWriteSession : IStorageMountSession
{
    Task<StorageWriteResult> WriteAsync(StorageWriteRequest request, CancellationToken cancellationToken);
}

/// <summary>移动请求。</summary>
public sealed class StorageMoveRequest
{
    /// <summary>源路径。</summary>
    public string SourcePath { get; init; } = string.Empty;

    /// <summary>目标路径。</summary>
    public string DestinationPath { get; init; } = string.Empty;

    /// <summary>目标已存在时是否允许覆盖；默认不允许。</summary>
    public bool Overwrite { get; init; }

    /// <summary>调用上下文。</summary>
    public PluginInvocationContext? Context { get; init; }
}

/// <summary>移动结果。</summary>
public sealed class StorageMoveResult
{
    /// <summary>移动后的实际目标对象信息（含可验证的对象身份）。</summary>
    public StorageObjectInfo? Target { get; init; }

    /// <summary>是否移动成功。</summary>
    public bool Moved { get; init; }

    /// <summary>补充说明。</summary>
    public string? Message { get; init; }
}

/// <summary>可选能力：支持移动/改名的会话。</summary>
public interface IStorageMoveSession : IStorageMountSession
{
    Task<StorageMoveResult> MoveAsync(StorageMoveRequest request, CancellationToken cancellationToken);
}
