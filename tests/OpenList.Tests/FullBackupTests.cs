using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Configuration;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using TUnit.Core;

namespace OpenList.Tests;

public sealed class FullBackupTests
{
    private static readonly DateTimeOffset FixedTime = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Export_Preview_Restore_RoundTrips_Sqlite_Data()
    {
        await using var fixture = await SqliteFixture.CreateAsync();
        await using (var seed = fixture.CreateContext())
        {
            seed.Users.Add(new User
            {
                Id = 7,
                Username = "admin",
                PasswordHash = "hash",
                CreatedAt = FixedTime,
                UpdatedAt = FixedTime,
            });
            seed.Settings.Add(new SettingItem
            {
                Key = "site_title",
                Value = "Backup Test",
                Type = SettingValueType.String,
                Flag = SettingFlag.Public,
                Group = 0,
            });
            seed.MediaLibraries.Add(new MediaLibrary
            {
                Id = 3,
                Name = "Movies",
                Path = "/movies",
                Type = MediaLibraryType.Movie,
                AutoScan = false,
                Private = true,
                CreatedBy = 7,
                LastScanAt = FixedTime,
                CreatedAt = FixedTime,
                UpdatedAt = FixedTime,
            });
            seed.MediaItems.Add(new MediaItem
            {
                Id = 11,
                LibraryId = 3,
                Type = MediaLibraryType.Movie,
                Title = "Example",
                Year = 2026,
                Rating = 8.25,
                Status = MediaItemStatus.Matched,
                DirectoryPath = "/movies/Example",
                CreatedAt = FixedTime,
                UpdatedAt = FixedTime,
            });
            seed.Add(new MediaMaintenanceEvidence { ItemId = 11, Kind = "manual_review", RecordedAt = FixedTime });
            seed.MediaFiles.Add(new MediaFile
            {
                Id = 13,
                ItemId = 11,
                Path = "/movies/Example/example.mkv",
                Availability = MediaAvailability.Missing,
                MissingSince = FixedTime,
                Size = 123456789,
                DurationSeconds = 5432,
                CreatedAt = FixedTime,
            });
            await seed.SaveChangesAsync();
        }

        var time = new FixedTimeProvider(FixedTime);
        byte[] archive;
        var manifestRows = new Dictionary<string, long>();
        await using (var export = fixture.CreateContext())
        {
            var service = new FullBackupService(export, fixture.Config, new BackupMaintenanceGate(), time);
            using var ms = new MemoryStream();
            var manifest = await service.ExportAsync(ms, "correct horse battery staple");
            archive = ms.ToArray();
            foreach (var table in manifest.Tables) manifestRows[table.Name] = table.Rows;
            await Assert.That(manifest.Tables.Any(t => t.Name == "x_media_items")).IsTrue();
            await Assert.That(manifest.Tables.All(t => t.Sha256.Length == 64)).IsTrue();
            await Assert.That(manifest.Tables.All(t => t.Nonce is not null)).IsTrue();
        }

        await using (var mutate = fixture.CreateContext())
        {
            var item = await mutate.MediaItems.SingleAsync(i => i.Id == 11);
            item.Title = "Changed";
            mutate.MediaFiles.Remove(await mutate.MediaFiles.SingleAsync(f => f.Id == 13));
            mutate.Settings.Remove(await mutate.Settings.SingleAsync(s => s.Key == "site_title"));
            await mutate.SaveChangesAsync();
        }

        await using (var previewContext = fixture.CreateContext())
        {
            var service = new FullBackupService(previewContext, fixture.Config, new BackupMaintenanceGate(), time);
            using var ms = new MemoryStream(archive, writable: false);
            var preview = await service.PreviewAsync(ms, "correct horse battery staple");
            await Assert.That(preview.Errors).IsEmpty();
            await Assert.That(preview.CanRestore).IsTrue();
            await Assert.That(preview.TotalRows).IsEqualTo(manifestRows.Values.Sum());
        }

        var safetyDir = Path.Combine(Path.GetTempPath(), "openlist-backup-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var restoreContext = fixture.CreateContext())
            {
                var service = new FullBackupService(restoreContext, fixture.Config, new BackupMaintenanceGate(), time);
                using var ms = new MemoryStream(archive, writable: false);
                var result = await service.RestoreAsync(ms, "correct horse battery staple", safetyDir);
                await Assert.That(result.RestoredRows).IsEqualTo(manifestRows.Values.Sum());
                await Assert.That(File.Exists(result.SafetyBackupFile)).IsTrue();
            }

            await using (var verify = fixture.CreateContext())
            {
                var item = await verify.MediaItems.AsNoTracking().SingleAsync(i => i.Id == 11);
                await Assert.That(item.Title).IsEqualTo("Example");
                await Assert.That(item.Rating).IsEqualTo(8.25);
                await Assert.That(item.Status).IsEqualTo(MediaItemStatus.Matched);
                await Assert.That(item.CreatedAt).IsEqualTo(FixedTime);
                var file = await verify.MediaFiles.AsNoTracking().SingleAsync(f => f.Id == 13);
                await Assert.That(file.Size).IsEqualTo(123456789);
                await Assert.That(file.Availability).IsEqualTo(MediaAvailability.Missing);
                await Assert.That(file.MissingSince).IsEqualTo(FixedTime);
                await Assert.That((await verify.Set<MediaMaintenanceEvidence>().SingleAsync()).Kind).IsEqualTo("manual_review");
                await Assert.That(file.Path).IsEqualTo("/movies/Example/example.mkv");
                var library = await verify.MediaLibraries.AsNoTracking().SingleAsync(l => l.Id == 3);
                await Assert.That(library.Private).IsTrue();
                await Assert.That(library.LastScanAt).IsEqualTo(FixedTime);
                await Assert.That(await verify.Settings.CountAsync(s => s.Key == "site_title")).IsEqualTo(1);
                await Assert.That(await verify.Users.CountAsync(u => u.Id == 7)).IsEqualTo(1);

                verify.Settings.Add(new SettingItem
                {
                    Key = "after_restore",
                    Value = "ok",
                    Type = SettingValueType.String,
                    Flag = SettingFlag.Private,
                    Group = 0,
                });
                await verify.SaveChangesAsync();
            }
        }
        finally
        {
            if (Directory.Exists(safetyDir)) Directory.Delete(safetyDir, recursive: true);
        }
    }

