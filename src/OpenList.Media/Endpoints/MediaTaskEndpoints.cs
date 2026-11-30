using System.Security.Claims;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Endpoints;

/// <summary>
/// 媒体任务中心的行内操作：取消 / 重试。
/// <para>
/// 任务中心（<c>GET /api/media/tasks</c> 与 <c>GET /api/media/scrape/tasks</c>）只回答
/// 「跑到哪了」；这里补上「让它停 / 再跑一次」。两类任务的运行态分别由
/// <see cref="IMediaScanService"/>（单例 + CancellationTokenSource）与
/// <see cref="IMediaMetadataService"/>（<c>MediaScrapeCoordinator</c>）持有，
/// 因此端点只做任务键解析，具体动作原样委派给已有服务，不复制一套状态。
/// </para>
/// <para>
/// 任务键形如 <c>scan:12</c> / <c>scrape:12</c>（<c>类型:库 id</c>）。用带前缀的字符串而不是
/// 裸库 id：两类任务共用库 id，裸 id 无法区分「取消扫描」与「取消刮削」。
/// </para>
/// </summary>
internal static class MediaTaskEndpoints
{
    /// <summary>挂载任务操作端点。</summary>
    internal static RouteGroupBuilder MapMediaTaskEndpoints(this RouteGroupBuilder g)
    {
        // POST /api/media/tasks/{taskKey}/cancel — 取消一轮扫描或整库刮削
        g.MapPost("/tasks/{taskKey}/cancel", async (
            string taskKey,
            ClaimsPrincipal principal,
            IMediaScanService scans,
            IMediaMetadataService metadata) =>
        {
            var user = principal.ToUser();
            if (!user.IsAdmin()) return Results.Ok(Resp.Fail("permission denied", RespCodes.Forbidden));
            if (!MediaTaskKey.TryParse(taskKey, out var kind, out var libraryId))
                return Results.Ok(Resp.Fail("invalid task key", RespCodes.BadRequest));

            var resp = kind switch
            {
                MediaTaskKind.Scan => await scans.StopAsync(libraryId, user),
                MediaTaskKind.Scrape => await metadata.CancelScrapeAsync(libraryId, user),
                _ => Resp.Fail("invalid task key", RespCodes.BadRequest),
            };
            return Results.Ok(resp);
        });

        // POST /api/media/tasks/{taskKey}/retry — 重新开始一轮扫描 / 整库刮削
        //
        // 扫描重试是「重新遍历」（增量落库保证不会重复入库）；刮削重试只消费剩余 Pending，
        // 与「整库刮削」按钮同一语义。两者已在跑时由服务层回 409。
        g.MapPost("/tasks/{taskKey}/retry", async (
            string taskKey,
            ClaimsPrincipal principal,
            IMediaScanService scans,
            IMediaMetadataService metadata) =>
        {
            var user = principal.ToUser();
            if (!user.IsAdmin()) return Results.Ok(Resp.Fail("permission denied", RespCodes.Forbidden));
            if (!MediaTaskKey.TryParse(taskKey, out var kind, out var libraryId))
                return Results.Ok(Resp.Fail("invalid task key", RespCodes.BadRequest));

            var resp = kind switch
            {
                MediaTaskKind.Scan => await scans.StartAsync(libraryId, user),
                MediaTaskKind.Scrape => await metadata.ScrapeLibraryAsync(libraryId, user),
                _ => Resp.Fail("invalid task key", RespCodes.BadRequest),
            };
            return Results.Ok(resp);
        });

        return g;
    }
}

/// <summary>任务中心可操作的任务类型。</summary>
internal enum MediaTaskKind
{
    /// <summary>媒体库扫描（<c>scan:{libraryId}</c>）。</summary>
    Scan,
    /// <summary>整库刮削（<c>scrape:{libraryId}</c>）。</summary>
    Scrape,
}

/// <summary>
/// 任务键解析（<c>{type}:{libraryId}</c>）。故意只支持两种前缀：
/// 索引 / 离线下载的任务不在媒体任务中心展示，放开更多前缀只会让错误更晚暴露。
/// </summary>
internal static class MediaTaskKey
{
    /// <summary>解析任务键；格式非法或 id 非正数时返回 <c>false</c>。</summary>
    internal static bool TryParse(string? key, out MediaTaskKind kind, out long libraryId)
    {
        kind = default;
        libraryId = 0;
        if (string.IsNullOrWhiteSpace(key)) return false;

        var parts = key.Split(':', 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !long.TryParse(parts[1], out libraryId) || libraryId <= 0) return false;

        if (string.Equals(parts[0], "scan", StringComparison.OrdinalIgnoreCase))
        {
            kind = MediaTaskKind.Scan;
            return true;
        }
        if (string.Equals(parts[0], "scrape", StringComparison.OrdinalIgnoreCase))
        {
            kind = MediaTaskKind.Scrape;
            return true;
        }
        return false;
    }
}
