using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Configuration;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;

namespace OpenList.Tests;

/// <summary>
/// E3.5 acceptance tests: confirmation / re-check / pending APIs and the strict delete-source rule.
/// Uses a real SQLite provider and a scripted recovery handler to drive restart reconciliation.
/// </summary>
public class TaskRecoveryConfirmTests
{
    // ------------------------------------------------------------------ pending list

    [Test]
    public async Task PendingAsync_Lists_NeedsConfirmation_Tasks_Across_Types()
    {
        await using var h = await Harness.CreateAsync();
        h.Handler.Outcome = TaskRecoveryOutcome.NeedsConfirmation("ambiguous state");

        var copyId = await h.CreateInterruptedTaskAsync(TaskType.Copy);
        var moveId = await h.CreateInterruptedTaskAsync(TaskType.Move);
        var svc = await h.RestoreAsync();

        // A normal completed task must not show up in the pending list.
        var doneId = await svc.CreateAsync(TaskType.Copy,
            new TaskCreateOptions { Name = "done", OwnerId = 1, Payload = "{}" },
            (ctx, ct) => Task.CompletedTask);
        await WaitForStateAsync(h.Provider, doneId, TaskState.Succeeded);

        var pending = await svc.PendingAsync();
        await Assert.That(pending.Code).IsEqualTo(200);
        var ids = pending.Data!.Select(t => t.Id).ToList();
        await Assert.That(ids.Count).IsEqualTo(2);
        await Assert.That(ids.Contains(copyId)).IsTrue();
        await Assert.That(ids.Contains(moveId)).IsTrue();
        await Assert.That(ids.Contains(doneId)).IsFalse();
        await Assert.That(pending.Data.All(t => t.Recovery == TaskRecoveryState.NeedsConfirmation)).IsTrue();
        await Assert.That(pending.Data.All(t => t.RecoveryMessage == "ambiguous state")).IsTrue();
    }

    // ------------------------------------------------------------------ confirm decisions

    [Test]
    public async Task ConfirmAsync_Complete_Marks_Succeeded_And_Returns_Info()
    {
        await using var h = await Harness.CreateAsync();
        h.Handler.Outcome = TaskRecoveryOutcome.NeedsConfirmation("ambiguous state");
        var tid = await h.CreateInterruptedTaskAsync(TaskType.Copy);
        var svc = await h.RestoreAsync();

        var resp = await svc.ConfirmAsync(TaskType.Copy, tid, TaskConfirmDecision.Complete);

        await Assert.That(resp.Code).IsEqualTo(200);
        await Assert.That(resp.Data).IsNotNull();
        await Assert.That(resp.Data!.State).IsEqualTo(TaskState.Succeeded);
        await Assert.That(resp.Data.Recovery).IsEqualTo(TaskRecoveryState.Reconciled);
        await Assert.That((await svc.PendingAsync()).Data!.Count).IsEqualTo(0);

        var row = await WaitForStateAsync(h.Provider, tid, TaskState.Succeeded);
        await Assert.That(row!.RecoveryState).IsEqualTo(TaskRecoveryState.Reconciled);

        // Confirming again is rejected: the task no longer awaits confirmation.
        var again = await svc.ConfirmAsync(TaskType.Copy, tid, TaskConfirmDecision.Complete);
        await Assert.That(again.Code).IsEqualTo(400);
    }

    [Test]
    public async Task ConfirmAsync_Retry_Rebuilds_And_Runs_RetryWork_After_Restart()
    {
        await using var h = await Harness.CreateAsync();
        var retryRuns = 0;
        h.Handler.Outcome = TaskRecoveryOutcome.NeedsConfirmation("ambiguous state",
            retryWork: (ctx, ct) => { Interlocked.Increment(ref retryRuns); return Task.CompletedTask; });
        var tid = await h.CreateInterruptedTaskAsync(TaskType.Copy);
        var svc = await h.RestoreAsync();

        var resp = await svc.ConfirmAsync(TaskType.Copy, tid, TaskConfirmDecision.Retry);

        await Assert.That(resp.Code).IsEqualTo(200);
        await Assert.That(resp.Data).IsNotNull();
        // The returned TaskInfo is the live record, so the scheduled run may already have
        // moved it past Pending by the time we inspect it.
        await Assert.That(await WaitForStateAsync(h.Provider, tid, TaskState.Succeeded)).IsNotNull();
        await Assert.That(resp.Data!.State).IsEqualTo(TaskState.Succeeded);
        await Assert.That(retryRuns).IsEqualTo(1);
    }

