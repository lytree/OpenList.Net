using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Media.Services;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Endpoints;

/// <summary>媒体库管理与扫描端点。</summary>
internal static class LibraryEndpoints
{
    /// <summary>挂载 <c>/libraries</c> 下的库公开浏览接口。</summary>
    internal static RouteGroupBuilder MapLibraryEndpoints(this RouteGroupBuilder g)
    {
        // ---------- 媒体库 ----------

        // GET /api/media/libraries — 当前用户可见的媒体库
        // 匿名可读：媒体库是站点门面（游客默认落地页），库列表与库详情都是纯只读元数据。
        g.MapGet("/libraries", async (ClaimsPrincipal principal, IMediaLibraryService libraries) =>
            Results.Ok(await libraries.ListAsync(principal.ToUser()))).AllowAnonymous();

        // GET /api/media/libraries/{id}
        g.MapGet("/libraries/{id:long}", async (long id, ClaimsPrincipal principal, IMediaLibraryService libraries) =>
            Results.Ok(await libraries.GetAsync(id, principal.ToUser()))).AllowAnonymous();

        g.MapLibraryProfiles();
        g.MapLibraryPilotBrowsing();
        return g;
    }
}
