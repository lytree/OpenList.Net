using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Infrastructure.TaskRecovery;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Services;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public class MediaDownloadTargetGuardTests
{
    [Test]
    public async Task DurableTaskReservationAndActualTransferRecoveryRejectChangedOwnership()
    {
        await using var factory = new TestWebAppFactory();
        using var client = factory.CreateClient();
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("library/show/keep.mp4", [1,2,3]);
        await factory.WriteFileAsync("library/safe/keep.mp4", [4,5,6]);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<IMediaLibraryService>();
        var system = User.System("qa");
        var library = await service.CreateAsync(new CreateMediaLibraryReq { Name = "Parent", Path = "/test/library" }, system);
        await Assert.That(library.Code).IsEqualTo(200);
        var id = library.Data!.Id;
        var guard = scope.ServiceProvider.GetRequiredService<IOfflineMediaTargetGuard>();
        var offline = scope.ServiceProvider.GetRequiredService<OfflineDownloadService>();
        var mount = scope.ServiceProvider.GetRequiredService<MountService>();

        OfflineMediaTarget auth;
        using (var captured = await guard.CaptureAsync(id, "/test/library/show", default))
        {
            auth = captured.Authorization;
            await captured.ValidateAsync(default);
            await Assert.That((await service.CreateAsync(new() { Name = "During capture", Path = "/test/library/show/season" }, system)).Code).IsEqualTo(409);
        }
        var pending = new BackgroundTask
        {
            Id = "qa-pending-1", Type = TaskType.Aria2Down, State = TaskState.Pending,
            Payload = TaskRecoveryJson.Serialize(new OfflineDownloadPayload { DestPath = auth.TargetPath, MediaTarget = auth }),
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.BackgroundTasks.Add(pending);
        await db.SaveChangesAsync();
        await Assert.That((await service.CreateAsync(new() { Name = "Child", Path = "/test/library/show/season" }, system)).Code).IsEqualTo(409);
        await Assert.That((await service.DeleteAsync(id, system)).Code).IsEqualTo(409);
        await Assert.That((await service.CreateAsync(new() { Name = "Sibling", Path = "/test/library/show-other" }, system)).Code).IsEqualTo(200);
        pending.State = TaskState.Errored;
        await db.SaveChangesAsync();
        await Assert.That((await service.CreateAsync(new() { Name = "Child", Path = "/test/library/show/season" }, system)).Code).IsEqualTo(200);

        var work = Path.Combine(Path.GetTempPath(), "ol-media-transfer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var src = Path.Combine(work, "sample.mp4");
            await File.WriteAllBytesAsync(src, [8,9,10]);
            var payload = new OfflineTransferPayload
            {
                WorkDir = work, DestPath = auth.TargetPath, MediaTarget = auth, DeletePolicy = OfflineDownloadService.DeleteAlways,
                Files = [new() { Local = src, Relative = "season/sample.mp4", Size = 3 }]
            };
            var context = new RecordingContext("qa-transfer-1");
            await Assert.ThrowsAsync<OfflineMediaTargetConflictException>(() => offline.BuildTransferWork(payload)(context, default));
            await Assert.ThrowsAsync<OfflineMediaTargetConflictException>(() => offline.BuildTransferResumeWork(payload, true)(context, default));
            var recovery = new TransferRecoveryHandler(mount, offline);
            var result = await recovery.ReconcileAsync(new TaskRecoveryContext
            {
                TaskId = context.Id, Type = TaskType.Aria2Transfer, Payload = TaskRecoveryJson.Serialize(payload)
            });
            await Assert.That(result.Action).IsEqualTo(TaskRecoveryAction.NeedsConfirmation);
            await Assert.That(result.Message!.Contains("root_conflict")).IsTrue();
            await Assert.That(File.Exists(src)).IsTrue();
            await Assert.That(File.Exists(factory.ResolvePath("library/show/season/sample.mp4"))).IsFalse();
            await Assert.That(context.Writes).IsEqualTo(0);

            OfflineMediaTarget safe;
            using (var captured = await guard.CaptureAsync(id, "/test/library/safe", default)) safe = captured.Authorization;
            payload.MediaTarget = safe;
            payload.DestPath = safe.TargetPath;
            payload.Files = [new() { Local = src, Relative = "sample.mp4", Size = 3 },
                new() { Local = src, Relative = "../escape.mp4", Size = 3 }];
            await Assert.ThrowsAsync<OfflineMediaTargetConflictException>(() => offline.BuildTransferWork(payload)(context, default));
            await Assert.That(File.Exists(factory.ResolvePath("library/safe/sample.mp4"))).IsFalse();
            await Assert.That(context.Writes).IsEqualTo(0);
            payload.Files = [new() { Local = src, Relative = "sample.mp4", Size = 3 }];
            payload.DeletePolicy = OfflineDownloadService.DeleteNever;
            await offline.BuildTransferWork(payload)(context, default);
            await Assert.That(File.ReadAllBytes(factory.ResolvePath("library/safe/sample.mp4")).SequenceEqual(new byte[] { 8,9,10 })).IsTrue();
            await Assert.That(context.Writes).IsEqualTo(2);
            await Assert.That(File.Exists(src)).IsTrue();

            // Recovery after actual storage remount must reject the previous stable identity.
            var oldStorage = await db.Storages.SingleAsync();
            var alternate = Path.Combine(work, "other-root");
            Directory.CreateDirectory(alternate);
            oldStorage.Addition = System.Text.Json.JsonSerializer.Serialize(new { root_folder_path = alternate });
            await db.SaveChangesAsync();
            await mount.LoadAsync(oldStorage);
            await Assert.ThrowsAsync<OfflineMediaTargetConflictException>(() => offline.BuildTransferResumeWork(payload, true)(context, default));
            await Assert.That(Directory.EnumerateFiles(alternate, "*", SearchOption.AllDirectories).Any()).IsFalse();
        }
        finally { Directory.Delete(work, true); }
    }

    [Test]
    public async Task RootFreeStagingReservationAndJsonBoundary()
    {
        await using var factory = new TestWebAppFactory();
        using var client = factory.CreateClient();
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("staging/keep.txt", [10]);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var guard = scope.ServiceProvider.GetRequiredService<IOfflineMediaTargetGuard>();
        var service = scope.ServiceProvider.GetRequiredService<IMediaLibraryService>();
        var system = User.System("qa");
        OfflineMediaTarget auth;
        using (var captured = await guard.CaptureAsync(0, "/test/staging", default)) auth = captured.Authorization;
        db.BackgroundTasks.Add(new BackgroundTask
        {
            Id = "qa-root-free", Type = TaskType.Aria2Transfer, State = TaskState.Errored,
            RecoveryState = TaskRecoveryState.NeedsConfirmation,
            Payload = TaskRecoveryJson.Serialize(new OfflineTransferPayload { DestPath = auth.TargetPath, MediaTarget = auth })
        });
        await db.SaveChangesAsync();
        await Assert.That((await service.CreateAsync(new() { Name = "Capture", Path = "/test/staging" }, system)).Code).IsEqualTo(409);
        await Assert.That((await service.CreateAsync(new() { Name = "Sibling", Path = "/test/staging-other" }, system)).Code).IsEqualTo(200);
        var external = System.Text.Json.JsonSerializer.Deserialize<OfflineDownloadReq>(
            """{"path":"/test/staging","MediaLibraryId":123,"MediaMountIdentity":"forged"}""");
        await Assert.That(external!.MediaLibraryId).IsNull();
        await Assert.That(external.MediaMountIdentity).IsNull();
        var wish = new MediaWant { ExternalId = "qa-legacy", Title = "Legacy" };
        db.MediaWants.Add(wish);
        await db.SaveChangesAsync();
        db.MediaDownloads.Add(new() { WantId = wish.Id, TaskId = "legacy-qa", TargetDirectory = "/test/staging" });
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<OfflineMediaTargetConflictException>(async () =>
        {
            using var ignored = await guard.AcquireAsync("legacy-qa", "/test/staging", null, default);
        });
        using var generic = await guard.AcquireAsync("unrelated-resource-qa", "/test/staging", null, default);
        await Assert.That(generic).IsNull();
        await Assert.That(OfflineDownloadService.DownloadKey(1,"aria2","/test/staging","https://example.invalid/a"))
            .IsNotEqualTo(OfflineDownloadService.DownloadKey(1,"aria2","/test/staging","https://example.invalid/a",0));
    }

    [Test]
    public async Task PersistedReservationsRoundTripOnConfiguredProvider()
    {
        var sqlite = Path.Combine(Path.GetTempPath(), $"qa-media-target-{Guid.NewGuid():N}.sqlite");
        var pg = Environment.GetEnvironmentVariable("OPENLIST_TEST_EMPTY_POSTGRES");
        var schema = "targetqa_" + Guid.NewGuid().ToString("N");
        if (pg != null)
        {
            await using var connection = new Npgsql.NpgsqlConnection(pg);
            await connection.OpenAsync();
            await using var create = new Npgsql.NpgsqlCommand($"CREATE SCHEMA {schema}", connection);
            await create.ExecuteNonQueryAsync();
            pg = new Npgsql.NpgsqlConnectionStringBuilder(pg) { SearchPath = schema }.ConnectionString;
        }
        OpenListDbContext Open()
        {
            var builder = new DbContextOptionsBuilder<OpenListDbContext>();
            if (pg == null) builder.UseSqlite($"Data Source={sqlite}", o => o.MigrationsAssembly("OpenList.Migrations.Sqlite"));
            else builder.UseNpgsql(pg, o => o.MigrationsAssembly("OpenList.Migrations.Postgres"));
            return new OpenListDbContext(builder.Options, new OpenList.Core.Configuration.DatabaseConfig { Type = pg == null ? "sqlite" : "postgres" });
        }
        try
        {
            long library;
            await using (var db = Open())
            {
                await db.Database.MigrateAsync();
                var lib = new MediaLibrary { Name = "Parent", Path = "/qa/parent" };
                db.MediaLibraries.Add(lib);
                await db.SaveChangesAsync();
                library = lib.Id;
                db.BackgroundTasks.Add(new BackgroundTask
                {
                    Id = "persisted-target", Type = TaskType.Aria2Transfer, State = TaskState.Pending,
                    Payload = TaskRecoveryJson.Serialize(new OfflineTransferPayload
                    {
                        DestPath = "/qa/parent/movie",
                        MediaTarget = new OfflineMediaTarget(library, "/qa/parent", "/qa/parent/movie", "synthetic")
                    })
                });
                await db.SaveChangesAsync();
            }
            await using (var db = Open())
            {
                var svc = new MediaLibraryService(db);
                var actor = User.System("qa");
                await Assert.That((await MediaDownloadTargetGuard.PendingTargetsAsync(db, default)).Single().LibraryId).IsEqualTo(library);
                await Assert.That((await svc.CreateAsync(new() { Name = "Conflicting", Path = "/qa/parent/MOVIE/child" }, actor)).Code).IsEqualTo(409);
                await Assert.That((await svc.CreateAsync(new() { Name = "Sibling", Path = "/qa/parent/movie-other" }, actor)).Code).IsEqualTo(200);
                await Assert.That((await svc.DeleteAsync(library, actor)).Code).IsEqualTo(409);
                var task = await db.BackgroundTasks.SingleAsync();
                task.State = TaskState.Succeeded;
                task.RecoveryState = TaskRecoveryState.Reconciled;
                await db.SaveChangesAsync();
                await Assert.That((await svc.CreateAsync(new() { Name = "Conflicting", Path = "/qa/parent/MOVIE/child" }, actor)).Code).IsEqualTo(200);
                await Assert.That(await MediaDownloadTargetGuard.OwnsAsync(db, library, "/qa/parent/movie", default)).IsFalse();
            }
        }
        finally
        {
            if (pg != null)
            {
                await using var connection = new Npgsql.NpgsqlConnection(pg);
                await connection.OpenAsync();
                await using var drop = new Npgsql.NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", connection);
                await drop.ExecuteNonQueryAsync();
            }
            else if (File.Exists(sqlite)) File.Delete(sqlite);
        }
    }

    private sealed class RecordingContext(string id) : ITaskContext
    {
        public string Id => id;
        public TaskType Type => TaskType.Aria2Transfer;
        public int Writes { get; private set; }
        public void Report(TaskProgress value) { }
        public Task CheckpointAsync(string? externalId = null, string? payload = null, string? checkpoint = null,
            TaskRecoveryState? recovery = null, string? recoveryMessage = null) => Task.CompletedTask;
        public Task RecordItemAsync(string relativePath, string stage, long sourceSize, long? destinationSize = null,
            string? error = null, CancellationToken ct = default) { Writes++; return Task.CompletedTask; }
        public Task<IReadOnlyList<TaskItem>> GetItemsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<TaskItem>>([]);
    }
}
