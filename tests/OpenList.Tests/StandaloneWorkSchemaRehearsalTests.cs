using System.Data.Common;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using OpenList.Core.Configuration;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Tests;

/// <summary>
/// TEST ONLY: replays the isolated shape-only provider DDL from the historic DIRECTORY snapshot to the now registered nullable provider
/// snapshot. It does not open a production database or a
/// server. The SQLite DB is a newly created synthetic temporary local file.
/// </summary>
[NotInParallel("WebIntegration")]
public sealed class StandaloneWorkSchemaRehearsalTests
{
    private const string Item = "OpenList.Media.Domain.MediaItem";
    private const string Table = "x_media_items";
    private const string Constraint = "CK_x_media_items_work_origin_path";
    private const string Rule = """("WorkOrigin" = 0 AND "DirectoryPath" IS NOT NULL) OR ("WorkOrigin" = 1 AND "DirectoryPath" IS NULL)""";
    private static readonly DateTimeOffset At = new(2027,1,1,0,0,0,TimeSpan.Zero);
    internal static readonly string[] PreservedTables = [
        "x_media_libraries", "x_media_files", "x_user_media_states", "x_user_media_file_states",
        "x_media_watch_sessions", "x_media_maintenance_evidence", "x_media_work_ownership",
        "x_media_library_item_links", "x_primary_metadata_policies", "x_work_metadata_revisions",
        "x_resource_graph_receipts"
    ];

    private static OpenListDbContext Sqlite(string file, string history = "__EFMigrationsHistory")
        => new(new DbContextOptionsBuilder<OpenListDbContext>().UseSqlite(
            new SqliteConnectionStringBuilder { DataSource = file, ForeignKeys = true }.ConnectionString,
            o => o.MigrationsAssembly("OpenList.Migrations.Sqlite").MigrationsHistoryTable(history)).Options,
            new DatabaseConfig { Type="sqlite" });

    private static OpenListDbContext PostgresDesignOnly()
        => new(new DbContextOptionsBuilder<OpenListDbContext>().UseNpgsql(
            // Provider SQL generation only: never open this connection.
            "Host=127.0.0.1;Port=1;Database=standalone_schema_design_only;Username=not_a_real_account;Timeout=1",
            o=>o.MigrationsAssembly("OpenList.Migrations.Postgres")).Options,
            new DatabaseConfig { Type="postgres" });

    private static (IReadOnlyList<MigrationOperation> Operations, IReadOnlyList<MigrationCommand> Commands)
        Generate(OpenListDbContext db)
    {
        var assembly=db.GetService<IMigrationsAssembly>();
        var prior=assembly.Migrations.Single(m=>m.Key.EndsWith("_DirectoryOnlyWorkOrigin",StringComparison.Ordinal));
        var oldSnapshot=assembly.CreateMigration(prior.Value,db.Database.ProviderName!).TargetModel;
        var shape=assembly.Migrations.Single(m=>m.Key.EndsWith("_StandaloneWorkPathShape",StringComparison.Ordinal));
        var shapeSnapshot=assembly.CreateMigration(shape.Value,db.Database.ProviderName!).TargetModel;
        var latestSnapshot=assembly.ModelSnapshot??throw new InvalidOperationException("provider snapshot missing");
        var initialize=db.GetService<IModelRuntimeInitializer>();
        var oldModel=initialize.Initialize(oldSnapshot,designTime:true);
        // Do not mix later additive reader/ledger/schema changes into the
        // exact historic directory→nullable path rehearsal.
        var target=initialize.Initialize(shapeSnapshot,designTime:true);
        var latest=initialize.Initialize(latestSnapshot.Model,designTime:true);
        var modelDiffer=db.GetService<IMigrationsModelDiffer>();
        var actual=db.GetService<IDesignTimeModel>().Model;
        var baseline=modelDiffer.GetDifferences(latest.GetRelationalModel(),actual.GetRelationalModel());
        if(baseline.Count!=0)throw new InvalidOperationException("exact current snapshot differs from runtime: "+string.Join(",",baseline.Select(o=>o.GetType().Name)));
        var ops=modelDiffer.GetDifferences(oldModel.GetRelationalModel(),target.GetRelationalModel());
        if(ops.Count!=3 || ops.OfType<DropCheckConstraintOperation>().SingleOrDefault() is not
            { Table:Table,Name:"CK_media_items_work_origin_directory_only" } ||
            ops.OfType<AlterColumnOperation>().SingleOrDefault() is not
            { Table:Table,Name:"DirectoryPath",IsNullable:true } ||
            ops.OfType<AddCheckConstraintOperation>().SingleOrDefault() is not {Table:Table,Name:Constraint})
            throw new InvalidOperationException("unexpected proposed diff: "+string.Join(",",ops.Select(x=>x.GetType().Name)));
        var commands=db.GetService<IMigrationsSqlGenerator>().Generate(ops,target);
        return (ops,commands);
    }

