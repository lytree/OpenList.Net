using System.Security.Claims;
using OpenList.Core.Models;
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
    internal static RouteGroupBuilder MapReviewRoutes(RouteGroupBuilder g)
    {
        // GET /api/media/manage/review/queue?threshold=0.75&page=&per_page= — 低置信度已匹配条目
        g.MapGet("/queue", async (HttpContext ctx, ClaimsPrincipal principal, IMediaReviewService review) =>
        {
            var threshold = MediaQuery.DoubleOrNull(ctx.Request.Query, "threshold") ?? 0.75;
            var (page, perPage) = MediaQuery.Paging(ctx.Request.Query);
            return Results.Ok(await review.ListAsync(threshold, page, perPage, principal.ToUser()));
        });

        // POST /api/media/manage/review/items/{id}/correct — 人工修正关键字段（记为 manual，优先于任何来源）
        g.MapPost("/items/{id:long}/correct", async (
            long id, ClaimsPrincipal principal, MediaCorrectReq req, IMediaReviewService review) =>
            Results.Ok(await review.CorrectAsync(id, req, principal.ToUser())));

        // POST /api/media/manage/review/items/{id}/approve — 通过待确认候选（正式写库并写回 NFO/图片）
        g.MapPost("/items/{id:long}/approve", async (
            long id, ClaimsPrincipal principal, IMediaMetadataService metadata) =>
            Results.Ok(await metadata.ApproveCandidateAsync(id, principal.ToUser())));

        // POST /api/media/manage/review/items/{id}/reject — 拒绝待确认候选（丢弃候选快照，置为未匹配）
        g.MapPost("/items/{id:long}/reject", async (
            long id, ClaimsPrincipal principal, IMediaReviewService review) =>
            Results.Ok(await review.RejectCandidateAsync(id, principal.ToUser())));

        // POST /api/media/manage/review/items/correct/batch — 批量修正关键字段（同一组改动应用到选中条目）
        g.MapPost("/items/correct/batch", async (
            ClaimsPrincipal principal, BatchCorrectReq req, IMediaReviewService review) =>
        {
            var ids = (req.ItemIds ?? []).Distinct().ToList();
            if (ids.Count == 0) return Results.Ok(Resp<object>.Fail("item_ids is required", RespCodes.BadRequest));
            if (ids.Count > 200) return Results.Ok(Resp<object>.Fail("at most 200 items per batch", RespCodes.BadRequest));
            var patch = req.Patch ?? new MediaCorrectReq();
            if (patch.Title is null && patch.Year is null && patch.Rating is null && patch.Overview is null)
                return Results.Ok(Resp<object>.Fail("no fields to update", RespCodes.BadRequest));
            var user = principal.ToUser();
            var updated = 0;
            foreach (var id in ids)
            {
                var result = await review.CorrectAsync(id, patch, user);
                if (result.Code != 200) return Results.Ok(Resp<object>.Fail(result.Message, result.Code));
                updated++;
            }
            return Results.Ok(Resp<object>.Ok(new { updated }));
        });

        return g;
    }
}
