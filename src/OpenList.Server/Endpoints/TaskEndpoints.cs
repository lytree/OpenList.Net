using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.OfflineDownload;
using OpenList.Infrastructure.TaskRecovery;
using Microsoft.AspNetCore.Http;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Server.Models;
using OpenList.Server.Services;

namespace OpenList.Server.Endpoints;

/// <summary>
/// 任务管理端点。路由采用前端 <c>/task/{type}/...</c> 形态（类型放 URL 路径而非查询串）。
/// 对应 OpenList Go <c>server/handles/task.go</c>。所有端点需登录鉴权。
/// 支持 list / info / cancel / delete / retry / clear_done / clear_succeeded /
/// retry_failed / cancel_some / delete_some / retry_some 等操作。
/// </summary>
public static class TaskEndpoints
{
    /// <summary>
    /// 注册 <c>/api/task</c> 任务路由（需登录）。具体动作统一由
    /// <see cref="MapTaskRoutes"/> 在一个子组上注册。
    /// </summary>
    public static IEndpointRouteBuilder MapTaskApi(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/task").WithTags("Task").RequireAuthorization();
        g.MapTaskRoutes();
        return app;
    }

    /// <summary>
    /// 在任意组上注册任务路由面。<see cref="MapTaskApi"/>（/api/task）与管理员别名
    /// /api/admin/task（Go 为兼容旧自动化而保留）都会使用它。
    /// 提供 list/info/{cancel,delete,retry,clear_done,clear_succeeded,retry_failed,
    /// cancel_some,delete_some,retry_some} 等端点，均需登录。
    /// </summary>
    public static void MapTaskRoutes(this IEndpointRouteBuilder g)
    {
        // 归属判定：普通用户只能操作自己创建的任务，管理员可以管理全部。
        // 任务 id 是递增可猜的（"copy-1"、"copy-2"…），不做归属校验时任何登录用户
        // 都能取消/删除别人的复制、移动与离线下载任务。
        static bool CanManage(ClaimsPrincipal principal, ITaskService tasks, string tid)
        {
            var u = principal.ToUser();
            return u.IsAdmin() || tasks.OwnerOf(tid) == u.Id;
        }

        static List<string> OwnedIds(ClaimsPrincipal principal, ITaskService tasks, IEnumerable<string> tids)
        {
            var u = principal.ToUser();
            return u.IsAdmin() ? tids.ToList() : tids.Where(t => tasks.OwnerOf(t) == u.Id).ToList();
        }

        g.MapGet("/plugin_download/availability",(HttpContext ctx)=>
            Results.Ok(Resp<bool>.Ok(ctx.User.ToUser().Id>0&&ctx.RequestServices.GetService<PluginDownloadTaskService>()?.Enabled()==true)));
        g.MapPost("/plugin_download/submit",async(PluginDownloadRequest request,HttpContext ctx,CancellationToken ct)=>
        {
            var service=ctx.RequestServices.GetService<PluginDownloadTaskService>();
            return Results.Ok(service is null?Resp<PluginDownloadSubmission>.Fail("download plugin unavailable",404):
                await service.SubmitAsync(request.Source,ctx.User.ToUser(),ct));
        });
        g.MapGet("/plugin_download/candidate",async(string tid,HttpContext ctx,CancellationToken ct)=>
        {
            var service=ctx.RequestServices.GetService<PluginDownloadTaskService>();
            ctx.Response.Headers.CacheControl="no-store";
            return Results.Ok(service is null?Resp<object>.Fail("download plugin unavailable",404):
                (object)await service.DetailAsync(tid,ctx.User.ToUser(),ct));
        });
        g.MapGet("/plugin_download/dispatch-availability",async(string tid,HttpContext ctx,CancellationToken ct)=>
        {
            var service=ctx.RequestServices.GetService<PluginBusinessDispatchService>();
            ctx.Response.Headers.CacheControl="no-store";
            return Results.Ok(service is null?Resp<PluginBusinessDispatchAvailability>.Ok(new(false,false)):
                await service.AvailabilityAsync(tid,ctx.User.ToUser(),ct));
        });
        g.MapGet("/plugin_download/dispatch-preview",async(string tid,string kind,HttpContext ctx,CancellationToken ct)=>
        {
            var service=ctx.RequestServices.GetService<PluginBusinessDispatchService>();
            ctx.Response.Headers.CacheControl="no-store";
            return Results.Ok(service is null?(object)Resp.Fail("review unavailable",404):
                await service.PreviewAsync(tid,kind,ctx.User.ToUser(),ct));
        });
        g.MapPost("/plugin_download/dispatch-confirm",async(PluginBusinessDispatchRequest request,HttpContext ctx,CancellationToken ct)=>
        {
            var service=ctx.RequestServices.GetService<PluginBusinessDispatchService>();
            ctx.Response.Headers.CacheControl="no-store";
            return Results.Ok(service is null?(object)Resp.Fail("review unavailable",404):
                await service.ConfirmAsync(request.Review,ctx.User.ToUser(),ct));
        });

        g.MapGet("/offline_detail", async (string tid, OpenListDbContext db, CancellationToken ct) =>
        {
            var rows = db.BackgroundTasks.AsNoTracking();
            var current = await rows.FirstOrDefaultAsync(r => r.Id == tid, ct);
            if (current is null) return Resp<object>.Fail("task not found", 404);
            var child = OfflineDownloadCatalog.IsTransferType(current.Type);
            if (!child && !OfflineDownloadCatalog.IsDownloadType(current.Type))
                return Resp<object>.Fail("not an offline task", 400);
            var parentId = child && current.DedupeKey?.StartsWith("transfer:", StringComparison.Ordinal) == true
                ? current.DedupeKey["transfer:".Length..] : tid;
            var download = child ? await rows.FirstOrDefaultAsync(r => r.Id == parentId, ct) : current;
            var transfer = child ? current : await rows.FirstOrDefaultAsync(r => r.DedupeKey == "transfer:" + tid, ct);
            var source = TaskRecoveryJson.Deserialize<OfflineDownloadPayload>(download?.Payload);
            var target = TaskRecoveryJson.Deserialize<OfflineTransferPayload>(transfer?.Payload);
            var dest = target?.DestPath ?? source?.DestPath ?? "";
            var itemId = transfer?.Id ?? parentId;
            var items = await db.TaskItems.AsNoTracking().Where(i => i.TaskId == itemId)
                .Select(i => new { i.RelativePath, i.Stage }).ToListAsync(ct);
            var stages = items.ToDictionary(i => i.RelativePath, i => i.Stage);
            var names = target?.Files.Select(f => f.Relative) ?? stages.Keys;
            var files = names.Select(name => new { path = dest.TrimEnd('/') + "/" + name.TrimStart('/'),
                stage = stages.GetValueOrDefault(name, "Pending") }).ToArray();
            var candidates = await db.MediaRssCandidates.AsNoTracking().Where(c => c.DownloadTaskId == parentId)
                .Select(c => new { c.Id, c.SubscriptionId, c.State }).ToListAsync(ct);
            return Resp<object>.Ok(new { parentId, externalId = download?.ExternalId, downloadState = download?.State,
                transferId = transfer?.Id, transferState = transfer?.State, dest, files, candidates });
        }).RequireAuthorization("admin");

        g.MapGet("/overview", async (ITaskService tasks, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var owner = user.ToUser();
            var rows = new List<(string Type, TaskInfo Info)>();
            foreach (var (key, type) in TypeAliases)
            {
                var done = await tasks.DoneAsync(type, ct);
                var active = await tasks.UndoneAsync(type, ct);
                if (done.Code != RespCodes.Ok || active.Code != RespCodes.Ok ||
                    done.Data is null || active.Data is null)
                    return Results.Ok(Resp.Fail("Task overview unavailable"));
                rows.AddRange(done.Data.Concat(active.Data)
                    .Where(t => owner.IsAdmin() || t.OwnerId == owner.Id)
                    .Select(t => (key, t)));
            }
            var counts = rows.GroupBy(r => r.Type).Select(group => new
            {
                type = group.Key,
                running = group.Count(r => r.Info.State == TaskState.Running),
                failed = group.Count(r => r.Info.State == TaskState.Errored),
                pending = group.Count(r => r.Info.Recovery == TaskRecoveryState.NeedsConfirmation)
            });
            var recent = rows.OrderByDescending(r => r.Info.CompletedAt ?? r.Info.CreatedAt)
                .Take(5).Select(r => new
                {
                    type = r.Type,
                    name = r.Info.Name,
                    state = (int)r.Info.State,
                    recovery = (int)r.Info.Recovery
                });
            return Results.Ok(Resp<object>.Ok(new { counts, recent }));
        });

        // GET /api/task/pending - tasks awaiting manual confirmation after restart reconciliation,
        // grouped by type so the UI can jump straight to them from anywhere.
        g.MapGet("/pending", async (ITaskService tasks, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var r = await tasks.PendingAsync(ct);
            if (r.Code != RespCodes.Ok || r.Data is null)
                return Results.Ok(Resp.Fail("Task pending list unavailable"));
            var owner = user.ToUser();
            var order = TypeAliases.Keys.ToList();
            var groups = r.Data
                .Where(t => owner.IsAdmin() || t.OwnerId == owner.Id)
                .GroupBy(t => t.Type)
                .Select(group => new
                {
                    type = AliasOf(group.Key),
                    tasks = group.OrderByDescending(t => t.EndTime ?? t.CreatedAt).ToList()
                })
                .OrderBy(g => { var i = order.IndexOf(g.type); return i < 0 ? int.MaxValue : i; })
                .ToList();
            return Results.Ok(Resp<object>.Ok(groups));
        });

        // GET /api/task/capabilities - E1 capability table: which operations each task type supports.
        g.MapGet("/capabilities", () => Results.Ok(Resp<List<TaskCapabilityInfo>>.Ok(TaskCapabilities.All.ToList())));

        // POST /api/task/{type}/confirm?tid=&decision=complete|retry|delete_source - resolve a
        // task awaiting confirmation after restart reconciliation.
        g.MapPost("/{type}/confirm", async (string type, HttpContext ctx, ITaskService tasks, ClaimsPrincipal user) =>
        {
            if (!TryParseType(type, out var taskType))
                return Results.Ok(Resp.Fail($"unknown task type: {type}", RespCodes.BadRequest));
            var tid = ctx.Request.Query["tid"].ToString();
            if (string.IsNullOrEmpty(tid))
                return Results.Ok(Resp.Fail("tid is required", RespCodes.BadRequest));
            if (!CanManage(user, tasks, tid))
                return Results.Ok(Resp.Fail("task not found", RespCodes.NotFound));
            if (!TryParseDecision(ctx.Request.Query["decision"].ToString(), out var decision))
                return Results.Ok(Resp.Fail(
                    "decision must be complete, retry or delete_source", RespCodes.BadRequest));
            return Results.Ok(await tasks.ConfirmAsync(taskType, tid, decision, ctx.RequestAborted));
        });

        // POST /api/task/{type}/recheck?tid= - re-run read-only reconciliation for a task.
        g.MapPost("/{type}/recheck", async (string type, HttpContext ctx, ITaskService tasks, ClaimsPrincipal user) =>
        {
            if (!TryParseType(type, out var taskType))
                return Results.Ok(Resp.Fail($"unknown task type: {type}", RespCodes.BadRequest));
            var tid = ctx.Request.Query["tid"].ToString();
            if (string.IsNullOrEmpty(tid))
                return Results.Ok(Resp.Fail("tid is required", RespCodes.BadRequest));
            if (!CanManage(user, tasks, tid))
                return Results.Ok(Resp<TaskInfo>.Fail("task not found", RespCodes.NotFound));
            return Results.Ok(await tasks.RecheckAsync(taskType, tid, ctx.RequestAborted));
        });

        // GET /api/task/{type}/{done} — list tasks. {done} is "done" or "undone".
        g.MapGet("/{type}/{done}", async (string type, string done, ITaskService tasks, ClaimsPrincipal user, HttpContext ctx) =>
        {
            if (!TryParseType(type, out var taskType))
                return Results.Ok(Resp.Fail($"unknown task type: {type}", RespCodes.BadRequest));
            var r = done switch
            {
                "done" => await tasks.DoneAsync(taskType, ctx.RequestAborted),
                "undone" => await tasks.UndoneAsync(taskType, ctx.RequestAborted),
                _ => Resp<List<TaskInfo>>.Fail($"invalid list state: {done}", RespCodes.BadRequest),
            };
            var u = user.ToUser();
            if (r.Code == RespCodes.Ok && r.Data is not null && !u.IsAdmin())
                r = Resp<List<TaskInfo>>.Ok(r.Data.Where(t => t.OwnerId == u.Id).ToList());
            return Results.Ok(r);
        });

        // GET /api/task/info?tid= — get task info (no type prefix; searches all types).
        g.MapGet("/info", async (HttpContext ctx, ITaskService tasks, ClaimsPrincipal user) =>
        {
            var tid = ctx.Request.Query["tid"].ToString();
            if (string.IsNullOrEmpty(tid))
                return Results.Ok(Resp.Fail("tid is required", RespCodes.BadRequest));
            if (!CanManage(user, tasks, tid))
                return Results.Ok(Resp<TaskInfo>.Fail("task not found", RespCodes.NotFound));
            foreach (TaskType type in Enum.GetValues<TaskType>())
            {
                var r = await tasks.InfoAsync(type, tid, ctx.RequestAborted);
                if (r.Code == 200) return Results.Ok(r);
            }
            return Results.Ok(Resp<TaskInfo>.Fail("task not found", RespCodes.NotFound));
        });

        // POST /api/task/{type}/cancel?tid= — cancel a running task
        g.MapPost("/{type}/cancel", async (string type, HttpContext ctx, ITaskService tasks, ClaimsPrincipal user) =>
        {
            if (!TryParseType(type, out var taskType))
                return Results.Ok(Resp.Fail($"unknown task type: {type}", RespCodes.BadRequest));
            var tid = ctx.Request.Query["tid"].ToString();
            if (string.IsNullOrEmpty(tid))
                return Results.Ok(Resp.Fail("tid is required", RespCodes.BadRequest));
            if (!CanManage(user, tasks, tid))
                return Results.Ok(Resp.Fail("task not found", RespCodes.NotFound));
            if(taskType==TaskType.PluginDownload)
            {
                var service=ctx.RequestServices.GetService<PluginDownloadTaskService>();
                return Results.Ok(service is null?Resp.Fail("download plugin unavailable",404):await service.CancelAsync(tid,user.ToUser(),ctx.RequestAborted));
            }
            return Results.Ok(await tasks.CancelAsync(taskType, tid, ctx.RequestAborted));
        });

        // POST /api/task/{type}/delete?tid= — delete a task
        g.MapPost("/{type}/delete", async (string type, HttpContext ctx, ITaskService tasks, ClaimsPrincipal user) =>
        {
            if (!TryParseType(type, out var taskType))
                return Results.Ok(Resp.Fail($"unknown task type: {type}", RespCodes.BadRequest));
            var tid = ctx.Request.Query["tid"].ToString();
            if (string.IsNullOrEmpty(tid))
                return Results.Ok(Resp.Fail("tid is required", RespCodes.BadRequest));
            if (!CanManage(user, tasks, tid))
                return Results.Ok(Resp.Fail("task not found", RespCodes.NotFound));
            return Results.Ok(await tasks.DeleteAsync(taskType, tid, ctx.RequestAborted));
        });

        // POST /api/task/{type}/retry?tid= — retry a failed/canceled task
        g.MapPost("/{type}/retry", async (string type, HttpContext ctx, ITaskService tasks, ClaimsPrincipal user) =>
        {
            if (!TryParseType(type, out var taskType))
                return Results.Ok(Resp.Fail($"unknown task type: {type}", RespCodes.BadRequest));
            var tid = ctx.Request.Query["tid"].ToString();
            if (string.IsNullOrEmpty(tid))
                return Results.Ok(Resp.Fail("tid is required", RespCodes.BadRequest));
            if (!CanManage(user, tasks, tid))
                return Results.Ok(Resp.Fail("task not found", RespCodes.NotFound));
            return Results.Ok(await tasks.RetryAsync(taskType, tid, ctx.RequestAborted));
        });

        // POST /api/task/{type}/clear_done — clear all finished tasks of a type.
        // 普通用户只清自己的：批量清理必须按归属过滤，否则一次点击就清掉别人的任务记录。
        g.MapPost("/{type}/clear_done", async (string type, ITaskService tasks, ClaimsPrincipal user, HttpContext ctx) =>
        {
            if (!TryParseType(type, out var taskType))
                return Results.Ok(Resp.Fail($"unknown task type: {type}", RespCodes.BadRequest));
            if (user.ToUser().IsAdmin())
                return Results.Ok(await tasks.ClearAsync(taskType, ctx.RequestAborted));

            var done = await tasks.DoneAsync(taskType, ctx.RequestAborted);
            var ids = OwnedIds(user, tasks, (done.Data ?? []).Select(t => t.Id));
            if (ids.Count == 0) return Results.Ok(Resp.Ok());
            return Results.Ok(await tasks.DeleteSomeAsync(taskType, ids, ctx.RequestAborted));
        });

        // POST /api/task/{type}/clear_succeeded — clear only succeeded tasks
        g.MapPost("/{type}/clear_succeeded", async (string type, ITaskService tasks, ClaimsPrincipal user, HttpContext ctx) =>
        {
            if (!TryParseType(type, out var taskType))
                return Results.Ok(Resp.Fail($"unknown task type: {type}", RespCodes.BadRequest));
            if (user.ToUser().IsAdmin())
                return Results.Ok(await tasks.ClearSucceededAsync(taskType, ctx.RequestAborted));

            var done = await tasks.DoneAsync(taskType, ctx.RequestAborted);
            var ids = OwnedIds(user, tasks,
                (done.Data ?? []).Where(t => t.State == TaskState.Succeeded).Select(t => t.Id));
            if (ids.Count == 0) return Results.Ok(Resp.Ok());
            return Results.Ok(await tasks.DeleteSomeAsync(taskType, ids, ctx.RequestAborted));
        });

        // POST /api/task/{type}/retry_failed — retry all failed/canceled tasks of a type
        g.MapPost("/{type}/retry_failed", async (string type, ITaskService tasks, ClaimsPrincipal user, HttpContext ctx) =>
        {
            if (!TryParseType(type, out var taskType))
                return Results.Ok(Resp.Fail($"unknown task type: {type}", RespCodes.BadRequest));
            if (user.ToUser().IsAdmin())
                return Results.Ok(await tasks.RetryFailedAsync(taskType, ctx.RequestAborted));

            var done = await tasks.DoneAsync(taskType, ctx.RequestAborted);
            var ids = OwnedIds(user, tasks,
                (done.Data ?? []).Where(t => t.State is TaskState.Errored or TaskState.Canceled).Select(t => t.Id));
            if (ids.Count == 0) return Results.Ok(Resp.Ok());
            return Results.Ok(await tasks.RetrySomeAsync(taskType, ids, ctx.RequestAborted));
        });

        // POST /api/task/{type}/cancel_some — batch cancel; body is string[] of tids.
        g.MapPost("/{type}/cancel_some", async (string type, List<string> tids, ITaskService tasks, ClaimsPrincipal user, HttpContext ctx) =>
        {
            if (!TryParseType(type, out var taskType))
                return Results.Ok(Resp.Fail($"unknown task type: {type}", RespCodes.BadRequest));
            if(taskType==TaskType.PluginDownload)
            {
                var service=ctx.RequestServices.GetService<PluginDownloadTaskService>(); var errors=new Dictionary<string,string>();
                foreach(var tid in tids.Distinct(StringComparer.Ordinal)){var result=service is null?Resp.Fail("download plugin unavailable",404):await service.CancelAsync(tid,user.ToUser(),ctx.RequestAborted);if(result.Code!=200)errors[tid]=result.Message;}
                return Results.Ok(Resp<Dictionary<string,string>>.Ok(errors));
            }
            return Results.Ok(await GuardBatchAsync(user, tasks, taskType, tids, tasks.CancelSomeAsync, ctx.RequestAborted));
        });

        // POST /api/task/{type}/delete_some — batch delete
        g.MapPost("/{type}/delete_some", async (string type, List<string> tids, ITaskService tasks, ClaimsPrincipal user, HttpContext ctx) =>
        {
            if (!TryParseType(type, out var taskType))
                return Results.Ok(Resp.Fail($"unknown task type: {type}", RespCodes.BadRequest));
            return Results.Ok(await GuardBatchAsync(user, tasks, taskType, tids, tasks.DeleteSomeAsync, ctx.RequestAborted));
        });

        // POST /api/task/{type}/retry_some — batch retry
        g.MapPost("/{type}/retry_some", async (string type, List<string> tids, ITaskService tasks, ClaimsPrincipal user, HttpContext ctx) =>
        {
            if (!TryParseType(type, out var taskType))
                return Results.Ok(Resp.Fail($"unknown task type: {type}", RespCodes.BadRequest));
            return Results.Ok(await GuardBatchAsync(user, tasks, taskType, tids, tasks.RetrySomeAsync, ctx.RequestAborted));
        });
    }

