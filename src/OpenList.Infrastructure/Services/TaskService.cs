using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.OfflineDownload;
using OpenList.Infrastructure.Tasks;

namespace OpenList.Infrastructure.Services;

/// <summary>
/// 后台任务服务：内存中跟踪运行态，并把状态快照持久化到 <c>x_tasks</c>。
/// 按 id 跟踪复制/上传/传输/下载/解压/移动/离线下载等任务。
/// 对应 Go 参考实现 <c>pkg/task</c> 任务管理器。
/// <para>
/// 并发上限由 <c>*_task_threads_num</c> 设置提供（见 <see cref="TaskConcurrencyLimits"/>）：
/// 每个任务类型一条队列，超出上限的任务保持 <see cref="TaskState.Pending"/>（等待中），
/// 拿到名额才转 <see cref="TaskState.Running"/>。未注入并发提供者时不限流。
/// </para>
/// <para>
/// 持久化是可选的（未注入 <see cref="IServiceScopeFactory"/> 时纯内存，单测即走这条路径）。
/// 工作负载是闭包，不可跨进程恢复，因此重启只会把未完成的任务标记为
/// <see cref="TaskState.Errored"/>（见 <see cref="RestoreAsync"/>），不会尝试续跑。
/// </para>
/// </summary>
public sealed class TaskService : ITaskService
{
    /// <summary>重启时未完成任务统一使用的错误信息。</summary>
    private const string RestartErrorMessage = "interrupted by server restart";

    private readonly TimeProvider _time;
    private readonly ITaskConcurrencyProvider? _concurrency;
    private readonly IServiceScopeFactory? _scopes;
    private readonly BackupMaintenanceGate? _maintenance;
    private readonly ILogger<TaskService>? _logger;
    private readonly TaskRecoveryOptions _recoveryOptions;
    private readonly ConcurrentDictionary<string, TaskRecord> _tasks = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _cts = new();
    private readonly ConcurrentDictionary<TaskType, ConcurrencyGate> _gates = new();
    private readonly object _restoreGate = new();
    private Task? _restore;
    private int _seq;
    private int _recoveryInFlight;

    /// <summary>
    /// 创建任务服务实例。
    /// </summary>
    /// <param name="time">时间源（可选，默认系统时区）。</param>
    /// <param name="concurrency">并发上限来源（可选；为空时所有类型都不限并发，与接线前行为一致）。</param>
    /// <param name="scopes">作用域工厂（可选；为空时不持久化任务状态）。</param>
    /// <param name="logger">日志（持久化失败只记录，不影响任务本身）。</param>
    public TaskService(
        TimeProvider? time = null,
        ITaskConcurrencyProvider? concurrency = null,
        IServiceScopeFactory? scopes = null,
        ILogger<TaskService>? logger = null,
        BackupMaintenanceGate? maintenance = null,
        TaskRecoveryOptions? recoveryOptions = null)
    {
        _time = time ?? TimeProvider.System;
        _concurrency = concurrency;
        _scopes = scopes;
        _logger = logger;
        _maintenance = maintenance;
        _recoveryOptions = recoveryOptions ?? TaskRecoveryOptions.Default;
    }

    /// <summary>
    /// 按 id 获取某个类型的任务信息。
    /// </summary>
    public Task<Resp<TaskInfo>> InfoAsync(TaskType type, string tid, CancellationToken ct = default)
    {
        if (!_tasks.TryGetValue(tid, out var rec) || rec.Info.Type != type)
            return Task.FromResult(Resp<TaskInfo>.Fail("task not found", RespCodes.NotFound));
        return Task.FromResult(Resp<TaskInfo>.Ok(rec.Info));
    }

    /// <summary>
    /// 列出某类型下已结束（成功/失败/取消）的任务，按结束时间倒序。
    /// </summary>
    public Task<Resp<List<TaskInfo>>> DoneAsync(TaskType type, CancellationToken ct = default)
    {
        var finished = new HashSet<TaskState> { TaskState.Succeeded, TaskState.Errored, TaskState.Canceled };
        var list = _tasks.Values
            .Where(r => r.Info.Type == type && finished.Contains(r.Info.State))
            .OrderByDescending(r => r.Info.EndTime ?? DateTimeOffset.MaxValue)
            .Select(r => r.Info)
            .ToList();
        return Task.FromResult(Resp<List<TaskInfo>>.Ok(list));
    }

    /// <summary>
    /// 列出某类型下未结束（等待/运行中/取消中）的任务，按创建时间升序。
    /// </summary>
    public Task<Resp<List<TaskInfo>>> UndoneAsync(TaskType type, CancellationToken ct = default)
    {
        var unfinished = new HashSet<TaskState> { TaskState.Pending, TaskState.Running, TaskState.Canceling };
        var list = _tasks.Values
            .Where(r => r.Info.Type == type && unfinished.Contains(r.Info.State))
            .OrderBy(r => r.Info.StartTime ?? r.Info.CreatedAt)
            .Select(r => r.Info)
            .ToList();
        return Task.FromResult(Resp<List<TaskInfo>>.Ok(list));
    }

    /// <summary>
    /// 删除某任务（同时取消其底层执行）。
    /// </summary>
    public async Task<Resp> DeleteAsync(TaskType type, string tid, CancellationToken ct = default)
    {
        if(type==TaskType.PluginDownload)return Resp.Fail("plugin download evidence must be retained for reconciliation",RespCodes.Conflict);
        if (!_tasks.TryRemove(tid, out var rec) || rec.Info.Type != type)
            return Resp.Fail("task not found", RespCodes.NotFound);
        CancelRecoveryTimer(rec);
        await CancelInternalAsync(tid);
        await PersistAsync(rec, remove: true);
        return Resp.Ok();
    }

    /// <summary>
    /// 取消某任务：置为取消中，取消底层工作，最终标记为已取消。
    /// </summary>
    public async Task<Resp> CancelAsync(TaskType type, string tid, CancellationToken ct = default)
    {
        if (!_tasks.TryGetValue(tid, out var rec) || rec.Info.Type != type)
            return Resp.Fail("task not found", RespCodes.NotFound);
        if (IsFinished(rec.Info.State))
            return Resp.Fail("task already finished", RespCodes.BadRequest);
        CancelRecoveryTimer(rec);
        rec.RecoveryAttempts = 0;
        rec.Info.State = TaskState.Canceling;
        await CancelInternalAsync(tid);
        rec.Info.State = TaskState.Canceled;
        rec.Info.EndTime = _time.GetUtcNow();
        rec.Info.CompletedAt = rec.Info.EndTime;
        await PersistAsync(rec);
        return Resp.Ok();
    }

    /// <summary>
    /// 清空某类型下所有已结束的任务。
    /// </summary>
    public async Task<Resp> ClearAsync(TaskType type, CancellationToken ct = default)
    {
        if(type==TaskType.PluginDownload)return Resp.Fail("plugin download evidence must be retained for reconciliation",RespCodes.Conflict);
        foreach (var kvp in _tasks)
        {
            if (kvp.Value.Info.Type == type && IsFinished(kvp.Value.Info.State)
                && kvp.Value.Info.Recovery is not (TaskRecoveryState.NeedsConfirmation
                    or TaskRecoveryState.RetryLater or TaskRecoveryState.Reconciling)
                && _tasks.TryRemove(kvp.Key, out var rec))
            {
                CancelRecoveryTimer(rec);
                await PersistAsync(rec, remove: true);
            }
        }
        return Resp.Ok();
    }

