using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Configuration;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Infrastructure.TaskRecovery;

namespace OpenList.Tests;

/// <summary>
/// E3.2 acceptance tests: external offline downloader takeover and transfer-task dedupe.
/// Covers queued tasks continuing after restart, status mapping without resubmitting the URL,
/// and exactly-one transfer task per download task (including across restarts).
/// </summary>
public class TaskRecoveryDownloadTests
{
    // ------------------------------------------------------------------ handler tests

    [Test]
    public async Task ThunderTransfer_ResumesOnlyMissingFile()
    {
        using var mount = new MountService();
        var disk = new OpenList.Vfs.MemoryFileSystem();
        mount.Root.Mount("/disk", disk);
        using (var stream = disk.OpenFile("/first", FileMode.Create, FileAccess.Write)) stream.WriteByte(1);
        var dir = NewTempDir();
        try
        {
            var second = Path.Combine(dir, "second");
            await File.WriteAllBytesAsync(second, [2]);
            var support = new FakeSupport();
            var handler = new TransferRecoveryHandler(mount, support);
            var context = new TaskRecoveryContext
            {
                TaskId = "transfer-1", Type = TaskType.ThunderTransfer,
                Items = [new TaskItem { RelativePath = "first", Stage = "Completed" }],
                Payload = TaskRecoveryJson.Serialize(new OfflineTransferPayload
                {
                    WorkDir = dir, DestPath = "/disk",
                    Files = [new() { Relative = "first", Local = Path.Combine(dir, "first"), Size = 1 },
                             new() { Relative = "second", Local = second, Size = 1 }],
                }),
            };
            await Assert.That((await handler.ReconcileAsync(context)).Action).IsEqualTo(TaskRecoveryAction.Retry);
            await Assert.That(support.TransferFiles.Single().Relative).IsEqualTo("second");
            using (var stream = disk.OpenFile("/second", FileMode.Create, FileAccess.Write)) stream.WriteByte(3);
            await Assert.That((await handler.ReconcileAsync(context)).Action).IsEqualTo(TaskRecoveryAction.NeedsConfirmation);
            await Assert.That(support.TransferFiles.Single().Relative).IsEqualTo("second");
        }
        finally { TryDeleteDir(dir); }
    }

