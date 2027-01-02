using OpenList.Core.Interfaces;

namespace OpenList.Infrastructure.Backup;

/// <summary>
/// 单实例恢复维护门：后台操作持有读计数，恢复持有独占状态。
/// 这里不使用 ReaderWriterLockSlim：它的读/写锁与线程亲和，而 async 操作可能在
/// 另一个线程完成并释放许可。此实现只维护进程内计数，可安全跨 await 释放。
/// </summary>
public sealed class BackupMaintenanceGate : IOperationMaintenanceGate
{
    private readonly object _sync = new();
    private int _activeReaders;
    private volatile bool _restoring;
    private volatile bool _faulted;
    private Guid _restoreGeneration = Guid.NewGuid();

    // Process-local recovery proof, not a permission. Only a restore that
    // actually enters the exclusive gate invalidates previously captured plans.
    public Guid RestoreGeneration { get { lock (_sync) return _restoreGeneration; } }

    public bool IsRestoring => _restoring || _faulted;

    public IDisposable EnterBackgroundOperation() =>
        TryEnterBackgroundOperation() ?? throw new BackupException(
            "Database restore is in progress; background task creation is temporarily blocked.", 409);

    public IDisposable? TryEnterBackgroundOperation()
    {
        lock (_sync)
        {
            if (_restoring || _faulted) return null;
            _activeReaders++;
            return new ReaderScope(this);
        }
    }

    public IDisposable BeginRestore()
    {
        lock (_sync)
        {
            if (_faulted)
                throw new BackupException("Backup maintenance is locked after a failed rollback. Investigate the database and restart the server after recovery.", 409);
            if (_restoring || _activeReaders != 0)
            {
                throw new BackupException(
                    "Wait for running tasks and scans to finish or cancel them before restoring.", 409);
            }
            _restoreGeneration = Guid.NewGuid();
            _restoring = true;
            return new RestoreScope(this);
        }
    }

    public void EnsureWritesAllowed(string operation)
    {
        if (_faulted)
            throw new BackupException($"Database maintenance is locked after a failed restore rollback; {operation} is blocked until restart and recovery.", 409);
        if (_restoring)
            throw new BackupException($"Database restore is in progress; {operation} is temporarily blocked.", 409);
    }

    /// <summary>回滚失败后闭锁写入；只能由进程重启清除。</summary>
    public void FaultAfterRollbackFailure()
    {
        lock (_sync)
        {
            _restoring = false;
            _faulted = true;
        }
    }

    private void ExitReader()
    {
        lock (_sync)
        {
            if (_activeReaders > 0) _activeReaders--;
        }
    }

    private void ExitRestore()
    {
        lock (_sync)
        {
            _restoring = false;
        }
    }

    private sealed class ReaderScope : IDisposable
    {
        private BackupMaintenanceGate? _owner;
        public ReaderScope(BackupMaintenanceGate owner) => _owner = owner;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ExitReader();
    }

    private sealed class RestoreScope : IDisposable
    {
        private BackupMaintenanceGate? _owner;
        public RestoreScope(BackupMaintenanceGate owner) => _owner = owner;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ExitRestore();
    }
}
