using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Scraper;
using OpenList.Plugin.Storage;

namespace OpenList.Plugin.Hosting;

public sealed partial class PluginHost
{
    private sealed class DispatchCounter
    {
        public readonly object Sync = new();
        public int Quiesced;
        public long Active;
        public long Held;
        public long Completed;
        public long Failed;
    }
    private readonly ConcurrentDictionary<string, DispatchCounter> _dispatch = new(StringComparer.OrdinalIgnoreCase);
    private int _dispatchDisposed;
    private DispatchCounter Counter(string id) => _dispatch.GetOrAdd(id, static _ => new DispatchCounter());

    // Latching prevents disable + enable from reactivating old provider references.
    // Re-enable requires a fresh host load. No forced interruption or ALC unload.
    internal void QuiesceDispatch(string id)
    {
        var counter = Counter(id);
        lock (counter.Sync) Interlocked.Exchange(ref counter.Quiesced, 1);
    }

    internal bool IsDispatchAvailable(PluginDescriptor descriptor)
    {
        if (IsDrainRequested) return false;
        try { return IsDispatchAvailable(descriptor, _stateStore.Load()); }
        catch (PluginHostException) { return false; }
    }
    private bool IsDispatchAvailable(PluginDescriptor descriptor, PluginStateDocument state, bool alreadyAdmitted = false)
    {
        if ((!alreadyAdmitted && IsDrainRequested) || Volatile.Read(ref _dispatchDisposed) != 0 ||
            Volatile.Read(ref Counter(descriptor.Id).Quiesced) != 0)
            return false;
        var exists = state.Plugins.TryGetValue(descriptor.Id, out var entry);
        if (descriptor.Source == "external" && !exists || entry?.Enabled == false)
        {
            QuiesceDispatch(descriptor.Id);
            return false;
        }
        return descriptor.Status == PluginRuntimeStatus.Loaded;
    }

    // The state read is the admission point; admitted calls may finish after disable.
    // This is a cooperative host API gate, not a CLR isolation/security sandbox.
    internal Task<T> DispatchAsync<T>(PluginDescriptor descriptor, Func<Task<T>> invoke, CancellationToken ct) =>
        DispatchWithLifetimeAsync(descriptor, _ => invoke(), ct);

    internal async Task<T> DispatchWithLifetimeAsync<T>(PluginDescriptor descriptor,
        Func<DispatchCall, Task<T>> invoke, CancellationToken ct, Func<PluginStateDocument,bool>? stateProof=null)
    {
        ct.ThrowIfCancellationRequested();
        using var admission = BeginDispatchCall(descriptor);
        var counter = Counter(descriptor.Id);
        lock (counter.Sync)
        {
            bool available;
            try { var snapshot=_stateStore.Load();available = IsDispatchAvailable(descriptor, snapshot, alreadyAdmitted: true)&&(stateProof is null||stateProof(snapshot)); }
            catch (PluginHostException) { available = false; }
            if (!available)
                throw new PluginException(PluginErrorKind.TemporarilyUnavailable, "Plugin dispatch is disabled until restart.", retryable: false);
            Interlocked.Increment(ref counter.Active);
        }
        try
        {
            var result = await invoke(admission).ConfigureAwait(false);
            Interlocked.Increment(ref counter.Completed);
            return result;
        }
        catch
        {
            Interlocked.Increment(ref counter.Failed);
            throw;
        }
        finally { Interlocked.Decrement(ref counter.Active); }
    }
    private static IReadOnlyDictionary<string, string?> SnapshotSettings(IReadOnlyDictionary<string, string?> settings) =>
        new ReadOnlyDictionary<string, string?>(new Dictionary<string, string?>(settings, StringComparer.OrdinalIgnoreCase));
}

