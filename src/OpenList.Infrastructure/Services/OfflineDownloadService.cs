using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.OfflineDownload;
using OpenList.Infrastructure.TaskRecovery;

namespace OpenList.Infrastructure.Services;

/// <summary>
/// Offline download orchestration service. Two-phase task model:
/// phase 1 (download) submits the URL to the external tool which writes into a local temp work dir;
/// phase 2 (transfer) creates a follow-up task that uploads the produced files into the VFS
/// destination and applies the delete policy. Payload snapshots and checkpoints are persisted
/// so interrupted tasks can be reconciled after a server restart.
/// </summary>
public sealed class OfflineDownloadService : IOfflineDownloadService, IOfflineDownloadRecoverySupport
{
    /// <summary>Delete temp files after a successful upload.</summary>
    public const int DeleteOnUploadSucceed = 0;
    /// <summary>Delete temp files after a failed upload.</summary>
    public const int DeleteOnUploadFailed = 1;
    /// <summary>Never delete temp files.</summary>
    public const int DeleteNever = 2;
    /// <summary>Always delete temp files.</summary>
    public const int DeleteAlways = 3;
    /// <summary>Stream download straight into VFS (SimpleHttp only).</summary>
    public const int UploadDownloadStream = 4;

    private readonly ITaskService _tasks;
    private readonly Func<IFileSystemService> _fsFactory;
    private readonly IServiceScopeFactory _scopes;
    private readonly IOfflineDownloadToolFactory _toolFactory;

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PollTimeout = TimeSpan.FromMinutes(30);

    private const string ItemWriting = "Writing";
    private const string ItemCompleted = "Completed";

    public OfflineDownloadService(
        ITaskService tasks,
        Func<IFileSystemService> fsFactory,
        IServiceScopeFactory scopes,
        IOfflineDownloadToolFactory toolFactory)
    {
        _tasks = tasks;
        _fsFactory = fsFactory;
        _scopes = scopes;
        _toolFactory = toolFactory;
    }