    [Test]
    public async Task QueuedDownload_WithoutCheckpoint_Restarts_From_Persisted_Payload()
    {
        var tool = new FakeTool();
        var tools = new FakeToolFactory { Tool = tool };
        var support = new FakeSupport();
        var handler = new DownloadRecoveryHandler(tools, support);

        var outcome = await handler.ReconcileAsync(NewContext(NewPayload(workDir: "/tmp/no-such-queued-dir")));

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.Retry);
        await Assert.That(support.DownloadWorkBuilt).IsTrue();
        await Assert.That(tool.AddCalls).IsEqualTo(0);
        await Assert.That(tool.StatusCalls).IsEqualTo(0);
    }

    [Test]
    public async Task RunningDownload_TakesOverPolling_Without_Resubmitting()
    {
        var tool = new FakeTool
        {
            OnStatus = () => Resp<OfflineDownloadStatus>.Ok(new OfflineDownloadStatus
            {
                State = "running", Downloaded = 10, Total = 100,
            }),
        };
        var tools = new FakeToolFactory { Tool = tool };
        var support = new FakeSupport();
        var handler = new DownloadRecoveryHandler(tools, support);

        var ctx = NewContext(
            NewPayload(workDir: "/tmp/running"), externalId: "ext-42",
            checkpoint: TaskRecoveryJson.Stage("Submitted"));
        var outcome = await handler.ReconcileAsync(ctx);

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.Retry);
        await Assert.That(support.ResumeWorkBuilt).IsTrue();
        await Assert.That(support.ResumeAlreadyComplete).IsFalse();
        await Assert.That(support.ResumeExternalId).IsEqualTo("ext-42");
        await Assert.That(tool.AddCalls).IsEqualTo(0);
        await Assert.That(tool.StatusCalls).IsEqualTo(1);
    }

    [Test]
    public async Task CompletedDownload_Resumes_At_Transfer()
    {
        var workDir = NewTempDir();
        var produced = Path.Combine(workDir, "movie.mkv");
        await File.WriteAllTextAsync(produced, "data");
        try
        {
            var tool = new FakeTool
            {
                OnStatus = () => Resp<OfflineDownloadStatus>.Ok(new OfflineDownloadStatus
                {
                    State = "complete", Files = [produced],
                }),
            };
            var support = new FakeSupport();
            var handler = new DownloadRecoveryHandler(new FakeToolFactory { Tool = tool }, support);

            var ctx = NewContext(
                NewPayload(workDir: workDir), externalId: "ext-7",
                checkpoint: TaskRecoveryJson.Stage("Submitted"));
            var outcome = await handler.ReconcileAsync(ctx);

            await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.Retry);
            await Assert.That(support.ResumeWorkBuilt).IsTrue();
            await Assert.That(support.ResumeAlreadyComplete).IsTrue();
            await Assert.That(tool.AddCalls).IsEqualTo(0);
        }
        finally
        {
            TryDeleteDir(workDir);
        }
    }

    [Test]
    public async Task PausedDownload_NeedsConfirmation_Without_Resume_Or_Submit()
    {
        var tool = new FakeTool
        {
            OnStatus = () => Resp<OfflineDownloadStatus>.Ok(new OfflineDownloadStatus { State = "paused" }),
        };
        var support = new FakeSupport();
        var handler = new DownloadRecoveryHandler(new FakeToolFactory { Tool = tool }, support);

        var ctx = NewContext(
            NewPayload(workDir: "/tmp/paused"), externalId: "ext-8",
            checkpoint: TaskRecoveryJson.Stage("Submitted"));
        var outcome = await handler.ReconcileAsync(ctx);

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.NeedsConfirmation);
        await Assert.That(outcome.Message).Contains("paused");
        await Assert.That(support.ResumeWorkBuilt).IsFalse();
        await Assert.That(tool.AddCalls).IsEqualTo(0);
    }

    [Test]
    public async Task FailedDownload_IsUnrecoverable_WithToolError()
    {
        var tool = new FakeTool
        {
            OnStatus = () => Resp<OfflineDownloadStatus>.Ok(new OfflineDownloadStatus
            {
                State = "error", Error = "disk full",
            }),
        };
        var support = new FakeSupport();
        var handler = new DownloadRecoveryHandler(new FakeToolFactory { Tool = tool }, support);

        var ctx = NewContext(
            NewPayload(workDir: "/tmp/failed"), externalId: "ext-9",
            checkpoint: TaskRecoveryJson.Stage("Submitted"));
        var outcome = await handler.ReconcileAsync(ctx);

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.Unrecoverable);
        await Assert.That(outcome.Message).Contains("disk full");
        await Assert.That(outcome.Message).Contains("re-initiate");
        await Assert.That(tool.AddCalls).IsEqualTo(0);
    }

    [Test]
    public async Task CanceledDownload_IsUnrecoverable()
    {
        var tool = new FakeTool
        {
            OnStatus = () => Resp<OfflineDownloadStatus>.Ok(new OfflineDownloadStatus { State = "canceled" }),
        };
        var handler = new DownloadRecoveryHandler(new FakeToolFactory { Tool = tool }, new FakeSupport());

        var ctx = NewContext(
            NewPayload(workDir: "/tmp/canceled"), externalId: "ext-10",
            checkpoint: TaskRecoveryJson.Stage("Submitted"));
        var outcome = await handler.ReconcileAsync(ctx);

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.Unrecoverable);
        await Assert.That(outcome.Message).Contains("re-initiate");
    }

    [Test]
    public async Task UnknownExternalTask_WithoutTempFiles_NeedsConfirmation()
    {
        var tool = new FakeTool
        {
            OnStatus = () => Resp<OfflineDownloadStatus>.Ok(new OfflineDownloadStatus { State = "unknown" }),
        };
        var support = new FakeSupport();
        var handler = new DownloadRecoveryHandler(new FakeToolFactory { Tool = tool }, support);

        var ctx = NewContext(
            NewPayload(workDir: Path.Combine(Path.GetTempPath(), "openlist-no-such-" + Guid.NewGuid().ToString("N"))),
            externalId: "ext-11", checkpoint: TaskRecoveryJson.Stage("Submitted"));
        var outcome = await handler.ReconcileAsync(ctx);

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.NeedsConfirmation);
        await Assert.That(outcome.RetryWork).IsNull();
        await Assert.That(tool.AddCalls).IsEqualTo(0);
    }

    [Test]
    public async Task UnknownExternalTask_WithTempFiles_Offers_Confirmed_Transfer()
    {
        var workDir = NewTempDir();
        await File.WriteAllTextAsync(Path.Combine(workDir, "movie.mkv"), "partial");
        try
        {
            var tool = new FakeTool
            {
                OnStatus = () => Resp<OfflineDownloadStatus>.Ok(new OfflineDownloadStatus { State = "unknown" }),
            };
            var support = new FakeSupport();
            var handler = new DownloadRecoveryHandler(new FakeToolFactory { Tool = tool }, support);

            var ctx = NewContext(
                NewPayload(workDir: workDir), externalId: "ext-12",
                checkpoint: TaskRecoveryJson.Stage("Submitted"));
            var outcome = await handler.ReconcileAsync(ctx);

            await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.NeedsConfirmation);
            await Assert.That(outcome.RetryWork).IsNotNull();
            await Assert.That(support.FinalizeWorkBuilt).IsTrue();
            await Assert.That(tool.AddCalls).IsEqualTo(0);
        }
        finally
        {
            TryDeleteDir(workDir);
        }
    }

    [Test]
    public async Task StatusQueryFailure_RetriesLater_Without_Submit()
    {
        var tool = new FakeTool
        {
            OnStatus = () => Resp<OfflineDownloadStatus>.Fail("upstream unavailable", 503),
        };
        var support = new FakeSupport();
        var handler = new DownloadRecoveryHandler(new FakeToolFactory { Tool = tool }, support);

        var ctx = NewContext(
            NewPayload(workDir: "/tmp/unavailable"), externalId: "ext-13",
            checkpoint: TaskRecoveryJson.Stage("Submitted"));
        var outcome = await handler.ReconcileAsync(ctx);

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.RetryLater);
        await Assert.That(outcome.Message).Contains("temporarily");
        await Assert.That(support.DownloadWorkBuilt).IsFalse();
        await Assert.That(tool.AddCalls).IsEqualTo(0);
    }

    [Test]
    public async Task StatusQueryException_RetriesLater()
    {
        var tool = new FakeTool { ThrowOnStatus = true };
        var handler = new DownloadRecoveryHandler(new FakeToolFactory { Tool = tool }, new FakeSupport());

        var ctx = NewContext(
            NewPayload(workDir: "/tmp/exception"), externalId: "ext-14",
            checkpoint: TaskRecoveryJson.Stage("Submitted"));
        var outcome = await handler.ReconcileAsync(ctx);

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.RetryLater);
        await Assert.That(tool.AddCalls).IsEqualTo(0);
    }

    [Test]
    public async Task DisabledTool_RetriesLater()
    {
        var tool = new FakeTool { Enabled = false };
        var handler = new DownloadRecoveryHandler(new FakeToolFactory { Tool = tool }, new FakeSupport());

        var ctx = NewContext(
            NewPayload(workDir: "/tmp/disabled"), externalId: "ext-15",
            checkpoint: TaskRecoveryJson.Stage("Submitted"));
        var outcome = await handler.ReconcileAsync(ctx);

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.RetryLater);
        await Assert.That(outcome.Message).Contains("not configured");
    }

    [Test]
    public async Task UnknownTool_IsUnrecoverable()
    {
        var handler = new DownloadRecoveryHandler(new FakeToolFactory { Tool = null }, new FakeSupport());

        var ctx = NewContext(NewPayload(workDir: "/tmp/missing"),
            checkpoint: TaskRecoveryJson.Stage("Submitting"));
        var outcome = await handler.ReconcileAsync(ctx);

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.Unrecoverable);
        await Assert.That(outcome.Message).Contains("re-initiate");
    }

    [Test]
    public async Task SubmittingCrash_WithoutExternalId_NeedsConfirmation_And_Does_Not_Submit()
    {
        var tool = new FakeTool();
        var handler = new DownloadRecoveryHandler(new FakeToolFactory { Tool = tool }, new FakeSupport());

        var ctx = NewContext(
            NewPayload(workDir: Path.Combine(Path.GetTempPath(), "openlist-empty-" + Guid.NewGuid().ToString("N"))),
            checkpoint: TaskRecoveryJson.Stage("Submitting"));
        var outcome = await handler.ReconcileAsync(ctx);

        await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.NeedsConfirmation);
        await Assert.That(outcome.RetryWork).IsNull();
        await Assert.That(tool.AddCalls).IsEqualTo(0);
        await Assert.That(tool.StatusCalls).IsEqualTo(0);
    }

    [Test]
    public async Task SubmittingCrash_WithTempFiles_Offers_Confirmed_Transfer()
    {
        var workDir = NewTempDir();
        await File.WriteAllTextAsync(Path.Combine(workDir, "movie.mkv"), "data");
        try
        {
            var tool = new FakeTool();
            var support = new FakeSupport();
            var handler = new DownloadRecoveryHandler(new FakeToolFactory { Tool = tool }, support);

            var ctx = NewContext(
                NewPayload(workDir: workDir), checkpoint: TaskRecoveryJson.Stage("Submitting"));
            var outcome = await handler.ReconcileAsync(ctx);

            await Assert.That(outcome.Action).IsEqualTo(TaskRecoveryAction.NeedsConfirmation);
            await Assert.That(outcome.RetryWork).IsNotNull();
            await Assert.That(support.FinalizeWorkBuilt).IsTrue();
            await Assert.That(tool.AddCalls).IsEqualTo(0);
        }
        finally
        {
            TryDeleteDir(workDir);
        }
    }

    [Test]
    public async Task StreamingDownload_Coverage_Queued_Interrupted_Completed()
    {
        var handler = new DownloadRecoveryHandler(new FakeToolFactory { Tool = new FakeTool() }, new FakeSupport());

        var queued = await handler.ReconcileAsync(NewContext(NewPayload(streaming: true)));
        await Assert.That(queued.Action).IsEqualTo(TaskRecoveryAction.Retry);

        var interrupted = await handler.ReconcileAsync(
            NewContext(NewPayload(streaming: true), checkpoint: TaskRecoveryJson.Stage("Submitting")));
        await Assert.That(interrupted.Action).IsEqualTo(TaskRecoveryAction.Unrecoverable);

        var completed = await handler.ReconcileAsync(
            NewContext(NewPayload(streaming: true), checkpoint: TaskRecoveryJson.Stage("Completed")));
        await Assert.That(completed.Action).IsEqualTo(TaskRecoveryAction.Completed);
    }

    [Test]
    public async Task CanHandle_Matches_Download_Types_Only()
    {
        var handler = new DownloadRecoveryHandler(new FakeToolFactory(), new FakeSupport());
        await Assert.That(handler.CanHandle(TaskType.Aria2Down)).IsTrue();
        await Assert.That(handler.CanHandle(TaskType.OfflineDownload)).IsTrue();
        await Assert.That(handler.CanHandle(TaskType.QbitDown)).IsTrue();
        await Assert.That(handler.CanHandle(TaskType.Aria2Transfer)).IsFalse();
        await Assert.That(handler.CanHandle(TaskType.Copy)).IsFalse();
    }

    // ------------------------------------------------------------------ dedupe tests

    [Test]
    public async Task CreateAsync_DedupeKey_Reuses_Existing_Task_And_Writes_Single_Row()
    {
        var path = NewDbPath();
        await using var provider = NewProvider(path);
        try
        {
            await EnsureSchemaAsync(provider);
            var scopes = provider.GetRequiredService<IServiceScopeFactory>();
            var svc = new TaskService(scopes: scopes);
            var runs = 0;

            Task Work(ITaskContext ctx, CancellationToken ct)
            {
                Interlocked.Increment(ref runs);
                return Task.CompletedTask;
            }

            var id1 = await svc.CreateAsync(TaskType.Aria2Transfer,
                new TaskCreateOptions
                {
                    Name = "transfer aria2-1", DedupeKey = "transfer:aria2-1",
                    Payload = TaskRecoveryJson.Serialize(new OfflineTransferPayload()),
                }, Work);
            await Assert.That(await WaitForStateAsync(provider, id1, TaskState.Succeeded)).IsNotNull();

            var id2 = await svc.CreateAsync(TaskType.Aria2Transfer,
                new TaskCreateOptions { Name = "duplicate", DedupeKey = "transfer:aria2-1" }, Work);
            await Task.Delay(100);

            await Assert.That(id2).IsEqualTo(id1);
            await Assert.That(runs).IsEqualTo(1);

            using var scope = provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var rows = await db.BackgroundTasks.AsNoTracking()
                .Where(t => t.DedupeKey == "transfer:aria2-1").ToListAsync();
            await Assert.That(rows.Count).IsEqualTo(1);
            await Assert.That(rows[0].Name).IsEqualTo("transfer aria2-1");
        }
        finally
        {
            DeleteDb(path);
        }
    }

    [Test]
    public async Task DedupeKey_AfterRestart_Reuses_Persisted_Task_With_Payload_For_Recheck()
    {
        var path = NewDbPath();
        var tool = new FakeTool
        {
            OnStatus = () => Resp<OfflineDownloadStatus>.Ok(new OfflineDownloadStatus { State = "paused" }),
        };
        var tools = new FakeToolFactory { Tool = tool };
        var support = new FakeSupport();
        await using var provider = NewProvider(path, s =>
        {
            s.AddSingleton<IOfflineDownloadToolFactory>(tools);
            s.AddSingleton<IOfflineDownloadRecoverySupport>(support);
            s.AddSingleton<ITaskRecoveryHandler, DownloadRecoveryHandler>();
        });
        try
        {
            await EnsureSchemaAsync(provider);
            var scopes = provider.GetRequiredService<IServiceScopeFactory>();
            var payload = NewPayload(workDir: "/tmp/recheck");

            var first = new TaskService(scopes: scopes);
            var tid = await first.CreateAsync(TaskType.Aria2Down,
                new TaskCreateOptions
                {
                    Name = "download", DedupeKey = "download:dedupe-1",
                    Payload = TaskRecoveryJson.Serialize(payload), ExternalId = "ext-recheck",
                },
                async (ctx, ct) =>
                {
                    await ctx.CheckpointAsync(
                        externalId: "ext-recheck",
                        checkpoint: TaskRecoveryJson.Stage("Submitted"));
                    throw new InvalidOperationException("boom");
                });
            await Assert.That(await WaitForStateAsync(provider, tid, TaskState.Errored)).IsNotNull();

            // Fresh service instance simulates a restarted process; dedupe reuses the row.
            var second = new TaskService(scopes: scopes);
            var runs = 0;
            var reused = await second.CreateAsync(TaskType.Aria2Down,
                new TaskCreateOptions { DedupeKey = "download:dedupe-1" },
                (ctx, ct) => { runs++; return Task.CompletedTask; });

            await Assert.That(reused).IsEqualTo(tid);
            await Assert.That(runs).IsEqualTo(0);

            // Re-check needs the payload; a record materialized without it would be unrecoverable.
            var rechecked = await second.RecheckAsync(TaskType.Aria2Down, tid);
            await Assert.That(rechecked.Code).IsEqualTo(200);
            await Assert.That(rechecked.Data!.Recovery).IsEqualTo(TaskRecoveryState.NeedsConfirmation);
            await Assert.That(rechecked.Data.Error).Contains("paused");
            await Assert.That(tool.AddCalls).IsEqualTo(0);
        }
        finally
        {
            DeleteDb(path);
        }
    }

    [Test]
    public async Task EnsureTransferTaskAsync_Is_Idempotent_Across_Restart()
    {
        var path = NewDbPath();
        var workDir = NewTempDir();
        await using var provider = NewProvider(path);
        try
        {
            await EnsureSchemaAsync(provider);
            var scopes = provider.GetRequiredService<IServiceScopeFactory>();
            var payload = new OfflineTransferPayload
            {
                WorkDir = workDir, DestPath = "/dest", OwnerId = 1,
            };

            var firstTasks = new TaskService(scopes: scopes);
            var firstSvc = new OfflineDownloadService(
                firstTasks, () => null!, scopes, new FakeToolFactory());
            var id1 = await firstSvc.EnsureTransferTaskAsync("aria2", payload, "aria2-9");
            await Assert.That(id1).StartsWith("aria2transfer-");
            await Assert.That(await WaitForRowAsync(provider, id1)).IsNotNull();

            // Same process: parent finalizes again -> same transfer task.
            var id2 = await firstSvc.EnsureTransferTaskAsync("aria2", payload, "aria2-9");
            await Assert.That(id2).IsEqualTo(id1);

            // Another process (restart): dedupe resolves through the persisted row.
            var secondTasks = new TaskService(scopes: scopes);
            var secondSvc = new OfflineDownloadService(
                secondTasks, () => null!, scopes, new FakeToolFactory());
            var id3 = await secondSvc.EnsureTransferTaskAsync("aria2", payload, "aria2-9");
            await Assert.That(id3).IsEqualTo(id1);

            using var scope = provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var count = await db.BackgroundTasks.AsNoTracking()
                .CountAsync(t => t.DedupeKey == "transfer:aria2-9");
            await Assert.That(count).IsEqualTo(1);
        }
        finally
        {
            TryDeleteDir(workDir);
            DeleteDb(path);
        }
    }

    // ------------------------------------------------------------------ fakes and helpers

    private static OfflineDownloadPayload NewPayload(
        string workDir = "", bool streaming = false, string toolKey = "aria2") => new()
        {
            ToolKey = toolKey,
            Url = "https://example.test/movie.mkv",
            WorkDir = workDir,
            DestPath = "/dest",
            DeletePolicy = 0,
            Streaming = streaming,
            OwnerId = 1,
        };

    private static TaskRecoveryContext NewContext(
        OfflineDownloadPayload payload, string? externalId = null, string? checkpoint = null) => new()
        {
            TaskId = "aria2-1",
            Type = TaskType.Aria2Down,
            Name = "download",
            Payload = TaskRecoveryJson.Serialize(payload),
            ExternalId = externalId,
            OwnerId = 1,
            LastState = TaskState.Running,
            RecoveryState = TaskRecoveryState.Reconciling,
            Checkpoint = checkpoint,
        };

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "openlist-e32-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class FakeTool : IOfflineDownloadTool
    {
        public string Name => "fake";
        public bool Enabled { get; set; } = true;
        public Func<Resp<OfflineDownloadStatus>>? OnStatus { get; set; }
        public bool ThrowOnStatus { get; set; }
        public int AddCalls;
        public int StatusCalls;

        public Task<Resp<string>> AddDownloadAsync(string url, string downloadDir, CancellationToken ct = default)
        {
            AddCalls++;
            return Task.FromResult(Resp<string>.Ok("ext-1"));
        }

        public Task<Resp> CancelAsync(string taskId, CancellationToken ct = default)
            => Task.FromResult(Resp.Ok());

        public Task<Resp<OfflineDownloadStatus>> GetStatusAsync(string taskId, CancellationToken ct = default)
        {
            StatusCalls++;
            if (ThrowOnStatus)
                throw new HttpRequestException("connection refused");
            return Task.FromResult(OnStatus?.Invoke()
                ?? Resp<OfflineDownloadStatus>.Fail("unexpected", 500));
        }
    }

    private sealed class FakeToolFactory : IOfflineDownloadToolFactory
    {
        public IOfflineDownloadTool? Tool { get; set; }

        public Task<IOfflineDownloadTool?> ResolveAsync(string toolKey, CancellationToken ct = default)
            => Task.FromResult(Tool);

        public HttpClient CreateStreamingClient() => new();
    }

    private sealed class FakeSupport : IOfflineDownloadRecoverySupport
    {
        public bool DownloadWorkBuilt;
        public bool ResumeWorkBuilt;
        public bool FinalizeWorkBuilt;
        public bool TransferWorkBuilt;
        public bool TransferResumeWorkBuilt;
        public List<TransferFileEntry> TransferFiles = [];
        public bool TransferPayloadBuilt;
        public bool? ResumeAlreadyComplete;
        public string? ResumeExternalId;
        public bool? ResumeForceOverwrite;

        private static Func<ITaskContext, CancellationToken, Task> Noop => (_, _) => Task.CompletedTask;

        public Task<string> EnsureTransferTaskAsync(
            string toolKey, OfflineTransferPayload payload, string parentTaskId, CancellationToken ct = default)
            => Task.FromResult("transfer-of-" + parentTaskId);

        public Func<ITaskContext, CancellationToken, Task> BuildDownloadWork(OfflineDownloadPayload payload)
        {
            DownloadWorkBuilt = true;
            return Noop;
        }

        public Func<ITaskContext, CancellationToken, Task> BuildDownloadResumeWork(
            OfflineDownloadPayload payload, string externalId, bool alreadyComplete, OfflineDownloadStatus? status)
        {
            ResumeWorkBuilt = true;
            ResumeAlreadyComplete = alreadyComplete;
            ResumeExternalId = externalId;
            return Noop;
        }

        public Func<ITaskContext, CancellationToken, Task> BuildFinalizeDownloadFromDirectoryWork(
            OfflineDownloadPayload payload)
        {
            FinalizeWorkBuilt = true;
            return Noop;
        }

        public Func<ITaskContext, CancellationToken, Task> BuildTransferWork(OfflineTransferPayload payload)
        {
            TransferWorkBuilt = true;
            return Noop;
        }

        public Func<ITaskContext, CancellationToken, Task> BuildTransferResumeWork(
            OfflineTransferPayload payload, bool forceOverwrite)
        {
            TransferResumeWorkBuilt = true;
            TransferFiles = payload.Files;
            ResumeForceOverwrite = forceOverwrite;
            return Noop;
        }

        public OfflineTransferPayload? BuildTransferPayload(
            OfflineDownloadPayload p, IReadOnlyList<string> sources)
        {
            TransferPayloadBuilt = true;
            return new OfflineTransferPayload { WorkDir = p.WorkDir, DestPath = p.DestPath };
        }
    }

    private static string NewDbPath() =>
        Path.Combine(Path.GetTempPath(), $"openlist-e32-{Guid.NewGuid():N}.db");

    private static ServiceProvider NewProvider(string path, Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(new DatabaseConfig());
        services.AddDbContext<OpenListDbContext>(o => o.UseSqlite($"Data Source={path}"));
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static async Task EnsureSchemaAsync(ServiceProvider provider)
    {
        using var scope = provider.CreateScope();
        await scope.ServiceProvider.GetRequiredService<OpenListDbContext>().Database.EnsureCreatedAsync();
    }

    private static async Task<BackgroundTask?> WaitForStateAsync(
        ServiceProvider provider, string tid, TaskState expected)
    {
        BackgroundTask? row = null;
        for (var i = 0; i < 100; i++)
        {
            using var scope = provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            row = await db.BackgroundTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tid);
            if (row?.State == expected) return row;
            await Task.Delay(20);
        }
        return row?.State == expected ? row : null;
    }

    private static async Task<BackgroundTask?> WaitForRowAsync(ServiceProvider provider, string tid)
    {
        for (var i = 0; i < 100; i++)
        {
            using var scope = provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var row = await db.BackgroundTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tid);
            if (row is not null) return row;
            await Task.Delay(20);
        }
        return null;
    }

    private static void DeleteDb(string path)
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(path); } catch (IOException) { }
    }
}
