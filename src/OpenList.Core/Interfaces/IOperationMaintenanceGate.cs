namespace OpenList.Core.Interfaces;

/// <summary>
/// 向媒体后台任务暴露数据库恢复维护状态。
/// 进入后台操作后，恢复会等待该操作完成；恢复期间新操作返回 null。
/// </summary>
public interface IOperationMaintenanceGate
{
    bool IsRestoring { get; }

    /// <summary>尝试进入后台操作；恢复正在进行时返回 null。</summary>
    IDisposable? TryEnterBackgroundOperation();
}
