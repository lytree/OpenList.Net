using System.Security.Claims;
using OpenList.Core.Security;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Endpoints;

/// <summary>管理员条目、文件、批量刮削与人工匹配。</summary>
internal static class ScrapeManagementEndpoints
{
    internal static void MapScrapeManagement(RouteGroupBuilder g)
    {
        // ---------- 刮削 ----------
        //
        // 三个粒度，对应三种真实意图（都不是「整库按钮」能替代的）：
        //   条目级  /items/{id}/run            —— 详情页那条「刮削」按钮；
        //   文件级  /items/{id}/files/{fid}/run —— 同一目录混装多个视频时，只按某个文件名去搜；
        //   选中级  /items                 —— 列表页勾几条一起刮（不看状态，明确要重刮）。
        // 三种都接受 `provider` 参数（tmdb / code），可选值由 /providers 下发。

        // GET /api/media/manage/scrape/providers — 可选刮削源及配置状态
        g.MapGet("/providers", async (ClaimsPrincipal principal, IMediaMetadataService metadata) =>
            Results.Ok(await metadata.ListScrapeSourcesAsync(principal.ToUser())));

        // POST /api/media/manage/scrape/items  body: { item_ids: [...], provider?: "tmdb"|"code" }
        //
        // 勾选后批量：后台逐条跑（每条间隔 250ms），立即返回 { run_key, total }，
        // 进度用 GET /runs/{key} 轮询。
        g.MapPost("/items", async (
            MediaScrapeSelectionRequest body, ClaimsPrincipal principal, IMediaMetadataService metadata) =>
            Results.Ok(await metadata.ScrapeItemsAsync(body.ItemIds ?? [], principal.ToUser(), body.Provider)));

        // GET /api/media/manage/scrape/runs/{key} — 选中批次的进度
        g.MapGet("/runs/{key}", async (string key, IMediaMetadataService metadata) =>
            Results.Ok(await metadata.GetScrapeRunAsync(key)));

        // POST /api/media/manage/scrape/items/{id}/files/{fileId}/enabled?enabled=true|false
        // 单个视频文件的「参与刮削」开关；全部文件都关闭时该条目不再自动刮削。
        g.MapPost("/items/{id:long}/files/{fileId:long}/enabled", async (
            long id, long fileId, HttpContext ctx, ClaimsPrincipal principal, IMediaLibraryService libraries) =>
        {
            var enabled = MediaQuery.BoolOrNull(ctx.Request.Query, "enabled") ?? true;
            return Results.Ok(await libraries.SetFileScrapeEnabledAsync(
                id, fileId, enabled, principal.ToUser(), ctx.RequestAborted));
        });

        // POST /api/media/manage/scrape/items/{id}/files/{fileId}/run — 只刮这一个视频
        //
        // 与上面的 /enabled 开关分离，/run 是明确执行动作。合在一条路径上
        // 靠 query 区分会让「开、关、立刻刮」三种意图挤在一个动词里，前端也难写。
        g.MapPost("/items/{id:long}/files/{fileId:long}/run", async (
            long id, long fileId, HttpContext ctx, ClaimsPrincipal principal, IMediaMetadataService metadata) =>
        {
            var provider = MediaQuery.Text(ctx.Request.Query, "provider");
            return Results.Ok(await metadata.ScrapeItemAsync(id, principal.ToUser(), provider, fileId));
        });

        // POST /api/media/manage/scrape/items/{id}/run — 自动刮削单条（?provider= 可选：tmdb 默认 / code 番号）
        g.MapPost("/items/{id:long}/run", async (long id, HttpContext ctx, ClaimsPrincipal principal, IMediaMetadataService metadata) =>
        {
            var provider = MediaQuery.Text(ctx.Request.Query, "provider");
            return Results.Ok(await metadata.ScrapeItemAsync(id, principal.ToUser(), provider));
        });

        // POST /api/media/manage/scrape/items/{id}/match?provider_id= — 人工指定匹配
        g.MapPost("/items/{id:long}/match", async (long id, HttpContext ctx, ClaimsPrincipal principal, IMediaMetadataService metadata) =>
        {
            var providerId = ctx.Request.Query["provider_id"].ToString();
            return Results.Ok(await metadata.MatchItemAsync(id, providerId, principal.ToUser()));
        });
    }
}

/// <summary>
/// 「勾选若干条目刮削」的请求体。
/// <para>
/// 用 POST 而不是把 id 串进 query：一次能勾 200 条，URL 长度会顶到网关限制；
/// 而且这是**动作**（会写元数据、写 NFO），不该长得像一次 GET 查询。
/// </para>
/// </summary>
internal sealed class MediaScrapeSelectionRequest
{
    /// <summary>选中的条目 id（后端会去重、剔除不可见的）。</summary>
    [System.Text.Json.Serialization.JsonPropertyName("item_ids")]
    public List<long>? ItemIds { get; set; }

    /// <summary>刮削源（<c>tmdb</c> / <c>code</c>）；省略时按条目自动挑。</summary>
    public string? Provider { get; set; }
}
