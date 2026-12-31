using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Media.Services;

/// <summary>
/// Jellyfin 兼容层运行态标记（单例，随进程存活）。
/// <para>
/// <c>/jellyfin</c> 路由只在启动时 <c>OPENLIST_JELLYFIN=1</c> 的情况下注册；
/// 管理台状态页读这里，不直接读环境变量，避免运行中改环境变量造成「显示已开启但路由其实没挂」的错觉。
/// </para>
/// </summary>
public sealed class JellyfinCompatState
{
    /// <summary>本进程启动时是否挂载了实验性 Jellyfin 路由。</summary>
    public bool Enabled { get; private set; }

    /// <summary>进程启动时间（UTC）。</summary>
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

    /// <summary>由路由注册处调用：标记本进程已挂载 <c>/jellyfin</c>。</summary>
    public void MarkEnabled() => Enabled = true;
}

/// <summary>一次 Jellyfin 会话（设备令牌对应的用户、凭据指纹与客户端信息）。</summary>
/// <param name="UserId">用户 id。</param>
/// <param name="Stamp">签发时的用户凭据指纹；改名 / 改密 / 启停双因素后据此失效。</param>
/// <param name="Client">客户端名称（来自 Authorization 头，可空串）。</param>
/// <param name="Device">设备名（可空串）。</param>
/// <param name="DeviceId">客户端设备 id（可空串）。</param>
/// <param name="Version">客户端版本（可空串）。</param>
/// <param name="CreatedAt">签发时间（UTC）。</param>
public sealed record JellyfinSession(
    long UserId,
    string Stamp,
    string Client,
    string Device,
    string DeviceId,
    string Version,
    DateTimeOffset CreatedAt);

/// <summary>
/// Jellyfin 设备令牌存储（单例，仅内存）：与既有实验端点一致，令牌默认 7 天有效，
/// 退出登录立即移除；进程重启后全部失效（不落库，避免把实验性令牌变成长期凭据）。
/// </summary>
public sealed class JellyfinSessionStore
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);
    private const int Capacity = 1024;

    private readonly ConcurrentDictionary<string, JellyfinSession> _sessions = new(StringComparer.Ordinal);

    /// <summary>签发会话；超过容量时先清理过期项，再移除最早签发的会话。</summary>
    public void Add(string token, JellyfinSession session)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var pair in _sessions)
        {
            if (now - pair.Value.CreatedAt >= Lifetime) _sessions.TryRemove(pair.Key, out _);
        }
        if (_sessions.Count >= Capacity)
        {
            var oldest = _sessions.OrderBy(p => p.Value.CreatedAt).FirstOrDefault();
            if (oldest.Key is not null) _sessions.TryRemove(oldest.Key, out _);
        }
        _sessions[token] = session;
    }

    /// <summary>按令牌取会话；过期自动移除。</summary>
    public bool TryGet(string? token, out JellyfinSession session)
    {
        session = null!;
        if (string.IsNullOrEmpty(token) || !_sessions.TryGetValue(token, out var found)) return false;
        if (DateTimeOffset.UtcNow - found.CreatedAt >= Lifetime)
        {
            _sessions.TryRemove(token, out _);
            return false;
        }
        session = found;
        return true;
    }

    // Bounded same-process lookup used by the separate Web pairing approval.
    // Only the server-generated SHA256 fingerprint crosses this boundary.
    // Never return or expose the underlying device token.
    internal bool TryFindByDigest(string? digest, out JellyfinSession session)
    {
        session=null!;
        if(digest is not {Length:64}||!digest.All(char.IsAsciiHexDigit))return false;
        var expected=Convert.FromHexString(digest);
        var snapshot=_sessions.Take(Capacity+1).ToArray();
        if(snapshot.Length>Capacity)return false;
        KeyValuePair<string,JellyfinSession>? match=null;
        foreach(var entry in snapshot)
        {
            var token=entry.Key;
            if(token.Length!=64||!token.All(c=>c is >= 'a' and <= 'f' or >= '0' and <= '9'))continue;
            var actual=System.Security.Cryptography.SHA256.HashData(Convert.FromHexString(token));
            if(!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(expected,actual))continue;
            if(match.HasValue)return false;
            match=entry;
        }
        if(!match.HasValue||!TryGet(match.Value.Key,out var current)||current!=match.Value.Value)return false;
        session=current;
        return true;
    }

    /// <summary>移除令牌（退出登录 / 凭据失效）；返回是否确实存在。</summary>
    public bool Remove(string? token)
        => !string.IsNullOrEmpty(token) && _sessions.TryRemove(token, out _);

    /// <summary>当前有效会话数量。</summary>
    public int Count
    {
        get
        {
            var now = DateTimeOffset.UtcNow;
            var count = 0;
            foreach (var pair in _sessions)
            {
                if (now - pair.Value.CreatedAt >= Lifetime) _sessions.TryRemove(pair.Key, out _);
                else count++;
            }
            return count;
        }
    }
}

