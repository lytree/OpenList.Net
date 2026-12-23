using OpenList.Core.Models;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

/// <summary>
/// 管理台 Jellyfin 兼容性端点（0.9.3）：展示实验开关、服务地址、验证记录与最近脱敏请求；
/// 维护客户端验证记录。全部要求管理员，且不受 <c>OPENLIST_JELLYFIN</c> 开关影响 ——
/// 关闭时管理台仍能查看限制与地址，用于回退后复核。
/// </summary>
internal static class JellyfinAdminEndpoints
{
    internal static void MapJellyfinAdminApi(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin/jellyfin").WithTags("Admin").RequireAuthorization("admin");

        // GET /api/admin/jellyfin/status — 开关（本进程是否挂载 /jellyfin）、服务地址、版本与数量
        g.MapGet("/status", async (HttpContext ctx, JellyfinCompatService compat, CancellationToken ct) =>
        {
            var status = await compat.GetStatusAsync(ctx.Request, ct);
            return Results.Ok(Resp<JellyfinCompatStatus>.Ok(status));
        });

        // GET /api/admin/jellyfin/clients — 全部验证记录
        g.MapGet("/clients", async (JellyfinCompatService compat, CancellationToken ct) =>
        {
            var rows = await compat.ListClientsAsync(ct);
            return Results.Ok(Resp<List<JellyfinClientRecord>>.Ok(rows));
        });

        // POST /api/admin/jellyfin/clients — 新增验证记录
        g.MapPost("/clients", async (JellyfinClientRequest request, JellyfinCompatService compat, CancellationToken ct) =>
            Results.Ok(await compat.SaveClientAsync(null, request, ct)));

        // PUT /api/admin/jellyfin/clients/{id} — 更新验证记录
        g.MapPut("/clients/{id:long}", async (long id, JellyfinClientRequest request, JellyfinCompatService compat, CancellationToken ct) =>
            Results.Ok(await compat.SaveClientAsync(id, request, ct)));

        // DELETE /api/admin/jellyfin/clients/{id} — 删除验证记录
        g.MapDelete("/clients/{id:long}", async (long id, JellyfinCompatService compat, CancellationToken ct) =>
            Results.Ok(await compat.DeleteClientAsync(id, ct)));

        // GET /api/admin/jellyfin/requests?limit=50 — 最近脱敏请求（仅路径、状态码、耗时；不含 query/头/正文）
        g.MapGet("/requests", (int? limit, JellyfinCompatService compat) =>
        {
            var rows = compat.RecentRequests(limit ?? 50);
            return Results.Ok(Resp<IReadOnlyList<JellyfinRequestEntry>>.Ok(rows));
        });
    }
}
