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

        // GET /api/media/tags/{id}/items?page=&per_page= — 该标签下的可见条目
        g.MapGet("/tags/{id:long}/items", async (long id, HttpContext ctx, ClaimsPrincipal principal, IMediaTagService tags) =>
        {
            var (page, perPage) = MediaQuery.Paging(ctx.Request.Query);
            return Results.Ok(await tags.ListItemsAsync(id, page, perPage, principal.ToUser()));
        }).AllowAnonymous();

        // GET /api/media/items/{id}/tags — 条目挂的标签
        g.MapGet("/items/{id:long}/tags", async (long id, ClaimsPrincipal principal, IMediaTagService tags) =>
            Results.Ok(await tags.ListItemTagsAsync(id, principal.ToUser()))).AllowAnonymous();

        return g;
    }

    internal static void MapTagManagement(RouteGroupBuilder g)
    {
        // POST /api/media/manage/tagging/tags — 新建标签 {name}（同名幂等）
        g.MapPost("/tags", async (ClaimsPrincipal principal, CreateMediaTagReq req, IMediaTagService tags) =>
            Results.Ok(await tags.CreateAsync(req.Name, principal.ToUser())));

        // POST /api/media/manage/tagging/tags/{id}/delete — 删除标签（不动条目）
        g.MapPost("/tags/{id:long}/delete", async (long id, ClaimsPrincipal principal, IMediaTagService tags) =>
            Results.Ok(await tags.DeleteAsync(id, principal.ToUser())));

        // POST /api/media/manage/tagging/tags/merge — 合并 {source_ids, target_id?, name?}
        g.MapPost("/tags/merge", async (ClaimsPrincipal principal, MergeMediaTagsReq req, IMediaTagService tags) =>
            Results.Ok(await tags.MergeAsync(req, principal.ToUser())));

        // POST /api/media/manage/tagging/items/{id}/tags — 整体替换条目标签 {tags:["a","b"]}（缺失按名创建）
        g.MapPost("/items/{id:long}/tags", async (long id, ClaimsPrincipal principal, SetItemTagsReq req, IMediaTagService tags) =>
            Results.Ok(await tags.SetItemTagsAsync(id, req.Tags ?? [], principal.ToUser())));

        // POST /api/media/manage/tagging/items/tags/batch — 批量加/减标签 {item_ids, add?, remove?}
        // 读当前标签后按「移除已有 + 追加新增」调用 SetItemTagsAsync，单条失败即中止并原样返回原因。
        g.MapPost("/items/tags/batch", async (ClaimsPrincipal principal, BatchItemTagsReq req, IMediaTagService tags, CancellationToken ct) =>
        {
            var ids = (req.ItemIds ?? []).Distinct().ToList();
            if (ids.Count == 0) return Results.Ok(Resp<object>.Fail("item_ids is required", RespCodes.BadRequest));
            if (ids.Count > 500) return Results.Ok(Resp<object>.Fail("at most 500 items per batch", RespCodes.BadRequest));
            var add = (req.Add ?? []).Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
            var remove = new HashSet<string>((req.Remove ?? []).Select(s => s.Trim()).Where(s => s.Length > 0), StringComparer.OrdinalIgnoreCase);
            if (add.Count == 0 && remove.Count == 0)
                return Results.Ok(Resp<object>.Fail("add or remove is required", RespCodes.BadRequest));
            var user = principal.ToUser();
            var updated = 0;
            foreach (var id in ids)
            {
                var current = await tags.ListItemTagsAsync(id, user, ct);
                if (current.Code != 200) return Results.Ok(Resp<object>.Fail(current.Message, current.Code));
                var names = current.Data!.Select(t => t.Name).Where(n => !remove.Contains(n)).ToList();
                names.AddRange(add);
                var saved = await tags.SetItemTagsAsync(id, names, user, ct);
                if (saved.Code != 200) return Results.Ok(Resp<object>.Fail(saved.Message, saved.Code));
                updated++;
            }
            return Results.Ok(Resp<object>.Ok(new { updated }));
        });
    }
}
