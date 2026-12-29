using OpenList.Infrastructure.Transcode;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Vfs;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

/// <summary>
/// 条目查询与元数据刮削端点。
/// <para>
/// 查询类（items / 单条 / 文件清单 / 海报 / 创作者）<c>AllowAnonymous</c>：
/// 游客只看得到元数据，看不到任何写入口（刮削、匹配仍需登录 + 管理权限）。
/// </para>
/// </summary>
internal static class ItemEndpoints
{
    /// <summary>按扩展名推断 Content-Type（视频/音频/图片共用一个无状态实例即可）。</summary>
    private static readonly FileExtensionContentTypeProvider ContentTypeProvider = new();

    /// <summary>挂载 <c>/items</c> 与整库刮削接口。</summary>
    internal static RouteGroupBuilder MapItemEndpoints(this RouteGroupBuilder g)
    {
        g.MapPost("/search/rebuild", async (ClaimsPrincipal principal, OpenListDbContext db, CancellationToken ct) =>
        {
            if (!principal.IsAdmin()) return Results.StatusCode(403);
            return Results.Ok(Resp<int>.Ok(await MediaTextIndex.Rebuild(db, ct)));
        });
        var tickets = new Dictionary<long, (Guid Code, DateTimeOffset Expires, PlaybackSelection Target)>();
        static bool Local(HttpContext ctx) => ctx.Connection.RemoteIpAddress is { } address &&
            System.Net.IPAddress.IsLoopback(address) &&
            ctx.Request.Host.Host is "127.0.0.1" or "localhost" or "[::1]";
        g.MapPost("/playback/mpv/request", async (PlaybackSelection request, HttpContext ctx,
            ClaimsPrincipal principal, IMediaLibraryService libraries, CancellationToken ct) =>
        {
            var user = principal.ToUser();
            if (user.Id <= 0 || !Local(ctx)) return Results.StatusCode(403);
            var files = await libraries.ListItemFilesAsync(request.ItemId, user, ct);
            if (files.Data?.Any(f => f.Id == request.FileId && f.Availability != MediaAvailability.Missing) != true)
                return Results.NotFound();
            var code = Guid.NewGuid();
            lock (tickets) tickets[user.Id] = (code, DateTimeOffset.UtcNow.AddSeconds(60), request);
            return Results.Ok(Resp<string>.Ok(code.ToString("N")));
        });
        g.MapPost("/playback/mpv/consume", (MpvCode request, HttpContext ctx, ClaimsPrincipal principal) =>
        {
            var user = principal.ToUser();
            if (user.Id <= 0 || !Local(ctx)) return Results.StatusCode(403);
            lock (tickets)
            {
                if (!tickets.TryGetValue(user.Id, out var ticket) || ticket.Code != request.Code ||
                    DateTimeOffset.UtcNow >= ticket.Expires) return Results.NotFound();
                tickets.Remove(user.Id);
                return Results.Ok(Resp<long[]>.Ok([ticket.Target.ItemId, ticket.Target.FileId]));
            }
        });

        g.MapPost("/playback/resolve", async (PlaybackSelection request, ClaimsPrincipal principal, IMediaLibraryService libraries,
            VideoTranscodeService video, CancellationToken ct) =>
        {
            var files = await libraries.ListItemFilesAsync(request.ItemId, principal.ToUser(), ct);
            var file = files.Data?.FirstOrDefault(f => f.Id == request.FileId);
            if (file is null) return Results.NotFound();
            return Results.Ok(Resp<VideoTranscodeStatus>.Ok(await video.GetStatusAsync(file.Path, ct)));
        });

        // POST /api/media/playback/locate — 资源库文件预览按 VFS 路径定位媒体条目/文件与个人续播状态
        //
        // 文件预览页只拿到 VFS 路径，但续播、观看进度、书签、时间轴精灵图与转码探测都挂在媒体文件 id 上。
        // 未入库或对当前用户不可见的文件返回零值（预览仍可正常播放，只是不带媒体域能力）；
        // 游客匿名可调，但个人状态为空 —— 与「游客只读公开元数据」的口径一致。
        g.MapPost("/playback/locate", async (PlaybackLocateReq request, HttpContext ctx, ClaimsPrincipal principal,
            OpenListDbContext db, IMediaLibraryService libraries, IUserMediaStateService states,
            IUserMediaFileStateService fileStates, CancellationToken ct) =>
        {
            static PlaybackLocation Empty() => new() { FileStates = [] };
            if (string.IsNullOrWhiteSpace(request.Path)) return Results.Ok(Resp<PlaybackLocation>.Ok(Empty()));
            var path = MediaLibraryService.NormalizePath(request.Path);
            var file = await db.MediaFiles.AsNoTracking().Where(f => f.Availability != MediaAvailability.Missing).FirstOrDefaultAsync(f => f.Path == path, ct);
            if (file is null) return Results.Ok(Resp<PlaybackLocation>.Ok(Empty()));
            var item = await db.MediaItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == file.ItemId, ct);
            var user = principal.ToUser();
            if (item is null || !await libraries.CanSeeItemAsync(user, item, ct))
                return Results.Ok(Resp<PlaybackLocation>.Ok(Empty()));
            var firstFileId = await db.MediaFiles.AsNoTracking().Where(f => f.Availability != MediaAvailability.Missing).Where(f => f.ItemId == item.Id)
                .OrderBy(f => f.Path).Select(f => f.Id).FirstOrDefaultAsync(ct);
            long progress = 0;
            List<UserMediaFileState> rows = [];
            if (ctx.User.Identity?.IsAuthenticated == true)
            {
                var state = await states.GetAsync(item.Id, user, ct);
                if (state.Code == 200 && state.Data is not null) progress = state.Data.ProgressSeconds;
                var result = await fileStates.ListAsync(item.Id, user, ct);
                if (result.Code == 200 && result.Data is not null) rows = result.Data;
            }
            return Results.Ok(Resp<PlaybackLocation>.Ok(new PlaybackLocation
            {
                ItemId = item.Id,
                FileId = file.Id,
                Title = item.Title,
                FilePath = file.Path,
                DurationSeconds = file.DurationSeconds ?? 0,
                FirstFile = file.Id == firstFileId,
                ProgressSeconds = progress,
                FileStates = rows,
            }));
        }).AllowAnonymous();