/// <summary>Jellyfin 请求日志条目（只含脱敏路径，不含 query / 请求头 / 正文）。</summary>
/// <param name="Time">完成时间（UTC）。</param>
/// <param name="Method">HTTP 方法。</param>
/// <param name="Path">请求路径（已去掉 query 与 token）。</param>
/// <param name="Status">响应状态码。</param>
/// <param name="DurationMs">耗时（毫秒）。</param>
public sealed record JellyfinRequestEntry(DateTimeOffset Time, string Method, string Path, int Status, double DurationMs)
{
    /// <summary>是否失败步骤（4xx / 5xx）。</summary>
    public bool Failed => Status >= 400;
}

/// <summary>
/// Jellyfin 请求诊断日志（单例内存环形缓冲，最多保留最近 300 条）。
/// 实测兼容性时只看脱敏路径、响应码与失败步骤；绝不记录 query 值（<c>api_key</c> 等）、
/// 请求头、正文或响应体，避免把令牌写进日志。
/// </summary>
public sealed class JellyfinRequestLog
{
    private const int Capacity = 300;
    private const int MaxPathLength = 300;
    private readonly object _gate = new();
    private readonly Queue<JellyfinRequestEntry> _entries = new();

    /// <summary>追加一条记录；路径截断到 300 字符。</summary>
    public void Add(JellyfinRequestEntry entry)
    {
        var path = entry.Path.Length <= MaxPathLength ? entry.Path : entry.Path[..MaxPathLength];
        lock (_gate)
        {
            if (_entries.Count >= Capacity) _entries.Dequeue();
            _entries.Enqueue(entry with { Path = path });
        }
    }

    /// <summary>取最近 <paramref name="limit"/> 条，按时间倒序（最新在前）。</summary>
    public IReadOnlyList<JellyfinRequestEntry> Recent(int limit)
    {
        var take = Math.Clamp(limit, 1, Capacity);
        lock (_gate)
        {
            return _entries.Reverse().Take(take).ToList();
        }
    }
}

/// <summary>
/// Jellyfin 客户端显示偏好（<c>DisplayPreferences</c>）的进程内缓存：单例、上限 512 条。
/// 不落库（客户端 UI 布局偏好丢失不影响播放），也不含任何凭据。
/// </summary>
public sealed class JellyfinPreferenceStore
{
    private const int Capacity = 512;
    private readonly ConcurrentDictionary<string, string> _prefs = new(StringComparer.Ordinal);

    public string? Get(string key) => _prefs.TryGetValue(key, out var value) ? value : null;

    public void Set(string key, string json)
    {
        if (_prefs.Count >= Capacity && !_prefs.ContainsKey(key))
        {
            var first = _prefs.Keys.FirstOrDefault();
            if (first is not null) _prefs.TryRemove(first, out _);
        }
        _prefs[key] = json;
    }
}

/// <summary>管理台 Jellyfin 兼容性状态响应。</summary>
public sealed record JellyfinCompatStatus(
    bool Enabled,
    bool Experimental,
    string Path,
    string BaseUrl,
    string Version,
    string Commit,
    int SessionCount,
    int ClientCount);

