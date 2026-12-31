using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenList.Plugin.Hosting;

/// <summary>单个插件的持久启停与版本状态。</summary>
public sealed class PluginStateEntry
{
    /// <summary>是否启用（停用后保留挂载配置、作品、关联与设置，重启生效）。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>期望运行的版本；下次启动按此版本加载。</summary>
    public string? DesiredVersion { get; set; }

    /// <summary>上一次成功加载的版本（仅记录，不作为运行依据）。</summary>
    public string? ActiveVersion { get; set; }

    /// <summary>待生效版本；与 ActiveVersion 不一致时界面显示「待重启」。</summary>
    public string? PendingVersion { get; set; }

    /// <summary>可回退的上一版本。</summary>
    public string? PreviousVersion { get; set; }

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>插件状态文档（<c>plugins-state.json</c>），位于持久数据目录。</summary>
public sealed class PluginStateDocument
{
    public int SchemaVersion { get; set; } = 1;

    public Dictionary<string, PluginStateEntry> Plugins { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>插件状态文件读写（带进程内互斥与原子替换）。</summary>
public sealed class PluginStateStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly object _sync = new();
    private readonly string _path;

    public PluginStateStore(PluginHostOptions options)
    {
        Directory.CreateDirectory(options.DataDirectory);
        _path = Path.Combine(options.DataDirectory, "plugins-state.json");
    }

    public string FilePath => _path;

    public PluginStateDocument Load()
    {
        lock (_sync)
        {
            return ReadUnlocked();
        }
    }

    public void Save(PluginStateDocument document)
    {
        lock (_sync)
        {
            WriteUnlocked(document);
        }
    }

    /// <summary>在锁内修改并原子保存状态文档，返回修改后的副本。</summary>
    public PluginStateDocument Mutate(Action<PluginStateDocument> mutate)
    {
        lock (_sync)
        {
            var doc = ReadUnlocked();
            mutate(doc);
            foreach (var entry in doc.Plugins.Values) entry.UpdatedAt = DateTimeOffset.UtcNow;
            WriteUnlocked(doc);
            return doc;
        }
    }

    private PluginStateDocument ReadUnlocked()
    {
        try
        {
            if (!File.Exists(_path)) return new PluginStateDocument();
            var json = File.ReadAllText(_path);
            var doc = JsonSerializer.Deserialize<PluginStateDocument>(json, Json) ?? new PluginStateDocument();
            doc.Plugins = new Dictionary<string, PluginStateEntry>(doc.Plugins, StringComparer.OrdinalIgnoreCase);
            return doc;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            // 状态文件损坏时保留原文件副本，按空状态启动，避免把插件全部误加载或阻塞启动。
            try
            {
                if (File.Exists(_path))
                    File.Copy(_path, _path + ".corrupt-" + DateTimeOffset.UtcNow.ToUnixTimeSeconds(), overwrite: true);
            }
            catch
            {
                // 备份失败不影响启动。
            }
            return new PluginStateDocument();
        }
    }

    private void WriteUnlocked(PluginStateDocument document)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(temp, JsonSerializer.Serialize(document, Json));
        File.Move(temp, _path, overwrite: true);
    }
}

/// <summary>请求回执：相同 requestId + 相同操作内容返回第一次结果，内容不同则冲突。</summary>
public sealed class PluginReceiptRecord
{
    public string RequestId { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string Fingerprint { get; set; } = string.Empty;
    public string ResultJson { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>持久化的插件操作回执表（<c>receipts.json</c>）。</summary>
public sealed class PluginReceiptStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private const int MaxReceipts = 500;
    private readonly object _sync = new();
    private readonly string _path;

    public PluginReceiptStore(PluginHostOptions options)
    {
        Directory.CreateDirectory(options.DataDirectory);
        _path = Path.Combine(options.DataDirectory, "receipts.json");
    }

    /// <summary>
    /// 若同一 requestId 已有回执：内容指纹一致返回原结果文本；不一致抛冲突。
    /// 不存在返回 null。
    /// </summary>
    public string? TryReplay(string requestId, string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(requestId)) return null;
        lock (_sync)
        {
            var all = ReadUnlocked();
            if (!all.TryGetValue(requestId, out var record)) return null;
            if (!string.Equals(record.Fingerprint, fingerprint, StringComparison.Ordinal))
                throw new PluginHostException(PluginHostErrorCode.Conflict, "requestId 已用于不同内容的操作。");
            return record.ResultJson;
        }
    }

    public void Record(string requestId, string action, string fingerprint, string resultJson)
    {
        if (string.IsNullOrWhiteSpace(requestId)) return;
        lock (_sync)
        {
            var all = ReadUnlocked();
            all[requestId] = new PluginReceiptRecord
            {
                RequestId = requestId,
                Action = action,
                Fingerprint = fingerprint,
                ResultJson = resultJson,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            if (all.Count > MaxReceipts)
            {
                foreach (var stale in all.Values.OrderBy(r => r.CreatedAt).Take(all.Count - MaxReceipts).ToList())
                    all.Remove(stale.RequestId);
            }
            WriteUnlocked(all);
        }
    }

    private Dictionary<string, PluginReceiptRecord> ReadUnlocked()
    {
        try
        {
            if (!File.Exists(_path)) return new Dictionary<string, PluginReceiptRecord>(StringComparer.Ordinal);
            var json = File.ReadAllText(_path);
            return JsonSerializer.Deserialize<Dictionary<string, PluginReceiptRecord>>(json, Json)
                   ?? new Dictionary<string, PluginReceiptRecord>(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new Dictionary<string, PluginReceiptRecord>(StringComparer.Ordinal);
        }
    }

    private void WriteUnlocked(Dictionary<string, PluginReceiptRecord> all)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(temp, JsonSerializer.Serialize(all, Json));
        File.Move(temp, _path, overwrite: true);
    }
}


/// <summary>卸载后因文件占用无法立即删除的包目录，登记到持久队列，下次启动时重试。</summary>
public static class PluginPendingDeletions
{
    private const string FileName = "pending-deletions.txt";

    public static string FilePath(PluginHostOptions options) => Path.Combine(options.DataDirectory, FileName);

    public static void Enqueue(string dataDirectory, string directory)
    {
        try
        {
            Directory.CreateDirectory(dataDirectory);
            var path = FilePath(new PluginHostOptions { DataDirectory = dataDirectory });
            var relative = Path.GetRelativePath(dataDirectory, directory);
            var lines = File.Exists(path) ? File.ReadAllLines(path).ToList() : [];
            if (!lines.Contains(relative, StringComparer.OrdinalIgnoreCase))
            {
                lines.Add(relative);
                File.WriteAllLines(path, lines);
            }
        }
        catch (IOException)
        {
            // 登记失败不致命：残留目录不会因为状态里没有记录而被加载。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>启动时重试删除。只删除数据目录 packages 子目录下的路径，防止路径越界。</summary>
    public static List<string> Process(PluginHostOptions options)
    {
        var path = FilePath(options);
        var remaining = new List<string>();
        if (!File.Exists(path)) return remaining;
        try
        {
            var packagesRoot = Path.GetFullPath(Path.Combine(options.DataDirectory, "packages"));
            var prefix = packagesRoot.EndsWith(Path.DirectorySeparatorChar)
                ? packagesRoot
                : packagesRoot + Path.DirectorySeparatorChar;
            foreach (var relative in File.ReadAllLines(path).Where(l => !string.IsNullOrWhiteSpace(l)))
            {
                var full = Path.GetFullPath(Path.Combine(options.DataDirectory, relative));
                if (!full.StartsWith(prefix, StringComparison.Ordinal))
                {
                    remaining.Add(relative);
                    continue;
                }
                try
                {
                    if (Directory.Exists(full)) Directory.Delete(full, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    remaining.Add(relative);
                }
            }
            if (remaining.Count == 0) File.Delete(path);
            else File.WriteAllLines(path, remaining);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 清理失败不影响启动。
        }
        return remaining;
    }
}