        // GET /api/media/items?library_id=&page=&per_page=&status=&keyword=
        //                   &genre=&year_from=&year_to=&rating_min=&person_id=
        //                   &studio_id=&series_id=&sort=&desc=
        //                   &state=fresh|played|flagged|later|favorite|in-progress
        // sort=favorited 按当前用户收藏时间倒序（未收藏/无状态行的排后面）
        g.MapGet("/items", async (HttpContext ctx, ClaimsPrincipal principal, IMediaLibraryService libraries) =>
        {
            var q = ctx.Request.Query;
            var query = new MediaItemQuery
            {
                LibraryId = MediaQuery.Int(q, "library_id", 0),
                Page = MediaQuery.Int(q, "page", 1),
                PerPage = MediaQuery.Int(q, "per_page", 30),
                Field = MediaQuery.Text(q, "field"),
                FieldValue = MediaQuery.Text(q, "field_value"),
                Keyword = MediaQuery.Text(q, "keyword"),
                Status = MediaQuery.IntOrNull(q, "status") is { } st ? (MediaItemStatus)st : null,
                Genre = MediaQuery.Text(q, "genre"),
                Genres = MediaQuery.Csv(q, "genres"),
                Years = MediaQuery.IntCsv(q, "years"),
                YearFrom = MediaQuery.IntOrNull(q, "year_from"),
                YearTo = MediaQuery.IntOrNull(q, "year_to"),
                RatingMin = MediaQuery.DoubleOrNull(q, "rating_min"),
                PersonId = MediaQuery.LongOrNull(q, "person_id"),
                StudioId = MediaQuery.LongOrNull(q, "studio_id"),
                SeriesId = MediaQuery.LongOrNull(q, "series_id"),
                Sort = MediaQuery.Text(q, "sort"),
                Desc = MediaQuery.BoolOrNull(q, "desc"),
                State = MediaQuery.Text(q, "state"),
            };
            return Results.Ok(await libraries.ListItemsAsync(query, principal.ToUser()));
        }).AllowAnonymous();