    /// <summary>
    /// 批量操作前按归属过滤，并把不属于调用方的 tid 作为错误项返回
    /// （与 Go「按 tid 组织错误信息」的返回结构一致，调用方无需改解析逻辑）。
    /// </summary>
    private static async Task<Resp<Dictionary<string, string>>> GuardBatchAsync(
        ClaimsPrincipal principal,
        ITaskService tasks,
        TaskType taskType,
        IReadOnlyList<string> tids,
        Func<TaskType, IReadOnlyList<string>, CancellationToken, Task<Resp<Dictionary<string, string>>>> action,
        CancellationToken ct)
    {
        var u = principal.ToUser();
        var allowed = new List<string>();
        var errors = new Dictionary<string, string>();
        foreach (var tid in tids)
        {
            if (u.IsAdmin() || tasks.OwnerOf(tid) == u.Id) allowed.Add(tid);
            else errors[tid] = "task not found";
        }

        if (allowed.Count == 0) return Resp<Dictionary<string, string>>.Ok(errors);
        var r = await action(taskType, allowed, ct);
        if (r.Code != RespCodes.Ok) return r;
        if (r.Data is not null)
            foreach (var kv in r.Data) errors[kv.Key] = kv.Value;
        return Resp<Dictionary<string, string>>.Ok(errors);
    }

