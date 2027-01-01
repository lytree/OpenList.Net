using OpenList.Media.Hosting;
using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Services;

/// <summary>
/// 媒体库扫描编排服务：并发互斥、进度登记、取消、扫描历史与任务卡。
/// 真正的"遍历 + 落库"交给 <see cref="MediaLibraryScanner"/>，
/// 命名规则交给 <see cref="MediaNaming"/>。
/// <para>
/// 注册为单例：进度/运行状态必须是进程级共享的。它不直接持有 <see cref="OpenListDbContext"/>
/// （scoped），需要时自己 <c>CreateScope</c>，避免把请求作用域的上下文拖进长任务。
/// </para>
/// </summary>
public sealed class MediaScanService : IMediaScanService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly MediaLibraryScanner _scanner;
    private readonly TimeProvider _time;
    private readonly IOperationMaintenanceGate? _maintenance;
    private readonly OpenList.Infrastructure.Services.MountService? _mounts;

    private readonly ConcurrentDictionary<long, MediaScanProgress> _progress = new();
    private readonly ConcurrentDictionary<long, CancellationTokenSource> _running = new();
    private readonly object _gate = new();

    /// <summary>创建扫描编排服务。</summary>
    /// <param name="scopeFactory">作用域工厂：后台任务需要独立创建 DbContext。</param>
    /// <param name="scanner">扫描执行器（transient，只依赖单例的文件系统服务）。</param>
    /// <param name="time">时间源（可选，默认系统时钟）。</param>
    /// <param name="maintenance">维护租约门（可选）。</param>
    /// <param name="mounts">挂载服务（可选）：提供扫描前后的挂载范围核对。</param>
    public MediaScanService(
        IServiceScopeFactory scopeFactory,
        MediaLibraryScanner scanner,
        TimeProvider? time = null,
        IOperationMaintenanceGate? maintenance = null,
        OpenList.Infrastructure.Services.MountService? mounts = null)
    {
        _scopeFactory = scopeFactory;
        _scanner = scanner;
        _time = time ?? TimeProvider.System;
        _maintenance = maintenance;
        _mounts = mounts;
    }

    /// <inheritdoc />
    public async Task<Resp> StartAsync(long libraryId, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp.Fail("permission denied", 403);

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var lib = await db.MediaLibraries.AsNoTracking().FirstOrDefaultAsync(l => l.Id == libraryId, ct);
        if (lib is null) return Resp.Fail("library not found", RespCodes.NotFound);
        MediaScanRootPlan plan;
        // Draft configuration is deliberately not a source of active traversal roots.
        try { plan = MediaScanRootPlan.Primary(libraryId, lib.Path, lib.RootIdentity, lib.RootVersion); }
        catch (ArgumentException) { return Resp.Fail("invalid scan root", RespCodes.BadRequest); }

        if(await PluginLandingQuarantine.BlocksRootAsync(db,_mounts,lib.Path,ct))return Resp.Fail("plugin_landing_path_review_required",409);

        MediaLibraryLease? libraryLease;
        MediaRootOwnershipLease? ownershipLease;
        IDisposable? lease;
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (_running.ContainsKey(libraryId)) return Resp.Fail("scan already running", RespCodes.Conflict);
            lease = _maintenance?.TryEnterBackgroundOperation();
            if (_maintenance is not null && lease is null)
                return Resp.Fail("database restore is in progress", RespCodes.Conflict);
            ownershipLease = MediaRootOwnershipLease.TryRead(db);
            if (ownershipLease is null)
            {
                lease?.Dispose();
                return Resp.Fail("library roots busy", 409);
            }
            libraryLease = MediaLibraryLease.TryAcquire(db, libraryId);
            if (libraryLease == null)
            {
                ownershipLease.Dispose();
                lease?.Dispose();
                return Resp.Fail("library busy", 409);
            }
            cts = new CancellationTokenSource();
            _running[libraryId] = cts;
            _progress[libraryId] = new MediaScanProgress { RunId = Guid.NewGuid().ToString("N"), State = "running", StartedAt = _time.GetUtcNow() };
        }
        try
        {
            var job = await MediaOperationRecovery.BeginAsync(db, libraryId, "scan", ct);
            _ = Task.Run(() => RunAsync(libraryId, plan, lib.Type, lib.IncludeRegexes, lib.ExcludeRegexes,
                lib.SeriesFoldersJson, cts.Token, lease, libraryLease, ownershipLease, job), CancellationToken.None);
        }
        catch
        {
            _running.TryRemove(libraryId, out _);
            _progress[libraryId].State = "failed";
            cts.Dispose();
            libraryLease.Dispose();
            ownershipLease.Dispose();
            lease?.Dispose();
            throw;
        }
        return Resp.Ok();
    }

    /// <inheritdoc />
    public Task<Resp> StopAsync(long libraryId, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Task.FromResult(Resp.Fail("permission denied", 403));
        if (_running.TryGetValue(libraryId, out var cts))
        {
            cts.Cancel();
            return Task.FromResult(Resp.Ok());
        }
        return Task.FromResult(Resp.Fail("scan not running", RespCodes.BadRequest));
    }

    /// <inheritdoc />
    public Task<Resp<MediaScanProgress>> GetProgressAsync(long libraryId, CancellationToken ct = default)
    {
        // 返回副本：进度对象会被后台线程持续写入，直接暴露会读到撕裂的中间态。
        var snapshot = _progress.TryGetValue(libraryId, out var p)
            ? new MediaScanProgress
            {
                RunId = p.RunId, Coverage = p.Coverage, FailureCode = p.FailureCode,
                MissingCount = p.MissingCount, ProtectedCount = p.ProtectedCount, ReviewCount = p.ReviewCount,
                State = _running.ContainsKey(libraryId) ? "running" : p.State,
                CurrentPath = p.CurrentPath,
                Found = p.Found,
                Added = p.Added,
                Updated = p.Updated,
                Removed = p.Removed,
                StartedAt = p.StartedAt,
                FinishedAt = p.FinishedAt,
            }
            : new MediaScanProgress();
        return Task.FromResult(Resp<MediaScanProgress>.Ok(snapshot));
    }

    /// <inheritdoc />
    public async Task<Resp<List<MediaScanLog>>> ListLogsAsync(long libraryId, int limit, User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<List<MediaScanLog>>.Fail("permission denied", 403);
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var logs = await db.MediaScanLogs.AsNoTracking()
            .Where(l => l.LibraryId == libraryId)
            .OrderByDescending(l => l.Id)
            .Take(Math.Clamp(limit, 1, 100))
            .ToListAsync(ct);
        return Resp<List<MediaScanLog>>.Ok(logs);
    }

    /// <inheritdoc />
    public async Task<Resp<List<MediaScanTask>>> ListTasksAsync(User user, CancellationToken ct = default)
    {
        if (!user.IsAdmin()) return Resp<List<MediaScanTask>>.Fail("permission denied", 403);

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var libraries = scope.ServiceProvider.GetRequiredService<IMediaLibraryService>();
        var visible = (await libraries.ListAsync(user, ct)).Data ?? [];

        // 历史表按库取"最近一条"：先整表读回再分组，避免 GroupBy+First 这类
        // 关系型提供程序翻译不了的形状（扫描历史量级很小）。
        var logs = await db.MediaScanLogs.AsNoTracking().ToListAsync(ct);
        var lastByLibrary = logs
            .GroupBy(l => l.LibraryId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(l => l.Id).First());

        var tasks = new List<MediaScanTask>(visible.Count);
        foreach (var lib in visible)
        {
            var running = _running.ContainsKey(lib.Id);
            _progress.TryGetValue(lib.Id, out var live);
            lastByLibrary.TryGetValue(lib.Id, out var last);

            // 状态优先级：正在跑 → 内存进度；否则看最近一次历史的 Error 判完成/取消/失败。
            var state = running ? "running"
                : last is null ? "idle"
                : last.Error is null ? "completed"
                : last.Error == "cancelled" ? "cancelled"
                : "failed";

            tasks.Add(new MediaScanTask
            {
                LibraryId = lib.Id,
                LibraryName = lib.Name,
                Path = lib.Path,
                State = state,
                IsRunning = running,
                CurrentPath = running ? live?.CurrentPath : null,
                Found = running ? live?.Found ?? 0 : 0,
                Added = running ? live?.Added ?? 0 : last?.Added ?? 0,
                Updated = running ? live?.Updated ?? 0 : last?.Updated ?? 0,
                Removed = running ? live?.Removed ?? 0 : last?.Removed ?? 0,
                StartedAt = running ? live?.StartedAt : last?.StartedAt ?? lib.LastScanAt,
                FinishedAt = running ? live?.FinishedAt : last?.FinishedAt,
                Error = last?.Error,
            });
        }

        // 正在运行的排前面，其余按最近一次扫描时间倒序。
        var ordered = tasks
            .OrderByDescending(t => t.IsRunning)
            .ThenByDescending(t => t.StartedAt ?? DateTimeOffset.MinValue)
            .ToList();
        return Resp<List<MediaScanTask>>.Ok(ordered);
    }

    /// <summary>
    /// 扫描主流程（后台）。
    /// <para>
    /// 采用**增量落库**（<see cref="MediaScanSession"/>）：遍历中每攒满一批就写库，
    /// 因此中断（取消 / 进程退出）时已完成的部分已经留在库里，重跑会自动从增量开始 ——
    /// 这就是扫描的断点续跑。注意中断时**不做删除清理**（否则会误删还没遍历到的文件）。
    /// </para>
    /// </summary>
    private async Task RunAsync(
        long libraryId,
        MediaScanRootPlan plan,
        MediaLibraryType libraryType,
        string? include, string? exclude, string? seriesFolders,
        CancellationToken ct,
        IDisposable? maintenanceLease, MediaLibraryLease libraryLease, MediaRootOwnershipLease ownershipLease, long job)
    {
        var progress = _progress[libraryId];
        var rootPath = plan.Roots[0].Path;
        var log = new MediaScanLog { RunId = progress.RunId, Scope = "full", LibraryId = libraryId,
            RootIdentity = plan.Roots[0].RootIdentity, RootVersion = plan.Roots[0].RootVersion, StartedAt = _time.GetUtcNow() };

        try
        {
            // 全程复用同一个 DbContext：会话依赖 EF 变更跟踪在批次之间维持实体身份。
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var fs = scope.ServiceProvider.GetRequiredService<IFileSystemService>();
            if(await PluginLandingQuarantine.BlocksRootAsync(db,_mounts,rootPath,ct))throw new MediaScanIncompleteException("plugin_landing_path_review_required",rootPath);
            var discovery=scope.ServiceProvider.GetService<ResourceIntakeBackgroundDiscovery>();
            if(discovery is {Enabled:true})
            {
                var candidates=await discovery.DiscoverScanUnderExistingLeaseAsync(libraryId,ct);
                log.Scope="intake_queue";log.ReviewCount=candidates.Added+candidates.Reobserved+candidates.Existing;
                progress.Found=candidates.Observed;progress.ReviewCount=log.ReviewCount;
                if(!candidates.Completed)throw new MediaScanIncompleteException(candidates.FailureCode??"resource_intake_scope_unverified",rootPath);
                // A discovery scan is not complete canonical coverage and cannot
                // mark missing/deleted files or update library file counters.
                log.Coverage="candidate_only";log.FinishedAt=_time.GetUtcNow();db.MediaScanLogs.Add(log);
                var discoveryLibrary=await db.MediaLibraries.SingleOrDefaultAsync(x=>x.Id==libraryId,ct);
                if(discoveryLibrary!=null){discoveryLibrary.LastScanAt=log.FinishedAt;discoveryLibrary.UpdatedAt=log.FinishedAt.Value;}
                await db.SaveChangesAsync(ct);progress.Coverage="candidate_only";progress.State="completed";progress.FinishedAt=log.FinishedAt;
                return;
            }

            var activeRoots = await MediaActiveRootResolver.CaptureAsync(db, ct);
            var reservedPaths = activeRoots.Snapshot().Where(r => r.Reservation).Select(r => r.Path).ToArray();
            // Capture every planned root before scanning any. A draft root is not part of this plan.
            var mountScopes = new Dictionary<string, MountScopeSnapshot>(StringComparer.Ordinal);
            var catalog = await MediaRootMountCatalog.LoadAsync(db, ct);
            foreach (var root in plan.Roots)
            {
                if (catalog.DisabledBoundary(root.Path) is { } disabled)
                    throw new MediaScanIncompleteException(MediaScanFailureCodes.SubmountMissing, disabled);
                if (_mounts is not null)
                {
                    if (MediaRootReservations.LocalOverlap(_mounts, root.Path, reservedPaths))
                        throw new MediaScanIncompleteException(MediaScanFailureCodes.RootConflict, root.Path);
                    var snapshot = _mounts.CaptureScope(root.Path, catalog.Enabled);
                    if (snapshot.State != MountScopeStates.Ok)
                        throw new MediaScanIncompleteException(MediaScanFailureCodes.SubmountMissing, snapshot.FailurePath ?? root.Path);
                    if (!MediaRootCoverageProof.ValidDigest(snapshot.ConfigurationDigest) ||
                        !MediaRootCoverageProof.ValidDigest(snapshot.RuntimeDigest))
                        throw new MediaScanIncompleteException(MediaScanFailureCodes.SourceChanged, root.Path);
                    mountScopes.Add(root.Key, snapshot);
                }
            }
            async Task ValidateRoot(MediaScanRoot root, CancellationToken token)
            {
                var currentMounts = await MediaRootMountCatalog.LoadAsync(db, token);
                if (currentMounts.DisabledBoundary(root.Path) is { } disabled)
                    throw new MediaScanIncompleteException(MediaScanFailureCodes.SubmountMissing, disabled);
                if (_mounts is null) return;
                if (MediaRootReservations.LocalOverlap(_mounts, root.Path, reservedPaths))
                    throw new MediaScanIncompleteException(MediaScanFailureCodes.RootConflict, root.Path);
                var validation = _mounts.ValidateScope(mountScopes[root.Key], currentMounts.Enabled);
                if (validation.State != MountScopeStates.Ok)
                {
                    var code = validation.State == MountScopeStates.SubmountMissing
                        ? MediaScanFailureCodes.SubmountMissing : MediaScanFailureCodes.SourceChanged;
                    throw new MediaScanIncompleteException(code, validation.Path ?? root.Path);
                }
            }
            async Task ValidateLibrary()
            {
                var current = await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(l => l.Id == libraryId, ct);
                if (current is null || current.Path != rootPath || current.Type != libraryType
                    || current.RootIdentity != plan.Roots[0].RootIdentity || current.RootVersion != plan.Roots[0].RootVersion
                    || current.IncludeRegexes != include || current.ExcludeRegexes != exclude
                    || current.SeriesFoldersJson != seriesFolders
                    || !activeRoots.SameAs(await MediaActiveRootResolver.CaptureAsync(db, ct)))
                    throw new MediaScanIncompleteException(MediaScanFailureCodes.SourceChanged, rootPath);
            }

            await ValidateLibrary();
            var batch = await MediaRootScanExecutor.ScanAsync(plan, db, fs, _scanner, libraryId, libraryType,
                include, exclude, progress, _time, ct, ValidateRoot,
                scope.ServiceProvider.GetService<OpenList.Infrastructure.Transcode.VideoTranscodeService>(), activeRoots);
            // Only a complete fixed-root plan may stage missing classifications. No save occurs
            // between classification and the final mount/configuration validation and successful log.
            await ValidateLibrary();
            await batch.ClassifyAsync(log, _time.GetUtcNow(), ct);
            foreach (var root in plan.Roots) await ValidateRoot(root, ct);
            await ValidateLibrary();
            var changes = batch.Changes;
            if (_mounts != null)
                log.RootCoverageJson = MediaRootCoverageProof.Encode(plan.Roots.Select(root => new MediaRootCoverageProof(
                    root.Key, root.Path, root.RootIdentity!, root.RootVersion,
                    mountScopes[root.Key].ConfigurationDigest!, mountScopes[root.Key].RuntimeDigest!)));
            log.Coverage = "complete";
            log.Added = changes.Added;
            log.Updated = changes.Updated;
            log.Removed = changes.Removed;
            log.FinishedAt = _time.GetUtcNow();
            db.MediaScanLogs.Add(log);

            var lib = await db.MediaLibraries.FirstOrDefaultAsync(l => l.Id == libraryId, ct);
            if (lib is not null)
            {
                lib.LastScanAt = log.FinishedAt;
                lib.UpdatedAt = log.FinishedAt.Value;
            }
            await db.SaveChangesAsync(ct);

            progress.Added = changes.Added;
            progress.Updated = changes.Updated;
            progress.Removed = changes.Removed;
            progress.Coverage = log.Coverage;
            progress.MissingCount = log.MissingCount;
            progress.ProtectedCount = log.ProtectedCount;
            progress.ReviewCount = log.ReviewCount;
            progress.State = "completed";
            progress.FinishedAt = log.FinishedAt;
        }
        catch (OperationCanceledException)
        {
            progress.State = "cancelled";
            progress.FinishedAt = _time.GetUtcNow();
            log.FailureCode = "cancelled";
            log.Error = "cancelled";
            // 中断前的增量已经落库，把已处理条数带进历史，用户才知道"这次扫到哪儿了"。
            log.Added = progress.Added;
            log.Updated = progress.Updated;
            log.FinishedAt = progress.FinishedAt;
            progress.Coverage = "incomplete";
            progress.FailureCode = log.FailureCode ?? "scan_failed";
            await TryWriteLogAsync(log);
        }
        catch (MediaScanIncompleteException ex)
        {
            log.FailureCode = ex.Code;
            log.FailurePath = ex.Path;
            // 扫描未完成：保留旧记录与 LastScanAt，错误信息带稳定原因码与失败目录便于定位。
            progress.State = "failed";
            progress.Removed = 0;
            progress.FinishedAt = _time.GetUtcNow();
            log.Error = ex.Message;
            log.Added = progress.Added;
            log.Updated = progress.Updated;
            log.Removed = 0;
            log.FinishedAt = progress.FinishedAt;
            progress.Coverage = "incomplete";
            progress.FailureCode = log.FailureCode ?? "scan_failed";
            await TryWriteLogAsync(log);
        }
        catch (Exception ex)
        {
            progress.State = "failed";
            progress.FinishedAt = _time.GetUtcNow();
            log.Error = ex.Message;
            log.Added = progress.Added;
            log.Updated = progress.Updated;
            log.FinishedAt = progress.FinishedAt;
            progress.Coverage = "incomplete";
            progress.FailureCode = log.FailureCode ?? "scan_failed";
            await TryWriteLogAsync(log);
        }
        finally
        {
            try { await MediaOperationRecovery.FinishAsync(_scopeFactory, job, progress.State, log.Error); }
            finally
            {
                libraryLease.Dispose();
                ownershipLease.Dispose();
                maintenanceLease?.Dispose();
                if (_running.TryRemove(libraryId, out var cts)) cts.Dispose();
            }
        }
    }

    /// <summary>失败/取消时尽力写入扫描历史（独立作用域，避免影响主流程异常）。</summary>
    private async Task TryWriteLogAsync(MediaScanLog log)
    {
        log.Coverage = "incomplete";
        log.RootCoverageJson = null;
        log.FailureCode ??= "scan_failed";
        log.MissingCount = log.ProtectedCount = log.ReviewCount = 0;
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            db.MediaScanLogs.Add(log);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch
        {
            // 历史写入失败不影响扫描结果状态。
        }
    }
}
