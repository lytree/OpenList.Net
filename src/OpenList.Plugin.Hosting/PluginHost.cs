using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Scraper;
using OpenList.Plugin.Storage;

namespace OpenList.Plugin.Hosting;

/// <summary>插件运行时状态。</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(OpenList.Plugin.Abstractions.CamelCaseEnumConverter<PluginRuntimeStatus>))]
public enum PluginRuntimeStatus
{
    /// <summary>已加载并注册能力。</summary>
    Loaded,
    /// <summary>已停用（或预装后未启用）。</summary>
    Disabled,
    /// <summary>已安装 / 已确认变更，等待重启后生效。</summary>
    PendingRestart,
    /// <summary>因跳过外部插件配置而未加载。</summary>
    Skipped,
    /// <summary>SDK 范围、目标框架、运行时或契约版本不兼容。</summary>
    Incompatible,
    /// <summary>缺少依赖程序集或依赖解析失败。</summary>
    MissingDependency,
    /// <summary>加载或初始化异常。</summary>
    LoadError,
    /// <summary>能力提供方 ID 与已注册插件重复。</summary>
    DuplicateProvider,
    /// <summary>状态指向的版本目录不存在。</summary>
    MissingPackage,
}

/// <summary>能力声明与实现核对结果。</summary>
public sealed class PluginCapabilityDescriptor
{
    public string Type { get; init; } = string.Empty;
    public string ProviderId { get; init; } = string.Empty;
    public string ContractVersion { get; init; } = string.Empty;
    public int ConfigSchemaVersion { get; init; }
    /// <summary>清单声明的能力是否由已加载的入口类型实现。</summary>
    public bool Implemented { get; init; }
    public bool DispatchAvailable { get; init; }
}

/// <summary>插件对外描述（运行版本、待生效版本、兼容性、脱敏错误）。</summary>
public sealed class PluginDescriptor
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Source { get; init; } = "external";
    public bool Official { get; init; }
    public string? Version { get; init; }
    public string? ActiveVersion { get; init; }
    public string? DesiredVersion { get; init; }
    public string? PendingVersion { get; init; }
    public string? PreviousVersion { get; init; }
    public bool Enabled { get; init; }
    public PluginRuntimeStatus Status { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public bool RequiresRestart { get; init; }
    public bool DispatchAvailable { get; init; }
    public bool DispatchQuiesced { get; init; }
    public long ActiveDispatchCount { get; init; }
    /// <summary>Returned provider streams/sessions not yet confirmed disposed.</summary>
    public long HeldDispatchResourceCount { get; init; }
    public long CompletedDispatchCount { get; init; }
    public long FailedDispatchCount { get; init; }
    public string? SdkRange { get; init; }
    public string? TargetFramework { get; init; }
    public IReadOnlyList<string>? RuntimeIds { get; init; }
    public IReadOnlyList<PluginCapabilityDescriptor> Capabilities { get; init; } = [];
    public IReadOnlyList<string> LegacyAliases { get; init; } = [];
    public IReadOnlyList<PluginSettingField> Settings { get; init; } = [];
    public IReadOnlyList<string> InstalledVersions { get; init; } = [];
}

/// <summary>启动 / 发现阶段的诊断（清单损坏、包目录缺失等）。</summary>
public sealed record PluginDiagnostic(string Code, string Message, string? PluginId = null);

/// <summary>已注册的云盘提供方。调用方按 providerId 创建挂载会话，不依赖具体插件类型。</summary>
public sealed class PluginStorageProvider
{
    private readonly PluginHost _host;
    private readonly IStoragePlugin _plugin;
    private readonly PluginDescriptor _descriptor;

    internal PluginStorageProvider(PluginHost host, IStoragePlugin plugin, PluginDescriptor descriptor,
        string providerId)
    {
        _host = host;
        _plugin = plugin;
        _descriptor = descriptor;
        ProviderId = providerId;
    }

    public string PluginId => _descriptor.Id;
    public string ProviderId { get; }
    public string PluginVersion => _descriptor.ActiveVersion ?? string.Empty;
    internal bool DispatchAvailable => _host.IsDispatchAvailable(_descriptor);

    /// <summary>以实例配置打开挂载会话。</summary>
    public async Task<IStorageMountSession> OpenMountAsync(string instanceId, string rootPath, CancellationToken ct = default)
    {
        return await _host.DispatchWithLifetimeAsync(_descriptor, async admission =>
        {
            var context = _host.CreateInvocationContext(_descriptor.Id, instanceId, ct);
            var session = await _plugin.OpenMountAsync(new StorageMountRequest { Context = context, RootPath = rootPath }, ct);
            return await GuardedStorageSession.WrapAsync(_host, _descriptor, session, admission);
        }, ct);
    }
}

/// <summary>已注册的刮削提供方。</summary>
public sealed class PluginScraperProvider
{
    private readonly PluginHost _host;
    private readonly PluginDescriptor _descriptor;

    internal PluginScraperProvider(PluginHost host, IScraperPlugin plugin, PluginDescriptor descriptor, string providerId)
    {
        _host = host;
        Plugin = new GuardedScraper(host, descriptor, plugin);
        _descriptor = descriptor;
        ProviderId = providerId;
    }

    public string PluginId => _descriptor.Id;
    public string ProviderId { get; }
    public string PluginVersion => _descriptor.ActiveVersion ?? string.Empty;
    internal bool DispatchAvailable => _host.IsDispatchAvailable(_descriptor);