    [Test]
    public async Task ConfirmAsync_DeleteSource_Without_DeleteWork_Rejects_And_Never_Runs_Retry()
    {
        await using var h = await Harness.CreateAsync();
        var retryRuns = 0;
        h.Handler.Outcome = TaskRecoveryOutcome.NeedsConfirmation("ambiguous state",
            retryWork: (ctx, ct) => { Interlocked.Increment(ref retryRuns); return Task.CompletedTask; });
        var tid = await h.CreateInterruptedTaskAsync(TaskType.Move);
        var svc = await h.RestoreAsync();

        // Delete-source is unavailable for this task: the request must fail instead of
        // falling back to the retry workload (which would overwrite instead of deleting).
        var resp = await svc.ConfirmAsync(TaskType.Move, tid, TaskConfirmDecision.DeleteSource);

        await Assert.That(resp.Code).IsEqualTo(400);
        await Assert.That(resp.Message).Contains("delete-source");
        await Task.Delay(100);
        await Assert.That(retryRuns).IsEqualTo(0);
        var info = await svc.InfoAsync(TaskType.Move, tid);
        await Assert.That(info.Data!.Recovery).IsEqualTo(TaskRecoveryState.NeedsConfirmation);
        await Assert.That(info.Data.State).IsEqualTo(TaskState.Errored);
    }

    [Test]
    public async Task ConfirmAsync_DeleteSource_Runs_DeleteWork_Only()
    {
        await using var h = await Harness.CreateAsync();
        var retryRuns = 0;
        var deleteRuns = 0;
        h.Handler.Outcome = TaskRecoveryOutcome.NeedsConfirmation("ambiguous state",
            retryWork: (ctx, ct) => { Interlocked.Increment(ref retryRuns); return Task.CompletedTask; },
            deleteSourceWork: (ctx, ct) => { Interlocked.Increment(ref deleteRuns); return Task.CompletedTask; });
        var tid = await h.CreateInterruptedTaskAsync(TaskType.Move);
        var svc = await h.RestoreAsync();

        var resp = await svc.ConfirmAsync(TaskType.Move, tid, TaskConfirmDecision.DeleteSource);

        await Assert.That(resp.Code).IsEqualTo(200);
        await Assert.That(await WaitForStateAsync(h.Provider, tid, TaskState.Succeeded)).IsNotNull();
        await Assert.That(deleteRuns).IsEqualTo(1);
        await Assert.That(retryRuns).IsEqualTo(0);
    }

    [Test]
    public async Task ConfirmAsync_Rejects_Task_Not_Awaiting_Confirmation()
    {
        await using var h = await Harness.CreateAsync();
        var svc = await h.RestoreAsync();
        var tid = await svc.CreateAsync(TaskType.Copy,
            new TaskCreateOptions { Name = "failed", OwnerId = 1, Payload = "{}" },
            (ctx, ct) => throw new InvalidOperationException("boom"));
        await WaitForStateAsync(h.Provider, tid, TaskState.Errored);

        var resp = await svc.ConfirmAsync(TaskType.Copy, tid, TaskConfirmDecision.Complete);

        await Assert.That(resp.Code).IsEqualTo(400);
        await Assert.That(resp.Message).Contains("not awaiting confirmation");
    }

    // ------------------------------------------------------------------ re-check boundaries

    [Test]
    public async Task RecheckAsync_Reconciles_PendingTask_And_Returns_Succeeded_Info()
    {
        await using var h = await Harness.CreateAsync();
        h.Handler.Outcome = TaskRecoveryOutcome.NeedsConfirmation("ambiguous state");
        var tid = await h.CreateInterruptedTaskAsync(TaskType.Copy);
        var svc = await h.RestoreAsync();

        h.Handler.Outcome = TaskRecoveryOutcome.Completed("verified after restart");
        var rechecked = await svc.RecheckAsync(TaskType.Copy, tid);

        await Assert.That(rechecked.Code).IsEqualTo(200);
        await Assert.That(rechecked.Data!.State).IsEqualTo(TaskState.Succeeded);
        await Assert.That(rechecked.Data.Recovery).IsEqualTo(TaskRecoveryState.Reconciled);

        // Re-checking an already succeeded task returns the info without invoking handlers.
        var callsBefore = h.Handler.Calls;
        var again = await svc.RecheckAsync(TaskType.Copy, tid);
        await Assert.That(again.Code).IsEqualTo(200);
        await Assert.That(again.Data!.State).IsEqualTo(TaskState.Succeeded);
        await Assert.That(h.Handler.Calls).IsEqualTo(callsBefore);
    }