    /// <summary>
    /// 清空某类型下所有已成功的任务。
    /// </summary>
    public async Task<Resp> ClearSucceededAsync(TaskType type, CancellationToken ct = default)
    {
        if(type==TaskType.PluginDownload)return Resp.Fail("plugin download evidence must be retained for reconciliation",RespCodes.Conflict);
        foreach (var kvp in _tasks)
        {
            if (kvp.Value.Info.Type == type && kvp.Value.Info.State == TaskState.Succeeded && _tasks.TryRemove(kvp.Key, out var rec))
                await PersistAsync(rec, remove: true);
        }
        return Resp.Ok();
    }

    /// <summary>
    /// 重试某类型下所有已失败或已取消的任务。
    /// </summary>
    public async Task<Resp> RetryFailedAsync(TaskType type, CancellationToken ct = default)
    {
        var failed = _tasks.Values
            .Where(r => r.Info.Type == type
                && (r.Info.State == TaskState.Errored || r.Info.State == TaskState.Canceled)
                && r.Info.Recovery is not (TaskRecoveryState.NeedsConfirmation or TaskRecoveryState.RetryLater))
            .Select(r => r.Info.Id)
            .ToList();
        foreach (var tid in failed)
            await RetryAsync(type, tid, ct);
        return Resp.Ok();
    }

    /// <summary>
    /// 批量取消任务；返回各任务 id 对应出现的错误（空字典表示全部成功）。
    /// </summary>
    public async Task<Resp<Dictionary<string, string>>> CancelSomeAsync(TaskType type, IReadOnlyList<string> tids, CancellationToken ct = default)
    {
        var errors = new Dictionary<string, string>();
        foreach (var tid in tids)
        {
            var r = await CancelAsync(type, tid, ct);
            if (r.Code != 200) errors[tid] = r.Message;
        }
        return Resp<Dictionary<string, string>>.Ok(errors);
    }

    /// <summary>
    /// 批量删除任务；返回各任务 id 对应出现的错误（空字典表示全部成功）。
    /// </summary>
    public async Task<Resp<Dictionary<string, string>>> DeleteSomeAsync(TaskType type, IReadOnlyList<string> tids, CancellationToken ct = default)
    {
        var errors = new Dictionary<string, string>();
        foreach (var tid in tids)
        {
            var r = await DeleteAsync(type, tid, ct);
            if (r.Code != 200) errors[tid] = r.Message;
        }
        return Resp<Dictionary<string, string>>.Ok(errors);
    }

    /// <summary>
    /// 批量重试任务；返回各任务 id 对应出现的错误（空字典表示全部成功）。
    /// </summary>
    public async Task<Resp<Dictionary<string, string>>> RetrySomeAsync(TaskType type, IReadOnlyList<string> tids, CancellationToken ct = default)
    {
        var errors = new Dictionary<string, string>();
        foreach (var tid in tids)
        {
            var r = await RetryAsync(type, tid, ct);
            if (r.Code != 200) errors[tid] = r.Message;
        }
        return Resp<Dictionary<string, string>>.Ok(errors);
    }

    /// <summary>
    /// 重试单个任务（仅限已失败或已取消、且工作负载仍在本进程内的任务）。
    /// </summary>
    public async Task<Resp> RetryAsync(TaskType type, string tid, CancellationToken ct = default)
    {
        if (!_tasks.TryGetValue(tid, out var rec) || rec.Info.Type != type)
            return Resp.Fail("task not found", RespCodes.NotFound);
        if (rec.Info.State != TaskState.Errored && rec.Info.State != TaskState.Canceled)
            return Resp.Fail("only failed or canceled tasks can be retried", RespCodes.BadRequest);
        if (rec.Info.Recovery == TaskRecoveryState.NeedsConfirmation)
            return Resp.Fail("task requires confirmation after server restart; confirm retry or completion first", RespCodes.BadRequest);
        if (rec.Info.Recovery is TaskRecoveryState.RetryLater or TaskRecoveryState.Reconciling)
            return Resp.Fail("task is waiting for reconciliation; use re-check instead", RespCodes.BadRequest);
        // 离线任务即使没有经历重启，也不能重放已提交的下载或已写入的文件。
        if (rec.Payload is not null && (OfflineDownloadCatalog.IsDownloadType(type) || OfflineDownloadCatalog.IsTransferType(type) || type==TaskType.PluginDownload))
        {
            var checkedTask = await RecheckAsync(type, tid, ct);
            if (checkedTask.Data is not { } info) return Resp.Fail(checkedTask.Message, checkedTask.Code);
            return info.State == TaskState.Errored
                ? Resp.Fail(info.RecoveryMessage ?? "check task status before retrying", RespCodes.Conflict)
                : Resp.Ok();
        }
        if (rec.Work is null)
            rec.Work = rec.RecoveryWork;
        if (rec.Work is null)
            return Resp.Fail("task cannot be retried after server restart; please re-initiate the operation", RespCodes.BadRequest);

        rec.MaintenanceLease ??= _maintenance?.EnterBackgroundOperation();

        // 重置状态并重新执行原始工作。
        rec.Info.State = TaskState.Pending;
        rec.Info.Error = null;
        rec.Info.Progress = 0;
        rec.Info.EndTime = null;
        rec.Info.CompletedAt = null;

        // 上一轮的取消令牌源可能已被取消并 Dispose（取消过的任务、或 RunAsync 收尾时移出登记表），
        // 重试必须换一个新的，否则任务体拿到已取消的令牌会立刻退出。重复 Dispose 是幂等的。
        rec.Cts?.Dispose();
        var cts = new CancellationTokenSource();
        rec.Cts = cts;
        _cts[tid] = cts;

        try
        {
            await PersistAsync(rec);
            ScheduleRun(tid, rec);
            return Resp.Ok();
        }
        catch
        {
            rec.MaintenanceLease?.Dispose();
            rec.MaintenanceLease = null;
            throw;
        }
    }