    [Test]
    public async Task Postgres_provider_generates_exact_proposed_transition_without_opening_a_connection()
    {
        await using var db=PostgresDesignOnly();
        var (ops,commands)=Generate(db);
        var sql=string.Join("\n",commands.Select(c=>c.CommandText));
        await Assert.That(ops.Count).IsEqualTo(3);
        Console.WriteLine("POSTGRES design SQL ONLY; no database opened.\n"+sql);
        Evidence("postgres-generated.sql",sql);
        await Assert.That(Regex.IsMatch(sql,"""ALTER TABLE (?:x_media_items|"x_media_items") ALTER COLUMN "DirectoryPath" DROP NOT NULL""")).IsTrue();
        await Assert.That(sql.Contains("DROP CONSTRAINT \"CK_media_items_work_origin_directory_only\"")).IsTrue();
        await Assert.That(sql.Contains(Constraint)).IsTrue();
        await Assert.That(sql.Contains("DROP TABLE",StringComparison.OrdinalIgnoreCase)).IsFalse();
        await Assert.That(db.Database.GetDbConnection().State).IsEqualTo(System.Data.ConnectionState.Closed);
        Evidence("postgres-ddl-result.txt","PASS exact three operations; design only, connection remained closed.\n");
        // A separate opt-in, dedicated-loopback-only rehearsal may run the actual
        // PostgreSQL commands. Without this exact environment the result above is
        // generated DDL only, never counted as live PostgreSQL validation.
        var dedicated=Environment.GetEnvironmentVariable("OPENLIST_STANDALONE_REHEARSAL_POSTGRES");
        if(!string.IsNullOrWhiteSpace(dedicated))await RehearsePostgres(dedicated);

    }