    /// <summary>
    /// Stable key for reconciling a submitted task without storing its URL in the caller's journal.
    /// </summary>
    public static string DownloadKey(long userId, string toolKey, string target, string url, long? mediaLibraryId = null)
    {
        // Preserve old resource task identities. Media requests never reuse an unguarded
        // resource task with the same URL and path.
        var identity = mediaLibraryId is null
            ? System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
                { Id = userId, toolKey, path = target.TrimEnd('/'), url = url.Trim() })
            : System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
                { Id = userId, toolKey, path = target.TrimEnd('/'), url = url.Trim(), mediaLibraryId });
        return "download:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(identity));
    }

    /// <summary>
    /// Create one download task per URL and return their ids.
    /// </summary>
    public async Task<Resp<OfflineDownloadResp>> AddAsync(OfflineDownloadReq req, User user, CancellationToken ct = default)
    {
        if (req.Urls is null || req.Urls.Count == 0)
            return Resp<OfflineDownloadResp>.Fail("urls is required", RespCodes.BadRequest);
        if (string.IsNullOrWhiteSpace(req.Path))
            return Resp<OfflineDownloadResp>.Fail("path is required", RespCodes.BadRequest);
        if (!user.IsAdmin())
            return Resp<OfflineDownloadResp>.Fail("permission denied", RespCodes.Forbidden);

        if (!OfflineDownloadCatalog.TryNormalize(req.Tool, out var toolKey))
            return Resp<OfflineDownloadResp>.Fail($"unknown offline download tool: {req.Tool}", RespCodes.BadRequest);

        var (downType, _) = OfflineDownloadCatalog.TypesFor(toolKey);
        var isStreaming = toolKey == OfflineDownloadCatalog.SimpleHttp
            && req.DeletePolicy == UploadDownloadStream;

        IOfflineMediaTargetLease? captured = null;
        try
        {
            if (req.MediaLibraryId is { } libraryId)
            {
                using var policyScope = _scopes.CreateScope();
                var policy = policyScope.ServiceProvider.GetService<IOfflineMediaTargetGuard>()
                    ?? throw new OfflineMediaTargetConflictException();
                captured = await policy.CaptureAsync(libraryId, req.Path, ct);
                if (req.MediaMountIdentity != null && captured.Authorization.MountIdentity != req.MediaMountIdentity ||
                    req.MediaRootConfigurationDigest != null && captured.Authorization.RootConfigurationDigest != req.MediaRootConfigurationDigest ||
                    req.MediaRootRuntimeDigest != null && captured.RootRuntimeDigest != req.MediaRootRuntimeDigest)
                {
                    captured.Dispose();
                    captured = null;
                    throw new OfflineMediaTargetConflictException();
                }
            }
        }
        catch (OfflineMediaTargetConflictException ex)
        {
            return Resp<OfflineDownloadResp>.Fail(ex.Message, RespCodes.Conflict);
        }
        using var authorization = captured;

        var listResp = await _fsFactory().ListAsync(new FsListReq { Path = req.Path, PerPage = 1 }, user, ct);
        if (listResp.Code != 200)
            return Resp<OfflineDownloadResp>.Fail("destination path not found", RespCodes.NotFound);

        if (listResp.Data is not { CanUpload: true })
            return Resp<OfflineDownloadResp>.Fail("destination does not allow uploads", RespCodes.Forbidden);

        var urls = req.Urls.Select(url => url?.Trim()).Where(url => !string.IsNullOrEmpty(url)).Distinct(StringComparer.Ordinal).ToArray();
        if (urls.Length == 0 || urls.Any(url => !OfflineDownloadCatalog.Accepts(toolKey, url!)))
            return Resp<OfflineDownloadResp>.Fail("unsupported input for this tool", RespCodes.BadRequest);
        var tids = new List<string>();
        foreach (var url in urls)
        {
            var u = url?.Trim();
            if (string.IsNullOrEmpty(u)) continue;

            var workDir = isStreaming
                ? ""
                : Path.Combine(await ResolveTempRootAsync(), Guid.NewGuid().ToString("N"));
            // 目录由实际运行的任务创建，重复提交复用原任务时不产生空目录。


            var payload = new OfflineDownloadPayload
            {
                ToolKey = toolKey,
                Url = u,
                WorkDir = workDir,
                DestPath = req.Path,
                DeletePolicy = req.DeletePolicy,
                Streaming = isStreaming,
                MediaTarget = authorization?.Authorization,
                OwnerId = user.Id,
            };
            var options = new TaskCreateOptions
            {
                Name = req.DisplayName ?? u,
                DedupeKey = DownloadKey(user.Id, toolKey, req.Path, u, req.MediaLibraryId),
                OwnerId = user.Id,
                Payload = TaskRecoveryJson.Serialize(payload),
            };
            if (authorization != null)
            {
                try { await authorization.ValidateAsync(ct); }
                catch (OfflineMediaTargetConflictException ex) { return Resp<OfflineDownloadResp>.Fail(ex.Message, RespCodes.Conflict); }
            }
            var tid = await _tasks.CreateAsync(downType, options, BuildDownloadWork(payload), ct);
            // Dedupe may return a previous task. Its persisted destination authorization
            // must match the new request; never attach a new media request to stale work.
            if (payload.MediaTarget is not null)
            {
                using var verifyScope = _scopes.CreateScope();
                var db = verifyScope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var existing = await db.BackgroundTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == tid, ct);
                var existingPayload = TaskRecoveryJson.Deserialize<OfflineDownloadPayload>(existing?.Payload);
                if (existingPayload?.MediaTarget != payload.MediaTarget)
                    return Resp<OfflineDownloadResp>.Fail("root_conflict", RespCodes.Conflict);
            }
            tids.Add(tid);
        }

        return Resp<OfflineDownloadResp>.Ok(new OfflineDownloadResp { Tasks = tids });
    }

    private async Task<IOfflineMediaTargetLease?> AcquireMediaTargetAsync(string taskId, string path,
        OfflineMediaTarget? target, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var policy = scope.ServiceProvider.GetService<IOfflineMediaTargetGuard>();
        if (policy is null)
        {
            if (target != null) throw new OfflineMediaTargetConflictException();
            return null;
        }
        return await policy.AcquireAsync(taskId, path, target, ct);
    }

    public async Task<bool> IsMediaDestinationValidAsync(string taskId, string path, OfflineMediaTarget? target,
        IEnumerable<string>? relativePaths, CancellationToken ct)
    {
        try
        {
            using var lease = await AcquireMediaTargetAsync(taskId, path, target, ct);
            if (lease != null && relativePaths != null) OfflineMediaTargetPath.ValidateRelativePaths(relativePaths);
            if (lease != null) await lease.ValidateAsync(ct);
            return true;
        }
        catch (OfflineMediaTargetConflictException) { return false; }
    }

    /// <summary>Temp root: setting <c>offline_download_temp_dir</c> or the system temp folder.</summary>
    private async Task<string> ResolveTempRootAsync()
    {
        var fromSetting = await GetSettingAsync("offline_download_temp_dir", "");
        var root = string.IsNullOrWhiteSpace(fromSetting)
            ? Path.Combine(Path.GetTempPath(), "openlist-offline")
            : fromSetting!;
        try { Directory.CreateDirectory(root); }
        catch { /* directory creation error surfaces when workDir is created */ }
        return root;
    }

    // ---------------------------------------------------------------- download phase

    public Func<ITaskContext, CancellationToken, Task> BuildDownloadWork(OfflineDownloadPayload payload)
        => (ctx, token) => RunDownloadWorkAsync(ctx, payload, token);

    private async Task RunDownloadWorkAsync(ITaskContext ctx, OfflineDownloadPayload p, CancellationToken cancel)
    {
        var user = UserForOwner(p.OwnerId);
        if (p.Streaming)
        {
            using var writeLease = await AcquireMediaTargetAsync(ctx.Id, p.DestPath, p.MediaTarget, cancel);
            // Mark the start before touching the network: a task with no checkpoint was
            // still queued when the process died and may safely be re-run from scratch.
            await ctx.CheckpointAsync(checkpoint: TaskRecoveryJson.Stage("Submitting")).ConfigureAwait(false);
            await RunStreamingAsync(p.Url, p.DestPath, user, ctx, cancel, writeLease).ConfigureAwait(false);
            await ctx.CheckpointAsync(checkpoint: TaskRecoveryJson.Stage("Completed")).ConfigureAwait(false);
            return;
        }

        // For two-phase downloads, only the local work directory is written here.
        // Recheck again before queuing the transfer and at every target write.
        using (var preflight = await AcquireMediaTargetAsync(ctx.Id, p.DestPath, p.MediaTarget, cancel))
            if (preflight != null) await preflight.ValidateAsync(cancel);
        Directory.CreateDirectory(p.WorkDir);
        var tool = await _toolFactory.ResolveAsync(p.ToolKey, cancel).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"unknown offline download tool: {p.ToolKey}");
        if (!tool.Enabled)
            throw new InvalidOperationException($"offline download tool '{tool.Name}' is not configured");

        // Persist "Submitting" BEFORE handing the URL to the external tool. If the database
        // write fails the submission is blocked (no duplicate external task); after a crash
        // the "Submitting" marker tells reconciliation the tool may already know the URL.
        await ctx.CheckpointAsync(checkpoint: TaskRecoveryJson.Stage("Submitting")).ConfigureAwait(false);

        var addResp = await tool.AddDownloadAsync(p.Url, p.WorkDir, cancel).ConfigureAwait(false);
        if (addResp.Code != 200 || string.IsNullOrEmpty(addResp.Data))
            throw new InvalidOperationException(addResp.Message);

        var externalId = addResp.Data;
        // Persist the external id BEFORE polling: a restart can then query the tool
        // instead of resubmitting the same URL.
        await ctx.CheckpointAsync(externalId: externalId, checkpoint: TaskRecoveryJson.Stage("Submitted"))
            .ConfigureAwait(false);

        try
        {
            var st = await PollUntilDoneAsync(tool, externalId, ctx, cancel).ConfigureAwait(false);
            await CompleteDownloadAndEnsureTransferAsync(ctx, p, tool, externalId, st, cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            try { await tool.CancelAsync(externalId, CancellationToken.None).ConfigureAwait(false); }
            catch { }
            throw;
        }
    }

    private async Task CompleteDownloadAndEnsureTransferAsync(
        ITaskContext ctx, OfflineDownloadPayload p, IOfflineDownloadTool tool,
        string externalId, OfflineDownloadStatus st, CancellationToken cancel)
    {
        IReadOnlyList<string> sources;
        if (tool is IOfflineDownloadFetcher fetcher)
        {
            sources = await fetcher.FetchAsync(externalId, p.WorkDir, ctx, cancel).ConfigureAwait(false);
            if (sources.Count == 0)
                throw new InvalidOperationException("tool reported complete but produced no files");
        }
        else if (st.Files.Count == 0)
        {
            if (!Directory.Exists(p.WorkDir) || !Directory.EnumerateFileSystemEntries(p.WorkDir).Any())
                throw new InvalidOperationException("tool reported complete but produced no files");
            sources = [p.WorkDir];
        }
        else
        {
            sources = st.Files;
        }
        await FinalizeDownloadAsync(ctx, p, sources, cancel).ConfigureAwait(false);
    }

    private async Task FinalizeDownloadAsync(
        ITaskContext ctx, OfflineDownloadPayload p, IReadOnlyList<string> sources, CancellationToken cancel)
    {
        using var targetLease = await AcquireMediaTargetAsync(ctx.Id, p.DestPath, p.MediaTarget, cancel);
        var transferPayload = BuildTransferPayload(p, sources)
            ?? throw new InvalidOperationException("no downloadable files found in the tool output directory");
        if (targetLease != null)
        {
            OfflineMediaTargetPath.ValidateRelativePaths(transferPayload.Files.Select(f => f.Relative));
            await targetLease.ValidateAsync(cancel);
        }
        await ctx.CheckpointAsync(checkpoint: TaskRecoveryJson.Stage("Downloaded")).ConfigureAwait(false);
        await EnsureTransferTaskAsync(p.ToolKey, transferPayload, ctx.Id, cancel).ConfigureAwait(false);
        await ctx.CheckpointAsync(checkpoint: TaskRecoveryJson.Stage("TransferCreated")).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- recovery work builders

    public Func<ITaskContext, CancellationToken, Task> BuildDownloadResumeWork(
        OfflineDownloadPayload payload, string externalId, bool alreadyComplete, OfflineDownloadStatus? status)
        => async (ctx, token) =>
        {
            using (var preflight = await AcquireMediaTargetAsync(ctx.Id, payload.DestPath, payload.MediaTarget, token))
                if (preflight != null) await preflight.ValidateAsync(token);
            var tool = await _toolFactory.ResolveAsync(payload.ToolKey, token).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"unknown offline download tool: {payload.ToolKey}");
            if (!tool.Enabled)
                throw new InvalidOperationException($"offline download tool '{tool.Name}' is not configured");

            OfflineDownloadStatus st;
            if (alreadyComplete && status is not null)
            {
                st = status;
            }
            else
            {
                try
                {
                    st = await PollUntilDoneAsync(tool, externalId, ctx, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    try { await tool.CancelAsync(externalId, CancellationToken.None).ConfigureAwait(false); }
                    catch { }
                    throw;
                }
            }
            await CompleteDownloadAndEnsureTransferAsync(ctx, payload, tool, externalId, st, token)
                .ConfigureAwait(false);
        };

    public Func<ITaskContext, CancellationToken, Task> BuildFinalizeDownloadFromDirectoryWork(OfflineDownloadPayload payload)
        => (ctx, token) => FinalizeDownloadAsync(ctx, payload, [payload.WorkDir], token);

    public Func<ITaskContext, CancellationToken, Task> BuildTransferWork(OfflineTransferPayload payload)
        => (ctx, token) => RunTransferWorkAsync(ctx, payload, token, resume: false, forceOverwrite: false);

    public Func<ITaskContext, CancellationToken, Task> BuildTransferResumeWork(
        OfflineTransferPayload payload, bool forceOverwrite)
        => (ctx, token) => RunTransferWorkAsync(ctx, payload, token, resume: true, forceOverwrite: forceOverwrite);

    public async Task<string> EnsureTransferTaskAsync(
        string toolKey, OfflineTransferPayload payload, string parentTaskId, CancellationToken ct = default)
    {
        // Dedupe key guarantees only one transfer task exists per download task even if
        // the download task is restored and finalized more than once.
        var transferType = OfflineDownloadCatalog.TypesFor(toolKey).Transfer;
        var options = new TaskCreateOptions
        {
            Name = $"transfer {parentTaskId}",
            OwnerId = payload.OwnerId,
            Payload = TaskRecoveryJson.Serialize(payload),
            DedupeKey = "transfer:" + parentTaskId,
        };
        return await _tasks.CreateAsync(transferType, options, BuildTransferWork(payload), ct).ConfigureAwait(false);
    }

    public OfflineTransferPayload? BuildTransferPayload(OfflineDownloadPayload p, IReadOnlyList<string> sources)
    {
        var files = new List<TransferFileEntry>();
        foreach (var src in sources)
        {
            var collected = new List<(string Local, string Relative)>();
            CollectFiles(src, p.WorkDir, collected);
            if (collected.Count == 0) return null; // 共享目录可能尚未同步全部来源。
            foreach (var (local, relative) in collected)
            {
                long size = 0;
                try { size = new FileInfo(local).Length; }
                catch { /* size unknown -> 0 */ }
                files.Add(new TransferFileEntry
                {
                    Local = local,
                    Relative = relative.Replace('\\', '/'),
                    Size = size,
                });
            }
        }
        if (files.Count == 0) return null;
        return new OfflineTransferPayload
        {
            WorkDir = p.WorkDir,
            DestPath = p.DestPath,
            DeletePolicy = p.DeletePolicy,
            OwnerId = p.OwnerId,
            MediaTarget = p.MediaTarget,
            Files = files,
        };
    }

    // ---------------------------------------------------------------- polling / streaming

    /// <summary>
    /// Poll until terminal state. The caller owns external cancellation.
    /// </summary>
    private static async Task<OfflineDownloadStatus> PollUntilDoneAsync(
        IOfflineDownloadTool tool, string externalId,
        ITaskContext progress, CancellationToken cancel)
    {
        using var period = new PeriodicTimer(PollInterval);
        var sw = Stopwatch.StartNew();
        while (await period.WaitForNextTickAsync(cancel))
        {
            var stResp = await tool.GetStatusAsync(externalId, cancel);
            if (stResp.Code != 200 || stResp.Data is null)
            {
                if (sw.Elapsed > PollTimeout)
                    throw new TimeoutException("offline download status polling timed out");
                continue;
            }

            var st = stResp.Data;
            progress.Report(new TaskProgress { Current = st.Downloaded, Total = st.Total });

            switch (st.State)
            {
                case "complete":
                    return st;
                case "error":
                    throw new InvalidOperationException(st.Error ?? "offline download failed");
                case "canceled":
                case "unknown":
                    throw new InvalidOperationException(
                        $"offline download {st.State} (external task {externalId})");
            }

            if (sw.Elapsed > PollTimeout)
                throw new TimeoutException("offline download status polling timed out");
        }
        throw new OperationCanceledException(cancel);
    }

    /// <summary>
    /// SimpleHttp streaming path: GET the URL and upload the response stream straight
    /// into VFS without touching a temp directory.
    /// </summary>
    private async Task RunStreamingAsync(
        string url, string destPath, User user,
        ITaskContext progress, CancellationToken cancel, IOfflineMediaTargetLease? writeLease)
    {
        if (writeLease != null) await writeLease.ValidateAsync(cancel);
        var client = _toolFactory.CreateStreamingClient();
        using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancel);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"http {(int)resp.StatusCode} while downloading {url}");

        var total = resp.Content.Headers.ContentLength ?? 0;
        var name = ResolveRemoteFileName(resp, url);
        if (writeLease != null)
        {
            OfflineMediaTargetPath.ValidateRelativePaths([name]);
            await writeLease.ValidateAsync(cancel);
        }
        var dest = CombineVfsPath(destPath, name);

        var fs = _fsFactory();
        var parent = ParentOf(dest);
        if (parent != "/" && parent.Length > 0)
        {
            var mk = await fs.MkdirAsync(parent, user, cancel);
            if (mk.Code != 200 && !IsAlreadyExists(mk.Message))
                throw new InvalidOperationException(mk.Message);
        }

        await using var src = await resp.Content.ReadAsStreamAsync(cancel);
        await using var counting = new CountingStream(src, n =>
            progress.Report(new TaskProgress { Current = n, Total = total }));
        if (writeLease != null) await writeLease.ValidateAsync(cancel);
        var put = await fs.PutStreamAsync(dest, counting, user, cancel);
        if (writeLease != null) await writeLease.ValidateAsync(cancel);
        if (put.Code != 200) throw new InvalidOperationException(put.Message);
        await progress.RecordItemAsync(name, ItemCompleted, counting.Total, counting.Total, null, cancel);
        progress.Report(new TaskProgress { Current = total > 0 ? total : counting.Total, Total = total });
    }

    // ---------------------------------------------------------------- transfer phase

    /// <summary>
    /// Upload the downloaded files into the VFS destination, preserving relative paths.
    /// In resume mode files already marked Completed are skipped; each uploaded file gets
    /// a persisted checkpoint so a crash mid-transfer does not re-upload everything.
    /// </summary>
    private async Task RunTransferWorkAsync(
        ITaskContext ctx, OfflineTransferPayload p, CancellationToken cancel,
        bool resume, bool forceOverwrite)
    {
        using var writeLease = await AcquireMediaTargetAsync(ctx.Id, p.DestPath, p.MediaTarget, cancel);
        var fs = _fsFactory();
        var user = UserForOwner(p.OwnerId);

        var files = p.Files;
        if (files.Count == 0 && resume)
        {
            var collected = new List<(string Local, string Relative)>();
            CollectFiles(p.WorkDir, p.WorkDir, collected);
            files = collected.Select(x => new TransferFileEntry
            {
                Local = x.Local,
                Relative = x.Relative.Replace('\\', '/'),
                Size = SafeLength(x.Local),
            }).ToList();
        }
        if (files.Count == 0)
            throw new InvalidOperationException("no downloadable files found in the tool output directory");

        // Validate the entire manifest before any write; this includes resumed/forced writes.
        if (writeLease != null)
        {
            OfflineMediaTargetPath.ValidateRelativePaths(files.Select(f => f.Relative));
            ValidateMediaLocalSources(p.WorkDir, files);
            await writeLease.ValidateAsync(cancel);
        }
        var failed = new List<string>();
        var done = 0;
        ctx.Report(new TaskProgress { Current = 0, Total = files.Count });

        foreach (var entry in files)
        {
            cancel.ThrowIfCancellationRequested();
            var relative = entry.Relative.Replace('\\', '/').Trim('/');
            var key = string.IsNullOrEmpty(relative) ? Path.GetFileName(entry.Local) : relative;
            var dest = CombineVfsPath(p.DestPath, relative);

            try
            {
                if (writeLease != null) await writeLease.ValidateAsync(cancel);
                if (resume && !forceOverwrite)
                {
                    var target = await fs.GetAsync(new FsGetReq { Path = dest }, user, cancel);
                    if (target.Code != RespCodes.NotFound)
                        throw new InvalidOperationException("destination changed or unavailable; re-check transfer");
                }
                var parent = ParentOf(dest);
                if (parent != "/" && parent.Length > 0)
                {
                    var mk = await fs.MkdirAsync(parent, user, cancel);
                    if (mk.Code != 200 && !IsAlreadyExists(mk.Message))
                        throw new InvalidOperationException(mk.Message);
                }

                // Always write per-file checkpoints so a transfer interrupted mid-way
                // (even one that never resumed before) can skip verified Completed files.
                await ctx.RecordItemAsync(key, ItemWriting, entry.Size, null, null, cancel).ConfigureAwait(false);

                await using var stream = File.OpenRead(entry.Local);
                if (writeLease != null) await writeLease.ValidateAsync(cancel);
                var put = await fs.PutStreamAsync(dest, stream, user, cancel);
                if (writeLease != null) await writeLease.ValidateAsync(cancel);
                if (put.Code != 200) throw new InvalidOperationException(put.Message);

                await ctx.RecordItemAsync(key, ItemCompleted, entry.Size, entry.Size, null, cancel).ConfigureAwait(false);
                done++;
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OfflineMediaTargetConflictException))
            {
                failed.Add($"{relative}: {ex.Message}");
            }
            ctx.Report(new TaskProgress { Current = done, Total = files.Count });
        }

        if (writeLease != null) await writeLease.ValidateAsync(cancel);
        ApplyDeletePolicy(p.DeletePolicy, uploadSucceeded: failed.Count == 0, p.WorkDir);

        if (failed.Count > 0)
            throw new InvalidOperationException(
                $"{failed.Count}/{files.Count} file(s) failed to transfer: " + string.Join("; ", failed.Take(5)));
    }

    private static void ValidateMediaLocalSources(string workDir, IEnumerable<TransferFileEntry> files)
    {
        if (string.IsNullOrWhiteSpace(workDir)) throw new OfflineMediaTargetConflictException();
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workDir));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        foreach (var file in files)
        {
            var path = Path.GetFullPath(file.Local);
            if (!path.StartsWith(prefix, comparison) || !File.Exists(path))
                throw new OfflineMediaTargetConflictException();
            // Do not follow downloader-created links outside the temporary work area.
            for (var current = path; ; current = Path.GetDirectoryName(current)!)
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new OfflineMediaTargetConflictException();
                if (current.Equals(root, comparison)) break;
                if (!current.StartsWith(prefix, comparison)) throw new OfflineMediaTargetConflictException();
            }
        }
    }

    private static long SafeLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }

    private static User UserForOwner(long ownerId)
        => new() { Id = ownerId > 0 ? ownerId : User.SystemUserId, Username = "task-recovery" };

    // ---------------------------------------------------------------- helpers

    /// <summary>Apply the delete policy to the temp work dir after the transfer attempt.</summary>
    private static void ApplyDeletePolicy(int policy, bool uploadSucceeded, string workDir)
    {
        if (string.IsNullOrEmpty(workDir)) return;
        var shouldDelete = policy switch
        {
            DeleteOnUploadSucceed => uploadSucceeded,
            DeleteOnUploadFailed => !uploadSucceeded,
            DeleteAlways => true,
            _ => false,
        };
        if (!shouldDelete) return;
        try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); }
        catch { /* cleanup failure must not hide the transfer result */ }
    }

    /// <summary>
    /// Flatten a produced file/dir into (local path, path relative to workDir).
    /// Paths escaping workDir are ignored.
    /// </summary>
    private static void CollectFiles(string source, string workDir, List<(string Local, string Relative)> sink)
    {
        var rootFull = Path.GetFullPath(workDir);
        string full;
        try { full = Path.GetFullPath(source); }
        catch { return; }

        if (!IsUnderDirectory(full, rootFull)) return;

        if (File.Exists(full))
        {
            if (full.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) return;
            sink.Add((full, Path.GetRelativePath(rootFull, full)));
            return;
        }
        if (!Directory.Exists(full)) return;

        foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
        {
            if (file.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) continue;
            sink.Add((file, Path.GetRelativePath(rootFull, file)));
        }
    }

    private static bool IsUnderDirectory(string path, string dir)
    {
        if (string.Equals(path, dir, StringComparison.OrdinalIgnoreCase)) return true;
        var prefix = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                     + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Combine VFS destination dir and a relative path (normalizing separators).</summary>
    private static string CombineVfsPath(string destPath, string relative)
    {
        var rel = relative.Replace('\\', '/').Trim('/');
        var dest = destPath.TrimEnd('/');
        return string.IsNullOrEmpty(rel) ? dest : dest + "/" + rel;
    }

    /// <summary>Parent VFS path (root is <c>/</c>).</summary>
    private static string ParentOf(string path)
    {
        var clean = path.TrimEnd('/');
        var idx = clean.LastIndexOf('/');
        return idx <= 0 ? "/" : clean[..idx];
    }

    private static bool IsAlreadyExists(string? message)
        => message is not null && message.Contains("exist", StringComparison.OrdinalIgnoreCase);

    private static string ResolveRemoteFileName(HttpResponseMessage resp, string url)
    {
        var candidate = resp.Content.Headers.ContentDisposition?.FileName?.Trim('"');
        if (string.IsNullOrWhiteSpace(candidate) && Uri.TryCreate(url, UriKind.Absolute, out var uri))
            candidate = uri.AbsolutePath;
        if (!string.IsNullOrWhiteSpace(candidate))
        {
            try { candidate = Uri.UnescapeDataString(candidate); }
            catch (UriFormatException) { }
            var name = Path.GetFileName(candidate);
            if (!string.IsNullOrWhiteSpace(name)) return name;
        }
        return "download.bin";
    }

    private async Task<string> GetSettingAsync(string key, string fallback)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var svc = scope.ServiceProvider.GetRequiredService<ISettingService>();
            var r = await svc.GetAsync(key);
            return (r.Code == 200 && r.Data is not null && !string.IsNullOrWhiteSpace(r.Data.Value))
                ? r.Data.Value
                : fallback;
        }
        catch { return fallback; }
    }

    /// <summary>Counting stream that reports bytes read so streaming uploads show progress.</summary>
    private sealed class CountingStream : Stream
    {
        private readonly Stream _inner;
        private readonly Action<long> _onRead;
        private long _total;

        public CountingStream(Stream inner, Action<long> onRead)
        {
            _inner = inner;
            _onRead = onRead;
        }

        public long Total => Interlocked.Read(ref _total);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length
        {
            get { try { return _inner.Length; } catch { return 0; } }
        }
        public override long Position { get => Total; set => throw new NotSupportedException(); }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = _inner.Read(buffer, offset, count);
            if (n > 0) Interlocked.Add(ref _total, n);
            _onRead(Total);
            return n;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            var n = await _inner.ReadAsync(buffer.AsMemory(offset, count), ct);
            if (n > 0) Interlocked.Add(ref _total, n);
            _onRead(Total);
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var n = await _inner.ReadAsync(buffer, ct);
            if (n > 0) Interlocked.Add(ref _total, n);
            _onRead(Total);
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await _inner.DisposeAsync();
            await base.DisposeAsync();
        }
    }
}
