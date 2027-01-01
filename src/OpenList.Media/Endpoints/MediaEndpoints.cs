using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Infrastructure.Data;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Infrastructure.Services;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

/// <summary>
/// <c>/api/media</c> 路由组入口：只负责分组与子域挂载，具体端点分散在同目录的
/// <c>*Endpoints.cs</c> 里（库 / 条目 / 个人状态 / 播放列表 / 聚合 / 字幕）。
/// <para>
/// 分组整体 <c>RequireAuthorization()</c>，**浏览类只读端点逐个 <c>AllowAnonymous</c>**：
/// 媒体库是站点的公开门面，未登录的游客也能进去看（默认落地页就是 <c>/media</c>），
/// 而个人状态（收藏/进度/观看会话）与所有写操作（建库、扫描、刮削、播放列表、字幕写回）
/// 仍然需要登录。这与 <c>FsEndpoints</c> 的做法一致：组上挂要求，端点里开例外。
/// </para>
/// <para>
/// 匿名请求的身份是 <c>ClaimsPrincipal.ToUser()</c> 产出的 Guest（Id=0、BasePath=null），
/// 因此游客**能看全部媒体库**；登录用户仍按自己的 BasePath 过滤。库管理、扫描、刮削的
/// 管理权限在服务层按 <see cref="OpenList.Core.Models.User.CanManageMediaLibrary"/> 校验。
/// </para>
/// <para>
/// 「游客能不能进媒体」是可配置的（设置项 <c>media_guest_access</c>，默认开）。这里用
/// **组级 endpoint filter** 统一拦，而不是去改每个端点的 <c>AllowAnonymous</c>：
/// <c>AllowAnonymous</c> 是启动期常量，改成运行时判断就得把十几个端点各抄一遍。
/// 过滤器在授权中间件之后执行，所以已验证的请求直接放行，只有匿名的才去问开关。
/// </para>
/// </summary>
public static class MediaEndpoints
{
    /// <summary>注册 <c>/api/media</c> 路由组（整体需登录，只读浏览端点匿名，匿名是否放行看设置）。</summary>
    private static readonly object PublicationScopeKey=new();
    private static bool IsAuditedPersonalRead(HttpRequest request)
    {
        var path=request.Path.Value??"";
        var get=HttpMethods.IsGet(request.Method)||HttpMethods.IsHead(request.Method);
        return get&&(path is "/api/media/favorites" or "/api/media/in-progress" or "/api/media/watch-later" or
            "/api/media/flagged" or "/api/media/unseen" or "/api/media/taste" or "/api/media/watch/history" or
            "/api/media/watch/stats" or "/api/media/playlists" ||
            System.Text.RegularExpressions.Regex.IsMatch(path,@"^/api/media/(?:items/[0-9]+/(?:state|file-states)|files/[0-9]+/bookmarks|playlists/[0-9]+)$"))||
            HttpMethods.IsPost(request.Method)&&path=="/api/media/items/states";
    }

    private static bool IsAuditedPersonalWrite(HttpRequest request)
    {
        var path=request.Path.Value??"";
        return HttpMethods.IsPost(request.Method)&&(path is "/api/media/watch/report" or "/api/media/playlists" or
            "/api/media/playlists/add"||System.Text.RegularExpressions.Regex.IsMatch(path,
            @"^/api/media/(?:items/[0-9]+/(?:state|progress/clear)|files/[0-9]+/(?:state|bookmarks)|playlists/[0-9]+/(?:update|delete|items(?:/remove|/reorder)?))$"));
    }

    // Ordinary association metadata and independently proven person portraits.
    // Sprite and unreviewed image sources/writes remain blocked.
    private static bool IsAuditedAssociationRead(HttpRequest request)
    {
        if(!HttpMethods.IsGet(request.Method)&&!HttpMethods.IsHead(request.Method))return false;
        var path=request.Path.Value??"";
        return path is "/api/media/persons" or "/api/media/studios" or "/api/media/series" or "/api/media/tags" ||
            System.Text.RegularExpressions.Regex.IsMatch(path,
            @"^/api/media/(?:persons/[0-9]+(?:/items|/image)?|(?:studios|series)/[0-9]+(?:/items)?|tags/[0-9]+/items|items/[0-9]+/(?:credits|tags))$");
    }

