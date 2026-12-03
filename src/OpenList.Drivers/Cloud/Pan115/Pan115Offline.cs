using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using OpenList.Core.Drivers;

namespace OpenList.Drivers.Cloud.Pan115;

/// <summary>
/// 115 云离线下载（移植自 Go <c>internal/offline_download/115</c> + <c>SheltonZhu/115driver</c>）。
/// <para>
/// 任务列表 / 删除走 <c>lixian.115.com</c> 的 lixian 接口；添加任务额外要求 m115 加密报文
/// （见 <see cref="M115Crypto"/>）。任务 id 使用 115 返回的 <c>info_hash</c>。
/// </para>
/// </summary>
public sealed partial class Pan115Driver : IOfflineDownloadDriver
{
    private const string OfflineAddUrl = "https://lixian.115.com/lixianssp/?ac=add_task_urls";
    private const string OfflineListUrl = "https://lixian.115.com/lixian/?ct=lixian&ac=task_lists";
    private const string OfflineDeleteUrl = "https://lixian.115.com/lixian/?ct=lixian&ac=task_del";
    private const string AppVersionUrl = "https://appversion.115.com/1/web/1.0/api/chrome";
    private const string UserInfoUrl = "https://my.115.com/?ct=ajax&ac=nav";

    private static readonly object AppVersionLock = new();
    private static string? _cachedAppVersion;

    private long _offlineUserId;

