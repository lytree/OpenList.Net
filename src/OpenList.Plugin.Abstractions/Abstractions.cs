namespace OpenList.Plugin.Abstractions;

/// <summary>
/// 插件宿主约定的稳定版本常量。插件清单的 <c>sdkRange</c> 与能力契约版本均以此为准。
/// </summary>
public static class PluginSdk
{
    /// <summary>当前宿主实现的公共 SDK 版本。</summary>
    public const string Version = "1.1.0";

    /// <summary>首期发布的云盘能力类型名。</summary>
    public const string StorageCapability = "storage";

    /// <summary>首期发布的刮削能力类型名。</summary>
    public const string ScraperCapability = "scraper";

    /// <summary>后续阶段的能力类型名（宿主保留，暂不发布契约）。</summary>
    public static readonly IReadOnlyList<string> ReservedCapabilities =
        [];

    public const string SubtitleCapability = "subtitle";
    public const string DownloadCapability = "download";
    public const string PreviewCapability = "preview";
    public const string NotificationCapability = "notification";
    public const string EventCapability = "event";
}

/// <summary>
/// 插件入口类型标记。入口类型必须有无参构造函数，并由宿主按清单 <c>entryType</c> 实例化。
/// 能力实现通过同时实现对应能力接口（如 <c>IStoragePlugin</c>）并逐项登记到清单。
/// </summary>
public interface IOpenListPlugin
{
    /// <summary>
    /// 宿主在注册能力前调用一次，用于注入日志、时钟等受限服务。缺失时宿主使用默认环境。
    /// 插件不得在此方法中执行长时间网络操作。
    /// </summary>
    void Initialize(IPluginEnvironment environment) { }
}

/// <summary>插件运行环境：仅暴露插件标识与受限宿主服务，不提供数据库或用户身份。</summary>
public interface IPluginEnvironment
{
    /// <summary>清单声明的稳定插件标识。</summary>
    string PluginId { get; }

    /// <summary>当前加载的插件版本。</summary>
    string PluginVersion { get; }

    /// <summary>宿主提供的日志与时钟服务。</summary>
    IPluginHostServices Host { get; }
}

/// <summary>宿主提供给插件的受限服务集合。</summary>
public interface IPluginHostServices
{
    /// <summary>创建按分类输出的插件日志器。</summary>
    IPluginLogger CreateLogger(string category);

    /// <summary>宿主时钟（便于测试替换）。</summary>
    TimeProvider Time { get; }
}

/// <summary>最小日志接口，避免公共契约依赖具体日志框架。</summary>
public interface IPluginLogger
{
    void Debug(string message, Exception? exception = null);
    void Information(string message, Exception? exception = null);
    void Warning(string message, Exception? exception = null);
    void Error(string message, Exception? exception = null);
}

/// <summary>
/// 统一调用上下文：宿主为每次调用生成，插件只能读取关联 ID、当前实例配置与取消信号。
/// 插件不得直接管理用户身份、库可见性或数据库事务。
/// </summary>
public sealed class PluginInvocationContext
{
    /// <summary>跨宿主与插件的关联 ID（用于日志与回执核对）。</summary>
    public string CorrelationId { get; init; } = Guid.NewGuid().ToString("N");

    /// <summary>当前实例 ID（挂载、来源或任务实例，由宿主分配）。</summary>
    public string InstanceId { get; init; } = "default";

    /// <summary>当前实例的脱敏配置快照。</summary>
    public IReadOnlyDictionary<string, string?> Settings { get; init; } =
        new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

    /// <summary>配置修订号；宿主保存设置时递增。</summary>
    public long ConfigurationRevision { get; init; }

    /// <summary>取消信号。</summary>
    public CancellationToken CancellationToken { get; init; }

    /// <summary>读取配置项，未配置时返回 null。</summary>
    public string? GetSetting(string key)
        => Settings.TryGetValue(key, out var value) ? value : null;

    /// <summary>读取必填配置项，缺失时抛出未配置错误。</summary>
    public string RequireSetting(string key)
    {
        var value = GetSetting(key);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new PluginException(
                PluginErrorKind.NotConfigured,
                $"Plugin setting '{key}' is not configured.",
                retryable: false);
        }
        return value;
    }
}