    [Test]
    public async Task Preview_Rejects_Wrong_Password_Without_Writing()
    {
        await using var fixture = await SqliteFixture.CreateAsync();
        await fixture.SeedAdminAsync();
        byte[] archive;
        await using (var db = fixture.CreateContext())
        {
            var service = new FullBackupService(db, fixture.Config, new BackupMaintenanceGate());
            using var ms = new MemoryStream();
            await service.ExportAsync(ms, "right-password");
            archive = ms.ToArray();
        }

        await using var verify = fixture.CreateContext();
        var before = await verify.Users.CountAsync();
        var backup = new FullBackupService(verify, fixture.Config, new BackupMaintenanceGate());
        using var input = new MemoryStream(archive, writable: false);
        var preview = await backup.PreviewAsync(input, "wrong-password");
        await Assert.That(preview.CanRestore).IsFalse();
        await Assert.That(preview.Errors.Any(e => e.Contains("password", StringComparison.OrdinalIgnoreCase))).IsTrue();
        await Assert.That(await verify.Users.CountAsync()).IsEqualTo(before);
    }

    [Test]
    public async Task Restore_Rolls_Back_When_Insert_Fails()
    {
        await using var fixture = await SqliteFixture.CreateAsync();
        await fixture.SeedAdminAsync();
        byte[] archive;
        await using (var db = fixture.CreateContext())
        {
            db.Settings.Add(new SettingItem
            {
                Key = "restore_marker",
                Value = "original",
                Type = SettingValueType.String,
                Flag = SettingFlag.Private,
                Group = 0,
            });
            await db.SaveChangesAsync();
            var service = new FullBackupService(db, fixture.Config, new BackupMaintenanceGate());
            using var ms = new MemoryStream();
            await service.ExportAsync(ms, null);
            archive = ms.ToArray();
        }

        await using (var db = fixture.CreateContext())
        {
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_setting_insert BEFORE INSERT ON x_settings BEGIN SELECT RAISE(ABORT, 'injected failure'); END;");
        }

        await using var restoreDb = fixture.CreateContext();
        var restore = new FullBackupService(restoreDb, fixture.Config, new BackupMaintenanceGate());
        using var input = new MemoryStream(archive, writable: false);
        await Assert.ThrowsAsync<SqliteException>(async () =>
        {
            await restore.RestoreAsync(input, null, safetyBackupDirectory: null);
        });

        await using var verify = fixture.CreateContext();
        await Assert.That(await verify.Users.CountAsync()).IsEqualTo(1);
        await Assert.That(await verify.Settings.CountAsync(s => s.Key == "restore_marker")).IsEqualTo(1);
    }

