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
    public Dictionary<string, PluginReceiptRecord> LifecycleReceipts { get; set; } = new(StringComparer.Ordinal);
    public PluginPendingInstall? PendingInstall { get; set; }
    public HashSet<string> PendingRemovals { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string,PluginLegacyDeletionMigration> LegacyDeletionMigrations { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>插件状态文件读写（带进程内互斥与原子替换）。</summary>
public sealed partial class PluginStateStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> Locks = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly object _sync;
    private readonly string _path;
    private readonly PluginHostOptions _options;

    public PluginStateStore(PluginHostOptions options)
    {
        _options=options;
        options.RequirePrototypeStateAccess();
        Directory.CreateDirectory(options.DataDirectory);
        _path = Path.GetFullPath(Path.Combine(options.DataDirectory, "plugins-state.json"));
        _sync = Locks.GetOrAdd(_path,_ => new object());
    }

    public string FilePath => _path;

    public PluginStateDocument Load()
    {
        lock(_sync)
        {
            using var diskGate=EnterDiskGate();
            return ReadUnlocked();
        }
    }

    public void Save(PluginStateDocument document)
    {
        lock(_sync)
        {
            using var diskGate=EnterDiskGate();
            WriteUnlocked(document);
        }
    }

    /// <summary>在锁内修改并原子保存状态文档，返回修改后的副本。</summary>
    public PluginStateDocument Mutate(Action<PluginStateDocument> mutate)
    {
        lock(_sync)
        {
            using var diskGate=EnterDiskGate();
            var doc = ReadUnlocked();
            if(doc.PendingInstall is not null) throw new PluginHostException(PluginHostErrorCode.Unavailable,"Pending package commit requires recovery.");
            mutate(doc);
            foreach (var entry in doc.Plugins.Values) entry.UpdatedAt = DateTimeOffset.UtcNow;
            WriteUnlocked(doc);
            return doc;
        }
    }

    private static bool ValidReceipt(string key,PluginReceiptRecord? record) =>
        record is not null && key==record.RequestId && !string.IsNullOrWhiteSpace(key) &&
        !string.IsNullOrEmpty(record.Fingerprint) && !string.IsNullOrEmpty(record.ResultJson);

    internal string? TryReplay(string requestId,string fingerprint)
    {
        lock(_sync)
        {
            using var diskGate=EnterDiskGate();
            var doc=ReadUnlocked();
            if(!doc.LifecycleReceipts.TryGetValue(requestId,out var receipt)) return null;
            if(receipt.Fingerprint!=fingerprint) throw new PluginHostException(PluginHostErrorCode.Conflict,"Request identifier was already used.");
            return receipt.ResultJson;
        }
    }
    internal static void AddReceipt(PluginStateDocument doc,PluginReceiptRecord? receipt)
    {
        if(receipt is null)return;
        if(!ValidReceipt(receipt.RequestId,receipt) || doc.LifecycleReceipts.ContainsKey(receipt.RequestId))
            throw new PluginHostException(PluginHostErrorCode.Conflict,"Lifecycle receipt conflicts.");
        if(doc.LifecycleReceipts.Count>=50_000)
            throw new PluginHostException(PluginHostErrorCode.Unavailable,"Lifecycle receipt retention reached capacity.");
        doc.LifecycleReceipts.Add(receipt.RequestId,receipt);
    }
    private FileStream EnterDiskGate()
    {
        _options.RequirePrototypeStateAccess();
        var path=_path+".lock";
        for(var i=0;i<100;i++)
        {
            try
            {
                if(File.Exists(path) && (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)
                    throw new PluginHostException(PluginHostErrorCode.Unavailable,"Plugin state lock is unsafe.");
                return new FileStream(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            }
            catch(IOException) when(i<99){Thread.Sleep(20);}
            catch(IOException){break;}
            catch(UnauthorizedAccessException){break;}
        }
        throw new PluginHostException(PluginHostErrorCode.Unavailable,"Plugin state ledger is locked.");
    }
    private PluginStateDocument ReadUnlocked()
    {
        try
        {
            if (!File.Exists(_path)) return new PluginStateDocument();
            var json = File.ReadAllText(_path);
            var doc = JsonSerializer.Deserialize<PluginStateDocument>(json, Json);
            if (doc?.Plugins is null || doc.SchemaVersion != 1 || doc.Plugins.Any(kv =>
                !PluginManifestValidator.IsValidPluginId(kv.Key) || kv.Value is null ||
                new[] { kv.Value.DesiredVersion, kv.Value.ActiveVersion, kv.Value.PendingVersion, kv.Value.PreviousVersion }
                    .Any(v => v is not null && !PluginSemVer.TryParse(v, out _))))
                throw new JsonException("Invalid plugin state.");
            doc.Plugins = new Dictionary<string, PluginStateEntry>(doc.Plugins, StringComparer.OrdinalIgnoreCase);
            if(doc.LifecycleReceipts is null || doc.PendingRemovals is null || doc.LifecycleReceipts.Count > 50_000 || doc.LifecycleReceipts.Any(kv=>!ValidReceipt(kv.Key,kv.Value)) || doc.PendingRemovals.Any(id=>!PluginManifestValidator.IsValidPluginId(id))) throw new JsonException();
            doc.LifecycleReceipts=new Dictionary<string,PluginReceiptRecord>(doc.LifecycleReceipts,StringComparer.Ordinal);
            doc.PendingRemovals=new HashSet<string>(doc.PendingRemovals,StringComparer.OrdinalIgnoreCase);
            if(doc.LegacyDeletionMigrations is null || doc.LegacyDeletionMigrations.Count>1000 || doc.LegacyDeletionMigrations.Any(kv=>kv.Key.Length!=64 || !kv.Key.All(char.IsAsciiHexDigit) || kv.Value is null || kv.Value.EligiblePlugins is null || kv.Value.EligiblePlugins.Any(id=>!PluginManifestValidator.IsValidPluginId(id)) || kv.Value.RejectedLines<0 || kv.Value.ActiveLines<0))throw new JsonException();
            return doc;
        }
        catch (Exception ex) when (ex is JsonException or IOException or ArgumentException or UnauthorizedAccessException)
        {
            // A corrupt state cannot be treated as first launch: that would
            // revive disabled preinstalled packages and permit destructive changes.
            throw new PluginHostException(PluginHostErrorCode.Unavailable, "插件状态记录不可读取；原文件保留，请先修复。");
        }
    }

    private void WriteUnlocked(PluginStateDocument document)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        { var bytes=JsonSerializer.SerializeToUtf8Bytes(document,Json); stream.Write(bytes); stream.Flush(true); }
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
    private readonly PluginStateStore _stateStore;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> Locks = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly object _sync;
    private readonly string _path;

    public PluginReceiptStore(PluginHostOptions options)
    {
        if (options.RequirePrototypeRootFence || options.PrototypeRootFence is not null)
            throw new PluginHostException(PluginHostErrorCode.Unavailable,
                "Prototype root lease does not authorize receipt replay.");
        Directory.CreateDirectory(options.DataDirectory);
        _path = Path.GetFullPath(Path.Combine(options.DataDirectory, "receipts.json"));
        _sync = Locks.GetOrAdd(_path,_ => new object());
        _stateStore = new PluginStateStore(options);
    }

    /// <summary>
    /// 若同一 requestId 已有回执：内容指纹一致返回原结果文本；不一致抛冲突。
    /// 不存在返回 null。
    /// </summary>
    public string? TryReplay(string requestId, string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(requestId)) return null;
        var stateReceipt = _stateStore.TryReplay(requestId,fingerprint);
        if(stateReceipt is not null) return stateReceipt;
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
            var records = JsonSerializer.Deserialize<Dictionary<string, PluginReceiptRecord>>(json, Json);
            if (records is null || records.Any(kv => kv.Value is null || kv.Key != kv.Value.RequestId ||
                string.IsNullOrEmpty(kv.Value.Fingerprint) || string.IsNullOrEmpty(kv.Value.ResultJson)))
                throw new JsonException("Invalid receipts.");
            return new Dictionary<string, PluginReceiptRecord>(records, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is JsonException or IOException or ArgumentException or UnauthorizedAccessException)
        {
            throw new PluginHostException(PluginHostErrorCode.Unavailable, "插件操作回执不可读取；原文件保留，请先修复。");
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
    public static List<string> Process(PluginHostOptions options, PluginStateDocument state)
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
                // Only a single package-ID directory recorded by the uninstaller
                // is eligible. A reinstalled/active plugin must never be deleted.
                var segments = relative.Replace('\\', '/').Split('/');
                if (segments.Length != 2 || segments[0] != "packages" ||
                    !PluginManifestValidator.IsValidPluginId(segments[1]))
                {
                    remaining.Add(relative);
                    continue;
                }
                if (state.Plugins.ContainsKey(segments[1])) continue;
                var full = Path.GetFullPath(Path.Combine(options.DataDirectory, relative));
                if (!full.StartsWith(prefix, StringComparison.Ordinal) ||
                    Directory.Exists(packagesRoot) && (File.GetAttributes(packagesRoot) & FileAttributes.ReparsePoint) != 0 ||
                    Directory.Exists(full) && (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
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