    [Test]
    public async Task RecheckAsync_Rejects_Active_Task()
    {
        await using var h = await Harness.CreateAsync();
        var svc = await h.RestoreAsync();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tid = await svc.CreateAsync(TaskType.Copy,
            new TaskCreateOptions { Name = "active", OwnerId = 1, Payload = "{}" },
            async (ctx, ct) => await gate.Task.WaitAsync(ct));

        var resp = await svc.RecheckAsync(TaskType.Copy, tid);

        await Assert.That(resp.Code).IsEqualTo(400);
        await Assert.That(resp.Message).Contains("still active");
        gate.SetResult();
        await WaitForStateAsync(h.Provider, tid, TaskState.Succeeded);
    }

    // ------------------------------------------------------------------ harness

    private static async Task<BackgroundTask?> WaitForStateAsync(
        ServiceProvider provider, string tid, TaskState expected)
    {
        BackgroundTask? row = null;
        for (var i = 0; i < 150; i++)
        {
            using var scope = provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            row = await db.BackgroundTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tid);
            if (row?.State == expected) return row;
            await Task.Delay(20);
        }
        return row?.State == expected ? row : null;
    }

    private sealed class ScriptedHandler : ITaskRecoveryHandler
    {
        public TaskRecoveryOutcome? Outcome { get; set; }
        public int Calls;

        public bool CanHandle(TaskType type)
            => type is TaskType.Copy or TaskType.Move or TaskType.Aria2Down or TaskType.OfflineDownload;

        public Task<TaskRecoveryOutcome> ReconcileAsync(TaskRecoveryContext context, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(Outcome ?? TaskRecoveryOutcome.NeedsConfirmation("ambiguous state"));
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        public required ServiceProvider Provider { get; init; }
        public required string DbPath { get; init; }
        public required ScriptedHandler Handler { get; init; }

        public static async Task<Harness> CreateAsync()
        {
            var path = Path.Combine(Path.GetTempPath(), $"openlist-e35-{Guid.NewGuid():N}.db");
            var handler = new ScriptedHandler();
            var services = new ServiceCollection();
            services.AddSingleton(new DatabaseConfig());
            services.AddDbContext<OpenListDbContext>(o => o.UseSqlite($"Data Source={path}"));
            services.AddSingleton<ITaskRecoveryHandler>(handler);
            var provider = services.BuildServiceProvider();
            using (var scope = provider.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<OpenListDbContext>()
                    .Database.EnsureCreatedAsync();
            }
            return new Harness { Provider = provider, DbPath = path, Handler = handler };
        }

        /// <summary>
        /// Seeds a task that was running when the process died: create it (its work fails
        /// immediately), then rewrite the row back to Running so RestoreAsync treats it as interrupted.
        /// </summary>
        public async Task<string> CreateInterruptedTaskAsync(TaskType type, long ownerId = 1)
        {
            var scopes = Provider.GetRequiredService<IServiceScopeFactory>();
            var seed = new TaskService(scopes: scopes);
            var tid = await seed.CreateAsync(type,
                new TaskCreateOptions { Name = type.ToString(), OwnerId = ownerId, Payload = "{}" },
                (ctx, ct) => throw new InvalidOperationException("seed failure"));
            await WaitForStateAsync(Provider, tid, TaskState.Errored);

            using var scope = Provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var row = await db.BackgroundTasks.FirstAsync(t => t.Id == tid);
            row.State = TaskState.Running;
            row.Error = null;
            row.EndTime = null;
            await db.SaveChangesAsync();
            return tid;
        }

        public async Task<TaskService> RestoreAsync()
        {
            var scopes = Provider.GetRequiredService<IServiceScopeFactory>();
            var svc = new TaskService(scopes: scopes);
            await svc.RestoreAsync();
            await svc.WaitForRecoveryAsync();
            return svc;
        }

        public async ValueTask DisposeAsync()
        {
            await Provider.DisposeAsync();
            SqliteConnection.ClearAllPools();
            try { File.Delete(DbPath); } catch (IOException) { }
        }
    }
}
