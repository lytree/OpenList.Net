namespace OpenList.Core.Drivers;

public sealed record StorageCapacity(long TotalBytes, long AvailableBytes);

public interface IStorageCapacityProvider
{
    Task<StorageCapacity?> GetCapacityAsync(CancellationToken ct);
}