    /// <summary>底层刮削插件实例；调用方用 <see cref="CreateContext"/> 构造带实例配置的请求上下文。</summary>
    public IScraperPlugin Plugin { get; }

    public PluginInvocationContext CreateContext(string instanceId = "default", CancellationToken ct = default)
        => _host.CreateInvocationContext(_descriptor.Id, instanceId, ct);
}

/// <summary>
/// 插件宿主：启动时读取启用清单、加载与注册插件，并对外提供注册表与诊断。
/// 进程内加载只解决依赖隔离，不隔离恶意代码或进程崩溃；只适用于可信插件。
/// </summary>
public sealed partial class PluginHost : IAsyncDisposable
{
    private sealed class LoadedPlugin
    {
        public required PluginLoadContext Context { get; init; }
        public required IOpenListPlugin Instance { get; init; }
        public required PluginDescriptor Descriptor { get; init; }
    }

    private sealed record PackageCandidate(
        string Source,
        string Directory,
        PluginManifest? Manifest,
        string? ErrorCode = null,
        string? ErrorMessage = null,
        string? RegisteredId = null);

    private readonly PluginHostOptions _options;
    private readonly PluginStateStore _stateStore;
    private readonly PluginSettingsStore _settingsStore;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _loadGate = new(1, 1);

    private readonly Dictionary<string, LoadedPlugin> _loaded = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PluginStorageProvider> _storageProviders = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PluginScraperProvider> _scraperProviders = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PluginDescriptor> _pending = [];
    private readonly List<PluginDiagnostic> _diagnostics = [];
    private bool _loadedOnce;

    public PluginHost(
        PluginHostOptions options,
        PluginStateStore stateStore,
        PluginSettingsStore settingsStore,
        ILoggerFactory? loggerFactory = null)
    {
        _options = options;
        _stateStore = stateStore;
        _settingsStore = settingsStore;
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _logger = _loggerFactory.CreateLogger("OpenList.Plugins");
        RegisterTrustedBuiltIns(options.TrustedBuiltInManifests);
    }

    public PluginHostOptions Options => _options;
    public PluginStateStore StateStore => _stateStore;
    public PluginSettingsStore SettingsStore => _settingsStore;

    /// <summary>已注册的云盘提供方（按 providerId）。</summary>
    public IReadOnlyDictionary<string, PluginStorageProvider> StorageProviders => _storageProviders;

    /// <summary>已注册的刮削提供方（按 providerId）。</summary>
    public IReadOnlyDictionary<string, PluginScraperProvider> ScraperProviders => _scraperProviders;

    public IReadOnlyList<PluginDiagnostic> Diagnostics => _diagnostics;

    /// <summary>是否已经执行过启动加载。</summary>
    public bool IsLoaded => _loadedOnce;

