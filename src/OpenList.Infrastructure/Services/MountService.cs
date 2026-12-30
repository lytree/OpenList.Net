using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenList.Core.Drivers;
using OpenList.Core.Drivers.Base;
using OpenList.Core.Models;
using OpenList.Vfs;

namespace OpenList.Infrastructure.Services;

/// <summary>
/// 自动发现以 “OpenList” 开头的程序集中的 <see cref="DriverBase"/> 子类，
/// 并把它们挂载到 <see cref="MountFileSystem"/> 中。新增驱动 =
/// 在 OpenList.Drivers 中创建一个类 —— 无需手动注册。
/// 对应 Go 参考实现 <c>internal/op</c> 的存储加载逻辑。
/// <para>
/// 同时维护进程内的挂载运行时快照（挂载状态、代次、最近访问结果），供管理台与扫描诊断读取。
/// 快照不落库、不保存驱动 Addition 或原始异常消息；进程重启后旧代次自然失效。
/// </para>
/// </summary>
public sealed class MountService : IDisposable, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, DriverBase> _mounted = new(StringComparer.OrdinalIgnoreCase);
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<DriverBase, string> _uploadIdentities = new();
    private readonly MountFileSystem _root = new();
    private readonly IStorageAdditionSink? _additionSink;
    private readonly ILogger<MountService> _logger;
    private readonly Func<Storage, DriverBase>? _driverFactory;
    private readonly TimeProvider _time;

    /// <summary>记录写锁：挂载表、代次、运行时快照作为一个整体变更，避免读到撕裂状态。</summary>
    private readonly object _sync = new();
    /// <summary>运行时记录，按存储键（id 或挂载路径）索引。</summary>
    private readonly Dictionary<string, RuntimeRecord> _records = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>已挂载路径（规整后）→ 挂载元数据（存储键 / 代次）。</summary>
    private readonly Dictionary<string, MountMeta> _mountMeta = new(StringComparer.OrdinalIgnoreCase);
    private long _generation;
    private readonly string _runtimeEpoch = Guid.NewGuid().ToString("N");

    /// <summary>Opaque stable identity of the currently mounted upload driver.</summary>
    public string? UploadIdentity(string path) =>
        FindDriverForPath(path) is { } driver && _uploadIdentities.TryGetValue(driver, out var id) ? id : null;

    /// <summary>
    /// 构造挂载服务。
    /// </summary>
    /// <param name="additionSink">
    /// 可选的 Addition 回写通道，用于让云驱动持久化刷新后的 token。
    /// 为 null（如单元测试直接 <c>new MountService()</c>）时驱动仍可正常工作，
    /// 只是 <c>SaveAdditionAsync</c> 会静默返回 false。
    /// </param>
    /// <param name="logger">可选日志；为 null 时使用 <see cref="NullLogger{T}"/>。</param>
    /// <param name="driverFactory">可选驱动工厂（仅测试用；为空时按驱动名反射解析）。</param>
    /// <param name="time">可选时间源（默认系统 UTC 时钟）。</param>
    public MountService(
        IStorageAdditionSink? additionSink = null,
        ILogger<MountService>? logger = null,
        Func<Storage, DriverBase>? driverFactory = null,
        TimeProvider? time = null)
    {
        _additionSink = additionSink;
        _logger = logger ?? NullLogger<MountService>.Instance;
        _driverFactory = driverFactory;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>根挂载文件系统，按挂载路径暴露所有已启用的存储。</summary>
    public MountFileSystem Root => _root;

    /// <summary>已发现的驱动类型名 → 类型映射（惰性填充）。</summary>
    public IReadOnlyDictionary<string, Type> DriverTypes => DiscoverDriverTypes()
        .Select(t => (Type: t, Driver: TryCreateDriver(t)))
        .Where(x => x.Driver is not null)
        .GroupBy(x => x.Driver!.DriverName, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.First().Type, StringComparer.OrdinalIgnoreCase);

    /// <summary>当前已挂载的驱动，按挂载路径索引。</summary>
    public IReadOnlyDictionary<string, DriverBase> Mounted => _mounted;

    /// <summary>
    /// 确保 <c>OpenList.Drivers</c> 程序集被加载到 AppDomain。该程序集仅在项目层面被引用
    /// （Server/Infrastructure 中没有直接使用其类型），因此 CLR 不会按需加载它 —— 在扫描
    /// <see cref="DriverBase"/> 子类之前必须先显式加载。
    /// </summary>
    private static void EnsureDriverAssembliesLoaded()
    {
        var loaded = new HashSet<string>(AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.GetName().Name ?? string.Empty), StringComparer.OrdinalIgnoreCase);

        foreach (var name in new[] { "OpenList.Drivers", "OpenList.Core" })
        {
            if (loaded.Contains(name)) continue;
            try { AppDomain.CurrentDomain.Load(new AssemblyName(name)); }
            catch { /* 该宿主中可能不存在此程序集 */ }
        }
    }

    /// <summary>
    /// 发现所有 <see cref="DriverBase"/> 的具体子类。
    /// </summary>
    public IEnumerable<Type> DiscoverDriverTypes()
    {
        EnsureDriverAssembliesLoaded();
        return AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => a.GetName().Name?.StartsWith("OpenList", StringComparison.OrdinalIgnoreCase) == true)
            .SelectMany(SafeGetTypes)
            .Where(t => t is { IsClass: true, IsAbstract: false }
                && typeof(DriverBase).IsAssignableFrom(t)
                && t.GetConstructor(Type.EmptyTypes) is not null);
    }

    private static DriverBase? TryCreateDriver(Type type)
    {
        try { return Activator.CreateInstance(type) as DriverBase; }
        catch { return null; }
    }

    /// <summary>
    /// 取给定驱动类型名的驱动名称（例如传入 <c>LocalDriver</c> 得到 <c>Local</c>）。
    /// </summary>
    public string GetDriverName(string driverType)
    {
        if (DriverTypes.TryGetValue(driverType, out var t))
            return TryCreateDriver(t)?.DriverName ?? driverType;
        return driverType;
    }

    /// <summary>
    /// 从数据库加载所有已启用的存储。
    /// <para>
    /// 单个存储初始化失败（配置错误、凭据失效、网络不可达）**不会**中断其余存储的加载，
    /// 只记录脱敏日志并跳过 —— 对齐 Go <c>op.initStorage</c> 的「记录失败状态但继续」语义。
    /// 否则一个坏存储会让整个服务在启动阶段直接起不来。
    /// </para>
    /// </summary>
    public Task LoadAllAsync(IEnumerable<Storage> storages, CancellationToken ct = default)
    {
        foreach (var s in storages.Where(s => !s.Disabled).OrderBy(s => s.Order))
        {
            try
            {
                LoadAsync(s, ct).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                // 只记录异常类型：异常消息里可能带请求凭据或完整 Addition。
                _logger.LogError(
                    "Failed to load storage '{MountPath}' (driver {Driver}): {ErrorType}; skipped.",
                    s.MountPath, s.Driver, ex.GetType().Name);
            }
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// 实例化驱动、调用 InitAsync，并按 <paramref name="storage"/> 的挂载路径挂载它。
    /// 无论成功、未知驱动、无文件系统还是抛错都会把结果写入运行时快照；
    /// 旧代次的异步结果不会覆盖更新后的配置。
    /// </summary>
    public async Task LoadAsync(Storage storage, CancellationToken ct = default)
    {
        var mountPath = NormalizePathString(storage.MountPath);
        var key = KeyOf(storage);
        var generation = NextGeneration();
        var previousDrivers = new List<DriverBase>();

        lock (_sync)
        {
            // 同一挂载路径上原有驱动（可能是同一存储重载，也可能是路径归属变更）先摘掉。
            foreach (var existingKey in _mounted.Keys.Where(k => PathEquals(NormalizePathString(k), mountPath)).ToList())
            {
                if (_mounted.TryRemove(existingKey, out var oldDriver)) previousDrivers.Add(oldDriver);
                if (_mountMeta.Remove(existingKey, out var oldMeta)) BumpPending(oldMeta.StorageKey, key);
            }
            try { _root.Unmount(new UPath(mountPath)); } catch { }

            // 其他仍声称占用该路径的记录（例如上次失败的加载）使代次失效，
            // 防止它们的迟到结果覆盖新配置。
            foreach (var rec in _records.Values.Where(r => PathEquals(r.MountPath, mountPath)).ToList())
                BumpPendingRecord(rec);

            _records[key] = new RuntimeRecord
            {
                StorageId = storage.Id,
                MountPath = mountPath,
                Generation = generation,
                ChangedAt = Now,
                MountState = StorageMountStates.Pending,
                DriverName = storage.Driver,
            };
        }

        foreach (var old in previousDrivers) DisposeDriver(old);

        DriverBase? driver = null;
        try
        {
            if (_driverFactory is not null)
            {
                driver = _driverFactory(storage);
            }
            else
            {
                var type = ResolveDriverType(storage.Driver);
                if (type is null)
                {
                    CommitMountState(key, generation, StorageMountStates.UnknownDriver, null);
                    _logger.LogWarning(
                        "Unknown driver '{Driver}' for storage '{MountPath}'; not mounted.",
                        storage.Driver, storage.MountPath);
                    return;
                }
                driver = (DriverBase)Activator.CreateInstance(type)!;
            }

            if (driver is null)
            {
                CommitMountState(key, generation, StorageMountStates.UnknownDriver, null);
                return;
            }

            // 注入运行时上下文：MountPath 用于 Addition 回写定位，AdditionSink 是回写通道。
            // 必须在 InitAsync 之前调用 —— 云驱动的 InitAsync 里就可能需要刷新并持久化 token。
            driver.AttachRuntime(storage.MountPath, _additionSink);
            await driver.InitAsync(DriverConfig.FromStorage(storage), ct);

            if (driver.System is null)
            {
                CommitMountState(key, generation, StorageMountStates.NoFilesystem, null);
                _logger.LogWarning(
                    "Driver {Driver} for storage '{MountPath}' initialized without a filesystem; not mounted.",
                    storage.Driver, storage.MountPath);
                DisposeDriver(driver);
                return;
            }

            var committed = false;
            lock (_sync)
            {
                // 代次校验：等待 InitAsync 期间配置被重载/卸载/替换时，本次结果作废。
                if (_records.TryGetValue(key, out var rec) && rec.Generation == generation)
                {
                    // 路径归属校验：同一路径已被另一个存储抢先挂上时同样作废。
                    if (!_mountMeta.TryGetValue(mountPath, out var occupied) || occupied.StorageKey == key)
                    {
                        _uploadIdentities.AddOrUpdate(driver, ConfiguredIdentity(storage.Id, storage.MountPath,
                            storage.Driver, storage.Addition));
                        _root.Mount(new UPath(mountPath), driver.System);
                        _mounted[mountPath] = driver;
                        _mountMeta[mountPath] = new MountMeta(key, storage.Id, mountPath, generation);
                        rec.MountState = StorageMountStates.Mounted;
                        rec.MountReasonCode = null;
                        rec.ChangedAt = Now;
                        rec.LastAccessState = StorageAccessStates.Unknown;
                        rec.CheckedAt = null;
                        rec.ReasonCode = null;
                        committed = true;
                    }
                }
            }

            if (!committed)
            {
                // 迟到/过期的加载结果：释放驱动，绝不覆盖新代次。
                DisposeDriver(driver);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (driver is not null) DisposeDriver(driver);
            CommitMountState(key, generation, StorageMountStates.Failed, StorageRuntimeReasonCodes.Cancelled);
            throw;
        }
        catch (Exception ex)
        {
            if (driver is not null) DisposeDriver(driver);
            CommitMountState(key, generation, StorageMountStates.Failed, ClassifyMountFailure(ex));
            // 不记录原始异常消息：可能包含账号、密码、令牌等驱动配置内容。
            _logger.LogWarning(
                "Failed to initialize storage '{MountPath}' (driver {Driver}): {ErrorType}.",
                storage.MountPath, storage.Driver, ex.GetType().Name);
            throw;
        }
    }

    /// <summary>卸载并释放 <paramref name="mountPath"/> 处的驱动，并使该路径相关代次失效。</summary>
    public Task UnloadAsync(string mountPath, CancellationToken ct = default)
    {
        var normalized = NormalizePathString(mountPath);
        var toDispose = new List<DriverBase>();

        lock (_sync)
        {
            var bumped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in _mounted.Keys.Where(k => PathEquals(NormalizePathString(k), normalized)).ToList())
            {
                if (_mounted.TryRemove(key, out var driver)) toDispose.Add(driver);
                if (_mountMeta.Remove(key, out var meta)) BumpPending(meta.StorageKey, null, bumped);
            }
            foreach (var key in _mountMeta.Keys.Where(k => PathEquals(NormalizePathString(k), normalized)).ToList())
            {
                if (_mountMeta.Remove(key, out var meta)) BumpPending(meta.StorageKey, null, bumped);
            }
            foreach (var rec in _records.Values.Where(r => PathEquals(r.MountPath, normalized)).ToList())
            {
                if (!bumped.Contains(RecordKeyOf(rec))) BumpPendingRecord(rec);
            }
            try { _root.Unmount(new UPath(normalized)); } catch { }
        }

        foreach (var driver in toDispose) DisposeDriver(driver);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 记录一次针对 <paramref name="path"/> 的访问结果（成功/失败），落到实际服务该路径的挂载点上。
    /// 代次已变或路径未挂载时忽略，旧代异步结果不会写入新配置。
    /// </summary>
    /// <param name="path">被访问的 VFS 路径。</param>
    /// <param name="ok">是否访问成功。</param>
    /// <param name="reasonCode">失败时的稳定原因码（脱敏）。</param>
    public void RecordAccess(string path, bool ok, string? reasonCode = null)
    {
        var normalized = NormalizePathString(path);
        lock (_sync)
        {
            string? bestKey = null;
            var bestLength = -1;
            foreach (var meta in _mountMeta)
            {
                var mount = NormalizePathString(meta.Key);
                if (!IsPathUnder(normalized, mount)) continue;
                if (mount.Length > bestLength)
                {
                    bestLength = mount.Length;
                    bestKey = meta.Key;
                }
            }
            if (bestKey is null || !_mountMeta.TryGetValue(bestKey, out var mountMeta)) return;
            if (!_records.TryGetValue(mountMeta.StorageKey, out var rec) || rec.Generation != mountMeta.Generation) return;

            rec.LastAccessState = ok ? StorageAccessStates.Ok : StorageAccessStates.Failed;
            rec.CheckedAt = Now;
            rec.ReasonCode = ok ? null : reasonCode ?? StorageRuntimeReasonCodes.AccessFailed;
        }
    }

    /// <summary>
    /// 读取某个存储的运行时快照（只读内存快照，不触发加载/重载，也不访问远程盘）。
    /// 快照只含状态、代次、时间与脱敏原因码，绝不包含驱动 Addition 或原始异常。
    /// </summary>
    public StorageRuntimeSnapshot GetSnapshot(Storage storage)
    {
        var mountPath = NormalizePathString(storage.MountPath);
        var key = KeyOf(storage);
        lock (_sync)
        {
            _records.TryGetValue(key, out var rec);
            var snapshot = new StorageRuntimeSnapshot
            {
                StorageId = storage.Id,
                MountPath = rec?.MountPath ?? mountPath,
                Enabled = !storage.Disabled,
                MountState = rec?.MountState ?? StorageMountStates.Pending,
                Generation = rec?.Generation ?? 0,
                ChangedAt = rec?.ChangedAt,
                MountReasonCode = rec?.MountReasonCode,
                LastAccessState = rec?.LastAccessState ?? StorageAccessStates.Unknown,
                CheckedAt = rec?.CheckedAt,
                ReasonCode = rec?.ReasonCode,
            };
            if (storage.Disabled)
            {
                // 禁用存储不参与新扫描：配置维度明确为禁用，挂载/访问不再显示为可用。
                snapshot.Enabled = false;
                snapshot.MountState = StorageMountStates.Pending;
                snapshot.MountReasonCode = null;
                snapshot.LastAccessState = StorageAccessStates.Unknown;
                snapshot.CheckedAt = null;
                snapshot.ReasonCode = null;
            }
            return snapshot;
        }
    }

    /// <summary>
    /// 在扫描/清理开始时抓取挂载范围：核对范围内所有已启用的配置挂载，
    /// 特别是虚拟根下未成功出现在 VFS 中的子挂载。
    /// </summary>
    /// <param name="rootPath">扫描/清理根路径。</param>
    /// <param name="configured">当前配置中已启用的存储挂载。</param>
    public MountScopeSnapshot CaptureScope(string rootPath, IReadOnlyList<ConfiguredMount> configured)
    {
        var root = NormalizePathString(rootPath);
        var relevant = RelevantConfigured(root, configured);
        var mounts = new List<MountScopeEntry>();
        var identities = new List<string>();
        string? failurePath = null;
        string? configurationDigest = null, runtimeDigest = null;

        lock (_sync)
        {
            foreach (var mount in relevant)
            {
                var key = KeyOf(mount.StorageId, mount.MountPath);
                var rec = _records.GetValueOrDefault(key);
                var mounted = rec is not null
                    && rec.MountState == StorageMountStates.Mounted
                    && PathEquals(rec.MountPath, mount.MountPath)
                    && _mountMeta.TryGetValue(mount.MountPath, out var meta)
                    && meta.StorageKey == key
                    && meta.Generation == rec.Generation
                    && _mounted.ContainsKey(mount.MountPath);
                if (!mounted)
                {
                    failurePath ??= mount.MountPath;
                    continue;
                }
                mounts.Add(new MountScopeEntry(mount.StorageId, mount.MountPath, rec!.Generation));
                if (_mounted.TryGetValue(mount.MountPath, out var driver) && _uploadIdentities.TryGetValue(driver, out var identity) &&
                    (mount.ConfigurationIdentity == null || mount.ConfigurationIdentity == identity))
                    identities.Add(identity);
            }
            if (failurePath == null && mounts.Count > 0 && identities.Count == mounts.Count &&
                ActualPathsMatch(root, relevant))
            {
                configurationDigest = ScopeHash(new
                {
                    Version = 1, Root = root,
                    Mounts = mounts.Select((m, i) => new { m.StorageId, m.MountPath, Identity = identities[i] }).ToArray()
                });
                runtimeDigest = ScopeHash(new
                {
                    Version = 1, Epoch = _runtimeEpoch, Configuration = configurationDigest,
                    Generations = mounts.Select(m => m.Generation).ToArray()
                });
            }
        }

        return new MountScopeSnapshot
        {
            RootPath = root,
            RuntimeEpoch = _runtimeEpoch,
            ConfigurationDigest = configurationDigest,
            RuntimeDigest = runtimeDigest,
            State = failurePath is null ? MountScopeStates.Ok : MountScopeStates.SubmountMissing,
            FailurePath = failurePath,
            Mounts = mounts,
            Configured = relevant,
        };
    }

    /// <summary>
    /// 复核先前抓取的挂载范围：配置集合、挂载代次或路径归属发生变化，或者挂载已丢失时返回对应失败状态。
    /// </summary>
    /// <param name="snapshot">开始时抓取的快照。</param>
    /// <param name="configuredNow">当前配置中已启用的存储挂载。</param>
    public MountScopeValidation ValidateScope(MountScopeSnapshot snapshot, IReadOnlyList<ConfiguredMount> configuredNow)
    {
        if (snapshot.State != MountScopeStates.Ok)
            return new MountScopeValidation { State = snapshot.State, Path = snapshot.FailurePath };
        if (snapshot.RuntimeEpoch != _runtimeEpoch)
            return new MountScopeValidation { State = MountScopeStates.SourceChanged, Path = snapshot.RootPath };

        var relevantNow = RelevantConfigured(snapshot.RootPath, configuredNow);
        if (!SameMountSet(snapshot.Configured, relevantNow))
            return new MountScopeValidation { State = MountScopeStates.SourceChanged, Path = snapshot.RootPath };

        lock (_sync)
        {
            foreach (var entry in snapshot.Mounts)
            {
                var key = KeyOf(entry.StorageId, entry.MountPath);
                var rec = _records.GetValueOrDefault(key);
                if (rec is null)
                    return new MountScopeValidation { State = MountScopeStates.SubmountMissing, Path = entry.MountPath };
                if (!PathEquals(rec.MountPath, entry.MountPath) || rec.Generation != entry.Generation)
                    return new MountScopeValidation { State = MountScopeStates.SourceChanged, Path = entry.MountPath };
                var currentlyMounted = rec.MountState == StorageMountStates.Mounted
                    && _mountMeta.TryGetValue(entry.MountPath, out var meta)
                    && meta.StorageKey == key
                    && meta.Generation == entry.Generation
                    && _mounted.ContainsKey(entry.MountPath);
                if (!currentlyMounted)
                    return new MountScopeValidation { State = MountScopeStates.SubmountMissing, Path = entry.MountPath };
            }
            if (snapshot.ConfigurationDigest != null && !ActualPathsMatch(snapshot.RootPath, relevantNow))
                return new MountScopeValidation { State = MountScopeStates.SourceChanged, Path = snapshot.RootPath };
        }

        return MountScopeValidation.Ok;
    }

    /// <summary>按驱动类型名（短名或全名）解析对应驱动类型。</summary>
    public Type? ResolveDriverType(string driverName)
    {
        if (string.IsNullOrWhiteSpace(driverName)) return null;
        // 依次匹配短类型名（如 "LocalDriver"）、驱动名（如 "Local"）、完整名称。
        var types = DiscoverDriverTypes().ToList();
        return types.FirstOrDefault(t => t.Name.Equals(driverName, StringComparison.OrdinalIgnoreCase))
            ?? types.FirstOrDefault(t => TryCreateDriver(t) is { } d
                && d.DriverName.Equals(driverName, StringComparison.OrdinalIgnoreCase))
            ?? types.FirstOrDefault(t => t.FullName?.Equals(driverName, StringComparison.OrdinalIgnoreCase) == true);
    }

    /// <summary>查找挂在 <paramref name="path"/> 处或其上层任意祖先上的驱动。</summary>
    public DriverBase? FindDriverForPath(string path)
    {
        var norm = NormalizeMountPath(path).FullName;
        return MatchingMount(norm).Value;
    }

    /// <summary>按规整后的挂载路径取已挂载驱动（供容量查询等只读调用）。</summary>
    public DriverBase? FindMountedDriver(string mountPath)
        => _mounted.TryGetValue(NormalizePathString(mountPath), out var driver) ? driver : null;

    private KeyValuePair<string, DriverBase> MatchingMount(string path) =>
        _mounted.Where(p => p.Key == "/" || path.Equals(p.Key, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(p.Key + "/", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.Key.Length).FirstOrDefault();

    public bool CanUpload(string path)
    {
        var target = NormalizeMountPath(path);
        return Root.TryResolve(target, out var root, out var fs) && target != root
            && (FindDriverForPath(path) is not { } driver ||
                (driver.System == fs && !driver.ReadOnly && !driver.NoUpload));
    }

    /// <summary>
    /// 把完整挂载路径（如 <c>/test/a.zip</c>）转换为相对所匹配驱动文件系统的路径（如 <c>/a.zip</c>）。
    /// 驱动的 <see cref="DriverBase.System"/> 是以其挂载点为根的子文件系统，因此驱动级操作
    /// （归档列举/解压）必须使用相对挂载点的路径，而非完整挂载路径。无匹配挂载时返回原路径。
    /// </summary>
    public string ToDriverRelativePath(string path)
    {
        var norm = NormalizeMountPath(path).FullName;
        var key = MatchingMount(norm).Key;
        if (key is null) return path;
        var rel = norm[key.Length..];
        if (string.IsNullOrEmpty(rel)) return "/";
        return "/" + rel.TrimStart('/');
    }

    /// <summary>把挂载路径规整为 UPath（补上前导 /）。</summary>
    private static UPath NormalizeMountPath(string mountPath)
    {
        if (string.IsNullOrWhiteSpace(mountPath)) return UPath.Root;
        if (!mountPath.StartsWith('/')) mountPath = "/" + mountPath;
        return new UPath(mountPath);
    }

    /// <summary>规整路径字符串：统一前导斜杠，并去掉末尾多余斜杠（根路径保留 "/"）。</summary>
    private static string NormalizePathString(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "/";
        if (!path.StartsWith('/')) path = "/" + path;
        if (path.Length > 1) path = path.TrimEnd('/');
        return path.Length == 0 ? "/" : path;
    }

    private static bool PathEquals(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool IsPathUnder(string path, string mount) =>
        mount == "/" || PathEquals(path, mount) || path.StartsWith(mount + "/", StringComparison.OrdinalIgnoreCase);

    private static string KeyOf(Storage storage) => KeyOf(storage.Id, storage.MountPath);

    private static string KeyOf(long storageId, string mountPath) =>
        storageId != 0 ? "id:" + storageId : "path:" + NormalizePathString(mountPath);

    private static string RecordKeyOf(RuntimeRecord rec) => KeyOf(rec.StorageId, rec.MountPath);

    private static List<ConfiguredMount> RelevantConfigured(string root, IReadOnlyList<ConfiguredMount> configured)
    {
        if (configured.Count == 0) return [];
        return configured
            .Select(c => new ConfiguredMount(c.StorageId, NormalizePathString(c.MountPath), c.ConfigurationIdentity))
            .Where(c => root == "/" || c.MountPath == "/"
                || PathEquals(root, c.MountPath)
                || root.StartsWith(c.MountPath + "/", StringComparison.OrdinalIgnoreCase)
                || c.MountPath.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
            .DistinctBy(c => (c.StorageId, c.MountPath.ToLowerInvariant()))
            .OrderBy(c => c.StorageId)
            .ThenBy(c => c.MountPath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // Called under _sync. Do not attest a root when a VFS mount has appeared without
    // a corresponding enabled persisted configuration (or disappeared after capture).
    private bool ActualPathsMatch(string root, IReadOnlyList<ConfiguredMount> configured)
    {
        var actual = _root.MountedPaths.Select(p => NormalizePathString(p.ToString()))
            .Where(path => IsPathUnder(root, path) || IsPathUnder(path, root))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return actual.SetEquals(configured.Select(c => c.MountPath));
    }

    private static bool SameMountSet(IReadOnlyList<ConfiguredMount> a, IReadOnlyList<ConfiguredMount> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i].StorageId != b[i].StorageId
                || !PathEquals(NormalizePathString(a[i].MountPath), NormalizePathString(b[i].MountPath))
                || a[i].ConfigurationIdentity != b[i].ConfigurationIdentity)
                return false;
        }
        return true;
    }

    // Same opaque identity for persisted storage configuration and its mounted driver.
    // The hash format is kept byte-for-byte compatible with existing upload identities.
    public static string ConfiguredIdentity(long id, string mountPath, string driver, string? addition) =>
        ScopeHash(new { Id = id, MountPath = mountPath, Driver = driver, Addition = addition });

    private static string ScopeHash<T>(T value) => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value)));

    private long NextGeneration() => Interlocked.Increment(ref _generation);

    private DateTimeOffset Now => _time.GetUtcNow();

    private void CommitMountState(string key, long generation, string state, string? reasonCode)
    {
        lock (_sync)
        {
            if (!_records.TryGetValue(key, out var rec) || rec.Generation != generation) return;
            rec.MountState = state;
            rec.MountReasonCode = reasonCode;
            rec.ChangedAt = Now;
            rec.LastAccessState = StorageAccessStates.Unknown;
            rec.CheckedAt = null;
            rec.ReasonCode = null;
        }
    }

    private void BumpPending(string recordKey, string? skipKey, HashSet<string>? bumped = null)
    {
        if (skipKey is not null && string.Equals(recordKey, skipKey, StringComparison.OrdinalIgnoreCase)) return;
        if (bumped is not null && !bumped.Add(recordKey)) return;
        if (!_records.TryGetValue(recordKey, out var rec)) return;
        BumpPendingRecord(rec);
    }

    private void BumpPendingRecord(RuntimeRecord rec)
    {
        rec.Generation = NextGeneration();
        rec.MountState = StorageMountStates.Pending;
        rec.MountReasonCode = null;
        rec.ChangedAt = Now;
        rec.LastAccessState = StorageAccessStates.Unknown;
        rec.CheckedAt = null;
        rec.ReasonCode = null;
    }

    private static void DisposeDriver(DriverBase driver)
    {
        try { driver.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
    }

    private static string ClassifyMountFailure(Exception ex) => ex switch
    {
        OperationCanceledException => StorageRuntimeReasonCodes.Cancelled,
        TimeoutException => StorageRuntimeReasonCodes.Timeout,
        UnauthorizedAccessException => StorageRuntimeReasonCodes.AccessDenied,
        HttpRequestException => StorageRuntimeReasonCodes.NetworkError,
        System.Text.Json.JsonException => StorageRuntimeReasonCodes.InvalidConfig,
        FormatException => StorageRuntimeReasonCodes.InvalidConfig,
        ArgumentException => StorageRuntimeReasonCodes.InvalidConfig,
        _ => StorageRuntimeReasonCodes.InitFailed,
    };

    /// <summary>运行时记录（只存在进程内）。</summary>
    private sealed class RuntimeRecord
    {
        public long StorageId { get; set; }
        public string MountPath { get; set; } = "/";
        public string? DriverName { get; set; }
        public string MountState { get; set; } = StorageMountStates.Pending;
        public long Generation { get; set; }
        public DateTimeOffset? ChangedAt { get; set; }
        public string? MountReasonCode { get; set; }
        public string LastAccessState { get; set; } = StorageAccessStates.Unknown;
        public DateTimeOffset? CheckedAt { get; set; }
        public string? ReasonCode { get; set; }
    }

    private sealed record MountMeta(string StorageKey, long StorageId, string MountPath, long Generation);

    /// <summary>安全地获取程序集类型，反射加载失败时返回可用的部分类型。</summary>
    private static IEnumerable<Type> SafeGetTypes(Assembly a)
    {
        try { return a.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t is not null)!; }
    }

    /// <summary>释放所有已挂载驱动与根文件系统（异步）。</summary>
    public async ValueTask DisposeAsync()
    {
        foreach (var kvp in _mounted)
        {
            try { await kvp.Value.DisposeAsync(); } catch { }
        }
        _mounted.Clear();
        lock (_sync)
        {
            _records.Clear();
            _mountMeta.Clear();
        }
        _root.Dispose();
    }

    /// <summary>释放所有已挂载驱动与根文件系统。</summary>
    public void Dispose()
    {
        foreach (var kvp in _mounted)
        {
            try { kvp.Value.Dispose(); } catch { }
        }
        _mounted.Clear();
        lock (_sync)
        {
            _records.Clear();
            _mountMeta.Clear();
        }
        _root.Dispose();
    }
}