    [Test]
    public async Task Sqlite_real_old_schema_rebuild_preserves_old_ids_paths_indexes_and_dependent_history()
    {
        var path=Path.Combine(Path.GetTempPath(),"openlist-standalone-schema-"+Guid.NewGuid().ToString("N")+".db");
        if(File.Exists(path))throw new InvalidOperationException("unexpected existing fixture");
        try
        {
            await using var db=Sqlite(path);
            await db.GetService<IMigrator>().MigrateAsync(db.Database.GetMigrations().Single(m=>m.EndsWith("_DirectoryOnlyWorkOrigin",StringComparison.Ordinal)));
            var ids=await Seed(db);
            var connection=db.Database.GetDbConnection();
            await connection.OpenAsync();
            var oldColumns=(await Rows(connection,"PRAGMA table_info('x_media_items');")).Select(r=>r[1]).ToArray();
            var oldPath=(await Rows(connection,"PRAGMA table_info('x_media_items');")).Single(r=>r[1]=="DirectoryPath");
            await Assert.That(oldPath[3]).IsEqualTo("1");
            await Assert.That(oldColumns.Contains("WorkOrigin")).IsTrue();
            var oldSelect="SELECT "+string.Join(",",oldColumns.Select(Quote))+" FROM "+Quote(Table)+" ORDER BY \"Id\";";
            var oldRows=await Digest(connection,oldSelect);
            var oldIndex=await Indexes(connection);
            var oldEvidence=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(var table in PreservedTables)
                oldEvidence.Add(table,await Digest(connection,"SELECT * FROM "+Quote(table)+";",true));
            await Assert.That((await Rows(connection,"PRAGMA foreign_key_check;")).Count).IsEqualTo(0);

            // Rehearsal executes ONLY generated SQL on this private transient file. This
            // is not validation of a production migration's atomic recovery behavior.
            var (ops,commands)=Generate(db);
            var sql=string.Join("\n",commands.Select(c=>c.CommandText));
            await Assert.That(ops.Count).IsEqualTo(3);
            await Assert.That(sql.Contains("ef_temp_x_media_items")).IsTrue();
            await Assert.That(sql.Contains(Constraint)).IsTrue();
            foreach(var command in commands)await Execute(connection,command.CommandText);
            Console.WriteLine("SQLITE actual generated transition (synthetic DB only):\n"+sql);
            Evidence("sqlite-generated.sql",sql);

            var columns=await Rows(connection,"PRAGMA table_info('x_media_items');");
            await Assert.That(columns.Single(r=>r[1]=="DirectoryPath")[3]).IsEqualTo("0");
            await Assert.That(columns.Single(r=>r[1]=="WorkOrigin")[3]).IsEqualTo("1");
            await Assert.That(await Digest(connection,oldSelect)).IsEqualTo(oldRows);
            await Assert.That(await Indexes(connection)).IsEqualTo(oldIndex);
            foreach(var pair in oldEvidence)
                await Assert.That(await Digest(connection,"SELECT * FROM "+Quote(pair.Key)+";",true)).IsEqualTo(pair.Value);
            await Assert.That(await Scalar(connection,"SELECT COUNT(*) FROM x_media_items WHERE WorkOrigin=0 AND DirectoryPath IS NOT NULL;")).IsEqualTo(3L);
            await Assert.That(await Scalar(connection,"SELECT COUNT(*) FROM x_media_files WHERE ItemId="+ids.Fileless+";")).IsEqualTo(0L);
            await Assert.That(await Scalar(connection,"SELECT COUNT(*) FROM x_media_files WHERE ItemId="+ids.Missing+" AND Availability=2;")).IsEqualTo(1L);

            // Constraint-only rows, deliberately not actual service-created works and not
            // attached to any media, ownership or VFS path. Same title and library, NULL
            // path, distinct existing ItemId sequence; ordinary duplicate path still denied.
            var first=await Insert(connection,ids.Library,1,null,"standalone synthetic");
            var second=await Insert(connection,ids.Library,1,null,"standalone synthetic");
            await Assert.That(first>ids.Missing&&second>first).IsTrue();
            await MustReject(connection,ids.Library,0,null);
            await MustReject(connection,ids.Library,1,"/synthetic/rehearsal/forbidden-path");
            await MustReject(connection,ids.Library,2,null);
            await MustReject(connection,ids.Library,0,"/synthetic/rehearsal/regular");
            await Assert.That(await Scalar(connection,"SELECT COUNT(*) FROM x_media_items WHERE WorkOrigin=1 AND DirectoryPath IS NULL;")).IsEqualTo(2L);
            await Assert.That(await Scalar(connection,"SELECT COUNT(*) FROM x_media_files WHERE ItemId IN ("+first+","+second+");")).IsEqualTo(0L);
            await Assert.That(await Scalar(connection,"PRAGMA foreign_keys;")).IsEqualTo(1L);
            await Assert.That((await Rows(connection,"PRAGMA foreign_key_check;")).Count).IsEqualTo(0);
            await Assert.That((await Rows(connection,"PRAGMA integrity_check;")).Single().Single()).IsEqualTo("ok");
            var report="SQLITE PASS all old 3 directory rows, 11 dependent tables, index keys/uniqueness, legacy no-file and Missing files, two NULL identity schema-only rows, four rejected combinations, FK/integrity.\n";
            Evidence("sqlite-result.txt",report+"Old item digest: "+oldRows+"\nOld dependent digests:\n"+string.Join("\n",oldEvidence.Select(p=>p.Key+" "+p.Value))+"\nIndexes:\n"+oldIndex+"\n");
            Console.WriteLine(report);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if(File.Exists(path))File.Delete(path);
        }
    }

