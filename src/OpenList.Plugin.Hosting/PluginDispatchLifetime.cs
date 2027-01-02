using OpenList.Plugin.Abstractions;

namespace OpenList.Plugin.Hosting;

/// <summary>Process-local, cooperative dispatch counts only. Does not prove
/// that plugin code, other processes, stores or the database are quiescent.</summary>
public sealed record PluginDispatchActivity(long ActiveCalls, long HeldResources,
    bool AdmissionClosed, bool DisposalUncertain);

/// <summary>Exclusive cooperative dispatch barrier for one PluginHost instance.
/// It is not a backup freeze token, does not stop host lifecycle or other
/// stores, and never authorizes export/restore.</summary>
public sealed class PluginDispatchDrainLease : IDisposable
{
    private Action? _release;
    internal PluginDispatchDrainLease(Action release) => _release = release;
    public bool CanSealBackup => false;
    public bool IsGlobalFreeze => false;
    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
}

public sealed partial class PluginHost
{
    private readonly object _dispatchLifetimeSync = new();
    private long _dispatchCalls, _dispatchResources, _drainGeneration;
    private int _drainRequested;
    private bool _disposalUncertain;
    private TaskCompletionSource? _drainSignal;

    public PluginDispatchActivity DispatchActivity
    {
        get
        {
            lock (_dispatchLifetimeSync)
                return new(_dispatchCalls, _dispatchResources,
                    _drainRequested != 0 || Volatile.Read(ref _dispatchDisposed) != 0,
                    _disposalUncertain);
        }
    }

    private bool IsDrainRequested => Volatile.Read(ref _drainRequested) != 0;

    /// <summary>Close new cooperative SDK dispatches, then wait for previously
    /// admitted calls and returned streams/sessions. A timeout or uncertain
    /// disposal is not a drain; a canceled request throws cancellation and
    /// releases this attempted barrier. No provider calls are forcibly stopped.</summary>
    public Task<PluginDispatchDrainLease?> TryBeginDispatchDrainAsync(TimeSpan timeout,
        CancellationToken ct = default) =>
        TryBeginDispatchDrainAsync(timeout, TimeProvider.System, ct);

