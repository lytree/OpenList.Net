using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OpenList.Core.Configuration;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;

namespace OpenList.Infrastructure.Backup;

/// <summary>
/// 定时备份计划、执行记录、保留策略与异地副本重传。
/// <para>
/// 调度由 <c>BackupScheduleHostedService</c> 每分钟调用 <see cref="RunDueAsync"/>；
/// 同一计划同一调度时间窗由唯一索引保证最多执行一次，错过的多个时间窗只补最近一次。
/// 恢复维护期间（<see cref="BackupMaintenanceGate"/> 持有恢复锁）调度暂停且不消耗时间窗。
/// </para>
/// </summary>
public sealed class BackupScheduleService
{
    private readonly OpenListDbContext _db;
    private readonly BackupMaintenanceGate _maintenance;
    private readonly FullBackupService _backup;
    private readonly BackupScheduleCoordinator _coordinator;
    private readonly BackupSecretProtector _protector;
    private readonly TimeProvider _time;
    private readonly ILogger<BackupScheduleService>? _logger;

    public BackupScheduleService(
        OpenListDbContext db,
        DatabaseConfig config,
        BackupMaintenanceGate maintenance,
        FullBackupService backup,
        BackupScheduleCoordinator coordinator,
        TimeProvider? time = null,
        ILogger<BackupScheduleService>? logger = null)
    {
        _db = db;
        _maintenance = maintenance;
        _backup = backup;
        _coordinator = coordinator;
        _protector = new BackupSecretProtector(BackupSecretProtector.DefaultKeyFile(config));
        _time = time ?? TimeProvider.System;
        _logger = logger;
    }

    /// <summary>列出全部计划，附带下次运行时间、最近成功时间、最近执行结果与凭据可用性。</summary>
    public async Task<IReadOnlyList<BackupPlanView>> ListPlansAsync(CancellationToken ct = default)
    {
        var plans = await _db.BackupPlans.AsNoTracking().OrderBy(p => p.Id).ToListAsync(ct);
        var views = new List<BackupPlanView>(plans.Count);
        foreach (var plan in plans)
            views.Add(await ToPlanViewAsync(plan, ct));
        return views;
    }

