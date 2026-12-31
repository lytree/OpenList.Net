using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenList.Plugin.Abstractions;

namespace OpenList.Plugin.Hosting;

/// <summary>实例配置的持久快照（含敏感值，仅供宿主内部使用，不得直接返回给界面）。</summary>
public sealed class PluginSettingsSnapshot
{
    public long Revision { get; init; }
    public IReadOnlyDictionary<string, string?> Values { get; init; } =
        new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>配置表单中的一项字段（敏感字段只返回是否已设置，不返回值）。</summary>
public sealed class PluginSettingFieldView
{
    public string Key { get; init; } = string.Empty;
    public string Kind { get; init; } = "string";
    public bool Required { get; init; }
    public bool Sensitive { get; init; }
    public bool RestartRequired { get; init; }
    public string Label { get; init; } = string.Empty;
    public string? Help { get; init; }
    public string? Value { get; init; }
    public bool HasValue { get; init; }
    public List<PluginSettingOption>? Options { get; init; }
    public double? Min { get; init; }
    public double? Max { get; init; }
    public int? MaxLength { get; init; }
}

/// <summary>插件实例配置表单。</summary>
public sealed class PluginSettingsForm
{
    public string PluginId { get; init; } = string.Empty;
    public string InstanceId { get; init; } = string.Empty;
    public long Revision { get; init; }
    public IReadOnlyList<PluginSettingFieldView> Fields { get; init; } = [];
}

/// <summary>保存配置的结果。</summary>
public sealed class PluginSettingsSaveResult
{
    public bool RequiresRestart { get; init; }
    public PluginSettingsForm Form { get; init; } = new();
}

/// <summary>
/// 插件实例配置存储：<c>&lt;dataDir&gt;/settings/&lt;pluginId&gt;/&lt;instanceId&gt;.json</c>。
/// 插件级通用选项与账号 / 挂载实例凭据分开保存，撤销或停用插件不会删除配置。
/// 敏感字段只写：读取时脱敏，提交空值表示未改动。
/// </summary>
public sealed class PluginSettingsStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private static readonly Regex InstanceRegex = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.Compiled);

    private sealed class StoredSettings
    {
        public long Revision { get; set; }
        public Dictionary<string, string?> Values { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _root;

    public PluginSettingsStore(PluginHostOptions options)
    {
        _root = Path.Combine(options.DataDirectory, "settings");
    }

    public static string NormalizeInstanceId(string? instanceId)
        => string.IsNullOrWhiteSpace(instanceId) ? "default" : instanceId.Trim();

    public async Task<PluginSettingsSnapshot> ReadAsync(string pluginId, string? instanceId, CancellationToken ct = default)
    {
        var file = GetPath(pluginId, NormalizeInstanceId(instanceId));
        await _gate.WaitAsync(ct);
        try
        {
            var stored = ReadUnlocked(file);
            return new PluginSettingsSnapshot
            {
                Revision = stored.Revision,
                Values = new Dictionary<string, string?>(stored.Values, StringComparer.OrdinalIgnoreCase),
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>读取含敏感值的原始配置（仅宿主调用插件时使用）。</summary>
    public IReadOnlyDictionary<string, string?> GetRawValues(string pluginId, string? instanceId)
    {
        var file = GetPath(pluginId, NormalizeInstanceId(instanceId));
        _gate.Wait();
        try
        {
            return new Dictionary<string, string?>(ReadUnlocked(file).Values, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            _gate.Release();
        }
    }

    public PluginSettingsSnapshot GetSnapshot(string pluginId, string? instanceId)
    {
        var file = GetPath(pluginId, NormalizeInstanceId(instanceId));
        _gate.Wait();
        try
        {
            var stored = ReadUnlocked(file);
            return new PluginSettingsSnapshot
            {
                Revision = stored.Revision,
                Values = new Dictionary<string, string?>(stored.Values, StringComparer.OrdinalIgnoreCase),
            };
        }
        finally { _gate.Release(); }
    }

    public long GetRevision(string pluginId, string? instanceId)
    {
        var file = GetPath(pluginId, NormalizeInstanceId(instanceId));
        _gate.Wait();
        try
        {
            return ReadUnlocked(file).Revision;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>生成脱敏后的配置表单。</summary>
    public async Task<PluginSettingsForm> GetFormAsync(
        string pluginId, string? instanceId, PluginManifest manifest, string? language = null, CancellationToken ct = default)
    {
        var snapshot = await ReadAsync(pluginId, instanceId, ct);
        return BuildForm(pluginId, NormalizeInstanceId(instanceId), snapshot.Revision, manifest, snapshot.Values, language);
    }

    /// <summary>按配置模式与实例归属校验并保存配置；返回是否需重启。</summary>
    public async Task<PluginSettingsSaveResult> SaveAsync(
        string pluginId,
        string? instanceId,
        PluginManifest manifest,
        IReadOnlyDictionary<string, JsonElement> values,
        long expectedRevision,
        string? language = null,
        CancellationToken ct = default)
    {
        var normalizedInstance = NormalizeInstanceId(instanceId);
        if (!InstanceRegex.IsMatch(normalizedInstance) || !PluginPackageInspector.IsSafePathComponent(normalizedInstance))
            throw new PluginHostException(PluginHostErrorCode.InvalidRequest, "instanceId 不合法。");

        var fields = manifest.Settings ?? [];
        var byKey = fields.ToDictionary(f => f.Key, StringComparer.OrdinalIgnoreCase);

        await _gate.WaitAsync(ct);
        try
        {
            var file = GetPath(pluginId, normalizedInstance);
            var stored = ReadUnlocked(file);
            if (expectedRevision != stored.Revision)
                throw new PluginHostException(PluginHostErrorCode.Conflict, "配置已被修改，请刷新后重试。");

            foreach (var providedKey in values.Keys)
            {
                if (!byKey.ContainsKey(providedKey))
                    throw new PluginHostException(PluginHostErrorCode.InvalidRequest, $"未知配置字段 '{providedKey}'。");
            }

            var next = new Dictionary<string, string?>(stored.Values, StringComparer.OrdinalIgnoreCase);
            var restartRequired = false;

            foreach (var field in fields)
            {
                var sensitive = field.Sensitive || field.Kind == PluginSettingKind.Secret;
                var oldValue = stored.Values.TryGetValue(field.Key, out var existing) ? existing : null;
                var newValue = oldValue;

                if (values.TryGetValue(field.Key, out var element))
                {
                    if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                    {
                        if (!sensitive) newValue = null;
                    }
                    else
                    {
                        var text = ConvertElement(element, field);
                        // 敏感值只写：空字符串表示未改动。
                        if (sensitive && string.IsNullOrEmpty(text)) text = null;
                        if (!sensitive || text is not null) newValue = text;
                    }
                }

                if (!string.IsNullOrEmpty(newValue))
                {
                    if (newValue.Any(c => c == '\0'))
                        throw new PluginHostException(PluginHostErrorCode.InvalidRequest, $"字段 '{field.Key}' 含非法字符。");
                    ValidateValue(field, newValue);
                }
                else if (field.Required)
                {
                    throw new PluginHostException(PluginHostErrorCode.InvalidRequest, $"字段 '{field.Key}' 为必填项。");
                }

                if (!string.Equals(oldValue, newValue, StringComparison.Ordinal))
                {
                    if (field.RestartRequired) restartRequired = true;
                    if (newValue is null) next.Remove(field.Key);
                    else next[field.Key] = newValue;
                }
            }

            var changed = restartRequired || !ValuesEqual(stored.Values, next);
            if (changed)
            {
                stored.Values = next;
                stored.Revision++;
                WriteUnlocked(file, stored);
            }

            var snapshot = new PluginSettingsSnapshot { Revision = stored.Revision, Values = stored.Values };
            return new PluginSettingsSaveResult
            {
                RequiresRestart = restartRequired,
                Form = BuildForm(pluginId, normalizedInstance, stored.Revision, manifest, snapshot.Values, language),
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string? ConvertElement(JsonElement element, PluginSettingField field)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Number => element.GetRawText(),
            _ => throw new PluginHostException(PluginHostErrorCode.InvalidRequest, $"字段 '{field.Key}' 的值类型不支持。"),
        };
    }

    private static void ValidateValue(PluginSettingField field, string value)
    {
        switch (field.Kind)
        {
            case PluginSettingKind.String:
            case PluginSettingKind.Secret:
                if (field.MaxLength is { } max && value.Length > max)
                    throw new PluginHostException(PluginHostErrorCode.InvalidRequest, $"字段 '{field.Key}' 超过最大长度 {max}。");
                break;
            case PluginSettingKind.Path:
                if (field.MaxLength is { } pathMax && value.Length > pathMax)
                    throw new PluginHostException(PluginHostErrorCode.InvalidRequest, $"字段 '{field.Key}' 超过最大长度 {pathMax}。");
                if (value.Contains('\0'))
                    throw new PluginHostException(PluginHostErrorCode.InvalidRequest, $"字段 '{field.Key}' 含非法字符。");
                break;
            case PluginSettingKind.Number:
                if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ||
                    double.IsNaN(number) || double.IsInfinity(number))
                    throw new PluginHostException(PluginHostErrorCode.InvalidRequest, $"字段 '{field.Key}' 必须是数字。");
                if (field.Min.HasValue && number < field.Min.Value)
                    throw new PluginHostException(PluginHostErrorCode.InvalidRequest, $"字段 '{field.Key}' 不能小于 {field.Min}。");
                if (field.Max.HasValue && number > field.Max.Value)
                    throw new PluginHostException(PluginHostErrorCode.InvalidRequest, $"字段 '{field.Key}' 不能大于 {field.Max}。");
                break;
            case PluginSettingKind.Boolean:
                if (!bool.TryParse(value, out _))
                    throw new PluginHostException(PluginHostErrorCode.InvalidRequest, $"字段 '{field.Key}' 必须是布尔值。");
                break;
            case PluginSettingKind.Select:
                if (field.Options is null || field.Options.All(o => !string.Equals(o.Value, value, StringComparison.Ordinal)))
                    throw new PluginHostException(PluginHostErrorCode.InvalidRequest, $"字段 '{field.Key}' 不在可选值范围内。");
                break;
        }
    }

    private static bool ValuesEqual(Dictionary<string, string?> a, Dictionary<string, string?> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var (key, value) in a)
        {
            if (!b.TryGetValue(key, out var other) || !string.Equals(value, other, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static PluginSettingsForm BuildForm(
        string pluginId, string instanceId, long revision, PluginManifest manifest,
        IReadOnlyDictionary<string, string?> values, string? language)
    {
        var fields = new List<PluginSettingFieldView>();
        foreach (var field in manifest.Settings ?? [])
        {
            var sensitive = field.Sensitive || field.Kind == PluginSettingKind.Secret;
            var hasValue = values.TryGetValue(field.Key, out var raw) && !string.IsNullOrEmpty(raw);
            fields.Add(new PluginSettingFieldView
            {
                Key = field.Key,
                Kind = field.Kind.ToString().ToLowerInvariant(),
                Required = field.Required,
                Sensitive = sensitive,
                RestartRequired = field.RestartRequired,
                Label = field.ResolveText(field.Label, language),
                Help = field.Help is { Count: > 0 } ? field.ResolveText(field.Help, language) : null,
                Value = sensitive ? null : hasValue ? raw : null,
                HasValue = hasValue,
                Options = field.Options,
                Min = field.Min,
                Max = field.Max,
                MaxLength = field.MaxLength,
            });
        }
        return new PluginSettingsForm
        {
            PluginId = pluginId,
            InstanceId = instanceId,
            Revision = revision,
            Fields = fields,
        };
    }

    private string GetPath(string pluginId, string instanceId)
    {
        if (!PluginManifestValidator.IsValidPluginId(pluginId))
            throw new PluginHostException(PluginHostErrorCode.InvalidRequest, "pluginId 不合法。");
        if (!InstanceRegex.IsMatch(instanceId) || !PluginPackageInspector.IsSafePathComponent(instanceId))
            throw new PluginHostException(PluginHostErrorCode.InvalidRequest, "instanceId 不合法。");
        return Path.Combine(_root, pluginId, instanceId + ".json");
    }

    private static StoredSettings ReadUnlocked(string file)
    {
        try
        {
            if (!File.Exists(file)) return new StoredSettings();
            var json = File.ReadAllText(file);
            var stored = JsonSerializer.Deserialize<StoredSettings>(json, Json);
            if (stored?.Values is null || stored.Revision < 0)
                throw new JsonException("Invalid settings snapshot.");
            stored.Values = new Dictionary<string, string?>(stored.Values, StringComparer.OrdinalIgnoreCase);
            return stored;
        }
        catch (Exception ex) when (ex is JsonException or IOException or ArgumentException or UnauthorizedAccessException)
        {
            throw new PluginHostException(PluginHostErrorCode.Unavailable, "插件配置记录不可读取；原文件保留，请先修复。");
        }
    }

    private static void WriteUnlocked(string file, StoredSettings stored)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(temp, JsonSerializer.Serialize(stored, Json));
        File.Move(temp, file, overwrite: true);
    }
}