// These wrappers keep every retained provider/session reference behind the same
// admission barrier. Existing streams already granted pre-disable may drain.
// Optional write/move marker interfaces exactly reflect the actual plugin session.
internal class GuardedStorageSession(PluginHost host, PluginDescriptor descriptor,
    IStorageMountSession inner, PluginHost.DispatchResource lifetime) : IStorageMountSession
{
    private int _disposed;
    protected IStorageMountSession Inner { get; } = inner;

    internal static async Task<IStorageMountSession> WrapAsync(PluginHost host, PluginDescriptor descriptor,
        IStorageMountSession inner, PluginHost.DispatchCall admission)
    {
        var held = admission.Retain();
        try
        {
            return inner switch
            {
                IStorageWriteSession when inner is IStorageMoveSession => new GuardedWriteMoveSession(host, descriptor, inner, held),
                IStorageWriteSession => new GuardedWriteSession(host, descriptor, inner, held),
                IStorageMoveSession => new GuardedMoveSession(host, descriptor, inner, held),
                _ => new GuardedStorageSession(host, descriptor, inner, held),
            };
        }
        catch
        {
            bool disposed = false;
            try { await inner.DisposeAsync().ConfigureAwait(false); disposed = true; }
            finally { held.Finish(disposed); }
            throw;
        }
    }

    public string? StableStorageId { get; } = inner.StableStorageId;
    protected Task<T> Run<T>(Func<Task<T>> invoke, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return host.DispatchAsync(descriptor, invoke, ct);
    }
    public Task<StorageListResult> ListAsync(StorageListRequest request, CancellationToken ct) =>
        Run(() => Inner.ListAsync(request, ct), ct);
    public Task<StorageObjectInfo> StatAsync(string path, CancellationToken ct) =>
        Run(() => Inner.StatAsync(path, ct), ct);
    public Task<Stream> OpenReadAsync(string path, long? offset, long? length, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return host.DispatchWithLifetimeAsync(descriptor, async admission =>
            admission.RetainStream(await Inner.OpenReadAsync(path, offset, length, ct).ConfigureAwait(false)), ct);
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        bool disposed = false;
        try { await Inner.DisposeAsync().ConfigureAwait(false); disposed = true; }
        finally { lifetime.Finish(disposed); }
    }
}
internal sealed class GuardedWriteSession(PluginHost host, PluginDescriptor descriptor, IStorageMountSession inner,
    PluginHost.DispatchResource lifetime) : GuardedStorageSession(host, descriptor, inner, lifetime), IStorageWriteSession
{
    public Task<StorageWriteResult> WriteAsync(StorageWriteRequest request, CancellationToken ct) =>
        Run(() => ((IStorageWriteSession)Inner).WriteAsync(request, ct), ct);
}
internal sealed class GuardedMoveSession(PluginHost host, PluginDescriptor descriptor, IStorageMountSession inner,
    PluginHost.DispatchResource lifetime) : GuardedStorageSession(host, descriptor, inner, lifetime), IStorageMoveSession
{
    public Task<StorageMoveResult> MoveAsync(StorageMoveRequest request, CancellationToken ct) =>
        Run(() => ((IStorageMoveSession)Inner).MoveAsync(request, ct), ct);
}
internal sealed class GuardedWriteMoveSession(PluginHost host, PluginDescriptor descriptor, IStorageMountSession inner,
    PluginHost.DispatchResource lifetime) : GuardedStorageSession(host, descriptor, inner, lifetime), IStorageWriteSession, IStorageMoveSession
{
    public Task<StorageWriteResult> WriteAsync(StorageWriteRequest request, CancellationToken ct) =>
        Run(() => ((IStorageWriteSession)Inner).WriteAsync(request, ct), ct);
    public Task<StorageMoveResult> MoveAsync(StorageMoveRequest request, CancellationToken ct) =>
        Run(() => ((IStorageMoveSession)Inner).MoveAsync(request, ct), ct);
}

internal sealed class GuardedScraper(PluginHost host, PluginDescriptor descriptor, IScraperPlugin inner) : IScraperPlugin
{
    // Initialization is performed once by the host, never by an exposed reference.
    void IOpenListPlugin.Initialize(IPluginEnvironment environment) =>
        throw new PluginException(PluginErrorKind.NotSupported, "Only the host initializes plugins.", retryable: false);
    public Task<ScraperSearchResult> SearchAsync(ScraperSearchRequest request, CancellationToken ct) =>
        host.DispatchAsync(descriptor, () => inner.SearchAsync(request, ct), ct);
    public Task<ScraperDetails> GetDetailsAsync(ScraperDetailsRequest request, CancellationToken ct) =>
        host.DispatchAsync(descriptor, () => inner.GetDetailsAsync(request, ct), ct);
    public Task<ScraperArtworkContent> OpenArtworkAsync(ScraperArtworkRequest request, CancellationToken ct) =>
        host.DispatchWithLifetimeAsync(descriptor, async admission =>
        {
            var result = await inner.OpenArtworkAsync(request, ct).ConfigureAwait(false);
            return new ScraperArtworkContent
            {
                ContentType = result.ContentType,
                Version = result.Version,
                Content = admission.RetainStream(result.Content)
            };
        }, ct);
}
