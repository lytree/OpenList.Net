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

/// <summary>Admin-only library configuration, scan and library-wide metadata operations.</summary>
internal static class LibraryManagementEndpoints
{
    internal static void MapLibraryManagement(RouteGroupBuilder g)
    {
        // POST /api/media/manage/library/libraries — 创建媒体库
        g.MapPost("/libraries", async (ClaimsPrincipal principal, CreateMediaLibraryReq req, IMediaLibraryService libraries) =>
            Results.Ok(await libraries.CreateAsync(req, principal.ToUser())));

        // POST /api/media/manage/library/libraries/{id}/update
        g.MapPost("/libraries/{id:long}/update", async (long id, ClaimsPrincipal principal, UpdateMediaLibraryReq req, IMediaLibraryService libraries) =>
            Results.Ok(await libraries.UpdateAsync(id, req, principal.ToUser())));

        // POST /api/media/manage/library/libraries/{id}/delete
        g.MapPost("/libraries/{id:long}/delete", async (long id, ClaimsPrincipal principal, IMediaLibraryService libraries) =>
            Results.Ok(await libraries.DeleteAsync(id, principal.ToUser())));

        g.MapGet("/libraries/{id:long}/series-folders", async (long id, ClaimsPrincipal principal, OpenListDbContext db, CancellationToken ct) =>
        {
            if (!principal.IsAdmin()) return Resp<string[]>.Fail("permission denied", 403);
            var lib = await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(l => l.Id == id, ct);
            return lib is null ? Resp<string[]>.Fail("library not found", 404)
                : Resp<string[]>.Ok(new SeriesFolders(lib.Path, lib.SeriesFoldersJson).Paths.Order(StringComparer.Ordinal).ToArray());
        });

        g.MapPost("/libraries/{id:long}/series-folders", async (long id, SeriesFolderRules.Change input,
            ClaimsPrincipal principal, OpenListDbContext db, IOperationMaintenanceGate gate, CancellationToken ct) =>
        {
            if (!principal.IsAdmin()) return Resp<SeriesFolderRules.Preview>.Fail("permission denied", 403);
            using var maintenance = gate.TryEnterBackgroundOperation();
            if (maintenance == null) return Resp<SeriesFolderRules.Preview>.Fail("maintenance", 409);
            return await SeriesFolderRules.ChangeAsync(db, id, input, ct);
        });

        // ---------- 扫描 ----------

        // POST /api/media/manage/library/libraries/{id}/scan — 触发扫描
        g.MapPost("/libraries/{id:long}/scan", async (long id, ClaimsPrincipal principal, IMediaScanService scans) =>
            Results.Ok(await scans.StartAsync(id, principal.ToUser())));

        // POST /api/media/manage/library/libraries/{id}/scan/stop — 停止扫描
        g.MapPost("/libraries/{id:long}/scan/stop", async (long id, ClaimsPrincipal principal, IMediaScanService scans) =>
            Results.Ok(await scans.StopAsync(id, principal.ToUser())));

        // GET /api/media/manage/library/libraries/{id}/scan — 扫描进度
        g.MapGet("/libraries/{id:long}/scan", async (long id, IMediaScanService scans) =>
            Results.Ok(await scans.GetProgressAsync(id)));

        // GET /api/media/manage/library/libraries/{id}/scan/logs?limit=20
        g.MapGet("/libraries/{id:long}/scan/logs", async (long id, HttpContext ctx, ClaimsPrincipal principal, IMediaScanService scans) =>
        {
            var limit = MediaQuery.Int(ctx.Request.Query, "limit", 20);
            return Results.Ok(await scans.ListLogsAsync(id, limit, principal.ToUser()));
        });

        // POST /api/media/manage/library/libraries/{id}/scrape — 批量刮削整库（后台）
        g.MapPost("/libraries/{id:long}/scrape", async (long id, ClaimsPrincipal principal, IMediaMetadataService metadata) =>
            Results.Ok(await metadata.ScrapeLibraryAsync(id, principal.ToUser())));

        // POST /api/media/manage/library/libraries/{id}/scrape/cancel — 中止整库刮削
        //
        // 批量刮削每条之间 sleep 250ms、上限 2000 条，一轮可能要跑 8 分钟；
        // 没有这个入口的话「开始」之后就只能等它自己跑完。
        g.MapPost("/libraries/{id:long}/scrape/cancel", async (long id, ClaimsPrincipal principal, IMediaMetadataService metadata) =>
            Results.Ok(await metadata.CancelScrapeAsync(id, principal.ToUser())));

    }
}
