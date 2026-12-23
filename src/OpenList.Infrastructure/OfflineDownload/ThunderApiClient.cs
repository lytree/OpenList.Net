using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OpenList.Infrastructure.OfflineDownload;

/// <summary>
/// 迅雷云盘私有 API 的最小客户端：refresh_token 续期、验证码签名、离线任务增删查、
/// 文件列表/详情与产物下载。
/// <para>
/// 只服务「离线下载」一条链路，因此没有移植 Go <c>drivers/thunder</c> 的登录（账号密码）、
/// 上传、分享等能力。协议细节对齐 Go 参考实现 <c>drivers/thunder/{util,driver}.go</c>。
/// </para>
/// </summary>
public sealed class ThunderApiClient
{
    internal const string FolderKind = "drive#folder";
    internal const string FileKind = "drive#file";

    private const string DriveApi = "https://api-pan.xunlei.com/drive/v1";
    private const string UserApi = "https://xluser-ssl.xunlei.com/v1";

    private const string ClientId = "Xp6vsxz_7IYVw2BB";
    private const string ClientSecret = "Xp6vsy4tN9toTVdMSpomVdXpRmES";
    private const string ClientVersion = "8.31.0.9726";
    private const string PackageName = "com.xunlei.downloadprovider";
    private const string UserAgent =
        "ANDROID-com.xunlei.downloadprovider/8.31.0.9726 netWorkType/5G appid/40 deviceName/Xiaomi_M2004j7ac " +
        "deviceModel/M2004J7AC OSVersion/12 protocolVersion/301 platformVersion/10 sdkVersion/512000 " +
        "Oauth2Client/0.9 (Linux 4_14_186-perf-gddfs8vbb238b) (JAVA 0)";
    private const string DownloadUserAgent =
        "Dalvik/2.1.0 (Linux; U; Android 12; M2004J7AC Build/SP1A.210812.016)";
    private const string RedirectUri = "xlaccsdk01://xunlei.com/callback?state=harbor";

    /// <summary>验证码签名算法链（与 Go <c>ExpertAddition.Algorithms</c> 默认值一致）。</summary>
    private static readonly string[] Algorithms =
    [
        "9uJNVj/wLmdwKrJaVj/omlQ",
        "Oz64Lp0GigmChHMf/6TNfxx7O9PyopcczMsnf",
        "Eb+L7Ce+Ej48u",
        "jKY0",
        "ASr0zCl6v8W4aidjPK5KHd1Lq3t+vBFf41dqv5+fnOd",
        "wQlozdg6r1qxh0eRmt3QgNXOvSZO6q/GXK",
        "gmirk+ciAvIgA/cxUUCema47jr/YToixTT+Q6O",
        "5IiCoM9B1/788ntB",
        "P07JH0h6qoM6TSUAK2aL9T5s2QBVeY9JWvalf",
        "+oK0AN",
    ];

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<Task<string>>? _loadLatestRefreshToken;
    private readonly Func<string, Task>? _persistRefreshToken;
    private readonly string _deviceId;

    private string _refreshToken;
    private string? _accessToken;
    private DateTimeOffset _accessExpiresAt;
    private string? _captchaToken;
    private DateTimeOffset _captchaExpiresAt;
    private string _userId = "";

    /// <summary>
    /// 创建迅雷 API 客户端。
    /// </summary>
    /// <param name="http">HTTP 客户端（工具工厂每次任务新建，允许修改 Timeout）。</param>
    /// <param name="refreshToken">设置项里的 refresh_token。</param>
    /// <param name="deviceId">设置项里的 device_id；空则用 refresh_token 派生稳定 MD5。</param>
    /// <param name="loadLatestRefreshToken">续期前重新读取设置，避免并发任务拿着旧 token 互相踩踏。</param>
    /// <param name="persistRefreshToken">续期成功后回写设置（迅雷会轮换 refresh_token）。</param>
    public ThunderApiClient(
        HttpClient http,
        string refreshToken,
        string deviceId,
        Func<Task<string>>? loadLatestRefreshToken = null,
        Func<string, Task>? persistRefreshToken = null)
    {
        _http = http;
        _refreshToken = refreshToken ?? "";
        _deviceId = string.IsNullOrWhiteSpace(deviceId) ? Md5Hex(_refreshToken) : deviceId;
        _loadLatestRefreshToken = loadLatestRefreshToken;
        _persistRefreshToken = persistRefreshToken;
    }

