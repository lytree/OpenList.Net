using System.Security.Claims;
using OpenList.Core.Security;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Endpoints;

/// <summary>
/// 「找资源」搜索端点：按关键词到已配置的索引站找磁力 / 下载地址。
/// <para>
/// 结果只用于填充想看页的下载 URL，不写数据库；因此没有分页 —— 服务端最多返回 80 条，
/// 弹层本身是「挑一个」的交互，翻页只会增加误点。
/// </para>
/// </summary>
internal static class ResourceSearchEndpoints
{
    /// <summary>挂载资源搜索端点。</summary>
    internal static RouteGroupBuilder MapResourceSearchEndpoints(this RouteGroupBuilder g)
    {
        // GET /api/media/resource-search?q=
        g.MapGet("/resource-search", async (
            HttpContext ctx,
            ClaimsPrincipal principal,
            IResourceSearchService search) =>
            Results.Ok(await search.SearchAsync(
                ctx.Request.Query["q"].ToString(), principal.ToUser(), ctx.RequestAborted)));

        return g;
    }
}
