using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;

namespace OpenList.Media.Services;

/// <summary>
/// Process-local reader/writer lease for active root ownership. Concurrent scans of separate
/// libraries remain possible; adding or deleting a library cannot alter the ownership snapshot
/// while a scan or association confirmation is writing. No thread-affine lock across awaits.
/// </summary>
internal sealed class MediaRootOwnershipLease : IDisposable
{
    private sealed class State { internal int Readers; internal bool Writer; }
    private static readonly object Gate = new();
    private static readonly Dictionary<string, State> States = new(StringComparer.Ordinal);
    private readonly string _key;
    private readonly bool _writer;
    private bool _disposed;

    private MediaRootOwnershipLease(string key, bool writer) { _key = key; _writer = writer; }

    internal static MediaRootOwnershipLease? TryRead(OpenListDbContext db) => TryAcquire(db, false);
    internal static MediaRootOwnershipLease? TryWrite(OpenListDbContext db) => TryAcquire(db, true);

    private static MediaRootOwnershipLease? TryAcquire(OpenListDbContext db, bool writer)
    {
        var connection = db.Database.GetDbConnection();
        var key = connection.DataSource is "" or ":memory:"
            ? "connection:" + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(connection)
            : connection.DataSource + "/" + connection.Database;
        lock (Gate)
        {
            if (!States.TryGetValue(key, out var state))
            {
                state = new State();
                States.Add(key, state);
            }
            if (state.Writer || writer && state.Readers != 0) return null;
            if (writer) state.Writer = true;
            else state.Readers++;
            return new(key, writer);
        }
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (_disposed) return;
            _disposed = true;
            var state = States[_key];
            if (_writer) state.Writer = false;
            else state.Readers--;
            if (!state.Writer && state.Readers == 0) States.Remove(_key);
        }
    }
}