    [Test]
    public async Task Legacy_adopter_applies_registered_nullable_and_guards_after_stamping_historical_migrations()
    {
        var path=Path.Combine(Path.GetTempPath(),"openlist-standalone-adoption-"+Guid.NewGuid().ToString("N")+".db");
        if(File.Exists(path))throw new InvalidOperationException("unexpected existing fixture");
        try
        {
            // Exact existing runtime model and alternate historical migration history.
            await using(var legacy=Sqlite(path,"historical_migrations"))
            {
                await legacy.GetService<IMigrator>().MigrateAsync(legacy.Database.GetMigrations().Single(m=>m.EndsWith("_DirectoryOnlyWorkOrigin",StringComparison.Ordinal)));
                await Seed(legacy);
            }
            await using var db=Sqlite(path);
            await Assert.That(await LegacySchemaAdopter.TryAdoptAsync(db,false,null)).IsTrue();
            await Assert.That((await db.Database.GetPendingMigrationsAsync()).Count()).IsEqualTo(0);
            var connection=db.Database.GetDbConnection();
            if(connection.State!=System.Data.ConnectionState.Open)await connection.OpenAsync();
            var cols=await Rows(connection,"PRAGMA table_info('x_media_items');");
            await Assert.That(cols.Single(r=>r[1]=="DirectoryPath")[3]).IsEqualTo("0");
            await MediaWorkOriginSchema.EnsureStandaloneShapeAsync(db,false,adoptingLegacy:false,default);
            await Assert.That(cols.Single(r=>r[1]=="WorkOrigin")[3]).IsEqualTo("1");
            await Assert.That(await Scalar(connection,"SELECT COUNT(*) FROM x_media_items;")).IsEqualTo(3L);
            await Assert.That((await Rows(connection,"PRAGMA integrity_check;")).Single().Single()).IsEqualTo("ok");
            var report="LEGACY actual adoption stamps directory-only historical migrations, applies registered nullable/standalone integrity migrations; 3 directory records preserved.\n";
            Evidence("legacy-adoption-result.txt",report);Console.WriteLine(report);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if(File.Exists(path))File.Delete(path);
        }
    }

