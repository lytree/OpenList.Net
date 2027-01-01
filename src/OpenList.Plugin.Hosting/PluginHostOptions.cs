using System.Runtime.InteropServices;
using OpenList.Plugin.Abstractions;

namespace OpenList.Plugin.Hosting;

/// <summary>插件宿主配置。宿主只通过本对象读取路径、兼容性与限制，不直接读取应用配置。</summary>
public sealed class PluginHostOptions
{
    /// <summary>独立安装包、预检暂存、启停记录与配置的持久数据目录。</summary>
    public string DataDirectory { get; set; } = Path.Combine(AppContext.BaseDirectory, "plugins-data");

    // Programmatic synthetic-protocol opt-in only; not bound from server
    // configuration. Existing production startup remains unchanged.
    internal bool RequirePrototypeRootFence { get; init; }
    internal PluginRootFence? PrototypeRootFence { get; init; }
    // Separate workflow-only, programmatic opt-in; never bound from server configuration.
    internal PluginWorkflowMaintenanceGate? PrototypeWorkflowMaintenance { get; init; }

    internal void RequirePrototypeStateAccess()
    {
        if (!RequirePrototypeRootFence && PrototypeRootFence is null) return;
        if (!RequirePrototypeRootFence || PrototypeRootFence is null)
            throw new PluginHostException(PluginHostErrorCode.Unavailable, "Pinned prototype root lease required.");
        PrototypeRootFence.RequireRunning(DataDirectory);
    }

    /// <summary>随程序发布的预装插件目录（每个子目录一个包，含 plugin.json）。</summary>
    /// <summary>Optional separately backed up owner-only Unix key directory; Windows uses current-user DPAPI.</summary>
    public string? SecretKeyDirectory { get; set; }

    public string PreinstalledDirectory { get; set; } = Path.Combine(AppContext.BaseDirectory, "plugins");

    /// <summary>为 true 时跳过全部外部安装插件，仅加载预装插件（管理后台不可用时的恢复入口）。</summary>
    public bool SkipExternal { get; set; }

    /// <summary>宿主实现的公共 SDK 版本。</summary>
    public string SdkVersion { get; set; } = PluginSdk.Version;

    /// <summary>宿主支持的目标框架。</summary>
    public string TargetFramework { get; set; } = "net10.0";

    /// <summary>当前进程的原生运行时标识。</summary>
    public string RuntimeIdentifier { get; set; } = RuntimeInformation.RuntimeIdentifier;

    /// <summary>
    /// 宿主已有的驱动名 / 来源别名。第三方插件不得占用；官方插件通过清单 legacyAliases 显式登记迁移映射。
    /// </summary>
    public HashSet<string> ReservedProviderIds { get; set; } = new(StringComparer.OrdinalIgnoreCase) { "tmdb", "code" };

    /// <summary>允许声明 legacyAliases 的官方插件 ID 白名单。第三方包声明旧别名会被拒绝。</summary>
    public HashSet<string> OfficialPluginIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Host-compiled, scope-bound bridge catalogue; not read from user packages or configuration.</summary>
    public IReadOnlyList<PluginManifest> TrustedBuiltInManifests { get; set; } = [];

    /// <summary>单个安装包最大字节数。</summary>
    public long MaxPackageBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary>包内最大条目数。</summary>
    public int MaxPackageEntries { get; set; } = 2000;

    /// <summary>包展开后最大总字节数。</summary>
    public long MaxExpandedBytes { get; set; } = 256L * 1024 * 1024;

    /// <summary>安装预检结果有效期。</summary>
    public TimeSpan PreviewLifetime { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>启停 / 回退 / 卸载操作预览有效期。</summary>
    public TimeSpan ActionPreviewLifetime { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>清单文件最大字节数。</summary>
    public int MaxManifestBytes { get; set; } = 1024 * 1024;

    /// <summary>当前宿主支持的能力契约版本。</summary>
    public static string? SupportedContractVersion(string capabilityType)
        => capabilityType switch
        {
            PluginSdk.StorageCapability => "1.0",
            PluginSdk.ScraperCapability => "1.0",
            PluginSdk.SubtitleCapability or PluginSdk.DownloadCapability or PluginSdk.PreviewCapability or
                PluginSdk.NotificationCapability or PluginSdk.EventCapability => "1.0",
            _ => null,
        };
}

/// <summary>校验 / 预检中的一条问题。</summary>
public sealed record PluginIssue(string Code, string Message, bool IsError = true, string? Path = null);

/// <summary>宿主侧业务错误，端点层据此映射 <c>Resp</c> 状态码。</summary>
public enum PluginHostErrorCode
{
    InvalidRequest = 0,
    NotFound = 1,
    Conflict = 2,
    Incompatible = 3,
    Unavailable = 4,
}

public sealed class PluginHostException : Exception
{
    public PluginHostException(PluginHostErrorCode code, string message, Exception? inner = null)
        : base(message, inner) => Code = code;

    public PluginHostErrorCode Code { get; }
}
