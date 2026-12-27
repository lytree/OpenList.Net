using OpenList.Infrastructure.Transcode;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using OpenList.Core.Configuration;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Services;
using OpenList.Server.Hosting;
using OpenList.Server.Models;

namespace OpenList.Server.Endpoints;

/// <summary>
/// 管理端点：存储 CRUD、驱动列表、设置、元数据、扫描、搜索索引。
/// 用户方面只保留只读列表 + 按 id 更新（管理台「用户管理」页只放行「编辑」）
/// 与内置管理员密码重置；不提供新建 / 删除账号。
/// 对应 OpenList Go <c>server/handles/admin</c>。所有端点均要求 admin 角色。
/// 路由位于 <c>/api/admin</c> 下，整体 <c>RequireAuthorization("admin")</c>。
/// </summary>
public static class AdminEndpoints
{
    /// <summary>
    /// 注册 <c>/api/admin</c> 管理路由组，全部需要 admin 角色（含 /admin/task 兼容别名）。
    /// </summary>
    public static IEndpointRouteBuilder MapAdminApi(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin").WithTags("Admin").RequireAuthorization("admin");

        g.MapGet("/playback/status", (VideoTranscodeService svc) => Resp<object>.Ok(svc.Snapshot()));

        // --- 存储管理 ---
        // GET /admin/storage/list -> Resp<PageResp<StorageWithDriver>> = { content, total }
        g.MapGet("/storage/list", async (IStorageService svc) =>
            Results.Ok(await svc.ListAsync()));

        // GET /admin/storage/runtime -> Resp<List<StorageRuntimeSnapshot>>（批量运行时快照）。
        // 只读进程内状态：不主动加载挂载、不访问远程盘、不包含驱动 Addition 或原始异常。
        g.MapGet("/storage/runtime", async (IStorageService svc, CancellationToken ct) =>
            Results.Ok(await svc.ListRuntimeAsync(ct)));

        g.MapGet("/storage/capacity", async (long id, bool? refresh, IStorageService svc,
            MountService mounts, StorageCapacityService capacity, CancellationToken ct) =>
        {
            var result = await svc.GetAsync(id, ct);
            if (result.Data is not { } storage)
                return Resp<CapacitySnapshot>.Fail(result.Message, result.Code);
            if (storage.Disabled) return Resp<CapacitySnapshot>.Ok(new("disabled"));
            if (mounts.FindMountedDriver(storage.MountPath) is not { } driver)
                return Resp<CapacitySnapshot>.Ok(new("failed"));
            if (driver is not OpenList.Core.Drivers.IStorageCapacityProvider provider)
                return Resp<CapacitySnapshot>.Ok(new("unknown"));
            return Resp<CapacitySnapshot>.Ok(await capacity.ReadAsync(provider, refresh == true, ct));
        });

        g.MapGet("/storage/get", async (long id, IStorageService svc) =>
            Results.Ok(await svc.GetAsync(id)));

        g.MapPost("/storage/create", async (CreateStorageReq req, IStorageService svc) =>
            Results.Ok(await svc.CreateAsync(req)));

        g.MapPost("/storage/update", async (CreateStorageReq req, IStorageService svc) =>
            Results.Ok(await svc.UpdateAsync(req.Id, req)));

        g.MapPost("/storage/delete", async (long id, IStorageService svc) =>
            Results.Ok(await svc.DeleteAsync(id)));

        g.MapPost("/storage/enable", async (long id, IStorageService svc) =>
            Results.Ok(await svc.EnableAsync(id)));

        g.MapPost("/storage/disable", async (long id, IStorageService svc) =>
            Results.Ok(await svc.DisableAsync(id)));

        g.MapPost("/storage/load_all", async (IStorageService svc) =>
            Results.Ok(await svc.LoadAllAsync()));

        // --- Driver listing ---
        g.MapGet("/driver/list", async (IStorageService svc) =>
            Results.Ok(await svc.ListDriversAsync()));

        g.MapGet("/driver/names", async (IStorageService svc) =>
            Results.Ok(await svc.ListDriverNamesAsync()));

        g.MapGet("/driver/info", async (string driver, IStorageService svc) =>
            Results.Ok(await svc.GetDriverInfoAsync(driver)));

        // --- 用户管理 ---
        // GET /admin/user/list -> { content, total }（元素是 UserPublic，不含密码哈希）
        g.MapGet("/user/list", async (IUserService users) =>
        {
            var r = await users.ListAsync();
            if (r.Code != 200) return Results.Ok(r);
            return Results.Ok(Resp<object>.Ok(new { content = r.Data!, total = r.Data!.Count }));
        });

        // POST /admin/user/update — **部分更新**：只覆盖请求体里出现的字段（其余保持原值）。
        // 单用户产品只保留这一个写入口；新建 / 删除账号仍是刻意不提供的（产品定位是个人
        // 资源管理，多账号会牵动「谁能看到什么」的整套语义）。
        g.MapPost("/user/update", async (UpdateUserReq req, IUserService users) =>
            Results.Ok(await users.UpdateAsync(req.Id, req)));

        // POST /admin/user/reset_admin_password — 重置内置管理员的密码。
        // 单用户产品里这是「忘记密码后由已登录客户端 / 桌面端恢复」的通道（网页端改密走 /api/me/update）。
        g.MapPost("/user/reset_admin_password", async (ResetAdminPasswordReq req, IUserService users, HttpContext ctx) =>
            Results.Ok(await users.ResetAdminPasswordAsync(req.Password, ctx.RequestAborted)));

        // --- Setting management ---
        // GET /admin/setting/list?group=N  or  ?groups=N1,N2  — filter by group.
        // group values are the frontend's Group enum (numeric).
        g.MapGet("/setting/list", async (string? group, string? groups, ISettingService svc) =>
        {
            var r = await svc.ListAsync();
            if (r.Code != 200 || r.Data is null) return Results.Ok(r);

            var wanted = new HashSet<int>();
            if (!string.IsNullOrEmpty(group) && int.TryParse(group, out var g1)) wanted.Add(g1);
            if (!string.IsNullOrEmpty(groups))
            {
                foreach (var g in groups.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    if (int.TryParse(g, out var gn)) wanted.Add(gn);
            }
            if (wanted.Count == 0) return Results.Ok(r);

            var filtered = r.Data.Where(s => wanted.Contains(s.Group)).ToList();
            return Results.Ok(Resp<List<SettingItem>>.Ok(filtered));
        });

        // 保存设置后立刻失效「访客访问策略」缓存：媒体 / 首页开关是管理员点一下就期待生效的，
        // 不该让人等 3 秒 TTL（与 SignService.InvalidateCache 的用法一致）。
        g.MapPost("/setting/save", async (List<SettingItem> items, ISettingService svc, IGuestAccessService access) =>
        {
            var resp = await svc.SaveAsync(items);
            access.InvalidateCache();
            return Results.Ok(resp);
        });

        g.MapGet("/setting/get", async (string keys, ISettingService svc) =>
        {
            var results = new List<SettingItem>();
            foreach (var key in keys.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var r = await svc.GetAsync(key);
                if (r.Code == 200 && r.Data is not null) results.Add(r.Data);
            }
            return Results.Ok(Resp<List<SettingItem>>.Ok(results));
        });

        g.MapPost("/setting/set", async (List<SettingItem> items, ISettingService svc, IGuestAccessService access) =>
        {
            var resp = await svc.SaveAsync(items);
            access.InvalidateCache();
            return Results.Ok(resp);
        });

        // DELETE /admin/setting/delete?key= — remove a single setting key.
        g.MapPost("/setting/delete", async (string key, ISettingService svc) =>
        {
            if (string.IsNullOrEmpty(key)) return Results.Ok(Resp.Fail("key is required", RespCodes.BadRequest));
            return Results.Ok(await svc.DeleteAsync(key));
        });

        // POST /admin/setting/default?group= — restore defaults for a settings group.
        g.MapPost("/setting/default", async (HttpRequest req, ISettingService svc, IGuestAccessService access) =>
        {
            var group = req.Query["group"].ToString();
            var resp = await svc.DefaultAsync(string.IsNullOrEmpty(group) ? null : group);
            access.InvalidateCache();
            return Results.Ok(resp);
        });

        // POST /admin/setting/reset_token — rotate the JWT signing secret. All existing
        // tokens are invalidated. The service updates the singleton AppConfiguration
        // (used by JwtService/SignService) and persists the new secret; here we also
        // update the bearer middleware's validation parameters so validation uses the
        // new secret immediately (without an app restart).
        g.MapPost("/setting/reset_token", async (
            ISettingService svc,
            IOptionsMonitor<JwtBearerOptions> bearerOpts,
            JwtService jwt) =>
        {
            var r = await svc.ResetTokenAsync();
            if (r.Code == 200)
                bearerOpts.CurrentValue.TokenValidationParameters = jwt.BuildValidationParameters();
            return Results.Ok(r);
        });

        // --- Offline-download-tool config routes ---
        // Each route mirrors the Go /admin/setting/set_{tool} endpoints used by the
        // frontend's Other.tsx. They accept a tool-specific body and persist the
        // values via SaveAsync under the canonical setting keys.
        g.MapPost("/setting/set_aria2", async (SetAria2Req req, ISettingService svc) =>
            Results.Ok(await svc.SaveAsync([
                new() { Key = "aria2_uri", Value = req.Uri ?? "" },
                new() { Key = "aria2_secret", Value = req.Secret ?? "" },
            ])));

        g.MapPost("/setting/set_qbit", async (SetQbitReq req, ISettingService svc) =>
            Results.Ok(await svc.SaveAsync([
                new() { Key = "qbittorrent_url", Value = req.Url ?? "" },
                new() { Key = "qbittorrent_seedtime", Value = req.Seedtime ?? "" },
            ])));

        g.MapPost("/setting/set_transmission", async (SetTransmissionReq req, ISettingService svc) =>
            Results.Ok(await svc.SaveAsync([
                new() { Key = "transmission_uri", Value = req.Uri ?? "" },
                new() { Key = "transmission_seedtime", Value = req.Seedtime ?? "" },
            ])));

        g.MapPost("/setting/set_123_pan", async (SetTempDirReq req, ISettingService svc) =>
            Results.Ok(await svc.SaveAsync([
                new() { Key = "123_pan_temp_dir", Value = req.TempDir ?? "" },
            ])));

        g.MapPost("/setting/set_115", async (SetTempDirReq req, ISettingService svc) =>
            Results.Ok(await svc.SaveAsync([
                new() { Key = "115_temp_dir", Value = req.TempDir ?? "" },
            ])));

        g.MapPost("/setting/set_115_open", async (SetTempDirReq req, ISettingService svc) =>
            Results.Ok(await svc.SaveAsync([
                new() { Key = "115_open_temp_dir", Value = req.TempDir ?? "" },
            ])));

        g.MapPost("/setting/set_123_open", async (Set123OpenReq req, ISettingService svc) =>
            Results.Ok(await svc.SaveAsync([
                new() { Key = "123_open_temp_dir", Value = req.TempDir ?? "" },
                new() { Key = "123_open_callback_url", Value = req.CallbackUrl ?? "" },
            ])));

        g.MapPost("/setting/set_pikpak", async (SetTempDirReq req, ISettingService svc) =>
            Results.Ok(await svc.SaveAsync([
                new() { Key = "pikpak_temp_dir", Value = req.TempDir ?? "" },
            ])));

        g.MapPost("/setting/set_thunder", async (SetTempDirReq req, ISettingService svc) =>
            Results.Ok(await svc.SaveAsync([
                new() { Key = "thunder_temp_dir", Value = req.TempDir ?? "" },
            ])));

        g.MapPost("/setting/set_thunderx", async (SetTempDirReq req, ISettingService svc) =>
            Results.Ok(await svc.SaveAsync([
                new() { Key = "thunderx_temp_dir", Value = req.TempDir ?? "" },
            ])));

        g.MapPost("/setting/set_thunder_browser", async (SetTempDirReq req, ISettingService svc) =>
            Results.Ok(await svc.SaveAsync([
                new() { Key = "thunder_browser_temp_dir", Value = req.TempDir ?? "" },
            ])));

        // Mirrors Go router.go: POST /admin/setting/set_guangyapan (body { temp_dir }).
        g.MapPost("/setting/set_guangyapan", async (SetTempDirReq req, ISettingService svc) =>
            Results.Ok(await svc.SaveAsync([
                new() { Key = "guangyapan_temp_dir", Value = req.TempDir ?? "" },
            ])));

        // --- Meta management ---
        // Mirrors the frontend's Metas.tsx / AddOrEdit.tsx:
        //   GET    /admin/meta/list              -> { content, total }
        //   GET    /admin/meta/get?id=           -> Meta
        //   POST   /admin/meta/create            -> Meta
        //   POST   /admin/meta/update            -> {}
        //   POST   /admin/meta/delete?id=        -> {}
        g.MapGet("/meta/list", async (IMetaService svc) =>
        {
            var r = await svc.ListAsync();
            if (r.Code != 200 || r.Data is null) return Results.Ok(r);
            return Results.Ok(Resp<object>.Ok(new { content = r.Data, total = r.Data.Count }));
        });

        g.MapGet("/meta/get", async (long id, IMetaService svc) =>
            Results.Ok(await svc.GetByIdAsync(id)));

        g.MapPost("/meta/create", async (Meta meta, IMetaService svc) =>
            Results.Ok(await svc.CreateAsync(meta)));

        g.MapPost("/meta/update", async (Meta meta, IMetaService svc) =>
            Results.Ok(await svc.UpdateAsync(meta.Id, meta)));

        // Back-compat: /meta/save dispatches create vs update by Id.
        g.MapPost("/meta/save", async (Meta meta, IMetaService svc) =>
            meta.Id == 0
                ? Results.Ok(await svc.CreateAsync(meta))
                : Results.Ok(await svc.UpdateAsync(meta.Id, meta)));

        g.MapPost("/meta/delete", async (long id, IMetaService svc) =>
            Results.Ok(await svc.DeleteAsync(id)));

        // --- Scan ---
        // --- Scan management ---
        // POST /admin/scan/start — body { path, limit }. limit is a rate limit
        // (files/sec, 0 = unlimited); currently ignored by ScanService but accepted
        // for frontend compatibility.
        g.MapPost("/scan/start", async (ScanStartReq req, IScanService svc) =>
            Results.Ok(await svc.StartAsync(req.Path ?? "/", default)));

        // POST /admin/scan/stop — cancel a running scan.
        g.MapPost("/scan/stop", async (IScanService svc) =>
            Results.Ok(await svc.StopAsync()));

        // GET /admin/scan/progress — returns { obj_count, is_done } shape expected
        // by the frontend. is_done is true when no scan is running.
        g.MapGet("/scan/progress", async (IScanService svc) =>
        {
            var r = await svc.GetProgressAsync();
            if (r.Code != 200) return Results.Ok(r);
            var p = r.Data!;
            return Results.Ok(Resp<object>.Ok(new
            {
                obj_count = p.Scanned,
                is_done = p.State != "running",
            }));
        });

        // GET /admin/system/info — 管理台「关于」页的数据源（见 docs §38）。
        //
        // 放在 admin 组里而不是公开端点：里面有数据库文件路径、日志路径、挂载目录这类
        // 内部布局信息，对排查「前端是不是旧产物」「连的是哪个库」有用，但对匿名访客只是
        // 免费的情报。也因此**不返回**数据库口令（cfg.Database.Password 一个字节都不出去）。
        //
        // 字段名用 snake_case：与紧邻的 /index/progress、/scan/progress 同一族，前端
        // 直接照抄键名。注意全局 JsonNamingPolicy.CamelCase 对已是小写开头的键是**空操作**
        //（它只处理首字母大写的情况），所以 snake_case 能原样出去。
        g.MapGet("/system/info", async (AppConfiguration cfg, ILdapAuthenticator ldapAuth) =>
        {
            var distDir = TryFullPath(cfg.DistDir);
            DateTimeOffset? distBuiltAt = null;
            if (distDir is not null)
            {
                try
                {
                    var index = new FileInfo(Path.Combine(distDir, "index.html"));
                    if (index.Exists) distBuiltAt = new DateTimeOffset(index.LastWriteTimeUtc, TimeSpan.Zero);
                }
                catch (IOException) { /* 路径存在但读不了：当作「没有产物」处理 */ }
                catch (UnauthorizedAccessException) { }
            }

            var isSqlite = !cfg.Database.Type.Equals("postgres", StringComparison.OrdinalIgnoreCase)
                           && !cfg.Database.Type.Equals("postgresql", StringComparison.OrdinalIgnoreCase);
            var dbFile = isSqlite ? TryFullPath(cfg.Database.DBFile) : null;
            var startedAt = BuildInfo.ProcessStartedAtUtc();
            var now = DateTimeOffset.UtcNow;

            return Results.Ok(Resp<object>.Ok(new
            {
                version = BuildInfo.Version,
                tag = BuildInfo.Tag,
                commit = BuildInfo.Commit,
                configuration = BuildInfo.Configuration,
                built_at = BuildInfo.AssemblyBuiltAtUtc()?.ToString("O") ?? "",
                runtime = BuildInfo.Framework,
                os = BuildInfo.Os,
                architecture = BuildInfo.Architecture,
                processor_count = Environment.ProcessorCount,
                started_at = startedAt?.ToString("O") ?? "",
                uptime_seconds = startedAt is null ? -1 : (long)(now - startedAt.Value).TotalSeconds,
                server_time = now.ToString("O"),
                database = new
                {
                    type = isSqlite ? "sqlite" : "postgres",
                    // 口令绝不外泄；其余字段只用于回答「这台机器连的是哪个库」
                    file = dbFile ?? "",
                    host = isSqlite ? "" : cfg.Database.Host,
                    port = isSqlite ? 0 : cfg.Database.Port,
                    name = isSqlite ? "" : cfg.Database.Name,
                },
                paths = new
                {
                    data_dir = dbFile is null ? "" : (Path.GetDirectoryName(dbFile) ?? ""),
                    dist_dir = distDir ?? "",
                    // index.html 的写入时间 ≈ 前端产物的构建时间；与 built_at 一起看就能
                    // 判断「后端换了、前端还是旧的」这种最常见的部署事故
                    dist_built_at = distBuiltAt?.ToString("O") ?? "",
                    temp_dir = TryFullPath(cfg.TempDir) ?? "",
                    log_file = cfg.Log.Enable ? TryFullPath(cfg.Log.Name) ?? "" : "",
                    log_enabled = cfg.Log.Enable,
                },
                features = new
                {
                    s3 = cfg.S3.Enable,
                    ftp = cfg.FTP.Enable,
                    sftp = cfg.SFTP.Enable,
                    // LDAP 是否可用以「设置表开关 + 服务器地址」为准（与登录页同一口径），
                    // 不再只看 appsettings —— 否则设置页关掉后这里仍显示启用。
                    ldap = await ldapAuth.IsEnabledAsync(),
                    mcp = cfg.MCP.Enable,
                    search_index = cfg.SearchIndex,
                    max_connections = cfg.MaxConnections,
                },
            }));
        });

        // --- Search index management ---
        // POST /admin/index/build — body { paths, max_depth }. Full rebuild.
        // max_depth 缺省（<0）时取设置项 max_index_depth（默认 20），
        // 这样管理员在设置页调过的深度对前端「一键重建」也生效。
        g.MapPost("/index/build", async (IndexBuildReq req, ISearchService svc, ISettingService settings) =>
            Results.Ok(await svc.BuildIndexAsync(req.Paths ?? [], await ResolveIndexDepthAsync(req.MaxDepth, settings))));

        // POST /admin/index/update — body { paths, max_depth }. Incremental update.
        g.MapPost("/index/update", async (IndexBuildReq req, ISearchService svc, ISettingService settings) =>
            Results.Ok(await svc.UpdateIndexAsync(req.Paths ?? [], await ResolveIndexDepthAsync(req.MaxDepth, settings))));

        // POST /admin/index/stop — cancel a running index build.
        g.MapPost("/index/stop", async (ISearchService svc) =>
            Results.Ok(await svc.StopIndexAsync()));

        // POST /admin/index/clear — clear the index and reset progress.
        g.MapPost("/index/clear", async (ISearchService svc) =>
            Results.Ok(await svc.ClearIndexAsync()));

        // GET /admin/index/progress — returns { obj_count, is_done, last_done_time, error }
        // matching the frontend's Progress type.
        g.MapGet("/index/progress", async (ISearchService svc) =>
        {
            var r = await svc.GetProgressAsync();
            if (r.Code != 200) return Results.Ok(r);
            var p = r.Data!;
            return Results.Ok(Resp<object>.Ok(new
            {
                obj_count = p.Indexed,
                is_done = p.State != "running",
                last_done_time = p.LastDoneTime?.UtcDateTime.ToString("O") ?? "",
                error = p.Error ?? "",
            }));
        });

        // retain /admin/task API to ensure compatibility with legacy automation
        // scripts (mirrors Go router.go: _task(g.Group("/task")) under the admin group).
        g.MapGroup("/task").MapTaskRoutes();

        return app;
    }

    /// <summary>
    /// 解析索引深度：请求显式给了非负值就用它，否则读设置项 <c>max_index_depth</c>
    /// （默认 20，见 <c>DbInitializer.DefaultSettings</c>）。设置项读不出来时回退 20，
    /// 不让一次索引因为设置表异常而变成「无限深度全盘扫描」。
    /// </summary>
    private static async Task<int> ResolveIndexDepthAsync(int requested, ISettingService settings)
    {
        if (requested >= 0) return requested;
        const int fallback = 20;
        try
        {
            var resp = await settings.GetAsync("max_index_depth");
            if (resp.Code != RespCodes.Ok || resp.Data?.Value is null) return fallback;
            return int.TryParse(resp.Data.Value, out var depth) && depth >= 0 ? depth : fallback;
        }
        catch
        {
            return fallback;
        }
    }

    /// <summary>
    /// 把配置里的相对路径解析成绝对路径，失败返回 <c>null</c>。
    ///
    /// 存在的意义是 <see cref="Path.GetFullPath(string)"/> 会对非法字符/超长路径抛异常 ——
    /// 「关于」页只是展示信息，不该因为一个配错的 <c>TempDir</c> 让整页 500。
    /// </summary>
    private static string? TryFullPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Path.GetFullPath(path); }
        catch (ArgumentException) { return null; }
        catch (NotSupportedException) { return null; }
        catch (PathTooLongException) { return null; }
    }
}

