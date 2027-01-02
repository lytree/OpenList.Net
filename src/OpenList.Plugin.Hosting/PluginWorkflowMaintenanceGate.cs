using OpenList.Plugin.Abstractions;

namespace OpenList.Plugin.Hosting;

/// <summary>Opt-in, process-local cooperative admission for one configured
/// host's workflow runtime/journal only. No production configuration binding,
/// no authority to freeze other stores, stop a host or create a backup.</summary>
internal sealed class PluginWorkflowMaintenanceGate
{
    private readonly object _sync = new();
    private long _generation;
    private readonly HashSet<Permit> _active = [];
    private bool _closed, _uncertain;
    private TaskCompletionSource? _drained;
    private string? _root;
    private PluginHost? _boundHost;

    // An opted gate is owned by one concrete PluginHost for its lifetime,
    // not by any new Host that happens to use the same path/options.
    internal void BindHost(PluginHost host)
    {
        if (!ReferenceEquals(host.Options.PrototypeWorkflowMaintenance, this) ||
            host.Options.RequirePrototypeRootFence || host.Options.PrototypeRootFence is not null)
            throw Denied("Prototype workflow gate is not configured for this host.");
        BindRoot(host.Options.DataDirectory);
        lock (_sync)
        {
            if (_boundHost is not null && !ReferenceEquals(_boundHost, host))
                throw Denied("Prototype workflow gate belongs to another host instance.");
            _boundHost ??= host;
        }
    }

    internal bool IsBoundHost(PluginHost host)
    {
        if (!ReferenceEquals(host.Options.PrototypeWorkflowMaintenance, this)) return false;
        string root;
        try { root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(host.Options.DataDirectory)); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) { return false; }
        lock (_sync)
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return ReferenceEquals(_boundHost, host) && _root is not null &&
                string.Equals(_root, root, comparison);
        }
    }

    internal void BindRoot(string root)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        lock (_sync)
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (_root is not null && !string.Equals(_root, root, comparison))
                throw Denied("Prototype workflow gate has a different configured root.");
            _root ??= root;
        }
    }

    internal (long Active, bool Closed, bool JournalUncertain) Activity
    {
        get { lock (_sync) return (_active.Count, _closed, _uncertain); }
    }

    internal Permit Enter()
    {
        lock (_sync)
        {
            if (_closed || _uncertain)
                throw Denied("Prototype workflow maintenance admission is closed.");
            var permit = new Permit(this);
            _active.Add(permit);
            return permit;
        }
    }

    // An existing admitted operation may finish even while a drain waits.
    // Never grant a new or foreign permit at a journal transition.
    internal void Require(Permit? permit)
    {
        lock (_sync)
            if (permit is null || !_active.Contains(permit) || !permit.BelongsTo(this))
                throw Denied("Original workflow maintenance permit required.");
    }

    private static PluginException Denied(string message) => new(PluginErrorKind.TemporarilyUnavailable, message, retryable: false);

    private void Fault(Permit permit)
    {
        lock (_sync)
        {
            if (!_active.Contains(permit)) return;
            _uncertain = true;
            _closed = true;
            _drained?.TrySetResult();
        }
    }

    private void Exit(Permit permit)
    {
        lock (_sync)
        {
            _active.Remove(permit);
            if (_active.Count == 0) _drained?.TrySetResult();
        }
    }

    internal Task<DrainLease?> TryBeginDrainAsync(TimeSpan timeout, CancellationToken ct = default) =>
        TryBeginDrainAsync(timeout, TimeProvider.System, ct);

    internal async Task<DrainLease?> TryBeginDrainAsync(TimeSpan timeout, TimeProvider clock, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(clock);
        if (timeout < TimeSpan.Zero || timeout > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        ct.ThrowIfCancellationRequested();
        long generation;
        Task wait;
        lock (_sync)
        {
            if (_closed || _uncertain) return null;
            generation = ++_generation;
            _closed = true;
            _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
            wait = _drained.Task;
            if (_active.Count == 0) _drained.TrySetResult();
        }

        bool handedOff = false;
        try
        {
            await wait.WaitAsync(timeout, clock, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            lock (_sync)
            {
                if (_uncertain || _active.Count != 0 || _generation != generation) return null;
                handedOff = true;
                return new DrainLease(() => EndDrain(generation));
            }
        }
        catch (TimeoutException) { return null; }
        finally { if (!handedOff) EndDrain(generation); }
    }

    private void EndDrain(long generation)
    {
        lock (_sync)
        {
            if (_generation != generation) return;
            _drained = null;
            _closed = _uncertain;
        }
    }

    internal sealed class Permit : IDisposable
    {
        private PluginWorkflowMaintenanceGate? _owner;
        internal Permit(PluginWorkflowMaintenanceGate owner) => _owner = owner;
        internal bool BelongsTo(PluginWorkflowMaintenanceGate owner) => ReferenceEquals(Volatile.Read(ref _owner), owner);
        internal void JournalUncertain() => Volatile.Read(ref _owner)?.Fault(this);
        internal bool JournalIsUncertain => Volatile.Read(ref _owner)?.Activity.JournalUncertain ?? false;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Exit(this);
    }

    internal sealed class DrainLease : IDisposable
    {
        private Action? _end;
        internal DrainLease(Action end) => _end = end;
        internal bool CanSealBackup => false;
        internal bool IsGlobalFreeze => false;
        public void Dispose() => Interlocked.Exchange(ref _end, null)?.Invoke();
    }
}