    /// <summary>
    /// 启动加载：按启用清单解析版本、校验兼容性并在独立加载上下文中注册插件。
    /// 单个插件失败只标记该插件不可用，不影响其他插件与主程序。
    /// </summary>
    public async Task LoadAsync(CancellationToken ct = default)
    {
        await _loadGate.WaitAsync(ct);
        try
        {
            if (_loadedOnce) return;
            _diagnostics.Clear();
            _pending.Clear();

            // Never process pending deletions or revive previously disabled
            // packages when the state ledger cannot be read.
            PluginStateDocument state;
            try
            {
                if (_options.RequirePrototypeRootFence || _options.PrototypeRootFence is not null)
                    throw new PluginHostException(PluginHostErrorCode.Unavailable,
                        "Prototype root lease does not authorize plugin activation.");
                state = _stateStore.RecoverPendingLifecycle();
            }
            catch (PluginHostException)
            {
                _diagnostics.Add(new PluginDiagnostic("state.unavailable", "插件状态记录不可读取，插件保持停用；修复记录后重启。"));
                _loadedOnce = true;
                return;
            }

            // Legacy pending deletion evidence is now migrated by the state ledger recovery.
            LoadTrustedBuiltIns(state);
            var packages = DiscoverPackages(state, _diagnostics);

            // 预装插件优先按 ID 分组；外部安装包按状态指向的版本。
            var ordered = packages
                .OrderBy(p => p.Source == "preinstalled" ? 0 : 1)
                .ThenBy(p => p.Manifest?.Id ?? Path.GetFileName(p.Directory), StringComparer.OrdinalIgnoreCase)
                .ToList();

            var stateChanges = new Dictionary<string, Action<PluginStateEntry>>(StringComparer.OrdinalIgnoreCase);

            foreach (var package in ordered)
            {
                ct.ThrowIfCancellationRequested();
                var id = package.Manifest?.Id ?? package.RegisteredId ?? Path.GetFileName(package.Directory);
                if (_pending.Any(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase)) ||
                    _loaded.ContainsKey(id))
                    continue;

                if (package.Manifest is null)
                {
                    _pending.Add(new PluginDescriptor
                    {
                        Id = id,
                        Name = package.Manifest?.ResolveDisplayName() ?? id,
                        Source = package.Source,
                        Official = package.Source == "preinstalled",
                        Status = package.ErrorCode == "missingPackage"
                            ? PluginRuntimeStatus.MissingPackage
                            : PluginRuntimeStatus.LoadError,
                        ErrorCode = package.ErrorCode ?? "manifest.invalid",
                        ErrorMessage = package.ErrorMessage ?? "plugin.json 无法解析。",
                    });
                    continue;
                }

                var manifest = package.Manifest;
                if (_trustedBuiltIns.ContainsKey(manifest.Id) || manifest.Capabilities?.Any(c =>
                    c is not null && TrustedProviderOwner(c.Type, c.ProviderId) is not null) == true)
                {
                    _diagnostics.Add(new PluginDiagnostic("builtin.conflict", "A package attempted to occupy a compiled-in bridge.", manifest.Id));
                    continue;
                }
                var official = package.Source == "preinstalled";
                state.Plugins.TryGetValue(manifest.Id, out var entry);
                var enabled = entry?.Enabled ?? true;

                // 外部安装包在 SkipExternal 时一律跳过；预装包不跳过。
                if (package.Source != "preinstalled" && _options.SkipExternal)
                {
                    _pending.Add(BuildDescriptor(manifest, package.Source, official, enabled, null, state,
                        PluginRuntimeStatus.Skipped, "skipped.external",
                        "已通过启动配置跳过外部安装插件。", package.Directory));
                    continue;
                }

                if (!enabled)
                {
                    _pending.Add(BuildDescriptor(manifest, package.Source, official, false, null, state,
                        PluginRuntimeStatus.Disabled, null, null, package.Directory));
                    continue;
                }

                var issues = new List<PluginIssue>();
                issues.AddRange(PluginManifestValidator.ValidateStructure(manifest));
                issues.AddRange(PluginManifestValidator.ValidateCompatibility(manifest, _options, package.Source == "preinstalled"));
                if (issues.Any(i => i.IsError))
                {
                    _pending.Add(BuildDescriptor(manifest, package.Source, official, true, null, state,
                        PluginRuntimeStatus.Incompatible, "incompatible",
                        string.Join(" ", issues.Where(i => i.IsError).Select(i => i.Message)), package.Directory));
                    continue;
                }

                var result = TryLoadPlugin(manifest, package.Source, official, package.Directory, state);
                if (result.Loaded is not null)
                {
                    _loaded[manifest.Id] = result.Loaded;
                    foreach (var cap in manifest.Capabilities)
                    {
                        if (cap.Type.Equals(PluginSdk.StorageCapability, StringComparison.OrdinalIgnoreCase) &&
                            result.Loaded.Instance is IStoragePlugin storage)
                            _storageProviders[cap.ProviderId] =
                                new PluginStorageProvider(this, storage, result.Loaded.Descriptor, cap.ProviderId);
                        else if (cap.Type.Equals(PluginSdk.ScraperCapability, StringComparison.OrdinalIgnoreCase) &&
                                 result.Loaded.Instance is IScraperPlugin scraper)
                            _scraperProviders[cap.ProviderId] =
                                new PluginScraperProvider(this, scraper, result.Loaded.Descriptor, cap.ProviderId);
                        else RegisterExtra(cap, result.Loaded);
                    }

                    _pending.Add(result.Loaded.Descriptor);
                    _logger.LogInformation("Loaded plugin {PluginId} {Version} from {Source}",
                        manifest.Id, manifest.Version, package.Source);

                    // 记录成功加载的 ActiveVersion 并清理已生效的 PendingVersion。
                    var loadedVersion = manifest.Version;
                    var desired = entry?.DesiredVersion;
                    if (entry is not null &&
                        (entry.ActiveVersion != loadedVersion ||
                         (entry.PendingVersion is not null && entry.PendingVersion == loadedVersion) ||
                         (desired is not null && desired != loadedVersion && package.Source == "preinstalled")))
                    {
                        stateChanges[manifest.Id] = e =>
                        {
                            e.ActiveVersion = loadedVersion;
                            if (e.PendingVersion is not null && e.PendingVersion == loadedVersion) e.PendingVersion = null;
                            if (package.Source == "preinstalled" && e.DesiredVersion is not null &&
                                e.DesiredVersion != loadedVersion &&
                                !PreinstalledVersionsFor(manifest.Id).Contains(e.DesiredVersion))
                                e.DesiredVersion = null;
                        };
                    }
                }
                else
                {
                    var error = result;
                    _pending.Add(BuildDescriptor(manifest, package.Source, official, true, null, state,
                        error.Status, error.Code, error.Message, package.Directory));
                    _logger.LogWarning("Plugin {PluginId} {Version} not loaded: {Code} {Message}",
                        manifest.Id, manifest.Version, error.Code, error.Message);
                }
            }

            if (stateChanges.Count > 0)
            {
                _stateStore.Mutate(doc =>
                {
                    foreach (var (id, change) in stateChanges)
                    {
                        if (!doc.Plugins.TryGetValue(id, out var entry))
                        {
                            entry = new PluginStateEntry { Enabled = true };
                            doc.Plugins[id] = entry;
                        }
                        change(entry);
                    }
                });
            }

            _loadedOnce = true;
        }
        finally
        {
            _loadGate.Release();
        }
    }

    private (LoadedPlugin? Loaded, PluginRuntimeStatus Status, string? Code, string? Message) TryLoadPlugin(
        PluginManifest manifest, string source, bool official, string packageDirectory, PluginStateDocument state)
    {
        PluginLoadContext? context = null;
        var succeeded = false;
        try
        {
            var entryPath = Path.GetFullPath(Path.Combine(packageDirectory, manifest.EntryAssembly));
            var root = Path.GetFullPath(packageDirectory);
            if (!entryPath.StartsWith(root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar,
                    StringComparison.Ordinal) || !File.Exists(entryPath))
            {
                return (null, PluginRuntimeStatus.LoadError, "missingEntryAssembly", "入口程序集不存在。");
            }

            context = new PluginLoadContext(entryPath, packageDirectory);
            var assembly = context.LoadFromAssemblyPath(entryPath);
            var type = assembly.GetType(manifest.EntryType, throwOnError: false);
            if (type is null)
                return (null, PluginRuntimeStatus.LoadError, "entryType.notFound", $"找不到入口类型 {manifest.EntryType}。");
            if (!typeof(IOpenListPlugin).IsAssignableFrom(type) || type.IsAbstract || type.IsInterface)
                return (null, PluginRuntimeStatus.LoadError, "entryType.invalid", "入口类型必须实现 IOpenListPlugin。");
            if (type.GetConstructor(Type.EmptyTypes) is null)
                return (null, PluginRuntimeStatus.LoadError, "entryType.noDefaultCtor", "入口类型缺少无参构造函数。");

            IOpenListPlugin instance;
            try
            {
                instance = (IOpenListPlugin)Activator.CreateInstance(type)!;
            }
            catch (Exception ex)
            {
                return (null, PluginRuntimeStatus.LoadError, "entryType.construct",
                    Sanitize(ex.GetBaseException().Message, packageDirectory));
            }

            // 清单声明与实现类型逐一核对。
            var declaredStorage = manifest.Capabilities
                .Where(c => c.Type.Equals(PluginSdk.StorageCapability, StringComparison.OrdinalIgnoreCase)).ToList();
            var declaredScraper = manifest.Capabilities
                .Where(c => c.Type.Equals(PluginSdk.ScraperCapability, StringComparison.OrdinalIgnoreCase)).ToList();
            if (CheckExtraImplementation(manifest, instance) is { } extraError)
                return (null, PluginRuntimeStatus.LoadError, extraError.Code, extraError.Message);
            var implementsStorage = instance is IStoragePlugin;
            var implementsScraper = instance is IScraperPlugin;
            if (declaredStorage.Count > 0 && !implementsStorage)
                return (null, PluginRuntimeStatus.LoadError, "capability.notImplemented", "清单声明了 storage 能力，但入口类型未实现 IStoragePlugin。");
            if (declaredScraper.Count > 0 && !implementsScraper)
                return (null, PluginRuntimeStatus.LoadError, "capability.notImplemented", "清单声明了 scraper 能力，但入口类型未实现 IScraperPlugin。");
            if (implementsStorage && declaredStorage.Count == 0)
                return (null, PluginRuntimeStatus.LoadError, "capability.undeclared", "入口类型实现了 IStoragePlugin，但清单未声明 storage 能力。");
            if (implementsScraper && declaredScraper.Count == 0)
                return (null, PluginRuntimeStatus.LoadError, "capability.undeclared", "入口类型实现了 IScraperPlugin，但清单未声明 scraper 能力。");

            // 重复能力提供方只阻止后注册的插件。
            foreach (var cap in manifest.Capabilities)
            {
                if (RegisteredExtraOwner(cap.Type, cap.ProviderId) is { } owner)
                    return (null, PluginRuntimeStatus.DuplicateProvider, "provider.duplicate",
                        $"{cap.Type}/{cap.ProviderId} already belongs to {owner}.");
                if (cap.Type.Equals(PluginSdk.StorageCapability, StringComparison.OrdinalIgnoreCase) &&
                    _storageProviders.ContainsKey(cap.ProviderId))
                    return (null, PluginRuntimeStatus.DuplicateProvider, "provider.duplicate",
                        $"storage/{cap.ProviderId} 已由插件 {_storageProviders[cap.ProviderId].PluginId} 提供。");
                if (cap.Type.Equals(PluginSdk.ScraperCapability, StringComparison.OrdinalIgnoreCase) &&
                    _scraperProviders.ContainsKey(cap.ProviderId))
                    return (null, PluginRuntimeStatus.DuplicateProvider, "provider.duplicate",
                        $"scraper/{cap.ProviderId} 已由插件 {_scraperProviders[cap.ProviderId].PluginId} 提供。");
            }

            try
            {
                instance.Initialize(new PluginEnvironment(manifest.Id, manifest.Version,
                    new PluginHostServices(_loggerFactory, manifest.Id, TimeProvider.System)));
            }
            catch (Exception ex)
            {
                return (null, PluginRuntimeStatus.LoadError, "initialize.failed",
                    Sanitize(ex.GetBaseException().Message, packageDirectory));
            }

            var descriptor = BuildDescriptor(manifest, source, official, true, manifest.Version, state,
                PluginRuntimeStatus.Loaded, null, null, packageDirectory, implemented: true);
            succeeded = true;
            return (new LoadedPlugin { Context = context, Instance = instance, Descriptor = descriptor },
                PluginRuntimeStatus.Loaded, null, null);
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException)
        {
            return (null, PluginRuntimeStatus.MissingDependency, "dependency.missing",
                Sanitize(ex.GetBaseException().Message, packageDirectory));
        }
        catch (Exception ex)
        {
            return (null, PluginRuntimeStatus.LoadError, "load.failed",
                Sanitize(ex.GetBaseException().Message, packageDirectory));
        }
        finally
        {
            // 加载失败时释放加载上下文，避免句柄泄漏；成功路径的上下文由宿主持有。
            if (!succeeded) context?.Unload();
        }
    }

    private IReadOnlyList<string> PreinstalledVersionsFor(string pluginId) =>
        DiscoverPreinstalledManifests()
            .Where(m => m.Manifest is not null && string.Equals(m.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase))
            .Select(m => m.Manifest!.Version)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private PluginDescriptor BuildDescriptor(
        PluginManifest manifest, string source, bool official, bool enabled, string? loadedVersion,
        PluginStateDocument state, PluginRuntimeStatus status, string? errorCode, string? errorMessage,
        string packageDirectory, bool implemented = false)
    {
        state.Plugins.TryGetValue(manifest.Id, out var entry);
        var activeVersion = _loaded.TryGetValue(manifest.Id, out var loaded)
            ? loaded.Descriptor.ActiveVersion
            : loadedVersion;
        var desired = entry?.DesiredVersion;
        var pending = entry?.PendingVersion;
        var requiresRestart = ComputeRequiresRestart(manifest, source, entry, activeVersion, enabled);
        return new PluginDescriptor
        {
            Id = manifest.Id,
            Name = manifest.ResolveDisplayName(),
            Source = source,
            Official = official,
            Version = manifest.Version,
            ActiveVersion = activeVersion,
            DesiredVersion = desired,
            PendingVersion = pending,
            PreviousVersion = entry?.PreviousVersion,
            Enabled = enabled,
            Status = status,
            ErrorCode = errorCode,
            ErrorMessage = errorMessage,
            RequiresRestart = requiresRestart,
            SdkRange = manifest.SdkRange,
            TargetFramework = manifest.TargetFramework,
            RuntimeIds = manifest.RuntimeIds,
            Capabilities = manifest.Capabilities.Select(c => new PluginCapabilityDescriptor
            {
                Type = c.Type.ToLowerInvariant(),
                ProviderId = c.ProviderId,
                ContractVersion = c.ContractVersion,
                ConfigSchemaVersion = c.ConfigSchemaVersion,
                Implemented = implemented,
            }).ToList(),
            LegacyAliases = manifest.LegacyAliases ?? [],
            Settings = manifest.Settings ?? [],
            InstalledVersions = InstalledVersionsFor(manifest.Id),
        };
    }

    private bool ComputeRequiresRestart(PluginManifest manifest, string source, PluginStateEntry? entry,
        string? loadedVersion, bool enabled)
    {
        if (entry is null)
        {
            // 预装且无状态：若已加载则一致。
            return false;
        }
        if (!entry.Enabled && loadedVersion is not null && _loaded.ContainsKey(manifest.Id)) return true;
        if (entry.Enabled && loadedVersion is null) return true;
        if (entry.PendingVersion is not null && !string.Equals(entry.PendingVersion, loadedVersion, StringComparison.OrdinalIgnoreCase))
            return true;
        if (entry.DesiredVersion is not null && loadedVersion is not null &&
            !string.Equals(entry.DesiredVersion, loadedVersion, StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private List<string> InstalledVersionsFor(string pluginId)
    {
        var versions = new List<string>();
        if (!PluginManifestValidator.IsValidPluginId(pluginId)) return versions;
        var dir = Path.Combine(_options.DataDirectory, "packages", pluginId);
        if (Directory.Exists(dir) && SafePackageTree(dir))
            versions.AddRange(Directory.EnumerateDirectories(dir)
                .Where(SafePackageTree).Select(Path.GetFileName)
                .Where(v => PluginSemVer.TryParse(v, out _))!);
        if (_trustedBuiltIns.TryGetValue(pluginId, out var builtin)) versions.Add(builtin.Version);
        versions.AddRange(DiscoverPreinstalledManifests()
            .Where(p => p.Manifest is not null && string.Equals(p.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Manifest!.Version));
        return versions.Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(v => PluginSemVer.TryParse(v, out var sv) ? sv : default)
            .ToList();
    }

    private List<PackageCandidate> DiscoverPackages(PluginStateDocument state, List<PluginDiagnostic> diagnostics)
    {
        var result = new List<PackageCandidate>();

        // 预装包：<preinstalled>/<dir>/plugin.json；同一 ID 多个版本时按状态固定版本或取最高版本。
        var preinstalled = DiscoverPreinstalledManifests();
        foreach (var group in preinstalled
                     .Where(p => p.Manifest is not null)
                     .GroupBy(p => p.Manifest!.Id, StringComparer.OrdinalIgnoreCase))
        {
            state.Plugins.TryGetValue(group.Key, out var entry);
            var candidates = group.ToList();
            var pinned = entry?.DesiredVersion;
            var chosen = pinned is not null
                ? candidates.FirstOrDefault(c => string.Equals(c.Manifest!.Version, pinned, StringComparison.OrdinalIgnoreCase))
                : null;
            chosen ??= candidates.OrderByDescending(c => PluginSemVer.TryParse(c.Manifest!.Version, out var sv) ? sv : default).First();
            result.Add(chosen);
        }
        foreach (var invalid in preinstalled.Where(p => p.Manifest is null))
        {
            result.Add(invalid);
            diagnostics.Add(new PluginDiagnostic(invalid.ErrorCode ?? "manifest.invalid",
                invalid.ErrorMessage ?? "预装插件清单无法解析。"));
        }

        // 外部安装包：只加载状态文档中登记过的插件。
        if (!_options.SkipExternal)
        {
            foreach (var (id, entry) in state.Plugins)
            {
                if (!PluginManifestValidator.IsValidPluginId(id)) continue;
                var version = entry.DesiredVersion;
                if (string.IsNullOrWhiteSpace(version))
                {
                    if (entry.PendingVersion is null && entry.ActiveVersion is null)
                    {
                        result.Add(new PackageCandidate("external", Path.Combine(_options.DataDirectory, "packages", id),
                            null, "missingPackage", "尚未安装可加载的版本。", id));
                        continue;
                    }
                    version = entry.PendingVersion ?? entry.ActiveVersion;
                }

                // 若外部安装目录不存在同名插件（可能已被卸载或仅保留设置），跳过。
                if (!TryResolvePackageDir(id, version, out var dir)) continue;
                var manifestPath = Path.Combine(dir, "plugin.json");
                if (!File.Exists(manifestPath))
                {
                    if (entry.Enabled)
                        result.Add(new PackageCandidate("external", dir, null, "missingPackage",
                            $"版本目录 {version} 缺少 plugin.json。", id));
                    continue;
                }
                var manifest = TryReadExternalManifest(id, version!, dir, diagnostics);
                result.Add(new PackageCandidate("external", dir, manifest,
                    manifest is null ? "manifest.invalid" : null,
                    manifest is null ? "plugin.json 无法解析。" : null, id));
            }
        }
        else
        {
            // SkipExternal：仅列出外部插件为跳过状态，不访问包内容以外的执行代码。
            foreach (var (id, entry) in state.Plugins)
            {
                var version = entry.DesiredVersion ?? entry.PendingVersion ?? entry.ActiveVersion;
                if (!TryResolvePackageDir(id, version, out var dir)) continue;
                var manifestPath = Path.Combine(dir, "plugin.json");
                if (File.Exists(manifestPath))
                {
                    var manifest = TryReadExternalManifest(id, version!, dir, diagnostics);
                    if (manifest is not null)
                    {
                        result.Add(new PackageCandidate("external", dir, manifest));
                        continue;
                    }
                }
            }
        }

        return result;
    }

    private List<PackageCandidate> DiscoverPreinstalledManifests()
    {
        var result = new List<PackageCandidate>();
        var root = _options.PreinstalledDirectory;
        if (!Directory.Exists(root)) return result;
        try
        {
            // 支持发布布局 plugins/official/<包>/plugin.json 以及一层子目录的包。
            foreach (var dir in EnumeratePackageDirectories(root, depth: 0))
            {
                var manifestPath = Path.Combine(dir, "plugin.json");
                var diagnostics = new List<PluginDiagnostic>();
                var manifest = TryReadManifest(manifestPath, dir, diagnostics);
                result.Add(new PackageCandidate("preinstalled", dir, manifest,
                    manifest is null ? "manifest.invalid" : null,
                    manifest is null ? diagnostics.LastOrDefault()?.Message ?? "plugin.json 无法解析。" : null));
            }
        }
        catch (IOException ex)
        {
            _diagnostics.Add(new PluginDiagnostic("discovery.failed", "扫描预装插件目录失败：" + ex.Message));
        }
        return result;
    }


    private static IEnumerable<string> EnumeratePackageDirectories(string root, int depth)
    {
        if (depth > 3) yield break;
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            if (!SafePackageTree(dir)) continue;
            if (File.Exists(Path.Combine(dir, "plugin.json")))
            {
                yield return dir;
                continue;
            }
            foreach (var nested in EnumeratePackageDirectories(dir, depth + 1))
                yield return nested;
        }
    }

    private static bool SafePackageTree(string path)
    {
        try { return !Directory.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return false; }
    }

    private bool TryResolvePackageDir(string id, string? version, out string dir)
    {
        dir = string.Empty;
        if (!PluginManifestValidator.IsValidPluginId(id) || !PluginSemVer.TryParse(version, out _)) return false;
        var root = Path.Combine(_options.DataDirectory, "packages");
        var package = Path.Combine(root, id);
        dir = Path.Combine(package, version!);
        return SafePackageTree(root) && SafePackageTree(package) && SafePackageTree(dir);
    }

    private PluginManifest? TryReadExternalManifest(string id, string version, string dir, List<PluginDiagnostic> diagnostics)
    {
        var manifest = TryReadManifest(Path.Combine(dir, "plugin.json"), dir, diagnostics);
        if (manifest is not null && (!string.Equals(manifest.Id, id, StringComparison.Ordinal) ||
                                     !string.Equals(manifest.Version, version, StringComparison.Ordinal)))
        {
            diagnostics.Add(new PluginDiagnostic("manifest.identityMismatch", "安装记录与包清单的身份或版本不一致，已拒绝加载。"));
            return null;
        }
        return manifest;
    }

    private PluginManifest? TryReadManifest(string manifestPath, string dir, List<PluginDiagnostic> diagnostics)
    {
        try
        {
            var info = new FileInfo(manifestPath);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                diagnostics.Add(new PluginDiagnostic("manifest.path", "插件清单不允许链接。"));
                return null;
            }
            if (info.Length > _options.MaxManifestBytes)
            {
                diagnostics.Add(new PluginDiagnostic("manifest.tooLarge", "plugin.json 超过大小上限。"));
                return null;
            }
            var json = File.ReadAllText(manifestPath);
            var manifest = System.Text.Json.JsonSerializer.Deserialize<PluginManifest>(json, new System.Text.Json.JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            var issues = PluginManifestValidator.ValidateStructure(manifest);
            if (issues.Any(i => i.IsError))
            {
                diagnostics.Add(new PluginDiagnostic("manifest.invalid", "plugin.json 结构不合法：" +
                    string.Join(" ", issues.Where(i => i.IsError).Select(i => i.Message))));
                return null;
            }
            return manifest;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(new PluginDiagnostic("manifest.invalid", "plugin.json 解析失败：" + ex.Message));
            return null;
        }
    }

    /// <summary>当前插件清单（已加载、待生效及未启用的全部条目），按 ID 排序。</summary>
    public IReadOnlyList<PluginDescriptor> Describe()
    {
        // 运行态以已加载描述为准，同时合并最新状态文档（安装确认后无需重启即可看到待生效版本）。
        var state = _stateStore.Load();
        var byId = new Dictionary<string, PluginDescriptor>(StringComparer.OrdinalIgnoreCase);
        foreach (var loaded in _loaded.Values)
        {
            byId[loaded.Descriptor.Id] = RefreshLoadedDescriptor(loaded.Descriptor, state);
        }
        foreach (var trusted in _trustedLoaded.Values)
            byId[trusted.Id] = RefreshLoadedDescriptor(trusted, state);
        foreach (var pending in _pending)
        {
            if (pending.Source == "external" && !state.Plugins.ContainsKey(pending.Id)) continue;
            if (!byId.ContainsKey(pending.Id)) byId[pending.Id] = RefreshDetachedDescriptor(pending, state);
        }
        // 状态里刚确认、宿主尚未加载过的新插件需要从包目录读取清单用于展示。
        foreach (var (id, entry) in state.Plugins)
        {
            if (byId.ContainsKey(id)) continue;
            var version = entry.DesiredVersion ?? entry.PendingVersion ?? entry.ActiveVersion;
            if (!TryResolvePackageDir(id, version, out var dir)) continue;
            var manifestPath = Path.Combine(dir, "plugin.json");
            if (!File.Exists(manifestPath)) continue;
            var manifest = TryReadExternalManifest(id, version!, dir, new List<PluginDiagnostic>());
            if (manifest is null) continue;
            var status = !entry.Enabled
                ? PluginRuntimeStatus.Disabled
                : _options.SkipExternal
                    ? PluginRuntimeStatus.Skipped
                    : PluginRuntimeStatus.PendingRestart;
            byId[id] = BuildDescriptor(manifest, "external", false,
                entry.Enabled, null, state, status,
                status == PluginRuntimeStatus.Skipped ? "skipped.external" : null,
                status == PluginRuntimeStatus.Skipped ? "已通过启动配置跳过外部安装插件。" : null, dir);
        }
        return byId.Values
            .OrderBy(d => d.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private PluginDescriptor RefreshLoadedDescriptor(PluginDescriptor original, PluginStateDocument state)
    {
        // 以当前状态重新计算 Enabled / 待生效版本 / 是否需重启；已加载版本保持不变。
        state.Plugins.TryGetValue(original.Id, out var entry);
        var removed = original.Source == "external" && entry is null;
        var enabled = !removed && (entry?.Enabled ?? true);
        var pending = entry?.PendingVersion;
        var available = IsDispatchAvailable(original, state);
        var counter = Counter(original.Id);
        var quiesced = Volatile.Read(ref counter.Quiesced) != 0;
        var requiresRestart = quiesced || removed || entry is not null &&
                              ((!entry.Enabled) ||
                               (entry.PendingVersion is not null &&
                                !string.Equals(entry.PendingVersion, original.ActiveVersion, StringComparison.OrdinalIgnoreCase)) ||
                               (entry.DesiredVersion is not null &&
                                !string.Equals(entry.DesiredVersion, original.ActiveVersion, StringComparison.OrdinalIgnoreCase)));
        return new PluginDescriptor
        {
            Id = original.Id,
            Name = original.Name,
            Source = original.Source,
            Official = original.Official,
            Version = original.Version,
            ActiveVersion = original.ActiveVersion,
            DesiredVersion = entry?.DesiredVersion ?? original.DesiredVersion,
            PendingVersion = pending,
            PreviousVersion = entry?.PreviousVersion ?? original.PreviousVersion,
            Enabled = enabled,
            Status = !enabled ? PluginRuntimeStatus.Disabled : quiesced ? PluginRuntimeStatus.PendingRestart : original.Status,
            DispatchAvailable = available,
            DispatchQuiesced = quiesced,
            ActiveDispatchCount = Interlocked.Read(ref counter.Active),
            HeldDispatchResourceCount = Interlocked.Read(ref counter.Held),
            CompletedDispatchCount = Interlocked.Read(ref counter.Completed),
            FailedDispatchCount = Interlocked.Read(ref counter.Failed),
            ErrorCode = original.ErrorCode,
            ErrorMessage = original.ErrorMessage,
            RequiresRestart = requiresRestart,
            SdkRange = original.SdkRange,
            TargetFramework = original.TargetFramework,
            RuntimeIds = original.RuntimeIds,
            Capabilities = original.Capabilities.Select(cap => new PluginCapabilityDescriptor
            {
                Type = cap.Type, ProviderId = cap.ProviderId, ContractVersion = cap.ContractVersion,
                ConfigSchemaVersion = cap.ConfigSchemaVersion, Implemented = cap.Implemented,
                DispatchAvailable = available && cap.Implemented,
            }).ToArray(),
            LegacyAliases = original.LegacyAliases,
            Settings = original.Settings,
            InstalledVersions = InstalledVersionsFor(original.Id),
        };
    }

    private PluginDescriptor RefreshDetachedDescriptor(PluginDescriptor original, PluginStateDocument state)
    {
        state.Plugins.TryGetValue(original.Id, out var entry);
        if (entry is null) return original;
        var enabled = entry.Enabled;
        var status = original.Status;
        if (!enabled) status = PluginRuntimeStatus.Disabled;
        else if (original.Status == PluginRuntimeStatus.Disabled) status = PluginRuntimeStatus.PendingRestart;
        var requiresRestart = entry.Enabled && (entry.PendingVersion is not null || entry.DesiredVersion is not null);
        return new PluginDescriptor
        {
            Id = original.Id,
            Name = original.Name,
            Source = original.Source,
            Official = original.Official,
            Version = original.Version,
            ActiveVersion = null,
            DesiredVersion = entry.DesiredVersion,
            PendingVersion = entry.PendingVersion,
            PreviousVersion = entry.PreviousVersion,
            Enabled = enabled,
            Status = status,
            ErrorCode = original.ErrorCode,
            ErrorMessage = original.ErrorMessage,
            RequiresRestart = requiresRestart && status != PluginRuntimeStatus.Disabled,
            SdkRange = original.SdkRange,
            TargetFramework = original.TargetFramework,
            RuntimeIds = original.RuntimeIds,
            Capabilities = original.Capabilities,
            LegacyAliases = original.LegacyAliases,
            Settings = original.Settings,
            InstalledVersions = InstalledVersionsFor(original.Id),
        };
    }

    /// <summary>查找单个插件描述，不存在返回 null。</summary>
    public PluginDescriptor? Find(string pluginId)
        => Describe().FirstOrDefault(d => string.Equals(d.Id, pluginId, StringComparison.OrdinalIgnoreCase));

    /// <summary>按清单配置读取实例设置并构造调用上下文。</summary>
    public PluginInvocationContext CreateInvocationContext(string pluginId, string? instanceId, CancellationToken ct = default)
    {
        var normalized = PluginSettingsStore.NormalizeInstanceId(instanceId);
        var snapshot = _settingsStore.GetSnapshot(pluginId, normalized);
        return new PluginInvocationContext
        {
            InstanceId = normalized,
            Settings = SnapshotSettings(snapshot.Values),
            ConfigurationRevision = snapshot.Revision,
            CancellationToken = ct,
        };
    }

    /// <summary>查找云盘提供方。</summary>
    public bool TryGetStorageProvider(string providerId, out PluginStorageProvider provider)
        => _storageProviders.TryGetValue(providerId, out provider!) && provider.DispatchAvailable;

    /// <summary>查找刮削提供方。</summary>
    public bool TryGetScraperProvider(string providerId, out PluginScraperProvider provider)
        => _scraperProviders.TryGetValue(providerId, out provider!) && provider.DispatchAvailable;

    internal bool IsPreinstalledPluginId(string pluginId)
        => _trustedBuiltIns.ContainsKey(pluginId) || DiscoverPreinstalledManifests().Any(p => p.Manifest is not null &&
            string.Equals(p.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase));

    /// <summary>读取已安装清单（含未启用），用于安装预检的冲突对照。</summary>
    internal List<PluginManifest> EnumerateKnownManifests()
    {
        var result = new List<PluginManifest>(_trustedBuiltIns.Values);
        var diagnostics = new List<PluginDiagnostic>();
        foreach (var pkg in DiscoverPreinstalledManifests())
        {
            if (pkg.Manifest is not null) result.Add(pkg.Manifest);
        }
        var state = _stateStore.Load();
        foreach (var (id, entry) in state.Plugins)
        {
            if (!PluginManifestValidator.IsValidPluginId(id)) continue;
            var packagesDir = Path.Combine(_options.DataDirectory, "packages", id);
            if (!Directory.Exists(packagesDir) || !SafePackageTree(packagesDir)) continue;
            foreach (var versionDir in Directory.EnumerateDirectories(packagesDir))
            {
                var version = Path.GetFileName(versionDir);
                if (!TryResolvePackageDir(id, version, out var verifiedDir)) continue;
                var manifestPath = Path.Combine(verifiedDir, "plugin.json");
                if (!File.Exists(manifestPath)) continue;
                var manifest = TryReadExternalManifest(id, version, verifiedDir, diagnostics);
                if (manifest is not null) result.Add(manifest);
            }
        }
        return result;
    }

    // Untrusted plugin messages cannot be reliably redacted by pattern matching.
    internal string Sanitize(string? message, params string?[] directories) =>
        "Plugin operation failed; provider details are not disclosed.";
    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _dispatchDisposed, 1);
        NotifyDispatchDisposed();
        foreach (var loaded in _loaded.Values)
        {
            try { loaded.Context.Unload(); }
            catch { /* 卸载失败不影响关闭 */ }
        }
        _loaded.Clear();
        _trustedLoaded.Clear();
        _storageProviders.Clear();
        _scraperProviders.Clear();
        _extraProviders.Clear();
        await Task.CompletedTask;
    }

    private sealed class PluginEnvironment(string pluginId, string version, IPluginHostServices host) : IPluginEnvironment
    {
        public string PluginId { get; } = pluginId;
        public string PluginVersion { get; } = version;
        public IPluginHostServices Host { get; } = host;
    }

    private sealed class PluginHostServices(ILoggerFactory factory, string pluginId, TimeProvider time) : IPluginHostServices
    {
        public IPluginLogger CreateLogger(string category)
            => new PluginLogger(factory.CreateLogger("OpenList.Plugins." + pluginId));

        public TimeProvider Time { get; } = time;
    }

    private sealed class PluginLogger(ILogger logger) : IPluginLogger
    {
        public void Debug(string message, Exception? exception = null) => logger.LogDebug("Plugin reported a debug event; details withheld.");
        public void Information(string message, Exception? exception = null) => logger.LogInformation("Plugin reported a information event; details withheld.");
        public void Warning(string message, Exception? exception = null) => logger.LogWarning("Plugin reported a warning event; details withheld.");
        public void Error(string message, Exception? exception = null) => logger.LogError("Plugin reported a error event; details withheld.");
    }
}
