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
using OpenList.Media.Domain;

namespace OpenList.Tests;

/// <summary>
/// 0.9.1 定时备份与恢复演练：调度时间窗与补跑、加密凭据不可用停止、维护期间暂停、
/// 本地 / 异地副本校验与独立保留策略、异地重传、中断恢复，以及恢复预检与结果摘要。
/// </summary>
public sealed class BackupScheduleTests
{
    private static readonly DateTimeOffset Day0 = new(2026, 12, 23, 2, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Scheduled_Backup_Verifies_Retains_And_Runs_Once_Per_Window()
    {
        await using var fx = await ScheduleFixture.CreateAsync();
        await fx.SeedDataAsync();

        var request = PlanRequest(fx, enabled: true, password: "plan-secret", retention: 2, offsiteRetention: 2);
        var plan = await fx.SavePlanAsync(request);
        await Assert.That(plan.Id).IsGreaterThan(0);
        await Assert.That(plan.Enabled).IsTrue();
        await Assert.That(plan.CredentialAvailable).IsTrue();
        await Assert.That(plan.HasPassword).IsTrue();
        await Assert.That(plan.LastSuccessAt).IsNull();
        await Assert.That(plan.NextRunAt).IsEqualTo(new DateTimeOffset(2026, 12, 23, 3, 0, 0, TimeSpan.Zero));

        // 计划创建于 02:00，不补执行创建之前的旧时间窗。
        var before = await fx.ListDueAsync();
        await Assert.That(before).IsEmpty();

        fx.Time.Now = new DateTimeOffset(2026, 12, 23, 3, 0, 30, TimeSpan.Zero);
        var first = await fx.ListDueAsync();
        await Assert.That(first.Count).IsEqualTo(1);
        var run1 = first[0];
        await Assert.That(run1.State).IsEqualTo("completed");
        await Assert.That(run1.Trigger).IsEqualTo("scheduled");
        await Assert.That(run1.WindowStart).IsEqualTo(new DateTimeOffset(2026, 12, 23, 3, 0, 0, TimeSpan.Zero));
        await Assert.That(run1.LocalVerified).IsTrue();
        await Assert.That(run1.OffsiteState).IsEqualTo("verified");
        await Assert.That(run1.TotalRows).IsGreaterThan(0);
        await Assert.That(File.Exists(run1.LocalFile)).IsTrue();
        await Assert.That(File.Exists(run1.OffsiteFile)).IsTrue();
        await Assert.That(await fx.VerifyArchiveAsync(run1.LocalFile!, "plan-secret")).IsTrue();
        await Assert.That(await fx.VerifyArchiveAsync(run1.OffsiteFile!, "plan-secret")).IsTrue();
        await Assert.That(run1.CanRetryOffsite).IsFalse();

        var afterFirst = (await fx.ListPlansAsync()).Single();
        await Assert.That(afterFirst.LastSuccessAt).IsEqualTo(fx.Time.Now);
        await Assert.That(afterFirst.LastRunState).IsEqualTo("completed");
        await Assert.That(afterFirst.NextRunAt).IsEqualTo(new DateTimeOffset(2026, 12, 24, 3, 0, 0, TimeSpan.Zero));

        // 同一时间窗重复触发不产生第二条记录。
        var duplicate = await fx.ListDueAsync();
        await Assert.That(duplicate).IsEmpty();
        await Assert.That(await fx.CountRunsAsync()).IsEqualTo(1);

        fx.Time.Now = new DateTimeOffset(2026, 12, 24, 3, 0, 10, TimeSpan.Zero);
        await Assert.That((await fx.ListDueAsync()).Count).IsEqualTo(1);
        fx.Time.Now = new DateTimeOffset(2026, 12, 25, 3, 0, 20, TimeSpan.Zero);
        await Assert.That((await fx.ListDueAsync()).Count).IsEqualTo(1);

        // 保留 2 份：第 1 次本地和异地副本都被清理，最新两份仍可恢复。
        var runs = await fx.ListRunsAsync(plan.Id);
        await Assert.That(runs.Count).IsEqualTo(3);
        await Assert.That(runs.Single(r => r.WindowStart == new DateTimeOffset(2026, 12, 23, 3, 0, 0, TimeSpan.Zero)).LocalPruned).IsTrue();
        await Assert.That(Directory.GetFiles(fx.LocalDir, "openlist-plan-*.zip").Length).IsEqualTo(2);
        await Assert.That(Directory.GetFiles(fx.OffsiteDir, "openlist-plan-*.zip").Length).IsEqualTo(2);
        await Assert.That(Directory.GetFiles(fx.LocalDir, "*.tmp").Length).IsEqualTo(0);
        await Assert.That(await fx.VerifyArchiveAsync(runs[0].LocalFile!, "plan-secret")).IsTrue();
        await Assert.That(await fx.VerifyArchiveAsync(runs[0].OffsiteFile!, "plan-secret")).IsTrue();

        // 服务停机错过多个时间窗时只补最近一次。
        fx.Time.Now = new DateTimeOffset(2026, 12, 30, 4, 0, 0, TimeSpan.Zero);
        var catchUp = await fx.ListDueAsync();
        await Assert.That(catchUp.Count).IsEqualTo(1);
        await Assert.That(catchUp[0].WindowStart).IsEqualTo(new DateTimeOffset(2026, 12, 30, 3, 0, 0, TimeSpan.Zero));
        await Assert.That(await fx.CountRunsAsync()).IsEqualTo(4);
        await Assert.That((await fx.ListDueAsync()).Count).IsEqualTo(0);

        // 尚未到点的当天不提前执行。
        fx.Time.Now = new DateTimeOffset(2026, 12, 31, 2, 0, 0, TimeSpan.Zero);
        await Assert.That((await fx.ListDueAsync()).Count).IsEqualTo(0);
        await Assert.That((await fx.ListPlansAsync()).Single().NextRunAt).IsEqualTo(new DateTimeOffset(2026, 12, 31, 3, 0, 0, TimeSpan.Zero));
    }

    [Test]
    public async Task Plan_Is_Disabled_By_Default_And_Uses_Configured_Timezone()
    {
        await using var fx = await ScheduleFixture.CreateAsync();
        await fx.SeedDataAsync();

        var request = PlanRequest(fx, enabled: false, password: "pw", timeZone: "Asia/Shanghai", timeOfDay: "22:30");
        var plan = await fx.SavePlanAsync(request);
        await Assert.That(plan.Enabled).IsFalse();
        await Assert.That(plan.NextRunAt).IsNull();
        await Assert.That(await fx.ListDueAsync()).IsEmpty();

        // 20:00（上海）= 12:00 UTC 启用，22:30 的下一次运行是今天 14:30 UTC；启用前的旧时间窗不补跑。
        fx.Time.Now = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        var updated = await fx.SavePlanAsync(PlanRequest(fx, enabled: true, password: "", timeZone: "Asia/Shanghai", timeOfDay: "22:30"), plan.Id);
        await Assert.That(updated.Enabled).IsTrue();
        await Assert.That(updated.HasPassword).IsTrue();
        await Assert.That(updated.NextRunAt).IsEqualTo(new DateTimeOffset(2026, 12, 23, 14, 30, 0, TimeSpan.Zero));
        await Assert.That(await fx.ListDueAsync()).IsEmpty();

        fx.Time.Now = new DateTimeOffset(2026, 12, 23, 14, 30, 5, TimeSpan.Zero);
        var created = await fx.ListDueAsync();
        await Assert.That(created.Count).IsEqualTo(1);
        await Assert.That(created[0].WindowStart).IsEqualTo(new DateTimeOffset(2026, 12, 23, 14, 30, 0, TimeSpan.Zero));
        await Assert.That(created[0].State).IsEqualTo("completed");
        await Assert.That((await fx.ListPlansAsync()).Single().NextRunAt).IsEqualTo(new DateTimeOffset(2026, 12, 24, 14, 30, 0, TimeSpan.Zero));
    }

    [Test]
    public async Task Invalid_Plan_Requests_Are_Rejected()
    {
        await using var fx = await ScheduleFixture.CreateAsync();
        await Assert.ThrowsAsync<BackupException>(() => fx.SavePlanAsync(new BackupPlanRequest
        {
            Name = "", Enabled = true, Directory = fx.LocalDir, Encrypt = false,
        }));
        await Assert.ThrowsAsync<BackupException>(() => fx.SavePlanAsync(PlanRequest(fx, timeZone: "Mars/Olympus")));
        await Assert.ThrowsAsync<BackupException>(() => fx.SavePlanAsync(PlanRequest(fx, timeOfDay: "25:00")));
        await Assert.ThrowsAsync<BackupException>(() => fx.SavePlanAsync(PlanRequest(fx, retention: 0)));
        await Assert.ThrowsAsync<BackupException>(() => fx.SavePlanAsync(new BackupPlanRequest
        {
            Name = "Relative", TimeOfDay = "03:00", TimeZone = "UTC", Retention = 2, Directory = "relative/backups", Encrypt = false,
        }));
        await Assert.ThrowsAsync<BackupException>(() => fx.SavePlanAsync(new BackupPlanRequest
        {
            Name = "Root", TimeOfDay = "03:00", TimeZone = "UTC", Retention = 2, Directory = Path.GetPathRoot(fx.Root)!, Encrypt = false,
        }));
        await Assert.ThrowsAsync<BackupException>(() => fx.SavePlanAsync(PlanRequest(fx, offsite: fx.LocalDir)));
        await Assert.ThrowsAsync<BackupException>(() => fx.SavePlanAsync(new BackupPlanRequest
        {
            Name = "NoPassword", Enabled = true, TimeOfDay = "03:00", TimeZone = "UTC", Retention = 2,
            Directory = fx.LocalDir, Encrypt = true,
        }));
        await Assert.ThrowsAsync<BackupException>(() => fx.SavePlanAsync(PlanRequest(fx), 404));

        await using (var empty = fx.CreateContext())
            await Assert.That(await empty.BackupPlans.CountAsync()).IsEqualTo(0);

        // 使加密凭据失效后，更新计划不能悄悄继续使用旧密码。
        var plan = await fx.SavePlanAsync(PlanRequest(fx, password: "pw"));
        File.Delete(BackupSecretProtector.DefaultKeyFile(fx.Config));
        await Assert.ThrowsAsync<BackupException>(() => fx.SavePlanAsync(PlanRequest(fx, password: ""), plan.Id));
    }

    [Test]
    public async Task Credential_Unavailable_Stops_Without_Plaintext_Fallback()
    {
        await using var fx = await ScheduleFixture.CreateAsync();
        await fx.SeedDataAsync();
        var plan = await fx.SavePlanAsync(PlanRequest(fx, password: "first-secret"));
        Directory.CreateDirectory(fx.LocalDir);
        Directory.CreateDirectory(fx.OffsiteDir);
        var keyFile = BackupSecretProtector.DefaultKeyFile(fx.Config);
        await Assert.That(File.Exists(keyFile)).IsTrue();
        File.Delete(keyFile);

        var run = await fx.RunNowAsync(plan.Id);
        await Assert.That(run.State).IsEqualTo("failed");
        await Assert.That(run.ErrorCode).IsEqualTo("credential_unavailable");
        await Assert.That(run.LocalVerified).IsFalse();
        await Assert.That(run.LocalFile).IsNull();
        await Assert.That(run.OffsiteState).IsNotEqualTo("verified");
        await Assert.That(Directory.GetFiles(fx.LocalDir)).IsEmpty();
        await Assert.That(Directory.GetFiles(fx.OffsiteDir)).IsEmpty();

        var view = (await fx.ListPlansAsync()).Single();
        await Assert.That(view.CredentialAvailable).IsFalse();
        await Assert.That(view.LastRunState).IsEqualTo("failed");
        await Assert.That(view.LastRunErrorCode).IsEqualTo("credential_unavailable");
        await Assert.That(view.LastSuccessAt).IsNull();

        // 重新输入密码后恢复执行；旧密码不能解开新副本。
        var updated = await fx.SavePlanAsync(PlanRequest(fx, password: "second-secret"), plan.Id);
        await Assert.That(updated.CredentialAvailable).IsTrue();
        var fixedRun = await fx.RunNowAsync(plan.Id);
        await Assert.That(fixedRun.State).IsEqualTo("completed");
        await Assert.That(fixedRun.LocalVerified).IsTrue();
        await Assert.That(await fx.VerifyArchiveAsync(fixedRun.LocalFile!, "second-secret")).IsTrue();
        await Assert.That(await fx.VerifyArchiveAsync(fixedRun.LocalFile!, "first-secret")).IsFalse();
        await Assert.That(await fx.VerifyArchiveAsync(fixedRun.OffsiteFile!, "second-secret")).IsTrue();
    }

    [Test]
    public async Task Maintenance_Pauses_Schedule_Without_Consuming_Window()
    {
        await using var fx = await ScheduleFixture.CreateAsync();
        await fx.SeedDataAsync();
        var plan = await fx.SavePlanAsync(PlanRequest(fx, password: "pw"));
        fx.Time.Now = new DateTimeOffset(2026, 12, 23, 3, 0, 5, TimeSpan.Zero);

        using (fx.Gate.BeginRestore())
        {
            await Assert.That(await fx.ListDueAsync()).IsEmpty();
            await Assert.That(await fx.CountRunsAsync()).IsEqualTo(0);
        }

        var runs = await fx.ListDueAsync();
        await Assert.That(runs.Count).IsEqualTo(1);
        await Assert.That(runs[0].WindowStart).IsEqualTo(new DateTimeOffset(2026, 12, 23, 3, 0, 0, TimeSpan.Zero));
        await Assert.That(runs[0].State).IsEqualTo("completed");
        await Assert.That(plan.Id).IsGreaterThan(0);
    }

    [Test]
    public async Task Retention_Is_Independent_And_Only_Deletes_Plan_Owned_Files()
    {
        await using var fx = await ScheduleFixture.CreateAsync();
        await fx.SeedDataAsync();
        var plan = await fx.SavePlanAsync(PlanRequest(fx, enabled: false, password: "pw", retention: 2, offsiteRetention: 3));
        Directory.CreateDirectory(fx.LocalDir);
        Directory.CreateDirectory(fx.OffsiteDir);
        await File.WriteAllTextAsync(Path.Combine(fx.LocalDir, "notes.txt"), "keep");
        await File.WriteAllTextAsync(Path.Combine(fx.LocalDir, "other.zip"), "keep");
        await File.WriteAllTextAsync(Path.Combine(fx.OffsiteDir, "notes.txt"), "keep");
        await File.WriteAllTextAsync(Path.Combine(fx.OffsiteDir, "other.zip"), "keep");

        var runs = new List<BackupRunView>();
        for (var i = 0; i < 4; i++)
        {
            fx.Time.Now = Day0.AddMinutes(i * 5);
            var run = await fx.RunNowAsync(plan.Id);
            await Assert.That(run.State).IsEqualTo("completed");
            runs.Add(run);
        }

        var history = await fx.ListRunsAsync(plan.Id);
        await Assert.That(history.Count).IsEqualTo(4);
        var oldest = history.Single(r => r.Id == runs[0].Id);
        await Assert.That(oldest.LocalPruned).IsTrue();
        await Assert.That(oldest.OffsitePruned).IsTrue();
        var second = history.Single(r => r.Id == runs[1].Id);
        await Assert.That(second.LocalPruned).IsTrue();
        await Assert.That(second.OffsitePruned).IsFalse();
        var newest = history.Single(r => r.Id == runs[3].Id);
        await Assert.That(newest.LocalPruned).IsFalse();
        await Assert.That(newest.OffsitePruned).IsFalse();

        await Assert.That(Directory.GetFiles(fx.LocalDir, "openlist-plan-*.zip").Length).IsEqualTo(2);
        await Assert.That(Directory.GetFiles(fx.OffsiteDir, "openlist-plan-*.zip").Length).IsEqualTo(3);
        await Assert.That(File.Exists(Path.Combine(fx.LocalDir, "notes.txt"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(fx.LocalDir, "other.zip"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(fx.OffsiteDir, "notes.txt"))).IsTrue();
        await Assert.That(File.Exists(Path.Combine(fx.OffsiteDir, "other.zip"))).IsTrue();
        await Assert.That(await fx.VerifyArchiveAsync(newest.LocalFile!, "pw")).IsTrue();
        await Assert.That(await fx.VerifyArchiveAsync(newest.OffsiteFile!, "pw")).IsTrue();
    }

    [Test]
    public async Task Offsite_Failure_Is_Partial_And_Retry_Is_Independent()
    {
        await using var fx = await ScheduleFixture.CreateAsync();
        await fx.SeedDataAsync();
        var plan = await fx.SavePlanAsync(PlanRequest(fx, enabled: false, password: "pw"));
        Directory.CreateDirectory(fx.LocalDir);
        Directory.CreateDirectory(fx.Root);
        await File.WriteAllTextAsync(fx.OffsiteDir, "blocker"); // 保存时不存在，运行时变成文件导致建目录失败

        var partial = await fx.RunNowAsync(plan.Id);
        await Assert.That(partial.State).IsEqualTo("partial");
        await Assert.That(partial.LocalVerified).IsTrue();
        await Assert.That(File.Exists(partial.LocalFile)).IsTrue();
        await Assert.That(await fx.VerifyArchiveAsync(partial.LocalFile!, "pw")).IsTrue();
        await Assert.That(partial.OffsiteState).IsEqualTo("failed");
        await Assert.That(partial.OffsiteError).Contains("offsite_write_failed");
        await Assert.That(partial.CanRetryOffsite).IsTrue();

        File.Delete(fx.OffsiteDir);
        var retried = await fx.RetryOffsiteAsync(partial.Id);
        await Assert.That(retried.State).IsEqualTo("completed");
        await Assert.That(retried.OffsiteState).IsEqualTo("verified");
        await Assert.That(retried.OffsiteError).IsNull();
        await Assert.That(retried.ErrorCode).IsNull();
        await Assert.That(retried.Error).IsNull();
        await Assert.That(File.Exists(retried.OffsiteFile)).IsTrue();
        await Assert.That(await fx.VerifyArchiveAsync(retried.OffsiteFile!, "pw")).IsTrue();
        await Assert.That(File.Exists(partial.LocalFile)).IsTrue();
        await Assert.That((await fx.ListRunsAsync(plan.Id)).Single().State).IsEqualTo("completed");

        // 异地重传仍需可用凭据；缺失时保持本地成功、提示重新输入密码且不产生明文副本。
        await fx.SavePlanAsync(PlanRequest(fx, enabled: false, password: "", offsite: Path.Combine(fx.Root, "offsite2")), plan.Id);
        Directory.Delete(fx.OffsiteDir, recursive: true);
        await File.WriteAllTextAsync(Path.Combine(fx.Root, "offsite2"), "block");
        var partial2 = await fx.RunNowAsync(plan.Id);
        await Assert.That(partial2.State).IsEqualTo("partial");
        File.Delete(Path.Combine(fx.Root, "offsite2"));
        File.Delete(BackupSecretProtector.DefaultKeyFile(fx.Config));
        var blocked = await fx.RetryOffsiteAsync(partial2.Id);
        await Assert.That(blocked.State).IsEqualTo("partial");
        await Assert.That(blocked.OffsiteState).IsEqualTo("failed");
        await Assert.That(blocked.OffsiteError).Contains("credential_unavailable");
        await Assert.That(Directory.Exists(Path.Combine(fx.Root, "offsite2"))).IsFalse();
        await Assert.That(File.Exists(blocked.LocalFile)).IsTrue();
    }

    [Test]
    public async Task Write_Failure_And_Interrupted_Recovery_Are_Recorded_Without_Partial_Files()
    {
        await using var fx = await ScheduleFixture.CreateAsync();
        await fx.SeedDataAsync();
        var plan = await fx.SavePlanAsync(PlanRequest(fx, enabled: false, password: "pw"));
        var blockedDir = Path.Combine(fx.Root, "blocker", "backups");
        await File.WriteAllTextAsync(Path.Combine(fx.Root, "blocker"), "not a directory");
        var badPlan = await fx.SavePlanAsync(PlanRequest(fx, enabled: false, password: "pw", local: blockedDir));

        var failed = await fx.RunNowAsync(badPlan.Id);
        await Assert.That(failed.State).IsEqualTo("failed");
        await Assert.That(failed.ErrorCode).IsEqualTo("write_failed");
        await Assert.That(failed.Error).Contains("Could not create the backup directory");
        await Assert.That(failed.LocalVerified).IsFalse();
        await Assert.That(failed.LocalFile).IsNull();
        await Assert.That(Directory.Exists(blockedDir)).IsFalse();

        // 构造中断的 running 记录与遗留临时文件，启动恢复只标状态并清理本计划临时文件。
        Directory.CreateDirectory(fx.LocalDir);
        Directory.CreateDirectory(fx.OffsiteDir);
        var localFile = Path.Combine(fx.LocalDir, $"openlist-plan-{plan.Id}-20261223-030000-deadbeef.zip");
        await File.WriteAllBytesAsync(localFile, [1, 2, 3]);
        var tempLocal = Path.Combine(fx.LocalDir, $".openlist-plan-{plan.Id}-stale.zip.tmp");
        var tempOffsite = Path.Combine(fx.OffsiteDir, $".openlist-plan-{plan.Id}-stale.zip.tmp");
        await File.WriteAllTextAsync(tempLocal, "temp");
        await File.WriteAllTextAsync(tempOffsite, "temp");

        await using (var db = fx.CreateContext())
        {
            db.BackupRuns.Add(new BackupRun
            {
                PlanId = plan.Id, Trigger = "scheduled", WindowStart = Day0.AddDays(1), State = "running",
                StartedAt = fx.Time.Now, LocalVerified = true, LocalFile = localFile, LocalBytes = 3,
                OffsiteState = "pending",
            });
            db.BackupRuns.Add(new BackupRun
            {
                PlanId = plan.Id, Trigger = "scheduled", WindowStart = Day0.AddDays(2), State = "running",
                StartedAt = fx.Time.Now, OffsiteState = "none",
            });
            await db.SaveChangesAsync();
        }

        await using (var db = fx.CreateContext())
        {
            var service = fx.CreateService(db);
            await service.RecoverInterruptedAsync();
        }

        var runs = await fx.ListRunsAsync(plan.Id);
        var partial = runs.Single(r => r.LocalVerified);
        await Assert.That(partial.State).IsEqualTo("partial");
        await Assert.That(partial.ErrorCode).IsEqualTo("interrupted");
        await Assert.That(partial.OffsiteState).IsEqualTo("failed");
        await Assert.That(partial.OffsiteError).Contains("interrupted");
        await Assert.That(partial.CompletedAt).IsNotNull();
        var lost = runs.Single(r => r.WindowStart == Day0.AddDays(2));
        await Assert.That(lost.State).IsEqualTo("failed");
        await Assert.That(lost.ErrorCode).IsEqualTo("interrupted");
        await Assert.That(File.Exists(tempLocal)).IsFalse();
        await Assert.That(File.Exists(tempOffsite)).IsFalse();
        await Assert.That(File.Exists(localFile)).IsTrue();

        // 本地文件不是合法备份时，异地重传校验失败并清理临时副本，不改写本地成功状态。
        var retry = await fx.RetryOffsiteAsync(partial.Id);
        await Assert.That(retry.State).IsEqualTo("partial");
        await Assert.That(retry.OffsiteState).IsEqualTo("failed");
        await Assert.That(retry.OffsiteError).Contains("offsite_verify_failed");
        await Assert.That(Directory.GetFiles(fx.OffsiteDir)).IsEmpty();
        await Assert.That(File.Exists(localFile)).IsTrue();
    }

    [Test]
    public async Task Recovery_Precheck_Separates_Blockers_And_Warnings()
    {
        await using var fx = await ScheduleFixture.CreateAsync();
        await fx.SeedDataAsync();
        byte[] archive;
        await using (var db = fx.CreateContext())
        {
            using var ms = new MemoryStream();
            await fx.CreateBackup(db).ExportAsync(ms, null);
            archive = ms.ToArray();
        }

        await using (var db = fx.CreateContext())
        {
            var service = fx.CreateBackup(db);
            using var input = new MemoryStream(archive, writable: false);
            var preview = await service.PreviewAsync(input, null);
            await Assert.That(preview.CanRestore).IsTrue();
            await Assert.That(preview.Errors).IsEmpty();
            await Assert.That(preview.ProviderMatches).IsTrue();
            await Assert.That(preview.RequiresSignIn).IsTrue();
            await Assert.That(preview.ExcludedTables.Contains("x_search_index")).IsTrue();
            await Assert.That(preview.Checks.Any(c => c.Code == "excluded_tables" && c.Severity == "info")).IsTrue();
            await Assert.That(preview.Checks.Any(c => c.Code == "login_invalidated" && c.Severity == "warning")).IsTrue();
            await Assert.That(preview.Checks.Any(c => c.Severity == "blocker")).IsFalse();
            await Assert.That(preview.Checks.Count(c => c.Severity == "blocker")).IsEqualTo(preview.Errors.Count);
            await Assert.That(preview.BackupMigrations.SequenceEqual(preview.CurrentMigrations)).IsTrue();

            // 备份含有当前程序未知的迁移：阻断项，不混在告警里。
            var futureArchive = RewriteManifest(archive, m => m.Migrations.Add("9999_future"));
            using var futureInput = new MemoryStream(futureArchive, writable: false);
            var future = await service.PreviewAsync(futureInput, null);
            await Assert.That(future.CanRestore).IsFalse();
            await Assert.That(future.MigrationsInBackupOnly.Contains("9999_future")).IsTrue();
            await Assert.That(future.Checks.Any(c => c.Code == "migration_unknown" && c.Severity == "blocker")).IsTrue();
            await Assert.That(future.Errors.Any(e => e.Contains("unknown", StringComparison.OrdinalIgnoreCase))).IsTrue();
            await Assert.That(future.Checks.Count(c => c.Severity == "blocker")).IsEqualTo(future.Errors.Count);

            // 跨数据库提供程序：阻断项。
            var crossArchive = RewriteManifest(archive, m => m.Provider = "Npgsql.EntityFrameworkCore.PostgreSQL");
            using var crossInput = new MemoryStream(crossArchive, writable: false);
            var cross = await service.PreviewAsync(crossInput, null);
            await Assert.That(cross.ProviderMatches).IsFalse();
            await Assert.That(cross.Checks.Any(c => c.Code == "provider_mismatch" && c.Severity == "blocker")).IsTrue();
            await Assert.That(cross.CanRestore).IsFalse();

            // 损坏包：完整性阻断项。
            var corrupt = RewriteZip(archive, entries =>
            {
                var key = entries.Keys.First(k => k.StartsWith("tables/", StringComparison.Ordinal));
                entries[key][^1] ^= 0x80;
                return entries;
            });
            using var corruptInput = new MemoryStream(corrupt, writable: false);
            var damaged = await service.PreviewAsync(corruptInput, null);
            await Assert.That(damaged.CanRestore).IsFalse();
            await Assert.That(damaged.Checks.Any(c => c.Severity == "blocker")).IsTrue();
            await Assert.That(damaged.Checks.Count(c => c.Severity == "blocker")).IsEqualTo(damaged.Errors.Count);
        }

        // 加密包：缺少密码与错误密码均为阻断项。
        byte[] encrypted;
        await using (var db = fx.CreateContext())
        {
            using var ms = new MemoryStream();
            await fx.CreateBackup(db).ExportAsync(ms, "right");
            encrypted = ms.ToArray();
        }
        await using (var db = fx.CreateContext())
        {
            var service = fx.CreateBackup(db);
            using var noPasswordInput = new MemoryStream(encrypted, writable: false);
            var noPassword = await service.PreviewAsync(noPasswordInput, null);
            await Assert.That(noPassword.Checks.Any(c => c.Code == "password_required" && c.Severity == "blocker")).IsTrue();
            using var wrongInput = new MemoryStream(encrypted, writable: false);
            var wrong = await service.PreviewAsync(wrongInput, "wrong");
            await Assert.That(wrong.Checks.Any(c => c.Code == "password_invalid" && c.Severity == "blocker")).IsTrue();
            await Assert.That(wrong.CanRestore).IsFalse();
        }
    }

    [Test]
    public async Task Restore_Reports_Actual_Rows_Tasks_And_Keeps_Original_On_Precheck_Or_Safety_Failure()
    {
        await using var fx = await ScheduleFixture.CreateAsync();
        await fx.SeedDataAsync();
        await using (var db = fx.CreateContext())
        {
            db.Settings.Add(new SettingItem
            {
                Key = "restore_marker", Value = "original", Type = SettingValueType.String, Flag = SettingFlag.Private, Group = 0,
            });
            db.BackgroundTasks.Add(new BackgroundTask
            {
                Id = "stale-running", Type = TaskType.Copy, Name = "stale copy", State = TaskState.Running,
                CreatedAt = fx.Time.Now, StartTime = fx.Time.Now,
            });
            await db.SaveChangesAsync();
        }
        byte[] archive;
        await using (var db = fx.CreateContext())
        {
            using var ms = new MemoryStream();
            await fx.CreateBackup(db).ExportAsync(ms, null);
            archive = ms.ToArray();
        }

        var safetyDir = Path.Combine(fx.Root, "safety");
        await using (var db = fx.CreateContext())
        {
            var marker = await db.Settings.SingleAsync(s => s.Key == "restore_marker");
            marker.Value = "mutated";
            // 备份里的未完成任务在恢复时归一化；当前库不能有活动任务阻塞恢复。
            await db.BackgroundTasks.ExecuteDeleteAsync();
            await db.SaveChangesAsync();
            var service = fx.CreateBackup(db);
            using var input = new MemoryStream(archive, writable: false);
            var result = await service.RestoreAsync(input, null, safetyDir);
            await Assert.That(result.SafetyBackupFile).IsNotNull();
            await Assert.That(File.Exists(result.SafetyBackupFile)).IsTrue();
            await Assert.That(await fx.VerifyArchiveAsync(result.SafetyBackupFile!, null)).IsTrue();
            await Assert.That(result.Tables.Sum(t => t.Rows)).IsEqualTo(result.RestoredRows);
            await Assert.That(result.TasksToReview.Count).IsEqualTo(1);
            await Assert.That(result.TasksToReview[0].Id).IsEqualTo("stale-running");
            await Assert.That(result.TasksToReview[0].Name).IsEqualTo("stale copy");
            await Assert.That(result.TasksToReview[0].Message).Contains("Interrupted");
            await Assert.That(result.MountAnomalies).IsEmpty();
        }
        await using (var db = fx.CreateContext())
        {
            await Assert.That((await db.Settings.SingleAsync(s => s.Key == "restore_marker")).Value).IsEqualTo("original");
            var task = await db.BackgroundTasks.SingleAsync(t => t.Id == "stale-running");
            await Assert.That(task.State).IsEqualTo(TaskState.Errored);
            var file = await db.MediaFiles.SingleAsync();
            await Assert.That(file.Path).IsEqualTo("/movies/Example/example.mkv");
            var item = await db.MediaItems.SingleAsync(i => i.Id == 11);
            await Assert.That(item.Title).IsEqualTo("Example");
        }

        // 应急备份失败：恢复停止，当前数据库保持不变。
        await using (var db = fx.CreateContext())
        {
            var marker = await db.Settings.SingleAsync(s => s.Key == "restore_marker");
            marker.Value = "current-unsaved";
            await db.SaveChangesAsync();
            var blocker = Path.Combine(fx.Root, "safety-blocker");
            await File.WriteAllTextAsync(blocker, "file");
            var service = fx.CreateBackup(db);
            using var input = new MemoryStream(archive, writable: false);
            await Assert.ThrowsAsync<BackupException>(() => service.RestoreAsync(input, null, Path.Combine(blocker, "nested")));
        }
        await using (var db = fx.CreateContext())
        {
            await Assert.That((await db.Settings.SingleAsync(s => s.Key == "restore_marker")).Value).IsEqualTo("current-unsaved");
        }

        // 预检失败（错误密码 / 损坏包）：在创建应急备份与修改数据库之前中止。
        byte[] encrypted;
        await using (var db = fx.CreateContext())
        {
            using var ms = new MemoryStream();
            await fx.CreateBackup(db).ExportAsync(ms, "right");
            encrypted = ms.ToArray();
        }
        await using (var db = fx.CreateContext())
        {
            var marker = await db.Settings.SingleAsync(s => s.Key == "restore_marker");
            marker.Value = "keep-me";
            await db.SaveChangesAsync();
            var service = fx.CreateBackup(db);
            using var input = new MemoryStream(encrypted, writable: false);
            await Assert.ThrowsAsync<BackupException>(() => service.RestoreAsync(input, "wrong", safetyDir));
            using var corruptInput = new MemoryStream([1, 2, 3, 4], writable: false);
            await Assert.ThrowsAsync<BackupException>(() => service.RestoreAsync(corruptInput, null, safetyDir));
        }
        await using (var db = fx.CreateContext())
        {
            await Assert.That((await db.Settings.SingleAsync(s => s.Key == "restore_marker")).Value).IsEqualTo("keep-me");
        }
    }

    [Test]
    public async Task Backup_Tables_Are_Mapped_For_Postgres_And_Ordered_For_Restore()
    {
        var options = new DbContextOptionsBuilder<OpenListDbContext>()
            .UseNpgsql("Host=localhost;Database=openlist;Username=openlist;Password=openlist",
                npgsql => npgsql.MigrationsAssembly("OpenList.Migrations.Postgres"))
            .Options;
        await using var db = new OpenListDbContext(options, new DatabaseConfig { Type = "postgres" });
        var tables = BackupSchema.Discover(db);
        var plans = tables.SingleOrDefault(t => t.Name == "x_backup_plans");
        var runs = tables.SingleOrDefault(t => t.Name == "x_backup_runs");
        await Assert.That(plans).IsNotNull();
        await Assert.That(runs).IsNotNull();
        await Assert.That(runs!.Columns.Any(c => c.Name == "WindowStart")).IsTrue();
        await Assert.That(plans!.Columns.Single(c => c.Name == "Secret").ClrType).IsEqualTo(typeof(string));
        await Assert.That(tables.Single(t => t.Name == "x_search_index").Excluded).IsTrue();
        var ordered = BackupSchema.OrderForRestore(BackupSchema.Included(db)).Select(t => t.Name).ToList();
        await Assert.That(ordered.IndexOf("x_backup_plans")).IsLessThan(ordered.IndexOf("x_backup_runs"));
        await Assert.That(ordered.IndexOf("x_backup_runs")).IsLessThan(ordered.IndexOf("x_tasks"));
    }

    [Test]
    [NotInParallel("WebIntegration")]
    public async Task Backup_Schedule_Endpoints_Require_Admin_And_Return_Plan_Run_Views()
    {
        using var factory = new TestWebAppFactory();
        var anonymous = factory.CreateClient();
        var denied = await anonymous.GetAsync("/api/admin/backup/plans");
        await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);

        var client = factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "admin" });
        login.EnsureSuccessStatusCode();
        using var loginJson = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization = new("Bearer", loginJson.RootElement.GetProperty("data").GetProperty("token").GetString());

        var root = Path.Combine(Path.GetTempPath(), "ol-schedule-api-" + Guid.NewGuid().ToString("N"));
        try
        {
            var list = await GetJsonAsync(client, "/api/admin/backup/plans");
            await Assert.That(list.GetProperty("code").GetInt32()).IsEqualTo(200);
            await Assert.That(list.GetProperty("data").GetArrayLength()).IsEqualTo(0);

            var invalid = await client.PostAsJsonAsync("/api/admin/backup/plans", new
            {
                name = "", enabled = false, timeZone = "UTC", timeOfDay = "03:00", retention = 2,
                directory = Path.Combine(root, "backups"), encrypt = false,
            });
            await Assert.That(invalid.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            var invalidBody = JsonDocument.Parse(await invalid.Content.ReadAsStringAsync());
            await Assert.That(invalidBody.RootElement.GetProperty("code").GetInt32()).IsEqualTo(400);

            var created = await PostJsonAsync(client, "/api/admin/backup/plans", new
            {
                name = "Nightly", enabled = false, timeZone = "UTC", timeOfDay = "03:00", retention = 2,
                directory = Path.Combine(root, "backups"), encrypt = true, password = "api-secret",
                offsiteDirectory = Path.Combine(root, "offsite"), offsiteRetention = 2,
            });
            await Assert.That(created.GetProperty("code").GetInt32()).IsEqualTo(200);
            var plan = created.GetProperty("data");
            var planId = plan.GetProperty("id").GetInt64();
            await Assert.That(plan.GetProperty("credentialAvailable").GetBoolean()).IsTrue();
            await Assert.That(plan.GetProperty("nextRunAt").ValueKind).IsEqualTo(JsonValueKind.Null);

            var runResp = await PostJsonAsync(client, $"/api/admin/backup/plans/{planId}/run", new { });
            await Assert.That(runResp.GetProperty("code").GetInt32()).IsEqualTo(200);
            var run = runResp.GetProperty("data");
            await Assert.That(run.GetProperty("state").GetString()).IsEqualTo("completed");
            await Assert.That(run.GetProperty("localVerified").GetBoolean()).IsTrue();
            await Assert.That(run.GetProperty("offsiteState").GetString()).IsEqualTo("verified");
            var runId = run.GetProperty("id").GetInt64();

            var runs = await GetJsonAsync(client, $"/api/admin/backup/runs?planId={planId}");
            await Assert.That(runs.GetProperty("data").GetArrayLength()).IsEqualTo(1);
            await Assert.That(runs.GetProperty("data")[0].GetProperty("planName").GetString()).IsEqualTo("Nightly");

            var updated = await client.PutAsJsonAsync($"/api/admin/backup/plans/{planId}", new
            {
                name = "Nightly 2", enabled = true, timeZone = "UTC", timeOfDay = "04:30", retention = 3,
                directory = Path.Combine(root, "backups"), encrypt = true, password = "",
                offsiteDirectory = Path.Combine(root, "offsite"), offsiteRetention = 2,
            });
            await Assert.That(updated.StatusCode).IsEqualTo(HttpStatusCode.OK);
            var updatedBody = JsonDocument.Parse(await updated.Content.ReadAsStringAsync());
            await Assert.That(updatedBody.RootElement.GetProperty("data").GetProperty("nextRunAt").ValueKind).IsNotEqualTo(JsonValueKind.Null);

            var offsite = await PostJsonAsync(client, $"/api/admin/backup/runs/{runId}/offsite", new { });
            await Assert.That(offsite.GetProperty("data").GetProperty("offsiteState").GetString()).IsEqualTo("verified");

            var deleted = await client.DeleteAsync($"/api/admin/backup/plans/{planId}");
            await Assert.That(deleted.StatusCode).IsEqualTo(HttpStatusCode.OK);
            var empty = await GetJsonAsync(client, "/api/admin/backup/plans");
            await Assert.That(empty.GetProperty("data").GetArrayLength()).IsEqualTo(0);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    // ---------------------------------------------------------------------
    // helpers
    // ---------------------------------------------------------------------

    private static BackupPlanRequest PlanRequest(
        ScheduleFixture fx,
        bool enabled = true,
        string password = "secret",
        string timeZone = "UTC",
        string timeOfDay = "03:00",
        int retention = 7,
        string? local = null,
        string? offsite = null,
        int offsiteRetention = 7,
        bool encrypt = true) => new()
        {
            Name = "Nightly",
            Enabled = enabled,
            TimeZone = timeZone,
            TimeOfDay = timeOfDay,
            Retention = retention,
            Directory = local ?? fx.LocalDir,
            Encrypt = encrypt,
            Password = password,
            OffsiteDirectory = offsite ?? fx.OffsiteDir,
            OffsiteRetention = offsiteRetention,
        };

    private static async Task<JsonElement> PostJsonAsync(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        response.EnsureSuccessStatusCode();
        using var doc = await response.Content.ReadFromJsonAsync<JsonDocument>();
        return doc!.RootElement.Clone();
    }

    private static async Task<JsonElement> GetJsonAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        response.EnsureSuccessStatusCode();
        using var doc = await response.Content.ReadFromJsonAsync<JsonDocument>();
        return doc!.RootElement.Clone();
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
            entries[FullBackupFormat.ManifestEntry] = Encoding.UTF8.GetBytes(json);
            return entries;
        });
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
            {
                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                using var stream = entry.Open();
                stream.Write(bytes);
            }
        }
        return output.ToArray();
    }

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ScheduleFixture : IAsyncDisposable
    {
        private SqliteConnection? _connection;

        public string Root { get; } = Path.Combine(Path.GetTempPath(), "ol-schedule-" + Guid.NewGuid().ToString("N"));
        public string LocalDir => Path.Combine(Root, "backups");
        public string OffsiteDir => Path.Combine(Root, "offsite");
        public DatabaseConfig Config => new() { Type = "sqlite", DBFile = Path.Combine(Root, "data.db") };
        public MutableTimeProvider Time { get; } = new(Day0);
        public BackupMaintenanceGate Gate { get; } = new();
        public BackupScheduleCoordinator Coordinator { get; } = new();

        public static async Task<ScheduleFixture> CreateAsync()
        {
            var fx = new ScheduleFixture();
            Directory.CreateDirectory(fx.Root);
            fx._connection = new SqliteConnection("Data Source=" + Path.Combine(fx.Root, "db.sqlite"));
            await fx._connection.OpenAsync();
            await using var db = fx.CreateContext();
            await db.Database.EnsureCreatedAsync();
            return fx;
        }

        public OpenListDbContext CreateContext()
        {
            var options = new DbContextOptionsBuilder<OpenListDbContext>()
                .UseSqlite(_connection!, sqlite => sqlite.MigrationsAssembly("OpenList.Migrations.Sqlite"))
                .Options;
            return new OpenListDbContext(options, Config, Gate);
        }

        public FullBackupService CreateBackup(OpenListDbContext db) => new(db, Config, Gate, Time);

        public BackupScheduleService CreateService(OpenListDbContext db) =>
            new(db, Config, Gate, CreateBackup(db), Coordinator, Time);

        public async Task SeedDataAsync()
        {
            await using var db = CreateContext();
            db.Users.Add(new User
            {
                Id = 1, Username = "admin", PasswordHash = "hash", CreatedAt = Day0, UpdatedAt = Day0,
            });
            db.Settings.Add(new SettingItem
            {
                Key = "site_title", Value = "Schedule Test", Type = SettingValueType.String, Flag = SettingFlag.Public, Group = 0,
            });
            db.MediaLibraries.Add(new MediaLibrary
            {
                Id = 3, Name = "Movies", Path = "/movies", Type = MediaLibraryType.Movie, AutoScan = false,
                Private = false, CreatedAt = Day0, UpdatedAt = Day0,
            });
            db.MediaItems.Add(new MediaItem
            {
                Id = 11, LibraryId = 3, Type = MediaLibraryType.Movie, Title = "Example", Year = 2026,
                Status = MediaItemStatus.Matched, DirectoryPath = "/movies/Example", CreatedAt = Day0, UpdatedAt = Day0,
            });
            db.MediaFiles.Add(new MediaFile
            {
                Id = 13, ItemId = 11, Path = "/movies/Example/example.mkv", Size = 1234,
                DurationSeconds = 10, CreatedAt = Day0,
            });
            await db.SaveChangesAsync();
        }

        public async Task<BackupPlanView> SavePlanAsync(BackupPlanRequest request, long? id = null)
        {
            await using var db = CreateContext();
            return await CreateService(db).SavePlanAsync(id, request);
        }

        public async Task<IReadOnlyList<BackupPlanView>> ListPlansAsync()
        {
            await using var db = CreateContext();
            return await CreateService(db).ListPlansAsync();
        }

        public async Task<IReadOnlyList<BackupRunView>> ListDueAsync()
        {
            await using var db = CreateContext();
            return await CreateService(db).RunDueAsync();
        }

        public async Task<BackupRunView> RunNowAsync(long planId)
        {
            await using var db = CreateContext();
            return await CreateService(db).RunNowAsync(planId);
        }

        public async Task<BackupRunView> RetryOffsiteAsync(long runId)
        {
            await using var db = CreateContext();
            return await CreateService(db).RetryOffsiteAsync(runId);
        }

        public async Task<IReadOnlyList<BackupRunView>> ListRunsAsync(long planId)
        {
            await using var db = CreateContext();
            return await CreateService(db).ListRunsAsync(planId, 100);
        }

        public async Task<int> CountRunsAsync()
        {
            await using var db = CreateContext();
            return await db.BackupRuns.CountAsync();
        }

        public async Task<bool> VerifyArchiveAsync(string path, string? password)
        {
            if (!File.Exists(path)) return false;
            await using var db = CreateContext();
            try
            {
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                var preview = await CreateBackup(db).PreviewAsync(stream, password);
                return preview.CanRestore;
            }
            catch
            {
                return false;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_connection is not null) await _connection.DisposeAsync();
            try { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); } catch { /* best effort */ }
        }
    }
}
