using Microsoft.EntityFrameworkCore;
using System.Net.Http.Json;
using System.Text.Json;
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
    public async Task Historical_Disabled_Boundary_Invalidates_Live_Grant_And_New_Media_Target()
    {
        await using var factory = new TestWebAppFactory();
        using var client = factory.CreateClient();
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("media/safe/keep.mp4", [1, 2, 3]);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var guard = scope.ServiceProvider.GetRequiredService<IOfflineMediaTargetGuard>();
        var lib = await scope.ServiceProvider.GetRequiredService<IMediaLibraryService>()
            .CreateAsync(new() { Name = "QA", Path = "/test/media", AutoScan = false }, User.System("qa"));
        await Assert.That(lib.Code).IsEqualTo(200);
        long id = lib.Data!.Id;
        var sibling = new Storage { MountPath = "/test/media-other", Driver = "Local", Disabled = true, Addition = "{}" };
        db.Storages.Add(sibling);
        await db.SaveChangesAsync();
        using (var lease = await guard.CaptureAsync(id, "/test/media/safe", default))
        {
            await lease.ValidateAsync(default);
            // The disabled sibling inside the authorized ROOT (not the target's own
            // subtree) invalidates its root-level proof too.
            db.Storages.Add(new Storage { MountPath = "/test/media/history", Driver = "Local", Disabled = true, Addition = "{}" });
            await db.SaveChangesAsync();
            await Assert.ThrowsAsync<OfflineMediaTargetConflictException>(() => lease.ValidateAsync(default));
        }
        await Assert.ThrowsAsync<OfflineMediaTargetConflictException>(async () =>
        {
            using var refused = await guard.CaptureAsync(id, "/test/media/safe", default);
        });
        await Assert.ThrowsAsync<OfflineMediaTargetConflictException>(async () =>
        {
            using var refused = await guard.CaptureAsync(0, "/test/media-other/fallback", default);
        });
        await Assert.That(File.ReadAllBytes(factory.ResolvePath("media/safe/keep.mp4")).SequenceEqual(new byte[] { 1, 2, 3 })).IsTrue();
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
    public async Task ActualTaskSubmissionPersistsOriginalGrantAndDedupeAndVerifiedTransfer()
    {
        await using var factory = new TestWebAppFactory();
        using var client = factory.CreateClient();
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("media/show/keep.txt", [4, 5, 6]);
        var temp = Path.Combine(Path.GetTempPath(), "ol-media-receipt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        await factory.SetSettingAsync("offline_download_temp_dir", temp);
        using var scope = factory.Services.CreateScope();
        var scopes = factory.Services.GetRequiredService<IServiceScopeFactory>();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var system = User.System("qa");
        var lib = await scope.ServiceProvider.GetRequiredService<IMediaLibraryService>()
            .CreateAsync(new() { Name = "QA", Path = "/test/media", AutoScan = false }, system);
        await Assert.That(lib.Code).IsEqualTo(200);
        var id = lib.Data!.Id;
        var fake = new LocalReceiptTool();
        var offline = new OfflineDownloadService(scope.ServiceProvider.GetRequiredService<ITaskService>(),
            () => factory.Services.GetRequiredService<IFileSystemService>(), scopes, fake);
        async Task<BackgroundTask> WaitTransfer(string parent)
        {
            for (var i = 0; i < 200; i++)
            {
                using var check = scopes.CreateScope();
                var stored = check.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var row = await stored.BackgroundTasks.AsNoTracking().SingleOrDefaultAsync(t => t.DedupeKey == "transfer:" + parent);
                // The transfer is scheduled before the parent has persisted its final
                // checkpoint/state. A fast child may finish first; a receipt deliberately
                // rejects that intermediate state until both durable records succeed.
                var source = await stored.BackgroundTasks.AsNoTracking().SingleOrDefaultAsync(t => t.Id == parent);
                if (source?.State is TaskState.Errored or TaskState.Canceled)
                    throw new InvalidOperationException($"synthetic parent {source.State}: {source.Error}");
                if (row?.State is TaskState.Errored or TaskState.Canceled)
                    throw new InvalidOperationException($"synthetic transfer {row.State}: {row.Error}");
                if (source?.State == TaskState.Succeeded && source.EndTime != null &&
                    row?.State == TaskState.Succeeded && row.EndTime != null) return row;
                await Task.Delay(100);
            }
            throw new TimeoutException("synthetic download and transfer did not both finish");
        }
        try
        {
            var req = new OfflineDownloadReq { Tool = "aria2", Path = "/test/media/show", Urls = ["https://example.invalid/file"], MediaLibraryId = id };
            var first = await offline.AddAsync(req, system);
            await Assert.That(first.Code).IsEqualTo(200);
            var parentId = first.Data!.Tasks.Single();
            var duplicate = await offline.AddAsync(req, system);
            await Assert.That(duplicate.Data!.Tasks.Single()).IsEqualTo(parentId);
            var transfer = await WaitTransfer(parentId);
            await Assert.That(transfer.State).IsEqualTo(TaskState.Succeeded);
            var parent = await db.BackgroundTasks.AsNoTracking().SingleAsync(t => t.Id == parentId);
            var auth = TaskRecoveryJson.Deserialize<OfflineDownloadPayload>(parent.Payload)!.MediaTarget;
            var moved = TaskRecoveryJson.Deserialize<OfflineTransferPayload>(transfer.Payload)!;
            await Assert.That(auth).IsNotNull();
            await Assert.That(auth).IsEqualTo(moved.MediaTarget);
            await Assert.That((await db.TaskItems.AsNoTracking().SingleAsync(i => i.TaskId == transfer.Id)).SourceSize).IsEqualTo(3);
            await Assert.That(await MediaTransferReceipt.ReadAsync(db, parentId, id, req.Path, system.Id, default)).IsNotNull();
            await Assert.That(await File.ReadAllBytesAsync(factory.ResolvePath("media/show/sample.mp4"))).IsEquivalentTo(new byte[] { 1, 2, 3 });
            await Assert.That(fake.AddCalls).IsEqualTo(1);
            var now = DateTimeOffset.UtcNow;
            var want = new MediaWant { Title = "Synthetic", MediaType = "movie", ExternalId = "123456", CreatedAt = now };
            db.MediaWants.Add(want);
            await db.SaveChangesAsync();
            var row = new MediaDownload { WantId = want.Id, LibraryId = id, TargetDirectory = req.Path,
                TaskId = parentId, Tool = "aria2", Status = MediaDownloadStatus.Completed,
                CreatedAt = now, UpdatedAt = now };
            db.MediaDownloads.Add(row);
            await db.SaveChangesAsync();
            var pass = Guid.NewGuid().ToString("N");
            await factory.SeedUserAsync("receiptQa", pass);
            using var loginResponse = await client.PostAsJsonAsync("/api/auth/login", new { username = "receiptQa", password = pass });
            var login = await loginResponse.Content.ReadFromJsonAsync<JsonElement>();
            await Assert.That(login.GetProperty("code").GetInt32()).IsEqualTo(200);
            client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", login.GetProperty("data").GetProperty("token").GetString());
            async Task<JsonElement> ApiDownload()
            {
                var value = await client.GetFromJsonAsync<JsonElement>("/api/media/downloads");
                await Assert.That(value.GetProperty("code").GetInt32()).IsEqualTo(200);
                return value.GetProperty("data")[0];
            }
            await Assert.That((await ApiDownload()).GetProperty("phase").GetString()).IsEqualTo("awaiting_scan");
            var item = new MediaItem { LibraryId = id, Title = "Synthetic", DirectoryPath = req.Path,
                Type = MediaLibraryType.Movie, TmdbId = want.ExternalId };
            db.MediaItems.Add(item);
            await db.SaveChangesAsync();
            var start = transfer.EndTime!.Value.AddSeconds(1);
            string? runtimeDigest;
            using (var target = await scope.ServiceProvider.GetRequiredService<IOfflineMediaTargetGuard>()
                .CaptureAsync(id, req.Path, default))
                runtimeDigest = target.RootRuntimeDigest;
            await Assert.That(runtimeDigest).IsNotNull();
            db.MediaScanLogs.Add(new MediaScanLog { LibraryId = id, RunId = "qa-receipt-full", Scope = "full",
                RootIdentity = auth!.RootIdentity, RootVersion = auth.RootVersion,
                RootCoverageJson = MediaRootCoverageProof.Encode([new($"primary:{id}", auth.RootPath, auth.RootIdentity!,
                    auth.RootVersion, auth.RootConfigurationDigest!, runtimeDigest!)]),
                Coverage = "complete", StartedAt = start, FinishedAt = start.AddSeconds(1) });
            db.MediaFiles.Add(new MediaFile { ItemId = item.Id, Path = req.Path + "/sample.mp4", Size = 3,
                Availability = MediaAvailability.Available, LastVerifiedRunId = "qa-receipt-full" });
            await db.SaveChangesAsync();
            await scope.ServiceProvider.GetRequiredService<IMediaWantService>().LinkIngestedAsync(null, default);
            await Assert.That((await ApiDownload()).GetProperty("phase").GetString()).IsEqualTo("ingested");

            var ordinary = await offline.AddAsync(new OfflineDownloadReq { Tool = "aria2", Path = req.Path, Urls = req.Urls }, system);
            await Assert.That(ordinary.Code).IsEqualTo(200);
            var ordinaryId = ordinary.Data!.Tasks.Single();
            await Assert.That(ordinaryId).IsNotEqualTo(parentId);
            var ordinaryTransfer = await WaitTransfer(ordinaryId);
            await Assert.That(ordinaryTransfer.State).IsEqualTo(TaskState.Succeeded);
            await Assert.That(TaskRecoveryJson.Deserialize<OfflineTransferPayload>(ordinaryTransfer.Payload)!.MediaTarget).IsNull();
            await Assert.That(fake.AddCalls).IsEqualTo(2);
        }
        finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
    }

    private sealed class LocalReceiptTool : IOfflineDownloadToolFactory, IOfflineDownloadTool
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _files = new();
        public int AddCalls;
        public string Name => "aria2";
        public bool Enabled => true;
        public async Task<Resp<string>> AddDownloadAsync(string url, string downloadDir, CancellationToken ct = default)
        {
            var call = Interlocked.Increment(ref AddCalls);
            var key = Guid.NewGuid().ToString("N");
            var file = Path.Combine(downloadDir, call == 1 ? "sample.mp4" : "ordinary.mp4");
            await File.WriteAllBytesAsync(file, [1, 2, 3], ct);
            _files[key] = file;
            return Resp<string>.Ok(key);
        }
        public Task<Resp> CancelAsync(string taskId, CancellationToken ct = default) => Task.FromResult(Resp.Ok());
        public Task<Resp<OfflineDownloadStatus>> GetStatusAsync(string taskId, CancellationToken ct = default) =>
            Task.FromResult(Resp<OfflineDownloadStatus>.Ok(new() { State = "complete", Total = 3, Downloaded = 3, Files = [_files[taskId]] }));
        public Task<IOfflineDownloadTool?> ResolveAsync(string toolKey, CancellationToken ct = default) => Task.FromResult<IOfflineDownloadTool?>(this);
        public HttpClient CreateStreamingClient() => throw new NotSupportedException("No network in this fixture");
    }

    [Test]
    public async Task Persisted_Root_Version_Protects_Original_Grants_And_Actual_Scan_Proof()
    {
        await using var factory = new TestWebAppFactory();
        using var client = factory.CreateClient();
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("version/show/sample.mp4", [1,2,3]);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var libraries = scope.ServiceProvider.GetRequiredService<IMediaLibraryService>();
        var guard = scope.ServiceProvider.GetRequiredService<IOfflineMediaTargetGuard>();
        var actor = User.System("version-qa");
        var response = await libraries.CreateAsync(new() { Name = "Root", Path = "/test/version", AutoScan = false }, actor);
        await Assert.That(response.Code).IsEqualTo(200);
        var id = response.Data!.Id;
        OfflineMediaTarget old;
        using (var grant = await guard.CaptureAsync(id, "/test/version/show", default)) old = grant.Authorization;
        await Assert.That(MediaRootPath.HasValidIdentity(old.RootIdentity, old.RootVersion)).IsTrue();
        await Assert.That(old.RootVersion).IsEqualTo(1L);
        await Assert.That((await libraries.UpdateAsync(id, new() { Name = "Renamed" }, actor)).Code).IsEqualTo(200);
        await using (var read = factory.Services.CreateAsyncScope())
        {
            var persisted = await read.ServiceProvider.GetRequiredService<OpenListDbContext>().MediaLibraries.AsNoTracking().SingleAsync(l => l.Id == id);
            await Assert.That(persisted.RootIdentity).IsEqualTo(old.RootIdentity);
            await Assert.That(persisted.RootVersion).IsEqualTo(old.RootVersion);
        }

        var pending = new BackgroundTask { Id = "root-version-pending", Type = TaskType.Aria2Down, State = TaskState.Pending,
            Payload = TaskRecoveryJson.Serialize(new OfflineDownloadPayload { DestPath = old.TargetPath, MediaTarget = old }) };
        db.BackgroundTasks.Add(pending);
        await db.SaveChangesAsync();
        await Assert.That((await libraries.UpdateAsync(id, new() { IncludeRegexes = ".*" }, actor)).Code).IsEqualTo(409);
        pending.State = TaskState.Succeeded;
        pending.EndTime = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        await Assert.That((await libraries.UpdateAsync(id, new() { IncludeRegexes = ".*" }, actor)).Code).IsEqualTo(200);
        await Assert.ThrowsAsync<OfflineMediaTargetConflictException>(() => guard.AcquireAsync(pending.Id, old.TargetPath, old, default));
        var legacy = old with { RootIdentity = null, RootVersion = 0 };
        await Assert.ThrowsAsync<OfflineMediaTargetConflictException>(() => guard.AcquireAsync(pending.Id, old.TargetPath, legacy, default));
        OfflineMediaTarget current;
        string? currentRuntime;
        using (var grant = await guard.CaptureAsync(id, old.TargetPath, default))
        {
            current = grant.Authorization;
            currentRuntime = grant.RootRuntimeDigest;
            await Assert.That(current.RootIdentity).IsEqualTo(old.RootIdentity);
            await Assert.That(current.RootVersion).IsEqualTo(2L);
        }

        var scanner = scope.ServiceProvider.GetRequiredService<IMediaScanService>();
        await Assert.That((await scanner.StartAsync(id, actor)).Code).IsEqualTo(200);
        MediaScanLog? completed = null;
        for (var i = 0; i < 200; i++)
        {
            using var read = factory.Services.CreateScope();
            completed = await read.ServiceProvider.GetRequiredService<OpenListDbContext>().MediaScanLogs.AsNoTracking()
                .Where(l => l.LibraryId == id && l.FinishedAt != null).OrderByDescending(l => l.Id).FirstOrDefaultAsync();
            if (completed != null) break;
            await Task.Delay(100);
        }
        await Assert.That(completed).IsNotNull();
        await Assert.That(completed!.Coverage).IsEqualTo("complete");
        await Assert.That(completed.RootIdentity).IsEqualTo(current.RootIdentity);
        await Assert.That(completed.RootVersion).IsEqualTo(current.RootVersion);
        await Assert.That(current.RootConfigurationDigest).IsNotNull();
        await Assert.That(currentRuntime).IsNotNull();
        await Assert.That(completed.RootCoverageJson).IsNotNull();
        await Assert.That(MediaTransferReceipt.IsVerifiedScan(completed, id, completed.StartedAt.AddSeconds(-1), current, currentRuntime)).IsTrue();
        await Assert.That(MediaTransferReceipt.IsVerifiedScan(completed, id, completed.StartedAt.AddSeconds(-1), old, currentRuntime)).IsFalse();
        await Assert.That(MediaTransferReceipt.IsVerifiedScan(completed, id, completed.StartedAt.AddSeconds(-1), current,
            new string('F', 64))).IsFalse();
        await Assert.ThrowsAsync<OfflineMediaTargetConflictException>(() => guard.AcquireAsync(pending.Id, current.TargetPath,
            current with { RootConfigurationDigest = null }, default));

        // Explicit deletion/re-creation at the same path must never confer the prior root identity.
        for (var i = 0; i < 50 && (await scanner.GetProgressAsync(id)).Data?.State == "running"; i++) await Task.Delay(100);
        await Assert.That((await libraries.DeleteAsync(id, actor)).Code).IsEqualTo(200);
        var recreated = (await libraries.CreateAsync(new() { Name = "Recreated", Path = "/test/version", AutoScan = false }, actor)).Data!;
        using var replacement = await guard.CaptureAsync(recreated.Id, current.TargetPath, default);
        await Assert.That(replacement.Authorization.RootIdentity).IsNotEqualTo(current.RootIdentity);
        await Assert.That(replacement.Authorization.RootVersion).IsEqualTo(1L);
        await Assert.That(await File.ReadAllBytesAsync(factory.ResolvePath("version/show/sample.mp4"))).IsEquivalentTo(new byte[] {1,2,3});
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
            if (pg == null) builder.UseSqlite($"Data Source={sqlite};Pooling=False", o => o.MigrationsAssembly("OpenList.Migrations.Sqlite"));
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
                        MediaTarget = new OfflineMediaTarget(library, "/qa/parent", "/qa/parent/movie", "synthetic", lib.RootIdentity, lib.RootVersion, new string('A', 64))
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
                task.DedupeKey = "transfer:qa-parent";
                task.EndTime = DateTimeOffset.UtcNow.AddMinutes(-2);
                var payload = TaskRecoveryJson.Deserialize<OfflineTransferPayload>(task.Payload)!;
                payload.Files = [new() { Relative = "movie.mp4", Size = 3 }];
                task.Payload = TaskRecoveryJson.Serialize(payload);
                await db.SaveChangesAsync();
                await Assert.That(await MediaTransferReceipt.ReadAsync(db, "qa-parent", library, payload.DestPath, 0, default)).IsNull();
                var checkpoint = new TaskItem { TaskId = task.Id, RelativePath = "movie.mp4", Stage = "Completed",
                    SourceSize = 3, DestinationSize = 2 };
                db.TaskItems.Add(checkpoint);
                await db.SaveChangesAsync();
                await Assert.That(await MediaTransferReceipt.ReadAsync(db, "qa-parent", library, payload.DestPath, 0, default)).IsNull();
                checkpoint.DestinationSize = 3;
                await db.SaveChangesAsync();
                await Assert.That(await MediaTransferReceipt.ReadAsync(db, "qa-parent", library, payload.DestPath, 0, default)).IsNotNull();
                // A completed child with a fully verified file cannot authorize intake
                // while its durable parent is still running, even though the grant matches.
                var parent = new BackgroundTask
                {
                    Id = "qa-parent", Type = TaskType.Aria2Down, State = TaskState.Running,
                    OwnerId = task.OwnerId,
                    Payload = TaskRecoveryJson.Serialize(new OfflineDownloadPayload
                    {
                        DestPath = payload.DestPath, OwnerId = task.OwnerId, MediaTarget = payload.MediaTarget
                    })
                };
                db.BackgroundTasks.Add(parent);
                await db.SaveChangesAsync();
                await Assert.That(await MediaTransferReceipt.ReadAsync(db, "qa-parent", library, payload.DestPath, 0, default)).IsNull();
                parent.State = TaskState.Succeeded;
                parent.EndTime = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync();
                await Assert.That(await MediaTransferReceipt.ReadAsync(db, "qa-parent", library, payload.DestPath, 0, default)).IsNotNull();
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
