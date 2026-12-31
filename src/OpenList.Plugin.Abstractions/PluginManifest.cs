using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenList.Plugin.Abstractions;

/// <summary>
/// 插件包根目录 <c>plugin.json</c> 的反序列化模型。字段名采用 camelCase。
/// 清单检查阶段只解析与校验，不执行入口代码。
/// </summary>
public sealed class PluginManifest
{
    /// <summary>稳定插件标识（升级不改变）。</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>发布版本（SemVer）。</summary>
    public string Version { get; set; } = string.Empty;

    /// <summary>可翻译的显示名称（按语言 key 映射，缺省取第一个值）。</summary>
    public Dictionary<string, string> DisplayName { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>可选描述。</summary>
    public Dictionary<string, string>? Description { get; set; }

    /// <summary>SDK 兼容范围，如 <c>&gt;=1.0.0 &lt;2.0.0</c>。</summary>
    public string SdkRange { get; set; } = string.Empty;

    /// <summary>目标框架，首期要求 <c>net10.0</c>。</summary>
    public string TargetFramework { get; set; } = string.Empty;

    /// <summary>支持的原生运行时；空或包含 <c>any</c> 表示不限。</summary>
    public List<string>? RuntimeIds { get; set; }

    /// <summary>入口程序集（相对包根的文件名）。</summary>
    public string EntryAssembly { get; set; } = string.Empty;

    /// <summary>入口类型全名。</summary>
    public string EntryType { get; set; } = string.Empty;

    /// <summary>能力列表；一个包可声明多项能力。</summary>
    public List<PluginCapabilityManifest> Capabilities { get; set; } = [];

    /// <summary>旧驱动名 / 来源别名的官方迁移映射；第三方包不得声明。</summary>
    public List<string>? LegacyAliases { get; set; }

    /// <summary>插件声明的配置字段（用于宿主生成表单与脱敏）。</summary>
    public List<PluginSettingField>? Settings { get; set; }

    /// <summary>取默认显示名：优先 en-US / zh-CN，否则第一个值，最后退回 id。</summary>
    public string ResolveDisplayName(string? language = null)
    {
        if (language is not null && DisplayName.TryGetValue(language, out var exact) && !string.IsNullOrWhiteSpace(exact))
            return exact;
        if (DisplayName.TryGetValue("zh-CN", out var zh) && !string.IsNullOrWhiteSpace(zh)) return zh;
        if (DisplayName.TryGetValue("en-US", out var en) && !string.IsNullOrWhiteSpace(en)) return en;
        return DisplayName.Values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? Id;
    }
}

/// <summary>清单中的单项能力声明。</summary>
public sealed class PluginCapabilityManifest
{
    /// <summary>能力类型：storage / scraper（首期），其余为保留类型。</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>提供方 ID，在同一能力类型内全局唯一。</summary>
    public string ProviderId { get; set; } = string.Empty;

    /// <summary>能力契约版本，如 <c>1.0</c>。</summary>
    public string ContractVersion { get; set; } = string.Empty;

    /// <summary>该能力的配置模式版本（用于升级时判断配置是否需要迁移）。</summary>
    public int ConfigSchemaVersion { get; set; } = 1;
}

/// <summary>以 camelCase 字符串序列化枚举（API 输出用）。</summary>
public sealed class CamelCaseEnumConverter<T> : JsonStringEnumConverter<T> where T : struct, Enum
{
    public CamelCaseEnumConverter() : base(JsonNamingPolicy.CamelCase) { }
}

/// <summary>配置字段类型。</summary>
[JsonConverter(typeof(CamelCaseEnumConverter<PluginSettingKind>))]
public enum PluginSettingKind
{
    String = 0,
    Number = 1,
    Boolean = 2,
    Select = 3,
    Secret = 4,
    Path = 5,
}

/// <summary>插件声明的一项配置字段描述。</summary>
public sealed class PluginSettingField
{
    /// <summary>字段键（实例配置里保存的 key）。</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>字段类型。</summary>
    public PluginSettingKind Kind { get; set; } = PluginSettingKind.String;

    /// <summary>是否必填。</summary>
    public bool Required { get; set; }

    /// <summary>是否敏感字段（只写；读取时脱敏，空值表示未改动）。</summary>
    public bool Sensitive { get; set; }

    /// <summary>修改该字段是否要求重启服务（默认 true）。</summary>
    public bool RestartRequired { get; set; } = true;

    /// <summary>可翻译标签。</summary>
    public Dictionary<string, string> Label { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>可翻译说明。</summary>
    public Dictionary<string, string>? Help { get; set; }

    /// <summary>Select 类型的可选值。</summary>
    public List<PluginSettingOption>? Options { get; set; }

    /// <summary>Number 类型的最小值。</summary>
    public double? Min { get; set; }

    /// <summary>Number 类型的最大值。</summary>
    public double? Max { get; set; }

    /// <summary>字符串最大长度。</summary>
    public int? MaxLength { get; set; }

    /// <summary>取本地化文本。</summary>
    public string ResolveText(Dictionary<string, string> texts, string? language)
    {
        if (language is not null && texts.TryGetValue(language, out var exact) && !string.IsNullOrWhiteSpace(exact))
            return exact;
        if (texts.TryGetValue("zh-CN", out var zh) && !string.IsNullOrWhiteSpace(zh)) return zh;
        if (texts.TryGetValue("en-US", out var en) && !string.IsNullOrWhiteSpace(en)) return en;
        return texts.Values.FirstOrDefault() ?? Key;
    }
}

/// <summary>Select 字段的一个选项。</summary>
public sealed class PluginSettingOption
{
    public string Value { get; set; } = string.Empty;
    public Dictionary<string, string> Label { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
