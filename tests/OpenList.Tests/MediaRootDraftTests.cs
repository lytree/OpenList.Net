using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Configuration;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public class MediaRootDraftTests
{
    [Test]
    public async Task Root_Path_Is_Ordinal_And_Boundary_Safe()
    {
        await Assert.That(MediaRootPath.TryNormalize("/媒体//电影/", out var path)).IsTrue();
        await Assert.That(path).IsEqualTo("/媒体/电影");
        foreach (var invalid in new[] { "relative", "/a/../b", "/a/./b", "/a\\b", "/a/ b", "/a/%2e%2e/b", "/a\0b" })
            await Assert.That(MediaRootPath.TryNormalize(invalid, out _)).IsFalse();
        await Assert.That(MediaRootPath.Overlaps("/media/A", "/media/a")).IsFalse();
        await Assert.That(MediaRootPath.Overlaps("/media/a", "/media/ab")).IsFalse();
        await Assert.That(MediaRootPath.Overlaps("/media/a", "/media/a/b")).IsTrue();
        await Assert.That(MediaRootPath.ResolveDeepest(new[] { "/", "/media", "/media/a" }, s => s, "/media/a/b")).IsEqualTo("/media/a");
        await Assert.That(MediaRootPath.ResolveDeepest(new[] { "/media/a", "/media/a" }, s => s, "/media/a/b")).IsNull();
    }

    [Test]
    public async Task Draft_Preview_Confirm_Conflict_Replay_And_Removal_Are_Inactive()
    {
        await using var factory = new TestWebAppFactory();
        using var admin = factory.CreateClient();
        await factory.SeedStorageAsync();
        var password = Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("rootDraftTester", password);

        async Task<JsonElement> Api(string route, object? body = null, int code = 200)
        {
            using var res = body == null ? await admin.GetAsync("/api/" + route) : await admin.PostAsJsonAsync("/api/" + route, body);
            res.EnsureSuccessStatusCode();
            var json = await res.Content.ReadFromJsonAsync<JsonElement>();
            await Assert.That(json.GetProperty("code").GetInt32()).IsEqualTo(code);
            return json.TryGetProperty("data", out var data) ? data : default;
        }
        var login = await Api("auth/login", new { username = "rootDraftTester", password });
        admin.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", login.GetProperty("token").GetString());
        var first = await Api("media/manage/library/libraries", new { name = "First", path = "/test/first", type = 2, auto_scan = false, @private = true });
        var second = await Api("media/manage/library/libraries", new { name = "Second", path = "/test/second", type = 2, auto_scan = false });
        long id = first.GetProperty("id").GetInt64(), other = second.GetProperty("id").GetInt64();
        var root = $"media/manage/library/libraries/{id}/roots";
        var otherRoot = $"media/manage/library/libraries/{other}/roots";
        var before = await Api(root);
        await Assert.That(before.GetProperty("drafts").GetArrayLength()).IsEqualTo(0);
        await Assert.That(before.GetProperty("primary").GetProperty("path").GetString()).IsEqualTo("/test/first");
        await Assert.That(before.GetProperty("canActivate").GetBoolean()).IsFalse();
        var primary = before.GetProperty("primary");
        var identity = primary.GetProperty("identity").GetString();
        await Assert.That(MediaRootPath.HasValidIdentity(identity, primary.GetProperty("version").GetInt64())).IsTrue();
        await Assert.That(first.TryGetProperty("rootIdentity", out _)).IsFalse(); // management-only
        await Assert.That(primary.GetProperty("version").GetInt64()).IsEqualTo(1);
        var oldVersion = await Api(root + "/preview", new { paths = new[] { "/test/versioned" } });
        await Api($"media/manage/library/libraries/{id}/update", new { name = "Renamed" });
        await Assert.That((await Api(root)).GetProperty("primary").GetProperty("version").GetInt64()).IsEqualTo(1);
        await Api($"media/manage/library/libraries/{id}/update", new { include_regexes = ".*" });
        var changedRoot = (await Api(root)).GetProperty("primary");
        await Assert.That(changedRoot.GetProperty("identity").GetString()).IsEqualTo(identity);
        await Assert.That(changedRoot.GetProperty("version").GetInt64()).IsEqualTo(2);
        await Api(root + "/confirm", new { previewId = oldVersion.GetProperty("previewId").GetString(), requestId = Guid.NewGuid().ToString("N") }, 409);
        await Api(root + "/preview", new { paths = new[] { "/test/first/child" } }, 409);
        await Api(root + "/preview", new { paths = new[] { "/test/second" } }, 409);
        await Api(root + "/preview", new { paths = new[] { "/test/new", "/test/new/nested" } }, 400);
        await Api(root + "/preview", new { paths = new[] { "/test/../escape" } }, 400);
        var preview = await Api(root + "/preview", new { paths = new[] { "/test//new/" } });
        await Assert.That(preview.GetProperty("add")[0].GetString()).IsEqualTo("/test/new");
        await Assert.That((await Api(root)).GetProperty("drafts").GetArrayLength()).IsEqualTo(0);
        var stale = await Api(root + "/preview", new { paths = new[] { "/test/stale" } });
        var confirmation = new { previewId = preview.GetProperty("previewId").GetString(), requestId = Guid.NewGuid().ToString("N") };
        var staged = await Api(root + "/confirm", confirmation);
        await Assert.That(staged.GetProperty("drafts")[0].GetProperty("active").GetBoolean()).IsFalse();
        var draftId = staged.GetProperty("drafts")[0].GetProperty("id").GetInt64();
        await Assert.That((await Api(root + "/confirm", confirmation)).GetProperty("drafts")[0].GetProperty("id").GetInt64()).IsEqualTo(draftId);
        await Api(root + "/confirm", new { previewId = stale.GetProperty("previewId").GetString(), requestId = Guid.NewGuid().ToString("N") }, 409);
        await Api(otherRoot + "/preview", new { paths = new[] { "/test/new/child" } }, 409);
        var retain = await Api(root + "/preview", new { paths = new[] { "/test/new", "/test/extra" } });
        var enlarged = await Api(root + "/confirm", new { previewId = retain.GetProperty("previewId").GetString(), requestId = Guid.NewGuid().ToString("N") });
        await Assert.That(enlarged.GetProperty("drafts")[0].GetProperty("id").GetInt64()).IsEqualTo(draftId);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.MediaLibraries.CountAsync()).IsEqualTo(2);
            await Assert.That((await db.MediaLibraries.FindAsync(id))!.Path).IsEqualTo("/test/first");
            await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(0);
            await Assert.That(await db.MediaScanLogs.CountAsync()).IsEqualTo(0);
            await Assert.That(await db.MediaLibraryRootDrafts.CountAsync()).IsEqualTo(2);
        }
        // A normal library created after staging is still authoritative. Stale draft is reported,
        // never activated and never used to select or transfer files.
        await Api("media/manage/library/libraries", new { name = "Third", path = "/test/new", type = 2, auto_scan = false });
        await Assert.That((await Api(root)).GetProperty("drafts")[0].GetProperty("conflict").GetBoolean()).IsTrue();
        var clear = await Api(root + "/preview", new { paths = Array.Empty<string>() });
        await Api(root + "/confirm", new { previewId = clear.GetProperty("previewId").GetString(), requestId = Guid.NewGuid().ToString("N") });
        await Assert.That((await Api(root)).GetProperty("drafts").GetArrayLength()).IsEqualTo(0);
        using var guest = factory.CreateClient();
        using var denied = await guest.GetAsync("/api/" + root);
        await Assert.That((int)denied.StatusCode).IsEqualTo(401);
        using var deniedWrite = await guest.PostAsJsonAsync("/api/" + root + "/preview", new { paths = Array.Empty<string>() });
        await Assert.That((int)deniedWrite.StatusCode).IsEqualTo(401);
    }

    [Test]
    public async Task Migration_And_Rollback_Keep_Primary_Root_And_Include_Drafts_In_Backups()
    {
        var sqlite = Path.Combine(Path.GetTempPath(), $"root-draft-{Guid.NewGuid():N}.sqlite");
        var pg = Environment.GetEnvironmentVariable("OPENLIST_TEST_EMPTY_POSTGRES");
        var schema = "rootdraft_" + Guid.NewGuid().ToString("N");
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
            return new OpenListDbContext(builder.Options, new DatabaseConfig { Type = pg == null ? "sqlite" : "postgres" });
        }
        long id;
        string previous;
        string firstIdentity;
        await using (var db = Open())
        {
            previous = db.Database.GetMigrations().Last(m => m.EndsWith("_AddMediaLibraryScrapeRules", StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(previous);
            // The new model intentionally has fields absent from the older schema.
            // Seed via the actual legacy columns rather than using a newer tracked entity.
            var now = DateTimeOffset.UtcNow;
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "x_media_libraries" ("Name","Path","Type","AutoScan","Private","CreatedBy","CreatedAt","UpdatedAt")
                VALUES ({"Legacy root"},{"/synthetic/primary"},{2},{false},{true},{0L},{now},{now});
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "x_media_libraries" ("Name","Path","Type","AutoScan","Private","CreatedBy","CreatedAt","UpdatedAt")
                VALUES ({"Another legacy root"},{"/synthetic/other"},{2},{false},{false},{0L},{now},{now});
                """);
            id = await db.Database.SqlQueryRaw<long>("SELECT \"Id\" AS \"Value\" FROM \"x_media_libraries\" WHERE \"Path\" = '/synthetic/primary'").SingleAsync();
        }
        await using (var db = Open())
        {
            await db.Database.MigrateAsync();
            var roots = await db.MediaLibraries.AsNoTracking().OrderBy(l => l.Id).ToListAsync();
            var primary = roots.Single(l => l.Id == id);
            firstIdentity = primary.RootIdentity;
            await Assert.That(primary.Path).IsEqualTo("/synthetic/primary");
            await Assert.That(roots.All(l => MediaRootPath.HasValidIdentity(l.RootIdentity, l.RootVersion))).IsTrue();
            await Assert.That(roots.Select(l => l.RootIdentity).Distinct().Count()).IsEqualTo(2);
            await Assert.That(await db.MediaLibraryRootDrafts.CountAsync()).IsEqualTo(0);
            db.MediaLibraryRootDrafts.Add(new() { LibraryId = id, Path = "/synthetic/additional", CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            var tables = BackupSchema.OrderForRestore(BackupSchema.Included(db)).Select(t => t.Name).ToList();
            await Assert.That(tables.IndexOf("x_media_library_root_drafts") > tables.IndexOf("x_media_libraries")).IsTrue();
            var proof = OpenList.Media.Services.MediaRootCoverageProof.Encode([new($"primary:{id}", primary.Path,
                primary.RootIdentity, primary.RootVersion, new string('A',64), new string('B',64))]);
            db.MediaScanLogs.Add(new MediaScanLog { LibraryId = id, RunId = "root-coverage-migration",
                RootIdentity = primary.RootIdentity, RootVersion = primary.RootVersion, Scope = "full",
                Coverage = "complete", RootCoverageJson = proof });
            var binding = new OpenList.Media.Services.MediaRootOperationBinding(1, id, primary.Path, primary.RootIdentity,
                primary.RootVersion, new string('A',64), new string('B',64), null, null, null).Encode();
            db.Add(new MediaOperation { LibraryId = id, Kind = "rename", State = "preview", RootBindingJson = binding });
            db.Add(new MediaOrganizeBatch { LibraryId = id, State = "preview", RootBindingJson = binding });
            await db.SaveChangesAsync();
        }
        await using (var db = Open())
        {
            await Assert.That((await db.MediaLibraryRootDrafts.SingleAsync()).LibraryId).IsEqualTo(id);
            await Assert.That((await db.MediaScanLogs.SingleAsync(l => l.RunId == "root-coverage-migration")).RootCoverageJson).IsNotNull();
            await Assert.That((await db.Set<MediaOperation>().AsNoTracking().SingleAsync()).RootBindingJson).IsNotNull();
            await Assert.That((await db.Set<MediaOrganizeBatch>().AsNoTracking().SingleAsync()).RootBindingJson).IsNotNull();
            var beforeBinding = db.Database.GetMigrations().Last(m => m.EndsWith("_RootCoverageProof", StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(beforeBinding);
            await db.Database.MigrateAsync();
            var legacyOperation = await db.Set<MediaOperation>().AsNoTracking().SingleAsync();
            var legacyBatch = await db.Set<MediaOrganizeBatch>().AsNoTracking().SingleAsync();
            await Assert.That(legacyOperation.State).IsEqualTo("preview");
            await Assert.That(legacyOperation.RootBindingJson).IsNull();
            await Assert.That(legacyBatch.State).IsEqualTo("preview");
            await Assert.That(legacyBatch.RootBindingJson).IsNull();
            var beforeProof = db.Database.GetMigrations().Last(m => m.EndsWith("_PrimaryRootIdentityVersion", StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(beforeProof);
            await db.Database.MigrateAsync();
            var legacyLog = await db.MediaScanLogs.AsNoTracking().SingleAsync(l => l.RunId == "root-coverage-migration");
            await Assert.That(legacyLog.RootIdentity).IsEqualTo(firstIdentity);
            await Assert.That(legacyLog.RootCoverageJson).IsNull();
            await db.GetService<IMigrator>().MigrateAsync(previous);
            var legacyPrivate = await db.Database.SqlQueryRaw<bool>("SELECT \"Private\" AS \"Value\" FROM \"x_media_libraries\" WHERE \"Path\" = '/synthetic/primary'").SingleAsync();
            await Assert.That(legacyPrivate).IsTrue();
            await db.Database.MigrateAsync();
            await Assert.That(await db.MediaLibraryRootDrafts.CountAsync()).IsEqualTo(0);
            var newRoot = await db.MediaLibraries.AsNoTracking().SingleAsync(l => l.Id == id);
            await Assert.That(newRoot.Path).IsEqualTo("/synthetic/primary");
            await Assert.That(MediaRootPath.HasValidIdentity(newRoot.RootIdentity, newRoot.RootVersion)).IsTrue();
            await Assert.That(newRoot.RootIdentity).IsNotEqualTo(firstIdentity); // rollback removed the identity; no silent reuse
        }
        if (pg == null) File.Delete(sqlite);
        else
        {
            await using var connection = new Npgsql.NpgsqlConnection(pg);
            await connection.OpenAsync();
            await using var drop = new Npgsql.NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
