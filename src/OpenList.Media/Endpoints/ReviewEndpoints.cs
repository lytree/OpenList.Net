using System.Security.Claims;
using OpenList.Core.Security;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Endpoints;

/// <summary>
/// 元数据人工复核端点：低置信度匹配列表 + 手工修正。
/// <para>只在管理台使用，服务层按已登录（单用户产品下即管理员）校验。</para>
/// </summary>
internal static class ReviewEndpoints
{
    /// <summary>挂载复核接口。</summary>
    internal static RouteGroupBuilder MapReviewEndpoints(this RouteGroupBuilder g)
    {
        // GET /api/media/review?threshold=0.75&page=&per_page= — 低置信度已匹配条目
        g.MapGet("/review", async (HttpContext ctx, ClaimsPrincipal principal, IMediaReviewService review) =>
        {
            var threshold = MediaQuery.DoubleOrNull(ctx.Request.Query, "threshold") ?? 0.75;
            var (page, perPage) = MediaQuery.Paging(ctx.Request.Query);
            return Results.Ok(await review.ListAsync(threshold, page, perPage, principal.ToUser()));
        });

        // POST /api/media/items/{id}/correct — 人工修正关键字段（记为 manual，优先于任何来源）
        g.MapPost("/items/{id:long}/correct", async (
            long id, ClaimsPrincipal principal, MediaCorrectReq req, IMediaReviewService review) =>
            Results.Ok(await review.CorrectAsync(id, req, principal.ToUser())));

        return g;
    }
}