/// <summary>管理台新增 / 更新 Jellyfin 客户端验证记录的请求体。</summary>
public sealed class JellyfinClientRequest
{
    public string? Client { get; set; }
    public string? Version { get; set; }
    public string? Platform { get; set; }
    public string? Device { get; set; }
    public string? Sample { get; set; }
    public string? ServerCommit { get; set; }
    public string? Result { get; set; }
    public string? Steps { get; set; }
    public string? Notes { get; set; }
}

/// <summary>
/// Jellyfin 兼容性管理服务：展示实验开关、服务地址与已验证客户端记录，并维护验证记录。
/// 不改变认证行为（仍沿用设备令牌与双因素账号限制）。
/// </summary>
public sealed class JellyfinCompatService
{
    private readonly OpenListDbContext _db;
    private readonly JellyfinCompatState _state;
    private readonly JellyfinSessionStore _sessions;
    private readonly JellyfinRequestLog _requests;
    private readonly TimeProvider _time;

    /// <summary>创建服务。</summary>
    public JellyfinCompatService(
        OpenListDbContext db,
        JellyfinCompatState state,
        JellyfinSessionStore sessions,
        JellyfinRequestLog requests,
        TimeProvider? time = null)
    {
        _db = db;
        _state = state;
        _sessions = sessions;
        _requests = requests;
        _time = time ?? TimeProvider.System;
    }

    private static (string Version, string Commit) EntryVersion()
    {
        try
        {
            var assembly = Assembly.GetEntryAssembly() ?? typeof(JellyfinCompatService).Assembly;
            var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            return ParseBuild(info);
        }
        catch
        {
            return ("0.0.0", "");
        }
    }

    internal static (string Version, string Commit) ParseBuild(string? info)
    {
        if (string.IsNullOrWhiteSpace(info)) return ("0.0.0", "");
        var raw = info.Trim();
        var plus = raw.IndexOf('+');
        if (plus < 0) return (raw, "");

        var commit = raw[(plus + 1)..].Trim();
        // 旧构建中 SDK 会在 CI 的 Sha.<hash> 后再次追加同一提交号。
        if (commit.Split('.') is ["Sha", { Length: 40 } sha, var suffix] && sha == suffix)
            commit = $"Sha.{sha}";
        return (raw[..plus].Trim(), commit);
    }

    /// <summary>当前服务端版本与提交（与管理台「关于」页同口径：取入口程序集的版本信息）。</summary>
    public static (string Version, string Commit) ServerBuild => EntryVersion();

    /// <summary>计算管理台展示的服务地址（当前请求的源站 + <c>/jellyfin</c>）。</summary>
    public static string BaseUrlOf(HttpRequest request)
    {
        var origin = $"{request.Scheme}://{request.Host}{request.PathBase}";
        return origin.TrimEnd('/') + "/jellyfin";
    }

    /// <summary>读取兼容性状态（是否启用、地址、版本、会话与记录数）。</summary>
    public async Task<JellyfinCompatStatus> GetStatusAsync(HttpRequest request, CancellationToken ct = default)
    {
        var (version, commit) = EntryVersion();
        var count = await _db.JellyfinClients.AsNoTracking().CountAsync(ct);
        return new JellyfinCompatStatus(
            _state.Enabled, Experimental: true, Path: "/jellyfin", BaseUrlOf(request),
            version, commit, _sessions.Count, count);
    }

    /// <summary>列出全部验证记录（最近更新的在前）。</summary>
    public async Task<List<JellyfinClientRecord>> ListClientsAsync(CancellationToken ct = default)
    {
        var rows = await _db.JellyfinClients.AsNoTracking().ToListAsync(ct);
        // SQLite 不支持 DateTimeOffset 排序：取回内存再排。
        return rows
            .OrderByDescending(r => r.UpdatedAt)
            .ThenByDescending(r => r.Id)
            .ToList();
    }