    [Test]
    public async Task Maintenance_Gate_Is_Visible_And_Releasable_Across_Threads()
    {
        var gate = new BackupMaintenanceGate();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lease = gate.TryEnterBackgroundOperation();
        await Assert.That(lease).IsNotNull();

        var worker = Task.Run(async () =>
        {
            entered.SetResult(true);
            await release.Task;
            lease!.Dispose();
        });
        await entered.Task;
        using (var secondReader = gate.TryEnterBackgroundOperation())
        {
            await Assert.That(secondReader).IsNotNull();
        }
        await Assert.ThrowsAsync<BackupException>(() => Task.Run(() => gate.BeginRestore()));
        release.SetResult(true);
        await worker;

        using var restore = gate.BeginRestore();
        await Assert.That(gate.IsRestoring).IsTrue();
        await Assert.ThrowsAsync<BackupException>(() => Task.Run(() => gate.EnsureWritesAllowed("test write")));
        await Assert.That(gate.TryEnterBackgroundOperation()).IsNull();
    }

    [Test]
    public async Task Ef_Writes_Are_Blocked_During_Restore_And_Resume_After_Lease()
    {
        await using var fixture = await SqliteFixture.CreateAsync();
        await fixture.SeedAdminAsync();
        var gate = new BackupMaintenanceGate();
        await using var db = fixture.CreateContext(gate);
        using (gate.BeginRestore())
        {
            db.Settings.Add(new SettingItem
            {
                Key = "blocked",
                Value = "x",
                Type = SettingValueType.String,
                Flag = SettingFlag.Private,
                Group = 0,
            });
            await Assert.ThrowsAsync<BackupException>(() => db.SaveChangesAsync());
            db.ChangeTracker.Clear();
        }

        db.Settings.Add(new SettingItem
        {
            Key = "allowed",
            Value = "x",
            Type = SettingValueType.String,
            Flag = SettingFlag.Private,
            Group = 0,
        });
        await db.SaveChangesAsync();
        await Assert.That(await db.Settings.CountAsync(s => s.Key == "allowed")).IsEqualTo(1);

        var tasks = new TaskService(maintenance: gate);
        var tid = await tasks.CreateAsync(TaskType.Copy, (_, ct) => Task.Delay(10, ct));
        await Assert.That(tid).IsNotNull();
        await Task.Delay(100);
        await Assert.That(gate.TryEnterBackgroundOperation()).IsNotNull();
    }

    [Test]
    public async Task Restore_Rejects_Active_Task_At_Conflict()
    {
        await using var fixture = await SqliteFixture.CreateAsync();
        await fixture.SeedAdminAsync();
        await using var db = fixture.CreateContext();
        db.BackgroundTasks.Add(new BackgroundTask
        {
            Id = "copy-active",
            Type = TaskType.Copy,
            Name = "copy",
            State = TaskState.Running,
            CreatedAt = FixedTime,
            StartTime = FixedTime,
        });
        await db.SaveChangesAsync();

        var gate = new BackupMaintenanceGate();
        var service = new FullBackupService(db, fixture.Config, gate);
        using var input = new MemoryStream("not a zip"u8.ToArray(), writable: false);
        var ex = await Assert.ThrowsAsync<BackupException>(() => service.RestoreAsync(input, null, null));
        await Assert.That(ex!.StatusCode).IsEqualTo(409);
    }

    [Test]
    public async Task Invalid_Archives_And_Unsafe_Entries_Are_Rejected()
    {
        await using var fixture = await SqliteFixture.CreateAsync();
        await fixture.SeedAdminAsync();
        await using var db = fixture.CreateContext();
        var service = new FullBackupService(db, fixture.Config, new BackupMaintenanceGate());

        using var garbage = new MemoryStream(Encoding.UTF8.GetBytes("not a zip"), writable: false);
        await Assert.ThrowsAsync<BackupException>(() => service.PreviewAsync(garbage, null));

        var missingManifest = CreateZip(zip => WriteEntry(zip, FullBackupFormat.DescriptorEntry,
            JsonSerializer.Serialize(new BackupDescriptor(), BackupJson.Options)));
        using var missing = new MemoryStream(missingManifest, writable: false);
        await Assert.ThrowsAsync<BackupException>(() => service.PreviewAsync(missing, null));

        var future = CreateZip(zip =>
        {
            WriteEntry(zip, FullBackupFormat.DescriptorEntry, JsonSerializer.Serialize(new BackupDescriptor
            {
                Version = FullBackupFormat.Version + 1,
            }, BackupJson.Options));
            WriteEntry(zip, FullBackupFormat.ManifestEntry, "{}");
        });
        using var futureStream = new MemoryStream(future, writable: false);
        await Assert.ThrowsAsync<BackupException>(() => service.PreviewAsync(futureStream, null));

        var archive = await ExportAsync(fixture, null);
        var unsafeZip = RewriteZip(archive, entries =>
        {
            entries["../escape.json"] = Encoding.UTF8.GetBytes("{}");
            return entries;
        });
        using var unsafeStream = new MemoryStream(unsafeZip, writable: false);
        var preview = await service.PreviewAsync(unsafeStream, null);
        await Assert.That(preview.Errors.Any(e => e.Contains("Unsafe", StringComparison.Ordinal))).IsTrue();
        await Assert.That(preview.CanRestore).IsFalse();
    }