    private static bool IsAuditedContentRead(HttpRequest request)
    {
        var path=request.Path.Value??"";
        var get=HttpMethods.IsGet(request.Method)||HttpMethods.IsHead(request.Method);
        return get&&(path is "/api/media/items" or "/api/media/libraries" or "/api/media/home" or
            "/api/media/stats" or "/api/media/facets" or "/api/media/search" ||
            System.Text.RegularExpressions.Regex.IsMatch(path,@"^/api/media/(?:items/[0-9]+(?:/files|/stream|/image|/sprite|/(?:subtitles|danmaku)(?:/raw)?)?|libraries/[0-9]+)$"))||
            HttpMethods.IsPost(request.Method)&&path=="/api/media/items/query";
    }

    internal static async Task<bool> VerifyContentReadBeforeBytesAsync(HttpContext http)
    {
        if(!http.Items.TryGetValue(PublicationScopeKey,out var value)||value is not ContentReadScope prior)return true;
        try
        {
            var next=await LibraryRootDraftEndpoints.CaptureContentReadScopeAsync(http.User.ToUser(),
                http.RequestServices.GetRequiredService<OpenListDbContext>(),http.RequestServices.GetRequiredService<MountService>(),http.RequestAborted);
            return next.Digest==prior.Digest;
        }
        catch(Exception ex) when (ex is not OperationCanceledException){return false;}
    }

    private static async ValueTask<object?> ContentPublicationFilterAsync(EndpointFilterInvocationContext context,EndpointFilterDelegate next)
    {
        var http=context.HttpContext;
        var gate=http.RequestServices.GetService<ContentPublicationRuntime>();
        if(gate?.IsolatedEnabled!=true||http.Request.Path.StartsWithSegments("/api/media/manage"))
            return await next(context);
        var db=http.RequestServices.GetRequiredService<OpenListDbContext>();
        var mount=http.RequestServices.GetRequiredService<MountService>();
        var maintenance=http.RequestServices.GetRequiredService<IOperationMaintenanceGate>();
        using var permit=maintenance.TryEnterBackgroundOperation();
        using var lease=permit==null?null:MediaRootOwnershipLease.TryRead(db);
        if(lease==null)return Results.Ok(Resp.Fail("content visibility unavailable",409));
        ContentReadScope scope;
        try{scope=await LibraryRootDraftEndpoints.CaptureContentReadScopeAsync(http.User.ToUser(),db,mount,http.RequestAborted);}
        catch(Exception ex) when(ex is not OperationCanceledException){return Results.Ok(Resp.Fail("content visibility unavailable",409));}
        if(scope.ProtectedLibraries.Length==0)return await next(context);
        var personalRead=IsAuditedPersonalRead(http.Request);
        var personalWrite=IsAuditedPersonalWrite(http.Request);
        if(!IsAuditedContentRead(http.Request)&&!IsAuditedAssociationRead(http.Request)&&!personalRead&&!personalWrite)
            return Results.Ok(Resp.Fail("content consumer not enabled",409));
        if((personalRead||personalWrite)&&http.User.UserId() is not >0)
            return Results.Unauthorized();
        db.FilterMediaDisplay=true;
        scope.Apply(db);
        http.Items[PublicationScopeKey]=scope;
        if(personalWrite)return await RunContentPersonalWriteAsync(context,next,db,scope);
        var result=await next(context);
        if((http.Request.Path.Value??"").EndsWith("/stream",StringComparison.Ordinal))return result;
        if(!await VerifyContentReadBeforeBytesAsync(http))return Results.Ok(Resp.Fail("content visibility changed; refresh",409));
        return result;
    }

