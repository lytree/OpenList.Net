using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Metadata;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Core.Configuration;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Backup;

namespace OpenList.Tests;

/// <summary>
/// 旧库接管（<see cref="LegacySchemaAdopter"/>）。
///
/// 这一组用例守的是一条**曾经断掉的路**：没有迁移历史的既有库上，<c>MigrateAsync</c>
/// 必然在 <c>Init</c> 撞表失败并被吞掉，于是它永远走不回迁移轨道 —— 之后每个迁移都不执行，
/// 每张新表都得在两份手写 DDL 里各写一遍。接管要保证：
/// <list type="number">
///   <item>旧库被登记成「全部迁移已应用」，从而下一个迁移能正常增量应用；</item>
///   <item>缺失的表按<em>模型</em>补出来，不是按人肉清单；</item>
///   <item>既有数据一行不动（只建表，不改表）；</item>
///   <item>重复启动不会重复盖章（历史表 <c>MigrationId</c> 是主键，重复插入会直接抛）。</item>
/// </list>
///
/// 每个用例用一次性**文件**库：内存库的 <c>Exists()</c> 恒为 true，会让 <c>EnsureCreated</c>
/// 与「库是否为空」的判断全部失真（见 <see cref="BuiltInAdminTests"/> 的同名注释）。
/// </summary>
public class SchemaAdoptionTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Protection_Upgrade_Allows_First_Write_And_Preserves_Evidence(bool legacy)
    {
        var path = NewDbPath();
        var pg = Environment.GetEnvironmentVariable("OPENLIST_TEST_EMPTY_POSTGRES");
        var schema = "a3_" + Guid.NewGuid().ToString("N");
        if (pg != null)
        {
            await using var connection = new Npgsql.NpgsqlConnection(pg);
            await connection.OpenAsync();
            await using var create = new Npgsql.NpgsqlCommand($"CREATE SCHEMA {schema}", connection);
            await create.ExecuteNonQueryAsync();
            pg = new Npgsql.NpgsqlConnectionStringBuilder(pg) { SearchPath = schema }.ConnectionString;
        }

        OpenListDbContext Open(bool previous = false)
        {
            var history = previous && legacy ? "old_history" : "__EFMigrationsHistory";
            var builder = new DbContextOptionsBuilder<OpenListDbContext>();
            if (pg == null)
                builder.UseSqlite($"Data Source={path}", o => o.MigrationsAssembly(SqliteMigrationsAssembly).MigrationsHistoryTable(history));
            else
                builder.UseNpgsql(pg, o => o.MigrationsAssembly("OpenList.Migrations.Postgres").MigrationsHistoryTable(history));
            return new OpenListDbContext(builder.Options, new DatabaseConfig { Type = pg == null ? "sqlite" : "postgres" });
        }

        const string oldWorkPath = "/legacy/root/ordinary-work";
        long oldWorkId;
        await using (var before = Open(true))
        {
            var previous = before.Database.GetMigrations().TakeWhile(m => !m.EndsWith("_MediaProtection")).Last();
            await before.GetService<IMigrator>().MigrateAsync(previous);
            var now = DateTimeOffset.UtcNow;
            await before.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "x_media_libraries" ("Name","Path","Type","AutoScan","Private","CreatedBy","CreatedAt","UpdatedAt")
                VALUES ({"Legacy identity"},{"/legacy/root"},{2},{false},{true},{0L},{now},{now});
                """);
            var oldLibraryId = await before.Database.SqlQuery<long>($"""SELECT "Id" AS "Value" FROM "x_media_libraries" WHERE "Path" = {"/legacy/root"}""").SingleAsync();
            // The historical model predates both CandidateJson and WorkOrigin.
            await before.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "x_media_items" ("LibraryId","Type","Title","Status","DirectoryPath","CreatedAt","UpdatedAt")
                VALUES ({oldLibraryId},{0},{"Legacy ordinary work"},{0},{oldWorkPath},{now},{now});
                """);
            oldWorkId = await before.Database.SqlQuery<long>($"""SELECT "Id" AS "Value" FROM "x_media_items" WHERE "DirectoryPath" = {oldWorkPath}""").SingleAsync();
        }
        await using var db = Open();
        if (legacy)
            await Assert.That(await LegacySchemaAdopter.TryAdoptAsync(db, pg != null, null)).IsTrue();
        await db.Database.MigrateAsync();
        // 旧版 WebDAV 等列由启动时的兼容步骤补齐，恢复演练必须与实际启动顺序一致。
        await DbInitializer.MigrateSchemaAsync(db, pg != null, default);
        // A historical schema without graph tables is adopted from the relational model.
        // Every graph index, including uniqueness/deduplication guards, must physically
        // exist before the migration history can be considered equivalent to a fresh DB.
        var expectedGraphIndexes = db.GetService<IDesignTimeModel>().Model.GetEntityTypes()
            .Where(e => e.GetTableName() is string table &&
                (table.StartsWith("x_resource_", StringComparison.Ordinal) ||
                 table is "x_media_file_resource_links" or "x_media_playback_units" or "x_media_library_item_links" or
                     "x_media_library_source_links" or "x_media_work_ownership" or "x_media_unit_progress"))
            .SelectMany(e => e.GetIndexes().Select(i => i.GetDatabaseName()!)).ToHashSet(StringComparer.Ordinal);
        await Assert.That(expectedGraphIndexes.Count).IsGreaterThanOrEqualTo(5);
        var graphConnection = db.Database.GetDbConnection();
        if (graphConnection.State != System.Data.ConnectionState.Open) await graphConnection.OpenAsync();
        await using (var graphIndexCommand = graphConnection.CreateCommand())
        {
            graphIndexCommand.CommandText = pg == null
                ? "SELECT name FROM sqlite_master WHERE type='index';"
                : "SELECT indexname FROM pg_indexes WHERE schemaname=current_schema();";
            var actualIndexes = new HashSet<string>(StringComparer.Ordinal);
            await using var graphIndexReader = await graphIndexCommand.ExecuteReaderAsync();
            while (await graphIndexReader.ReadAsync()) actualIndexes.Add(graphIndexReader.GetString(0));
            await Assert.That(expectedGraphIndexes.Except(actualIndexes).ToList()).IsEmpty();
        }
        await Assert.That(await db.MediaContentDrafts.CountAsync()).IsEqualTo(0);
        await Assert.That(await db.MediaContentDraftRules.CountAsync()).IsEqualTo(0);
        var migratedRoot = await db.MediaLibraries.AsNoTracking().SingleAsync(l => l.Path == "/legacy/root");
        var migratedWork = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.DirectoryPath == oldWorkPath);
        await Assert.That(migratedWork.Id).IsEqualTo(oldWorkId);
        await Assert.That(migratedWork.LibraryId).IsEqualTo(migratedRoot.Id);
        await Assert.That(migratedWork.WorkOrigin).IsEqualTo(MediaWorkOrigin.Directory);
        await Assert.That(migratedWork.Title).IsEqualTo("Legacy ordinary work");
        await Assert.That(migratedWork.CandidateJson).IsNull();
        await Assert.That(MediaRootPath.HasValidIdentity(migratedRoot.RootIdentity, migratedRoot.RootVersion)).IsTrue();
        var identityBefore = migratedRoot.RootIdentity;
        await DbInitializer.MigrateSchemaAsync(db, pg != null, default);
        await Assert.That((await db.MediaLibraries.AsNoTracking().SingleAsync(l => l.Path == "/legacy/root")).RootIdentity).IsEqualTo(identityBefore);
        db.SearchIndex.Add(new SearchIndexEntry { Name = "a.mp4", Path = "/sample/a.mp4", Parent = "/sample", ModifiedTicks = 1234 });
        var item = new MediaItem { DirectoryPath = "/sample", Title = "深海 Sample" };
        db.MediaItems.Add(item);
        await db.SaveChangesAsync();
        db.Add(new MediaMaintenanceEvidence { ItemId = item.Id, Kind = "manual_review" });
        db.MediaFiles.Add(new MediaFile { ItemId = item.Id, Path = "/sample/01.mp4", LastVerifiedRunId = schema, Availability = MediaAvailability.Missing });
        db.MediaScanLogs.Add(new MediaScanLog { RunId = schema, Scope = "full", Coverage = "complete", MissingCount = 1 });
        await db.SaveChangesAsync();
        await using var reopened = Open();
        var saved = await reopened.MediaItems.SingleAsync(i => i.Id == item.Id);
        await Assert.That(await reopened.MediaItems.IgnoreQueryFilters().CountAsync()).IsEqualTo(2);
        await Assert.That(await reopened.Set<MediaTextIndex>().AnyAsync(t => t.Term == "深海")).IsTrue();
        await Assert.That(await OpenList.Media.Services.MediaKeywords.Match(reopened.MediaItems, reopened, "深海 sample", false).CountAsync()).IsEqualTo(1);
        await Assert.That((await reopened.SearchIndex.SingleAsync()).ModifiedTicks).IsEqualTo(1234L);
        await Assert.That(saved.Provenance).IsEqualTo(MediaProvenance.Unknown);
        var verdict = await OpenList.Media.Services.MediaRetentionPolicy.EvaluateAsync(reopened, [saved], _ => false);
        await Assert.That(verdict[item.Id].Disposition).IsEqualTo(MediaRetentionDisposition.Protected);
        await Assert.That((await reopened.MediaScanLogs.SingleAsync()).MissingCount).IsEqualTo(1);
        reopened.Users.Add(new User { Username = "restore-test" });
        var rootLibrary = new MediaLibrary { Name = "Root draft fixture", Path = "/restore-test/primary", Private = true, RootVersion = 7 };
        reopened.MediaLibraries.Add(rootLibrary);
        await reopened.SaveChangesAsync();
        var reservationIdentity = Guid.NewGuid().ToString("N");
        reopened.MediaLibraryRootDrafts.Add(new() { LibraryId = rootLibrary.Id, Path = "/restore-test/additional", CreatedAt = DateTimeOffset.UtcNow,
            ReservationIdentity = reservationIdentity, ReservationVersion = 3, ReservationConfigurationDigest = new string('A',64),
            ReservationRuntimeDigest = new string('B',64), ReservationPrimaryIdentity = rootLibrary.RootIdentity,
            ReservationPrimaryVersion = rootLibrary.RootVersion, ReservedAt = DateTimeOffset.UtcNow, ReservedBy = 1 });
        var savedCoverage = OpenList.Media.Services.MediaRootCoverageProof.Encode([new($"primary:{rootLibrary.Id}",
            rootLibrary.Path, rootLibrary.RootIdentity, rootLibrary.RootVersion, new string('A',64), new string('B',64))]);
        reopened.MediaScanLogs.Add(new MediaScanLog { LibraryId = rootLibrary.Id, RunId = "coverage",
            RootIdentity = rootLibrary.RootIdentity, RootVersion = rootLibrary.RootVersion,
            Scope = "full", Coverage = "complete", RootCoverageJson = savedCoverage });
        var savedBinding = new OpenList.Media.Services.MediaRootOperationBinding(1, rootLibrary.Id, rootLibrary.Path,
            rootLibrary.RootIdentity, rootLibrary.RootVersion, new string('A',64), new string('B',64), null, null, null).Encode();
        reopened.Add(new MediaOperation { LibraryId = rootLibrary.Id, Kind = "rename", State = "preview", RootBindingJson = savedBinding });
        reopened.Add(new MediaOrganizeBatch { LibraryId = rootLibrary.Id, State = "preview", RootBindingJson = savedBinding });
        reopened.Add(new MediaDecision { UserId = 1, RequestId = "saved", Input = "{}", Result = "{}" });
        await reopened.SaveChangesAsync();
        var config = new DatabaseConfig { Type = pg == null ? "sqlite" : "postgres" };
        var backup = new FullBackupService(reopened, config, new BackupMaintenanceGate());
        using var archive = new MemoryStream();
        await backup.ExportAsync(archive, null);
        await reopened.Set<MediaDecision>().ExecuteDeleteAsync();
        await reopened.MediaLibraryRootDrafts.ExecuteDeleteAsync();
        await reopened.Set<MediaOperation>().ExecuteUpdateAsync(s => s.SetProperty(l => l.RootBindingJson, (string?)null));
        await reopened.Set<MediaOrganizeBatch>().ExecuteUpdateAsync(s => s.SetProperty(l => l.RootBindingJson, (string?)null));
        await reopened.MediaScanLogs.Where(l => l.RunId == "coverage").ExecuteUpdateAsync(s => s
            .SetProperty(l => l.RootCoverageJson, (string?)null));
        var replacementIdentity = Guid.NewGuid().ToString("N");
        await reopened.MediaLibraries.Where(l => l.Id == rootLibrary.Id).ExecuteUpdateAsync(s => s
            .SetProperty(l => l.RootIdentity, replacementIdentity).SetProperty(l => l.RootVersion, 9L));
        archive.Position = 0;
        var safety = Path.Combine(Path.GetTempPath(), schema);
        await backup.RestoreAsync(archive, null, safety);
        await using var restored = Open();
        var restoredWork = await restored.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.DirectoryPath == oldWorkPath);
        await Assert.That(restoredWork.Id).IsEqualTo(oldWorkId);
        await Assert.That(restoredWork.WorkOrigin).IsEqualTo(MediaWorkOrigin.Directory);
        await Assert.That(restoredWork.CandidateJson).IsNull();
        await Assert.That(await restored.MediaItems.IgnoreQueryFilters().CountAsync()).IsEqualTo(2);
        await Assert.That((await restored.Set<MediaDecision>().SingleAsync()).RequestId).IsEqualTo("saved");
        await Assert.That((await restored.MediaLibraryRootDrafts.SingleAsync()).LibraryId).IsEqualTo(rootLibrary.Id);
        var restoredReservation = await restored.MediaLibraryRootDrafts.SingleAsync();
        await Assert.That(restoredReservation.Path).IsEqualTo("/restore-test/additional");
        await Assert.That(restoredReservation.ReservationIdentity).IsEqualTo(reservationIdentity);
        await Assert.That(restoredReservation.ReservationVersion).IsEqualTo(3);
        await Assert.That(restoredReservation.ReservationRuntimeDigest).IsEqualTo(new string('B',64));
        var rootsAfterRestore = await OpenList.Media.Services.MediaActiveRootResolver.CaptureAsync(restored, default);
        await Assert.That(rootsAfterRestore.Resolve("/restore-test/additional/file.mp4")).IsNull();
        await Assert.That(rootsAfterRestore.IsOutsideAllRoots("/restore-test/additional/file.mp4")).IsFalse();
        var restoredRoot = (await restored.MediaLibraries.FindAsync(rootLibrary.Id))!;
        await Assert.That(restoredRoot.Path).IsEqualTo("/restore-test/primary");
        await Assert.That(restoredRoot.RootIdentity).IsEqualTo(rootLibrary.RootIdentity);
        await Assert.That(restoredRoot.RootVersion).IsEqualTo(7L);
        await Assert.That((await restored.MediaScanLogs.SingleAsync(l => l.RunId == "coverage")).RootCoverageJson).IsEqualTo(savedCoverage);
        await Assert.That((await restored.MediaScanLogs.SingleAsync(l => l.RunId == schema)).RootCoverageJson).IsNull();
        await Assert.That((await restored.Set<MediaOperation>().SingleAsync()).RootBindingJson).IsEqualTo(savedBinding);
        await Assert.That((await restored.Set<MediaOrganizeBatch>().SingleAsync()).RootBindingJson).IsEqualTo(savedBinding);
        await Assert.That((await restored.Set<MediaMaintenanceEvidence>().SingleAsync()).ItemId).IsEqualTo(item.Id);
        restored.Add(new MediaDecision { UserId = 1, RequestId = "after", Input = "{}", Result = "{}" });
        await restored.SaveChangesAsync();
        await Assert.That(await restored.Set<MediaDecision>().CountAsync()).IsEqualTo(2);
    }

    private const string SqliteMigrationsAssembly = "OpenList.Migrations.Sqlite";

    // ------------------------------------------------------------------
    // 全新库：仍走迁移，不该被接管逻辑插手
    // ------------------------------------------------------------------

    [Test]
    public async Task Fresh_Database_Ends_Up_With_Every_Migration_Applied()
    {
        var path = NewDbPath();
        await using var ctx = NewContext(path);

        await DbInitializer.InitializeAsync(ctx, new AppConfiguration());

        var known = ctx.Database.GetMigrations().ToList();
        // 迁移程序集必须真的被加载：否则下面「pending 为空」是平凡真（0 == 0）。
        await Assert.That(known.Count).IsGreaterThan(0);

        var applied = (await ctx.Database.GetAppliedMigrationsAsync()).ToList();
        await Assert.That(applied).IsEquivalentTo(known);
        await Assert.That(await ctx.Database.GetPendingMigrationsAsync()).IsEmpty();
    }

    // ------------------------------------------------------------------
    // 旧库：EnsureCreated 直建的库（无历史表）
    // ------------------------------------------------------------------

    [Test]
    public async Task Legacy_Database_Without_History_Is_Registered_As_Fully_Migrated()
    {
        var path = NewDbPath();
        await using (var seed = NewContext(path, withMigrations: false))
            await seed.Database.EnsureCreatedAsync();   // 早期版本：直建，没有 __EFMigrationsHistory

        await using var ctx = NewContext(path);
        await DbInitializer.InitializeAsync(ctx, new AppConfiguration());

        var known = ctx.Database.GetMigrations().ToList();
        var applied = (await ctx.Database.GetAppliedMigrationsAsync()).ToList();
        await Assert.That(applied).IsEquivalentTo(known);
        // 这才是目的：接管之后没有待应用迁移，下一个新迁移才会是 pending。
        await Assert.That(await ctx.Database.GetPendingMigrationsAsync()).IsEmpty();
    }

    /// <summary>
    /// 真实世界里的旧库往往<em>有</em>一张空的 <c>__EFMigrationsHistory</c>：
    /// EF 在应用迁移之前就把它建出来了，然后才在 <c>Init</c> 上撞表。
    /// 用「历史表是否存在」当判据会把这类库排除掉，所以判据必须是「有没有已应用的迁移」。
    /// </summary>
    [Test]
    public async Task Legacy_Database_With_An_Empty_History_Table_Is_Still_Adopted()
    {
        var path = NewDbPath();
        await using (var seed = NewContext(path, withMigrations: false))
        {
            await seed.Database.EnsureCreatedAsync();
            await seed.Database.ExecuteSqlRawAsync(
                """
                CREATE TABLE "__EFMigrationsHistory" (
                    "MigrationId" TEXT NOT NULL CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY,
                    "ProductVersion" TEXT NOT NULL
                );
                """);
        }

        await using var ctx = NewContext(path);
        await DbInitializer.InitializeAsync(ctx, new AppConfiguration());

        await Assert.That((await ctx.Database.GetAppliedMigrationsAsync()).ToList())
            .IsEquivalentTo(ctx.Database.GetMigrations().ToList());
    }

    // ------------------------------------------------------------------
    // 缺失的表按模型补出来（Go 时代库：媒体域整块不存在）
    // ------------------------------------------------------------------

    [Test]
    public async Task Legacy_Database_Gets_Tables_That_Only_Exist_In_The_Model()
    {
        var path = NewDbPath();
        await using (var seed = NewContext(path, withMigrations: false))
        {
            await seed.Database.EnsureCreatedAsync();
            // 回到「媒体域还不存在」的年代：把媒体表整套删掉。
            foreach (var table in await ListTablesAsync(seed, "x_media", "x_user_media_states"))
                await seed.Database.ExecuteSqlRawAsync($"DROP TABLE \"{table}\";");
        }

        await using var ctx = NewContext(path);
        await Assert.That(await TableExistsAsync(ctx, "x_media_items")).IsFalse();

        await DbInitializer.InitializeAsync(ctx, new AppConfiguration());

        // 结论只看数据库本身：表在不在。
        foreach (var table in new[] { "x_media_items", "x_media_libraries", "x_media_playlists", "x_media_watch_sessions" })
            await Assert.That(await TableExistsAsync(ctx, table)).IsTrue();
    }

    /// <summary>
    /// 接管只建表、不改表，所以既有数据必须原样保留 —— 建表顺序写错（先删后建）也能让上面
    /// 的「表都在」用例通过，但用户数据会没。
    /// </summary>
    [Test]
    public async Task Adoption_Keeps_Existing_Rows()
    {
        var path = NewDbPath();
        await using (var seed = NewContext(path, withMigrations: false))
        {
            await seed.Database.EnsureCreatedAsync();
            seed.Users.Add(new User { Username = "keeper", Password = "", PasswordHash = "" });
            await seed.SaveChangesAsync();
        }

        await using var ctx = NewContext(path);
        await DbInitializer.InitializeAsync(ctx, new AppConfiguration());

        await Assert.That(await ctx.Users.AnyAsync(u => u.Username == "keeper")).IsTrue();
    }

    /// <summary>
    /// 第二次启动不该再接管：<c>__EFMigrationsHistory.MigrationId</c> 是主键，
    /// 重复盖章会直接抛主键冲突（而不是静默多一行），所以这条也顺带守住了幂等实现。
    /// </summary>
    [Test]
    public async Task Adoption_Is_Idempotent_Across_Restarts()
    {
        var path = NewDbPath();
        await using (var seed = NewContext(path, withMigrations: false))
            await seed.Database.EnsureCreatedAsync();

        await using (var first = NewContext(path))
            await DbInitializer.InitializeAsync(first, new AppConfiguration());

        var known = 0;
        await using (var second = NewContext(path))
        {
            await DbInitializer.InitializeAsync(second, new AppConfiguration());
            var applied = (await second.Database.GetAppliedMigrationsAsync()).ToList();
            known = second.Database.GetMigrations().Count();
            await Assert.That(applied).HasCount().EqualTo(known);
        }
    }

    // ------------------------------------------------------------------
    // 工具
    // ------------------------------------------------------------------

    private static string NewDbPath() =>
        Path.Combine(Path.GetTempPath(), $"openlist-adopt-{Guid.NewGuid():N}.db");

    /// <summary>
    /// <paramref name="withMigrations"/> = false 用于<em>造假旧库</em>：不挂迁移程序集，
    /// <c>EnsureCreated</c> 就只按模型直建，正好复刻早期版本的行为。
    /// </summary>
    private static OpenListDbContext NewContext(string path, bool withMigrations = true)
    {
        var conn = new SqliteConnection($"Data Source={path}");
        conn.Open();
        var builder = new DbContextOptionsBuilder<OpenListDbContext>();
        if (withMigrations)
            builder.UseSqlite(conn, o => o.MigrationsAssembly(SqliteMigrationsAssembly));
        else
            builder.UseSqlite(conn);
        return new OpenListDbContext(builder.Options, new DatabaseConfig());
    }

    /// <summary>读出以指定前缀开头的表（外加显式列出的表名）。</summary>
    private static async Task<List<string>> ListTablesAsync(OpenListDbContext ctx, string prefix, params string[] exact)
    {
        var conn = ctx.Database.GetDbConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table';";
        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync();
        var names = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var name = reader.GetString(0);
            if (name.StartsWith(prefix, StringComparison.Ordinal) || exact.Contains(name))
                names.Add(name);
        }
        return names;
    }

    private static async Task<bool> TableExistsAsync(OpenListDbContext ctx, string table)
    {
        var conn = ctx.Database.GetDbConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=@t;";
        var p = cmd.CreateParameter();
        p.ParameterName = "@t";
        p.Value = table;
        cmd.Parameters.Add(p);
        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync();
        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync();
    }
}
