using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;

namespace OpenList.Media.Services;

internal sealed class MediaLibraryLease : IDisposable
{
    private static readonly ConcurrentDictionary<(string, long), byte> Active = new();
    private readonly (string, long) _id;
    private MediaLibraryLease((string, long) id) => _id = id;
    public static MediaLibraryLease? TryAcquire(OpenListDbContext db, long id)
    {
        var connection = db.Database.GetDbConnection();
        var source = connection.DataSource is "" or ":memory:"
            ? System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(connection).ToString()
            : connection.DataSource + "/" + connection.Database;
        return Active.TryAdd((source, id), 0) ? new((source, id)) : null;
    }
    public void Dispose() => Active.TryRemove(_id, out _);
}