    // Every experimental personal write, including multi-SaveChanges playlist
    // operations, is kept uncommitted until a fresh independent read of current
    // source/ACL/publication evidence succeeds. A failed business response is
    // rolled back too (e.g. create-list-and-add an inaccessible item).
    private static async Task<object?> RunContentPersonalWriteAsync(EndpointFilterInvocationContext context,
        EndpointFilterDelegate next,OpenListDbContext db,ContentReadScope prior)
    {
        var http=context.HttpContext;
        try
        {
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,http.RequestAborted);
            var result=await next(context);
            var response=result is IValueHttpResult value?value.Value:result;
            if(response is not Resp business||business.Code!=RespCodes.Ok)
            {
                await tx.RollbackAsync(http.RequestAborted);db.ChangeTracker.Clear();
                return result;
            }
            await using(var verification=http.RequestServices.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope())
            {
                var fresh=await LibraryRootDraftEndpoints.CaptureContentReadScopeAsync(http.User.ToUser(),
                    verification.ServiceProvider.GetRequiredService<OpenListDbContext>(),
                    verification.ServiceProvider.GetRequiredService<MountService>(),http.RequestAborted);
                if(fresh.Digest!=prior.Digest)
                {
                    await tx.RollbackAsync(http.RequestAborted);db.ChangeTracker.Clear();
                    return Results.Ok(Resp.Fail("content visibility changed; refresh",409));
                }
            }
            await tx.CommitAsync(http.RequestAborted);
            return result;
        }
        catch(Exception ex) when(ex is DbException or DbUpdateException or InvalidOperationException)
        {
            db.ChangeTracker.Clear();
            return Results.Ok(Resp.Fail("content visibility or personal state changed; refresh",409));
        }
    }

    public static IEndpointRouteBuilder MapMediaApi(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/media").WithTags("Media").RequireAuthorization();

        g.AddEndpointFilter(ContentPublicationFilterAsync);

        // 访客开关：关掉之后整个媒体域对未登录用户就是 401（含海报端点），
        // 前端路由守卫读同一个设置，两边口径一致。
        g.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            // Keep the scan, repair and association endpoints on the full index.
            var path = http.Request.Path;
            var graphRuntime=http.RequestServices.GetService<MediaGraphConsumerRuntime>();
            if(graphRuntime?.IsolatedEnabled==true&&path.StartsWithSegments("/api/media/manage")&&http.User.UserId()!=graphRuntime.GrantAdminUserId)return Results.StatusCode(403);
            if ((!path.StartsWithSegments("/api/media/manage") && (HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method)) && !path.StartsWithSegments("/api/media/libraries"))
                || path.StartsWithSegments("/api/media/manage/review/queue")
                || (HttpMethods.IsGet(http.Request.Method) && path.StartsWithSegments("/api/media/manage/episode"))
                || path.StartsWithSegments("/api/media/manage/tasks/scrape")
                || (HttpMethods.IsGet(http.Request.Method) && (path.StartsWithSegments("/api/media/manage/scrape")
                    || path.StartsWithSegments("/api/media/manage/rss")))
                || path.StartsWithSegments("/api/media/items/query")
                || path.StartsWithSegments("/api/media/playback"))
            {
                var db = http.RequestServices.GetService<OpenListDbContext>();
                if (db != null) db.FilterMediaDisplay = true;
            }
            if (http.User.Identity?.IsAuthenticated == true)
            {
                // Explicit browser read and personal-state allowlist. Never grant catalog
                // visibility to management, physical file writes, scraping, transfer or external clients.
                var route = path.Value ?? "";
                var get = HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method);
                var post = HttpMethods.IsPost(http.Request.Method);
                var read = get && (route is "/api/media/items" or "/api/media/home" or "/api/media/stats" or
                    "/api/media/facets" or "/api/media/search" or "/api/media/favorites" or "/api/media/in-progress" or
                    "/api/media/watch-later" or "/api/media/flagged" or "/api/media/unseen" or "/api/media/taste" or
                    "/api/media/watch/history" or "/api/media/watch/stats" ||
                    System.Text.RegularExpressions.Regex.IsMatch(route, @"^/api/media/items/[0-9]+(?:/files|/stream|/state|/file-states)?$"));
                var query = post && route is "/api/media/items/query" or "/api/media/items/states";
                var personalWrite = post && (route == "/api/media/watch/report" ||
                    System.Text.RegularExpressions.Regex.IsMatch(route, @"^/api/media/(?:items/[0-9]+/(?:state|progress/clear)|files/[0-9]+/state)$"));
                var db = http.RequestServices.GetService<OpenListDbContext>();
                // Additional sources for the newly audited personal routes are
                // only exposed inside the explicit isolated content experiment.
                if(db?.FilterContentDisplay==true)
                {
                    read|=IsAuditedPersonalRead(http.Request)||IsAuditedAssociationRead(http.Request)||
                        get&&System.Text.RegularExpressions.Regex.IsMatch(route,@"^/api/media/items/[0-9]+/(?:image|sprite|(?:subtitles|danmaku)(?:/raw)?)$");
                    personalWrite|=IsAuditedPersonalWrite(http.Request);
                }
                var mount = http.RequestServices.GetService<MountService>();
                var maintenance = http.RequestServices.GetService<IOperationMaintenanceGate>();
                if ((read || query || personalWrite) && db is not null && mount is not null && maintenance is not null)
                {
                    db.FilterMediaDisplay = true;
                    using var permit = maintenance.TryEnterBackgroundOperation();
                    using var rootLease = permit is null ? null : MediaRootOwnershipLease.TryRead(db);
                    if (rootLease is not null)
                    {
                        db.ReadableAdditionalOwnerId = http.User.ToUser().Id;
                        db.ReadableAdditionalGenerations = await LibraryRootDraftEndpoints.ReadableCanonicalGenerationsAsync(
                            http.User.ToUser().Id, db, mount, http.RequestAborted);
                        var result = await next(context);
                        // Stream performs its own exact file recheck before opening bytes.
                        if (!personalWrite && !route.EndsWith("/stream", StringComparison.Ordinal) && db.ReadableAdditionalGenerations.Length > 0)
                        {
                            var after = await LibraryRootDraftEndpoints.ReadableCanonicalGenerationsAsync(
                                http.User.ToUser().Id, db, mount, http.RequestAborted);
                            if (!db.ReadableAdditionalGenerations.SequenceEqual(after))
                                return Results.Ok(Resp.Fail("additional source changed; refresh", 409));
                        }
                        return result;
                    }
                }
                return await next(context);
            }

            var access = http.RequestServices.GetService<IGuestAccessService>();
            if (access is null || await access.CanBrowseMediaAsync(http.RequestAborted))
                return await next(context);

            return Results.Json(
                Resp.Fail("guest access to media is disabled", RespCodes.Unauthorized),
                statusCode: StatusCodes.Status401Unauthorized);
        });

        app.MapProtectedPlayback();
        app.MapClientMedia();
        g.MapPlaybackMarks();      // 个人书签：保留原 API
        g.MapLibraryEndpoints();   // 库 CRUD + 扫描
        g.MapItemEndpoints();      // 条目查询 + 刮削
        g.MapSuggestions();
        g.MapStateEndpoints();     // 收藏 / 看过 / 稍后 / 标记 / 口味
        g.MapWatchEndpoints();     // 观看会话：心跳上报 / 历史 / 逐日时长
        g.MapPlaylistEndpoints();  // 用户私有播放列表
        g.MapCatalogEndpoints();   // facets / stats / home / persons
        g.MapFollowEndpoints();    // 关注更新流 / 想看 / 下载
        g.MapResourceSearchEndpoints(); // 找资源：按关键词搜索引站
        g.MapMediaGraphReaderGrants();
        g.MapMediaManagement();    // canonical administrator routes
        g.MapStandaloneMetadataReaders();
        g.MapTagEndpoints();       // 自定义标签：列表 / 新建 / 删除 / 合并 / 条目标签
        g.MapSubtitleEndpoints();  // 字幕搜索与写回
        g.MapDanmakuEndpoints();   // 弹幕：目录内文件读取与手动在线拉取

        return app;
    }
}