    /// <summary>新增或更新验证记录；返回统一响应信封。</summary>
    public async Task<Resp<JellyfinClientRecord>> SaveClientAsync(
        long? id, JellyfinClientRequest request, CancellationToken ct = default)
    {
        var client = (request.Client ?? "").Trim();
        var version = (request.Version ?? "").Trim();
        var platform = (request.Platform ?? "").Trim();
        var device = (request.Device ?? "").Trim();
        var sample = (request.Sample ?? "").Trim();
        var result = JellyfinClientResults.Normalize(request.Result);
        var steps = (request.Steps ?? "").Trim();
        var notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim();
        var (_, currentCommit) = EntryVersion();
        var commit = string.IsNullOrWhiteSpace(request.ServerCommit) ? currentCommit : request.ServerCommit.Trim();

        if (client.Length == 0) return Resp<JellyfinClientRecord>.Fail("client is required", RespCodes.BadRequest);
        if (version.Length == 0) return Resp<JellyfinClientRecord>.Fail("version is required", RespCodes.BadRequest);
        if (version.Length > 64) return Resp<JellyfinClientRecord>.Fail("version is too long", RespCodes.BadRequest);
        if (client.Length > 100) return Resp<JellyfinClientRecord>.Fail("client is too long", RespCodes.BadRequest);
        if (platform.Length > 120) return Resp<JellyfinClientRecord>.Fail("platform is too long", RespCodes.BadRequest);
        if (device.Length > 160) return Resp<JellyfinClientRecord>.Fail("device is too long", RespCodes.BadRequest);
        if (sample.Length > 300) return Resp<JellyfinClientRecord>.Fail("sample is too long", RespCodes.BadRequest);
        if (commit.Length > 64) return Resp<JellyfinClientRecord>.Fail("server_commit is too long", RespCodes.BadRequest);
        if (result is null) return Resp<JellyfinClientRecord>.Fail("result must be passed, partial or failed", RespCodes.BadRequest);
        if (steps.Length > 4000) return Resp<JellyfinClientRecord>.Fail("steps is too long", RespCodes.BadRequest);
        if (notes is { Length: > 2000 }) return Resp<JellyfinClientRecord>.Fail("notes is too long", RespCodes.BadRequest);
        if (result == JellyfinClientResults.Passed && steps.Length == 0)
            return Resp<JellyfinClientRecord>.Fail("passed requires item-by-item results in steps", RespCodes.BadRequest);

        JellyfinClientRecord? entity = null;
        if (id is { } target)
        {
            entity = await _db.JellyfinClients.FirstOrDefaultAsync(r => r.Id == target, ct);
            if (entity is null) return Resp<JellyfinClientRecord>.Fail("client record not found", RespCodes.NotFound);
        }

        var now = _time.GetUtcNow();
        if (entity is null)
        {
            entity = new JellyfinClientRecord { CreatedAt = now };
            _db.JellyfinClients.Add(entity);
        }
        entity.Client = client;
        entity.Version = version;
        entity.Platform = platform;
        entity.Device = device;
        entity.Sample = sample;
        entity.ServerCommit = commit;
        entity.Result = result;
        entity.Steps = steps;
        entity.Notes = notes;
        entity.VerifiedAt = result == JellyfinClientResults.Passed ? now : null;
        entity.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);
        return Resp<JellyfinClientRecord>.Ok(entity);
    }

    /// <summary>删除一条验证记录；不存在返回 404 信封。</summary>
    public async Task<Resp> DeleteClientAsync(long id, CancellationToken ct = default)
    {
        var entity = await _db.JellyfinClients.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (entity is null) return Resp.Fail("client record not found", RespCodes.NotFound);
        _db.JellyfinClients.Remove(entity);
        await _db.SaveChangesAsync(ct);
        return Resp.Ok();
    }

    /// <summary>最近脱敏请求记录（只读）。</summary>
    public IReadOnlyList<JellyfinRequestEntry> RecentRequests(int limit) => _requests.Recent(limit);
}
