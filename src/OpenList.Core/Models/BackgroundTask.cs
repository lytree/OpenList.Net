using OpenList.Core.Interfaces;

namespace OpenList.Core.Models;

/// <summary>
/// 后台任务的持久化记录（表 <c>x_tasks</c>）。
/// <para>
/// 运行中的工作负载（闭包）只存在于进程内存；本实体保存状态快照和重启对账所需的数据：
/// 参数快照 <see cref="Payload"/>、外部任务 id <see cref="ExternalId"/>、对账去重键
/// <see cref="DedupeKey"/> 与上次对账结果 <see cref="RecoveryState"/>。
/// 服务重启时由 <see cref="ITaskService.RestoreAsync"/> 交给对应类型的恢复处理器核对，
/// 不能恢复的任务会被标记为失败并说明重新发起方式。
/// </para>
/// </summary>
public sealed class BackgroundTask
{
    /// <summary>任务 id（格式 <c>&lt;type&gt;-&lt;序号&gt;</c>）。</summary>
    public string Id { get; set; } = string.Empty;
    /// <summary>任务类型。</summary>
    public TaskType Type { get; set; }
    /// <summary>任务名称。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>任务状态。</summary>
    public TaskState State { get; set; } = TaskState.Pending;
    /// <summary>当前进度（字节）。</summary>
    public long Progress { get; set; }
    /// <summary>总量（字节）。</summary>
    public long Total { get; set; }
    /// <summary>创建时间。</summary>
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>开始时间。</summary>
    public DateTimeOffset? StartTime { get; set; }
    /// <summary>结束时间。</summary>
    public DateTimeOffset? EndTime { get; set; }
    /// <summary>错误信息。</summary>
    public string? Error { get; set; }
    /// <summary>创建者用户名。</summary>
    public string Creator { get; set; } = string.Empty;
    /// <summary>创建者用户 id（0 = 系统任务）。</summary>
    public long OwnerId { get; set; }
    /// <summary>重启对账所需的参数快照（JSON），按任务类型解释。</summary>
    public string? Payload { get; set; }
    /// <summary>外部系统任务 id（如下载工具返回的 gid / hash）。</summary>
    public string? ExternalId { get; set; }
    /// <summary>阶段检查点（JSON：执行阶段、已完成文件数、是否已删除源文件等）。</summary>
    public string? Checkpoint { get; set; }
    /// <summary>重启对账结果。</summary>
    public TaskRecoveryState RecoveryState { get; set; } = TaskRecoveryState.None;
    /// <summary>重启对账说明（原因、处理建议或恢复备注）。</summary>
    public string? RecoveryMessage { get; set; }
    /// <summary>对账去重键：同一键已有任务记录时复用已有任务，避免重启后重复创建转移任务。</summary>
    public string? DedupeKey { get; set; }
}
