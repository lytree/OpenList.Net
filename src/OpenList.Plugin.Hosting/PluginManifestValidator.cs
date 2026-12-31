using System.Text.RegularExpressions;
using OpenList.Plugin.Abstractions;

namespace OpenList.Plugin.Hosting;

/// <summary>清单结构校验与兼容性对照（清单检查阶段不执行入口代码）。</summary>
public static partial class PluginManifestValidator
{
    private static readonly HashSet<string> ReservedCapabilities =
        new(PluginSdk.ReservedCapabilities, StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{2,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdRegex();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{1,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex ProviderRegex();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex SettingKeyRegex();

    /// <summary>校验清单结构与字段合法性（不含包内文件存在性与宿主运行时对照）。</summary>
    public static List<PluginIssue> ValidateStructure(PluginManifest? manifest)
    {
        var issues = new List<PluginIssue>();
        if (manifest is null)
        {
            issues.Add(new PluginIssue("manifest.invalid", "plugin.json 无法解析或为空对象。"));
            return issues;
        }

        if (!IsValidPluginId(manifest.Id))
            issues.Add(new PluginIssue("manifest.id", "id 必须为 3–64 位小写字母、数字或 . _ -，且以字母或数字开头。"));
        if (!PluginSemVer.TryParse(manifest.Version, out _))
            issues.Add(new PluginIssue("manifest.version", "version 必须是合法的 SemVer（如 1.0.0）。"));

        if (manifest.DisplayName is null || manifest.DisplayName.Count == 0 || manifest.DisplayName.Values.All(string.IsNullOrWhiteSpace))
            issues.Add(new PluginIssue("manifest.displayName", "displayName 至少需要一个语言的名称。"));
        else if (manifest.DisplayName.Keys.Any(k => string.IsNullOrWhiteSpace(k)))
            issues.Add(new PluginIssue("manifest.displayName", "displayName 的语言键不能为空。"));

        if (string.IsNullOrWhiteSpace(manifest.SdkRange) || !PluginSdkRange.TryParse(manifest.SdkRange, out _))
            issues.Add(new PluginIssue("manifest.sdkRange", "sdkRange 缺失或格式无法识别（示例：>=1.0.0 <2.0.0）。"));

        if (!string.Equals(manifest.TargetFramework, "net10.0", StringComparison.OrdinalIgnoreCase))
            issues.Add(new PluginIssue("manifest.targetFramework", "targetFramework 必须为 net10.0。"));

        if (manifest.RuntimeIds is { Count: > 0 } &&
            manifest.RuntimeIds.Any(r => string.IsNullOrWhiteSpace(r) || r.Any(c => !(char.IsLetterOrDigit(c) || c is '-' or '_'))))
        {
            // 运行时标识形如 win-x64 / linux-x64 / osx-arm64；any 表示不限。
            issues.Add(new PluginIssue("manifest.runtimeIds", "runtimeIds 含无法识别的运行时标识。"));
        }

        if (!IsSafeRelativePath(manifest.EntryAssembly) ||
            !manifest.EntryAssembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            issues.Add(new PluginIssue("manifest.entryAssembly", "entryAssembly 必须是包内相对路径的 .dll 文件。"));
        }

        if (string.IsNullOrWhiteSpace(manifest.EntryType) || manifest.EntryType.Contains(' ') ||
            manifest.EntryType.Contains(','))
        {
            issues.Add(new PluginIssue("manifest.entryType", "entryType 必须是入口类型全名（不含程序集限定）。"));
        }

        if (manifest.Capabilities is null || manifest.Capabilities.Count == 0)
        {
            issues.Add(new PluginIssue("manifest.capabilities", "至少需要声明一项能力。"));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cap in manifest.Capabilities ?? [])
        {
            if (cap is null) { issues.Add(new PluginIssue("capability.invalid", "能力不能为 null。")); continue; }
            var type = (cap.Type ?? string.Empty).Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(type) || cap.Type is null || cap.Type != cap.Type.Trim())
                issues.Add(new PluginIssue("capability.type", "能力 type 缺失或含前后空白。"));
            else if (ReservedCapabilities.Contains(type))
                issues.Add(new PluginIssue("capability.notReleased", $"能力类型 '{type}' 在首期 SDK 中尚未发布契约。"));
            else if (PluginHostOptions.SupportedContractVersion(type) is null)
                issues.Add(new PluginIssue("capability.unknown", $"未知能力类型 '{type}'。"));

            if (string.IsNullOrWhiteSpace(cap.ProviderId) || !ProviderRegex().IsMatch(cap.ProviderId))
                issues.Add(new PluginIssue("capability.providerId", $"能力 '{type}' 的 providerId 不合法。"));
            if (string.IsNullOrWhiteSpace(cap.ContractVersion))
                issues.Add(new PluginIssue("capability.contractVersion", $"能力 '{type}' 缺少 contractVersion。"));
            if (cap.ConfigSchemaVersion < 1)
                issues.Add(new PluginIssue("capability.configSchemaVersion", $"能力 '{type}' 的 configSchemaVersion 必须 >= 1。"));

            if (!string.IsNullOrWhiteSpace(cap.ProviderId) && !seen.Add($"{type}:{cap.ProviderId}"))
                issues.Add(new PluginIssue("capability.duplicate", $"能力 '{type}/{cap.ProviderId}' 在清单中重复声明。"));
        }

        if (manifest.LegacyAliases is { Count: > 0 } aliases)
        {
            foreach (var alias in aliases)
            {
                if (string.IsNullOrWhiteSpace(alias) || alias.Length > 64)
                    issues.Add(new PluginIssue("manifest.legacyAliases", "legacyAliases 含空值或超长名称。"));
            }
            if (aliases.Count != aliases.Distinct(StringComparer.OrdinalIgnoreCase).Count())
                issues.Add(new PluginIssue("manifest.legacyAliases", "legacyAliases 含重复项。"));
        }

        if (manifest.Settings is { Count: > 0 } settings)
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in settings)
            {
                if (field is null) { issues.Add(new PluginIssue("settings.field", "配置字段不能为 null。")); continue; }
                if (string.IsNullOrWhiteSpace(field.Key) || !SettingKeyRegex().IsMatch(field.Key))
                    issues.Add(new PluginIssue("settings.key", $"配置字段 key '{field.Key}' 不合法。"));
                else if (!keys.Add(field.Key))
                    issues.Add(new PluginIssue("settings.duplicate", $"配置字段 '{field.Key}' 重复。"));
                if (!Enum.IsDefined(field.Kind) || field.Label is null)
                    issues.Add(new PluginIssue("settings.field", $"配置字段 '{field.Key}' 的类型或标签不合法。"));
                if (field.Kind == PluginSettingKind.Select && (field.Options is null || field.Options.Count == 0))
                    issues.Add(new PluginIssue("settings.select", $"Select 字段 '{field.Key}' 必须声明 options。"));
                if (field.Options is { Count: > 0 } && field.Options.Any(o => o is null || string.IsNullOrWhiteSpace(o.Value) || o.Label is null))
                    issues.Add(new PluginIssue("settings.select", $"字段 '{field.Key}' 的 option value 不能为空。"));
                if (field.Min.HasValue && field.Max.HasValue && field.Min > field.Max)
                    issues.Add(new PluginIssue("settings.range", $"字段 '{field.Key}' 的 min 大于 max。"));
                if (field.MaxLength is <= 0)
                    issues.Add(new PluginIssue("settings.maxLength", $"字段 '{field.Key}' 的 maxLength 必须为正数。"));
            }
        }

        return issues;
    }