    // 前端以 snake_case 字符串发送任务类型（如 "offline_download"、"decompress_upload"、
    // "aria2_down"）。C# 枚举名是 PascalCase，Enum.TryParse 无法匹配下划线形式，
    // 因此显式建立别名映射。
    private static readonly Dictionary<string, TaskType> TypeAliases = new(StringComparer.Ordinal)
    {
        ["copy"] = TaskType.Copy,
        ["upload"] = TaskType.Upload,
        ["transfer"] = TaskType.Transfer,
        ["download"] = TaskType.Download,
        ["decompress"] = TaskType.Decompress,
        ["decompress_upload"] = TaskType.DecompressUpload,
        ["move"] = TaskType.Move,
        ["offline_download"] = TaskType.OfflineDownload,
        ["offline_download_transfer"] = TaskType.OfflineDownloadTransfer,
        ["aria2_down"] = TaskType.Aria2Down,
        ["aria2_transfer"] = TaskType.Aria2Transfer,
        ["qbit_down"] = TaskType.QbitDown,
        ["qbit_transfer"] = TaskType.QbitTransfer,
        ["transmission_down"] = TaskType.TransmissionDown,
        ["transmission_transfer"] = TaskType.TransmissionTransfer,
        ["thunder_down"] = TaskType.ThunderDown,
        ["thunder_transfer"] = TaskType.ThunderTransfer,
        ["115_down"] = TaskType.Pan115Down,
        ["115_transfer"] = TaskType.Pan115Transfer,
        ["pikpak_down"] = TaskType.PikPakDown,
        ["pikpak_transfer"] = TaskType.PikPakTransfer,
        ["plugin_download"] = TaskType.PluginDownload,
    };

    private static string AliasOf(TaskType type)
    {
        foreach (var kv in TypeAliases)
        {
            if (kv.Value == type) return kv.Key;
        }
        return type.ToString().ToLowerInvariant();
    }

    private static bool TryParseDecision(string? value, out TaskConfirmDecision decision)
    {
        switch ((value ?? "").Trim().ToLowerInvariant())
        {
            case "complete":
            case "completed":
            case "0":
                decision = TaskConfirmDecision.Complete;
                return true;
            case "retry":
            case "1":
                decision = TaskConfirmDecision.Retry;
                return true;
            case "delete_source":
            case "deletesource":
            case "2":
                decision = TaskConfirmDecision.DeleteSource;
                return true;
            default:
                decision = default;
                return false;
        }
    }

    private static bool TryParseType(string? value, out TaskType type)
    {
        if (value is not null && TypeAliases.TryGetValue(value, out type))
            return true;
        return Enum.TryParse(value, ignoreCase: true, out type);
    }
    public sealed record PluginDownloadRequest(string Source);
}