    /// <summary>是否已配置 refresh_token。</summary>
    public bool HasCredentials => !string.IsNullOrWhiteSpace(_refreshToken);

    /// <summary>
    /// 提交离线下载任务，返回迅雷任务 id。
    /// </summary>
    public async Task<string> AddOfflineTaskAsync(string fileUrl, string parentId, CancellationToken ct)
    {
        var body = new
        {
            kind = FileKind,
            name = "",
            parent_id = parentId ?? "",
            upload_type = "UPLOAD_TYPE_URL",
            url = new { url = fileUrl },
        };
        var resp = await SendDriveAsync<ThunderOfflineAddResponse>(
            HttpMethod.Post, DriveApi + "/files", body, ct);
        var id = resp.Task?.Id;
        if (string.IsNullOrWhiteSpace(id))
            throw new ThunderApiException("thunder did not return an offline task id");
        return id;
    }

    /// <summary>删除离线任务（不删除云盘文件）。</summary>
    public async Task DeleteOfflineTaskAsync(string taskId, CancellationToken ct)
    {
        var url = $"{DriveApi}/tasks?task_ids={Uri.EscapeDataString(taskId)}&delete_files=false";
        await SendDriveAsync<JsonElement>(HttpMethod.Delete, url, null, ct);
    }

    internal async Task ProbeAsync(CancellationToken ct)
    {
        await SendDriveAsync<ThunderTaskListResponse>(HttpMethod.Get,
            $"{DriveApi}/tasks?type=offline&limit=1", null, ct);
    }

    /// <summary>列出全部离线任务（迅雷分页，这里一次拉完）。</summary>
    public async Task<List<ThunderOfflineTask>> ListOfflineTasksAsync(CancellationToken ct)
    {
        var all = new List<ThunderOfflineTask>();
        var pageToken = "";
        for (var page = 0; page < 100; page++)
        {
            var url = $"{DriveApi}/tasks?type=offline&limit=10000";
            if (!string.IsNullOrEmpty(pageToken))
                url += "&page_token=" + Uri.EscapeDataString(pageToken);
            var resp = await SendDriveAsync<ThunderTaskListResponse>(HttpMethod.Get, url, null, ct);
            all.AddRange(resp.Tasks);
            pageToken = resp.NextPageToken;
            if (string.IsNullOrEmpty(pageToken)) break;
        }
        return all;
    }

    /// <summary>读取云盘上的单个文件/目录元信息。</summary>
    public Task<ThunderFile> GetFileAsync(string fileId, CancellationToken ct)
        => SendDriveAsync<ThunderFile>(HttpMethod.Get, $"{DriveApi}/files/{Uri.EscapeDataString(fileId)}", null, ct);

    /// <summary>列出某个云盘目录下的全部条目（过滤掉未完成与回收站内容）。</summary>
    public async Task<List<ThunderFile>> ListFilesAsync(string parentId, CancellationToken ct)
    {
        var all = new List<ThunderFile>();
        var pageToken = "";
        for (var page = 0; page < 1000; page++)
        {
            var filters = Uri.EscapeDataString(
                "{\"phase\":{\"eq\":\"PHASE_TYPE_COMPLETE\"},\"trashed\":{\"eq\":false}}");
            var url = $"{DriveApi}/files?parent_id={Uri.EscapeDataString(parentId ?? "")}" +
                      $"&page_token={Uri.EscapeDataString(pageToken)}&limit=100&filters={filters}";
            var resp = await SendDriveAsync<ThunderFileListResponse>(HttpMethod.Get, url, null, ct);
            all.AddRange(resp.Files);
            pageToken = resp.NextPageToken;
            if (string.IsNullOrEmpty(pageToken)) break;
        }
        return all;
    }