    internal static async Task<(long Library,long Fileless,long Missing)> Seed(OpenListDbContext db,bool explicitIds=true,bool preOriginSchema=false)
    {
        var library=new MediaLibrary {Name="Synthetic migration only",Path="/synthetic/rehearsal",AutoScan=false,Private=true,CreatedAt=At,UpdatedAt=At};
        db.Add(library);await db.SaveChangesAsync();
        var regular=new MediaItem {Id=explicitIds?41:0,LibraryId=library.Id,Title="Same old title",DirectoryPath="/synthetic/rehearsal/regular",Type=MediaLibraryType.Movie,Revision=3,CreatedAt=At,UpdatedAt=At};
        var fileless=new MediaItem {Id=explicitIds?57:0,LibraryId=library.Id,Title="Same old title",DirectoryPath="/synthetic/rehearsal/fileless",Type=MediaLibraryType.Movie,Revision=5,CreatedAt=At,UpdatedAt=At};
        var missing=new MediaItem {Id=explicitIds?63:0,LibraryId=library.Id,Title="Missing old title",DirectoryPath="/synthetic/rehearsal/missing",Type=MediaLibraryType.Movie,Revision=7,CreatedAt=At,UpdatedAt=At};
        if(preOriginSchema)
        {
            // The current runtime model includes WorkOrigin; old schema fixtures
            // must insert the old genuine directory rows without that column.
            foreach(var item in new[]{regular,fileless,missing})
            {
                if(!explicitIds)
                {
                    var conn=db.Database.GetDbConnection();
                    var opened=conn.State==System.Data.ConnectionState.Open;
                    if(!opened)await conn.OpenAsync();
                    try
                    {
                        await using var command=conn.CreateCommand();
                        command.CommandText="""
                            INSERT INTO "x_media_items" ("LibraryId","Type","Title","Revision","Status","DirectoryPath","CreatedAt","UpdatedAt","Provenance","Folded")
                            VALUES (@library,0,@title,@revision,0,@path,@at,@at,0,FALSE)
                            RETURNING "Id";
                            """;
                        foreach(var (name,value) in new (string,object)[]{("library",library.Id),("title",item.Title),("revision",item.Revision),("path",item.DirectoryPath),("at",At)})
                        {var param=command.CreateParameter();param.ParameterName=name;param.Value=value;command.Parameters.Add(param);}
                        item.Id=Convert.ToInt64(await command.ExecuteScalarAsync(),CultureInfo.InvariantCulture);
                    }
                    finally {if(!opened)await conn.CloseAsync();}
                }
                else
                {
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO "x_media_items" ("Id","LibraryId","Type","Title","Revision","Status","DirectoryPath","CreatedAt","UpdatedAt","Provenance","Folded")
                        VALUES ({item.Id},{item.LibraryId},{0},{item.Title},{item.Revision},{0},{item.DirectoryPath},{At},{At},{0},{false});
                        """);
                }
            }
        }
        else {db.AddRange(regular,fileless,missing);await db.SaveChangesAsync();}
        var file=new MediaFile {Id=explicitIds?71:0,ItemId=regular.Id,Path=regular.DirectoryPath+"/old.mp4",Size=17,DurationSeconds=120,Availability=MediaAvailability.Available,CreatedAt=At,Revision=2};
        var absent=new MediaFile {Id=explicitIds?79:0,ItemId=missing.Id,Path=missing.DirectoryPath+"/old-missing.mp4",Size=19,Availability=MediaAvailability.Missing,MissingSince=At,CreatedAt=At,Revision=4};
        db.AddRange(file,absent);await db.SaveChangesAsync();
        db.AddRange(new MediaWorkOwnership {ItemId=regular.Id,PrimaryLibraryId=library.Id,Revision=2},
            new MediaWorkOwnership {ItemId=fileless.Id,PrimaryLibraryId=library.Id,Revision=3});
        db.AddRange(new MediaLibraryItemLink {ItemId=regular.Id,LibraryId=library.Id,Revision=2},
            new MediaLibraryItemLink {ItemId=fileless.Id,LibraryId=library.Id,Revision=3});
        db.AddRange(new UserMediaState {UserId=9,ItemId=regular.Id,Favorite=true,ProgressSeconds=21,UpdatedAt=At},
            new UserMediaState {UserId=9,ItemId=fileless.Id,WatchLater=true,UpdatedAt=At});
        db.Add(new UserMediaFileState {UserId=9,ItemId=regular.Id,FileId=file.Id,PositionSeconds=21,DurationSeconds=120,UpdatedAt=At});
        db.Add(new MediaWatchSession {UserId=9,ItemId=regular.Id,FileId=file.Id,Token="synthetic-history",StartedAt=At,LastAt=At,EndedAt=At,WatchedSeconds=19,LastPositionSeconds=21});
        db.Add(new MediaMaintenanceEvidence {ItemId=regular.Id,Kind="synthetic-rehearsal",RecordedAt=At});
        db.Add(new PrimaryMetadataPolicy {LibraryId=library.Id,Mode="manual",SourcesJson="[\"tmdb\"]",Language="en",Revision=2});
        await db.SaveChangesAsync();
        db.Add(new WorkMetadataRevision {ItemId=regular.Id,LibraryId=library.Id,Revision=1,AuthorityRevision=2,PolicyRevision=2,Provider="tmdb",ExternalId="synthetic-id",MetadataJson="{\"Title\":\"Same old title\"}",CreatedAt=At});
        db.Add(new ResourceGraphReceipt {RequestId=Guid.Parse("37e6e078-e84f-4ce1-a269-324deaa64779"),ActorId=9,Fingerprint=new string('A',64),ResultJson="{\"fixture\":true}",RecordedAt=At});
        await db.SaveChangesAsync();db.ChangeTracker.Clear();
        return (library.Id,fileless.Id,missing.Id);
    }

    private static async Task RehearsePostgres(string dedicated)
    {
        var config=new NpgsqlConnectionStringBuilder(dedicated);
        // A new, explicitly named isolated QA DB. Never default to the general test
        // connection setting, PostgreSQL's usual 5432 port, or another database.
        if(config.Host!="127.0.0.1"||config.Port<49152||config.Port>65535||
            !Regex.IsMatch(config.Database??"","^standalone_qa_[a-z0-9_]+$")||
            !Regex.IsMatch(config.Username??"","^standalone_qa_[a-z0-9_]+$")||
            (!string.IsNullOrEmpty(config.SearchPath)&&config.SearchPath!="public"))
            throw new InvalidOperationException("isolated dedicated PostgreSQL rehearsal database required");
        await using var db=new OpenListDbContext(new DbContextOptionsBuilder<OpenListDbContext>()
            .UseNpgsql(config.ConnectionString,o=>o.MigrationsAssembly("OpenList.Migrations.Postgres")).Options,
            new DatabaseConfig{Type="postgres"});
        var connection=db.Database.GetDbConnection();
        await connection.OpenAsync();
        if(await Scalar(connection,"SELECT COUNT(*) FROM information_schema.tables WHERE table_schema='public';")!=0)
            throw new InvalidOperationException("PostgreSQL rehearsal must start with empty dedicated DB");
        var version=(await Rows(connection,"SHOW server_version;")).Single().Single();
        await db.GetService<IMigrator>().MigrateAsync(db.Database.GetMigrations().Single(m=>m.EndsWith("_DirectoryOnlyWorkOrigin",StringComparison.Ordinal)));
        var ids=await Seed(db,false);
        var oldColumns=(await Rows(connection,"SELECT column_name,is_nullable FROM information_schema.columns WHERE table_schema='public' AND table_name='x_media_items' ORDER BY ordinal_position;"));
        await Assert.That(oldColumns.Single(r=>r[0]=="DirectoryPath")[1]).IsEqualTo("NO");
        await Assert.That(oldColumns.Any(r=>r[0]=="WorkOrigin")).IsTrue();
        var oldSelect="SELECT "+string.Join(",",oldColumns.Select(r=>Quote(r[0])))+" FROM "+Quote(Table)+" ORDER BY \"Id\";";
        var oldRows=await Digest(connection,oldSelect);
        const string indexSql="SELECT indexname,indexdef FROM pg_indexes WHERE schemaname='public' AND tablename='x_media_items' ORDER BY indexname;";
        const string fkSql="SELECT conname,pg_get_constraintdef(oid),convalidated FROM pg_constraint WHERE contype='f' AND connamespace='public'::regnamespace ORDER BY conname;";
        var oldIndex=await Digest(connection,indexSql);
        var oldFk=await Digest(connection,fkSql);
        var oldEvidence=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var table in PreservedTables)
            oldEvidence.Add(table,await Digest(connection,"SELECT * FROM "+Quote(table)+";",true));
        var (ops,commands)=Generate(db);
        await Assert.That(ops.Count).IsEqualTo(3);
        await using(var transaction=await connection.BeginTransactionAsync())
        {
            foreach(var statement in commands)
            {
                if(statement.TransactionSuppressed)throw new InvalidOperationException("surprising PostgreSQL DDL transaction boundary");
                await using var command=connection.CreateCommand();
                command.Transaction=transaction;command.CommandText=statement.CommandText;
                await command.ExecuteNonQueryAsync();
            }
            await transaction.CommitAsync();
        }
        var columns=await Rows(connection,"SELECT column_name,is_nullable FROM information_schema.columns WHERE table_schema='public' AND table_name='x_media_items' ORDER BY ordinal_position;");
        await Assert.That(columns.Single(r=>r[0]=="DirectoryPath")[1]).IsEqualTo("YES");
        await Assert.That(columns.Single(r=>r[0]=="WorkOrigin")[1]).IsEqualTo("NO");
        await Assert.That(await Digest(connection,oldSelect)).IsEqualTo(oldRows);
        await Assert.That(await Digest(connection,indexSql)).IsEqualTo(oldIndex);
        await Assert.That(await Digest(connection,fkSql)).IsEqualTo(oldFk);
        foreach(var kv in oldEvidence)
            await Assert.That(await Digest(connection,"SELECT * FROM "+Quote(kv.Key)+";",true)).IsEqualTo(kv.Value);
        await Assert.That(await Scalar(connection,"SELECT COUNT(*) FROM x_media_items WHERE \"WorkOrigin\"=0 AND \"DirectoryPath\" IS NOT NULL;")).IsEqualTo(3L);
        await Assert.That(await Scalar(connection,"SELECT COUNT(*) FROM x_media_files WHERE \"ItemId\"="+ids.Fileless+";")).IsEqualTo(0L);
        await Assert.That(await Scalar(connection,"SELECT COUNT(*) FROM x_media_files WHERE \"ItemId\"="+ids.Missing+" AND \"Availability\"=2;")).IsEqualTo(1L);
        var first=await InsertPg(connection,ids.Library,1,null,"standalone synthetic");
        var second=await InsertPg(connection,ids.Library,1,null,"standalone synthetic");
        await Assert.That(first>ids.Missing&&second>first).IsTrue();
        await RejectPg(connection,ids.Library,0,null,"23514");
        await RejectPg(connection,ids.Library,1,"/synthetic/rehearsal/forbidden-path","23514");
        await RejectPg(connection,ids.Library,2,null,"23514");
        await RejectPg(connection,ids.Library,0,"/synthetic/rehearsal/regular","23505");
        await Assert.That(await Scalar(connection,"SELECT COUNT(*) FROM x_media_items WHERE \"WorkOrigin\"=1 AND \"DirectoryPath\" IS NULL;")).IsEqualTo(2L);
        await Assert.That(await Scalar(connection,"SELECT COUNT(*) FROM x_media_files WHERE \"ItemId\" IN ("+first+","+second+");")).IsEqualTo(0L);
        await Assert.That(await Scalar(connection,"SELECT COUNT(*) FROM pg_constraint WHERE contype='f' AND connamespace='public'::regnamespace AND NOT convalidated;")).IsEqualTo(0L);
        var report="POSTGRES actual isolated temporary DB "+version+" PASS all old 3 directory rows, 11 dependent tables, exact index and FK definitions, legacy fileless/Missing, two NULL schema-only rows, four invalid combos, validated FKs.\n";
        Evidence("postgres-real-result.txt",report+"Old item digest: "+oldRows+"\nOld index digest: "+oldIndex+"\nOld FKs digest: "+oldFk+"\nOld dependent digests:\n"+string.Join("\n",oldEvidence.Select(p=>p.Key+" "+p.Value))+"\n");
        Console.WriteLine(report);
    }
    private static async Task<long> InsertPg(DbConnection connection,long library,int origin,string? path,string title)
    {
        await using var cmd=connection.CreateCommand();
        cmd.CommandText="""
            INSERT INTO "x_media_items" ("LibraryId","Type","Title","Revision","Status","DirectoryPath","CreatedAt","UpdatedAt","WorkOrigin","Provenance","Folded")
            VALUES (@lib,0,@title,1,0,@path,@at,@at,@origin,0,FALSE)
            RETURNING "Id";
            """;
        foreach(var (name,value) in new (string,object?)[]{("lib",library),("title",title),("path",path),("at",At),("origin",origin)})
        {
            var p=cmd.CreateParameter();p.ParameterName=name;p.Value=value??DBNull.Value;
            if(name=="path")p.DbType=System.Data.DbType.String;
            cmd.Parameters.Add(p);
        }
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(),CultureInfo.InvariantCulture);
    }
    private static async Task RejectPg(DbConnection connection,long library,int origin,string? path,string expected)
    {
        try {await InsertPg(connection,library,origin,path,"invalid synthetic");}
        catch(PostgresException ex) when(ex.SqlState==expected){return;}
        throw new InvalidOperationException("PostgreSQL schema unexpectedly accepted invalid origin/path or duplicate old identity");
    }

    private static void Evidence(string name,string content)
    {
        var supplied=Environment.GetEnvironmentVariable("OPENLIST_STANDALONE_REHEARSAL_EVIDENCE_DIR");
        if(string.IsNullOrWhiteSpace(supplied))return;
        var directory=Path.GetFullPath(supplied);
        var temp=Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))+Path.DirectorySeparatorChar;
        if(!directory.StartsWith(temp,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)||
            !Path.GetFileName(directory).StartsWith("openlist-standalone-",StringComparison.Ordinal)||
            !Directory.Exists(directory)||Path.GetFileName(name)!=name)
            throw new InvalidOperationException("evidence requires an explicit private rehearsal directory under temp");
        var file=Path.Combine(directory,name);
        using var stream=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        using var writer=new StreamWriter(stream,new UTF8Encoding(false));
        writer.Write(content);
    }

    internal static string Quote(string name)=>"\""+name.Replace("\"","\"\"")+"\"";
    internal static async Task<List<string[]>> Rows(DbConnection connection,string sql)
    {
        await using var cmd=connection.CreateCommand();cmd.CommandText=sql;
        await using var reader=await cmd.ExecuteReaderAsync();
        var rows=new List<string[]>();
        while(await reader.ReadAsync())
        {
            var row=new string[reader.FieldCount];
            for(var i=0;i<reader.FieldCount;i++)
                row[i]=reader.IsDBNull(i)?"<NULL>":reader.GetValue(i) is byte[] bytes?Convert.ToBase64String(bytes):
                    Convert.ToString(reader.GetValue(i),CultureInfo.InvariantCulture) ?? "<NULL>";
            rows.Add(row);
        }
        return rows;
    }
    internal static async Task<string> Digest(DbConnection connection,string sql,bool sort=false)
    {
        var rows=await Rows(connection,sql);
        var serialized=rows.Select(r=>JsonSerializer.Serialize(r));
        if(sort)serialized=serialized.Order(StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",serialized))));
    }
    internal static async Task<string> Indexes(DbConnection connection)
    {
        var rows=await Rows(connection,"PRAGMA index_list('x_media_items');");
        var result=new List<string>();
        foreach(var row in rows.OrderBy(r=>r[1],StringComparer.Ordinal))
        {
            var columns=await Rows(connection,"PRAGMA index_info("+Quote(row[1])+");");
            result.Add(JsonSerializer.Serialize(new {Name=row[1],Unique=row[2],Origin=row[3],Partial=row[4],Columns=columns.Select(x=>x[2]).ToArray()}));
        }
        return string.Join("\n",result);
    }
    internal static async Task Execute(DbConnection connection,string sql)
    {
        await using var command=connection.CreateCommand();command.CommandText=sql;await command.ExecuteNonQueryAsync();
    }
    internal static async Task<long> Scalar(DbConnection connection,string sql)
    {
        await using var cmd=connection.CreateCommand();cmd.CommandText=sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(),CultureInfo.InvariantCulture);
    }
    private static async Task<long> Insert(DbConnection connection,long library,int origin,string? path,string title)
    {
        await using var cmd=connection.CreateCommand();
        cmd.CommandText="""
            INSERT INTO "x_media_items" ("LibraryId","Type","Title","Revision","Status","DirectoryPath","CreatedAt","UpdatedAt","WorkOrigin","Provenance","Folded")
            VALUES ($lib,0,$title,1,0,$path,$at,$at,$origin,0,0);
            """;
        foreach(var (name,value) in new (string,object?)[] {("$lib",library),("$title",title),("$path",path),("$at",At.ToString("O")),("$origin",origin)})
        {var p=cmd.CreateParameter();p.ParameterName=name;p.Value=value??DBNull.Value;cmd.Parameters.Add(p);}
        await cmd.ExecuteNonQueryAsync();
        return await Scalar(connection,"SELECT last_insert_rowid();");
    }
    private static async Task MustReject(DbConnection connection,long library,int origin,string? path)
    {
        try { await Insert(connection,library,origin,path,"invalid synthetic"); }
        catch(SqliteException ex) when(ex.SqliteErrorCode==19){return;}
        throw new InvalidOperationException("schema unexpectedly accepted invalid origin/path or duplicate old identity");
    }
}
