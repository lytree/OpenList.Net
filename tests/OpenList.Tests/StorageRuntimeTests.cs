using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Configuration;
using OpenList.Core.Drivers;
using OpenList.Core.Drivers.Base;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Tests;

/// <summary>
/// A2 挂载状态（T03）：运行时快照、挂载代次、旧代结果失效、脱敏失败原因、
/// 虚拟根子挂载缺失与扫描/清理时的挂载范围核对。
/// </summary>
public class StorageRuntimeTests
{
    private static readonly User Admin = new() { Id = 1, Username = "admin" };
    private static readonly DateTimeOffset Now = new(2026, 12, 27, 8, 0, 0, TimeSpan.Zero);

    // ------------------------------------------------------------------
    // 运行时快照：成功 / 禁用 / 未知驱动 / 抛错 / 无文件系统
    // ------------------------------------------------------------------

    [Test]
    public async Task Mounted_Storage_Shows_Mounted_With_Unknown_Access()
    {
        var time = new ManualTime(Now);
        var driver = new FakeDriver("Fake", (self, _) =>
        {
            self.SetSystem(new MemoryFileSystem());
            return Task.CompletedTask;
        });
        using var mount = new MountService(driverFactory: _ => driver, time: time);
        var storage = NewStorage(1, "/lib");

        await mount.LoadAsync(storage);

        var snap = mount.GetSnapshot(storage);
        await Assert.That(snap.Enabled).IsTrue();
        await Assert.That(snap.MountState).IsEqualTo(StorageMountStates.Mounted);
        await Assert.That(snap.Generation).IsGreaterThan(0);
        await Assert.That(snap.ChangedAt).IsEqualTo(Now);
        await Assert.That(snap.MountReasonCode).IsNull();
        // 从未访问只显示「未验证」，不得据此认定空盘。
        await Assert.That(snap.LastAccessState).IsEqualTo(StorageAccessStates.Unknown);
        await Assert.That(snap.CheckedAt).IsNull();
        await Assert.That(snap.ReasonCode).IsNull();
        await Assert.That(mount.FindDriverForPath("/lib/sub") == driver).IsTrue();
    }

    [Test]
    public async Task ScopeProofSeparatesStableConfigurationFromRuntimeEpochAndGeneration()
    {
        DriverBase Make(Storage _) => new FakeDriver("Fake", (self, ct) =>
        {
            self.SetSystem(new MemoryFileSystem());
            return Task.CompletedTask;
        });
        using var first = new MountService(driverFactory: Make);
        using var second = new MountService(driverFactory: Make);
        var storage = NewStorage(1, "/lib");
        var configured = new List<ConfiguredMount> { new(1, "/lib",
            MountService.ConfiguredIdentity(storage.Id, storage.MountPath, storage.Driver, storage.Addition)) };
        await first.LoadAsync(storage);
        await second.LoadAsync(storage);
        var a = first.CaptureScope("/lib", configured);
        var b = second.CaptureScope("/lib", configured);
        await Assert.That(a.ConfigurationDigest).IsNotNull();
        await Assert.That(a.ConfigurationDigest).IsEqualTo(b.ConfigurationDigest);
        await Assert.That(a.RuntimeDigest).IsNotEqualTo(b.RuntimeDigest);
        await Assert.That(second.ValidateScope(a, configured).State).IsEqualTo(MountScopeStates.SourceChanged);
        await first.UnloadAsync("/lib");
        await first.LoadAsync(storage);
        var remount = first.CaptureScope("/lib", configured);
        await Assert.That(remount.ConfigurationDigest).IsEqualTo(a.ConfigurationDigest);
        await Assert.That(remount.RuntimeDigest).IsNotEqualTo(a.RuntimeDigest);
        await Assert.That(first.ValidateScope(a, configured).State).IsEqualTo(MountScopeStates.SourceChanged);
        var child = NewStorage(2, "/lib/nested");
        await first.LoadAsync(child);
        await Assert.That(first.CaptureScope("/lib", configured).ConfigurationDigest).IsNull();
        await Assert.That(first.ValidateScope(remount, configured).State).IsEqualTo(MountScopeStates.SourceChanged);
        configured.Add(new(2, "/lib/nested"));
        var nested = first.CaptureScope("/lib", configured);
        await Assert.That(nested.ConfigurationDigest).IsNotEqualTo(remount.ConfigurationDigest);
        await Assert.That(first.CaptureScope("/not-mounted", configured).ConfigurationDigest).IsNull();
        var changed = configured.ToList();
        changed[0] = changed[0] with { ConfigurationIdentity =
            MountService.ConfiguredIdentity(storage.Id, storage.MountPath, storage.Driver, "changed") };
        await Assert.That(first.CaptureScope("/lib", changed).ConfigurationDigest).IsNull();
        await Assert.That(first.ValidateScope(nested, changed).State).IsEqualTo(MountScopeStates.SourceChanged);
    }