        g.MapPost("/items/query", async (MediaItemQuery query, ClaimsPrincipal principal, IMediaLibraryService libraries, CancellationToken ct) =>
        {
            if (query.Filters is { } filters && (filters.Count > 16 || filters.Any(pair =>
                pair.Key.Length is 0 or > 48 || string.IsNullOrWhiteSpace(pair.Value) || pair.Value.Length > 4096)))
                return Results.Ok(Resp.Fail("Invalid field filters", 400));
            return Results.Ok(await libraries.ListItemsAsync(query, principal.ToUser(), ct));
        }).AllowAnonymous();

        // GET /api/media/items/{id}
        g.MapGet("/items/{id:long}", async (long id, ClaimsPrincipal principal, IMediaLibraryService libraries) =>
            Results.Ok(await libraries.GetItemAsync(id, principal.ToUser()))).AllowAnonymous();

        g.MapGet("/items/{id:long}/missing", async (long id, ClaimsPrincipal principal,
            IMediaLibraryService libraries, OpenListDbContext db, CancellationToken ct) =>
        {
            var user = principal.ToUser();
            var item = await libraries.GetItemAsync(id, user, ct);
            if (item.Code != 200 || item.Data is null) return Results.Ok(Resp.Fail("item not found", 404));
            var files = await db.MediaFiles.AsNoTracking()
                .Where(f => f.ItemId == id && f.Availability == MediaAvailability.Missing)
                .OrderBy(f => f.Path).ToListAsync(ct);
            var verdicts = new Dictionary<long, MediaRetentionVerdict>();
            if (files.Count > 0 && user.IsAdmin())
                await MediaRetentionPolicy.EvaluateAsync(db, [item.Data], _ => false, ct: ct, fileVerdicts: verdicts);
            return Results.Ok(Resp<object>.Ok(files.Select(file => new
            {
                fileId = user.IsAdmin() ? (long?)file.Id : null,
                name = System.IO.Path.GetFileName(file.Path),
                disposition = verdicts.GetValueOrDefault(file.Id)?.Disposition.ToString(),
                reasons = verdicts.GetValueOrDefault(file.Id)?.Reasons,
            })));
        }).AllowAnonymous();

        // GET /api/media/items/{id}/files
        g.MapGet("/items/{id:long}/files", async (long id, ClaimsPrincipal principal, IMediaLibraryService libraries) =>
            Results.Ok(await libraries.ListItemFilesAsync(id, principal.ToUser()))).AllowAnonymous();

