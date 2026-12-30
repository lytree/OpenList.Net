using System.Security.Claims;
using OpenList.Media.Services;
using OpenList.Core.Interfaces;
using OpenList.Core.Security;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Endpoints;

/// <summary>
/// 媒体库数据清理端点：孤儿条目、重复文件、单条删除、清空回收站。
/// <para>
/// 全部**需要登录**（不开放 <c>AllowAnonymous</c>）：这里不只暴露路径，还会真的删文件。
/// 读接口（孤儿 / 重复）同样要登录 —— 它们列的是全库文件清单，不属于访客门面。
/// </para>
/// <para>
/// 「预览 → 执行」拆成两组端点：<c>GET</c> 出清单，<c>POST …/delete</c> 带 id 列表执行。
/// 执行侧对已消失的 id 一律跳过（扫描可能刚好清过），因此重复点、晚点都不报错。
/// </para>
/// </summary>
internal static class CleanupEndpoints
{
    /// <summary>挂载 <c>/cleanup</c> 下的清理接口。</summary>
    internal static RouteGroupBuilder MapCleanupRoutes(RouteGroupBuilder g)
    {
        g.MapGet("/missing", (long libraryId, string? disposition, int? page, int? perPage,
            MediaCleanupService svc, CancellationToken ct) =>
            svc.MissingAsync(libraryId, disposition, page ?? 1, perPage ?? 30, ct));
        g.MapPost("/missing/preview", (MissingRequest req, ClaimsPrincipal principal,
            MediaCleanupService svc, CancellationToken ct) => svc.PreviewAsync(req, principal.ToUser().Id, ct));
        g.MapPost("/missing/confirm", (MissingRequest req, ClaimsPrincipal principal,
            MediaCleanupService svc, IOperationMaintenanceGate gate, CancellationToken ct) =>
            svc.ConfirmAsync(req, principal.ToUser().Id, gate, ct));

        // ---------- 孤儿条目 ----------

        // GET /api/media/manage/cleanup/orphans?library_id=0 — 文件已全部消失的条目（0 = 全部可见库）
        g.MapGet("/orphans", async (HttpContext ctx, ClaimsPrincipal principal, IMediaCleanupService cleanup) =>
        {
            var libraryId = MediaQuery.LongOrNull(ctx.Request.Query, "library_id") ?? 0;
            return Results.Ok(await cleanup.ListOrphansAsync(libraryId, principal.ToUser(), ctx.RequestAborted));
        });

        // POST /api/media/manage/cleanup/orphans/delete — 只删数据库行，不碰文件
        g.MapPost("/orphans/delete", async (CleanupItemsReq req, ClaimsPrincipal principal, IMediaCleanupService cleanup) =>
            Results.Ok(await cleanup.DeleteOrphansAsync(req.ItemIds, principal.ToUser())));

        // ---------- 重复文件 ----------
        g.MapPost("/duplicates/review", (DuplicateReview req, ClaimsPrincipal principal, MediaCleanupService svc, IOperationMaintenanceGate gate, CancellationToken ct) =>
            svc.ReviewCopies(req, principal.ToUser(), gate, ct));

        // GET /api/media/manage/cleanup/duplicates?library_id=0 — 仅按库内已有大小及时长列出疑似项
        g.MapGet("/duplicates", async (HttpContext ctx, ClaimsPrincipal principal, IMediaCleanupService cleanup) =>
        {
            var libraryId = MediaQuery.LongOrNull(ctx.Request.Query, "library_id") ?? 0;
            return Results.Ok(await cleanup.ListDuplicatesAsync(libraryId, principal.ToUser(), ctx.RequestAborted));
        });

        // POST /api/media/manage/cleanup/duplicates/delete — 拒绝旧作品 ID 删除
        g.MapPost("/duplicates/delete", async (CleanupItemsReq req, ClaimsPrincipal principal, IMediaCleanupService cleanup) =>
            Results.Ok(await cleanup.DeleteDuplicatesAsync(req.ItemIds, principal.ToUser())));

        // ---------- 单条删除 ----------

        // POST /api/media/manage/cleanup/items/{id}/delete  body: { "delete_files": true }
        g.MapPost("/items/{id:long}/delete/preview", (long id, ClaimsPrincipal principal, MediaCleanupService cleanup, CancellationToken ct) =>
            cleanup.PreviewPhysicalItemAsync(id, principal.ToUser(), ct));
        g.MapPost("/items/{id:long}/delete", async (long id, CleanupDeleteItemReq req, ClaimsPrincipal principal, MediaCleanupService cleanup, CancellationToken ct) =>
            Results.Ok(req.DeleteFiles
                ? await cleanup.ConfirmPhysicalItemAsync(id, req.Token, req.ConfirmPermanent, principal.ToUser(), ct)
                : await cleanup.DeleteItemAsync(id, false, principal.ToUser(), ct)));

        // ---------- 回收站 ----------

        // POST /api/media/manage/cleanup/trash/empty  body: { "library_id": 1 }
        g.MapPost("/trash/empty/preview", (CleanupTrashReq req, ClaimsPrincipal principal, MediaCleanupService cleanup, CancellationToken ct) =>
            cleanup.PreviewPhysicalTrashAsync(req.LibraryId, principal.ToUser(), ct));
        g.MapPost("/trash/empty", async (CleanupTrashReq req, ClaimsPrincipal principal, MediaCleanupService cleanup, CancellationToken ct) =>
            Results.Ok(await cleanup.ConfirmPhysicalTrashAsync(req.LibraryId, req.Token, req.ConfirmPermanent, principal.ToUser(), ct)));

        g.MapGet("/receipts", (long libraryId, long? beforeId, ClaimsPrincipal principal,
            MediaCleanupService cleanup, CancellationToken ct) => cleanup.ListPhysicalReceiptsAsync(libraryId, beforeId, principal.ToUser(), ct));
        g.MapGet("/receipts/{id:long}", (long id, long libraryId, ClaimsPrincipal principal,
            MediaCleanupService cleanup, CancellationToken ct) => cleanup.GetPhysicalReceiptAsync(libraryId, id, principal.ToUser(), ct));

        return g;
    }
}
