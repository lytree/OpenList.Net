using System.Security.Claims;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Endpoints;

/// <summary>Shared metadata changes and derived search-index maintenance.</summary>
internal static class CatalogManagementEndpoints
{
    internal static void MapCatalogManagement(this RouteGroupBuilder g)
    {
        // POST /api/media/manage/catalog/persons/{id}/merge {source_id} — 把来源合并进该人物（管理台）
        g.MapPost("/persons/{id:long}/merge", async (
            long id, ClaimsPrincipal principal, MergePersonReq req, IMediaPersonService persons) =>
            Results.Ok(await persons.MergeAsync(id, req.SourceId, principal.ToUser())));

        // POST /api/media/manage/catalog/persons/{id}/aliases {aliases:[...]} — 整体替换别名（管理台）
        g.MapPost("/persons/{id:long}/aliases", async (
            long id, ClaimsPrincipal principal, SetPersonAliasesReq req, IMediaPersonService persons) =>
            Results.Ok(await persons.SetAliasesAsync(id, req.Aliases ?? [], principal.ToUser())));

        g.MapPost("/search/rebuild", async (ClaimsPrincipal principal, OpenListDbContext db, CancellationToken ct) =>
        {
            if (!principal.IsAdmin()) return Results.StatusCode(403);
            return Results.Ok(Resp<int>.Ok(await MediaTextIndex.Rebuild(db, ct)));
        });
        g.MapCatalogBatch();
    }
}
