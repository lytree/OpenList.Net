using System.Text.Json.Serialization;
using OpenList.Core.Models;

namespace OpenList.Core.Interfaces;

/// <summary>
/// 任务在服务重启后的对账结果（持久化到 <c>x_tasks.recovery_state</c>）。
/// </summary>
public enum TaskRecoveryState : int
{
    /// <summary>未经历重启对账（正常创建并运行/结束的任务）。</summary>
    None = 0,
    /// <summary>重启后已自动对账：确认完成、自动续跑，或人工确认后继续。</summary>
    Reconciled = 1,
    /// <summary>状态不明（如源与目标同时存在），需人工确认后才能重试或标记完成。</summary>
    NeedsConfirmation = 2,
    /// <summary>无法自动恢复（缺参数、外部任务失败或临时文件已清理），需重新发起操作。</summary>
    Unrecoverable = 3,
    /// <summary>正在对账（启动加载后交给恢复处理器核对现状，尚未有结论）。</summary>
    Reconciling = 4,
    /// <summary>外部服务暂不可用，等待按退避策略重新对账；重试耗尽后转待确认。</summary>
    RetryLater = 5,
}

/// <summary>待确认任务的人工处理决定。</summary>
public enum TaskConfirmDecision
{
    /// <summary>确认目标已达成，直接标记完成（移动任务即保留源文件）。</summary>
    Complete = 0,
    /// <summary>确认按原参数重试（可能覆盖已有目标）。</summary>
    Retry = 1,
    /// <summary>确认目标完整后删除源文件（仅移动任务）。</summary>
    DeleteSource = 2,
}

/// <summary>
/// 创建任务时附带的恢复元数据。
/// </summary>
public sealed class TaskCreateOptions
{
    /// <summary>可读任务名；为空时使用任务类型名。</summary>
    public string? Name { get; set; }
    /// <summary>任务创建者用户 id（0 = 系统任务）。</summary>
    public long OwnerId { get; set; }
    /// <summary>可供重启对账的参数快照（JSON），由对应类型的恢复处理器解析。</summary>
    public string? Payload { get; set; }
    /// <summary>外部系统任务 id（如下载工具返回的 gid / hash），用于重启后向工具查询。</summary>
    public string? ExternalId { get; set; }
    /// <summary>
    /// 对账去重键：同一键已有任务记录时
    /// <see cref="ITaskService.CreateAsync(TaskType, TaskCreateOptions, Func{ITaskContext, CancellationToken, Task}, CancellationToken)"/>
    /// 直接返回已有任务 id，不重复创建。
    /// </summary>
    public string? DedupeKey { get; set; }
}

/// <summary>
/// 任务工作负载上下文：既上报进度，也可把外部任务 id / 检查点写回持久化记录。
/// </summary>
public interface ITaskContext : IProgress<TaskProgress>
{
    /// <summary>当前任务 id。</summary>
    string Id { get; }
    /// <summary>当前任务类型。</summary>
    TaskType Type { get; }
    /// <summary>
    /// 写入检查点（外部任务 id / 参数快照 / 阶段 / 对账状态）并立即落库；
    /// 参数为 null 表示不改该项。关键检查点写库失败会抛出异常，
    /// 调用方据此阻止后续危险阶段（提交下载、删除源文件、覆盖目标等）。
    /// </summary>
    Task CheckpointAsync(
        string? externalId = null,
        string? payload = null,
        string? checkpoint = null,
        TaskRecoveryState? recovery = null,
        string? recoveryMessage = null);
    /// <summary>
    /// 记录或更新一条文件级明细（任务内相对路径、阶段、源/目标字节数、错误）。
    /// 用于目录复制、移动与转移的逐文件检查点；写库失败会抛出异常。
    /// </summary>
    Task RecordItemAsync(
        string relativePath,
        string stage,
        long sourceSize,
        long? destinationSize = null,
        string? error = null,
        CancellationToken ct = default);
    /// <summary>读取本任务已持久化的文件级明细。</summary>
    Task<IReadOnlyList<TaskItem>> GetItemsAsync(CancellationToken ct = default);
}

/// <summary>
/// 重启对账时交给处理器的只读上下文。
/// </summary>
public sealed class TaskRecoveryContext
{
    /// <summary>任务 id。</summary>
    public required string TaskId { get; init; }
    /// <summary>任务类型。</summary>
    public required TaskType Type { get; init; }
    /// <summary>任务名。</summary>
    public string Name { get; init; } = string.Empty;
    /// <summary>创建时写入的参数快照（JSON）。</summary>
    public string? Payload { get; init; }
    /// <summary>已记录的外部系统任务 id。</summary>
    public string? ExternalId { get; init; }
    /// <summary>创建者用户 id。</summary>
    public long OwnerId { get; init; }
    /// <summary>重启前最后已知状态。</summary>
    public TaskState LastState { get; init; }
    /// <summary>阶段检查点（JSON，由任务工作负载或对账处理器写入）。</summary>
    public string? Checkpoint { get; init; }
    /// <summary>上次对账结果。</summary>
    public TaskRecoveryState RecoveryState { get; init; }
    /// <summary>文件级明细（目录复制、移动与转移的逐文件回执）。</summary>
    public IReadOnlyList<TaskItem> Items { get; init; } = [];
}

