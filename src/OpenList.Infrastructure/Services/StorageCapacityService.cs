using System.Runtime.CompilerServices;
using OpenList.Core.Drivers;

namespace OpenList.Infrastructure.Services;

public sealed record CapacitySnapshot(string Status, long? TotalBytes = null,
    long? AvailableBytes = null, DateTimeOffset? SampledAt = null);

public sealed class StorageCapacityService
{
    // 按驱动实例隔离，重新挂载后不沿用旧账号的配额。
    private readonly ConditionalWeakTable<IStorageCapacityProvider, Entry> _entries = new();
    internal TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(8);

    private sealed class Entry
    {
        public Task<CapacitySnapshot>? Query;
        public DateTimeOffset Expires;
    }

    public Task<CapacitySnapshot> ReadAsync(IStorageCapacityProvider provider, bool refresh, CancellationToken ct)
    {
        var entry = _entries.GetValue(provider, _ => new Entry());
        lock (entry)
        {
            if (entry.Query is null || entry.Query.IsCompleted && (refresh || entry.Expires <= DateTimeOffset.UtcNow))
            {
                entry.Expires = DateTimeOffset.UtcNow.AddSeconds(30);
                entry.Query = QueryAsync(provider);
            }
            // 单个请求取消时，其他等待者仍可取得结果。
            return entry.Query.WaitAsync(ct);
        }
    }

    private async Task<CapacitySnapshot> QueryAsync(IStorageCapacityProvider provider)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        var token = timeout.Token;
        try
        {
            var capacity = await Task.Run(() => provider.GetCapacityAsync(token), token).WaitAsync(token);
            if (capacity is null) return new("unknown");
            var (total, available) = capacity;
            if (total < 0 || available < 0 || available > total) return new("failed");
            return new(available == 0 ? "full" : "ok", total, available, DateTimeOffset.UtcNow);
        }
        catch (Exception) { return new("failed"); }
    }
}
