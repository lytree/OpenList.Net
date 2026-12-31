using System.Security.Claims;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Media.Domain.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;

namespace OpenList.Media.Endpoints;

/// <summary>字幕端点：按标题搜索候选、把选中字幕写回媒体目录。</summary>
internal static class SubtitleEndpoints
{
    /// <summary>挂载字幕相关接口。</summary>
    internal static RouteGroupBuilder MapSubtitleEndpoints(this RouteGroupBuilder g)
    {
        // GET /api/media/subtitles/search?title=&year=&language=
        g.MapGet("/subtitles/search", async (HttpContext ctx, ISubtitleService subtitles) =>
        {
            var q = ctx.Request.Query;
            var title = MediaQuery.Text(q, "title");
            if (title is null)
                return Results.Ok(Resp<List<SubtitleCandidate>>.Fail("title is required", RespCodes.BadRequest));

            var year = MediaQuery.IntOrNull(q, "year");
            var language = MediaQuery.Text(q, "language") ?? "zh-cn";
            return Results.Ok(await subtitles.SearchAsync(title, year, language));
        });

        // POST /api/media/items/{id}/subtitles — 下载字幕并写回媒体目录
        g.MapPost("/items/{id:long}/subtitles", async (long id, ClaimsPrincipal principal, SubtitleCandidate candidate, ISubtitleService subtitles) =>
            Results.Ok(await subtitles.DownloadToMediaAsync(id, candidate, principal.ToUser())));

        // GET /api/media/items/{id}/subtitles — 条目目录里的字幕文件（播放器轨道切换）
        // 只读且对游客开放（可见性由服务层按条目判定），与海报 / 文件清单同一口径。
        g.MapGet("/items/{id:long}/subtitles", async (long id, HttpContext ctx, ClaimsPrincipal principal, ISubtitleService subtitles, OpenListDbContext db) =>
        {
            if(db.FilterContentDisplay)return await LibraryRootDraftEndpoints.ListPublishedSidecarsAsync(id,"subtitle",db,ctx);
            return Results.Ok(await subtitles.ListFilesAsync(id, principal.ToUser()));
        }).AllowAnonymous();

        // GET /api/media/items/{id}/subtitles/raw?file= — 读取字幕文本（前端负责 SRT→VTT 转换）
        g.MapGet("/items/{id:long}/subtitles/raw", async Task<IResult> (
            long id, HttpContext ctx, ClaimsPrincipal principal, ISubtitleService subtitles) =>
        {
            var file = MediaQuery.Text(ctx.Request.Query, "file");
            if (string.IsNullOrWhiteSpace(file)) return Results.BadRequest("file is required");
            var db=ctx.RequestServices.GetRequiredService<OpenListDbContext>();
            if(db.FilterContentDisplay)return await LibraryRootDraftEndpoints.ServePublishedSidecarAsync(id,"subtitle",file,db,
                ctx.RequestServices.GetRequiredService<MountService>(),ctx);
            var resp = await subtitles.ReadFileAsync(id, file, principal.ToUser(), ctx.RequestAborted);
            if (resp.Code != 200 || resp.Data is null) return Results.NotFound();
            return Results.File(resp.Data, "text/plain; charset=utf-8");
        }).AllowAnonymous();

        return g;
    }
}
