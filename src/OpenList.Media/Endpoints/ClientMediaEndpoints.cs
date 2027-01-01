using Microsoft.Extensions.Caching.Memory;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Infrastructure.Transcode;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Media.Endpoints;

/// <summary>
/// 实验性 Jellyfin 兼容层（<c>/jellyfin</c>）：仅当启动时设置 <c>OPENLIST_JELLYFIN=1</c> 才注册路由。
/// <para>
/// 定位（0.9.3）：面向 Android TV 等 Jellyfin 客户端的**最小可用**协议子集 ——
/// 登录、媒体库、海报、详情、播放（直链 / 按需 HLS 转码）、外挂字幕、进度上报、收藏/已看、退出。
/// 认证完全沿用现有账号体系：登录走 <see cref="IAuthService"/>，双因素与禁用账号直接拒绝；
/// 令牌是登录时签发的 7 天内存会话（不落库，进程重启全部失效），改名 / 改密 / 启停双因素后自动失效。
/// 没有为兼容客户端放宽任何认证口径。
/// </para>
/// <para>
/// 诊断：每个请求只在 <see cref="JellyfinRequestLog"/> 里留「方法 + 脱敏路径（去 query）+ 状态码 + 耗时」，
/// 不记录 query（<c>api_key</c> 等）、请求头与正文。
/// </para>
/// </summary>
internal static partial class ClientMediaEndpoints
{
    /// <summary>Jellyfin 客户端信息（来自 Authorization 头里的 MediaBrowser 参数段）。</summary>
    private sealed record ClientInfo(string Client, string Device, string DeviceId, string Version)
    {
        private static readonly Regex ParamPattern = new(
            "(?<key>[A-Za-z][A-Za-z0-9_-]*)\\s*=\\s*(?:\"(?<quoted>[^\"]*)\"|(?<bare>[^,\\s]+))",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static ClientInfo From(HttpRequest request)
        {
            var client = "";
            var device = "";
            var deviceId = "";
            var version = "";
            var auth = request.Headers.Authorization.ToString();
            if (string.IsNullOrWhiteSpace(auth)) auth = request.Headers["X-Emby-Authorization"].ToString();
            if (!string.IsNullOrWhiteSpace(auth))
            {
                try
                {
                    foreach (Match match in ParamPattern.Matches(auth))
                    {
                        var key = match.Groups["key"].Value;
                        var value = match.Groups["quoted"].Success ? match.Groups["quoted"].Value : match.Groups["bare"].Value;
                        if (key.Equals("Client", StringComparison.OrdinalIgnoreCase)) client = value;
                        else if (key.Equals("Device", StringComparison.OrdinalIgnoreCase)) device = value;
                        else if (key.Equals("DeviceId", StringComparison.OrdinalIgnoreCase)) deviceId = value;
                        else if (key.Equals("Version", StringComparison.OrdinalIgnoreCase)) version = value;
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                    // 异常头不参与鉴权，解析失败就按空客户端信息处理。
                }
            }
            if (client.Length == 0) client = request.Headers["X-Emby-Client"].ToString();
            if (device.Length == 0) device = request.Headers["X-Emby-Device-Name"].ToString();
            if (deviceId.Length == 0) deviceId = request.Headers["X-Emby-Device-Id"].ToString();
            if (version.Length == 0) version = request.Headers["X-Emby-Client-Version"].ToString();
            return new ClientInfo(Cut(client, 100), Cut(device, 120), Cut(deviceId, 120), Cut(version, 64));
        }
    }

    private sealed class LoginInput
    {
        public string? Username { get; set; }
        public string? Pw { get; set; }
    }

    private sealed record DirectProfile(string? Type, string? Container, string? VideoCodec, string? AudioCodec);
    private sealed record ClientProfile(List<DirectProfile>? DirectPlayProfiles);

    private sealed class PlaybackInfoInput
    {
        public ClientProfile? DeviceProfile { get; set; }
        public long? MaxStreamingBitrate { get; set; }
        public string? MediaSourceId { get; set; }
        public int? AudioStreamIndex { get; set; }
        public int? SubtitleStreamIndex { get; set; }
        public bool? EnableDirectPlay { get; set; }
        public bool? EnableDirectStream { get; set; }
        public bool? EnableTranscoding { get; set; }
        public long? StartTimeTicks { get; set; }
        public string? UserId { get; set; }
    }

    private sealed class PlaybackReport
    {
        public string? ItemId { get; set; }
        public string? MediaSourceId { get; set; }
        public string? PlaySessionId { get; set; }
        public long? PositionTicks { get; set; }
        public bool? IsPaused { get; set; }
        public bool? IsMuted { get; set; }
        public string? PlayMethod { get; set; }
        public int? AudioStreamIndex { get; set; }
        public int? SubtitleStreamIndex { get; set; }
        public long? VolumeLevel { get; set; }
        public bool? CanSeek { get; set; }
        public int? PlaybackRate { get; set; }
    }

    private readonly record struct IncludeFilter(bool All, List<MediaLibraryType> Types, bool Episodes);

    private const int SubtitleIndexBase = 1000;
    private const string ViewerKey = "jellyfin.viewer";
    private const string TokenKey = "jellyfin.token";

    private static readonly JsonSerializerOptions Wire = new() { PropertyNamingPolicy = null };
    private static readonly JsonSerializerOptions WireIn = new() { PropertyNameCaseInsensitive = true };
    private static readonly FileExtensionContentTypeProvider Mime = new();

    private static readonly Regex EpisodePattern = new(
        @"[Ss](?<s>\d{1,2})[ ._\-]*[Ee][Pp]?(?<e>\d{1,3})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex CnEpisodePattern = new(
        @"第\s*(?<e>\d{1,3})\s*[集话話]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex CnSeasonPattern = new(
        @"第\s*(?<s>[0-9一二三四五六七八九十两]+)\s*季",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex EpisodeWordPattern = new(
        @"(?i)(?:^|[^a-z])EP?(?<e>\d{1,3})(?:[^0-9]|$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex LooseNumberPattern = new(
        @"(?:^|[\s._\-\[\(])(?<e>\d{1,3})(?=[\s._\-\]\)]|$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex LanguagePattern = new(
        @"(?:^|[._\-\s\[\(])(?<lang>zh|chs|cht|chi|zho|en|eng|ja|jp|jpn|ko|kor|fre|fra|fr|ger|deu|de|spa|es|rus|ru)(?=[._\-\s\]\)]|$)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly string ServerId = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
        Environment.MachineName + AppContext.BaseDirectory)))[..32];

    private static IResult Json(object value) => Results.Json(value, Wire);

    private static string Id(char type, long value) => type + value.ToString("x31");

    private static long Parse(string? value, char type)
    {
        if (string.IsNullOrEmpty(value)) return 0;
        return Guid.TryParse(value, out var id) && id.ToString("N")[0] == type &&
               long.TryParse(id.ToString("N").AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var n) && n > 0
            ? n
            : 0;
    }

    private static User Viewer(HttpContext ctx) => (User)ctx.Items[ViewerKey]!;

    private static string Cut(string? value, int max)
    {
        var text = (value ?? "").Trim();
        return text.Length <= max ? text : text[..max];
    }

