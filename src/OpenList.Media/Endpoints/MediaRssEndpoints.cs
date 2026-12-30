using System.Security.Claims;
using OpenList.Core.Security;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Endpoints;

/// <summary>
/// RSS 订阅入库端点（0.9.4）：订阅配置、只读试读、应用检查、候选列表与确认 / 手动下载 / 重试。
/// <para>
/// 全部端点位于 <c>/api/media/manage/rss</c> 的管理员组，权限由端点和服务层共同校验（游客 401、非管理员 403）。
/// </para>
/// </summary>
internal static class MediaRssEndpoints
{
    internal static RouteGroupBuilder MapRssEndpoints(this RouteGroupBuilder g)
    {
        // POST /api/media/manage/rss/preview — 试读地址（不落库、不下载）
        g.MapPost("/preview", async (RssPreviewRequest request, ClaimsPrincipal principal, IMediaRssService rss) =>
            Results.Ok(await rss.PreviewAsync(request, principal.ToUser())));

        // GET /api/media/manage/rss/subscriptions — 订阅列表（含候选计数）
        g.MapGet("/subscriptions", async (ClaimsPrincipal principal, IMediaRssService rss) =>
            Results.Ok(await rss.ListAsync(principal.ToUser())));

        // POST /api/media/manage/rss/subscriptions — 新建订阅（默认仅提示，不自动下载）
        g.MapPost("/subscriptions", async (RssSubscriptionRequest request, ClaimsPrincipal principal, IMediaRssService rss) =>
            Results.Ok(await rss.CreateAsync(request, principal.ToUser())));

        // GET /api/media/manage/rss/subscriptions/{id}
        g.MapGet("/subscriptions/{id:long}", async (long id, ClaimsPrincipal principal, IMediaRssService rss) =>
            Results.Ok(await rss.GetAsync(id, principal.ToUser())));

        // PUT /api/media/manage/rss/subscriptions/{id} — 更新配置 / 启停
        g.MapPut("/subscriptions/{id:long}", async (long id, RssSubscriptionRequest request, ClaimsPrincipal principal, IMediaRssService rss) =>
            Results.Ok(await rss.UpdateAsync(id, request, principal.ToUser())));

        // DELETE /api/media/manage/rss/subscriptions/{id} — 删除订阅与候选记录
        g.MapDelete("/subscriptions/{id:long}", async (long id, ClaimsPrincipal principal, IMediaRssService rss) =>
            Results.Ok(await rss.DeleteAsync(id, principal.ToUser())));

        // POST /api/media/manage/rss/subscriptions/{id}/check?apply=true|false — 试读 / 应用检查
        g.MapPost("/subscriptions/{id:long}/check", async (long id, HttpContext ctx, ClaimsPrincipal principal, IMediaRssService rss) =>
        {
            var apply = MediaQuery.BoolOrNull(ctx.Request.Query, "apply") ?? false;
            return Results.Ok(await rss.CheckAsync(id, apply, principal.ToUser(), ctx.RequestAborted));
        });

        // GET /api/media/manage/rss/subscriptions/{id}/candidates?page=&per_page=&state= — 候选记录
        g.MapGet("/subscriptions/{id:long}/candidates", async (
            long id, HttpContext ctx, ClaimsPrincipal principal, IMediaRssService rss) =>
        {
            var (page, perPage) = MediaQuery.Paging(ctx.Request.Query);
            var state = ctx.Request.Query["state"].ToString();
            return Results.Ok(await rss.ListCandidatesAsync(id, page, perPage, state, principal.ToUser(), ctx.RequestAborted));
        });

        // POST /api/media/manage/rss/candidates/{id}/confirm — 确认「等待确认」候选
        g.MapPost("/candidates/{id:long}/confirm", async (long id, ClaimsPrincipal principal, IMediaRssService rss) =>
            Results.Ok(await rss.ConfirmCandidateAsync(id, principal.ToUser())));

        // POST /api/media/manage/rss/candidates/{id}/download — 手动下载命中候选
        g.MapPost("/candidates/{id:long}/download", async (long id, ClaimsPrincipal principal, IMediaRssService rss) =>
            Results.Ok(await rss.DownloadCandidateAsync(id, principal.ToUser())));

        // POST /api/media/manage/rss/candidates/{id}/retry — 重试（扫描失败只重试扫描，提交不明先查任务）
        g.MapPost("/candidates/{id:long}/retry", async (long id, ClaimsPrincipal principal, IMediaRssService rss) =>
            Results.Ok(await rss.RetryCandidateAsync(id, principal.ToUser())));

        return g;
    }
}
