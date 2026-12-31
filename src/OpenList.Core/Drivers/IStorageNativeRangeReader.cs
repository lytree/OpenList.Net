namespace OpenList.Core.Drivers;

/// <summary>
/// Host-private read capability for projecting existing drivers into SDK storage sessions.
/// Object metadata and authorization remain the caller's responsibility; never return external URLs.
/// Implementations must deliver the exact requested extent or fail, and dispose remote responses.
/// </summary>
public interface IStorageNativeRangeReader
{
    Task<Stream> OpenNativeRangeAsync(string path, long offset, long length, long objectSize, CancellationToken ct);
}