        // GET|HEAD /api/media/items/{id}/stream?file= — 游客播放公开媒体。
        //
        // 登录用户走 `/api/fs/get` 拿签名直链（`/p/...`），游客没有登录态、也拿不到签名，
        // 因此这里由服务端以系统身份经 VFS 直接代理文件（支持 Range），绕开签名链路。
        // 可见性两道闸：条目属于公开库（ListItemsFiles 内部按 CanSeeItem 判定），
        // 且 `file` 必须真的在该条目的文件清单里 —— 否则就变成任意路径读取接口。
        g.MapMethods("/items/{id:long}/stream", ["GET", "HEAD"], async (
            long id,
            HttpContext ctx,
            ClaimsPrincipal principal,
            IMediaLibraryService libraries,
            MountService mount) =>
        {
            var filePath = ctx.Request.Query["file"].ToString();
            if (string.IsNullOrWhiteSpace(filePath)) return Results.BadRequest("file is required");

            var files = await libraries.ListItemFilesAsync(id, principal.ToUser(), ctx.RequestAborted);
            if (files.Code != 200 || files.Data is null) return Results.NotFound();
            if (!files.Data.Any(f => string.Equals(f.Path, filePath, StringComparison.Ordinal)))
                return Results.NotFound();

            var upath = new UPath(filePath);
            if (!mount.Root.FileExists(upath)) return Results.NotFound();
            var repairs = ctx.RequestServices.GetRequiredService<Mp4RepairService>();
            if (await repairs.OpenAsync(mount, filePath, ctx.RequestAborted) is { } repaired)
                return Results.Stream(repaired, "video/mp4", enableRangeProcessing: true);
            var entry = mount.Root.GetFileEntry(upath);

            long fileSize = entry.Length;
            long start = 0;
            long end = fileSize > 0 ? fileSize - 1 : 0;
            var partial = false;

            var range = ctx.Request.GetTypedHeaders().Range;
            if (range is { Ranges.Count: > 0 } && fileSize > 0)
            {
                var r = range.Ranges.First();
                if (r.From.HasValue)
                {
                    start = (long)r.From.Value;
                    if (r.To.HasValue) end = Math.Min(fileSize - 1, (long)r.To.Value);
                }
                else if (r.To.HasValue)
                {
                    // 后缀区间（`bytes=-N`）：取最后 N 字节。
                    var suffix = Math.Min((long)r.To.Value, fileSize);
                    start = fileSize - suffix;
                    end = fileSize - 1;
                }
                if (start < 0 || start >= fileSize || start > end)
                    return Results.StatusCode(StatusCodes.Status416RangeNotSatisfiable);
                partial = true;
            }

            ctx.Response.StatusCode = partial
                ? StatusCodes.Status206PartialContent
                : StatusCodes.Status200OK;
            ctx.Response.ContentType = ContentTypeProvider.TryGetContentType(entry.Name, out var contentType)
                ? contentType
                : "application/octet-stream";
            ctx.Response.ContentLength = fileSize == 0 ? 0 : end - start + 1;
            ctx.Response.Headers.AcceptRanges = "bytes";
            if (partial) ctx.Response.Headers.ContentRange = $"bytes {start}-{end}/{fileSize}";
            ctx.Response.Headers.LastModified = entry.LastWriteTime.ToString("R");

            // HEAD 只探测头，不打开文件流（云盘驱动打开一次就是一次真实请求）。
            if (HttpMethods.IsHead(ctx.Request.Method)) return Results.Empty;

            await using var stream = mount.Root.OpenFile(upath, FileMode.Open, FileAccess.Read);
            if (start > 0) stream.Seek(start, SeekOrigin.Begin);
            var buffer = new byte[81920];
            long remaining = end - start + 1;
            while (remaining > 0)
            {
                var read = await stream.ReadAsync(
                    buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)), ctx.RequestAborted);
                if (read <= 0) break;
                await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, read), ctx.RequestAborted);
                remaining -= read;
            }
            return Results.Empty;
        }).AllowAnonymous();

        // GET /api/media/items/{id}/image?kind=poster|backdrop
        //
        // 海报/背景图的专用读端点。前端网格**不能**自己拼 /d 链接或逐条 fs/get：
        // 一页 30 张海报就是 30 次带签名的元数据往返，而媒体页关心的只有「这张图」。
        // 可见性由 GetItemAsync 的 BasePath 过滤兜底 —— 拿不到条目就拿不到图。
        // 三种形态（404 / 302 外链 / 直读）见 MediaImages。
        g.MapGet("/items/{id:long}/image", async (
            long id,
            HttpContext ctx,
            ClaimsPrincipal principal,
            IMediaLibraryService libraries,
            IFileSystemService fs) =>
        {
            var user = principal.ToUser();
            var item = await libraries.GetItemAsync(id, user);
            if (item.Code != 200 || item.Data is null) return Results.NotFound();

            var kind = MediaQuery.Text(ctx.Request.Query, "kind") ?? "poster";
            var path = kind.Equals("backdrop", StringComparison.OrdinalIgnoreCase)
                ? item.Data.BackdropPath
                : item.Data.PosterPath;
            return await MediaImages.ServeAsync(path, user, fs, ctx.RequestAborted);
        }).AllowAnonymous();

        // GET /api/media/items/{id}/credits — 创作者列表
        g.MapGet("/items/{id:long}/credits", async (long id, ClaimsPrincipal principal, IMediaMetadataService metadata) =>
            Results.Ok(await metadata.ListItemCreditsAsync(id, principal.ToUser()))).AllowAnonymous();

        // GET /api/media/items/{id}/sprite[?meta=1] — 时间轴预览精灵图（10×10 帧）
        //
        // 一次生成 100 帧供播放器进度条悬停预览；`?meta=1` 返回网格参数与图片地址，
        // 否则直接返回 JPEG 字节。可见性复用它上面的条目 / 文件清单两道闸：
        // 拿不到条目或文件就拿不到截图，私有库对游客同样 404。
        g.MapGet("/items/{id:long}/sprite", async (
            long id,
            HttpContext ctx,
            ClaimsPrincipal principal,
            IMediaLibraryService libraries,
            MediaSpriteService sprites) =>
        {
            var user = principal.ToUser();
            var item = await libraries.GetItemAsync(id, user, ctx.RequestAborted);
            if (item.Code != 200 || item.Data is null) return Results.NotFound();

            var files = await libraries.ListItemFilesAsync(id, user, ctx.RequestAborted);
            if (files.Code != 200 || files.Data is not { Count: > 0 }) return Results.NotFound();

            var requested = ctx.Request.Query["file_id"];
            var file = requested.Count == 0 ? files.Data[0] :
                long.TryParse(requested, out var fileId) ? files.Data.FirstOrDefault(f => f.Id == fileId) : null;
            if (file is null) return Results.NotFound();
            var result = await sprites.GetAsync(file.Path, file.DurationSeconds, ctx.RequestAborted);

            if (result.Status == SpriteStatus.Ok && result.Data is not null && result.Meta is not null)
            {
                if (ctx.Request.Query.ContainsKey("meta"))
                {
                    var token = ctx.Request.Query["access_token"].ToString();
                    var url = token.Length > 0
                        ? $"/api/media/items/{id}/sprite?file_id={file.Id}&access_token={Uri.EscapeDataString(token)}"
                        : $"/api/media/items/{id}/sprite?file_id={file.Id}";
                    return Results.Ok(Resp<SpriteMetaResponse>.Ok(new SpriteMetaResponse
                    {
                        Columns = result.Meta.Columns,
                        Rows = result.Meta.Rows,
                        FrameWidth = result.Meta.FrameWidth,
                        FrameHeight = result.Meta.FrameHeight,
                        IntervalSeconds = result.Meta.IntervalSeconds,
                        Url = url,
                    }));
                }

                ctx.Response.Headers.CacheControl = "private, max-age=3600";
                return Results.File(result.Data, "image/jpeg");
            }

            if (result.Reason is not null) ctx.Response.Headers["X-Sprite-Reason"] = result.Reason;
            if (ctx.Request.Query.ContainsKey("meta") && result.Status == SpriteStatus.Unsupported)
                return Results.Ok(Resp.Fail(result.Reason ?? "sprite unavailable", 415));
            return result.Status == SpriteStatus.Unsupported
                ? Results.StatusCode(StatusCodes.Status415UnsupportedMediaType)
                : Results.NotFound();
        }).AllowAnonymous();

        // ---------- 刮削 ----------
        //
        // 三个粒度，对应三种真实意图（都不是「整库按钮」能替代的）：
        //   条目级  /items/{id}/scrape            —— 详情页那条「刮削」按钮；
        //   文件级  /items/{id}/files/{fid}/scrape/run —— 同一目录混装多个视频时，只按某个文件名去搜；
        //   选中级  /items/scrape                 —— 列表页勾几条一起刮（不看状态，明确要重刮）。
        // 三种都接受 `provider` 参数（tmdb / code），可选值由 /scrape/providers 下发。

        // GET /api/media/scrape/providers — 可选刮削源及配置状态
        g.MapGet("/scrape/providers", async (ClaimsPrincipal principal, IMediaMetadataService metadata) =>
            Results.Ok(await metadata.ListScrapeSourcesAsync(principal.ToUser())));

        // POST /api/media/items/scrape  body: { item_ids: [...], provider?: "tmdb"|"code" }
        //
        // 勾选后批量：后台逐条跑（每条间隔 250ms），立即返回 { run_key, total }，
        // 进度用 GET /scrape/runs/{key} 轮询。路径放在 /items/scrape 而不是 /items/{id} 系列，
        // 靠 `{id:long}` 的约束把两者分开（"scrape" 不是 long）。
        g.MapPost("/items/scrape", async (
            MediaScrapeSelectionRequest body, ClaimsPrincipal principal, IMediaMetadataService metadata) =>
            Results.Ok(await metadata.ScrapeItemsAsync(body.ItemIds ?? [], principal.ToUser(), body.Provider)));

        // GET /api/media/scrape/runs/{key} — 选中批次的进度
        g.MapGet("/scrape/runs/{key}", async (string key, IMediaMetadataService metadata) =>
            Results.Ok(await metadata.GetScrapeRunAsync(key)));

        // POST /api/media/items/{id}/files/{fileId}/scrape?enabled=true|false
        // 单个视频文件的「参与刮削」开关；全部文件都关闭时该条目不再自动刮削。
        g.MapPost("/items/{id:long}/files/{fileId:long}/scrape", async (
            long id, long fileId, HttpContext ctx, ClaimsPrincipal principal, IMediaLibraryService libraries) =>
        {
            var enabled = MediaQuery.BoolOrNull(ctx.Request.Query, "enabled") ?? true;
            return Results.Ok(await libraries.SetFileScrapeEnabledAsync(
                id, fileId, enabled, principal.ToUser(), ctx.RequestAborted));
        });

        // POST /api/media/items/{id}/files/{fileId}/scrape/run — 只刮这一个视频
        //
        // 与上面那条只差一个 /run：/scrape 是开关，/scrape/run 是动作。合在一条路径上
        // 靠 query 区分会让「开、关、立刻刮」三种意图挤在一个动词里，前端也难写。
        g.MapPost("/items/{id:long}/files/{fileId:long}/scrape/run", async (
            long id, long fileId, HttpContext ctx, ClaimsPrincipal principal, IMediaMetadataService metadata) =>
        {
            var provider = MediaQuery.Text(ctx.Request.Query, "provider");
            return Results.Ok(await metadata.ScrapeItemAsync(id, principal.ToUser(), provider, fileId));
        });

        // POST /api/media/items/{id}/scrape — 自动刮削单条（?provider= 可选：tmdb 默认 / code 番号）
        g.MapPost("/items/{id:long}/scrape", async (long id, HttpContext ctx, ClaimsPrincipal principal, IMediaMetadataService metadata) =>
        {
            var provider = MediaQuery.Text(ctx.Request.Query, "provider");
            return Results.Ok(await metadata.ScrapeItemAsync(id, principal.ToUser(), provider));
        });

        // POST /api/media/items/{id}/match?provider_id= — 人工指定匹配
        g.MapPost("/items/{id:long}/match", async (long id, HttpContext ctx, ClaimsPrincipal principal, IMediaMetadataService metadata) =>
        {
            var providerId = ctx.Request.Query["provider_id"].ToString();
            return Results.Ok(await metadata.MatchItemAsync(id, providerId, principal.ToUser()));
        });

        // GET /api/media/scrape/tasks — 各库刮削状态（管理台「整库刮削」按钮的数据源）
        //
        // 与 GET /media/tasks（扫描任务）分开而不是合并：扫描状态回答「文件发现了多少」，
        // 刮削状态回答「元数据还差多少」，两者的生命周期与轮询用途都不同。
        // 路径挂 /scrape/tasks 而不是 /libraries/scrape，避免与 /libraries/{id} 系列混淆。
        g.MapGet("/scrape/tasks", async (ClaimsPrincipal principal, IMediaMetadataService metadata) =>
            Results.Ok(await metadata.ListScrapeTasksAsync(principal.ToUser())));

        // POST /api/media/libraries/{id}/scrape — 批量刮削整库（后台）
        g.MapPost("/libraries/{id:long}/scrape", async (long id, ClaimsPrincipal principal, IMediaMetadataService metadata) =>
            Results.Ok(await metadata.ScrapeLibraryAsync(id, principal.ToUser())));

        // POST /api/media/libraries/{id}/scrape/cancel — 中止整库刮削
        //
        // 批量刮削每条之间 sleep 250ms、上限 2000 条，一轮可能要跑 8 分钟；
        // 没有这个入口的话「开始」之后就只能等它自己跑完。
        g.MapPost("/libraries/{id:long}/scrape/cancel", async (long id, ClaimsPrincipal principal, IMediaMetadataService metadata) =>
            Results.Ok(await metadata.CancelScrapeAsync(id, principal.ToUser())));

        return g;
    }
}