/// <summary>重启对账处理器的结论类型。</summary>
public enum TaskRecoveryAction
{
    /// <summary>核对后确认任务已完成，直接标记成功。</summary>
    Completed = 0,
    /// <summary>用处理器重建的工作负载继续执行（自动续跑或重试）。</summary>
    Retry = 1,
    /// <summary>状态不明，进入待确认；等待用户确认重试或完成。</summary>
    NeedsConfirmation = 2,
    /// <summary>不可恢复，标记失败并在错误信息中说明原因与重新发起方式。</summary>
    Unrecoverable = 3,
    /// <summary>外部服务暂不可用，稍后按退避策略重新对账（不重新提交操作）。</summary>
    RetryLater = 4,
}

/// <summary>重启对账结论。</summary>
public sealed class TaskRecoveryOutcome
{
    /// <summary>结论类型。</summary>
    public required TaskRecoveryAction Action { get; init; }
    /// <summary>结论说明（写入错误或恢复备注）。</summary>
    public string? Message { get; init; }
    /// <summary>Action 为 Retry 时续跑的工作负载。</summary>
    public Func<ITaskContext, CancellationToken, Task>? Work { get; init; }
    /// <summary>Action 为 NeedsConfirmation 时，用户确认重试后使用的工作负载。</summary>
    public Func<ITaskContext, CancellationToken, Task>? RetryWork { get; init; }
    /// <summary>Action 为 NeedsConfirmation 时，用户确认删除源文件后使用的工作负载（仅移动任务）。</summary>
    public Func<ITaskContext, CancellationToken, Task>? DeleteSourceWork { get; init; }

    /// <summary>构造「已完成」结论。</summary>
    public static TaskRecoveryOutcome Completed(string? message = null) =>
        new() { Action = TaskRecoveryAction.Completed, Message = message };

    /// <summary>构造「继续执行」结论。</summary>
    public static TaskRecoveryOutcome Retry(Func<ITaskContext, CancellationToken, Task> work, string? message = null) =>
        new() { Action = TaskRecoveryAction.Retry, Work = work, Message = message };

    /// <summary>构造「待确认」结论。</summary>
    public static TaskRecoveryOutcome NeedsConfirmation(
        string message,
        Func<ITaskContext, CancellationToken, Task>? retryWork = null,
        Func<ITaskContext, CancellationToken, Task>? deleteSourceWork = null) =>
        new()
        {
            Action = TaskRecoveryAction.NeedsConfirmation,
            Message = message,
            RetryWork = retryWork,
            DeleteSourceWork = deleteSourceWork,
        };

    /// <summary>构造「不可恢复」结论。</summary>
    public static TaskRecoveryOutcome Unrecoverable(string message) =>
        new() { Action = TaskRecoveryAction.Unrecoverable, Message = message };

    /// <summary>构造「延迟重新对账」结论。</summary>
    public static TaskRecoveryOutcome RetryLater(string message) =>
        new() { Action = TaskRecoveryAction.RetryLater, Message = message };
}

/// <summary>
/// 某类任务的重启对账处理器。实现类由宿主注册为 <c>ITaskRecoveryHandler</c>，
/// <see cref="ITaskService.RestoreAsync"/> 启动时按任务类型匹配调用。
/// </summary>
public interface ITaskRecoveryHandler
{
    /// <summary>是否能处理该任务类型。</summary>
    bool CanHandle(TaskType type);
    /// <summary>
    /// 对账一条因服务重启而中断的任务。实现必须只读核对现状（不执行覆盖性写操作），
    /// 并把需要继续执行的动作通过 <see cref="TaskRecoveryOutcome.Work"/> 返回。
    /// </summary>
    Task<TaskRecoveryOutcome> ReconcileAsync(TaskRecoveryContext context, CancellationToken ct = default);
}

/// <summary>
/// 单类任务的能力声明（E1 能力表数据源）。
/// </summary>
public sealed class TaskCapabilityInfo
{
    /// <summary>任务类型。</summary>
    [JsonIgnore]
    public required TaskType Type { get; init; }
    /// <summary>接口使用的 snake_case 别名。</summary>
    [JsonPropertyName("type")]
    public required string Key { get; init; }
    /// <summary>是否支持暂停。</summary>
    [JsonPropertyName("pause")]
    public bool CanPause { get; init; }
    /// <summary>是否支持从暂停继续。</summary>
    [JsonPropertyName("resume")]
    public bool CanResume { get; init; }
    /// <summary>是否支持取消。</summary>
    [JsonPropertyName("cancel")]
    public bool CanCancel { get; init; } = true;
    /// <summary>是否支持进程内重试（失败/取消后）。</summary>
    [JsonPropertyName("retry")]
    public bool CanRetry { get; init; } = true;
    /// <summary>重启后的恢复方式：none / auto / confirm。</summary>
    [JsonPropertyName("reconcile")]
    public string Reconcile { get; init; } = "none";
}
