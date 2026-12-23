namespace OpenList.Core.Models;

/// <summary>
/// 后台任务的文件级检查点明细（表 <c>x_task_items</c>）。
/// 仅用于目录复制、移动与多文件转移，记录每个文件的执行阶段与源/目标快照，
/// 重启后跳过已完成的文件。
/// </summary>
public sealed class TaskItem
{
    /// <summary>主键。</summary>
    public long Id { get; set; }
    /// <summary>所属任务 id。</summary>
    public string TaskId { get; set; } = string.Empty;
    /// <summary>任务内相对路径（单文件任务使用文件名）。</summary>
    public string RelativePath { get; set; } = string.Empty;
    /// <summary>执行阶段：writing / completed / failed。</summary>
    public string Stage { get; set; } = string.Empty;
    /// <summary>源文件大小（字节）。</summary>
    public long SourceSize { get; set; }
    /// <summary>目标文件大小（字节），未写入时为 0。</summary>
    public long DestinationSize { get; set; }
    /// <summary>最近一次错误信息，可为空。</summary>
    public string? Error { get; set; }
    /// <summary>更新时间。</summary>
    public DateTimeOffset UpdatedAt { get; set; }
}