    /// <inheritdoc />
    public async Task<OfflineDownloadTaskInfo> AddOfflineTaskAsync(
        string url, string dirPath, string name, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            throw new ArgumentException("离线下载地址不能为空", nameof(url));

        var dirId = await ResolveFolderIdAsync(dirPath, ct).ConfigureAwait(false);
        var userId = await GetUserIdAsync(ct).ConfigureAwait(false);
        var appVer = await GetAppVersionAsync(ct).ConfigureAwait(false);
        var key = M115Crypto.GenerateKey();

        var payload = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["ac"] = "add_task_urls",
            ["wp_path_id"] = dirId,
            ["app_ver"] = appVer,
            ["uid"] = userId.ToString(CultureInfo.InvariantCulture),
            ["url[0]"] = url,
        });

        var encoded = M115Crypto.Encode(Encoding.UTF8.GetBytes(payload), key);
        var endpoint = $"{OfflineAddUrl}&t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";

        using var req = CreateRequest(HttpMethod.Post, endpoint);
        req.Content = new FormUrlEncodedContent([
            new KeyValuePair<string, string>("data", encoded),
        ]);
        // 115 的这个端点要求 body 是表单，但 Content-Type 声明为 JSON（与 Go 实现一致）。
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = ParseJson(body, "提交离线下载任务");
        var root = doc.RootElement;

        var encodedData = GetString(root, "encoded_data") ?? GetString(root, "encodedData");
        if (string.IsNullOrEmpty(encodedData))
            throw new InvalidOperationException($"115 添加离线任务失败: {body}");

        var decoded = Encoding.UTF8.GetString(M115Crypto.Decode(encodedData, key));
        using var resultDoc = ParseJson(decoded, "解析离线下载结果");
        if (!resultDoc.RootElement.TryGetProperty("result", out var result) ||
            result.ValueKind != JsonValueKind.Array || result.GetArrayLength() == 0)
        {
            throw new InvalidOperationException($"115 添加离线任务失败: {decoded}");
        }

        var first = result[0];
        var hash = GetString(first, "info_hash") ?? GetString(first, "infoHash");
        if (string.IsNullOrEmpty(hash))
            throw new InvalidOperationException($"115 添加离线任务失败: 响应缺少 info_hash（{decoded}）");

        return new OfflineDownloadTaskInfo
        {
            Id = hash,
            Name = name,
            State = "pending",
        };
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OfflineDownloadTaskInfo>> ListOfflineTasksAsync(CancellationToken ct = default)
    {
        // 与 Go 实现一致：分页参数放在 query 上，POST body 为空。
        using var req = CreateRequest(HttpMethod.Post, $"{OfflineListUrl}&page=0");

        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = ParseJson(body, "查询离线下载任务");
        var root = doc.RootElement;

        if (!root.TryGetProperty("tasks", out var tasks) || tasks.ValueKind != JsonValueKind.Array)
            return [];

        var list = new List<OfflineDownloadTaskInfo>();
        foreach (var task in tasks.EnumerateArray())
        {
            var id = GetString(task, "info_hash");
            if (string.IsNullOrEmpty(id)) continue;

            var status = GetInt(task, "status") ?? 0;
            var state = status switch
            {
                2 => "complete",
                -1 => "error",
                1 => "running",
                _ => "pending",
            };

            list.Add(new OfflineDownloadTaskInfo
            {
                Id = id,
                FileId = GetString(task, "file_id"),
                Name = GetString(task, "name"),
                Size = GetLong(task, "size") ?? 0,
                Progress = GetDouble(task, "percentDone") ?? 0,
                State = state,
                Error = state == "error" ? $"115 离线下载失败（status={status}）" : null,
            });
        }
        return list;
    }

    /// <inheritdoc />
    public async Task DeleteOfflineTasksAsync(
        IReadOnlyList<string> taskIds, bool deleteFiles, CancellationToken ct = default)
    {
        if (taskIds.Count == 0) return;

        var form = new List<KeyValuePair<string, string>>();
        foreach (var id in taskIds)
            form.Add(new KeyValuePair<string, string>("hash", id));
        form.Add(new KeyValuePair<string, string>("flag", deleteFiles ? "1" : "0"));

        using var req = CreateRequest(HttpMethod.Post, OfflineDeleteUrl);
        req.Content = new FormUrlEncodedContent(form);

        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = ParseJson(body, "删除离线下载任务");
        if (doc.RootElement.TryGetProperty("state", out var state) &&
            state.ValueKind == JsonValueKind.False)
        {
            throw new InvalidOperationException($"115 删除离线任务失败: {body}");
        }
    }

    private async Task<string> ResolveFolderIdAsync(string dirPath, CancellationToken ct)
    {
        if (System is null)
            throw new InvalidOperationException("115 驱动尚未初始化，无法提交离线下载任务");

        var node = await ResolvePathAsync(dirPath, ct).ConfigureAwait(false)
                   ?? throw new InvalidOperationException($"115 云端目录不存在: {dirPath}");
        if (!node.IsFolder)
            throw new InvalidOperationException($"115 离线下载目标不是目录: {dirPath}");
        return node.Id;
    }

    private async Task<long> GetUserIdAsync(CancellationToken ct)
    {
        if (_offlineUserId > 0) return _offlineUserId;

        using var req = CreateRequest(
            HttpMethod.Get,
            $"{UserInfoUrl}&_={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = ParseJson(body, "获取 115 用户信息");
        var root = doc.RootElement;

        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
        {
            _offlineUserId = GetLong(data, "user_id") ?? GetLong(data, "uid") ?? 0;
        }

        if (_offlineUserId <= 0)
        {
            // 兜底：Cookie 里的 UID 形如 "123456_A1_..."，前缀即用户 id。
            var uid = ParseCookieValue(Addition.Cookie, "UID");
            var prefix = uid.Split('_', 2)[0];
            if (long.TryParse(prefix, out var parsed)) _offlineUserId = parsed;
        }

        if (_offlineUserId <= 0)
            throw new InvalidOperationException("115 用户信息获取失败，无法提交离线下载任务");
        return _offlineUserId;
    }

    private async Task<string> GetAppVersionAsync(CancellationToken ct)
    {
        lock (AppVersionLock)
        {
            if (!string.IsNullOrEmpty(_cachedAppVersion)) return _cachedAppVersion;
        }

        try
        {
            using var req = CreateRequest(HttpMethod.Get, AppVersionUrl);
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = ParseJson(body, "获取 115 客户端版本");
            if (doc.RootElement.TryGetProperty("data", out var data) &&
                data.TryGetProperty("win", out var win))
            {
                var version = GetString(win, "version_code");
                if (!string.IsNullOrEmpty(version))
                {
                    lock (AppVersionLock) _cachedAppVersion = version;
                    return version;
                }
            }
        }
        catch
        {
            // 版本接口失败时使用 Go 实现的兜底版本。
        }

        return "35.6.0.3";
    }

    private static string? ParseCookieValue(string cookie, string name)
    {
        foreach (var part in cookie.Split(';'))
        {
            var pair = part.Trim();
            var index = pair.IndexOf('=');
            if (index <= 0) continue;
            if (pair[..index].Equals(name, StringComparison.OrdinalIgnoreCase))
                return pair[(index + 1)..];
        }
        return null;
    }

    private static JsonDocument ParseJson(string body, string action)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException($"115 {action}失败: {body}");
        }
    }

    private static string? GetString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }

    private static long? GetLong(JsonElement element, string name)
    {
        var raw = GetString(element, name);
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static int? GetInt(JsonElement element, string name)
        => (int?)GetLong(element, name);

    private static double? GetDouble(JsonElement element, string name)
    {
        var raw = GetString(element, name);
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }
}