/// <summary>重置内置管理员密码的请求体（<c>POST /admin/user/reset_admin_password</c>）。</summary>
public sealed class ResetAdminPasswordReq { public string Password { get; set; } = ""; }
/// <summary>启动扫描的请求体（<c>POST /admin/scan/start</c>）；Limit 为限速（文件/秒，0=不限）。</summary>
public sealed class ScanStartReq { public string? Path { get; set; } public double Limit { get; set; } }
/// <summary>构建/更新搜索索引的请求体（<c>POST /admin/index/build</c> 或 <c>/admin/index/update</c>）。</summary>
public sealed class IndexBuildReq
{
    public List<string>? Paths { get; set; }
    [JsonPropertyName("max_depth")]
    public int MaxDepth { get; set; } = -1;
}

// --- 离线下载工具配置请求 DTO（对应前端 Other.tsx） ---
/// <summary>aria2 配置体（<c>POST /admin/setting/set_aria2</c>）。</summary>
public sealed class SetAria2Req { public string? Uri { get; set; } public string? Secret { get; set; } }
/// <summary>qBittorrent 配置体（<c>POST /admin/setting/set_qbit</c>）。</summary>
public sealed class SetQbitReq { public string? Url { get; set; } public string? Seedtime { get; set; } }
/// <summary>Transmission 配置体（<c>POST /admin/setting/set_transmission</c>）。</summary>
public sealed class SetTransmissionReq { public string? Uri { get; set; } public string? Seedtime { get; set; } }
/// <summary>临时目录配置体（多个 set_xxx 共用）。</summary>
public sealed class SetTempDirReq { public string? TempDir { get; set; } }
/// <summary>123 云盘（开放平台）配置体（<c>POST /admin/setting/set_123_open</c>）。</summary>
public sealed class Set123OpenReq { public string? TempDir { get; set; } public string? CallbackUrl { get; set; } }