    /// <summary>创建（<paramref name="id"/> 为 null）或更新备份计划。</summary>
    public async Task<BackupPlanView> SavePlanAsync(long? id, BackupPlanRequest request, CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        var name = (request.Name ?? string.Empty).Trim();
        if (name.Length == 0) throw new BackupException("Plan name is required.");
        if (name.Length > 100) throw new BackupException("Plan name must be 100 characters or fewer.");

        var tzId = string.IsNullOrWhiteSpace(request.TimeZone) ? "UTC" : request.TimeZone.Trim();
        if (!TryResolveTimeZone(tzId, out _, out var tzError))
            throw new BackupException(tzError);
        if (!TryParseTimeOfDay(request.TimeOfDay, out var timeOfDay))
            throw new BackupException("Run time must be a valid local time in HH:mm format.");
        if (request.Retention is < 1 or > 100)
            throw new BackupException("Retention must be between 1 and 100 backups.");

        var directory = NormalizeDirectory(request.Directory, "Backup directory");
        var offsiteDirectory = string.IsNullOrWhiteSpace(request.OffsiteDirectory)
            ? null
            : NormalizeDirectory(request.OffsiteDirectory, "Offsite directory");
        if (offsiteDirectory is not null && string.Equals(offsiteDirectory, directory, StringComparison.OrdinalIgnoreCase))
            throw new BackupException("Offsite directory must be different from the local backup directory.");
        var offsiteRetention = request.OffsiteRetention;
        if (offsiteDirectory is not null && offsiteRetention is < 1 or > 100)
            throw new BackupException("Offsite retention must be between 1 and 100 backups.");
        if (offsiteDirectory is null) offsiteRetention = 7;

        BackupPlan plan;
        if (id is long existingId)
        {
            plan = await _db.BackupPlans.FirstOrDefaultAsync(p => p.Id == existingId, ct)
                   ?? throw new BackupException("Backup plan not found.", 404);
        }
        else
        {
            plan = new BackupPlan { CreatedAt = now };
            _db.BackupPlans.Add(plan);
        }

        var password = request.Password ?? string.Empty;
        string? secret;
        if (request.Encrypt)
        {
            if (password.Length > 0)
            {
                secret = _protector.Seal(password);
            }
            else
            {
                // 更新时留空沿用旧密码；新建或旧记录没有密码时拒绝保存，避免出现无法执行的加密计划。
                secret = plan.Secret;
                if (string.IsNullOrWhiteSpace(secret))
                    throw new BackupException("A backup password is required when encryption is enabled.");
                if (!_protector.TryUnseal(secret, out _))
                    throw new BackupException("The stored backup password cannot be decrypted with the current key file. Re-enter the password.");
            }
        }
        else
        {
            secret = null;
        }

        plan.Name = name;
        plan.Enabled = request.Enabled;
        plan.TimeZone = tzId;
        plan.TimeOfDay = $"{timeOfDay.Hours:00}:{timeOfDay.Minutes:00}";
        plan.Retention = request.Retention;
        plan.Directory = directory;
        plan.Encrypt = request.Encrypt;
        plan.Secret = secret;
        plan.OffsiteDirectory = offsiteDirectory;
        plan.OffsiteRetention = offsiteRetention;
        plan.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);
        return await ToPlanViewAsync(plan, ct);
    }

    /// <summary>删除计划及其执行记录；不删除磁盘上已经生成的备份文件。</summary>
    public async Task DeletePlanAsync(long id, CancellationToken ct = default)
    {
        var plan = await _db.BackupPlans.FirstOrDefaultAsync(p => p.Id == id, ct)
                   ?? throw new BackupException("Backup plan not found.", 404);
        if (await _db.BackupRuns.AnyAsync(r => r.PlanId == id && r.State == "running", ct))
            throw new BackupException("A backup run is in progress for this plan; wait for it to finish before deleting.", 409);
        _db.BackupPlans.Remove(plan);
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>列出执行记录（最新在前）。</summary>
    public async Task<IReadOnlyList<BackupRunView>> ListRunsAsync(long? planId, int limit, CancellationToken ct = default)
    {
        limit = limit <= 0 ? 50 : Math.Min(limit, 200);
        var query = _db.BackupRuns.AsNoTracking().Where(r => true);
        if (planId is long pid) query = query.Where(r => r.PlanId == pid);
        var runs = await query.OrderByDescending(r => r.Id).Take(limit).ToListAsync(ct);
        var plans = await _db.BackupPlans.AsNoTracking().ToDictionaryAsync(p => p.Id, ct);
        return runs.Select(r => ToRunView(r, plans.GetValueOrDefault(r.PlanId))).ToList();
    }

    /// <summary>立即手动执行一次计划（同一计划正在执行时返回 409）。</summary>
    public async Task<BackupRunView> RunNowAsync(long planId, CancellationToken ct = default)
    {
        await _coordinator.Gate.WaitAsync(ct);
        try
        {
            var plan = await _db.BackupPlans.FirstOrDefaultAsync(p => p.Id == planId, ct)
                       ?? throw new BackupException("Backup plan not found.", 404);
            if (await _db.BackupRuns.AnyAsync(r => r.PlanId == plan.Id && r.State == "running", ct))
                throw new BackupException("A backup run is already in progress for this plan.", 409);
            var run = await ExecutePlanAsync(plan, "manual", null, ct)
                      ?? throw new BackupException("Backup run could not be started.", 409);
            return ToRunView(run, plan);
        }
        finally
        {
            _coordinator.Gate.Release();
        }
    }

    /// <summary>调度轮询：为每个启用的计划检查最近一个应执行的时间窗，最多补一次。</summary>
    public async Task<IReadOnlyList<BackupRunView>> RunDueAsync(CancellationToken ct = default)
    {
        await _coordinator.Gate.WaitAsync(ct);
        try
        {
            // 恢复维护期间暂停：不创建执行记录，也不消耗时间窗，维护结束后同一时间窗仍可执行。
            if (_maintenance.IsRestoring) return [];
            using var lease = _maintenance.TryEnterBackgroundOperation();
            if (lease is null) return [];

            var now = _time.GetUtcNow();
            var plans = await _db.BackupPlans.Where(p => p.Enabled).OrderBy(p => p.Id).ToListAsync(ct);
            var created = new List<BackupRunView>();
            foreach (var plan in plans)
            {
                ct.ThrowIfCancellationRequested();
                var slot = LatestSlotUtc(plan, now);
                if (slot is null) continue;
                // 新建或刚修改的计划不补执行启用之前的时间窗；服务停机错过的时间窗仍补最近一次。
                if (slot < plan.UpdatedAt) continue;
                if (await _db.BackupRuns.AnyAsync(r => r.PlanId == plan.Id && r.WindowStart == slot, ct)) continue;
                if (await _db.BackupRuns.AnyAsync(r => r.PlanId == plan.Id && r.State == "running", ct)) continue;
                try
                {
                    var run = await ExecutePlanAsync(plan, "scheduled", slot, ct);
                    if (run is not null) created.Add(ToRunView(run, plan));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "Scheduled backup failed for plan {PlanId}", plan.Id);
                }
            }
            return created;
        }
        finally
        {
            _coordinator.Gate.Release();
        }
    }

    /// <summary>
    /// 单独重传某次执行记录的异地副本。本地备份必须已校验通过且文件仍存在；
    /// 先写临时文件并校验完整性，通过后才改名并标记为可恢复。
    /// </summary>
    public async Task<BackupRunView> RetryOffsiteAsync(long runId, CancellationToken ct = default)
    {
        await _coordinator.Gate.WaitAsync(ct);
        try
        {
            var run = await _db.BackupRuns.FirstOrDefaultAsync(r => r.Id == runId, ct)
                      ?? throw new BackupException("Backup run not found.", 404);
            var plan = await _db.BackupPlans.FirstOrDefaultAsync(p => p.Id == run.PlanId, ct)
                       ?? throw new BackupException("Backup plan not found.", 404);
            if (string.IsNullOrWhiteSpace(plan.OffsiteDirectory))
                throw new BackupException("This plan has no offsite destination configured.");
            if (!run.LocalVerified || string.IsNullOrWhiteSpace(run.LocalFile) || !File.Exists(run.LocalFile))
                throw new BackupException("The local backup file is missing or was not verified; create a new backup first.");
            if (run.OffsiteState == "verified") return ToRunView(run, plan);

            string? password = null;
            if (plan.Encrypt && !_protector.TryUnseal(plan.Secret, out password))
            {
                run.OffsiteState = "failed";
                run.OffsiteError = "credential_unavailable: Backup encryption credential is unavailable. Re-enter the backup password; plaintext fallback is disabled.";
                if (run.State == "completed") run.State = "partial";
                run.ErrorCode = "credential_unavailable";
                run.Error = "Offsite copy failed: backup encryption credential is unavailable.";
                await _db.SaveChangesAsync(ct);
                return ToRunView(run, plan);
            }

            try
            {
                await CopyOffsiteAsync(plan, run, password, ct);
                run.State = "completed";
                run.ErrorCode = null;
                run.Error = null;
                await _db.SaveChangesAsync(ct);
                await PruneOffsiteAsync(plan, run.Id, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var code = ex is OffsiteFailureException offsite ? offsite.Code : "offsite_failed";
                run.OffsiteState = "failed";
                run.OffsiteError = Truncate($"{code}: {ex.Message}", 1000);
                run.State = "partial";
                run.ErrorCode = code;
                run.Error = "Offsite copy failed; retry the offsite copy from history.";
                _db.ChangeTracker.DetectChanges();
                await _db.SaveChangesAsync(CancellationToken.None);
            }
            return ToRunView(run, plan);
        }
        finally
        {
            _coordinator.Gate.Release();
        }
    }

    /// <summary>启动时整理上次进程中断留下的 <c>running</c> 记录并清理本计划创建的临时文件。</summary>
    public async Task RecoverInterruptedAsync(CancellationToken ct = default)
    {
        await _coordinator.Gate.WaitAsync(ct);
        try
        {
            var now = _time.GetUtcNow();
            var plans = await _db.BackupPlans.ToDictionaryAsync(p => p.Id, ct);
            var runs = await _db.BackupRuns.Where(r => r.State == "running").ToListAsync(ct);
            foreach (var run in runs)
            {
                plans.TryGetValue(run.PlanId, out var plan);
                if (run.LocalVerified && !string.IsNullOrWhiteSpace(run.LocalFile) && File.Exists(run.LocalFile))
                {
                    if (plan?.OffsiteDirectory is not null && run.OffsiteState is "pending" or "failed")
                    {
                        run.State = "partial";
                        run.ErrorCode = "interrupted";
                        run.Error = "Offsite copy was interrupted by a server stop. Retry the offsite copy from history.";
                        run.OffsiteState = "failed";
                        run.OffsiteError = "interrupted: Offsite copy was interrupted by a server stop. Retry the offsite copy.";
                    }
                    else
                    {
                        run.State = "completed";
                        if (run.OffsiteState == "pending") run.OffsiteState = "none";
                    }
                }
                else
                {
                    run.State = "failed";
                    run.ErrorCode = "interrupted";
                    run.Error = "Backup run was interrupted by a server stop before a verified copy was created. Check the destination directory and run again.";
                    if (run.OffsiteState == "pending")
                    {
                        run.OffsiteState = "failed";
                        run.OffsiteError = "interrupted: Offsite copy was interrupted by a server stop.";
                    }
                }
                run.CompletedAt = now;
                if (plan is not null) plan.LastRunAt = now;
            }
            await _db.SaveChangesAsync(ct);
            foreach (var plan in plans.Values) CleanupPlanTemps(plan);
        }
        finally
        {
            _coordinator.Gate.Release();
        }
    }

    // ---------------------------------------------------------------------
    // 执行计划
    // ---------------------------------------------------------------------

    private async Task<BackupRun?> ExecutePlanAsync(BackupPlan plan, string trigger, DateTimeOffset? windowStart, CancellationToken ct)
    {
        var startedAt = _time.GetUtcNow();
        var run = new BackupRun
        {
            PlanId = plan.Id,
            Trigger = trigger,
            WindowStart = windowStart,
            State = "running",
            StartedAt = startedAt,
            OffsiteState = plan.OffsiteDirectory is not null ? "pending" : "none",
        };
        _db.BackupRuns.Add(run);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            _db.Entry(run).State = EntityState.Detached;
            if (windowStart is not null &&
                await _db.BackupRuns.AnyAsync(r => r.PlanId == plan.Id && r.WindowStart == windowStart, ct))
                return null; // 同一时间窗已被其他触发执行
            throw;
        }

        try
        {
            await RunBackupAsync(plan, run, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await FailRunAsync(plan, run, "interrupted", "Backup run was interrupted by server shutdown.");
            throw;
        }
        catch (BackupRunFailureException failure)
        {
            await FailRunAsync(plan, run, failure.Code, failure.Message);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Backup run failed for plan {PlanId}", plan.Id);
            await FailRunAsync(plan, run, "export_failed", "Backup failed: " + ex.Message);
        }
        return run;
    }

    private async Task RunBackupAsync(BackupPlan plan, BackupRun run, CancellationToken ct)
    {
        string? password = null;
        if (plan.Encrypt && !_protector.TryUnseal(plan.Secret, out password))
            throw new BackupRunFailureException("credential_unavailable",
                "Backup encryption credential is unavailable. Re-enter the backup password; plaintext fallback is disabled.");

        try
        {
            Directory.CreateDirectory(plan.Directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            throw new BackupRunFailureException("write_failed", "Could not create the backup directory: " + ex.Message);
        }

        var stamp = _time.GetUtcNow().ToString("yyyyMMdd-HHmmss");
        var fileName = $"openlist-plan-{plan.Id}-{stamp}-{Guid.NewGuid().ToString("N")[..8]}.zip";
        var finalPath = Path.Combine(plan.Directory, fileName);
        var tempPath = Path.Combine(plan.Directory, "." + fileName + ".tmp");
        try
        {
            try
            {
                await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    64 * 1024, FileOptions.SequentialScan | FileOptions.Asynchronous))
                {
                    await _backup.ExportAsync(fs, password, ct);
                    await fs.FlushAsync(ct);
                }
            }
            catch (BackupException ex)
            {
                throw new BackupRunFailureException("export_failed", "Backup export failed: " + ex.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new BackupRunFailureException("write_failed", "Could not write the backup file: " + ex.Message);
            }

            BackupPreview preview;
            try
            {
                await using var read = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                preview = await _backup.PreviewAsync(read, password, ct);
            }
            catch (Exception ex) when (ex is IOException or BackupException)
            {
                throw new BackupRunFailureException("verify_failed", "Backup verification failed: " + ex.Message);
            }
            if (!preview.CanRestore)
                throw new BackupRunFailureException("verify_failed",
                    "Backup verification failed: " + string.Join(" ", preview.Errors));

            try
            {
                File.Move(tempPath, finalPath, overwrite: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new BackupRunFailureException("write_failed", "Could not finalize the backup file: " + ex.Message);
            }
            tempPath = null; // 已改名为最终文件

            run.LocalFile = finalPath;
            run.LocalBytes = new FileInfo(finalPath).Length;
            run.LocalVerified = true;
            run.TotalRows = preview.TotalRows;
            run.OffsiteState = plan.OffsiteDirectory is not null ? "pending" : "none";
            var localSuccessAt = _time.GetUtcNow();
            plan.LastSuccessAt = localSuccessAt;
            plan.LastRunAt = localSuccessAt;
            await _db.SaveChangesAsync(ct);
            await PruneLocalAsync(plan, run.Id, ct);

            if (plan.OffsiteDirectory is not null)
            {
                try
                {
                    await CopyOffsiteAsync(plan, run, password, ct);
                    run.State = "completed";
                    run.ErrorCode = null;
                    run.Error = null;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var code = ex is OffsiteFailureException offsite ? offsite.Code : "offsite_failed";
                    run.State = "partial";
                    run.ErrorCode = code;
                    run.Error = "Offsite copy failed; retry the offsite copy from history.";
                    run.OffsiteState = "failed";
                    run.OffsiteError = Truncate($"{code}: {ex.Message}", 1000);
                }
                await _db.SaveChangesAsync(ct);
                if (run.OffsiteState == "verified") await PruneOffsiteAsync(plan, run.Id, ct);
            }
            else
            {
                run.State = "completed";
            }

            run.CompletedAt = _time.GetUtcNow();
            plan.LastRunAt = run.CompletedAt;
            await _db.SaveChangesAsync(ct);
        }
        finally
        {
            if (tempPath is not null) TryDeleteFile(tempPath);
        }
    }

    private async Task CopyOffsiteAsync(BackupPlan plan, BackupRun run, string? password, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(plan.OffsiteDirectory))
            throw new OffsiteFailureException("offsite_unconfigured", "No offsite destination is configured.");
        if (string.IsNullOrWhiteSpace(run.LocalFile) || !File.Exists(run.LocalFile))
            throw new OffsiteFailureException("local_missing", "The local backup file is missing.");

        try
        {
            Directory.CreateDirectory(plan.OffsiteDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            throw new OffsiteFailureException("offsite_write_failed", "Could not create the offsite directory: " + ex.Message);
        }

        var fileName = Path.GetFileName(run.LocalFile);
        var finalPath = Path.Combine(plan.OffsiteDirectory, fileName);
        var tempPath = Path.Combine(plan.OffsiteDirectory, "." + fileName + ".tmp");
        run.OffsiteState = "pending";
        run.OffsiteError = null;
        await _db.SaveChangesAsync(ct);
        try
        {
            try
            {
                await using var source = new FileStream(run.LocalFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                await using var destination = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    64 * 1024, FileOptions.SequentialScan | FileOptions.Asynchronous);
                await source.CopyToAsync(destination, 64 * 1024, ct);
                await destination.FlushAsync(ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new OffsiteFailureException("offsite_write_failed", "Could not write the offsite copy: " + ex.Message);
            }

            BackupPreview check;
            try
            {
                await using var read = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                check = await _backup.PreviewAsync(read, password, ct);
            }
            catch (Exception ex) when (ex is IOException or BackupException)
            {
                throw new OffsiteFailureException("offsite_verify_failed", "Offsite copy verification failed: " + ex.Message);
            }
            if (!check.CanRestore)
                throw new OffsiteFailureException("offsite_verify_failed",
                    "Offsite copy verification failed: " + string.Join(" ", check.Errors));

            try
            {
                File.Move(tempPath, finalPath, overwrite: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new OffsiteFailureException("offsite_write_failed", "Could not finalize the offsite copy: " + ex.Message);
            }
            tempPath = null;
            run.OffsiteFile = finalPath;
            run.OffsiteState = "verified";
            run.OffsiteError = null;
        }
        finally
        {
            if (tempPath is not null) TryDeleteFile(tempPath);
        }
    }

    private async Task FailRunAsync(BackupPlan plan, BackupRun run, string code, string message)
    {
        var completedAt = _time.GetUtcNow();
        if (run.LocalVerified && !string.IsNullOrWhiteSpace(run.LocalFile) && File.Exists(run.LocalFile))
        {
            // 本地副本已经校验通过：保留它，只把这次执行标为部分成功，允许单独重传异地副本。
            run.State = plan.OffsiteDirectory is not null ? "partial" : "completed";
            run.ErrorCode = code;
            run.Error = Truncate(message, 1000);
            if (plan.OffsiteDirectory is not null)
            {
                run.OffsiteState = "failed";
                run.OffsiteError = Truncate($"{code}: {message}", 1000);
            }
            plan.LastSuccessAt ??= completedAt;
        }
        else
        {
            run.State = "failed";
            run.ErrorCode = code;
            run.Error = Truncate(message, 1000);
            if (plan.OffsiteDirectory is not null && run.OffsiteState is "pending" or "failed")
                run.OffsiteState = "failed";
        }
        run.CompletedAt = completedAt;
        plan.LastRunAt = completedAt;
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Could not persist failed backup run {RunId}", run.Id);
        }
    }

    // ---------------------------------------------------------------------
    // 保留策略：只清理本计划创建的副本，始终保留最后一份有效副本
    // ---------------------------------------------------------------------

    private async Task PruneLocalAsync(BackupPlan plan, long currentRunId, CancellationToken ct)
    {
        var keep = Math.Max(1, plan.Retention);
        var loaded = await _db.BackupRuns
            .Where(r => r.PlanId == plan.Id && r.LocalVerified && r.LocalFile != null && !r.LocalPruned)
            .ToListAsync(ct);
        // SQLite 不支持在 ORDER BY 中排序 DateTimeOffset，改在内存按开始时间倒序。
        var rows = loaded.OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.Id).ToList();
        if (rows.Count <= keep) return;
        var protectedIds = rows.Take(keep).Select(r => r.Id).ToHashSet();
        protectedIds.Add(currentRunId);
        foreach (var old in rows.Where(r => !protectedIds.Contains(r.Id)))
        {
            if (!IsOwnedBackupName(old.LocalFile!, plan.Id)) continue;
            if (TryDeleteFile(old.LocalFile!)) old.LocalPruned = true;
        }
        await _db.SaveChangesAsync(ct);
    }

    private async Task PruneOffsiteAsync(BackupPlan plan, long currentRunId, CancellationToken ct)
    {
        var keep = Math.Max(1, plan.OffsiteRetention);
        var loaded = await _db.BackupRuns
            .Where(r => r.PlanId == plan.Id && r.OffsiteState == "verified" && r.OffsiteFile != null && !r.OffsitePruned)
            .ToListAsync(ct);
        var rows = loaded.OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.Id).ToList();
        if (rows.Count <= keep) return;
        var protectedIds = rows.Take(keep).Select(r => r.Id).ToHashSet();
        protectedIds.Add(currentRunId);
        foreach (var old in rows.Where(r => !protectedIds.Contains(r.Id)))
        {
            if (!IsOwnedBackupName(old.OffsiteFile!, plan.Id)) continue;
            if (TryDeleteFile(old.OffsiteFile!)) old.OffsitePruned = true;
        }
        await _db.SaveChangesAsync(ct);
    }

    private static bool IsOwnedBackupName(string path, long planId)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith($"openlist-plan-{planId}-", StringComparison.OrdinalIgnoreCase) &&
               name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
    }

    private void CleanupPlanTemps(BackupPlan plan)
    {
        foreach (var directory in new[] { plan.Directory, plan.OffsiteDirectory })
        {
            if (string.IsNullOrWhiteSpace(directory)) continue;
            try
            {
                if (!Directory.Exists(directory)) continue;
                foreach (var file in Directory.EnumerateFiles(directory))
                {
                    var name = Path.GetFileName(file);
                    if (name.StartsWith($".openlist-plan-{plan.Id}-", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal))
                        TryDeleteFile(file);
                }
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Could not clean temporary backup files in {Directory}", directory);
            }
        }
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return true;
            File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // ---------------------------------------------------------------------
    // 视图与调度时间计算
    // ---------------------------------------------------------------------

    private async Task<BackupPlanView> ToPlanViewAsync(BackupPlan plan, CancellationToken ct)
    {
        var latest = await _db.BackupRuns.AsNoTracking()
            .Where(r => r.PlanId == plan.Id)
            .OrderByDescending(r => r.Id)
            .FirstOrDefaultAsync(ct);
        return new BackupPlanView
        {
            Id = plan.Id,
            Name = plan.Name,
            Enabled = plan.Enabled,
            TimeZone = plan.TimeZone,
            TimeOfDay = plan.TimeOfDay,
            Retention = plan.Retention,
            Directory = plan.Directory,
            Encrypt = plan.Encrypt,
            HasPassword = !string.IsNullOrWhiteSpace(plan.Secret),
            OffsiteDirectory = plan.OffsiteDirectory,
            OffsiteRetention = plan.OffsiteRetention,
            NextRunAt = plan.Enabled ? NextSlotUtc(plan, _time.GetUtcNow()) : null,
            LastSuccessAt = plan.LastSuccessAt,
            LastRunAt = plan.LastRunAt,
            CreatedAt = plan.CreatedAt,
            UpdatedAt = plan.UpdatedAt,
            CredentialAvailable = !plan.Encrypt || _protector.TryUnseal(plan.Secret, out _),
            LastRunState = latest?.State,
            LastRunErrorCode = latest?.ErrorCode,
            LastRunError = latest?.Error,
            LastOffsiteState = latest?.OffsiteState,
        };
    }

    private static BackupRunView ToRunView(BackupRun run, BackupPlan? plan) => new()
    {
        Id = run.Id,
        PlanId = run.PlanId,
        PlanName = plan?.Name,
        Trigger = run.Trigger,
        WindowStart = run.WindowStart,
        State = run.State,
        ErrorCode = run.ErrorCode,
        Error = run.Error,
        StartedAt = run.StartedAt,
        CompletedAt = run.CompletedAt,
        LocalFile = run.LocalFile,
        LocalBytes = run.LocalBytes,
        LocalVerified = run.LocalVerified,
        LocalPruned = run.LocalPruned,
        TotalRows = run.TotalRows,
        OffsiteState = run.OffsiteState,
        OffsiteFile = run.OffsiteFile,
        OffsiteError = run.OffsiteError,
        OffsitePruned = run.OffsitePruned,
        CanRetryOffsite = run.LocalVerified && !run.LocalPruned && File.Exists(run.LocalFile) &&
                          plan?.OffsiteDirectory is not null && run.OffsiteState != "verified",
    };

    /// <summary>最近一个已到点的本地调度时间（换算为 UTC）；错过多次也只返回最近一次。</summary>
    internal static DateTimeOffset? LatestSlotUtc(BackupPlan plan, DateTimeOffset nowUtc)
    {
        if (!TryResolveTimeZone(plan.TimeZone, out var zone, out _) || !TryParseTimeOfDay(plan.TimeOfDay, out var time))
            return null;
        var localNow = TimeZoneInfo.ConvertTime(nowUtc, zone).DateTime;
        var candidate = new DateTime(localNow.Year, localNow.Month, localNow.Day, time.Hours, time.Minutes, 0, DateTimeKind.Unspecified);
        if (candidate > localNow) candidate = candidate.AddDays(-1);
        return LocalToUtc(candidate, zone);
    }

    /// <summary>下一个尚未到来的本地调度时间（换算为 UTC）。</summary>
    internal static DateTimeOffset? NextSlotUtc(BackupPlan plan, DateTimeOffset nowUtc)
    {
        if (!TryResolveTimeZone(plan.TimeZone, out var zone, out _) || !TryParseTimeOfDay(plan.TimeOfDay, out var time))
            return null;
        var localNow = TimeZoneInfo.ConvertTime(nowUtc, zone).DateTime;
        var candidate = new DateTime(localNow.Year, localNow.Month, localNow.Day, time.Hours, time.Minutes, 0, DateTimeKind.Unspecified);
        if (candidate <= localNow) candidate = candidate.AddDays(1);
        return LocalToUtc(candidate, zone);
    }

    private static DateTimeOffset? LocalToUtc(DateTime local, TimeZoneInfo zone)
    {
        for (var i = 0; i < 4; i++)
        {
            if (zone.IsInvalidTime(local))
            {
                local = local.AddHours(1);
                continue;
            }
            try
            {
                var utc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone);
                return new DateTimeOffset(utc, TimeSpan.Zero);
            }
            catch (ArgumentException)
            {
                local = local.AddHours(1);
            }
        }
        return null;
    }

    private static bool TryResolveTimeZone(string? id, out TimeZoneInfo zone, out string error)
    {
        error = string.Empty;
        zone = TimeZoneInfo.Utc;
        if (string.IsNullOrWhiteSpace(id)) return true;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(id.Trim());
            return true;
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            error = $"Unknown time zone: {id}";
            return false;
        }
    }

    private static bool TryParseTimeOfDay(string? text, out TimeSpan time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Trim().Split(':');
        if (parts.Length != 2 || parts[0].Length is < 1 or > 2 || parts[1].Length != 2) return false;
        if (!int.TryParse(parts[0], out var hours) || !int.TryParse(parts[1], out var minutes)) return false;
        if (hours is < 0 or > 23 || minutes is < 0 or > 59) return false;
        time = new TimeSpan(hours, minutes, 0);
        return true;
    }

    private static string NormalizeDirectory(string? value, string field)
    {
        var text = (value ?? string.Empty).Trim();
        if (text.Length == 0) throw new BackupException($"{field} is required.");
        if (text.Length > 1024) throw new BackupException($"{field} is too long.");
        if (!Path.IsPathRooted(text)) throw new BackupException($"{field} must be an absolute path.");
        string full;
        try
        {
            full = Path.GetFullPath(text);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new BackupException($"{field} is not a valid path: {ex.Message}");
        }
        if (string.Equals(full, Path.GetPathRoot(full), StringComparison.OrdinalIgnoreCase))
            throw new BackupException($"{field} must not be a filesystem root.");
        if (File.Exists(full)) throw new BackupException($"{field} points to an existing file.");
        return full;
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    private sealed class BackupRunFailureException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    private sealed class OffsiteFailureException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }
}
