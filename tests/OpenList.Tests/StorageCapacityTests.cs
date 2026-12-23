using System.Text.Json;
using OpenList.Core.Drivers;
using OpenList.Drivers.Local;
using OpenList.Drivers.Cloud.AliyundriveOpen;
using OpenList.Infrastructure.Services;

namespace OpenList.Tests;

public class StorageCapacityTests
{
    private sealed class Provider(Func<CancellationToken, Task<StorageCapacity?>> query) : IStorageCapacityProvider
    {
        public int Calls;
        public Task<StorageCapacity?> GetCapacityAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return query(ct);
        }
    }

    [Test]
    public async Task LocalVolume()
    {
        using var driver = new LocalDriver();
        await driver.InitAsync(new DriverConfig { Addition = JsonSerializer.Serialize(new { root_folder_path = Environment.CurrentDirectory }) });
        var sample = await new StorageCapacityService().ReadAsync(driver, false, default);
        await Assert.That(sample.TotalBytes > 0).IsTrue();
        await Assert.That(sample.AvailableBytes >= 0).IsTrue();
        await Assert.That(sample.SampledAt).IsNotNull();
    }

    [Test]
    public async Task ConcurrentRefreshAndIsolation()
    {
        var gate = new TaskCompletionSource<StorageCapacity?>();
        var first = new Provider(_ => gate.Task);
        var second = new Provider(_ => Task.FromResult<StorageCapacity?>(null));
        var service = new StorageCapacityService();
        var pending = service.ReadAsync(first, false, default);
        var shared = service.ReadAsync(first, true, default);
        gate.SetResult(new(100, 0));
        await Assert.That((await pending).Status).IsEqualTo("full");
        await Assert.That((await shared).AvailableBytes).IsEqualTo(0L);
        await service.ReadAsync(first, false, default);
        await Assert.That(first.Calls).IsEqualTo(1);
        await Assert.That((await service.ReadAsync(second, false, default)).Status).IsEqualTo("unknown");
        await service.ReadAsync(first, true, default);
        await Assert.That(first.Calls).IsEqualTo(2);
        await Assert.That(second.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task TimeoutAndRetry()
    {
        var service = new StorageCapacityService { Timeout = TimeSpan.FromMilliseconds(150) };
        var hang = true;
        var provider = new Provider(async ct =>
        {
            if (hang) await Task.Delay(-1, ct);
            return new(20, 5);
        });
        var result = await service.ReadAsync(provider, false, default);
        await Assert.That(result.Status).IsEqualTo("failed");
        await Assert.That(result.TotalBytes).IsNull();
        hang = false;
        await Assert.That((await service.ReadAsync(provider, true, default)).Status).IsEqualTo("ok");
    }

    [Test]
    public async Task AliyunQuota()
    {
        var result = AliyundriveOpenDriver.ParseCapacity("""{"personal_space_info":{"total_size":9000000000,"used_size":100}}""");
        await Assert.That(result!.AvailableBytes).IsEqualTo(8999999900L);
        await Assert.That(AliyundriveOpenDriver.ParseCapacity("{}")).IsNull();
    }
}
