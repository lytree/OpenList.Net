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
/// 条目查询与播放端点。
/// <para>
/// 查询类（items / 单条 / 文件清单 / 海报 / 创作者）<c>AllowAnonymous</c>：
/// 游客只看得到元数据，看不到任何写入口（刮削、匹配仍需登录 + 管理权限）。
/// </para>
/// </summary>
internal static class ItemEndpoints
{
    /// <summary>按扩展名推断 Content-Type（视频/音频/图片共用一个无状态实例即可）。</summary>
    private static readonly FileExtensionContentTypeProvider ContentTypeProvider = new();

    /// <summary>挂载 <c>/items</c> 与播放接口。</summary>
    internal static RouteGroupBuilder MapItemEndpoints(this RouteGroupBuilder g)
    {
        var tickets = new Dictionary<long, (Guid Code, DateTimeOffset Expires, PlaybackSelection Target)>();
        static bool Local(HttpContext ctx) => ctx.Connection.RemoteIpAddress is { } address &&
            System.Net.IPAddress.IsLoopback(address) &&
            ctx.Request.Host.Host is "127.0.0.1" or "localhost" or "[::1]";
        g.MapPost("/playback/mpv/request", async (PlaybackSelection request, HttpContext ctx,
            ClaimsPrincipal principal, IMediaLibraryService libraries, CancellationToken ct) =>
        {
            var user = principal.ToUser();
            if (user.Id <= 0 || !Local(ctx)) return Results.StatusCode(403);
            if(request.LibraryId is long libraryId)ctx.Items["media_graph_library_scope"]=libraryId;
            var files = await libraries.ListItemFilesAsync(request.ItemId, user, ct);
            if (files.Data?.Any(f => f.Id == request.FileId && f.Availability != MediaAvailability.Missing) != true)
                return Results.NotFound();
            var code = Guid.NewGuid();
            lock (tickets) tickets[user.Id] = (code, DateTimeOffset.UtcNow.AddSeconds(60), request);
            return Results.Ok(Resp<string>.Ok(code.ToString("N")));
        });
        g.MapPost("/playback/mpv/consume", async (MpvCode request, HttpContext ctx, ClaimsPrincipal principal,
            IMediaLibraryService libraries, CancellationToken ct) =>
        {
            var user = principal.ToUser();
            if (user.Id <= 0 || !Local(ctx)) return Results.StatusCode(403);
            PlaybackSelection target;
            lock (tickets)
            {
                if (!tickets.TryGetValue(user.Id, out var ticket) || ticket.Code != request.Code ||
                    DateTimeOffset.UtcNow >= ticket.Expires) return Results.NotFound();
                tickets.Remove(user.Id);
                target = ticket.Target;
            }
            // A handoff code is one-time, not cached file authorization.
            if(target.LibraryId is long libraryId)ctx.Items["media_graph_library_scope"]=libraryId;
            var files = await libraries.ListItemFilesAsync(target.ItemId, user, ct);
            if (files.Data?.Any(f => f.Id == target.FileId && f.Availability != MediaAvailability.Missing) != true)
                return Results.NotFound();
            return Results.Ok(Resp<long[]>.Ok([target.ItemId, target.FileId]));
        });

        g.MapPost("/playback/resolve", async (PlaybackSelection request, HttpContext ctx, ClaimsPrincipal principal, IMediaLibraryService libraries,
            VideoTranscodeService video, CancellationToken ct) =>
        {
            if(request.LibraryId is long libraryId)ctx.Items["media_graph_library_scope"]=libraryId;
            var files = await libraries.ListItemFilesAsync(request.ItemId, principal.ToUser(), ct);
            var file = files.Data?.FirstOrDefault(f => f.Id == request.FileId);
            if (file is null) return Results.NotFound();
            if(libraries is MediaLibraryService graph&&await graph.GraphManagedAsync(request.ItemId,ct))
                return Results.Ok(Resp<VideoTranscodeStatus>.Ok(new VideoTranscodeStatus(false,"graph_source_direct_only",[])));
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
            if(request.LibraryId is long libraryId)ctx.Items["media_graph_library_scope"]=libraryId;
            if (string.IsNullOrWhiteSpace(request.Path)) return Results.Ok(Resp<PlaybackLocation>.Ok(Empty()));
            var path = MediaLibraryService.NormalizePath(request.Path);
            var file = await db.MediaFiles.AsNoTracking().Where(f => f.Availability != MediaAvailability.Missing).FirstOrDefaultAsync(f => f.Path == path, ct);
            if (file is null) return Results.Ok(Resp<PlaybackLocation>.Ok(Empty()));
            var item = await db.MediaItems.AsNoTracking().FirstOrDefaultAsync(i => i.Id == file.ItemId, ct);
            var user = principal.ToUser();
            if (item is null || !await libraries.CanSeeItemAsync(user, item, ct))
                return Results.Ok(Resp<PlaybackLocation>.Ok(Empty()));
            var available = (await libraries.ListItemFilesAsync(item.Id, user, ct)).Data;
            if (available?.Any(f => f.Id == file.Id) != true)
                return Results.Ok(Resp<PlaybackLocation>.Ok(Empty()));
            var firstFileId = available.OrderBy(f => f.Path, StringComparer.Ordinal).Select(f => f.Id).FirstOrDefault();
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
                UnitId=available.Single(f=>f.Id==file.Id).UnitId,
                GraphLibraries=libraries is MediaLibraryService graph&&await graph.GraphManagedAsync(item.Id,ct)?await graph.GraphSourceLibrariesAsync(user,item.Id,file.Id,ct):null,
                UnitRevision=rows.FirstOrDefault(f=>f.FileId==file.Id)?.UnitRevision,
                Title = item.Title,
                FilePath = file.Path,
                DurationSeconds = file.DurationSeconds ?? 0,
                FirstFile = file.Id == firstFileId,
                ProgressSeconds = available.Single(f=>f.Id==file.Id).UnitId!=null?rows.FirstOrDefault(f=>f.FileId==file.Id)?.PositionSeconds??0:progress,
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
        g.MapGet("/items/{id:long}", async (long id, ClaimsPrincipal principal, IMediaLibraryService libraries,OpenListDbContext db,CancellationToken ct) =>
        {
            var user=principal.ToUser();
            using var lease=MediaRootOwnershipLease.TryRead(db);
            if(lease==null)return Results.Ok(Resp.Fail("item not found",404));
            var item=await libraries.GetItemAsync(id,user,ct);
            if(item.Code==200&&libraries is MediaLibraryService real&&(await real.PersonalClaimScopesAsync(user,[id],ct)).GetValueOrDefault(id)?.Allowed.Count==0)
                return Results.Ok(Resp.Fail("item not found",404));
            return Results.Ok(item);
        }).AllowAnonymous();

        g.MapGet("/items/{id:long}/missing", async (long id, ClaimsPrincipal principal,
            IMediaLibraryService libraries, OpenListDbContext db,HttpContext http, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl="no-store";
            var user = principal.ToUser();
            using var lease=MediaRootOwnershipLease.TryRead(db);
            if(lease==null)return Results.Ok(Resp.Fail("item not found",404));
            var item = await libraries.GetItemAsync(id, user, ct);
            if (item.Code != 200 || item.Data is null) return Results.Ok(Resp.Fail("item not found", 404));
            if (libraries is MediaLibraryService graph && await graph.GraphManagedAsync(id,ct))
                return Results.Ok(Resp<object>.Ok(Array.Empty<object>()));
            var files = await db.MediaFiles.AsNoTracking()
                .Where(f => f.ItemId == id && f.Availability == MediaAvailability.Missing)
                .OrderBy(f => f.Path).ToListAsync(ct);
            if(libraries is not MediaLibraryService real)return Results.Ok(Resp.Fail("item not found",404));
            var approved=await real.PersonalFileIdsAsync(user,id,files.Select(f=>f.Id),ct);
            files=files.Where(f=>approved.Contains(f.Id)).ToList();
            var verdicts = new Dictionary<long, MediaRetentionVerdict>();
            if (files.Count > 0 && user.IsAdmin())
                await MediaRetentionPolicy.EvaluateAsync(db, [item.Data], _ => false, ct: ct, fileVerdicts: verdicts);
            var fresh=await real.PersonalFileIdsAsync(user,id,files.Select(f=>f.Id),ct);
            return Results.Ok(Resp<object>.Ok(files.Where(f=>fresh.Contains(f.Id)).Select(file => new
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
            MountService mount, OpenListDbContext db, IOperationMaintenanceGate maintenance) =>
        {
            var filePath = ctx.Request.Query["file"].ToString();
            if (string.IsNullOrWhiteSpace(filePath)) return Results.BadRequest("file is required");

            var files = await libraries.ListItemFilesAsync(id, principal.ToUser(), ctx.RequestAborted);
            if (files.Code != 200 || files.Data is null) return Results.NotFound();
            var selected = files.Data.FirstOrDefault(f => string.Equals(f.Path, filePath, StringComparison.Ordinal));
            if (selected == null) return Results.NotFound();
            if (!await MediaEndpoints.VerifyContentReadBeforeBytesAsync(ctx)) return Results.NotFound();
            // A protected response must never be reused across visibility changes.
            var graphManaged=libraries is MediaLibraryService graph && await graph.GraphManagedAsync(id,ctx.RequestAborted);
            if (graphManaged || (db.FilterContentDisplay && db.ContentReadableItems.Contains(id)))
                ctx.Response.Headers.CacheControl = "no-store";
            if (selected.SourceRootDraftId != null)
                return await LibraryRootDraftEndpoints.StreamCanonicalFileAsync(selected, id, ctx, principal,
                    db, mount, maintenance, ctx.RequestAborted);

            var upath = new UPath(filePath);
            if (!mount.Root.FileExists(upath)) return Results.NotFound();
            using var graphPermit=graphManaged?maintenance.TryEnterBackgroundOperation():null;
            using var graphLease=graphManaged&&graphPermit!=null?MediaRootOwnershipLease.TryRead(db):null;
            if(graphManaged&&graphLease==null)return Results.NotFound();
            await using var graphStream=graphManaged?mount.Root.OpenFile(upath,FileMode.Open,FileAccess.Read,FileShare.Read):null;
            if(graphManaged)
            {
                // Hold the exact NTFS object open without write/delete sharing while re-proving
                // the source/grant and while sending the original range bytes.
                if(graphStream==null||graphStream.Length!=selected.Size)return Results.NotFound();
                var fresh=await libraries.ListItemFilesAsync(id,principal.ToUser(),ctx.RequestAborted);
                if(fresh.Code!=200||fresh.Data?.Any(f=>f.Id==selected.Id&&f.Path==selected.Path)!=true)return Results.NotFound();
            }
            var repairs = ctx.RequestServices.GetRequiredService<Mp4RepairService>();
            if (!graphManaged&&await repairs.OpenAsync(mount, filePath, ctx.RequestAborted) is { } repaired)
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

            // A protected original can be read concurrently with its exact
            // private compatibility snapshot. Share read only, not write or
            // delete; leave other storage drivers and ordinary paths unchanged.
            bool shareProtectedLocal = db.FilterContentDisplay && db.ContentReadableItems.Contains(id) &&
                mount.FindDriverForPath(filePath)?.GetType().FullName=="OpenList.Drivers.Local.LocalDriver";
            await using var stream = graphStream??(shareProtectedLocal
                ? mount.Root.OpenFile(upath, FileMode.Open, FileAccess.Read, FileShare.Read)
                : mount.Root.OpenFile(upath, FileMode.Open, FileAccess.Read));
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
            var db=ctx.RequestServices.GetRequiredService<OpenListDbContext>();
            if(libraries is MediaLibraryService graph&&await graph.GraphManagedAsync(id,ctx.RequestAborted))
            {
                var approved=await graph.GraphArtworkBytesAsync(user,id,kind,ctx.RequestAborted);
                if(approved==null)return Results.NotFound();
                ctx.Response.Headers.CacheControl="no-store";
                return Results.File(approved.Value.Bytes,MediaImages.ContentTypeOf(approved.Value.Path));
            }
            if(db.FilterContentDisplay)
                return await LibraryRootDraftEndpoints.ServePublishedArtworkAsync(id,kind,user,db,
                    ctx.RequestServices.GetRequiredService<MountService>(),ctx);
            var path = kind.Equals("backdrop", StringComparison.OrdinalIgnoreCase)
                ? item.Data.BackdropPath
                : item.Data.PosterPath;
            return await MediaImages.ServeAsync(path, user, fs, ctx, ctx.RequestAborted);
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
            var db=ctx.RequestServices.GetRequiredService<OpenListDbContext>();
            if(libraries is MediaLibraryService graph&&await graph.GraphManagedAsync(id,ctx.RequestAborted))return Results.NotFound();
            if(db.FilterContentDisplay)
            {
                // An isolated mixed legacy catalog must not enable a legacy
                // path-based decoder through the newly allowlisted route.
                if(!db.ContentProtectedLibraries.Contains(item.Data.LibraryId)||requested.Count!=1||
                    !long.TryParse(requested,out var exactId)||exactId!=file.Id)
                    return Results.NotFound();
                return await LibraryRootDraftEndpoints.ServePublishedSpriteAsync(id,item.Data.LibraryId,file.Id,db,
                    ctx.RequestServices.GetRequiredService<MountService>(),sprites,ctx);
            }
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

        return g;
    }
}

internal sealed record PlaybackSelection(long ItemId, long FileId, long? LibraryId=null);

/// <summary>按 VFS 路径定位媒体文件（资源库视频预览接入续播/进度/元数据用）。</summary>
internal sealed record PlaybackLocateReq(string Path,long? LibraryId=null);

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
    [JsonPropertyName("unit_id"),JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public Guid? UnitId { get; set; }
    [JsonPropertyName("unit_revision"),JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public long? UnitRevision { get; set; }
    [JsonPropertyName("graph_libraries"),JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<MediaGraphLibraryView>? GraphLibraries { get; set; }
    public string Title { get; set; } = string.Empty;
    [JsonPropertyName("file_path")] public string FilePath { get; set; } = string.Empty;
    [JsonPropertyName("duration_seconds")] public int DurationSeconds { get; set; }
    [JsonPropertyName("first_file")] public bool FirstFile { get; set; }
    [JsonPropertyName("progress_seconds")] public long ProgressSeconds { get; set; }
    [JsonPropertyName("file_states")] public List<UserMediaFileState> FileStates { get; set; } = [];
}

internal sealed record MpvCode(Guid Code);