    private static string Stamp(User user) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        user.Username + "\n" + user.PasswordHash + "\n" + user.Password + "\n" + user.TwoFactorEnabled)));

    private static string Token(HttpRequest request)
    {
        // Some clients present the same device credential in both a header
        // and a URL; conflicting values must not silently choose an account.
        var tokens=new List<string>();
        void Add(string token){if(token.Length!=0)tokens.Add(token);}
        foreach(var name in new[]{"X-Emby-Token","X-MediaBrowser-Token"})
            foreach(var value in request.Headers[name])Add(value??"");
        foreach(var value in request.Query["api_key"])Add(value??"");
        foreach(var name in new[]{"Authorization","X-Emby-Authorization"})
        foreach(var value in request.Headers[name])
        {
            var auth=value??"";
            var token=Regex.Match(auth,"Token=\"([a-f0-9]{64})\"",RegexOptions.IgnoreCase,TimeSpan.FromMilliseconds(50)).Groups[1].Value;
            if(token.Length==0)
                token=Regex.Match(auth,"^Bearer\\s+([a-f0-9]{64})$",RegexOptions.IgnoreCase,TimeSpan.FromMilliseconds(50)).Groups[1].Value;
            Add(token);
        }
        return tokens.Count>0&&tokens[0].Length==64&&tokens[0].All(c=>char.IsAsciiHexDigit(c))&&
            tokens.All(t=>string.Equals(t,tokens[0],StringComparison.Ordinal))?tokens[0]:"";
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpRequest request, CancellationToken ct) where T : class
    {
        try
        {
            if (request.ContentLength == 0) return null;
            return await JsonSerializer.DeserializeAsync<T>(request.Body, WireIn, ct);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static List<string> SplitCsv(string? raw) => string.IsNullOrWhiteSpace(raw)
        ? []
        : raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static string BuildQueryString(IEnumerable<KeyValuePair<string, string?>> pairs)
    {
        var parts = pairs
            .Where(p => !string.IsNullOrEmpty(p.Value))
            .Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value!)}")
            .ToList();
        return parts.Count == 0 ? "" : "?" + string.Join("&", parts);
    }

    internal static void MapClientMedia(this IEndpointRouteBuilder app)
    {
        if (Environment.GetEnvironmentVariable("OPENLIST_JELLYFIN") != "1") return;
        // 记录到进程内状态，管理台据此显示「已开启」；开关关闭时不注册任何 /jellyfin 路由。
        app.ServiceProvider.GetRequiredService<JellyfinCompatState>().MarkEnabled();

        var root = app.MapGroup("/jellyfin").AllowAnonymous();
        root.AddEndpointFilter(LogRequest);


        // ---- 公共端点（无需令牌）----
        root.MapGet("/System/Info/Public", () => Json(ServerInfo()));
        root.MapGet("/System/Ping", () => Results.Text("OK", "text/plain"));
        root.MapGet("/Users/Public", () => Json(Array.Empty<object>()));
        root.MapGet("/Branding/Configuration", () => Json(new { LoginDisclaimer = "", CustomCss = "", SplashscreenEnabled = false }));
        root.MapPost("/Users/AuthenticateByName", (HttpContext ctx, IAuthService auth, IUserService users, JellyfinSessionStore sessions, CancellationToken ct) =>
            Authenticate(ctx, auth, users, sessions, ct));
        // 退出：无令牌也返回 204（客户端登出时旧令牌可能刚刚失效）；有令牌则立即移除。
        root.MapPost("/Sessions/Logout", (HttpContext ctx, JellyfinSessionStore sessions) =>
        {
            var token=Token(ctx.Request);
            RevokeOnDeviceLogout(ctx,token);
            sessions.Remove(token);
            return Results.NoContent();
        });

        // ---- 需要设备令牌 ----
        var g = root.MapGroup("");
        g.AddEndpointFilter(AuthenticateRequest);
        g.AddEndpointFilter(LegacyPublicationFilter);
        g.AddEndpointFilter(async (context, next) =>
        {
            var db = context.HttpContext.RequestServices.GetService<OpenListDbContext>();
            if (db != null) db.FilterMediaDisplay = true;
            return await next(context);
        });

        g.MapGet("/System/Info", () => Json(ServerInfo()));
        g.MapGet("/Users/Me", (HttpContext ctx) => Json(Account(Viewer(ctx))));
        g.MapGet("/Users/{userId}", (string userId, HttpContext ctx) =>
        {
            var user = Viewer(ctx);
            return Parse(userId, 'a') == user.Id ? Json(Account(user)) : Results.NotFound();
        });
        g.MapPost("/Sessions/Capabilities", () => Results.NoContent());
        g.MapPost("/Sessions/Capabilities/Full", () => Results.NoContent());
        g.MapMethods("/DisplayPreferences/{**id}", ["GET", "POST"], (string id, HttpContext ctx, JellyfinPreferenceStore prefs, CancellationToken ct) =>
            DisplayPreferences(id, ctx, prefs, ct));

        g.MapGet("/UserViews", (HttpContext ctx, IMediaLibraryService libs, CancellationToken ct) => Views(ctx, libs, ct));
        g.MapGet("/Users/{userId}/Views", (HttpContext ctx, IMediaLibraryService libs, CancellationToken ct) => Views(ctx, libs, ct));
        g.MapGet("/Items", (HttpContext ctx, IMediaLibraryService libs, IUserMediaStateService states, IUserMediaFileStateService files, CancellationToken ct) =>
            Browse(ctx, libs, states, files, ct));
        g.MapGet("/Users/{userId}/Items", (HttpContext ctx, IMediaLibraryService libs, IUserMediaStateService states, IUserMediaFileStateService files, CancellationToken ct) =>
            Browse(ctx, libs, states, files, ct));
        g.MapGet("/UserItems/Resume", (HttpContext ctx, IMediaLibraryService libs, IUserMediaStateService states, IUserMediaFileStateService files, CancellationToken ct) =>
            Browse(ctx, libs, states, files, ct));
        g.MapGet("/Users/{userId}/Items/Resume", (HttpContext ctx, IMediaLibraryService libs, IUserMediaStateService states, IUserMediaFileStateService files, CancellationToken ct) =>
            Browse(ctx, libs, states, files, ct));
        g.MapGet("/Items/{id}", (string id, HttpContext ctx, IMediaLibraryService libs, IUserMediaStateService states, IUserMediaFileStateService files, OpenListDbContext db, CancellationToken ct) =>
            ItemDetail(id, ctx, libs, states, files, db, ct));
        g.MapGet("/Users/{userId}/Items/{id}", (string id, HttpContext ctx, IMediaLibraryService libs, IUserMediaStateService states, IUserMediaFileStateService files, OpenListDbContext db, CancellationToken ct) =>
            ItemDetail(id, ctx, libs, states, files, db, ct));

        g.MapGet("/Shows/NextUp", (HttpContext ctx, IMediaLibraryService libs, IUserMediaFileStateService files, CancellationToken ct) =>
            NextUp(ctx, libs, files, ct));
        g.MapGet("/Shows/{id}/Seasons", (string id, HttpContext ctx, IMediaLibraryService libs, IUserMediaStateService states, IUserMediaFileStateService files, CancellationToken ct) =>
            Seasons(id, ctx, libs, states, files, ct));
        g.MapGet("/Shows/{id}/Episodes", (string id, HttpContext ctx, IMediaLibraryService libs, IUserMediaStateService states, IUserMediaFileStateService files, CancellationToken ct) =>
            Episodes(id, ctx, libs, states, files, ct));

        g.MapGet("/Items/{id}/Images/{kind}", (string id, string kind, HttpContext ctx, IMediaLibraryService libs, IFileSystemService fs, OpenListDbContext db, CancellationToken ct) =>
            Image(id, kind, ctx, libs, fs, db, ct));
        g.MapGet("/Items/{id}/Images/{kind}/{index:int}", (string id, string kind, HttpContext ctx, IMediaLibraryService libs, IFileSystemService fs, OpenListDbContext db, CancellationToken ct) =>
            Image(id, kind, ctx, libs, fs, db, ct));

        g.MapMethods("/Items/{id}/PlaybackInfo", ["GET", "POST"], (string id, HttpContext ctx, IMediaLibraryService libs, ISubtitleService subs, PlaybackService playback, VideoTranscodeService transcodes, OpenListDbContext db, CancellationToken ct) =>
            PlaybackInfo(id, ctx, libs, subs, playback, transcodes, db, ct));
        g.MapMethods("/Users/{userId}/Items/{id}/PlaybackInfo", ["GET", "POST"], (string id, HttpContext ctx, IMediaLibraryService libs, ISubtitleService subs, PlaybackService playback, VideoTranscodeService transcodes, OpenListDbContext db, CancellationToken ct) =>
            PlaybackInfo(id, ctx, libs, subs, playback, transcodes, db, ct));

        g.MapMethods("/Videos/{id}/stream", ["GET", "HEAD"], (string id, HttpContext ctx, IMediaLibraryService libs, MountService mount, OpenListDbContext db, CancellationToken ct) =>
            Stream(id, ctx, libs, mount, db, ct));
        g.MapMethods("/Videos/{id}/stream.{container}", ["GET", "HEAD"], (string id, HttpContext ctx, IMediaLibraryService libs, MountService mount, OpenListDbContext db, CancellationToken ct) =>
            Stream(id, ctx, libs, mount, db, ct));
        g.MapGet("/Videos/{id}/main.m3u8", (string id, HttpContext ctx, IMediaLibraryService libs, VideoTranscodeService transcodes, OpenListDbContext db, CancellationToken ct) =>
            HlsPlaylist(id, ctx, libs, transcodes, db, ct));
        g.MapGet("/Videos/{id}/master.m3u8", (string id, HttpContext ctx, IMediaLibraryService libs, VideoTranscodeService transcodes, OpenListDbContext db, CancellationToken ct) =>
            HlsPlaylist(id, ctx, libs, transcodes, db, ct));
        g.MapGet("/Videos/{id}/hls/{segment}", (string id, string segment, HttpContext ctx, IMediaLibraryService libs, VideoTranscodeService transcodes, OpenListDbContext db, CancellationToken ct) =>
            HlsSegment(id, segment, ctx, libs, transcodes, db, ct));
        g.MapGet("/Videos/{id}/{mediaSourceId}/Subtitles/{index}/Stream.{ext}", (string id, string mediaSourceId, string index, string ext, HttpContext ctx, IMediaLibraryService libs, ISubtitleService subs, OpenListDbContext db, CancellationToken ct) =>
            SubtitleStream(id, mediaSourceId, index, ctx, libs, subs, db, ct));
        g.MapGet("/Videos/{id}/Subtitles/{index}/Stream.{ext}", (string id, string index, string ext, HttpContext ctx, IMediaLibraryService libs, ISubtitleService subs, OpenListDbContext db, CancellationToken ct) =>
            SubtitleStream(id, null, index, ctx, libs, subs, db, ct));

        g.MapPost("/Sessions/Playing", (HttpContext ctx, IMediaLibraryService libs, IUserMediaStateService states, IUserMediaFileStateService files, OpenListDbContext db, CancellationToken ct) =>
            ApplyReport(ctx, false, libs, states, files, db, ct));
        g.MapPost("/Sessions/Playing/Progress", (HttpContext ctx, IMediaLibraryService libs, IUserMediaStateService states, IUserMediaFileStateService files, OpenListDbContext db, CancellationToken ct) =>
            ApplyReport(ctx, false, libs, states, files, db, ct));
        g.MapPost("/Sessions/Playing/Stopped", (HttpContext ctx, IMediaLibraryService libs, IUserMediaStateService states, IUserMediaFileStateService files, OpenListDbContext db, CancellationToken ct) =>
            ApplyReport(ctx, true, libs, states, files, db, ct));
        g.MapPost("/Sessions/Playing/Ping", () => Results.NoContent());

        g.MapMethods("/UserFavoriteItems/{id}", ["POST", "DELETE"], (string id, HttpContext ctx, IMediaLibraryService libs, IUserMediaStateService states, OpenListDbContext db, CancellationToken ct) =>
            Favorite(id, ctx, libs, states, db, ct));
        g.MapMethods("/Users/{userId}/FavoriteItems/{id}", ["POST", "DELETE"], (string id, HttpContext ctx, IMediaLibraryService libs, IUserMediaStateService states, OpenListDbContext db, CancellationToken ct) =>
            Favorite(id, ctx, libs, states, db, ct));
        g.MapMethods("/UserPlayedItems/{id}", ["POST", "DELETE"], (string id, HttpContext ctx, IMediaLibraryService libs, IUserMediaStateService states, IUserMediaFileStateService files, OpenListDbContext db, CancellationToken ct) =>
            Played(id, ctx, libs, states, files, db, ct));
        g.MapMethods("/Users/{userId}/PlayedItems/{id}", ["POST", "DELETE"], (string id, HttpContext ctx, IMediaLibraryService libs, IUserMediaStateService states, IUserMediaFileStateService files, OpenListDbContext db, CancellationToken ct) =>
            Played(id, ctx, libs, states, files, db, ct));

        MapProtectedClient(app,root);
        root.Map("/{**unmatched}", () => Results.NotFound());
    }

    // ------------------------------------------------------------------ 过滤器

    /// <summary>
    /// 请求诊断日志：在响应完成后记一条，只含方法、脱敏路径（<see cref="HttpRequest.Path"/> 天然不含 query）、
    /// 状态码与耗时。失败步骤即 <c>Status &gt;= 400</c> 的条目。
    /// </summary>
    private static async ValueTask<object?> LogRequest(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var ctx = context.HttpContext;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        ctx.Response.OnCompleted(() =>
        {
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var path = ctx.Request.Path.Value;
            var log = ctx.RequestServices.GetService<JellyfinRequestLog>();
            log?.Add(new JellyfinRequestEntry(
                DateTimeOffset.UtcNow,
                ctx.Request.Method,
                string.IsNullOrEmpty(path) ? "/" : path,
                ctx.Response.StatusCode,
                Math.Round(elapsed, 1)));
            return Task.CompletedTask;
        });
        return await next(context);
    }

    private const string LegacyPublicationKey = "jellyfin-legacy-publication";
    private static JellyfinLegacyPublicationScope? LegacyScope(HttpContext ctx) =>
        ctx.Items.TryGetValue(LegacyPublicationKey,out var value)?value as JellyfinLegacyPublicationScope:null;
    private static bool IsStaleDeviceSession(HttpContext ctx,long userId,DateTimeOffset createdAt) =>
        ctx.RequestServices.GetRequiredService<GlobalTokenEpoch>().IsStale(createdAt.UtcDateTime)||
        ctx.RequestServices.GetRequiredService<UserTokenCutoffRegistry>().IsStale(userId,createdAt.UtcDateTime);

    private static async Task<User?> CurrentDeviceUserAsync(HttpContext ctx)
    {
        var token=Token(ctx.Request);
        var sessions=ctx.RequestServices.GetRequiredService<JellyfinSessionStore>();
        if(!sessions.TryGet(token,out var session))return null;
        var user=(await ctx.RequestServices.GetRequiredService<IUserService>().GetAsync(session.UserId,ctx.RequestAborted)).Data;
        if(user==null||user.Disabled||user.TwoFactorEnabled||Stamp(user)!=session.Stamp||
            IsStaleDeviceSession(ctx,session.UserId,session.CreatedAt))
        { sessions.Remove(token);return null; }
        return user;
    }

    // Authenticate independently before the mixed-publication guard. Hold the
    // read and maintenance permits until the actual IResult has sent its bytes.
    private static async ValueTask<object?> LegacyPublicationFilter(EndpointFilterInvocationContext context,EndpointFilterDelegate next)
    {
        var http=context.HttpContext;
        var services=http.RequestServices;
        if(services.GetService<ContentPublicationRuntime>()?.IsolatedEnabled!=true)return await next(context);
        var db=services.GetRequiredService<OpenListDbContext>();
        var mount=services.GetRequiredService<MountService>();
        using var permit=services.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
        using var lease=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        if(lease==null)return Results.StatusCode(503);
        try
        {
            var current=await CurrentDeviceUserAsync(http);
            if(current==null)return Results.Unauthorized();
            http.Items[ViewerKey]=current;
            var scope=await LibraryRootDraftEndpoints.CaptureJellyfinLegacyScopeAsync(db,mount,http.RequestAborted);
            if(scope==null)return Results.StatusCode(503);
            scope.Apply(db);
            http.Items[LegacyPublicationKey]=scope;
            http.Response.OnStarting(()=>
            {
                http.Response.Headers.CacheControl="no-store";
                http.Response.Headers["Referrer-Policy"]="no-referrer";
                return Task.CompletedTask;
            });
            var result=await next(context);
            if(result is not IResult response)return Results.StatusCode(503);
            await response.ExecuteAsync(http);
            return Results.Empty;
        }
        catch(Exception ex) when(ex is not OperationCanceledException and not OutOfMemoryException&&!http.Response.HasStarted)
        {return Results.StatusCode(503);}
    }

    private static async Task<List<MediaFile>> LegacyFilesAsync(HttpContext ctx,MediaItem item,
        IMediaLibraryService libs,User user,CancellationToken ct)
    {
        var files=(await libs.ListItemFilesAsync(item.Id,user,ct)).Data??[];
        var scope=LegacyScope(ctx);
        if(scope?.Mixed!=true||item.GraphManaged==true)return files;
        if(files.Count>1024)return [];
        return files.Where(f=>scope.CanRead(item.LibraryId,f.Path,user)).ToList();
    }

    private static List<ItemSubtitleFile> MatchingSubtitles(HttpContext ctx,MediaItem item,MediaFile file,
        IEnumerable<ItemSubtitleFile> all,User user)
    {
        var scope=LegacyScope(ctx);
        var candidates=all.Where(s=>s.VideoPath==null||string.Equals(s.VideoPath,file.Path,StringComparison.Ordinal));
        if(ctx.RequestServices.GetService<MediaGraphConsumerRuntime>()?.IsolatedEnabled==true) candidates=candidates.Where(s=>string.Equals(s.VideoPath,file.Path,StringComparison.Ordinal));
        if(scope?.Mixed==true&&item.GraphManaged!=true)
        {
            static string Dir(string p)=>p[..Math.Max(0,p.LastIndexOf('/'))];
            candidates=candidates.Take(1024).Where(s=>Dir(s.Path)==Dir(file.Path)&&scope.CanRead(item.LibraryId,s.Path,user));
        }
        return candidates.ToList();
    }

    private static async ValueTask<object?> AuthenticateRequest(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var ctx = context.HttpContext;
        var token = Token(ctx.Request);
        var user=await CurrentDeviceUserAsync(ctx);
        if(user==null)return Results.Unauthorized();
        if(ctx.Request.RouteValues.TryGetValue("userId",out var requested)&&
            Parse(requested?.ToString(),'a')!=user.Id)return Results.NotFound();
        ctx.Items[ViewerKey] = user;
        ctx.Items[TokenKey] = token;
        return await next(context);
    }

    // ------------------------------------------------------------------ 认证 / 账号

    private static async Task<IResult> Authenticate(HttpContext ctx, IAuthService auth, IUserService users, JellyfinSessionStore sessions, CancellationToken ct)
    {
        var input = await ReadJsonAsync<LoginInput>(ctx.Request, ct);
        if (input is null || string.IsNullOrWhiteSpace(input.Username) || string.IsNullOrEmpty(input.Pw))
            return Results.Unauthorized();
        var issuedAt=DateTimeOffset.UtcNow;
        var result = await auth.LoginAsync(input.Username, input.Pw, null, ct);
        if (result.Code != 200 || string.IsNullOrEmpty(result.Data)) return Results.Unauthorized();
        var user = (await users.GetByNameAsync(input.Username, ct)).Data;
        if (user is null || user.Disabled || user.TwoFactorEnabled || IsStaleDeviceSession(ctx,user.Id,issuedAt)) return Results.Unauthorized();

        var client = ClientInfo.From(ctx.Request);
        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        sessions.Add(key, new JellyfinSession(
            user.Id, Stamp(user), client.Client, client.Device, client.DeviceId, client.Version, issuedAt));
        var sessionId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        return Json(new
        {
            AccessToken = key,
            ServerId,
            User = Account(user),
            SessionInfo = new
            {
                Id = sessionId,
                UserId = Id('a', user.Id),
                UserName = user.Username,
                Client = client.Client,
                DeviceName = client.Device,
                DeviceId = client.DeviceId,
                ApplicationVersion = client.Version,
                ServerId,
                IsActive = true,
                SupportsRemoteControl = false,
                PlayState = new { CanSeek = true, IsPaused = false, IsMuted = false, VolumeLevel = 100, PlayMethod = "DirectPlay" },
            },
        });
    }

    private static object Account(User user) => new
    {
        Id = Id('a', user.Id),
        Name = user.Username,
        ServerId,
        HasPassword = true,
        HasConfiguredPassword = true,
        HasConfiguredEasyPassword = false,
        EnableAutoLogin = false,
        Policy = new
        {
            IsAdministrator = user.IsAdmin(),
            IsHidden = false,
            EnableAllFolders = true,
            EnabledFolders = Array.Empty<string>(),
            EnableRemoteAccess = true,
            EnableMediaPlayback = true,
            EnableAudioPlaybackTranscoding = true,
            EnableVideoPlaybackTranscoding = true,
            EnablePlaybackRemuxing = true,
            EnableContentDownloading = false,
            EnableSyncTranscoding = false,
            EnablePublicSharing = false,
        },
        Configuration = new
        {
            PlayDefaultAudioTrack = true,
            DisplayMissingEpisodes = false,
            SubtitleMode = "Default",
            EnableLocalPassword = false,
        },
    };

    private static object ServerInfo()
    {
        var (version, _) = JellyfinCompatService.ServerBuild;
        return new
        {
            Id = ServerId,
            ServerName = "OpenList.Net",
            ProductName = "OpenList.Net",
            Version = version,
            StartupWizardCompleted = true,
            OperatingSystem = Environment.OSVersion.ToString(),
            OperatingSystemDisplayName = Environment.OSVersion.VersionString,
            HasPendingRestart = false,
            IsShuttingDown = false,
            SupportsLibraryMonitor = false,
            LocalAddress = (string?)null,
            WanAddress = (string?)null,
            WebPath = "/jellyfin",
        };
    }

    // ------------------------------------------------------------------ 通用 DTO

    private static Dictionary<string, string> ImageTags(MediaItem item)
        => item.PosterPath is null && item.PosterAvailable!=true ? new() : new() { ["Primary"] = item.Id.ToString() };

    private static string[] BackdropTags(MediaItem item)
        => item.BackdropPath is null && item.BackdropAvailable!=true ? [] : [item.Id.ToString()];

    private static double? PrimaryAspect(MediaItem item)
        => item.PosterPath is null && item.PosterAvailable!=true ? null : 0.6666666666666666;

    private static object UserData(UserMediaState? state, int? unplayed = null) => new
    {
        Played = state?.Watched ?? false,
        IsFavorite = state?.Favorite ?? false,
        PlaybackPositionTicks = (state?.ProgressSeconds ?? 0) * TimeSpan.TicksPerSecond,
        PlayCount = state?.PlayCount ?? 0,
        LastPlayedDate = state?.LastPlayedAt,
        PlayedPercentage = state?.LeaveRatio is { } ratio ? Math.Round(ratio * 100d, 1) : (double?)null,
        UnplayedItemCount = unplayed,
    };

    private static object ItemData(UserMediaState state) => new
    {
        Played = state.Watched,
        IsFavorite = state.Favorite,
        PlayCount = state.PlayCount,
        PlaybackPositionTicks = state.ProgressSeconds * TimeSpan.TicksPerSecond,
        LastPlayedDate = state.LastPlayedAt,
        PlayedPercentage = state.LeaveRatio is { } ratio ? Math.Round(ratio * 100d, 1) : (double?)null,
    };

    private static object LibraryItem(MediaLibrary library) => new
    {
        Id = Id('b', library.Id),
        ServerId,
        Name = library.Name,
        Type = "CollectionFolder",
        CollectionType = library.Type switch
        {
            MediaLibraryType.Movie => "movies",
            MediaLibraryType.TvShow => "tvshows",
            // 番号库在 Jellyfin 客户端侧按电影集展示（单片、非剧集）
            MediaLibraryType.Code => "movies",
            _ => "mixed",
        },
        IsFolder = true,
        ImageTags = new Dictionary<string, string>(),
        BackdropImageTags = Array.Empty<string>(),
        UserData = new { Played = false, IsFavorite = false, PlaybackPositionTicks = 0L, PlayCount = 0, UnplayedItemCount = (int?)null },
    };

    private static object Card(MediaItem item, UserMediaState? state) => item.Type == MediaLibraryType.TvShow
        ? new
        {
            Id = Id('c', item.Id),
            ServerId,
            Name = item.Title,
            OriginalTitle = item.OriginalTitle,
            Type = "Series",
            MediaType = "Video",
            IsFolder = true,
            ProductionYear = item.Year,
            Overview = item.Overview,
            Genres = item.Genres.ToArray(),
            CommunityRating = item.Rating,
            ParentId = Id('b', item.LibraryId),
            ImageTags = ImageTags(item),
            BackdropImageTags = BackdropTags(item),
            PrimaryImageAspectRatio = PrimaryAspect(item),
            UserData = UserData(state),
        }
        : new
        {
            Id = Id('c', item.Id),
            ServerId,
            Name = item.Title,
            OriginalTitle = item.OriginalTitle,
            Type = "Movie",
            MediaType = "Video",
            IsFolder = false,
            ProductionYear = item.Year,
            Overview = item.Overview,
            Genres = item.Genres.ToArray(),
            CommunityRating = item.Rating,
            ParentId = Id('b', item.LibraryId),
            ImageTags = ImageTags(item),
            BackdropImageTags = BackdropTags(item),
            PrimaryImageAspectRatio = PrimaryAspect(item),
            UserData = UserData(state),
        };

    private static object MovieCard(MediaItem item, UserMediaState? state, IReadOnlyList<MediaFile> files)
    {
        long? runtime = null;
        if (files.Count > 0 && files[0].DurationSeconds is { } seconds && seconds > 0)
            runtime = seconds * TimeSpan.TicksPerSecond;
        return new
        {
            Id = Id('c', item.Id),
            ServerId,
            Name = item.Title,
            OriginalTitle = item.OriginalTitle,
            Type = "Movie",
            MediaType = "Video",
            IsFolder = false,
            ProductionYear = item.Year,
            Overview = item.Overview,
            Genres = item.Genres.ToArray(),
            CommunityRating = item.Rating,
            RunTimeTicks = runtime,
            MediaSourceCount = files.Count,
            ParentId = Id('b', item.LibraryId),
            ImageTags = ImageTags(item),
            BackdropImageTags = BackdropTags(item),
            PrimaryImageAspectRatio = PrimaryAspect(item),
            UserData = UserData(state),
        };
    }

    private static object SeriesCard(MediaItem item, UserMediaState? state, int childCount, int unplayed) => new
    {
        Id = Id('c', item.Id),
        ServerId,
        Name = item.Title,
        OriginalTitle = item.OriginalTitle,
        Type = "Series",
        MediaType = "Video",
        IsFolder = true,
        ProductionYear = item.Year,
        Overview = item.Overview,
        Genres = item.Genres.ToArray(),
        CommunityRating = item.Rating,
        ChildCount = childCount,
        RecursiveItemCount = childCount,
        ParentId = Id('b', item.LibraryId),
        ImageTags = ImageTags(item),
        BackdropImageTags = BackdropTags(item),
        PrimaryImageAspectRatio = PrimaryAspect(item),
        UserData = UserData(state, Math.Max(0, unplayed)),
    };

    private static string SeasonId(long itemId, int season) => Id('s', itemId * 1000L + Math.Clamp(season, 0, 999));

    private static bool TryParseSeason(string? value, out long itemId, out int season)
    {
        itemId = 0;
        season = 1;
        var packed = Parse(value, 's');
        if (packed <= 0) return false;
        itemId = packed / 1000;
        season = (int)(packed % 1000);
        return itemId > 0;
    }

    private static object EpisodeCard(MediaItem series, MediaFile file, UserMediaFileState? fileState, bool favorite, int season, int episode) => new
    {
        Id = Id('d', file.Id),
        ServerId,
        Name = Path.GetFileNameWithoutExtension(file.Path),
        Type = "Episode",
        MediaType = "Video",
        IsFolder = false,
        SeriesId = Id('c', series.Id),
        SeriesName = series.Title,
        SeasonId = SeasonId(series.Id, season),
        ParentIndexNumber = season,
        IndexNumber = episode,
        ParentBackdropItemId = series.BackdropPath is null && series.BackdropAvailable!=true ? null : Id('c', series.Id),
        ParentBackdropImageTags = BackdropTags(series),
        RunTimeTicks = file.DurationSeconds is { } seconds && seconds > 0 ? seconds * TimeSpan.TicksPerSecond : (long?)null,
        ImageTags = ImageTags(series),
        BackdropImageTags = Array.Empty<string>(),
        UserData = new
        {
            Played = fileState?.Watched ?? false,
            IsFavorite = favorite,
            PlaybackPositionTicks = (fileState?.PositionSeconds ?? 0) * TimeSpan.TicksPerSecond,
            PlayCount = 0,
            LastPlayedDate = fileState?.LastPlayedAt,
        },
    };

    // ------------------------------------------------------------------ 视图 / 浏览

    private static async Task<IResult> Views(HttpContext ctx, IMediaLibraryService libs, CancellationToken ct)
    {
        var list = (await libs.ListAsync(Viewer(ctx), ct)).Data ?? [];
        return Json(new
        {
            Items = list.Select(LibraryItem).ToArray(),
            TotalRecordCount = list.Count,
            StartIndex = 0,
        });
    }

    private static IncludeFilter ParseInclude(string? include)
    {
        if (string.IsNullOrWhiteSpace(include)) return new IncludeFilter(true, [], false);
        var types = new List<MediaLibraryType>();
        var episodes = false;
        foreach (var token in SplitCsv(include))
        {
            if (token.Equals("Movie", StringComparison.OrdinalIgnoreCase))
            {
                types.Add(MediaLibraryType.Movie);
                // 番号条目在客户端侧就是电影形态，请求 Movie 时一并返回
                types.Add(MediaLibraryType.Code);
            }
            else if (token.Equals("Series", StringComparison.OrdinalIgnoreCase) || token.Equals("TvShow", StringComparison.OrdinalIgnoreCase))
                types.Add(MediaLibraryType.TvShow);
            else if (token.Equals("Episode", StringComparison.OrdinalIgnoreCase)) episodes = true;
            else if (token.Equals("Season", StringComparison.OrdinalIgnoreCase)) { /* 只由 /Shows/{id}/Seasons 提供 */ }
        }
        return new IncludeFilter(false, types.Distinct().ToList(), episodes);
    }

    private static string? StateOf(bool resume, string? filters)
    {
        if (resume) return "in-progress";
        foreach (var token in SplitCsv(filters))
        {
            if (token.Equals("IsUnplayed", StringComparison.OrdinalIgnoreCase)) return "fresh";
            if (token.Equals("IsPlayed", StringComparison.OrdinalIgnoreCase)) return "played";
            if (token.Equals("IsFavorite", StringComparison.OrdinalIgnoreCase)) return "favorite";
        }
        return null;
    }

    private static string? MapSort(string? sortBy)
    {
        var first = SplitCsv(sortBy).FirstOrDefault();
        if (first is null) return null;
        return first.ToLowerInvariant() switch
        {
            "sortname" or "name" => "title",
            "productionyear" or "premieredate" => "year",
            "communityrating" or "criticrating" or "rating" => "rating",
            "datecreated" or "dateplayed" => "created",
            "sorttitle" => "title",
            _ => null,
        };
    }

    private static async Task<IResult> Browse(HttpContext ctx, IMediaLibraryService libs, IUserMediaStateService states, IUserMediaFileStateService filesSvc, CancellationToken ct)
    {
        var user = Viewer(ctx);
        var q = ctx.Request.Query;
        var resume = ctx.Request.Path.Value?.EndsWith("/Resume", StringComparison.OrdinalIgnoreCase) == true;
        _ = int.TryParse(q["StartIndex"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var offset);
        offset = Math.Clamp(offset, 0, 10_000_000);
        var limit = int.TryParse(q["Limit"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var requested) && requested > 0
            ? Math.Clamp(requested, 1, 200)
            : 50;
        var parent = q["ParentId"].ToString();
        var include = ParseInclude(q["IncludeItemTypes"].ToString());

        // 剧季 → 该季剧集
        if (TryParseSeason(parent, out var seasonItemId, out var seasonNumber))
        {
            var series = (await libs.GetItemAsync(seasonItemId, user, ct)).Data;
            if (series is null || series.Type != MediaLibraryType.TvShow) return Results.NotFound();
            return await BrowseEpisodesAsync(ctx,series, user, seasonNumber, offset, limit, states, filesSvc, libs, ct);
        }

        // 剧集条目 → 剧集列表（每集 = 一个 MediaFile）
        var parentItemId = Parse(parent, 'c');
        if (parentItemId > 0)
        {
            var parentItem = (await libs.GetItemAsync(parentItemId, user, ct)).Data;
            if (parentItem is null) return Results.NotFound();
            if (parentItem.Type == MediaLibraryType.TvShow)
                return await BrowseEpisodesAsync(ctx,parentItem, user, null, offset, limit, states, filesSvc, libs, ct);
            return Json(new { Items = Array.Empty<object>(), TotalRecordCount = 0, StartIndex = offset });
        }

        // 只要 Episode（且不给剧 id）时，库级没有可直接映射的条目。
        if (include is { Episodes: true, All: false, Types.Count: 0 })
            return Json(new { Items = Array.Empty<object>(), TotalRecordCount = 0, StartIndex = offset });

        var libraryId = Parse(parent, 'b');
        if(libraryId>0)ctx.Items["media_graph_library_scope"]=libraryId;
        if (parent.Length > 0 && (libraryId == 0 || LegacyScope(ctx)?.Excluded(libraryId)==true)) return Results.NotFound();

        var keyword = q["SearchTerm"].ToString();
        var query = new MediaItemQuery
        {
            LibraryId = libraryId,
            Page = offset / limit + 1,
            PerPage = limit,
            Keyword = string.IsNullOrWhiteSpace(keyword) ? null : keyword,
            Types = include.Types.Count > 0 ? include.Types : null,
            State = StateOf(resume, q["Filters"].ToString()),
            Sort = MapSort(q["SortBy"].ToString()),
        };
        var order = q["SortOrder"].ToString();
        if (order.Equals("Descending", StringComparison.OrdinalIgnoreCase)) query.Desc = true;
        else if (order.Equals("Ascending", StringComparison.OrdinalIgnoreCase)) query.Desc = false;

        var page = (await libs.ListItemsAsync(query, user, ct)).Data;
        if (page is null) return Results.NotFound();
        var rows = page.Content.Skip(offset % limit).ToList();
        if (rows.Count < limit && offset + rows.Count < page.Total)
        {
            query.Page++;
            var more = (await libs.ListItemsAsync(query, user, ct)).Data;
            if (more is not null) rows.AddRange(more.Content.Take(limit - rows.Count));
        }
        var progress = (await states.GetStatesAsync(rows.Select(i => i.Id).ToList(), user, ct)).Data?.ToDictionary(s => s.ItemId);
        return Json(new
        {
            Items = rows.Select(i => Card(i, progress?.GetValueOrDefault(i.Id))).ToArray(),
            TotalRecordCount = page.Total,
            StartIndex = offset,
        });
    }

    private static async Task<IResult> NextUp(HttpContext ctx, IMediaLibraryService libs, IUserMediaFileStateService files, CancellationToken ct)
    {
        var user = Viewer(ctx);
        var q = ctx.Request.Query;
        var offset = int.TryParse(q["StartIndex"], out var start) ? Math.Max(0, start) : 0;
        var limit = int.TryParse(q["Limit"], out var count) ? Math.Clamp(count, 1, 200) : 50;
        var query = new MediaItemQuery { Page = 1, PerPage = 100, Types = [MediaLibraryType.TvShow] };
        var candidates = new List<object>();
        while (true)
        {
            var page = (await libs.ListItemsAsync(query, user, ct)).Data;
            if (page is null || !page.Content.Any()) break;
            foreach (var series in page.Content)
            {
                if (q.ContainsKey("SeriesId") && q["SeriesId"].ToString() != Id('c',series.Id)) continue;
                var history = (await files.ListAsync(series.Id, user, ct)).Data?.ToDictionary(x => x.FileId);
                if (history is null || history.Count == 0) continue;
                var visible = await LegacyFilesAsync(ctx,series,libs,user,ct);
                var groups = BuildEpisodes(visible.Where(f => f.Availability != MediaAvailability.Missing).ToList())
                    .OrderBy(e => e.Season).ThenBy(e => e.Episode).GroupBy(e => (e.Season,e.Episode)).ToList();
                var index = groups.FindLastIndex(g => g.Any(e => history.GetValueOrDefault(e.File.Id)?.Watched == true)) + 1;
                if (index >= groups.Count) continue;
                var next = groups[index].OrderByDescending(e => history.GetValueOrDefault(e.File.Id)?.LastPlayedAt).First();
                var state = history.GetValueOrDefault(next.File.Id);
                if (index == 0 && !(state?.PositionSeconds > 0)) continue;
                candidates.Add(EpisodeCard(series, next.File, state, false, next.Season, next.Episode));
            }
            if (query.Page * query.PerPage >= page.Total) break;
            query.Page++;
        }
        return Json(new { Items = candidates.Skip(offset).Take(limit).ToArray(), TotalRecordCount = candidates.Count, StartIndex = offset });
    }

    private static async Task<IResult> BrowseEpisodesAsync(
        HttpContext ctx,MediaItem series, User user, int? season, int offset, int limit,
        IUserMediaStateService states, IUserMediaFileStateService filesSvc, IMediaLibraryService libs, CancellationToken ct)
    {
        var files = await LegacyFilesAsync(ctx,series,libs,user,ct);
        var fileStates = (await filesSvc.ListAsync(series.Id, user, ct)).Data?.ToDictionary(f => f.FileId) ?? [];
        var itemState = (await states.GetAsync(series.Id, user, ct)).Data;
        var episodes = BuildEpisodes(files);
        if (season is { } wanted) episodes = episodes.Where(e => e.Season == wanted).ToList();
        var page = episodes.Skip(offset).Take(limit).ToList();
        var items = page
            .Select(e => EpisodeCard(series, e.File, fileStates.GetValueOrDefault(e.File.Id), itemState?.Favorite ?? false, e.Season, e.Episode))
            .ToArray();
        await Task.CompletedTask;
        return Json(new { Items = items, TotalRecordCount = episodes.Count, StartIndex = offset });
    }

    private static async Task<IResult> ItemDetail(string id, HttpContext ctx, IMediaLibraryService libs, IUserMediaStateService states,
        IUserMediaFileStateService filesSvc, OpenListDbContext db, CancellationToken ct)
    {
        var user = Viewer(ctx);
        if (Parse(id, 'd') > 0)
        {
            var (series, file) = await ResolveAsync(ctx,id, null, user, libs, db, ct);
            if (series is null || file is null) return Results.NotFound();
            var itemState = (await states.GetAsync(series.Id, user, ct)).Data;
            var fileStates = (await filesSvc.ListAsync(series.Id, user, ct)).Data?.ToDictionary(f => f.FileId) ?? [];
            var all = await LegacyFilesAsync(ctx,series,libs,user,ct);
            var entry = BuildEpisodes(all).FirstOrDefault(e => e.File.Id == file.Id);
            var fallback = ParseEpisode(file.Path);
            var seasonNumber = entry.File is null ? fallback.Season : entry.Season;
            var episodeNumber = entry.File is null ? fallback.Episode : entry.Episode;
            return Json(EpisodeCard(series, file, fileStates.GetValueOrDefault(file.Id), itemState?.Favorite ?? false, seasonNumber, episodeNumber));
        }

        var item = (await libs.GetItemAsync(Parse(id, 'c'), user, ct)).Data;
        if (item is null) return Results.NotFound();
        var state = (await states.GetAsync(item.Id, user, ct)).Data;
        var files = await LegacyFilesAsync(ctx,item,libs,user,ct);
        if (item.Type == MediaLibraryType.TvShow)
        {
            var watched = 0;
            if (files.Count > 0)
            {
                var fileStates = (await filesSvc.ListAsync(item.Id, user, ct)).Data ?? [];
                watched = fileStates.Count(f => f.Watched && files.Any(v=>v.Id==f.FileId));
            }
            return Json(SeriesCard(item, state, files.Count, files.Count - watched));
        }
        return Json(MovieCard(item, state, files));
    }

    private static async Task<IResult> Seasons(string id, HttpContext ctx, IMediaLibraryService libs,
        IUserMediaStateService states, IUserMediaFileStateService filesSvc, CancellationToken ct)
    {
        var user = Viewer(ctx);
        var series = (await libs.GetItemAsync(Parse(id, 'c'), user, ct)).Data;
        if (series is null || series.Type != MediaLibraryType.TvShow) return Results.NotFound();
        var files = await LegacyFilesAsync(ctx,series,libs,user,ct);
        var fileStates = (await filesSvc.ListAsync(series.Id, user, ct)).Data?.ToDictionary(f => f.FileId) ?? [];
        var episodes = BuildEpisodes(files);
        var items = episodes.GroupBy(e => e.Season).OrderBy(g => g.Key).Select(group =>
        {
            var total = group.Count();
            var watched = group.Count(e => fileStates.GetValueOrDefault(e.File.Id)?.Watched == true);
            return new
            {
                Id = SeasonId(series.Id, group.Key),
                ServerId,
                Name = $"Season {group.Key}",
                Type = "Season",
                SeriesId = Id('c', series.Id),
                SeriesName = series.Title,
                IndexNumber = group.Key,
                IsFolder = true,
                ImageTags = ImageTags(series),
                BackdropImageTags = Array.Empty<string>(),
                UserData = new
                {
                    Played = total > 0 && watched >= total,
                    IsFavorite = false,
                    PlaybackPositionTicks = 0L,
                    PlayCount = 0,
                    UnplayedItemCount = total - watched,
                },
            };
        }).ToArray();
        _ = states;
        return Json(new { Items = items, TotalRecordCount = items.Length, StartIndex = 0 });
    }

    private static async Task<IResult> Episodes(string id, HttpContext ctx, IMediaLibraryService libs,
        IUserMediaStateService states, IUserMediaFileStateService filesSvc, CancellationToken ct)
    {
        var user = Viewer(ctx);
        var series = (await libs.GetItemAsync(Parse(id, 'c'), user, ct)).Data;
        if (series is null || series.Type != MediaLibraryType.TvShow) return Results.NotFound();
        var q = ctx.Request.Query;
        _ = int.TryParse(q["StartIndex"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var offset);
        offset = Math.Clamp(offset, 0, 10_000_000);
        var limit = int.TryParse(q["Limit"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var requested) && requested > 0
            ? Math.Clamp(requested, 1, 200)
            : 50;
        int? season = TryParseSeason(q["SeasonId"].ToString(), out var seasonSeries, out var seasonNumber) && seasonSeries == series.Id
            ? seasonNumber
            : null;
        return await BrowseEpisodesAsync(ctx,series, user, season, offset, limit, states, filesSvc, libs, ct);
    }

    // ------------------------------------------------------------------ 图片

    private static async Task<IResult> Image(string id, string kind, HttpContext ctx, IMediaLibraryService libs,
        IFileSystemService fs, OpenListDbContext db, CancellationToken ct)
    {
        var user = Viewer(ctx);
        var (item, _) = await ResolveAsync(ctx,id, null, user, libs, db, ct);
        if (item is null) return Results.NotFound();
        var backdrop = kind.Equals("Backdrop", StringComparison.OrdinalIgnoreCase);
        if (item.GraphManaged==true && libs is MediaLibraryService graph)
        {
            var approved = await graph.GraphArtworkBytesAsync(user,item.Id,backdrop?"backdrop":"poster",ct);
            if (approved==null&&backdrop) approved=await graph.GraphArtworkBytesAsync(user,item.Id,"poster",ct);
            if (approved==null) return Results.NotFound();
            ctx.Response.Headers.CacheControl="no-store";
            return Results.File(approved.Value.Bytes,MediaImages.ContentTypeOf(approved.Value.Path));
        }
        var path = backdrop ? item.BackdropPath ?? item.PosterPath : item.PosterPath;
        if (string.IsNullOrEmpty(path)) return Results.NotFound();
        if(LegacyScope(ctx) is {Mixed:true} scope)
        {
            var bytes=await scope.ReadSmallAsync(item.LibraryId,path,user,MediaImages.MaxBytes,ct);
            return bytes==null?Results.NotFound():Results.File(bytes,MediaImages.ContentTypeOf(path));
        }
        return await MediaImages.ServeAsync(path, user, fs, ctx, ct);
    }

    // ------------------------------------------------------------------ 播放信息 / 流

    private static async Task<(MediaItem? Item, MediaFile? File)> ResolveAsync(
        HttpContext ctx,string? id, string? mediaSourceId, User user, IMediaLibraryService libs, OpenListDbContext db, CancellationToken ct)
    {
        var scope=LegacyScope(ctx);
        var requestedItem=Parse(id,'c');
        var requestedFile=Parse(id,'d');
        var fileId = Parse(mediaSourceId, 'd');
        if((scope?.Mixed==true||libs is MediaLibraryService {GraphConsumerEnabled:true})&&(requestedItem==0&&requestedFile==0||
            !string.IsNullOrEmpty(mediaSourceId)&&fileId==0||
            requestedFile>0&&fileId>0&&requestedFile!=fileId))return (null,null);
        if (fileId == 0) fileId = Parse(id, 'd');
        if (fileId > 0)
        {
            var file = await db.MediaFiles.AsNoTracking().Where(f => f.Availability != MediaAvailability.Missing).FirstOrDefaultAsync(f => f.Id == fileId, ct);
            if (file is null||(scope?.Mixed==true||libs is MediaLibraryService {GraphConsumerEnabled:true})&&requestedItem>0&&requestedItem!=file.ItemId) return (null, null);
            var owner = (await libs.GetItemAsync(file.ItemId, user, ct)).Data;
            if (owner is null) return (null, null);
            var visible = await LegacyFilesAsync(ctx,owner,libs,user,ct);
            var approved = visible?.SingleOrDefault(f => f.Id == file.Id); return approved is not null ? (owner, approved) : (null, null);
        }
        var itemId = Parse(id, 'c');
        if (itemId <= 0) return (null, null);
        var item = (await libs.GetItemAsync(itemId, user, ct)).Data;
        if (item is null) return (null, null);
        var files = await LegacyFilesAsync(ctx,item,libs,user,ct);
        return (item, files is { Count: > 0 } ? files[0] : null);
    }

    private static async Task<IResult> PlaybackInfo(string id, HttpContext ctx, IMediaLibraryService libs,
        ISubtitleService subs, PlaybackService playback, VideoTranscodeService transcodes, OpenListDbContext db, CancellationToken ct)
    {
        var user = Viewer(ctx);
        var input = HttpMethods.IsPost(ctx.Request.Method) ? await ReadJsonAsync<PlaybackInfoInput>(ctx.Request, ct) : null;
        var q = ctx.Request.Query;
        var sourceParam = q["MediaSourceId"].ToString();
        if((LegacyScope(ctx)?.Mixed==true||libs is MediaLibraryService {GraphConsumerEnabled:true})&&sourceParam.Length>0&&!string.IsNullOrEmpty(input?.MediaSourceId)&&
            (Parse(sourceParam,'d')==0||Parse(sourceParam,'d')!=Parse(input.MediaSourceId,'d')))return Results.NotFound();
        if (sourceParam.Length == 0 && !string.IsNullOrEmpty(input?.MediaSourceId)) sourceParam = input!.MediaSourceId!;
        var (item, file) = await ResolveAsync(ctx,id, sourceParam, user, libs, db, ct);
        if (item is null || file is null) return Results.NotFound();

        int? audioIndex = input?.AudioStreamIndex;
        if (audioIndex is null && int.TryParse(q["AudioStreamIndex"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var audioQuery))
            audioIndex = audioQuery;

        static string[] Split(string? csv) => (csv ?? "").ToLowerInvariant()
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var profiles = input?.DeviceProfile?.DirectPlayProfiles;
        var profile = profiles?.FirstOrDefault(p => string.Equals(p?.Type, "Video", StringComparison.OrdinalIgnoreCase)
            && Split(p?.Container).Contains(ContainerOf(file.Path).ToLowerInvariant()));
        var capabilities = new PlaybackCapabilities
        {
            Containers = profiles is null ? ["mp4", "webm"] : Split(profile?.Container),
            VideoCodecs = profiles is null ? ["h264", "vp8"] : Split(profile?.VideoCodec),
            AudioCodecs = profiles is null ? ["aac", "mp3", "opus"] : Split(profile?.AudioCodec),
            SelectedAudioStream = audioIndex,
            MaxChannels = 2,
            SupportsHdr = false,
            MaxBitrate = input?.MaxStreamingBitrate is > 0 ? input.MaxStreamingBitrate.Value : 0,
        };

        var mixed=LegacyScope(ctx)?.Mixed==true||item.GraphManaged==true;
        PlaybackPlanResult? plan = null;
        try { if(!mixed)plan = await playback.PlanAsync(file.Path, capabilities, ct); }
        catch (Exception) { plan = null; }
        var decision = plan is { Ok: true } ? plan.Decision : null;
        var media = plan is { Ok: true } ? plan.Media : null;

        VideoTranscodeStatus? status = null;
        try { if(!mixed)status = await transcodes.GetStatusAsync(file.Path, ct); }
        catch (Exception) { status = null; }
        var canTranscode = status is { Enabled: true, Qualities.Count: > 0 };
        var qualityId = decision?.QualityId ?? (canTranscode ? status!.Qualities[0].Id : null);
        var directPlay = input?.EnableDirectPlay != false && (decision is null || decision.Mode == PlaybackMode.DirectPlay);
        var needsTranscode = !directPlay && input?.EnableTranscoding != false && canTranscode && qualityId is not null;
        if (!directPlay && !needsTranscode)
            return Json(new { MediaSources = Array.Empty<object>(), ErrorCode = "NoCompatibleStream" });

        var sourceId = Id('d', file.Id);
        var videoId = Uri.EscapeDataString(id);
        var playSessionId = Guid.NewGuid().ToString("N");
        if(item.GraphManaged==true)
        {
            var stateService=ctx.RequestServices.GetRequiredService<IUserMediaFileStateService>();
            var binding=(await stateService.ListAsync(item.Id,user,ct)).Data?.SingleOrDefault(s=>s.FileId==file.Id);
            if(binding?.UnitId is not Guid unit || binding.UnitRevision is not long revision)return Results.NotFound();
            var scope=(libs as MediaLibraryService)?.GraphLibraryId;
            GraphReports.Set(playSessionId,new GraphReportSession(user.Id,item.Id,file.Id,unit,scope,ReportToken(ctx),revision),
                new MemoryCacheEntryOptions{Size=1,AbsoluteExpirationRelativeToNow=TimeSpan.FromHours(6)});
        }
        string? transcodingUrl = null;
        if (needsTranscode && qualityId is not null)
        {
            var query = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["MediaSourceId"] = sourceId,
                ["PlaySessionId"] = playSessionId,
                ["q"] = qualityId,
            };
            if (decision?.Audio is { } selectedAudio) query["AudioStreamIndex"] = selectedAudio.Index.ToString(CultureInfo.InvariantCulture);
            transcodingUrl = $"/Videos/{videoId}/main.m3u8{BuildQueryString(query)}";
        }


        var externalSubs = (await subs.ListFilesAsync(item.Id, user, ct)).Data ?? [];
        var matching = MatchingSubtitles(ctx,item,file,externalSubs,user);
        var streams = BuildStreams(media, matching, videoId, sourceId);

        var source = new
        {
            Id = sourceId,
            Name = Path.GetFileName(file.Path),
            Path = (string?)null,
            Protocol = "File",
            Type = "Default",
            Container = decision?.Container ?? ContainerOf(file.Path),
            Size = file.Size,
            RunTimeTicks = DurationTicks(media, file),
            Bitrate = media?.Bitrate ?? 0,
            SupportsDirectPlay = directPlay,
            SupportsDirectStream = directPlay && input?.EnableDirectStream != false,
            SupportsTranscoding = canTranscode && input?.EnableTranscoding != false,
            DirectStreamUrl = $"/Videos/{videoId}/stream?Static=true&MediaSourceId={sourceId}"+(item.GraphManaged==true && (libs as MediaLibraryService)?.GraphLibraryId is long scopeId ? $"&library_id={scopeId}" : ""),
            TranscodingUrl = needsTranscode ? transcodingUrl : null,
            TranscodingSubProtocol = needsTranscode ? "hls" : null,
            TranscodingContainer = needsTranscode ? "ts" : null,
            DefaultAudioStreamIndex = decision?.Audio?.Index ?? media?.DefaultAudio?.Index,
            DefaultSubtitleStreamIndex = (int?)null,
            HasSegments = false,
            IsRemote = false,
            RequiresOpening = false,
            RequiresClosing = false,
            MediaStreams = streams,
        };
        return Json(new { MediaSources = new[] { source }, PlaySessionId = playSessionId });
    }

    private static string ContainerOf(string path)
    {
        var ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        return ext.Length == 0 ? "mp4" : ext;
    }

    private static long? DurationTicks(MediaInfo? media, MediaFile file)
    {
        if (media is { DurationSeconds: > 0 } info) return (long)Math.Round(info.DurationSeconds * TimeSpan.TicksPerSecond);
        if (file.DurationSeconds is { } seconds && seconds > 0) return seconds * TimeSpan.TicksPerSecond;
        return null;
    }

    private static List<object> BuildStreams(MediaInfo? media, IReadOnlyList<ItemSubtitleFile> subtitles, string videoId, string sourceId)
    {
        var streams = new List<object>();
        if (media is not null)
        {
            foreach (var video in media.Video)
            {
                var size = video.DisplaySize;
                streams.Add(new
                {
                    Index = video.Index,
                    Type = "Video",
                    Codec = video.Codec,
                    Profile = video.Profile,
                    Level = video.Level,
                    Width = size.Width,
                    Height = size.Height,
                    BitRate = video.Bitrate ?? 0,
                    BitDepth = video.BitDepth,
                    PixelFormat = video.PixelFormat,
                    RefFrames = 0,
                    IsDefault = ReferenceEquals(video, media.PrimaryVideo),
                    IsExternal = false,
                    SupportsExternalStream = false,
                    DeliveryMethod = (string?)null,
                    DeliveryUrl = (string?)null,
                    DisplayTitle = $"{video.Codec.ToUpperInvariant()} {size.Width}x{size.Height}",
                });
            }
            foreach (var audio in media.Audio)
            {
                streams.Add(new
                {
                    Index = audio.Index,
                    Type = "Audio",
                    Codec = audio.Codec,
                    Profile = audio.Profile,
                    Channels = audio.Channels,
                    SampleRate = audio.SampleRate,
                    Language = audio.Language,
                    Title = audio.Title,
                    DisplayTitle = audio.Title ?? audio.Language ?? audio.Codec,
                    BitRate = audio.Bitrate ?? 0,
                    IsDefault = audio.IsDefault,
                    IsExternal = false,
                    SupportsExternalStream = false,
                    DeliveryMethod = (string?)null,
                    DeliveryUrl = (string?)null,
                });
            }
        }
        for (var i = 0; i < subtitles.Count; i++)
        {
            var subtitle = subtitles[i];
            var index = SubtitleIndexBase + i;
            streams.Add(new
            {
                Index = index,
                Type = "Subtitle",
                Codec = SubtitleCodec(subtitle.Format),
                Language = LanguageOf(subtitle.Name),
                Title = subtitle.Name,
                DisplayTitle = subtitle.Name,
                IsDefault = false,
                IsForced = false,
                IsExternal = true,
                IsTextSubtitleStream = true,
                SupportsExternalStream = true,
                DeliveryMethod = "External",
                DeliveryUrl = $"/Videos/{videoId}/{sourceId}/Subtitles/{index}/Stream.{subtitle.Format}",
            });
        }
        return streams;
    }

    private static string SubtitleCodec(string format) => format.ToLowerInvariant() switch
    {
        "srt" => "subrip",
        "ass" or "ssa" => "ass",
        "vtt" => "webvtt",
        "sub" => "microdvd",
        _ => "subrip",
    };

    private static string LanguageOf(string name)
    {
        try
        {
            var match = LanguagePattern.Match(Path.GetFileNameWithoutExtension(name));
            if (!match.Success) return "und";
            return match.Groups["lang"].Value.ToLowerInvariant() switch
            {
                "zh" or "chs" or "cht" or "chi" or "zho" => "chi",
                "en" or "eng" => "eng",
                "ja" or "jp" or "jpn" => "jpn",
                "ko" or "kor" => "kor",
                "fr" or "fre" or "fra" => "fre",
                "de" or "ger" or "deu" => "ger",
                "es" or "spa" => "spa",
                "ru" or "rus" => "rus",
                _ => "und",
            };
        }
        catch (RegexMatchTimeoutException)
        {
            return "und";
        }
    }

    private static async Task<IResult> Stream(string id, HttpContext ctx, IMediaLibraryService libs, MountService mount, OpenListDbContext db, CancellationToken ct)
    {
        var user = Viewer(ctx);
        var (item, file) = await ResolveAsync(ctx,id, ctx.Request.Query["MediaSourceId"].ToString(), user, libs, db, ct);
        if (item==null||file is null) return Results.NotFound();
        if(item.GraphManaged==true)
        {
            var permit=ctx.RequestServices.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
            if(permit==null)return Results.NotFound();
            ctx.Response.RegisterForDispose(permit);
            var lease=MediaRootOwnershipLease.TryRead(db);
            if(lease==null)return Results.NotFound();
            ctx.Response.RegisterForDispose(lease);
            try
            {
                var opened=mount.Root.OpenFile(new UPath(file.Path),FileMode.Open,FileAccess.Read,FileShare.Read);
                ctx.Response.RegisterForDispose(opened);
                var fresh=(await libs.ListItemFilesAsync(item.Id,user,ct)).Data;
                if(opened.Length!=file.Size||fresh?.Any(f=>f.Id==file.Id&&f.Path==file.Path)!=true)return Results.NotFound();
                ctx.Response.Headers.CacheControl="no-store";
                var graphMime=Mime.TryGetContentType(file.Path,out var foundGraph)?foundGraph:"application/octet-stream";
                return Results.Stream(opened,graphMime,enableRangeProcessing:true);
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException){return Results.NotFound();}
        }
        if(LegacyScope(ctx) is {Mixed:true} scope)
        {
            var opened=scope.Open(item.LibraryId,file.Path,user);
            if(opened==null)return Results.NotFound();
            var localMime=Mime.TryGetContentType(file.Path,out var localFound)?localFound:"application/octet-stream";
            return Results.Stream(opened.Bytes,localMime,enableRangeProcessing:true);
        }
        var path = new UPath(file.Path);
        if (!mount.Root.FileExists(path)) return Results.NotFound();
        var repairs = ctx.RequestServices.GetRequiredService<Mp4RepairService>();
        if (await repairs.OpenAsync(mount, file.Path, ct) is { } repaired)
            return Results.Stream(repaired, "video/mp4", enableRangeProcessing: true);
        var mime = Mime.TryGetContentType(file.Path, out var found) ? found : "application/octet-stream";
        return Results.Stream(mount.Root.OpenFile(path, FileMode.Open, FileAccess.Read), mime, enableRangeProcessing: true);
    }

    private static async Task<(IResult? Error, VideoTranscodePlan? Plan)> PlanHlsAsync(
        HttpContext ctx, string id, IMediaLibraryService libs, VideoTranscodeService transcodes, OpenListDbContext db, CancellationToken ct)
    {
        var user = Viewer(ctx);
        var (item, file) = await ResolveAsync(ctx,id, ctx.Request.Query["MediaSourceId"].ToString(), user, libs, db, ct);
        if (item is null || file is null) return (Results.NotFound(), null);
        // Mixed-mode legacy direct playback is supported; old path-based
        // probes/transcode caches cannot be promoted to publication authority.
        if(LegacyScope(ctx)?.Mixed==true||item.GraphManaged==true)return (Results.StatusCode(415),null);
        var status = await transcodes.GetStatusAsync(file.Path, ct);
        if (!status.Enabled || status.Qualities.Count == 0)
        {
            ctx.Response.Headers["X-Transcode-Reason"] = status.Reason ?? "unavailable";
            return (Results.StatusCode(StatusCodes.Status415UnsupportedMediaType), null);
        }
        var quality = status.Qualities[0];
        var requested = ctx.Request.Query["q"].ToString();
        if (requested.Length > 0 && VideoQualities.Find(requested) is { } found &&
            found.Height <= (status.Probe?.ShortEdge ?? int.MaxValue) &&
            status.Qualities.Any(candidate => candidate.Id == found.Id))
            quality = found;

        var audioOrdinal = 0;
        if (int.TryParse(ctx.Request.Query["AudioStreamIndex"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var audioStream))
        {
            var probeAudio = status.Probe?.Audio;
            if (probeAudio is not null)
            {
                var ordinal = probeAudio.FindIndex(a => a.Index == audioStream);
                if (ordinal < 0) return (Results.BadRequest(), null);
                audioOrdinal = ordinal;
            }
        }
        var (plan, reason) = await transcodes.PlanAsync(file.Path, quality.Id, ct, audioOrdinal, -1);
        if (plan is null)
        {
            ctx.Response.Headers["X-Transcode-Reason"] = reason ?? "unavailable";
            return (Results.StatusCode(StatusCodes.Status415UnsupportedMediaType), null);
        }
        return (null, plan);
    }

    private static async Task<IResult> HlsPlaylist(string id, HttpContext ctx, IMediaLibraryService libs,
        VideoTranscodeService transcodes, OpenListDbContext db, CancellationToken ct)
    {
        var (error, plan) = await PlanHlsAsync(ctx, id, libs, transcodes, db, ct);
        if (error is not null) return error;
        var query = ctx.Request.Query.ToDictionary(
            pair => pair.Key,
            pair => (string?)pair.Value.ToString(),
            StringComparer.OrdinalIgnoreCase);
        query.Remove("seg");
        query.Remove("q");
        query["q"] = plan!.Quality.Id;
        // 分片请求也带上令牌（放进 query 的 api_key），不依赖播放器是否为分片请求附加认证头。
        var token = Token(ctx.Request);
        if (token.Length > 0) query["api_key"] = token;
        var suffix = BuildQueryString(query);
        var playlist = HlsLayout.BuildPlaylist(plan.Duration, index => $"hls/{index}.ts{suffix}", plan.SegmentSeconds);
        ctx.Response.Headers.CacheControl = "private, max-age=30";
        return Results.Text(playlist, "application/vnd.apple.mpegurl");
    }

    private static async Task<IResult> HlsSegment(string id, string segment, HttpContext ctx, IMediaLibraryService libs,
        VideoTranscodeService transcodes, OpenListDbContext db, CancellationToken ct)
    {
        var (error, plan) = await PlanHlsAsync(ctx, id, libs, transcodes, db, ct);
        if (error is not null) return error;
        if (!int.TryParse(Path.GetFileNameWithoutExtension(segment), NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) || index < 0)
            return Results.BadRequest();
        var result = await transcodes.GetSegmentAsync(plan!, index, ct);
        if (!result.Ok || result.Data is null)
        {
            ctx.Response.Headers["X-Transcode-Reason"] = result.Reason ?? "unavailable";
            return Results.StatusCode(result.Reason is "busy" or "timeout"
                ? StatusCodes.Status503ServiceUnavailable
                : StatusCodes.Status404NotFound);
        }
        ctx.Response.Headers.CacheControl = "public, max-age=3600";
        return Results.Bytes(result.Data, "video/mp2t");
    }

    private static async Task<IResult> SubtitleStream(string id, string? mediaSourceId, string index, HttpContext ctx,
        IMediaLibraryService libs, ISubtitleService subs, OpenListDbContext db, CancellationToken ct)
    {
        var user = Viewer(ctx);
        var querySource=ctx.Request.Query["MediaSourceId"].ToString();
        if(LegacyScope(ctx)?.Mixed==true&&!string.IsNullOrEmpty(mediaSourceId)&&querySource.Length>0&&
            (Parse(querySource,'d')==0||Parse(querySource,'d')!=Parse(mediaSourceId,'d')))return Results.NotFound();
        var source = string.IsNullOrEmpty(mediaSourceId) ? querySource : mediaSourceId;
        var (item, file) = await ResolveAsync(ctx,id, source, user, libs, db, ct);
        if (item is null || file is null) return Results.NotFound();
        if (!int.TryParse(index, NumberStyles.Integer, CultureInfo.InvariantCulture, out var streamIndex) || streamIndex < SubtitleIndexBase)
            return Results.NotFound();
        var list = (await subs.ListFilesAsync(item.Id, user, ct)).Data ?? [];
        var candidates=MatchingSubtitles(ctx,item,file,list,user);
        var position = streamIndex - SubtitleIndexBase;
        if (position < 0 || position >= candidates.Count) return Results.NotFound();
        var subtitle = candidates[position];
        byte[]? bytes;
        if(item.GraphManaged!=true&&LegacyScope(ctx) is {Mixed:true} scope)
            bytes=await scope.ReadSmallAsync(item.LibraryId,subtitle.Path,user,10L*1024*1024,ct);
        else
        {
            var read=await subs.ReadFileAsync(item.Id,subtitle.Path,user,ct);
            bytes=read.Code==200?read.Data:null;
        }
        if(bytes==null)return Results.NotFound();
        var mime = subtitle.Format.ToLowerInvariant() switch
        {
            "vtt" => "text/vtt; charset=utf-8",
            "srt" => "application/x-subrip; charset=utf-8",
            _ => "text/plain; charset=utf-8",
        };
        return Results.Bytes(bytes, mime);
    }

    // ------------------------------------------------------------------ 进度 / 收藏 / 已看

    private sealed record GraphReportSession(long UserId,long ItemId,long FileId,Guid UnitId,long? LibraryId,string TokenDigest,long Revision,bool Closed=false);
    private static readonly MemoryCache GraphReports=new(new MemoryCacheOptions{SizeLimit=4096});
    private static string ReportToken(HttpContext ctx)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Token(ctx.Request))));
    private static readonly MemoryCache ClosedReports = new(new MemoryCacheOptions { SizeLimit = 4096 });
    private static readonly SemaphoreSlim[] ReportLocks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1,1)).ToArray();

    private static async Task<IResult> ApplyReport(HttpContext ctx, bool stopped, IMediaLibraryService libs,
        IUserMediaStateService states, IUserMediaFileStateService fileStates, OpenListDbContext db, CancellationToken ct)
    {
        var user = Viewer(ctx);
        var report = await ReadJsonAsync<PlaybackReport>(ctx.Request, ct);
        if (report is null) return Results.BadRequest();
        var id = report.PlaySessionId;
        var session=string.IsNullOrWhiteSpace(id)||id.Length>128?null:GraphReports.Get<GraphReportSession>(id);
        if(session!=null)
        {
            if(session.UserId!=user.Id||session.TokenDigest!=ReportToken(ctx))return Results.NotFound();
            var explicitScope=(libs as MediaLibraryService)?.GraphLibraryId;
            if(explicitScope!=null&&explicitScope!=session.LibraryId)return Results.NotFound();
            if(session.LibraryId is long scopeId)ctx.Items["media_graph_library_scope"]=scopeId;
        }
        var (item, file) = await ResolveAsync(ctx,report.ItemId, report.MediaSourceId, user, libs, db, ct);
        if (item is null || file is null) return Results.NotFound();
        if(item.GraphManaged==true)
        {
            if(session==null||id==null||session.ItemId!=item.Id||session.FileId!=file.Id||session.UnitId!=file.UnitId)
                return Results.StatusCode(409);
            var graphGate=ReportLocks[(uint)StringComparer.Ordinal.GetHashCode(id)%ReportLocks.Length];
            await graphGate.WaitAsync(ct);
            try
            {
                var current=GraphReports.Get<GraphReportSession>(id);
                if(current==null)return Results.StatusCode(409);
                if(current.Closed)return Results.NoContent();
                var position=Math.Max(0,(report.PositionTicks??0)/TimeSpan.TicksPerSecond);
                var duration=file.DurationSeconds is { } known && known>0?known:(long?)null;
                var finished=stopped&&duration is long total&&position>=total*0.9;
                if(report.PositionTicks!=null)
                {
                    var saved=await fileStates.UpdateAsync(file.Id,new UpdateFileWatchStateReq{
                        ExpectedUnitRevision=current.Revision,PositionSeconds=finished?0:position,
                        DurationSeconds=duration,Watched=finished?true:null},user,ct);
                    if(saved.Code!=200||saved.Data?.UnitRevision is not long next)return Results.StatusCode(saved.Code is 403 or 404 or 409?saved.Code:409);
                    current=current with{Revision=next};
                }
                GraphReports.Set(id,current with{Closed=stopped},new MemoryCacheEntryOptions{Size=1,AbsoluteExpirationRelativeToNow=TimeSpan.FromHours(6)});
                return Results.NoContent();
            }
            finally{graphGate.Release();}
        }
        if(session!=null)return Results.NotFound();
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128) return await SaveAsync();
        var key = (user.Id, file.Id, id);
        var gate = ReportLocks[(uint)key.GetHashCode() % ReportLocks.Length];
        await gate.WaitAsync(ct);
        try
        {
            if (ClosedReports.TryGetValue(key, out _)) return Results.NoContent();
            var result = await SaveAsync();
            if (stopped) ClosedReports.Set(key, true, new MemoryCacheEntryOptions
            {
                Size = 1, AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(6)
            });
            return result;
        }
        finally { gate.Release(); }

        async Task<IResult> SaveAsync()
        {
            var seconds = Math.Max(0, (report.PositionTicks ?? 0) / TimeSpan.TicksPerSecond);
            var duration = file.DurationSeconds is { } known && known > 0 ? known : (long?)null;
            var finished = stopped && duration is { } total && seconds * 10 >= total * 9;
            if (finished)
            {
                await fileStates.UpdateAsync(file.Id, new UpdateFileWatchStateReq
                {
                    PositionSeconds = 0,
                    Watched = true,
                    DurationSeconds = duration,
                }, user, ct);
                var files = await LegacyFilesAsync(ctx,item,libs,user,ct);
                if (files.Count <= 1)
                    await states.UpdateAsync(item.Id, new UpdateUserMediaStateReq { Watched = true, ProgressSeconds = 0 }, user, ct);
                else
                    await states.UpdateAsync(item.Id, new UpdateUserMediaStateReq { ProgressSeconds = 0 }, user, ct);
                return Results.NoContent();
            }
            if (seconds > 0)
            {
                await fileStates.UpdateAsync(file.Id, new UpdateFileWatchStateReq
                {
                    PositionSeconds = seconds,
                    DurationSeconds = duration,
                }, user, ct);
                await states.UpdateAsync(item.Id, new UpdateUserMediaStateReq { ProgressSeconds = seconds }, user, ct);
            }
            else if (stopped && report.PositionTicks == 0)
            {
                await fileStates.UpdateAsync(file.Id, new UpdateFileWatchStateReq { PositionSeconds = 0 }, user, ct);
                await states.UpdateAsync(item.Id, new UpdateUserMediaStateReq { ProgressSeconds = 0 }, user, ct);
            }
            return Results.NoContent();
        }
    }

    private static async Task<IResult> Favorite(string id, HttpContext ctx, IMediaLibraryService libs,
        IUserMediaStateService states, OpenListDbContext db, CancellationToken ct)
    {
        var user = Viewer(ctx);
        var set = HttpMethods.IsPost(ctx.Request.Method);
        var itemId = Parse(id, 'c');
        if (itemId <= 0)
        {
            var (item, _) = await ResolveAsync(ctx,id, null, user, libs, db, ct);
            if (item is null) return Results.NotFound();
            itemId = item.Id;
        }
        var state = (await states.UpdateAsync(itemId, new UpdateUserMediaStateReq { Favorite = set }, user, ct)).Data;
        return state is null ? Results.NotFound() : Json(ItemData(state));
    }

    private static async Task<IResult> Played(string id, HttpContext ctx, IMediaLibraryService libs,
        IUserMediaStateService states, IUserMediaFileStateService files, OpenListDbContext db, CancellationToken ct)
    {
        var user = Viewer(ctx);
        var set = HttpMethods.IsPost(ctx.Request.Method);
        var fileId = Parse(id, 'd');
        if (fileId > 0)
        {
            var (item, file) = await ResolveAsync(ctx,id, null, user, libs, db, ct);
            if (item is null || file is null) return Results.NotFound();
            long? expected=null;
            if(item.GraphManaged==true)
            {
                expected=(await files.ListAsync(item.Id,user,ct)).Data?.SingleOrDefault(s=>s.FileId==file.Id)?.UnitRevision;
                if(expected==null)return Results.NotFound();
            }
            var saved=await files.UpdateAsync(file.Id, new UpdateFileWatchStateReq
            {
                Watched = set,
                PositionSeconds = set ? 0 : null,
                ExpectedUnitRevision=expected,
            }, user, ct);
            var updated=saved.Data;
            if(item.GraphManaged==true&&(saved.Code!=200||updated==null))return Results.StatusCode(saved.Code is 403 or 404 or 409?saved.Code:409);
            var itemState = (await states.GetAsync(item.Id, user, ct)).Data;
            return Json(new
            {
                Played = updated?.Watched ?? set,
                IsFavorite = itemState?.Favorite ?? false,
                PlayCount = 0,
                PlaybackPositionTicks = (updated?.PositionSeconds ?? 0) * TimeSpan.TicksPerSecond,
                LastPlayedDate = updated?.LastPlayedAt,
            });
        }
        var itemId = Parse(id, 'c');
        if (itemId <= 0) return Results.NotFound();
        var state = (await states.UpdateAsync(itemId, new UpdateUserMediaStateReq { Watched = set, ProgressSeconds = 0 }, user, ct)).Data;
        return state is null ? Results.NotFound() : Json(ItemData(state));
    }

    private static async Task<IResult> DisplayPreferences(string id, HttpContext ctx, JellyfinPreferenceStore prefs, CancellationToken ct)
    {
        var key = $"{Viewer(ctx).Id}:{id}";
        if (HttpMethods.IsPost(ctx.Request.Method))
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync(ct);
            if (body.Length > 32 * 1024) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            if (!string.IsNullOrWhiteSpace(body)) prefs.Set(key, body);
            return Results.NoContent();
        }
        var stored = prefs.Get(key);
        return stored is null
            ? Json(new { Id = id, Client = ctx.Request.Query["client"].ToString() })
            : Results.Text(stored, "application/json", Encoding.UTF8);
    }

    // ------------------------------------------------------------------ 剧集编号解析

    private static (int Season, int Episode) ParseEpisode(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var season = 1;
        var episode = 0;
        var match = EpisodePattern.Match(name);
        if (match.Success)
        {
            season = ParseInt(match.Groups["s"].Value, 1);
            episode = ParseInt(match.Groups["e"].Value, 0);
        }
        else
        {
            var cnEpisode = CnEpisodePattern.Match(name);
            if (cnEpisode.Success) episode = ParseInt(cnEpisode.Groups["e"].Value, 0);
            if (episode <= 0)
            {
                var word = EpisodeWordPattern.Match(name);
                if (word.Success) episode = ParseInt(word.Groups["e"].Value, 0);
            }
        }
        var cnSeason = CnSeasonPattern.Match(name);
        if (cnSeason.Success) season = SeriesFolders.ParseChineseNumber(cnSeason.Groups["s"].Value);
        if (episode <= 0)
        {
            var matches = LooseNumberPattern.Matches(name);
            if (matches.Count > 0) episode = ParseInt(matches[^1].Groups["e"].Value, 0);
        }
        if (season <= 0) season = 1;
        return (season, Math.Max(0, episode));
    }

    private static int ParseInt(string value, int fallback)
        => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;

    private static List<(MediaFile File, int Season, int Episode)> BuildEpisodes(IReadOnlyList<MediaFile> files)
    {
        var parsed = files.Select(file => (File: file, Parsed: file.Season is int season
            ? (Season: season, Episode: file.Episode ?? 0) : ParseEpisode(file.Path))).ToList();
        var result = new List<(MediaFile, int, int)>();
        foreach (var group in parsed.GroupBy(entry => entry.Parsed.Season))
        {
            var ordered = group
                .OrderBy(entry => entry.Parsed.Episode > 0 ? entry.Parsed.Episode : int.MaxValue)
                // 目录规则已经按自然顺序排列，无集号时沿用该顺序。
                .ThenBy(entry => entry.File.Season.HasValue ? "" : entry.File.Path, StringComparer.Ordinal)
                .ToList();
            var seen = new HashSet<int>(ordered.Where(entry => entry.Parsed.Episode > 0).Select(entry => entry.Parsed.Episode));
            var counter = 1;
            foreach (var entry in ordered)
            {
                var episode = entry.Parsed.Episode;
                if (episode <= 0)
                {
                    while (!seen.Add(counter)) counter++;
                    episode = counter++;
                }
                result.Add((entry.File, group.Key, episode));
            }
        }
        return result.OrderBy(e => e.Item2).ThenBy(e => e.Item3).ToList();
    }
}