    [Test]
    public async Task Preview_Rejects_Future_Migration_Duplicate_Key_And_Missing_Admin()
    {
        await using var fixture = await SqliteFixture.CreateAsync();
        await fixture.SeedAdminAsync();
        var archive = await ExportAsync(fixture, null);

        await using var db = fixture.CreateContext();
        var service = new FullBackupService(db, fixture.Config, new BackupMaintenanceGate());

        var futureMigration = RewriteManifest(archive, manifest => manifest.Migrations.Add("9999_future"));
        using var futureStream = new MemoryStream(futureMigration, writable: false);
        var future = await service.PreviewAsync(futureStream, null);
        await Assert.That(future.Errors.Any(e => e.Contains("unknown", StringComparison.OrdinalIgnoreCase))).IsTrue();

        var noAdmin = RewriteTableRows(archive, "x_users", "[]"u8.ToArray(), 0);
        using var noAdminStream = new MemoryStream(noAdmin, writable: false);
        var missing = await service.PreviewAsync(noAdminStream, null);
        await Assert.That(missing.Errors.Any(e => e.Contains("administrator", StringComparison.OrdinalIgnoreCase))).IsTrue();

        var usersEntry = FindManifestEntry(archive, "x_users");
        var usersJson = ReadZipEntry(archive, usersEntry);
        var rows = JsonNode.Parse(usersJson)!.AsArray();
        rows.Add(rows[0]!.DeepClone());
        var duplicateBytes = Encoding.UTF8.GetBytes(rows.ToJsonString());
        var duplicate = RewriteTableRows(archive, "x_users", duplicateBytes, rows.Count);
        using var duplicateStream = new MemoryStream(duplicate, writable: false);
        var duplicatePreview = await service.PreviewAsync(duplicateStream, null);
        await Assert.That(duplicatePreview.Errors.Any(e => e.Contains("Duplicate primary key", StringComparison.Ordinal))).IsTrue();
        await Assert.That(duplicatePreview.CanRestore).IsFalse();
    }

    [Test]
    public async Task Encrypted_Table_Tampering_And_Manifest_Tampering_Are_Detected()
    {
        await using var fixture = await SqliteFixture.CreateAsync();
        await fixture.SeedAdminAsync();
        var archive = await ExportAsync(fixture, "correct horse");
        await using var db = fixture.CreateContext();
        var service = new FullBackupService(db, fixture.Config, new BackupMaintenanceGate());

        var tamperedTable = RewriteZip(archive, entries =>
        {
            var name = entries.Keys.First(k => k.StartsWith("tables/", StringComparison.Ordinal));
            entries[name][^1] ^= 0x80;
            return entries;
        });
        using var tableStream = new MemoryStream(tamperedTable, writable: false);
        var table = await service.PreviewAsync(tableStream, "correct horse");
        await Assert.That(table.CanRestore).IsFalse();
        await Assert.That(table.Errors.Any(e => e.Contains("authentication", StringComparison.OrdinalIgnoreCase) ||
                                                e.Contains("truncated", StringComparison.OrdinalIgnoreCase) ||
                                                e.Contains("corrupted", StringComparison.OrdinalIgnoreCase))).IsTrue();

        var tamperedManifest = RewriteManifest(archive, manifest => manifest.AppVersion = "tampered");
        using var manifestStream = new MemoryStream(tamperedManifest, writable: false);
        var manifest = await service.PreviewAsync(manifestStream, "correct horse");
        await Assert.That(manifest.Errors.Any(e => e.Contains("authentication", StringComparison.OrdinalIgnoreCase))).IsTrue();
        await Assert.That(manifest.CanRestore).IsFalse();
    }