    [Test]
    public async Task Disabled_Storage_Is_Distinguished_From_Mount_And_Access_State()
    {
        var driver = new FakeDriver("Fake", (self, _) =>
        {
            self.SetSystem(new MemoryFileSystem());
            return Task.CompletedTask;
        });
        using var mount = new MountService(driverFactory: _ => driver);
        var storage = NewStorage(1, "/lib");
        await mount.LoadAsync(storage);
        var mountedGen = mount.GetSnapshot(storage).Generation;
        mount.RecordAccess("/lib", true);

        await mount.UnloadAsync("/lib");
        storage.Disabled = true;

        var snap = mount.GetSnapshot(storage);
        await Assert.That(snap.Enabled).IsFalse();
        await Assert.That(snap.MountState).IsEqualTo(StorageMountStates.Pending);
        await Assert.That(snap.Generation).IsGreaterThan(mountedGen);
        // 禁用/卸载后旧访问结果不再沿用。
        await Assert.That(snap.LastAccessState).IsEqualTo(StorageAccessStates.Unknown);
        await Assert.That(snap.CheckedAt).IsNull();
        await Assert.That(mount.FindDriverForPath("/lib")).IsNull();
    }

    [Test]
    public async Task Unknown_Driver_Records_Unknown_Driver_State()
    {
        using var mount = new MountService();
        var storage = NewStorage(1, "/x", driver: "NoSuchDriver");

        await mount.LoadAsync(storage);

        var snap = mount.GetSnapshot(storage);
        await Assert.That(snap.MountState).IsEqualTo(StorageMountStates.UnknownDriver);
        await Assert.That(snap.LastAccessState).IsEqualTo(StorageAccessStates.Unknown);
        await Assert.That(snap.Generation).IsGreaterThan(0);
        await Assert.That(mount.FindDriverForPath("/x")).IsNull();
    }