    /// <summary>对照宿主版本、目标框架、原生运行时与保留标识。返回不兼容 / 冲突问题。</summary>
    public static List<PluginIssue> ValidateCompatibility(PluginManifest manifest, PluginHostOptions options, bool preinstalled = false)
    {
        var issues = new List<PluginIssue>();
        // An uploaded manifest cannot assert its own trust. The host-controlled
        // preinstall location, not an ID claimed by an external package, grants
        // the official migration privileges.
        var official = preinstalled;
        if (!preinstalled && (manifest.Id?.StartsWith("official.", StringComparison.OrdinalIgnoreCase) == true ||
            options.OfficialPluginIds.Contains(manifest.Id ?? string.Empty)))
            issues.Add(new PluginIssue("compat.officialId", "官方插件 ID 保留给预装包；外部上传不可使用。"));

        if (PluginSemVer.TryParse(options.SdkVersion, out var hostVersion) &&
            PluginSdkRange.TryParse(manifest.SdkRange, out var range) &&
            !range.IsSatisfiedBy(hostVersion))
        {
            issues.Add(new PluginIssue("compat.sdk", $"插件要求 SDK {manifest.SdkRange}，当前宿主为 {options.SdkVersion}。"));
        }

        if (!string.Equals(manifest.TargetFramework, options.TargetFramework, StringComparison.OrdinalIgnoreCase))
        {
            issues.Add(new PluginIssue("compat.tfm", $"插件目标框架 {manifest.TargetFramework} 与宿主 {options.TargetFramework} 不一致。"));
        }

        if (manifest.RuntimeIds is { Count: > 0 } rids &&
            !rids.Any(r => r.Equals("any", StringComparison.OrdinalIgnoreCase) ||
                           r.Equals(options.RuntimeIdentifier, StringComparison.OrdinalIgnoreCase)))
        {
            issues.Add(new PluginIssue("compat.rid", $"插件不支持当前运行时 {options.RuntimeIdentifier}。"));
        }

        foreach (var cap in manifest.Capabilities ?? [])
        {
            if (cap is null) { issues.Add(new PluginIssue("capability.invalid", "能力不能为 null。")); continue; }
            var type = (cap.Type ?? string.Empty).Trim().ToLowerInvariant();
            var supported = PluginHostOptions.SupportedContractVersion(type);
            if (supported is not null && !string.IsNullOrWhiteSpace(cap.ContractVersion) &&
                !string.Equals(cap.ContractVersion, supported, StringComparison.Ordinal))
            {
                issues.Add(new PluginIssue("compat.contract", $"能力 '{type}' 要求契约版本 {cap.ContractVersion}，宿主支持 {supported}。"));
            }
        }

        if (manifest.LegacyAliases is { Count: > 0 } aliases)
        {
            if (!official)
            {
                issues.Add(new PluginIssue("compat.alias", "第三方插件不能声明 legacyAliases（旧驱动名与来源别名由宿主保留）。"));
            }
            else
            {
                foreach (var alias in aliases)
                {
                    if (!options.ReservedProviderIds.Contains(alias))
                        issues.Add(new PluginIssue("compat.alias", $"官方迁移别名 '{alias}' 不在宿主保留清单中。"));
                }
            }
        }

        if (!official)
        {
            foreach (var cap in manifest.Capabilities ?? [])
            {
                if (cap is not null && options.ReservedProviderIds.Contains(cap.ProviderId ?? string.Empty))
                {
                    issues.Add(new PluginIssue("compat.reserved",
                        $"providerId '{cap.ProviderId}' 已被宿主现有来源占用，第三方插件不能覆盖。"));
                }
            }
        }

        return issues;
    }

    internal static bool IsValidPluginId(string? id) =>
        id is not null && IdRegex().IsMatch(id) && PluginPackageInspector.IsSafePathComponent(id);

    internal static bool IsSafeRelativePath(string? path) =>
        path is not null && PluginPackageInspector.TryNormalizeEntryName(path, false, out _);
}
