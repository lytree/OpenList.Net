using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using OpenList.Core.Configuration;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using static OpenList.Tests.StandaloneWorkSchemaRehearsalTests;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class StandaloneWorkOriginFoundationTests
{
    private const string BeforeSuffix="_MediaGraphConsumerAcl";
    private const string AddedSuffix="_DirectoryOnlyWorkOrigin";
    private static readonly DateTimeOffset At=new(2027,1,1,0,0,0,TimeSpan.Zero);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Actual_upgrade_or_legacy_adoption_preserves_all_ordinary_rows_and_disallows_standalone(bool legacy)
    {
        await WithFixture(async (open,pg) =>
        {
            var history=legacy?"old_origin_history":"__EFMigrationsHistory";
            var beforeIds=default((long Library,long Fileless,long Missing));
            string oldItems,oldIndexes,oldFks;
            string[] oldCols;
            Dictionary<string,string> historyDigests=new(StringComparer.Ordinal);
            await using(var before=open(history))
            {
                await MigrateBeforeOrigin(before);
                beforeIds=await Seed(before,explicitIds:!pg,preOriginSchema:true);
                var conn=before.Database.GetDbConnection();await conn.OpenAsync();
                oldCols=await Columns(conn,pg);
                await Assert.That(oldCols.Contains("WorkOrigin")).IsFalse();
                oldItems=await ItemDigest(conn,oldCols);
                oldIndexes=await IndexDigest(conn,pg);
                oldFks=await ForeignKeyDigest(conn,pg);
                foreach(var table in PreservedTables)
                    historyDigests.Add(table,await Digest(conn,"SELECT * FROM "+Quote(table)+";",true));
            }
            await using var db=open("__EFMigrationsHistory");
            if(legacy)await Assert.That(await LegacySchemaAdopter.TryAdoptAsync(db,pg,null)).IsTrue();
            else await db.Database.MigrateAsync();
            await DbInitializer.MigrateSchemaAsync(db,pg,default);
            await DbInitializer.MigrateSchemaAsync(db,pg,default);
            await Assert.That((await db.Database.GetPendingMigrationsAsync()).Count()).IsEqualTo(0);
            var applied=await db.Database.GetAppliedMigrationsAsync();
            await Assert.That(applied.Any(m=>m.EndsWith(AddedSuffix,StringComparison.Ordinal))).IsTrue();

            var connection=db.Database.GetDbConnection();await connection.OpenAsync();
            await Assert.That(await ItemDigest(connection,oldCols)).IsEqualTo(oldItems);
            await Assert.That(await IndexDigest(connection,pg)).IsEqualTo(oldIndexes);
            await Assert.That(await ForeignKeyDigest(connection,pg)).IsEqualTo(oldFks);
            foreach(var row in historyDigests)
                await Assert.That(await Digest(connection,"SELECT * FROM "+Quote(row.Key)+";",true)).IsEqualTo(row.Value);
            var items=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().OrderBy(i=>i.Id).ToListAsync();
            await Assert.That(items.Count).IsEqualTo(3);
            await Assert.That(items.All(i=>i.WorkOrigin==MediaWorkOrigin.Directory)).IsTrue();
            await Assert.That(items.Single(i=>i.Id==beforeIds.Fileless).DirectoryPath).IsEqualTo("/synthetic/rehearsal/fileless");
            await Assert.That(items.Single(i=>i.Id==beforeIds.Missing).DirectoryPath).IsEqualTo("/synthetic/rehearsal/missing");
            await Assert.That(await db.MediaFiles.CountAsync(f=>f.ItemId==beforeIds.Fileless)).IsEqualTo(0);
            await Assert.That(await db.MediaFiles.CountAsync(f=>f.ItemId==beforeIds.Missing&&f.Availability==MediaAvailability.Missing)).IsEqualTo(1);
            var oldDto=JsonSerializer.Serialize(items[0]);
            await Assert.That(oldDto.Contains("WorkOrigin",StringComparison.OrdinalIgnoreCase)).IsFalse();
            await Assert.That(oldDto.Contains("directory_path",StringComparison.Ordinal)).IsTrue();

            // Old writers omitting the new column still receive the only permitted
            // default origin. The sequence, old identities, and unique path survive.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "x_media_items" ("LibraryId","Type","Title","Revision","Status","DirectoryPath","CreatedAt","UpdatedAt","Provenance","Folded")
                VALUES ({beforeIds.Library},{0},{"ordinary later row"},{1},{0},{"/synthetic/rehearsal/later"},{At},{At},{0},{false});
                """);
            var later=await db.MediaItems.AsNoTracking().SingleAsync(i=>i.DirectoryPath=="/synthetic/rehearsal/later");
            await Assert.That(later.Id>items.Max(i=>i.Id)&&later.WorkOrigin==MediaWorkOrigin.Directory).IsTrue();
            await Reject(db,$"""UPDATE "x_media_items" SET "WorkOrigin"=1 WHERE "Id"={later.Id};""",pg,"23514");
            await Reject(db,$"""UPDATE "x_media_items" SET "WorkOrigin"=99 WHERE "Id"={later.Id};""",pg,"23514");
            await Reject(db,$"""UPDATE "x_media_items" SET "DirectoryPath"=NULL WHERE "Id"={later.Id};""",pg,"23514");
            await Reject(db,$"""UPDATE "x_media_items" SET "DirectoryPath"={"/synthetic/rehearsal/regular"} WHERE "Id"={later.Id};""",pg,"23505");
            await Assert.That(await db.MediaItems.IgnoreQueryFilters().CountAsync(i=>i.WorkOrigin!=MediaWorkOrigin.Directory)).IsEqualTo(0);
            await Assert.That(await db.MediaItems.CountAsync(i=>i.DirectoryPath=="/synthetic/rehearsal/later")).IsEqualTo(1);
            await AssertIntegrity(connection,pg);
            Evidence(pg,legacy?"adoption":"upgrade",
                $"PASS actual {(pg?"PostgreSQL":"SQLite")} {(legacy?"legacy adoption":"versioned migration")}, 3 old rows and 11 dependency tables exact column hashes, indexes/FKs preserved; old writer default/sequence, WorkOrigin 1/99 and NULL/duplicate directory refused.\n"+
                $"Old item digest: {oldItems}\nIndex digest: {oldIndexes}\nFK digest: {oldFks}\n"+string.Join("\n",historyDigests.Select(r=>r.Key+" "+r.Value)));
        });
    }

    [Test]
    [Arguments("stamped-missing")]
    [Arguments("legacy-partial")]
    [Arguments("legacy-wrong-check")]
    [Arguments("legacy-missing-index")]
    public async Task Partial_or_stamped_invalid_shape_is_refused_without_new_history_or_repair(string scenario)
    {
        await WithFixture(async (open,pg) =>
        {
            var stamped=scenario=="stamped-missing";
            var history=stamped?"__EFMigrationsHistory":"old_origin_history";
            await using(var before=open(history))
            {
                await MigrateBeforeOrigin(before);
                await Seed(before,explicitIds:!pg,preOriginSchema:true);
                if(stamped)
                {
                    var next=before.Database.GetMigrations().Single(m=>m.EndsWith(AddedSuffix,StringComparison.Ordinal));
                    await before.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO "__EFMigrationsHistory" ("MigrationId","ProductVersion") VALUES ({next},{"10.0.12"});
                        """);
                }
                else if(scenario=="legacy-partial")
                    await before.Database.ExecuteSqlRawAsync("""ALTER TABLE "x_media_items" ADD COLUMN "WorkOrigin" INTEGER NOT NULL DEFAULT 0;""");
                else if(scenario=="legacy-wrong-check")
                    await before.Database.ExecuteSqlRawAsync("""ALTER TABLE "x_media_items" ADD COLUMN "WorkOrigin" INTEGER NOT NULL DEFAULT 0 CONSTRAINT "CK_media_items_work_origin_directory_only" CHECK ("WorkOrigin" >= 0);""");
                else if(scenario=="legacy-missing-index")
                    await before.Database.ExecuteSqlRawAsync("""DROP INDEX "IX_x_media_items_LibraryId_DirectoryPath";""");
            }
            await using var db=open("__EFMigrationsHistory");
            var conn=db.Database.GetDbConnection();await conn.OpenAsync();
            var cols=await Columns(conn,pg);
            var digest=await ItemDigest(conn,cols);
            if(!stamped)
            {
                await ExpectGuardReject(()=>LegacySchemaAdopter.TryAdoptAsync(db,pg,null));
                await Assert.That((await db.Database.GetAppliedMigrationsAsync()).Count()).IsEqualTo(0);
            }
            // Simulates startup fallback after an unsuccessful migration/adoption.
            // The final guard must still deny instead of adding a missing field or
            // accepting a wrong named constraint as a sufficient history stamp.
            await ExpectGuardReject(()=>DbInitializer.MigrateSchemaAsync(db,pg,default));
            if(conn.State!=System.Data.ConnectionState.Open)await conn.OpenAsync();
            await Assert.That(await ItemDigest(conn,cols)).IsEqualTo(digest);
            await Assert.That((await Columns(conn,pg)).Contains("WorkOrigin")).IsEqualTo(scenario is "legacy-partial" or "legacy-wrong-check");
            if(!stamped)await Assert.That((await db.Database.GetAppliedMigrationsAsync()).Count()).IsEqualTo(0);
            await AssertIntegrity(conn,pg);
            Evidence(pg,scenario,"PASS "+scenario+": actual guard refused, original row hash preserved, no legacy stamp/repair; existing synthetic bad history not silently modified.\n");
        });
    }

    [Test]
    public async Task Exact_current_EnsureCreated_shape_is_adopted_without_duplicate_origin_column()
    {
        await WithFixture(async (open,pg) =>
        {
            await using(var seed=open("__EFMigrationsHistory"))
            {
                // Npgsql HasTables may see other isolated QA schemas in the
                // same disposable database. Direct model tables are equivalent
                // to EnsureCreated for this explicitly empty new schema.
                if(pg)await seed.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
                else await seed.Database.EnsureCreatedAsync();
                await Seed(seed,explicitIds:!pg);
            }
            await using var db=open("__EFMigrationsHistory");
            await Assert.That(await LegacySchemaAdopter.TryAdoptAsync(db,pg,null)).IsTrue();
            await DbInitializer.MigrateSchemaAsync(db,pg,default);
            await Assert.That((await db.Database.GetPendingMigrationsAsync()).Count()).IsEqualTo(0);
            await Assert.That(await db.MediaItems.IgnoreQueryFilters().CountAsync(i=>i.WorkOrigin==MediaWorkOrigin.Directory)).IsEqualTo(3);
            await Assert.That(await db.MediaItems.IgnoreQueryFilters().CountAsync(i=>i.WorkOrigin!=MediaWorkOrigin.Directory)).IsEqualTo(0);
            var conn=db.Database.GetDbConnection();await conn.OpenAsync();
            await Assert.That((await Columns(conn,pg)).Count(c=>c=="WorkOrigin")).IsEqualTo(1);
            await AssertIntegrity(conn,pg);
            Evidence(pg,"ensurecreated","PASS current model EnsureCreated and actual adoption of nullable shape/guards; all existing rows remain directory-origin; no duplicate column.\n");
        });
    }

    [Test]
    public async Task Additive_up_down_up_preserves_original_table_indexes_and_dependencies()
    {
        await WithFixture(async (open,pg) =>
        {
            await using var db=open("__EFMigrationsHistory");
            await MigrateBeforeOrigin(db);
            await Seed(db,explicitIds:!pg,preOriginSchema:true);
            var conn=db.Database.GetDbConnection();await conn.OpenAsync();
            var oldCols=await Columns(conn,pg);
            var originalItems=await ItemDigest(conn,oldCols);
            var originalIndexes=await IndexDigest(conn,pg);
            var originalFks=await ForeignKeyDigest(conn,pg);
            var original=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(var table in PreservedTables)original.Add(table,await Digest(conn,"SELECT * FROM "+Quote(table)+";",true));
            await db.Database.MigrateAsync();
            await Assert.That((await Columns(conn,pg)).Contains("WorkOrigin")).IsTrue();
            await MigrateBeforeOrigin(db);
            await Assert.That((await Columns(conn,pg)).Contains("WorkOrigin")).IsFalse();
            await Assert.That(await ItemDigest(conn,oldCols)).IsEqualTo(originalItems);
            await Assert.That(await IndexDigest(conn,pg)).IsEqualTo(originalIndexes);
            await Assert.That(await ForeignKeyDigest(conn,pg)).IsEqualTo(originalFks);
            foreach(var row in original)await Assert.That(await Digest(conn,"SELECT * FROM "+Quote(row.Key)+";",true)).IsEqualTo(row.Value);
            await db.Database.MigrateAsync();
            await DbInitializer.MigrateSchemaAsync(db,pg,default);
            if(conn.State!=System.Data.ConnectionState.Open)await conn.OpenAsync();
            await Assert.That(await ItemDigest(conn,oldCols)).IsEqualTo(originalItems);
            await Assert.That(await IndexDigest(conn,pg)).IsEqualTo(originalIndexes);
            await Assert.That(await ForeignKeyDigest(conn,pg)).IsEqualTo(originalFks);
            foreach(var row in original)await Assert.That(await Digest(conn,"SELECT * FROM "+Quote(row.Key)+";",true)).IsEqualTo(row.Value);
            await Assert.That(await db.MediaItems.IgnoreQueryFilters().CountAsync(i=>i.WorkOrigin==MediaWorkOrigin.Directory)).IsEqualTo(3);
            await AssertIntegrity(conn,pg);
            Evidence(pg,"up-down-up","PASS real additive versioned up/down/up, full original 3 rows, 11 dependencies, existing indexes and FKs retained through registered shape rebuild.\n");
        });
    }

    private static async Task ExpectGuardReject(Func<Task> action)
    {
        try {await action();}
        catch(InvalidOperationException ex) when((ex.Message.Contains("Directory-only media work origin schema is not proven",StringComparison.Ordinal)||ex.Message.Contains("Standalone work schema or no-file integrity guards are not proven",StringComparison.Ordinal))){return;}
        throw new InvalidOperationException("invalid origin/schema guard unexpectedly accepted");
    }
    private static async Task MigrateBeforeOrigin(OpenListDbContext db)
    {
        var previous=db.Database.GetMigrations().Single(m=>m.EndsWith(BeforeSuffix,StringComparison.Ordinal));
        await db.GetService<IMigrator>().MigrateAsync(previous);
    }
    private static async Task<string[]> Columns(DbConnection connection,bool pg)
        => (await Rows(connection,pg
            ? "SELECT column_name FROM information_schema.columns WHERE table_schema=current_schema() AND table_name='x_media_items' ORDER BY ordinal_position;"
            : "PRAGMA table_info('x_media_items');")).Select(r=>r[pg?0:1]).ToArray();
    private static Task<string> ItemDigest(DbConnection conn,string[] cols)
        => Digest(conn,"SELECT "+string.Join(",",cols.Select(Quote))+" FROM \"x_media_items\" ORDER BY \"Id\";");
    private static Task<string> IndexDigest(DbConnection conn,bool pg)=>pg
        ? Digest(conn,"SELECT indexname,indexdef FROM pg_indexes WHERE schemaname=current_schema() AND tablename='x_media_items' ORDER BY indexname;")
        : Indexes(conn);
    private static Task<string> ForeignKeyDigest(DbConnection conn,bool pg)
        => pg?Digest(conn,"SELECT conname,pg_get_constraintdef(oid),convalidated FROM pg_constraint WHERE contype='f' AND connamespace=current_schema()::regnamespace ORDER BY conname;")
        : Digest(conn,"PRAGMA foreign_key_list('x_media_maintenance_evidence');");
    private static async Task AssertIntegrity(DbConnection conn,bool pg)
    {
        if(pg)
            await Assert.That(await StandaloneWorkSchemaRehearsalTests.Scalar(conn,"SELECT COUNT(*) FROM pg_constraint WHERE contype='f' AND connamespace=current_schema()::regnamespace AND NOT convalidated;")).IsEqualTo(0L);
        else
        {
            await Assert.That((await Rows(conn,"PRAGMA foreign_key_check;")).Count).IsEqualTo(0);
            await Assert.That((await Rows(conn,"PRAGMA integrity_check;")).Single().Single()).IsEqualTo("ok");
        }
    }
    private static async Task Reject(OpenListDbContext db,FormattableString sql,bool pg,string pgCode)
    {
        try {await db.Database.ExecuteSqlInterpolatedAsync(sql);}
        catch(SqliteException e) when(!pg&&e.SqliteErrorCode==19){return;}
        catch(PostgresException e) when(pg&&e.SqlState==pgCode){return;}
        throw new InvalidOperationException("directory-only storage guard accepted invalid write");
    }

    // Only use the normal synthetic SQLite file or a fresh schema in an explicitly
    // isolated high-port QA PostgreSQL database. Never read general test variables,
    // production connection strings, or an existing application schema.
    internal static async Task WithFixture(Func<Func<string,OpenListDbContext>,bool,Task> action)
    {
        var raw=Environment.GetEnvironmentVariable("OPENLIST_STANDALONE_FOUNDATION_POSTGRES");
        if(string.IsNullOrWhiteSpace(raw))
        {
            var file=Path.Combine(Path.GetTempPath(),"openlist-origin-foundation-"+Guid.NewGuid().ToString("N")+".db");
            if(File.Exists(file))throw new InvalidOperationException("unexpected existing fixture");
            try
            {
                OpenListDbContext Open(string history)=>new(new DbContextOptionsBuilder<OpenListDbContext>()
                    .UseSqlite(new SqliteConnectionStringBuilder{DataSource=file,ForeignKeys=true}.ConnectionString,
                        o=>o.MigrationsAssembly("OpenList.Migrations.Sqlite").MigrationsHistoryTable(history)).Options,new DatabaseConfig{Type="sqlite"});
                await action(Open,false);
            }
            finally {SqliteConnection.ClearAllPools();if(File.Exists(file))File.Delete(file);}
            return;
        }
        var config=new NpgsqlConnectionStringBuilder(raw);
        if(config.Host!="127.0.0.1"||config.Port<49152||config.Port>65535||
            !Regex.IsMatch(config.Database??"","^standalone_qa_[a-z0-9_]+$")||
            !Regex.IsMatch(config.Username??"","^standalone_qa_[a-z0-9_]+$")||
            (!string.IsNullOrEmpty(config.SearchPath)&&config.SearchPath!="public"))
            throw new InvalidOperationException("new dedicated PostgreSQL QA database required");
        var schema="origin_"+Guid.NewGuid().ToString("N");
        await using(var connection=new NpgsqlConnection(config.ConnectionString))
        {
            await connection.OpenAsync();
            if(await StandaloneWorkSchemaRehearsalTests.Scalar(connection,"SELECT COUNT(*) FROM information_schema.tables WHERE table_schema='public';")!=0)
                throw new InvalidOperationException("dedicated QA public schema must be empty");
            await Execute(connection,"CREATE SCHEMA "+schema+";");
        }
        config.SearchPath=schema;
        OpenListDbContext OpenPg(string history)=>new(new DbContextOptionsBuilder<OpenListDbContext>()
            .UseNpgsql(config.ConnectionString,o=>o.MigrationsAssembly("OpenList.Migrations.Postgres").MigrationsHistoryTable(history)).Options,
            new DatabaseConfig{Type="postgres"});
        // The entire server/DB is disposable and stopped by the rehearsal
        // launcher; don't drop arbitrary schemas from inside tests.
        await action(OpenPg,true);
    }
    private static void Evidence(bool pg,string name,string text)
    {
        var raw=Environment.GetEnvironmentVariable("OPENLIST_STANDALONE_FOUNDATION_EVIDENCE_DIR");
        if(string.IsNullOrWhiteSpace(raw)){Console.WriteLine(text);return;}
        var path=Path.GetFullPath(raw);
        var temp=Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))+Path.DirectorySeparatorChar;
        if(!path.StartsWith(temp,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)||
            !Path.GetFileName(path).StartsWith("openlist-origin-foundation-",StringComparison.Ordinal)||!Directory.Exists(path))
            throw new InvalidOperationException("evidence requires new dedicated temp directory");
        var file=Path.Combine(path,(pg?"pg-":"sqlite-")+name+".txt");
        using var stream=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        using var writer=new StreamWriter(stream);
        writer.WriteLine(text);
        Console.WriteLine(text);
    }
}