    [Test]
    // 这一个用例会启动真实 Web 主机。Serilog 的 ReloadableLogger 是进程级单例、只能冻结一次，
    // 同进程里并发 build 两个主机就会抛「The logger is already frozen」。因此与其它
    // 构建主机的用例共用 "WebIntegration" 串行键 —— 不是为了让测试更快，而是为了不崩。
    [NotInParallel("WebIntegration")]
    public async Task Backup_Endpoints_Require_Auth_And_Return_Zip_And_Errors()
    {
        using var factory = new TestWebAppFactory();
        var anonymous = factory.CreateClient();
        var export = await anonymous.PostAsJsonAsync("/api/admin/backup/export", new { password = (string?)null });
        await Assert.That(export.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        using var anonymousForm = new MultipartFormDataContent();
        anonymousForm.Add(new ByteArrayContent([1]), "file", "x.zip");
        var preview = await anonymous.PostAsync("/api/admin/backup/preview", anonymousForm);
        await Assert.That(preview.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        using var anonymousRestoreForm = new MultipartFormDataContent();
        anonymousRestoreForm.Add(new ByteArrayContent([1]), "file", "x.zip");
        var restore = await anonymous.PostAsync("/api/admin/backup/restore", anonymousRestoreForm);
        if (restore.StatusCode == HttpStatusCode.NotFound)
        {
            var endpoints = factory.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints
                .Select(e => e.DisplayName).Where(n => n!.Contains("backup", StringComparison.OrdinalIgnoreCase));
            throw new InvalidOperationException("restore 404; backup endpoints: " + string.Join(" | ", endpoints));
        }
        await Assert.That(restore.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);

        var client = factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "admin" });
        login.EnsureSuccessStatusCode();
        using var loginJson = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        var token = loginJson.RootElement.GetProperty("data").GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);

