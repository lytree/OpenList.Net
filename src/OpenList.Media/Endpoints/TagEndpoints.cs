using System.Security.Claims;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Endpoints;

/// <summary>
/// 标签端点：标签列表 / 新建 / 删除 / 合并，以及条目的标签读写。
/// <para>
/// 读取（标签列表、条目标签、按标签列条目）<c>AllowAnonymous</c>：标签是公开的聚合维度，
/// 与人物 / 片商同层，可见范围由服务层按「可见条目」统计。写操作（建 / 删 / 合并 / 设置）
/// 只要求登录 —— 单用户产品下登录即管理员。
/// </para>
/// </summary>
internal static class TagEndpoints
{
    /// <summary>挂载 <c>/tags</c> 与 <c>/items/{id}/tags</c> 下的接口。</summary>
    internal static RouteGroupBuilder MapTagEndpoints(this RouteGroupBuilder g)
    {
        // GET /api/media/tags — 全部标签及可见条目数
        g.MapGet("/tags", async (ClaimsPrincipal principal, IMediaTagService tags) =>
            Results.Ok(await tags.ListAsync(principal.ToUser()))).AllowAnonymous();

        // POST /api/media/tags — 新建标签 {name}（同名幂等）
        g.MapPost("/tags", async (ClaimsPrincipal principal, CreateMediaTagReq req, IMediaTagService tags) =>
            Results.Ok(await tags.CreateAsync(req.Name, principal.ToUser())));

        // POST /api/media/tags/{id}/delete — 删除标签（不动条目）
        g.MapPost("/tags/{id:long}/delete", async (long id, ClaimsPrincipal principal, IMediaTagService tags) =>
            Results.Ok(await tags.DeleteAsync(id, principal.ToUser())));

        // POST /api/media/tags/merge — 合并 {source_ids, target_id?, name?}
        g.MapPost("/tags/merge", async (ClaimsPrincipal principal, MergeMediaTagsReq req, IMediaTagService tags) =>
            Results.Ok(await tags.MergeAsync(req, principal.ToUser())));

        // GET /api/media/tags/{id}/items?page=&per_page= — 该标签下的可见条目
        g.MapGet("/tags/{id:long}/items", async (long id, HttpContext ctx, ClaimsPrincipal principal, IMediaTagService tags) =>
        {
            var (page, perPage) = MediaQuery.Paging(ctx.Request.Query);
            return Results.Ok(await tags.ListItemsAsync(id, page, perPage, principal.ToUser()));
        }).AllowAnonymous();

        // GET /api/media/items/{id}/tags — 条目挂的标签
        g.MapGet("/items/{id:long}/tags", async (long id, ClaimsPrincipal principal, IMediaTagService tags) =>
            Results.Ok(await tags.ListItemTagsAsync(id, principal.ToUser()))).AllowAnonymous();

        // POST /api/media/items/{id}/tags — 整体替换条目标签 {tags:["a","b"]}（缺失按名创建）
        g.MapPost("/items/{id:long}/tags", async (long id, ClaimsPrincipal principal, SetItemTagsReq req, IMediaTagService tags) =>
            Results.Ok(await tags.SetItemTagsAsync(id, req.Tags ?? [], principal.ToUser())));

        return g;
    }
}
