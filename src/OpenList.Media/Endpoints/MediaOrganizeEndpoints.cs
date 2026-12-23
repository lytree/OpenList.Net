using System.Security.Claims;
using OpenList.Core.Security;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Endpoints;

/// <summary>
/// 批量整理端点：生成计划、列表 / 详情、确认、取消与撤销（均需管理员）。
/// <para>
/// 与单项整理（<c>/libraries/{id}/organize/preview</c> 与 <c>/operations/{id}/{action}</c>）并存，
/// 旧请求与单项历史保持兼容。计划、确认与撤销的业务校验在 <see cref="IMediaOrganizeService"/> 内。
/// </para>
/// </summary>
internal static class MediaOrganizeEndpoints
{
    internal static RouteGroupBuilder MapOrganizeBatches(this RouteGroupBuilder g)
    {
        // POST /api/media/libraries/{id}/organize/plan — 生成整理计划（只落库，不碰文件）
        g.MapPost("/libraries/{id:long}/organize/plan", async (
            long id, OrganizePlanRequest request, ClaimsPrincipal principal, IMediaOrganizeService organize) =>
            Results.Ok(await organize.PlanAsync(id, request, principal.ToUser())));

        // GET /api/media/libraries/{id}/organize/batches — 该库最近的批量整理批次（摘要）
        g.MapGet("/libraries/{id:long}/organize/batches", async (
            long id, ClaimsPrincipal principal, IMediaOrganizeService organize) =>
            Results.Ok(await organize.ListAsync(id, principal.ToUser())));

        // GET /api/media/organize/batches/{id} — 批次详情（分组 + 明细）
        g.MapGet("/organize/batches/{id:long}", async (
            long id, ClaimsPrincipal principal, IMediaOrganizeService organize) =>
            Results.Ok(await organize.GetAsync(id, principal.ToUser())));

        // POST /api/media/organize/batches/{id}/confirm — 确认执行选中的可执行组
        g.MapPost("/organize/batches/{id:long}/confirm", async (
            long id, OrganizeConfirmRequest request, ClaimsPrincipal principal, IMediaOrganizeService organize) =>
            Results.Ok(await organize.ConfirmAsync(id, request, principal.ToUser())));

        // POST /api/media/organize/batches/{id}/cancel — 取消尚未执行的计划
        g.MapPost("/organize/batches/{id:long}/cancel", async (
            long id, OrganizeRevisionRequest request, ClaimsPrincipal principal, IMediaOrganizeService organize) =>
            Results.Ok(await organize.CancelAsync(id, request, principal.ToUser())));

        // POST /api/media/organize/batches/{id}/undo — 逆序撤销已完成的移动
        g.MapPost("/organize/batches/{id:long}/undo", async (
            long id, OrganizeRevisionRequest request, ClaimsPrincipal principal, IMediaOrganizeService organize) =>
            Results.Ok(await organize.UndoAsync(id, request, principal.ToUser())));

        return g;
    }
}