        var exported = await client.PostAsJsonAsync("/api/admin/backup/export", new { password = (string?)null });
        await Assert.That(exported.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(exported.Content.Headers.ContentType!.MediaType).IsEqualTo("application/zip");
        await Assert.That(exported.Content.Headers.ContentDisposition!.FileName).Contains("openlist-full-");
        var bytes = await exported.Content.ReadAsByteArrayAsync();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var gate = scope.ServiceProvider.GetRequiredService<BackupMaintenanceGate>();
        var service = new FullBackupService(db, new DatabaseConfig { Type = "sqlite" }, gate);
        using var input = new MemoryStream(bytes, writable: false);
        var valid = await service.PreviewAsync(input, null);
        await Assert.That(valid.CanRestore).IsTrue();

        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent("not zip"u8.ToArray()), "file", "bad.zip");
        var bad = await client.PostAsync("/api/admin/backup/preview", form);
        await Assert.That(bad.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var error = JsonDocument.Parse(await bad.Content.ReadAsStringAsync());
        await Assert.That(error.RootElement.GetProperty("code").GetInt32()).IsEqualTo(400);

        // 同一工厂内验证恢复后的认证：测试进程不能第二次构建 Serilog 全局 logger。
        using var restoreForm = new MultipartFormDataContent();
        restoreForm.Add(new ByteArrayContent(bytes), "file", "full.zip");
        var restored = await client.PostAsync("/api/admin/backup/restore", restoreForm);
        var body = await restored.Content.ReadAsStringAsync();
        if (restored.StatusCode != HttpStatusCode.OK)
            throw new InvalidOperationException($"restore failed {(int)restored.StatusCode}: {body}");

        var oldTokenResult = await client.PostAsJsonAsync("/api/admin/backup/export", new { password = (string?)null });
        await Assert.That(oldTokenResult.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);

        await Task.Delay(1100);
        client.DefaultRequestHeaders.Authorization = null;
        var relogin = await client.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "admin" });
        relogin.EnsureSuccessStatusCode();
        using var reloginJson = JsonDocument.Parse(await relogin.Content.ReadAsStringAsync());
        var newToken = reloginJson.RootElement.GetProperty("data").GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new("Bearer", newToken);
        var exportAfterRelogin = await client.PostAsJsonAsync("/api/admin/backup/export", new { password = (string?)null });
        await Assert.That(exportAfterRelogin.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task WebAuthn_Uint_And_All_Mapped_Columns_Support_Roundtrip()
    {
        await using var fixture = await SqliteFixture.CreateAsync();
        var admin = await fixture.SeedAdminAsync();
        const uint signCount = 4_000_000_000;
        await using (var db = fixture.CreateContext())
        {
            db.Set<WebAuthnCredential>().Add(new WebAuthnCredential
            {
                UserId = admin.Id,
                CredentialId = "credential-1",
                UserHandle = "handle",
                PublicKey = "public-key",
                SignCount = signCount,
                CreatedAt = FixedTime,
            });
            await db.SaveChangesAsync();
        }

        var archive = await ExportAsync(fixture, null);
        await using var restoreDb = fixture.CreateContext();
        await restoreDb.Database.ExecuteSqlRawAsync("DELETE FROM x_authn_credentials");
        await restoreDb.SaveChangesAsync();
        await using var input = new MemoryStream(archive, writable: false);
        var result = await new FullBackupService(restoreDb, fixture.Config, new BackupMaintenanceGate())
            .RestoreAsync(input, null, null);
        await Assert.That(result.RestoredRows).IsGreaterThan(0);
        var credential = await restoreDb.Set<WebAuthnCredential>().AsNoTracking().SingleAsync();
        await Assert.That(credential.SignCount).IsEqualTo(signCount);
    }

    [Test]
    public async Task Duplicate_Unique_Username_Is_Rejected_Before_Insert()
    {
        await using var fixture = await SqliteFixture.CreateAsync();
        await fixture.SeedAdminAsync();
        var archive = await ExportAsync(fixture, null);
        var usersEntry = FindManifestEntry(archive, "x_users");
        var rows = JsonNode.Parse(ReadZipEntry(archive, usersEntry))!.AsArray();
        var clone = rows[0]!.DeepClone()!.AsObject();
        clone["Id"] = 999;
        rows.Add(clone);
        var bytes = Encoding.UTF8.GetBytes(rows.ToJsonString());
        var tampered = RewriteTableRows(archive, "x_users", bytes, rows.Count);
        await using var db = fixture.CreateContext();
        var service = new FullBackupService(db, fixture.Config, new BackupMaintenanceGate());
        using var stream = new MemoryStream(tampered, writable: false);
        var preview = await service.PreviewAsync(stream, null);
        await Assert.That(preview.Errors.Any(e => e.Contains("Duplicate unique key", StringComparison.Ordinal))).IsTrue();
        await Assert.That(preview.CanRestore).IsFalse();
    }

    [Test]
    public async Task Restored_Unfinished_Tasks_Are_Normalized_And_Do_Not_Block_Next_Restore()
    {
        await using var fixture = await SqliteFixture.CreateAsync();
        await fixture.SeedAdminAsync();
        await using (var db = fixture.CreateContext())
        {
            db.BackgroundTasks.Add(new BackgroundTask
            {
                Id = "stale-running",
                Type = TaskType.Copy,
                Name = "stale",
                State = TaskState.Running,
                CreatedAt = FixedTime,
                StartTime = FixedTime,
            });
            await db.SaveChangesAsync();
        }
        var archive = await ExportAsync(fixture, null);
        await using var taskDb = fixture.CreateContext();
        // 先删除当前任务，确保恢复不是被“现有活动任务”拦截。
        await taskDb.Database.ExecuteSqlRawAsync("DELETE FROM x_tasks");
        await taskDb.SaveChangesAsync();
        using (var input = new MemoryStream(archive, writable: false))
            await new FullBackupService(taskDb, fixture.Config, new BackupMaintenanceGate()).RestoreAsync(input, null, null);
        var restored = await taskDb.BackgroundTasks.SingleAsync(t => t.Id == "stale-running");
        await Assert.That(restored.State).IsEqualTo(TaskState.Errored);
        await Assert.That(restored.EndTime).IsNotNull();

        // 再次恢复不应再被归一化后的历史任务拒绝。
        using var second = new MemoryStream(archive, writable: false);
        var result = await new FullBackupService(taskDb, fixture.Config, new BackupMaintenanceGate())
            .RestoreAsync(second, null, null);
        await Assert.That(result.RestoredRows).IsGreaterThan(0);
    }

    [Test]
    public async Task Graph_Reader_Grant_Backup_Never_Revives_And_Rejects_Older_Revisions()
    {
        await using var fixture=await SqliteFixture.CreateAsync(migrate:true);
        var admin=await fixture.SeedAdminAsync();
        await using(var db=fixture.CreateContext())
        {
            await DbInitializer.MigrateSchemaAsync(db,false,default);
            db.Add(new MediaGraphConsumerGrant{UserId=admin.Id,LibraryId=3,Allowed=true,Revision=1,ChangedBy=admin.Id,ChangedAt=FixedTime});
            await db.SaveChangesAsync();
        }
        var old=await ExportAsync(fixture,null);
        await using(var db=fixture.CreateContext())
        {
            using var input=new MemoryStream(old,false);
            var restored=await new FullBackupService(db,fixture.Config,new BackupMaintenanceGate()).RestoreAsync(input,null,null);
            await Assert.That(restored.RestoredRows).IsGreaterThan(0);
            var grant=await db.Set<MediaGraphConsumerGrant>().AsNoTracking().SingleAsync();
            await Assert.That(grant.Allowed).IsFalse();
            await Assert.That(grant.Revision).IsEqualTo(2L);
        }
        await using(var db=fixture.CreateContext())
        {
            using var input=new MemoryStream(old,false);
            var error=await Assert.ThrowsAsync<BackupException>(()=>new FullBackupService(db,fixture.Config,new BackupMaintenanceGate()).RestoreAsync(input,null,null));
            await Assert.That(error.Message.Contains("ACL restore refused")).IsTrue();
        }
        await using(var db=fixture.CreateContext())
        {
            var grant=await db.Set<MediaGraphConsumerGrant>().AsNoTracking().SingleAsync();
            await Assert.That(grant.Allowed).IsFalse();
            await Assert.That(grant.Revision).IsEqualTo(2L);
        }
        // Fresh target may import evidence, but never inherit active grants.
        await using var target=await SqliteFixture.CreateAsync(migrate:true);
        await using(var db=target.CreateContext())
        {
            await DbInitializer.MigrateSchemaAsync(db,false,default);
            using var input=new MemoryStream(old,false);
            await new FullBackupService(db,target.Config,new BackupMaintenanceGate()).RestoreAsync(input,null,null);
            var grant=await db.Set<MediaGraphConsumerGrant>().AsNoTracking().SingleAsync();
            await Assert.That(grant.Allowed).IsFalse();
            await Assert.That(grant.Revision).IsEqualTo(2L);
        }
    }

    [Test]
    public async Task Real_Migration_Database_Restores_And_Sqlite_New_Id_Does_Not_Collide()
    {
        await using var fixture = await SqliteFixture.CreateAsync(migrate: true);
        await using (var initial = fixture.CreateContext())
        {
            await DbInitializer.InitializeAsync(initial, new OpenList.Core.Configuration.AppConfiguration(), devMode: true);
        }
        await using var exportDb = fixture.CreateContext();
        var service = new FullBackupService(exportDb, fixture.Config, new BackupMaintenanceGate());
        using var exported = new MemoryStream();
        var manifest = await service.ExportAsync(exported, null);
        await Assert.That(manifest.Tables.Any(t => t.Name == "__EFMigrationsHistory")).IsFalse();
        await Assert.That(manifest.Migrations).IsNotEmpty();

        exported.Position = 0;
        await using var restoreDb = fixture.CreateContext();
        var restored = await new FullBackupService(restoreDb, fixture.Config, new BackupMaintenanceGate())
            .RestoreAsync(exported, null, null);
        await Assert.That(restored.RestoredRows).IsGreaterThan(0);

        await using var verify = fixture.CreateContext();
        var added = verify.Settings.Add(new SettingItem
        {
            Key = "sqlite_sequence_probe",
            Value = "ok",
            Type = SettingValueType.String,
            Flag = SettingFlag.Private,
            Group = 0,
        });
        await verify.SaveChangesAsync();
        await Assert.That(added.Entity.Key).IsEqualTo("sqlite_sequence_probe");
        var user = new User { Username = "id-probe", PasswordHash = "x", CreatedAt = FixedTime, UpdatedAt = FixedTime };
        verify.Users.Add(user);
        await verify.SaveChangesAsync();
        await Assert.That(user.Id).IsGreaterThan(1);
    }

    [Test]
    public async Task Global_Token_Epoch_Persists_Across_Process_Restart()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ol-epoch-{Guid.NewGuid():N}");
        try
        {
            var first = new GlobalTokenEpoch(path);
            var issued = DateTimeOffset.UtcNow.AddMinutes(-5);
            first.InvalidateAll(DateTimeOffset.UtcNow);
            await Assert.That(first.IsStale(issued.UtcDateTime)).IsTrue();
            var restarted = new GlobalTokenEpoch(path);
            await Assert.That(restarted.IsStale(issued.UtcDateTime)).IsTrue();
            await Assert.That(restarted.IsStale(DateTimeOffset.UtcNow.AddMinutes(5).UtcDateTime)).IsFalse();
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Test]
    public async Task Composite_Key_Encoding_Is_Not_Ambiguous_For_Control_Characters()
    {
        var method = typeof(FullBackupService).GetMethod("EncodeKey",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var first = (string)method.Invoke(null, [new object?[] { "x\u001f7", "z" }])!;
        var second = (string)method.Invoke(null, [new object?[] { "x", "7\u001fz" }])!;
        await Assert.That(first).IsNotEqualTo(second);
    }

    [Test]
    public async Task Postgres_Sequence_Identifiers_Are_Quoted_As_Sql_Literals()
    {
        // 该方法只负责 SQL 字面量转义；无 PostgreSQL 实例时不宣称实机序列恢复已验证。
        var method = typeof(FullBackupService).GetMethod("QuoteSqlLiteral",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        var actual = (string)method!.Invoke(null, ["a'b"])!;
        await Assert.That(actual).IsEqualTo("a''b");
    }

    private static async Task<byte[]> ExportAsync(SqliteFixture fixture, string? password)
    {
        await using var db = fixture.CreateContext();
        var service = new FullBackupService(db, fixture.Config, new BackupMaintenanceGate());
        using var ms = new MemoryStream();
        await service.ExportAsync(ms, password);
        return ms.ToArray();
    }

    private static byte[] RewriteManifest(byte[] archive, Action<BackupManifest> change)
    {
        using var zip = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read, leaveOpen: true);
        var manifest = JsonSerializer.Deserialize<BackupManifest>(
            zip.GetEntry(FullBackupFormat.ManifestEntry)!.Open(), BackupJson.Options)!;
        change(manifest);
        var json = JsonSerializer.Serialize(manifest, BackupJson.Options);
        return RewriteZip(archive, entries =>
        {
            // 未加密用例使用；加密用例同时需要旧 MAC 来证明篡改被发现，因此不重算 MAC。
            entries[FullBackupFormat.ManifestEntry] = Encoding.UTF8.GetBytes(json);
            return entries;
        });
    }

    internal static byte[] RewriteTableRows(byte[] archive, string table, byte[] rows, long rowCount)
    {
        using var zip = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read);
        var manifest = JsonSerializer.Deserialize<BackupManifest>(
            zip.GetEntry(FullBackupFormat.ManifestEntry)!.Open(), BackupJson.Options)!;
        var item = manifest.Tables.Single(t => t.Name == table);
        return RewriteZip(archive, entries =>
        {
            entries[item.Entry] = rows;
            item.Rows = rowCount;
            item.Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(rows)).ToLowerInvariant();
            entries[FullBackupFormat.ManifestEntry] = Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(manifest, BackupJson.Options));
            return entries;
        });
    }

    internal static string FindManifestEntry(byte[] archive, string table)
    {
        using var zip = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read);
        var manifest = JsonSerializer.Deserialize<BackupManifest>(
            zip.GetEntry(FullBackupFormat.ManifestEntry)!.Open(), BackupJson.Options)!;
        return manifest.Tables.Single(t => t.Name == table).Entry;
    }

    internal static byte[] ReadZipEntry(byte[] archive, string name)
    {
        using var zip = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read);
        using var ms = new MemoryStream();
        using var input = zip.GetEntry(name)!.Open();
        input.CopyTo(ms);
        return ms.ToArray();
    }

    private static byte[] RewriteZip(byte[] archive, Func<Dictionary<string, byte[]>, Dictionary<string, byte[]>> change)
    {
        var entries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using (var zip = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read))
        {
            foreach (var entry in zip.Entries)
            {
                using var ms = new MemoryStream();
                using var input = entry.Open();
                input.CopyTo(ms);
                entries[entry.FullName] = ms.ToArray();
            }
        }
        change(entries);
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, bytes) in entries)
                WriteEntry(zip, name, bytes);
        }
        return output.ToArray();
    }

    private static byte[] CreateZip(Action<ZipArchive> populate)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true)) populate(zip);
        return ms.ToArray();
    }

    private static void WriteEntry(ZipArchive zip, string name, string text) =>
        WriteEntry(zip, name, Encoding.UTF8.GetBytes(text));

    private static void WriteEntry(ZipArchive zip, string name, byte[] bytes)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        stream.Write(bytes);
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _value;
        public FixedTimeProvider(DateTimeOffset value) => _value = value;
        public override DateTimeOffset GetUtcNow() => _value;
    }

    private sealed class SqliteFixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        public DatabaseConfig Config { get; } = new() { Type = "sqlite" };

        private SqliteFixture(SqliteConnection connection) => _connection = connection;

        public static async Task<SqliteFixture> CreateAsync(bool migrate = false)
        {
            var connection = new SqliteConnection("Data Source=" + Path.Combine(Path.GetTempPath(), $"ol-backup-{Guid.NewGuid():N}.db"));
            await connection.OpenAsync();
            var fixture = new SqliteFixture(connection);
            await using var db = fixture.CreateContext();
            if (migrate)
                await db.Database.MigrateAsync();
            else
                await db.Database.EnsureCreatedAsync();
            return fixture;
        }

        public OpenListDbContext CreateContext(BackupMaintenanceGate? maintenance = null)
        {
            var options = new DbContextOptionsBuilder<OpenListDbContext>()
                .UseSqlite(_connection, sqlite => sqlite.MigrationsAssembly("OpenList.Migrations.Sqlite"))
                .Options;
            return new OpenListDbContext(options, Config, maintenance);
        }

        public async Task<User> SeedAdminAsync()
        {
            await using var db = CreateContext();
            var admin = new User { Id = 1, Username = "admin", PasswordHash = "hash", CreatedAt = FixedTime, UpdatedAt = FixedTime };
            db.Users.Add(admin);
            await db.SaveChangesAsync();
            return admin;
        }

        public ValueTask DisposeAsync() => _connection.DisposeAsync();
    }
}