    [Test]
    public async Task Init_Throw_Records_Sanitized_Failure_Without_Credentials_Or_Addition()
    {
        const string secret = "super-secret-password-123";
        var driver = new FakeDriver("Fake", (_, _) =>
            throw new InvalidOperationException($"login failed password={secret}"));
        using var mount = new MountService(driverFactory: _ => driver);
        var storage = NewStorage(1, "/sec", addition: $"{{\"password\":\"{secret}\"}}");

        await Assert.ThrowsAsync<InvalidOperationException>(() => mount.LoadAsync(storage));

        var snap = mount.GetSnapshot(storage);
        await Assert.That(snap.MountState).IsEqualTo(StorageMountStates.Failed);
        await Assert.That(snap.MountReasonCode).IsEqualTo(StorageRuntimeReasonCodes.InitFailed);
        await Assert.That(snap.LastAccessState).IsEqualTo(StorageAccessStates.Unknown);
        await Assert.That(mount.FindDriverForPath("/sec")).IsNull();

        // 序列化后的快照只含状态、代次、时间与稳定原因码，绝无驱动 Addition 或原始异常文本。
        var json = JsonSerializer.Serialize(snap, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        });
        await Assert.That(json).DoesNotContain(secret);
        await Assert.That(json.ToLowerInvariant()).DoesNotContain("addition");
        await Assert.That(json).Contains("init_failed");
    }

    [Test]
    public async Task Init_Timeout_Is_Classified_As_Timeout()
    {
        var driver = new FakeDriver("Fake", (_, _) => throw new TimeoutException("secret detail"));
        using var mount = new MountService(driverFactory: _ => driver);
        var storage = NewStorage(1, "/slow");

        await Assert.ThrowsAsync<TimeoutException>(() => mount.LoadAsync(storage));

        var snap = mount.GetSnapshot(storage);
        await Assert.That(snap.MountState).IsEqualTo(StorageMountStates.Failed);
        await Assert.That(snap.MountReasonCode).IsEqualTo(StorageRuntimeReasonCodes.Timeout);
    }

    [Test]
    public async Task No_Filesystem_Driver_Records_No_Filesystem_State()
    {
        var driver = new FakeDriver("Fake");
        using var mount = new MountService(driverFactory: _ => driver);
        var storage = NewStorage(1, "/empty");

        await mount.LoadAsync(storage);

        var snap = mount.GetSnapshot(storage);
        await Assert.That(snap.MountState).IsEqualTo(StorageMountStates.NoFilesystem);
        await Assert.That(snap.LastAccessState).IsEqualTo(StorageAccessStates.Unknown);
        await Assert.That(mount.FindDriverForPath("/empty")).IsNull();
    }

    [Test]
    public async Task Access_Success_Then_Failure_Updates_State_Time_And_Reason()
    {
        var time = new ManualTime(Now);
        var driver = new FakeDriver("Fake", (self, _) =>
        {
            self.SetSystem(new MemoryFileSystem());
            return Task.CompletedTask;
        });
        using var mount = new MountService(driverFactory: _ => driver, time: time);
        var storage = NewStorage(1, "/lib");
        await mount.LoadAsync(storage);

        mount.RecordAccess("/lib/Movies/a.mkv", true);
        var ok = mount.GetSnapshot(storage);
        await Assert.That(ok.LastAccessState).IsEqualTo(StorageAccessStates.Ok);
        await Assert.That(ok.CheckedAt).IsEqualTo(Now);
        await Assert.That(ok.ReasonCode).IsNull();

        var later = Now.AddMinutes(3);
        time.Advance(TimeSpan.FromMinutes(3));
        mount.RecordAccess("/lib/Movies", false, StorageRuntimeReasonCodes.AccessFailed);
        var failed = mount.GetSnapshot(storage);
        await Assert.That(failed.MountState).IsEqualTo(StorageMountStates.Mounted);
        await Assert.That(failed.LastAccessState).IsEqualTo(StorageAccessStates.Failed);
        await Assert.That(failed.CheckedAt).IsEqualTo(later);
        await Assert.That(failed.ReasonCode).IsEqualTo(StorageRuntimeReasonCodes.AccessFailed);
    }

    // ------------------------------------------------------------------
    // 代次：旧代结果不得覆盖新配置
    // ------------------------------------------------------------------

    [Test]
    public async Task Stale_Init_Result_Cannot_Overwrite_Newer_Generation()
    {
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstDriver = new FakeDriver("Fake", async (self, ct) =>
        {
            started.TrySetResult(true);
            await release.Task.WaitAsync(ct);
            self.SetSystem(new MemoryFileSystem());
        });
        var secondDriver = new FakeDriver("Fake", (self, _) =>
        {
            self.SetSystem(new MemoryFileSystem());
            return Task.CompletedTask;
        });
        var calls = 0;
        using var mount = new MountService(driverFactory: _ =>
            Interlocked.Increment(ref calls) == 1 ? firstDriver : secondDriver);

        var first = mount.LoadAsync(NewStorage(1, "/lib", addition: "{\"v\":1}"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await mount.LoadAsync(NewStorage(1, "/lib", addition: "{\"v\":2}"));
        var winnerGen = mount.GetSnapshot(NewStorage(1, "/lib")).Generation;

        release.TrySetResult(true);
        await first;

        var snap = mount.GetSnapshot(NewStorage(1, "/lib"));
        await Assert.That(snap.MountState).IsEqualTo(StorageMountStates.Mounted);
        await Assert.That(snap.Generation).IsEqualTo(winnerGen);
        await Assert.That(mount.FindDriverForPath("/lib") == secondDriver).IsTrue();
        await Assert.That(firstDriver.Disposed).IsTrue();
        await Assert.That(mount.Mounted.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Unload_Invalidates_InFlight_Load()
    {
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var driver = new FakeDriver("Fake", async (self, ct) =>
        {
            started.TrySetResult(true);
            await release.Task.WaitAsync(ct);
            self.SetSystem(new MemoryFileSystem());
        });
        using var mount = new MountService(driverFactory: _ => driver);
        var storage = NewStorage(1, "/lib");

        var loading = mount.LoadAsync(storage);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await mount.UnloadAsync("/lib");
        release.TrySetResult(true);
        await loading;

        var snap = mount.GetSnapshot(storage);
        await Assert.That(snap.MountState).IsEqualTo(StorageMountStates.Pending);
        await Assert.That(mount.FindDriverForPath("/lib")).IsNull();
        await Assert.That(driver.Disposed).IsTrue();
    }

    [Test]
    public async Task Reload_Unload_And_Path_Change_Bump_Generation()
    {
        var driver = new FakeDriver("Fake", (self, _) =>
        {
            self.SetSystem(new MemoryFileSystem());
            return Task.CompletedTask;
        });
        using var mount = new MountService(driverFactory: _ => driver);
        var storage = NewStorage(1, "/a");

        await mount.LoadAsync(storage);
        var gen1 = mount.GetSnapshot(storage).Generation;
        await mount.UnloadAsync("/a");
        var unloaded = mount.GetSnapshot(storage);
        await Assert.That(unloaded.MountState).IsEqualTo(StorageMountStates.Pending);
        await Assert.That(unloaded.Generation).IsGreaterThan(gen1);

        storage.MountPath = "/b";
        await mount.LoadAsync(storage);
        var moved = mount.GetSnapshot(storage);
        await Assert.That(moved.MountPath).IsEqualTo("/b");
        await Assert.That(moved.MountState).IsEqualTo(StorageMountStates.Mounted);
        await Assert.That(moved.Generation).IsGreaterThan(unloaded.Generation);
        await Assert.That(mount.FindDriverForPath("/a")).IsNull();
        await Assert.That(mount.FindDriverForPath("/b")).IsNotNull();
    }

    [Test]
    public async Task Path_Ownership_Change_Invalidates_Old_Owner_And_Generation()
    {
        var driver = new FakeDriver("Fake", (self, _) =>
        {
            self.SetSystem(new MemoryFileSystem());
            return Task.CompletedTask;
        });
        using var mount = new MountService(driverFactory: _ => driver);
        var first = NewStorage(1, "/shared");
        await mount.LoadAsync(first);
        var firstGen = mount.GetSnapshot(first).Generation;

        var second = NewStorage(2, "/shared");
        await mount.LoadAsync(second);

        var firstSnap = mount.GetSnapshot(first);
        await Assert.That(firstSnap.MountState).IsEqualTo(StorageMountStates.Pending);
        await Assert.That(firstSnap.Generation).IsGreaterThan(firstGen);
        var secondSnap = mount.GetSnapshot(second);
        await Assert.That(secondSnap.MountState).IsEqualTo(StorageMountStates.Mounted);
        await Assert.That(secondSnap.Generation).IsGreaterThan(firstGen);
        await Assert.That(mount.Mounted.Count).IsEqualTo(1);
    }

    // ------------------------------------------------------------------
    // 挂载范围核对与扫描集成
    // ------------------------------------------------------------------

    [Test]
    public async Task Virtual_Root_Capture_Reports_Missing_Submount()
    {
        var okDriver = new FakeDriver("Fake", (self, _) =>
        {
            self.SetSystem(new MemoryFileSystem());
            return Task.CompletedTask;
        });
        var failDriver = new FakeDriver("Fake", (_, _) => throw new InvalidOperationException("offline"));
        using var mount = new MountService(driverFactory: s => s.MountPath == "/a" ? okDriver : failDriver);
        var a = NewStorage(1, "/a");
        var b = NewStorage(2, "/b");
        await mount.LoadAsync(a);
        await Assert.ThrowsAsync<InvalidOperationException>(() => mount.LoadAsync(b));

        var scope = mount.CaptureScope("/", [new(1, "/a"), new(2, "/b")]);

        await Assert.That(scope.State).IsEqualTo(MountScopeStates.SubmountMissing);
        await Assert.That(scope.FailurePath).IsEqualTo("/b");
        await Assert.That(scope.Mounts.Select(m => m.MountPath)).IsEquivalentTo(new[] { "/a" });
    }

    [Test]
    public async Task Validate_Scope_Detects_Unload_And_Configuration_Change()
    {
        var driver = new FakeDriver("Fake", (self, _) =>
        {
            self.SetSystem(new MemoryFileSystem());
            return Task.CompletedTask;
        });
        using var mount = new MountService(driverFactory: _ => driver);
        var a = NewStorage(1, "/a");
        await mount.LoadAsync(a);
        var configured = new List<ConfiguredMount> { new(1, "/a") };

        var scope = mount.CaptureScope("/", configured);
        await Assert.That(scope.State).IsEqualTo(MountScopeStates.Ok);
        await Assert.That(mount.ValidateScope(scope, configured).State).IsEqualTo(MountScopeStates.Ok);

        // 配置集合变化：新增一个范围内已启用的挂载。
        var changedConfig = new List<ConfiguredMount> { new(1, "/a"), new(2, "/b") };
        await Assert.That(mount.ValidateScope(scope, changedConfig).State)
            .IsEqualTo(MountScopeStates.SourceChanged);

        // 重载/卸载使代次失效。
        await mount.UnloadAsync("/a");
        var afterUnload = mount.ValidateScope(scope, configured);
        await Assert.That(afterUnload.State).IsEqualTo(MountScopeStates.SourceChanged);
        await Assert.That(afterUnload.Path).IsEqualTo("/a");
    }

    [Test]
    public async Task Scan_On_Virtual_Root_Fails_When_Submount_Missing_And_Keeps_Data()
    {
        var aDriver = new FakeDriver("Fake", (self, _) =>
        {
            var fs = new MemoryFileSystem();
            fs.CreateDirectory(new UPath("/Movies"));
            fs.WriteAllBytes(new UPath("/Movies/new.mkv"), [1, 2, 3]);
            self.SetSystem(fs);
            return Task.CompletedTask;
        });
        var bDriver = new FakeDriver("Fake", (_, _) => throw new InvalidOperationException("offline"));
        using var mount = new MountService(driverFactory: s => s.MountPath == "/a" ? aDriver : bDriver);
        using var h = new ScanHarness(mount);

        var a = await h.AddStorageAsync("/a", "Fake");
        var b = await h.AddStorageAsync("/b", "Fake");
        await mount.LoadAsync(a);
        await Assert.ThrowsAsync<InvalidOperationException>(() => mount.LoadAsync(b));

        var lib = await h.SeedLibraryAsync("/", withItem: true);

        await h.RunScanAsync(lib.Id);

        var progress = (await h.Service.GetProgressAsync(lib.Id)).Data!;
        await Assert.That(progress.State).IsEqualTo("failed");
        await h.WithDbAsync(async db =>
        {
            await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(1);
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(1);
            var row = await db.MediaLibraries.SingleAsync();
            await Assert.That(row.LastScanAt).IsEqualTo(Now);
            var log = await db.MediaScanLogs.OrderByDescending(l => l.Id).FirstAsync();
            await Assert.That(log.Error).Contains(MediaScanFailureCodes.SubmountMissing);
            await Assert.That(log.Error).Contains("/b");
        });

        // 禁用缺失的子挂载后，虚拟根范围完整，扫描可以成功推进。
        await h.WithDbAsync(async db =>
        {
            var storage = await db.Storages.SingleAsync(s => s.Id == b.Id);
            storage.Disabled = true;
            await db.SaveChangesAsync();
        });
        await h.RunScanAsync(lib.Id);

        // Disabling a historically configured mount cannot establish full coverage.
        var blocked = (await h.Service.GetProgressAsync(lib.Id)).Data!;
        await Assert.That(blocked.State).IsEqualTo("failed");
        await Assert.That(blocked.FailureCode).IsEqualTo(MediaScanFailureCodes.SubmountMissing);
        await Assert.That(blocked.Added).IsEqualTo(0);
        await h.WithDbAsync(async db =>
        {
            var row = await db.MediaLibraries.SingleAsync();
            await Assert.That(row.LastScanAt).IsEqualTo(Now);
            var log = await db.MediaScanLogs.OrderByDescending(l => l.Id).FirstAsync();
            await Assert.That(log.Coverage).IsEqualTo("incomplete");
            await Assert.That(log.RootCoverageJson).IsNull();
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(1);
        });

        // A separate root that does not intersect the disabled boundary remains usable.
        var independent = await h.SeedLibraryAsync("/a", withItem: false);
        await h.RunScanAsync(independent.Id);
        var okProgress = (await h.Service.GetProgressAsync(independent.Id)).Data!;
        await Assert.That(okProgress.State).IsEqualTo("completed");
        await Assert.That(okProgress.Added).IsEqualTo(1);
    }

    [Test]
    public async Task Local_Driver_Success_Then_Offline_Shows_Access_Failure_With_Mount_Still_Up()
    {
        var temp = Path.Combine(Path.GetTempPath(), "OpenListRuntime_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        await File.WriteAllBytesAsync(Path.Combine(temp, "movie.mkv"), [1, 2, 3]);
        try
        {
            using var mount = new MountService();
            using var h = new ScanHarness(mount);
            var storage = await h.AddStorageAsync(
                "/local", "Local",
                JsonSerializer.Serialize(new { root_folder_path = temp }));
            await mount.LoadAsync(storage);
            var lib = await h.SeedLibraryAsync("/local", withItem: false);

            await h.RunScanAsync(lib.Id);
            var first = mount.GetSnapshot(storage);
            var firstGen = first.Generation;
            await Assert.That(first.MountState).IsEqualTo(StorageMountStates.Mounted);
            await Assert.That(first.LastAccessState).IsEqualTo(StorageAccessStates.Ok);
            await Assert.That(first.CheckedAt).IsNotNull();
            await Assert.That((await h.Service.GetProgressAsync(lib.Id)).Data!.State).IsEqualTo("completed");

            // 来源突然离线/消失：挂载本身还在，但最近访问失败，原因脱敏。
            Directory.Delete(temp, true);
            await h.RunScanAsync(lib.Id);

            var offline = mount.GetSnapshot(storage);
            await Assert.That(offline.MountState).IsEqualTo(StorageMountStates.Mounted);
            await Assert.That(offline.Generation).IsEqualTo(firstGen);
            await Assert.That(offline.LastAccessState).IsEqualTo(StorageAccessStates.Failed);
            await Assert.That(offline.ReasonCode).IsNotNull();
            await Assert.That(offline.CheckedAt).IsNotEqualTo(first.CheckedAt);
            await Assert.That((await h.Service.GetProgressAsync(lib.Id)).Data!.State).IsEqualTo("failed");
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
        }
    }

    [Test]
    public async Task Storage_Service_Runtime_List_Merges_Config_And_Omits_Secrets()
    {
        const string secret = "token-abc-123";
        await using var ctx = BuildContext();
        ctx.Storages.Add(new Storage
        {
            MountPath = "/one",
            Driver = "Local",
            Addition = $"{{\"token\":\"{secret}\"}}",
            Order = 1,
            Disabled = false,
            Status = "work",
            Modified = Now,
            CreatedAt = Now,
            UpdatedAt = Now,
        });
        ctx.Storages.Add(new Storage
        {
            MountPath = "/two",
            Driver = "Local",
            Addition = "{}",
            Order = 2,
            Disabled = true,
            Status = "work",
            Modified = Now,
            CreatedAt = Now,
            UpdatedAt = Now,
        });
        await ctx.SaveChangesAsync();
        using var mount = new MountService();
        var svc = new StorageService(ctx, mount);

        var resp = await svc.ListRuntimeAsync();

        await Assert.That(resp.Code).IsEqualTo(200);
        await Assert.That(resp.Data!.Count).IsEqualTo(2);
        await Assert.That(resp.Data[0].StorageId).IsNotEqualTo(resp.Data[1].StorageId);
        await Assert.That(resp.Data[0].Enabled).IsTrue();
        await Assert.That(resp.Data[0].MountState).IsEqualTo(StorageMountStates.Pending);
        await Assert.That(resp.Data[0].LastAccessState).IsEqualTo(StorageAccessStates.Unknown);
        await Assert.That(resp.Data[1].Enabled).IsFalse();
        await Assert.That(resp.Data[1].MountState).IsEqualTo(StorageMountStates.Pending);
        var json = JsonSerializer.Serialize(resp.Data, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        });
        await Assert.That(json).DoesNotContain(secret);
        await Assert.That(json.ToLowerInvariant()).DoesNotContain("addition");
    }

    // ------------------------------------------------------------------
    // 帮助方法、替身与脚手架
    // ------------------------------------------------------------------

    private static Storage NewStorage(long id, string mountPath, string driver = "Fake", string addition = "{}", bool disabled = false) => new()
    {
        Id = id,
        MountPath = mountPath,
        Driver = driver,
        Addition = addition,
        Disabled = disabled,
        Order = 0,
        Status = "work",
        Modified = Now,
        CreatedAt = Now,
        UpdatedAt = Now,
    };

    private static OpenListDbContext BuildContext()
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var options = new DbContextOptionsBuilder<OpenListDbContext>().UseSqlite(conn).Options;
        var ctx = new OpenListDbContext(options, new DatabaseConfig());
        ctx.Database.EnsureCreated();
        return ctx;
    }

    private sealed class ManualTime(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class FakeDriver : DriverBase
    {
        private readonly Func<FakeDriver, CancellationToken, Task>? _onInit;
        public FakeDriver(string name, Func<FakeDriver, CancellationToken, Task>? onInit = null)
        {
            DriverName = name;
            _onInit = onInit;
        }

        public override string DriverName { get; }
        public bool Disposed { get; private set; }
        internal void SetSystem(IFileSystem? fs) => System = fs;

        public override Task InitAsync(DriverConfig config, CancellationToken ct = default)
            => _onInit is null ? Task.CompletedTask : _onInit(this, ct);

        public override void Dispose()
        {
            Disposed = true;
            base.Dispose();
        }
    }

    /// <summary>SQLite 内存库 + 真实 MountService/FileSystemService + 扫描服务。</summary>
    private sealed class ScanHarness : IDisposable
    {
        private readonly SqliteConnection _conn;
        private readonly ServiceProvider _provider;

        public ScanHarness(MountService mount)
        {
            _conn = new SqliteConnection("DataSource=:memory:");
            _conn.Open();
            var options = new DbContextOptionsBuilder<OpenListDbContext>().UseSqlite(_conn).Options;
            var services = new ServiceCollection();
            services.AddScoped(_ => new OpenListDbContext(options, new DatabaseConfig()));
            services.AddSingleton(mount);
            services.AddSingleton<IFileSystemService>(new FileSystemService(mount));
            _provider = services.BuildServiceProvider();
            using (var scope = _provider.CreateScope())
            {
                scope.ServiceProvider.GetRequiredService<OpenListDbContext>().Database.EnsureCreated();
            }
            var fs = _provider.GetRequiredService<IFileSystemService>();
            Service = new MediaScanService(
                _provider.GetRequiredService<IServiceScopeFactory>(),
                new MediaLibraryScanner(fs, mount),
                mounts: mount);
        }

        public MediaScanService Service { get; }

        public async Task<Storage> AddStorageAsync(string mountPath, string driver, string addition = "{}")
        {
            using var scope = _provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var storage = new Storage
            {
                MountPath = mountPath,
                Driver = driver,
                Addition = addition,
                Order = 0,
                Disabled = false,
                Status = "work",
                Modified = Now,
                CreatedAt = Now,
                UpdatedAt = Now,
            };
            db.Storages.Add(storage);
            await db.SaveChangesAsync();
            return storage;
        }

        public async Task<MediaLibrary> SeedLibraryAsync(string path, bool withItem)
        {
            using var scope = _provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var lib = new MediaLibrary
            {
                Name = "库",
                Path = path,
                Type = MediaLibraryType.Mixed,
                LastScanAt = Now,
                CreatedAt = Now,
                UpdatedAt = Now,
            };
            db.MediaLibraries.Add(lib);
            await db.SaveChangesAsync();
            if (!withItem) return lib;

            var item = new MediaItem
            {
                LibraryId = lib.Id,
                Type = MediaLibraryType.Movie,
                Title = "旧条目",
                DirectoryPath = "/a/Old",
                Status = MediaItemStatus.Pending,
                CreatedAt = Now,
                UpdatedAt = Now,
            };
            db.MediaItems.Add(item);
            await db.SaveChangesAsync();
            db.MediaFiles.Add(new MediaFile { ItemId = item.Id, Path = "/a/Old/old.mkv", Size = 10, CreatedAt = Now });
            db.UserMediaStates.Add(new UserMediaState { UserId = Admin.Id, ItemId = item.Id, Favorite = true });
            await db.SaveChangesAsync();
            return lib;
        }

        public async Task RunScanAsync(long libraryId)
        {
            var before = await CountLogsAsync(libraryId);
            var started = await Service.StartAsync(libraryId, Admin);
            if (started.Code != 200) throw new InvalidOperationException(started.Message);

            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(25);
                var state = (await Service.GetProgressAsync(libraryId)).Data!.State;
                if (state == "running") continue;
                if (await CountLogsAsync(libraryId) > before) return;
            }
            throw new TimeoutException("scan did not settle in time");
        }

        private async Task<int> CountLogsAsync(long libraryId)
        {
            using var scope = _provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            return await db.MediaScanLogs.CountAsync(l => l.LibraryId == libraryId);
        }

        public async Task WithDbAsync(Func<OpenListDbContext, Task> action)
        {
            using var scope = _provider.CreateScope();
            await action(scope.ServiceProvider.GetRequiredService<OpenListDbContext>());
        }

        public void Dispose()
        {
            _provider.Dispose();
            _conn.Dispose();
        }
    }
}