/// <summary>
/// 「勾选若干条目刮削」的请求体。
/// <para>
/// 用 POST 而不是把 id 串进 query：一次能勾 200 条，URL 长度会顶到网关限制；
/// 而且这是**动作**（会写元数据、写 NFO），不该长得像一次 GET 查询。
/// </para>
/// </summary>
internal sealed class MediaScrapeSelectionRequest
{
    /// <summary>选中的条目 id（后端会去重、剔除不可见的）。</summary>
    [System.Text.Json.Serialization.JsonPropertyName("item_ids")]
    public List<long>? ItemIds { get; set; }

    /// <summary>刮削源（<c>tmdb</c> / <c>code</c>）；省略时按条目自动挑。</summary>
    public string? Provider { get; set; }
}

internal sealed record PlaybackSelection(long ItemId, long FileId);

/// <summary>按 VFS 路径定位媒体文件（资源库视频预览接入续播/进度/元数据用）。</summary>
internal sealed record PlaybackLocateReq(string Path);

/// <summary>
/// 资源库预览定位结果。
/// <para>
/// 文件未入库或不可见时 <see cref="ItemId"/> / <see cref="FileId"/> 为 0；
/// 个人状态只在已登录时填充（<see cref="ProgressSeconds"/> 为条目级进度，
/// <see cref="FileStates"/> 为文件级状态清单，前端据此复用统一的按文件续播规则）。
/// </para>
/// </summary>
internal sealed class PlaybackLocation
{
    [JsonPropertyName("item_id")] public long ItemId { get; set; }
    [JsonPropertyName("file_id")] public long FileId { get; set; }
    public string Title { get; set; } = string.Empty;
    [JsonPropertyName("file_path")] public string FilePath { get; set; } = string.Empty;
    [JsonPropertyName("duration_seconds")] public int DurationSeconds { get; set; }
    [JsonPropertyName("first_file")] public bool FirstFile { get; set; }
    [JsonPropertyName("progress_seconds")] public long ProgressSeconds { get; set; }
    [JsonPropertyName("file_states")] public List<UserMediaFileState> FileStates { get; set; } = [];
}

internal sealed record MpvCode(Guid Code);