    internal async Task<PluginDispatchDrainLease?> TryBeginDispatchDrainAsync(TimeSpan timeout,
        TimeProvider clock, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(clock);
        if (timeout < TimeSpan.Zero || timeout > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        ct.ThrowIfCancellationRequested();
        long generation;
        Task wait;
        lock (_dispatchLifetimeSync)
        {
            if (_drainRequested != 0 || _disposalUncertain || Volatile.Read(ref _dispatchDisposed) != 0)
                return null;
            generation = ++_drainGeneration;
            Volatile.Write(ref _drainRequested, 1);
            _drainSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            wait = _drainSignal.Task;
            SignalDrain();
        }

        bool handedOff = false;
        try
        {
            await wait.WaitAsync(timeout, clock, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            lock (_dispatchLifetimeSync)
            {
                if (_disposalUncertain || Volatile.Read(ref _dispatchDisposed) != 0 ||
                    _dispatchCalls != 0 || _dispatchResources != 0 || _drainGeneration != generation)
                    return null;
                handedOff = true;
                return new PluginDispatchDrainLease(() => EndDrain(generation));
            }
        }
        catch (TimeoutException) { return null; }
        finally
        {
            if (!handedOff) EndDrain(generation);
        }
    }

    private void EndDrain(long generation)
    {
        lock (_dispatchLifetimeSync)
        {
            if (_drainGeneration != generation) return;
            _drainSignal = null;
            Volatile.Write(ref _drainRequested, 0);
        }
    }

    // Called under _dispatchLifetimeSync. Never run user/plugin code or
    // continuations synchronously while the process-wide admission lock is held.
    private void SignalDrain()
    {
        if (_drainRequested != 0 &&
            (_disposalUncertain || Volatile.Read(ref _dispatchDisposed) != 0 ||
             (_dispatchCalls == 0 && _dispatchResources == 0)))
            _drainSignal?.TrySetResult();
    }

    private void NotifyDispatchDisposed()
    {
        lock (_dispatchLifetimeSync) SignalDrain();
    }

    private DispatchCall BeginDispatchCall(PluginDescriptor descriptor)
    {
        lock (_dispatchLifetimeSync)
        {
            if (_drainRequested != 0 || Volatile.Read(ref _dispatchDisposed) != 0)
                throw new PluginException(PluginErrorKind.TemporarilyUnavailable,
                    "Plugin dispatch is temporarily unavailable.", retryable: false);
            _dispatchCalls++;
            return new DispatchCall(this, descriptor.Id);
        }
    }

    /// <summary>Explicit capability for one already admitted call. Resource
    /// retention is atomic relative to ending that call, including when the
    /// barrier was requested while the call was in progress.</summary>
    internal sealed class DispatchCall(PluginHost host, string pluginId) : IDisposable
    {
        private bool _live = true; // protected by host._dispatchLifetimeSync
        internal DispatchResource Retain()
        {
            lock (host._dispatchLifetimeSync)
            {
                if (!_live) throw new InvalidOperationException("Dispatch call has already completed.");
                host._dispatchResources++;
                Interlocked.Increment(ref host.Counter(pluginId).Held);
                return new DispatchResource(host, pluginId);
            }
        }
        internal Stream RetainStream(Stream stream)
        {
            ArgumentNullException.ThrowIfNull(stream);
            return new DispatchTrackedStream(stream, Retain());
        }
        public void Dispose()
        {
            lock (host._dispatchLifetimeSync)
            {
                if (!_live) return;
                _live = false;
                host._dispatchCalls--;
                host.SignalDrain();
            }
        }
    }

    /// <summary>Retained resource lease. A failed dispose deliberately leaves
    /// the resource counted and permanently disqualifies this host instance
    /// from successful drain. No guessed cleanup or automatic replay.</summary>
    internal sealed class DispatchResource(PluginHost owner, string pluginId)
    {
        private PluginHost? _owner = owner;
        internal void Finish(bool disposed)
        {
            var host = Interlocked.Exchange(ref _owner, null);
            if (host is null) return;
            lock (host._dispatchLifetimeSync)
            {
                if (disposed)
                {
                    host._dispatchResources--;
                    Interlocked.Decrement(ref host.Counter(pluginId).Held);
                }
                else host._disposalUncertain = true;
                host.SignalDrain();
            }
        }
    }
}

/// <summary>Preserves the returned Stream interface while retaining its host
/// resource lease through successful close AND all already-started IO. EOF
/// does not close the stream. A second Dispose cannot release a pending one.</summary>
internal sealed class DispatchTrackedStream(Stream inner, PluginHost.DispatchResource lease) : Stream
{
    private readonly object _sync = new();
    private bool _disposing, _disposalSucceeded;
    private int _active;


    private IDisposable BeginUse()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposing, this);
            _active++;
            return new IoScope(this);
        }
    }

    private sealed class IoScope(DispatchTrackedStream owner) : IDisposable
    {
        private DispatchTrackedStream? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.EndUse();
    }

    private void EndUse()
    {
        bool release;
        lock (_sync)
        {
            _active--;
            release = _active == 0 && _disposalSucceeded;
        }
        if (release) lease.Finish(true);
    }

    private bool BeginDispose()
    {
        lock (_sync)
        {
            if (_disposing) return false;
            _disposing = true;
            return true;
        }
    }

    private void EndDispose(bool success)
    {
        bool release;
        lock (_sync)
        {
            _disposalSucceeded = success;
            release = success && _active == 0;
        }
        if (!success) lease.Finish(false);
        else if (release) lease.Finish(true);
    }

    private bool Capability(Func<bool> query)
    {
        IDisposable use;
        lock (_sync)
        {
            if (_disposing) return false;
            _active++;
            use = new IoScope(this);
        }
        using (use) return query();
    }
    public override bool CanRead => Capability(() => inner.CanRead);
    public override bool CanSeek => Capability(() => inner.CanSeek);
    public override bool CanWrite => Capability(() => inner.CanWrite);
    public override bool CanTimeout => Capability(() => inner.CanTimeout);
    public override long Length { get { using var use = BeginUse(); return inner.Length; } }
    public override long Position
    {
        get { using var use = BeginUse(); return inner.Position; }
        set { using var use = BeginUse(); inner.Position = value; }
    }
    public override int ReadTimeout
    {
        get { using var use = BeginUse(); return inner.ReadTimeout; }
        set { using var use = BeginUse(); inner.ReadTimeout = value; }
    }
    public override int WriteTimeout
    {
        get { using var use = BeginUse(); return inner.WriteTimeout; }
        set { using var use = BeginUse(); inner.WriteTimeout = value; }
    }
    public override void Flush() { using var use = BeginUse(); inner.Flush(); }
    public override async Task FlushAsync(CancellationToken ct)
    { using var use = BeginUse(); await inner.FlushAsync(ct).ConfigureAwait(false); }
    public override int Read(byte[] buffer, int offset, int count)
    { using var use = BeginUse(); return inner.Read(buffer, offset, count); }
    public override int Read(Span<byte> buffer)
    { using var use = BeginUse(); return inner.Read(buffer); }
    public override int ReadByte()
    { using var use = BeginUse(); return inner.ReadByte(); }
    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
    { using var use = BeginUse(); return await inner.ReadAsync(buffer, offset, count, ct).ConfigureAwait(false); }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    { using var use = BeginUse(); return await inner.ReadAsync(buffer, ct).ConfigureAwait(false); }
    public override void Write(byte[] buffer, int offset, int count)
    { using var use = BeginUse(); inner.Write(buffer, offset, count); }
    public override void Write(ReadOnlySpan<byte> buffer)
    { using var use = BeginUse(); inner.Write(buffer); }
    public override void WriteByte(byte value)
    { using var use = BeginUse(); inner.WriteByte(value); }
    public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
    { using var use = BeginUse(); await inner.WriteAsync(buffer, offset, count, ct).ConfigureAwait(false); }
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    { using var use = BeginUse(); await inner.WriteAsync(buffer, ct).ConfigureAwait(false); }
    public override long Seek(long offset, SeekOrigin origin)
    { using var use = BeginUse(); return inner.Seek(offset, origin); }
    public override void SetLength(long value)
    { using var use = BeginUse(); inner.SetLength(value); }

    protected override void Dispose(bool disposing)
    {
        if (disposing && BeginDispose())
        {
            bool success = false;
            try { inner.Dispose(); success = true; }
            finally { EndDispose(success); }
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (BeginDispose())
        {
            bool success = false;
            try { await inner.DisposeAsync().ConfigureAwait(false); success = true; }
            finally { EndDispose(success); }
        }
        GC.SuppressFinalize(this);
    }
}
