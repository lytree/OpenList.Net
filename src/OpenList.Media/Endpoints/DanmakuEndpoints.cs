using System.Security.Claims;
using System.Text;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Media.Domain.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;

namespace OpenList.Media.Endpoints;

/// <summary>
/// 弹幕端点：条目目录里的弹幕文件（读）与 B 站在线拉取（手动触发）。
/// <para>
/// 读端点与字幕同口径对游客开放（可见性由服务层按条目判定）；在线拉取**必须登录**——
/// 它是本站替用户去访问第三方，不能给匿名请求开一条免费代理。
/// </para>
/// </summary>
internal static class DanmakuEndpoints
{
    /// <summary>挂载弹幕相关接口。</summary>
    internal static RouteGroupBuilder MapDanmakuEndpoints(this RouteGroupBuilder g)
    {
        // GET /api/media/items/{id}/danmaku — 条目目录里的弹幕文件（同名优先）
        g.MapGet("/items/{id:long}/danmaku", async (long id, HttpContext ctx, ClaimsPrincipal principal, IDanmakuService danmaku, OpenListDbContext db) =>
        {
            if(db.FilterContentDisplay)return await LibraryRootDraftEndpoints.ListPublishedSidecarsAsync(id,"danmaku",db,ctx);
            return Results.Ok(await danmaku.ListFilesAsync(id, principal.ToUser()));
        }).AllowAnonymous();

        // GET /api/media/items/{id}/danmaku/raw?file= — 读取弹幕文本（前端自己解析 XML/JSON）
        g.MapGet("/items/{id:long}/danmaku/raw", async Task<IResult> (
            long id, HttpContext ctx, ClaimsPrincipal principal, IDanmakuService danmaku) =>
        {
            var file = MediaQuery.Text(ctx.Request.Query, "file");
            if (string.IsNullOrWhiteSpace(file)) return Results.BadRequest("file is required");
            var db=ctx.RequestServices.GetRequiredService<OpenListDbContext>();
            if(db.FilterContentDisplay)return await LibraryRootDraftEndpoints.ServePublishedSidecarAsync(id,"danmaku",file,db,
                ctx.RequestServices.GetRequiredService<MountService>(),ctx);
            var resp = await danmaku.ReadFileAsync(id, file, principal.ToUser(), ctx.RequestAborted);
            if (resp.Code != 200 || resp.Data is null)
                return Results.Json(Resp.Fail(resp.Message, resp.Code), statusCode: StatusCodes.Status404NotFound);
            return Results.Text(DecodeText(resp.Data), "text/plain; charset=utf-8");
        }).AllowAnonymous();

        // GET /api/media/danmaku/bili?input=&page= — 手动拉取 B 站弹幕
        //
        // input 可以是 BV 号、av 号或整条视频链接；page 是分 P（链接里的 `?p=` 也会被识别）。
        // 只由前端「加载在线弹幕」按钮触发，没有任何自动匹配：第三方站有风控，自动抓取
        // 一次播放就会替所有条目发请求。
        g.MapGet("/danmaku/bili", async (HttpContext ctx, IDanmakuService danmaku) =>
        {
            var input = MediaQuery.Text(ctx.Request.Query, "input");
            if (string.IsNullOrWhiteSpace(input)) return Results.BadRequest("input is required");
            var page = MediaQuery.IntOrNull(ctx.Request.Query, "page") ?? 1;
            return Results.Ok(await danmaku.FetchBiliAsync(input, page, ctx.RequestAborted));
        });

        // POST /api/media/items/{id}/danmaku/save — 拉取并落盘（已存在则覆盖）
        //
        // 落盘位置是视频同目录的 `<视频名>.danmaku.xml`，与 `ListFilesAsync` 的发现规则一致：
        // 下次打开这一集就会被当作本地弹幕自动读出来，不再需要联网。
        g.MapPost("/items/{id:long}/danmaku/save", async (
            long id, SaveDanmakuRequest req, ClaimsPrincipal principal, IDanmakuService danmaku) =>
        {
            if (string.IsNullOrWhiteSpace(req.Input)) return Results.BadRequest("input is required");
            var page = req.Page <= 0 ? 1 : req.Page;
            return Results.Ok(await danmaku.SaveBiliAsync(id, req.Input, page, req.File, principal.ToUser()));
        });

        return g;
    }

    /// <summary>
    /// 字节转文本：去掉 BOM（B 站导出的 XML 带 BOM，留着会让 XML 解析在第一行就失败）。
    /// </summary>
    private static string DecodeText(byte[] data)
        => Encoding.UTF8.GetString(data).TrimStart('\uFEFF');
}

/// <summary>「拉取并保存」的请求体。</summary>
/// <param name="Input">BV 号 / av 号 / 视频链接。</param>
/// <param name="Page">分 P（1 起），&lt;=1 时按 1 处理。</param>
/// <param name="File">正在播的视频路径；为空时由服务层取条目文件清单第一个。</param>
internal sealed record SaveDanmakuRequest(string Input, int Page, string? File);