    /// <summary>
    /// 下载云盘产物到本机文件路径。迅雷直链对 UA 敏感，必须带 Android 下载 UA。
    /// </summary>
    public async Task DownloadToAsync(
        string url, string destPath, Action<long> onBytes, CancellationToken ct)
    {
        using var timeout = CreateTimeout(TimeSpan.FromMinutes(30), ct);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", DownloadUserAgent);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!resp.IsSuccessStatusCode)
            throw new ThunderApiException($"thunder download http {(int)resp.StatusCode}");

        await using var src = await resp.Content.ReadAsStreamAsync(timeout.Token);
        await using var dst = File.Create(destPath);
        var buffer = new byte[81920];
        long total = 0;
        int n;
        while ((n = await src.ReadAsync(buffer, timeout.Token)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, n), timeout.Token);
            total += n;
            onBytes(total);
        }
    }

    // ------------------------------------------------------------------ 鉴权

    private async Task EnsureAccessTokenAsync(CancellationToken ct)
    {
        if (_accessToken is not null && DateTimeOffset.UtcNow < _accessExpiresAt) return;
        await RefreshTokenAsync(ct);
    }

    private async Task RefreshTokenAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_accessToken is not null && DateTimeOffset.UtcNow < _accessExpiresAt) return;

            if (_loadLatestRefreshToken is not null)
            {
                try
                {
                    var latest = await _loadLatestRefreshToken();
                    if (!string.IsNullOrWhiteSpace(latest)) _refreshToken = latest;
                }
                catch { /* 读设置失败时沿用内存里的 token */ }
            }

            var body = new
            {
                grant_type = "refresh_token",
                refresh_token = _refreshToken,
                client_id = ClientId,
                client_secret = ClientSecret,
            };
            var (text, status) = await SendBasicAsync(HttpMethod.Post, UserApi + "/auth/token", body, ct);
            var token = TryDeserialize<ThunderTokenResponse>(text);
            if (status is not (>= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices) || token is null
                || string.IsNullOrEmpty(token.AccessToken))
            {
                var err = TryDeserialize<ThunderErrorResponse>(text);
                throw new ThunderApiException(err?.IsError == true
                    ? err.ToString()
                    : $"thunder refresh_token failed: http {(int)status}");
            }

            _accessToken = token.AccessToken;
            _accessExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, token.ExpiresIn - 60));
            _userId = string.IsNullOrEmpty(token.UserId) ? token.Sub : token.UserId;
            _captchaToken = null;
            _captchaExpiresAt = default;

            if (!string.IsNullOrEmpty(token.RefreshToken) && token.RefreshToken != _refreshToken)
            {
                _refreshToken = token.RefreshToken;
                if (_persistRefreshToken is not null)
                {
                    try { await _persistRefreshToken(token.RefreshToken); }
                    catch { /* 回写失败不影响本次下载；下次启动需用户重新填 token */ }
                }
            }
        }
        finally { _gate.Release(); }
    }

    private async Task EnsureCaptchaAsync(string url, HttpMethod method, CancellationToken ct)
    {
        if (_captchaToken is not null && DateTimeOffset.UtcNow < _captchaExpiresAt) return;
        await EnsureAccessTokenAsync(ct);

        await _gate.WaitAsync(ct);
        try
        {
            if (_captchaToken is not null && DateTimeOffset.UtcNow < _captchaExpiresAt) return;

            var (timestamp, sign) = GetCaptchaSignFor();
            var body = new ThunderCaptchaRequest
            {
                Action = GetAction(method, url),
                CaptchaToken = _captchaToken ?? "",
                ClientId = ClientId,
                DeviceId = _deviceId,
                RedirectUri = RedirectUri,
                Meta = new Dictionary<string, string>
                {
                    ["client_version"] = ClientVersion,
                    ["package_name"] = PackageName,
                    ["user_id"] = _userId,
                    ["timestamp"] = timestamp,
                    ["captcha_sign"] = sign,
                },
            };
            var (text, status) = await SendBasicAsync(HttpMethod.Post, UserApi + "/shield/captcha/init", body, ct);
            var resp = TryDeserialize<ThunderCaptchaResponse>(text);
            if (status is not (>= HttpStatusCode.OK and < HttpStatusCode.MultipleChoices) || resp is null)
                throw new ThunderApiException($"thunder captcha init failed: http {(int)status} {text}");
            if (!string.IsNullOrEmpty(resp.Url))
                throw new ThunderApiException($"thunder needs verification: {resp.Url}");
            if (string.IsNullOrEmpty(resp.CaptchaToken))
                throw new ThunderApiException("thunder captcha init returned an empty token");

            _captchaToken = resp.CaptchaToken;
            _captchaExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, resp.ExpiresIn - 30));
        }
        finally { _gate.Release(); }
    }

    // ------------------------------------------------------------------ 请求

    private async Task<T> SendDriveAsync<T>(HttpMethod method, string url, object? body, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            await EnsureAccessTokenAsync(ct);
            await EnsureCaptchaAsync(url, method, ct);

            using var timeout = CreateTimeout(TimeSpan.FromSeconds(90), ct);
            using var req = new HttpRequestMessage(method, url);
            ApplyCommonHeaders(req);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
            req.Headers.TryAddWithoutValidation("X-Captcha-Token", _captchaToken ?? "");
            if (body is not null)
                req.Content = JsonContent(body);

            using var resp = await _http.SendAsync(req, timeout.Token);
            var text = await resp.Content.ReadAsStringAsync(timeout.Token);
            var err = TryDeserialize<ThunderErrorResponse>(text);
            if (err?.IsError == true)
            {
                if (attempt >= 2) throw new ThunderApiException(err.ToString());
                if (err.ErrorCode == 9)
                {
                    _captchaToken = null;
                    _captchaExpiresAt = default;
                    continue;
                }
                if (err.ErrorCode is 4121 or 4122 or 10 or 16)
                {
                    _accessToken = null;
                    await RefreshTokenAsync(ct);
                    continue;
                }
                throw new ThunderApiException(err.ToString());
            }

            if (!resp.IsSuccessStatusCode)
                throw new ThunderApiException($"thunder http {(int)resp.StatusCode}: {text}");

            var data = TryDeserialize<T>(text);
            if (data is null) throw new ThunderApiException("thunder returned an empty response");
            return data;
        }
    }

    private async Task<(string Body, HttpStatusCode Status)> SendBasicAsync(
        HttpMethod method, string url, object? body, CancellationToken ct)
    {
        using var timeout = CreateTimeout(TimeSpan.FromSeconds(60), ct);
        using var req = new HttpRequestMessage(method, url);
        ApplyCommonHeaders(req);
        if (body is not null)
            req.Content = JsonContent(body);

        using var resp = await _http.SendAsync(req, timeout.Token);
        var text = await resp.Content.ReadAsStringAsync(timeout.Token);
        return (text, resp.StatusCode);
    }

    private void ApplyCommonHeaders(HttpRequestMessage req)
    {
        req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        req.Headers.TryAddWithoutValidation("Accept", "application/json;charset=UTF-8");
        req.Headers.TryAddWithoutValidation("x-device-id", _deviceId);
        req.Headers.TryAddWithoutValidation("x-client-id", ClientId);
        req.Headers.TryAddWithoutValidation("x-client-version", ClientVersion);
    }

    private static StringContent JsonContent(object body)
    {
        var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    private static CancellationTokenSource CreateTimeout(TimeSpan timeout, CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        return cts;
    }

    private static T? TryDeserialize<T>(string text)
    {
        try { return JsonSerializer.Deserialize<T>(text, JsonOpts); }
        catch (JsonException) { return default; }
    }

    /// <summary>请求 action：<c>METHOD:/path</c>（对齐 Go <c>GetAction</c>）。</summary>
    private static string GetAction(HttpMethod method, string url)
    {
        var path = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath : url;
        return $"{method.Method}:{path}";
    }

    private (string Timestamp, string Sign) GetCaptchaSignFor()
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        var str = ClientId + ClientVersion + PackageName + _deviceId + timestamp;
        foreach (var algorithm in Algorithms) str = Md5Hex(str + algorithm);
        return (timestamp, "1." + str);
    }

    private static string Md5Hex(string value)
        => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