    /// <summary>
    /// 人工处理待确认任务：确认完成、确认重试或确认删除源文件。
    /// </summary>
    public async Task<Resp<TaskInfo>> ConfirmAsync(TaskType type, string tid, TaskConfirmDecision decision, CancellationToken ct = default)
    {
        if(type==TaskType.PluginDownload&&decision!=TaskConfirmDecision.Retry)
            return Resp<TaskInfo>.Fail("plugin download requires verified staged candidate; manual completion or source deletion is forbidden",RespCodes.Conflict);
        if (!_tasks.TryGetValue(tid, out var rec) || rec.Info.Type != type)
            return Resp<TaskInfo>.Fail("task not found", RespCodes.NotFound);
        if (rec.Info.State != TaskState.Errored || rec.Info.Recovery != TaskRecoveryState.NeedsConfirmation)
            return Resp<TaskInfo>.Fail("task is not awaiting confirmation", RespCodes.BadRequest);

        await rec.RecoveryGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 等待锁期间状态可能已变化（另一个请求确认/删除/重查）。
            if (!_tasks.TryGetValue(tid, out rec) || rec.Info.Type != type)
                return Resp<TaskInfo>.Fail("task not found", RespCodes.NotFound);
            if (rec.Info.State != TaskState.Errored || rec.Info.Recovery != TaskRecoveryState.NeedsConfirmation)
                return Resp<TaskInfo>.Fail("task is not awaiting confirmation", RespCodes.BadRequest);

            if (decision == TaskConfirmDecision.Complete)
            {
                rec.Info.State = TaskState.Succeeded;
                rec.Info.Error = null;
                rec.Info.Recovery = TaskRecoveryState.Reconciled;
                rec.Info.RecoveryMessage = "manually confirmed as completed after server restart";
                rec.Info.EndTime = _time.GetUtcNow();
                rec.Info.CompletedAt = rec.Info.EndTime;
                rec.RecoveryWork = null;
                rec.DeleteSourceWork = null;
                CancelRecoveryTimer(rec);
                await PersistAsync(rec).ConfigureAwait(false);
                return Resp<TaskInfo>.Ok(rec.Info);
            }

            Func<ITaskContext, CancellationToken, Task>? work = decision == TaskConfirmDecision.DeleteSource
                ? rec.DeleteSourceWork
                : rec.RecoveryWork;
            if (work is null)
            {
                // Workload closures are lost after restart: ask the recovery handler to rebuild them.
                var rebuilt = await TryRebuildRecoveryWorkAsync(rec, ct).ConfigureAwait(false);
                if (rebuilt is not null)
                {
                    if (rebuilt.Action == TaskRecoveryAction.Completed)
                    {
                        rec.Info.State = TaskState.Succeeded;
                        rec.Info.Error = null;
                        rec.Info.Recovery = TaskRecoveryState.Reconciled;
                        rec.Info.RecoveryMessage = rebuilt.Message ?? "re-checked: operation already complete";
                        rec.Info.EndTime = _time.GetUtcNow();
                        rec.Info.CompletedAt = rec.Info.EndTime;
                        rec.Info.Progress = rec.Info.Total;
                        rec.RecoveryWork = null;
                        rec.DeleteSourceWork = null;
                        await PersistAsync(rec, throwOnFailure: true).ConfigureAwait(false);
                        return Resp<TaskInfo>.Ok(rec.Info);
                    }
                    if (rebuilt.Action == TaskRecoveryAction.RetryLater)
                        return Resp<TaskInfo>.Fail(rebuilt.Message ?? "service unavailable; please re-check later", RespCodes.BadRequest);
                    if (rebuilt.Action == TaskRecoveryAction.Unrecoverable)
                    {
                        // 现状已不可恢复：同步结论，避免用户反复点击确认。
                        var msg = rebuilt.Message ?? "restart recovery failed; please re-initiate the operation";
                        rec.Info.State = TaskState.Errored;
                        rec.Info.Error = msg;
                        rec.Info.Recovery = TaskRecoveryState.Unrecoverable;
                        rec.Info.RecoveryMessage = msg;
                        rec.RecoveryWork = null;
                        rec.DeleteSourceWork = null;
                        CancelRecoveryTimer(rec);
                        await PersistAsync(rec).ConfigureAwait(false);
                        return Resp<TaskInfo>.Fail(msg, RespCodes.BadRequest);
                    }
                    // DeleteSource 必须严格取删源工作负载，绝不能回退到 RetryWork（那会变成覆盖重做）。
                    work = decision == TaskConfirmDecision.DeleteSource
                        ? rebuilt.DeleteSourceWork
                        : rebuilt.RetryWork ?? rebuilt.Work;
                }
            }
            if (work is null)
                return Resp<TaskInfo>.Fail(
                    decision == TaskConfirmDecision.DeleteSource
                        ? "delete-source action is unavailable for this task; use re-check or re-initiate the operation"
                        : "retry workload is unavailable after server restart; please re-initiate the operation",
                    RespCodes.BadRequest);

            rec.Work = work;
            rec.RecoveryWork = null;
            rec.DeleteSourceWork = null;
            rec.Info.State = TaskState.Pending;
            rec.Info.Error = null;
            rec.Info.Recovery = TaskRecoveryState.Reconciled;
            rec.Info.RecoveryMessage = decision == TaskConfirmDecision.DeleteSource
                ? "confirmed delete source after destination verification"
                : "confirmed manual retry after server restart";
            rec.Info.Progress = 0;
            rec.Info.EndTime = null;
            rec.Info.CompletedAt = null;
            rec.RecoveryAttempts = 0;
            CancelRecoveryTimer(rec);
            rec.MaintenanceLease ??= _maintenance?.EnterBackgroundOperation();
            rec.Cts?.Dispose();
            rec.Cts = new CancellationTokenSource();
            _cts[tid] = rec.Cts;
            await PersistAsync(rec).ConfigureAwait(false);
            ScheduleRun(tid, rec);
            return Resp<TaskInfo>.Ok(rec.Info);
        }
        finally
        {
            rec.RecoveryGate.Release();
        }
    }

    /// <summary>
    /// 手动重新对账：只读核对现状并根据结论更新任务状态。
    /// 已成功的任务直接返回当前信息；等待中/运行中/取消中或正在对账的任务拒绝。
    /// </summary>
    public async Task<Resp<TaskInfo>> RecheckAsync(TaskType type, string tid, CancellationToken ct = default)
    {
        if (!_tasks.TryGetValue(tid, out var rec) || rec.Info.Type != type)
            return Resp<TaskInfo>.Fail("task not found", RespCodes.NotFound);
        if (rec.Info.State is TaskState.Running or TaskState.Canceling or TaskState.Pending)
            return Resp<TaskInfo>.Fail("task is still active", RespCodes.BadRequest);
        if (rec.Info.State == TaskState.Succeeded)
            return Resp<TaskInfo>.Ok(rec.Info);
        if (rec.Info.Recovery == TaskRecoveryState.Reconciling)
            return Resp<TaskInfo>.Fail("task reconciliation is still in progress", RespCodes.BadRequest);

        CancelRecoveryTimer(rec);
        // ReconcileOnceAsync 自己会占用 RecoveryGate（非重入），这里不能先加锁再调用。
        var handlers = ResolveHandlers();
        rec.RecoveryAttempts = 0;
        await ReconcileOnceAsync(rec, handlers, manual: true, ct).ConfigureAwait(false);
        if (!_tasks.TryGetValue(tid, out rec) || rec.Info.Type != type)
            return Resp<TaskInfo>.Fail("task not found", RespCodes.NotFound);
        return Resp<TaskInfo>.Ok(rec.Info);
    }

    /// <summary>
    /// 列出所有类型中等待人工确认的任务（按结束时间倒序）；归属过滤由调用方完成。
    /// </summary>
    public Task<Resp<List<TaskInfo>>> PendingAsync(CancellationToken ct = default)
    {
        var list = _tasks.Values
            .Where(r => r.Info.Recovery == TaskRecoveryState.NeedsConfirmation)
            .OrderByDescending(r => r.Info.EndTime ?? r.Info.CreatedAt)
            .Select(r => r.Info)
            .ToList();
        return Task.FromResult(Resp<List<TaskInfo>>.Ok(list));
    }

    public Task<string> CreateAsync(TaskType type, Func<IProgress<TaskProgress>, CancellationToken, Task> work, CancellationToken ct = default, long ownerId = 0)
        => CreateTrackedAsync(type, new TaskCreateOptions { OwnerId = ownerId },
            (ctx, token) => work(ctx, token), ct);

    /// <summary>
    /// 创建带恢复元数据的任务；指定去重键且已有同键记录时复用已有任务 id。
    /// </summary>
    public async Task<string> CreateAsync(TaskType type, TaskCreateOptions options,
        Func<ITaskContext, CancellationToken, Task> work, CancellationToken ct = default)
        => await CreateTrackedAsync(type, options, work, ct);

    private async Task<string> CreateTrackedAsync(TaskType type, TaskCreateOptions options,
        Func<ITaskContext, CancellationToken, Task> work, CancellationToken ct)
    {
        var dedupeKey = string.IsNullOrWhiteSpace(options.DedupeKey) ? null : options.DedupeKey;

        if (dedupeKey is not null && _scopes is not null)
        {
            // 去重键用于避免重启对账重复创建转移任务：查询失败时必须拒绝创建，
            // 否则无法确认是否已有任务，可能造成重复下载或重复写入。
            BackgroundTask? existing;
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                existing = await db.BackgroundTasks.AsNoTracking()
                    .FirstOrDefaultAsync(t => t.DedupeKey == dedupeKey, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"failed to verify dedupe key '{dedupeKey}'; refusing to create a duplicate task", ex);
            }
            if (existing is not null)
            {
                if (!_tasks.ContainsKey(existing.Id))
                    _tasks[existing.Id] = MaterializeExisting(existing);
                return existing.Id;
            }
        }

        var id = Interlocked.Increment(ref _seq).ToString();
        var tid = type.ToString().ToLowerInvariant() + "-" + id;
        var cts = new CancellationTokenSource();
        _cts[tid] = cts;

        var now = _time.GetUtcNow();
        var rec = new TaskRecord
        {
            Info = new TaskInfo
            {
                Id = tid,
                Type = type,
                Name = string.IsNullOrWhiteSpace(options.Name) ? type.ToString() : options.Name,
                State = TaskState.Pending,
                OwnerId = options.OwnerId,
                CreatedAt = now,
                StartTime = now,
            },
            Work = work,
            Cts = cts,
            Payload = options.Payload,
            ExternalId = options.ExternalId,
            DedupeKey = dedupeKey,
        };
        try
        {
            rec.MaintenanceLease = _maintenance?.EnterBackgroundOperation();
            _cts[tid] = cts;
            _tasks[tid] = rec;
            // 先落库再调度：任务通常在毫秒级完成，先写一条 Pending 记录能保证
            // 「创建成功但立即结束」的任务也不会漏掉；后续状态转换会覆盖这一行。
            // 带去重键的任务要求写库成功后才能继续，并发插入撞唯一索引时复用已有任务。
            await PersistAsync(rec, throwOnFailure: dedupeKey is not null);
            ScheduleRun(tid, rec);
            return tid;
        }
        catch (Exception ex)
        {
            rec.MaintenanceLease?.Dispose();
            rec.MaintenanceLease = null;
            _tasks.TryRemove(tid, out _);
            _cts.TryRemove(tid, out _);
            cts.Dispose();
            if (dedupeKey is not null && _scopes is not null)
            {
                try
                {
                    using var scope = _scopes.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                    var existing = await db.BackgroundTasks.AsNoTracking()
                        .FirstOrDefaultAsync(t => t.DedupeKey == dedupeKey, CancellationToken.None)
                        .ConfigureAwait(false);
                    if (existing is not null)
                    {
                        if (!_tasks.ContainsKey(existing.Id))
                            _tasks[existing.Id] = MaterializeExisting(existing);
                        return existing.Id;
                    }
                }
                catch (Exception lookupEx)
                {
                    _logger?.LogWarning(lookupEx, "去重键冲突后查询已有任务失败：{Key}", dedupeKey);
                }
            }
            throw new InvalidOperationException($"failed to create task with dedupe key '{dedupeKey}': {ex.Message}", ex);
        }
    }

    /// <summary>
    /// 完整数据库恢复提交后丢弃旧进程内任务记录。已结束任务的 Work 与旧 Id 不应在新库上重试，
    /// 正在运行的任务在恢复前已被维护门拒绝，因此这里只处理已结束/已取消的残留记录。
    /// </summary>
    public async Task ReloadAfterRestoreAsync()
    {
        // 调用方仍持有恢复独占许可，因此这里不会与新的任务创建/释放竞争。
        foreach (var rec in _tasks.Values)
        {
            CancelRecoveryTimer(rec);
            rec.Removed = true;
            rec.MaintenanceLease?.Dispose();
            rec.MaintenanceLease = null;
        }
        foreach (var cts in _cts.Values) cts.Dispose();
        _tasks.Clear();
        _cts.Clear();
        if (_scopes is null) return;
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var rows = await db.BackgroundTasks.AsNoTracking().ToListAsync();
        var maxSeq = 0;
        foreach (var row in rows)
        {
            var dash = row.Id.LastIndexOf('-');
            if (dash >= 0 && int.TryParse(row.Id[(dash + 1)..], out var n) && n > maxSeq)
                maxSeq = n;
            _tasks[row.Id] = new TaskRecord
            {
                Info = MapToInfo(row),
                Payload = row.Payload,
                ExternalId = row.ExternalId,
                DedupeKey = row.DedupeKey,
                Checkpoint = row.Checkpoint,
            };
        }
        if (maxSeq > Volatile.Read(ref _seq)) _seq = maxSeq;
    }

    /// <summary>查询任务创建者；任务不存在返回 null。</summary>
    public long? OwnerOf(string tid)
        => _tasks.TryGetValue(tid, out var rec) ? rec.Info.OwnerId : null;

    /// <summary>
    /// 启动期恢复持久化任务：读回历史记录，并把未完成的任务标记为出错。
    /// </summary>
    public Task RestoreAsync(CancellationToken ct = default)
    {
        lock (_restoreGate)
            return _restore ??= RestoreCoreAsync(ct);
    }

    /// <summary>
    /// 把任务体丢到线程池执行。
    /// <para>
    /// 不能直接 <c>_ = RunAsync(...)</c>：复制/移动的任务体是同步 IO（<c>File.Copy</c>），
    /// 在第一个真正的 await 之前整段都在调用线程上跑完 —— 于是 <see cref="CreateAsync"/>
    /// 会一直阻塞到复制结束，批量复制的 6 个任务被顺序串起来，并发上限根本没机会生效，
    /// 同时把 <c>fs/copy</c> 的 HTTP 请求也一起卡住。换成线程池调度后：
    /// 创建立即返回、并发闸门真正生效、请求线程不被后台 IO 占用。
    /// </para>
    /// </summary>
    private void ScheduleRun(string tid, TaskRecord rec)
        => _ = Task.Run(() => RunAsync(tid, rec));

    /// <summary>
    /// 执行任务工作负载并更新状态：成功 /（取消时）已取消 /（异常时）出错，结束后记录结束时间。
    /// <para>
    /// 先按任务类型申请并发名额，期间状态停在 <see cref="TaskState.Pending"/>；
    /// 拿到名额才开始跑并把状态切成 <see cref="TaskState.Running"/>。名额在 finally 归还，
    /// 无论成功、失败还是取消都不会泄漏（漏一个名额该类型就永久少一条执行通道）。
    /// </para>
    /// </summary>
    private async Task RunAsync(string tid, TaskRecord rec)
    {
        var progress = new SynchronousProgress<TaskProgress>(p =>
        {
            rec.Info.Progress = p.Current;
            rec.Info.Total = p.Total;
            if (rec.Info.State == TaskState.Pending) rec.Info.State = TaskState.Running;
            PersistProgressThrottled(rec);
        });

        var token = rec.Cts?.Token ?? CancellationToken.None;
        ConcurrencyGate.Lease? lease = null;
        try
        {
            lease = await GateFor(rec.Info.Type).AcquireAsync(token).ConfigureAwait(false);
            rec.Info.State = TaskState.Running;
            rec.Info.StartTime = _time.GetUtcNow();
            await PersistAsync(rec);
            var ctx = new TaskContext(this, rec, progress);
            await rec.Work!(ctx, token);
            rec.Info.State = TaskState.Succeeded;
            rec.Info.Progress = rec.Info.Total > 0 ? rec.Info.Total : rec.Info.Progress;
        }
        catch (OperationCanceledException)
        {
            // 包含「排队等名额时被取消」：此时任务从未真正开始，直接记为已取消。
            rec.Info.State = TaskState.Canceled;
        }
        catch (Exception ex)
        {
            rec.Info.State = TaskState.Errored;
            rec.Info.Error = ex.Message;
        }
        finally
        {
            lease?.Dispose();
            rec.Info.EndTime = _time.GetUtcNow();
            rec.Info.CompletedAt = rec.Info.EndTime;
            _cts.TryRemove(tid, out _);
            // 已删除的任务不再回写：否则并发删除之后迟到的收尾写入会把记录插回去。
            await PersistAsync(rec);
            rec.MaintenanceLease?.Dispose();
            rec.MaintenanceLease = null;
        }
    }

    /// <summary>
    /// 进度快照按 1 秒节流落库：进度回调随分块拷贝频繁触发，逐次写库会把 IO 拖垮；
    /// 每次状态转换另有独立写入，因此丢掉中间快照不影响最终状态。
    /// </summary>
    private void PersistProgressThrottled(TaskRecord rec)
    {
        if (_scopes is null || rec.Removed) return;
        var now = _time.GetUtcNow();
        if (now - rec.LastPersistedAt < TimeSpan.FromSeconds(1)) return;
        rec.LastPersistedAt = now;
        // 回调是同步的（SynchronousProgress），这里必须等写完再返回，
        // 否则同一任务的多次写会乱序 —— 旧快照可能后到并覆盖新状态。
        PersistAsync(rec).GetAwaiter().GetResult();
    }

    /// <summary>
    /// 写（或删除）一条持久化任务记录。持久化失败只记录日志：任务本身仍在内存中正常运行，
    /// 不能因为库写不进去就让一个已经开始的复制/解压任务失败。
    /// </summary>
    private async Task PersistAsync(TaskRecord rec, bool remove = false, bool throwOnFailure = false)
    {
        if (_scopes is null) return;
        // 同一记录的「删除」与「收尾回写」必须串行：否则删除的 SaveChanges 与
        // 运行收尾的 SaveChanges 交错时，迟到的回写会把已删的行重新插回库里。
        await rec.PersistGate.WaitAsync().ConfigureAwait(false);
        try
        {
        if (remove) rec.Removed = true;
        else if (rec.Removed) return;
        // 每次状态写入顺带重置进度节流基线：刚写过的状态不需要进度回调再补写一次。
        if (!remove) rec.LastPersistedAt = _time.GetUtcNow();

        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var row = await db.BackgroundTasks.FirstOrDefaultAsync(t => t.Id == rec.Info.Id).ConfigureAwait(false);
            // 查询期间任务可能刚被删除：此时不能再写回，否则会把已删的行重新插回库里。
            if (rec.Removed && !remove) return;
            if (remove)
            {
                var oldItems = await db.TaskItems.Where(i => i.TaskId == rec.Info.Id).ToListAsync().ConfigureAwait(false);
                if (oldItems.Count > 0) db.TaskItems.RemoveRange(oldItems);
                if (row is not null) db.BackgroundTasks.Remove(row);
                if (row is not null || oldItems.Count > 0)
                    await db.SaveChangesAsync().ConfigureAwait(false);
                return;
            }

            if (row is null)
            {
                row = new BackgroundTask { Id = rec.Info.Id };
                db.BackgroundTasks.Add(row);
            }

            row.Type = rec.Info.Type;
            row.Name = rec.Info.Name;
            row.State = rec.Info.State;
            row.Progress = rec.Info.Progress;
            row.Total = rec.Info.Total;
            row.CreatedAt = rec.Info.CreatedAt;
            row.StartTime = rec.Info.StartTime;
            row.EndTime = rec.Info.EndTime;
            row.Error = rec.Info.Error;
            row.Creator = rec.Info.Creator;
            row.OwnerId = rec.Info.OwnerId;
            row.Payload = rec.Payload;
            row.ExternalId = rec.ExternalId;
            row.DedupeKey = rec.DedupeKey;
            row.Checkpoint = rec.Checkpoint;
            row.RecoveryState = rec.Info.Recovery;
            row.RecoveryMessage = rec.Info.RecoveryMessage;
            await db.SaveChangesAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "任务 {Tid} 持久化失败", rec.Info.Id);
            if (throwOnFailure)
                throw new InvalidOperationException($"failed to persist task {rec.Info.Id}: {ex.Message}", ex);
        }
        }
        finally
        {
            rec.PersistGate.Release();
        }
    }

    private async Task RestoreCoreAsync(CancellationToken ct)
    {
        if (_scopes is null) return;
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var rows = await db.BackgroundTasks.ToListAsync(ct).ConfigureAwait(false);
            if (rows.Count == 0) return;

            List<ITaskRecoveryHandler> handlers;
            try
            {
                handlers = scope.ServiceProvider.GetServices<ITaskRecoveryHandler>().ToList();
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Task recovery handlers unavailable, treating interrupted tasks as unrecoverable");
                handlers = [];
            }

            var now = _time.GetUtcNow();
            var maxSeq = 0;
            var changed = 0;
            var interrupted = 0;
            var queued = 0;
            var unrecoverable = 0;
            var pending = new List<(TaskRecord Rec, IReadOnlyList<ITaskRecoveryHandler> Handlers)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var row in rows)
            {
                if (!seen.Add(row.Id)) continue;
                var dash = row.Id.LastIndexOf('-');
                if (dash >= 0 && int.TryParse(row.Id[(dash + 1)..], out var n) && n > maxSeq)
                    maxSeq = n;

                var loadRec = new TaskRecord
                {
                    Info = MapToInfo(row),
                    Payload = row.Payload,
                    ExternalId = row.ExternalId,
                    DedupeKey = row.DedupeKey,
                    Checkpoint = row.Checkpoint,
                    RecoveryAttempts = 0,
                };

                if (row.RecoveryState == TaskRecoveryState.NeedsConfirmation)
                {
                    _tasks[row.Id] = loadRec;
                    continue;
                }

                if (IsFinished(row.State) && row.RecoveryState != TaskRecoveryState.RetryLater
                    && row.RecoveryState != TaskRecoveryState.Reconciling)
                {
                    _tasks[row.Id] = loadRec;
                    continue;
                }

                interrupted++;
                var handler = handlers.FirstOrDefault(h => h.CanHandle(row.Type));
                if (string.IsNullOrEmpty(row.Payload) || handler is null)
                {
                    row.State = TaskState.Errored;
                    row.Error = RestartErrorMessage + "; please re-initiate the operation";
                    row.RecoveryState = TaskRecoveryState.Unrecoverable;
                    row.RecoveryMessage = row.Error;
                    row.EndTime = now;
                    loadRec.Info.State = row.State;
                    loadRec.Info.Error = row.Error;
                    loadRec.Info.Recovery = row.RecoveryState;
                    loadRec.Info.RecoveryMessage = row.RecoveryMessage;
                    loadRec.Info.EndTime = row.EndTime;
                    loadRec.Info.CompletedAt = row.EndTime;
                    _tasks[row.Id] = loadRec;
                    unrecoverable++;
                    changed++;
                    continue;
                }

                // 参数快照与处理器都具备：先标记「正在对账」，把真实核对放到后台，
                // 避免远程存储/下载器不可达拖慢整个服务启动。
                row.State = TaskState.Pending;
                row.Error = null;
                row.RecoveryState = TaskRecoveryState.Reconciling;
                row.RecoveryMessage = "reconciling task state after server restart";
                row.EndTime = null;
                loadRec.Info.State = row.State;
                loadRec.Info.Error = null;
                loadRec.Info.Recovery = row.RecoveryState;
                loadRec.Info.RecoveryMessage = row.RecoveryMessage;
                loadRec.Info.EndTime = null;
                loadRec.Info.CompletedAt = null;
                _tasks[row.Id] = loadRec;
                pending.Add((loadRec, handlers));
                queued++;
                changed++;
            }

            if (changed > 0)
                await db.SaveChangesAsync(ct).ConfigureAwait(false);

            if (maxSeq > _seq) _seq = maxSeq;

            foreach (var (rec, handlerList) in pending)
                ScheduleBackgroundRecovery(rec, handlerList);

            _logger?.LogInformation(
                "Restored {Count} task rows: {Interrupted} interrupted ({Queued} queued for reconciliation, {Unrecoverable} unrecoverable)",
                rows.Count, interrupted, queued, unrecoverable);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "恢复持久化任务失败");
        }
    }

    /// <summary>
    /// 后台执行启动对账；<see cref="WaitForRecoveryAsync"/> 可等待这些任务全部结束。
    /// </summary>
    private void ScheduleBackgroundRecovery(TaskRecord rec, IReadOnlyList<ITaskRecoveryHandler> handlers)
    {
        Interlocked.Increment(ref _recoveryInFlight);
        _ = Task.Run(async () =>
        {
            try
            {
                await ReconcileOnceAsync(rec, handlers, manual: false, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "后台对账任务 {Tid} 失败", rec.Info.Id);
            }
            finally
            {
                Interlocked.Decrement(ref _recoveryInFlight);
            }
        });
    }

    /// <summary>等待启动期后台对账全部完成（测试与优雅启动用）。</summary>
    public async Task WaitForRecoveryAsync(CancellationToken ct = default)
    {
        while (Volatile.Read(ref _recoveryInFlight) > 0
               || _tasks.Values.Any(r => r.Info.Recovery == TaskRecoveryState.Reconciling))
            await Task.Delay(10, ct).ConfigureAwait(false);
    }

    private async Task ReconcileOnceAsync(
        TaskRecord rec, IReadOnlyList<ITaskRecoveryHandler> handlers, bool manual, CancellationToken ct)
    {
        await rec.RecoveryGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (rec.Removed || !_tasks.ContainsKey(rec.Info.Id)) return;
            if (!manual && rec.Info.Recovery != TaskRecoveryState.Reconciling
                && rec.Info.Recovery != TaskRecoveryState.RetryLater) return;
            if (rec.Info.State is TaskState.Running or TaskState.Canceling or TaskState.Succeeded
                || manual && rec.Info.State == TaskState.Pending) return;
            CancelRecoveryTimer(rec);
            var outcome = await InvokeHandlerAsync(rec, handlers, ct).ConfigureAwait(false);
            await ApplyOutcomeAsync(rec, outcome, manual, ct).ConfigureAwait(false);
        }
        finally
        {
            rec.RecoveryGate.Release();
        }
    }

    private async Task<TaskRecoveryOutcome> InvokeHandlerAsync(
        TaskRecord rec, IReadOnlyList<ITaskRecoveryHandler> handlers, CancellationToken ct)
    {
        var handler = handlers.FirstOrDefault(h => h.CanHandle(rec.Info.Type));
        if (handler is null)
            return TaskRecoveryOutcome.Unrecoverable(
                "no recovery handler is available for this task type; please re-initiate the operation");
        if (string.IsNullOrEmpty(rec.Payload))
            return TaskRecoveryOutcome.Unrecoverable(
                "task parameters are unavailable (legacy record); please re-initiate the operation");
        try
        {
            var items = await LoadItemsAsync(rec.Info.Id, ct).ConfigureAwait(false);
            return await handler.ReconcileAsync(new TaskRecoveryContext
            {
                TaskId = rec.Info.Id,
                Type = rec.Info.Type,
                Name = rec.Info.Name,
                Payload = rec.Payload,
                ExternalId = rec.ExternalId,
                OwnerId = rec.Info.OwnerId,
                LastState = rec.Info.State,
                Checkpoint = rec.Checkpoint,
                RecoveryState = rec.Info.Recovery,
                Items = items,
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "对账任务 {Tid} 时处理器抛出异常", rec.Info.Id);
            return TaskRecoveryOutcome.Unrecoverable(
                $"restart reconciliation failed: {ex.Message}; please re-initiate the operation");
        }
    }

    private IReadOnlyList<ITaskRecoveryHandler> ResolveHandlers()
    {
        if (_scopes is null) return [];
        try
        {
            using var scope = _scopes.CreateScope();
            return scope.ServiceProvider.GetServices<ITaskRecoveryHandler>().ToList();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "恢复处理器不可用");
            return [];
        }
    }

    private async Task<IReadOnlyList<TaskItem>> LoadItemsAsync(string tid, CancellationToken ct)
    {
        if (_scopes is null) return [];
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        return await db.TaskItems.AsNoTracking().Where(i => i.TaskId == tid)
            .OrderBy(i => i.RelativePath).ToListAsync(ct).ConfigureAwait(false);
    }

    private async Task ApplyOutcomeAsync(
        TaskRecord rec, TaskRecoveryOutcome outcome, bool manual, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        switch (outcome.Action)
        {
            case TaskRecoveryAction.Completed:
                rec.Info.State = TaskState.Succeeded;
                rec.Info.Error = null;
                rec.Info.Recovery = TaskRecoveryState.Reconciled;
                rec.Info.RecoveryMessage = outcome.Message
                    ?? (manual ? "re-checked: operation already complete" : "operation already complete after restart");
                rec.Info.EndTime = now;
                rec.Info.CompletedAt = now;
                if (rec.Info.Total > 0) rec.Info.Progress = rec.Info.Total;
                rec.RecoveryWork = null;
                rec.DeleteSourceWork = null;
                rec.RecoveryAttempts = 0;
                await PersistAsync(rec).ConfigureAwait(false);
                break;

            case TaskRecoveryAction.Retry when outcome.Work is not null:
                rec.Work = outcome.Work;
                rec.RecoveryWork = null;
                rec.DeleteSourceWork = null;
                rec.Info.State = TaskState.Pending;
                rec.Info.Error = null;
                rec.Info.Recovery = TaskRecoveryState.Reconciled;
                rec.Info.RecoveryMessage = outcome.Message
                    ?? (manual ? "re-checked: resuming operation" : "restart reconciliation: resuming operation");
                rec.Info.Progress = 0;
                rec.Info.EndTime = null;
                rec.Info.CompletedAt = null;
                rec.RecoveryAttempts = 0;
                rec.MaintenanceLease ??= _maintenance?.EnterBackgroundOperation();
                rec.Cts?.Dispose();
                rec.Cts = new CancellationTokenSource();
                _cts[rec.Info.Id] = rec.Cts;
                try
                {
                    await PersistAsync(rec, throwOnFailure: true).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    rec.Info.State = TaskState.Errored;
                    rec.Info.Error = "recovery aborted: " + ex.Message;
                    rec.Info.Recovery = TaskRecoveryState.Unrecoverable;
                    rec.Info.RecoveryMessage = rec.Info.Error;
                    rec.Info.EndTime = now;
                    rec.Info.CompletedAt = now;
                    rec.DeleteSourceWork = null;
                    rec.RecoveryWork = null;
                    await PersistAsync(rec).ConfigureAwait(false);
                    break;
                }
                ScheduleRun(rec.Info.Id, rec);
                break;

            case TaskRecoveryAction.NeedsConfirmation:
            {
                var msg = outcome.Message ?? "task state is ambiguous after server restart; please confirm";
                rec.Info.State = TaskState.Errored;
                rec.Info.Error = msg;
                rec.Info.Recovery = TaskRecoveryState.NeedsConfirmation;
                rec.Info.RecoveryMessage = msg;
                rec.Info.EndTime = now;
                rec.Info.CompletedAt = now;
                rec.RecoveryWork = outcome.RetryWork;
                rec.DeleteSourceWork = outcome.DeleteSourceWork;
                rec.RecoveryAttempts = 0;
                await PersistAsync(rec).ConfigureAwait(false);
                break;
            }

            case TaskRecoveryAction.RetryLater:
            {
                var delays = _recoveryOptions.RetryDelays;
                var reason = outcome.Message ?? "external service temporarily unavailable";
                if (rec.RecoveryAttempts < delays.Count)
                {
                    var delay = delays[rec.RecoveryAttempts];
                    rec.RecoveryAttempts++;
                    var waitMsg = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                        $"{reason} (retry {rec.RecoveryAttempts}/{delays.Count} in {delay.TotalSeconds:0}s)");
                    rec.Info.State = TaskState.Errored;
                    rec.Info.Error = waitMsg;
                    rec.Info.Recovery = TaskRecoveryState.RetryLater;
                    rec.Info.RecoveryMessage = waitMsg;
                    rec.Info.EndTime = now;
                    rec.Info.CompletedAt = now;
                    await PersistAsync(rec).ConfigureAwait(false);
                    ScheduleRecoveryTimer(rec, delay);
                    break;
                }
                var finalMsg = reason + "; retries exhausted, please confirm or re-check";
                rec.Info.State = TaskState.Errored;
                rec.Info.Error = finalMsg;
                rec.Info.Recovery = TaskRecoveryState.NeedsConfirmation;
                rec.Info.RecoveryMessage = finalMsg;
                rec.Info.EndTime = now;
                rec.Info.CompletedAt = now;
                rec.Info.Progress = rec.Info.Progress;
                rec.RecoveryWork = null;
                rec.DeleteSourceWork = null;
                rec.RecoveryAttempts = 0;
                await PersistAsync(rec).ConfigureAwait(false);
                break;
            }

            default:
            {
                var msg = outcome.Message ?? "restart recovery failed; please re-initiate the operation";
                rec.Info.State = TaskState.Errored;
                rec.Info.Error = msg;
                rec.Info.Recovery = TaskRecoveryState.Unrecoverable;
                rec.Info.RecoveryMessage = msg;
                rec.Info.EndTime = now;
                rec.Info.CompletedAt = now;
                rec.RecoveryWork = null;
                rec.DeleteSourceWork = null;
                await PersistAsync(rec).ConfigureAwait(false);
                break;
            }
        }
    }

    private void ScheduleRecoveryTimer(TaskRecord rec, TimeSpan delay)
    {
        CancelRecoveryTimer(rec);
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref rec.RecoveryTimer, cts)?.Dispose();
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, cts.Token).ConfigureAwait(false);
                if (cts.IsCancellationRequested || rec.Removed) return;
                await ReconcileOnceAsync(rec, ResolveHandlers(), manual: false, CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "延迟对账任务 {Tid} 失败", rec.Info.Id);
            }
            finally
            {
                if (ReferenceEquals(Interlocked.CompareExchange(ref rec.RecoveryTimer, null, cts), cts))
                    cts.Dispose();
            }
        });
    }

    private static void CancelRecoveryTimer(TaskRecord rec)
    {
        var cts = Interlocked.Exchange(ref rec.RecoveryTimer, null);
        if (cts is null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        cts.Dispose();
    }

    private async Task<TaskRecoveryOutcome?> TryRebuildRecoveryWorkAsync(TaskRecord rec, CancellationToken ct)
    {
        var handlers = ResolveHandlers();
        if (handlers.Count == 0) return null;
        try
        {
            return await InvokeHandlerAsync(rec, handlers, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "重建任务 {Tid} 恢复工作负载失败", rec.Info.Id);
            return null;
        }
    }

    /// <summary>去重命中的历史行 → 内存记录（保留载荷 / 外部 ID / 检查点，保证后续对账可用）。</summary>
    private static TaskRecord MaterializeExisting(BackgroundTask row) => new()
    {
        Info = MapToInfo(row),
        Payload = row.Payload,
        ExternalId = row.ExternalId,
        DedupeKey = row.DedupeKey,
        Checkpoint = row.Checkpoint,
    };

    /// <summary>持久化行 → 任务信息。</summary>
    private static TaskInfo MapToInfo(BackgroundTask row) => new()
    {
        Id = row.Id,
        Type = row.Type,
        Name = row.Name,
        State = row.State,
        Progress = row.Progress,
        Total = row.Total,
        StartTime = row.StartTime,
        EndTime = row.EndTime,
        Error = row.Error,
        Creator = row.Creator,
        OwnerId = row.OwnerId,
        CreatedAt = row.CreatedAt,
        CompletedAt = row.EndTime,
        Recovery = row.RecoveryState,
        RecoveryMessage = row.RecoveryMessage,
    };

    /// <summary>
    /// 取某任务类型的并发闸门，并按最新设置同步上限。
    /// 上限没变时只做一次无锁读取（<see cref="ConcurrencyGate.Limit"/>），不产生锁竞争。
    /// </summary>
    private ConcurrencyGate GateFor(TaskType type)
    {
        var gate = _gates.GetOrAdd(type, static _ => new ConcurrencyGate(0));
        if (_concurrency is null) return gate;

        var target = Math.Max(0, _concurrency.Current.LimitOf(type));
        if (gate.Limit != target) gate.SetLimit(target);
        return gate;
    }

    /// <summary>判断任务状态是否为已结束。</summary>
    private static bool IsFinished(TaskState s)
        => s == TaskState.Succeeded || s == TaskState.Errored || s == TaskState.Canceled;

    /// <summary>取消并释放任务的取消令牌源。</summary>
    private Task CancelInternalAsync(string tid)
    {
        if (_cts.TryRemove(tid, out var cts))
        {
            cts.Cancel();
            cts.Dispose();
        }
        return Task.CompletedTask;
    }

    /// <summary>内部任务记录：任务信息 + 工作负载 + 取消令牌源。</summary>
    private sealed class TaskRecord
    {
        public required TaskInfo Info { get; init; }
        /// <summary>工作负载；从持久化恢复的历史任务为 null（无法续跑/重试）。</summary>
        public Func<ITaskContext, CancellationToken, Task>? Work { get; set; }
        /// <summary>待确认任务在用户确认重试时使用的工作负载。</summary>
        public Func<ITaskContext, CancellationToken, Task>? RecoveryWork { get; set; }
        /// <summary>待确认移动任务在用户确认删除源文件时使用的工作负载。</summary>
        public Func<ITaskContext, CancellationToken, Task>? DeleteSourceWork { get; set; }
        /// <summary>重启对账用的串行门，避免后台对账与人工确认/重查并发修改同一记录。</summary>
        public SemaphoreSlim RecoveryGate { get; } = new(1, 1);
        /// <summary>持久化串行门：避免删除与运行收尾回写交错把已删行重新插回库。</summary>
        public SemaphoreSlim PersistGate { get; } = new(1, 1);
        /// <summary>本轮重启对账已延迟重试次数。</summary>
        public int RecoveryAttempts { get; set; }
        /// <summary>延迟重新对账定时器（原子交换，见 <see cref="CancelRecoveryTimer"/>）。</summary>
        public CancellationTokenSource? RecoveryTimer;
        public string? Checkpoint { get; set; }
        public string? Payload { get; set; }
        public string? ExternalId { get; set; }
        public string? DedupeKey { get; set; }
        public CancellationTokenSource? Cts { get; set; }
        /// <summary>下一次允许写进度快照的时间（1 秒节流）。</summary>
        public DateTimeOffset LastPersistedAt { get; set; }
        /// <summary>已被删除：迟到的状态写入不得把该行重新插回库里。</summary>
        public volatile bool Removed;
        public IDisposable? MaintenanceLease;
    }

    /// <summary>
    /// 同步进度上报器：<see cref="IProgress{T}.Report"/> 返回时回调必已执行完毕。
    /// </summary>
    /// <remarks>
    /// 此处不能使用 <see cref="Progress{T}"/>。它在构造时捕获 <c>SynchronizationContext</c>，
    /// 服务端/测试场景没有该上下文，于是退回线程池投递，使 <c>Report</c> 变成即发即忘：
    /// 任务体已返回而回调尚未执行，<see cref="RunAsync"/> 收尾时读到的 <c>Total</c> 仍为 0，
    /// 成功任务的进度被记为 0。该竞态在 CPU 较少的 CI runner 上稳定复现
    /// （见测试 <c>CreateAsync_Returns_TaskId_And_Runs_To_Completion</c>）。
    /// </remarks>
    private sealed class SynchronousProgress<T> : IProgress<T>
    {
        private readonly Action<T> _handler;

        public SynchronousProgress(Action<T> handler) => _handler = handler;

        public void Report(T value) => _handler(value);
    }

    private sealed class TaskContext : ITaskContext
    {
        private readonly TaskService _svc;
        private readonly TaskRecord _rec;
        private readonly IProgress<TaskProgress> _progress;

        public TaskContext(TaskService svc, TaskRecord rec, IProgress<TaskProgress> progress)
        {
            _svc = svc;
            _rec = rec;
            _progress = progress;
        }

        public string Id => _rec.Info.Id;
        public TaskType Type => _rec.Info.Type;
        public void Report(TaskProgress value) => _progress.Report(value);

        public Task CheckpointAsync(
            string? externalId = null, string? payload = null, string? checkpoint = null,
            TaskRecoveryState? recovery = null, string? recoveryMessage = null)
        {
            var oldExt = _rec.ExternalId;
            var oldPayload = _rec.Payload;
            var oldCheckpoint = _rec.Checkpoint;
            var oldRecovery = _rec.Info.Recovery;
            var oldMessage = _rec.Info.RecoveryMessage;

            if (externalId is not null) _rec.ExternalId = externalId;
            if (payload is not null) _rec.Payload = payload;
            if (checkpoint is not null) _rec.Checkpoint = checkpoint;
            if (recovery.HasValue) _rec.Info.Recovery = recovery.Value;
            if (recoveryMessage is not null) _rec.Info.RecoveryMessage = recoveryMessage;

            return SaveOrRollbackAsync(oldExt, oldPayload, oldCheckpoint, oldRecovery, oldMessage);
        }

        private async Task SaveOrRollbackAsync(
            string? externalId, string? payload, string? checkpoint,
            TaskRecoveryState recovery, string? recoveryMessage)
        {
            try
            {
                await _svc.PersistAsync(_rec, throwOnFailure: true).ConfigureAwait(false);
            }
            catch
            {
                _rec.ExternalId = externalId;
                _rec.Payload = payload;
                _rec.Checkpoint = checkpoint;
                _rec.Info.Recovery = recovery;
                _rec.Info.RecoveryMessage = recoveryMessage;
                throw;
            }
        }

        public async Task RecordItemAsync(
            string relativePath, string stage, long sourceSize, long? destinationSize = null,
            string? error = null, CancellationToken ct = default)
        {
            if (_svc._scopes is null) return;
            if (_rec.Removed)
                throw new InvalidOperationException("task was deleted; cannot persist item checkpoint");
            try
            {
                using var scope = _svc._scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var row = await db.TaskItems
                    .FirstOrDefaultAsync(i => i.TaskId == _rec.Info.Id && i.RelativePath == relativePath, ct)
                    .ConfigureAwait(false);
                if (row is null)
                {
                    row = new TaskItem { TaskId = _rec.Info.Id, RelativePath = relativePath };
                    db.TaskItems.Add(row);
                }
                row.Stage = stage;
                row.SourceSize = sourceSize;
                if (destinationSize.HasValue) row.DestinationSize = destinationSize.Value;
                row.Error = error;
                row.UpdatedAt = _svc._time.GetUtcNow();
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"failed to persist item checkpoint '{relativePath}': {ex.Message}", ex);
            }
        }

        public Task<IReadOnlyList<TaskItem>> GetItemsAsync(CancellationToken ct = default)
            => _svc.LoadItemsAsync(_rec.Info.Id, ct);
    }
}
