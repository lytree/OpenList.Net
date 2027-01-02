using System.Data;
using System.Data.Common;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OpenList.Core.Configuration;
using OpenList.Core.Models;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using static OpenList.Tests.StandaloneWorkOriginFoundationTests;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class StandaloneProviderConfigEpochTests
{
    private const string Previous="_StandalonePosterEvidence";
    private const string Epoch="_StandaloneProviderConfigEpoch";
    private static string Migration(OpenListDbContext db,string suffix)=>db.Database.GetMigrations().Single(m=>m.EndsWith(suffix,StringComparison.Ordinal));
    private static BackupMaintenanceGate Gate()=>new();
    private static Task<StandaloneProviderConfigEpoch?> Capture(OpenListDbContext db,BackupMaintenanceGate gate)=>StandaloneProviderConfigEpochReader.CaptureAsync(db,gate);
    private static async Task<StandaloneProviderConfigEpoch> Required(OpenListDbContext db,BackupMaintenanceGate gate)=>
        await Capture(db,gate)??throw new InvalidOperationException("Expected nonsecret fixture epoch");
    private static SettingItem Setting(string key,string value)=>new(){Key=key,Value=value,Group=1,Flag=SettingFlag.Public,Type=SettingValueType.String};
    private static AppConfiguration Config(bool pg)=>new(){Database=new(){Type=pg?"postgres":"sqlite"}};
    private static async Task<string> SiteTitle(OpenListDbContext db)=>await db.Settings.AsNoTracking().Where(x=>x.Key=="site_title").Select(x=>x.Value).SingleAsync();

    [Test]
    public async Task Real_migration_and_settingService_direct_sql_other_connection_rollback_and_noop_are_versioned()
    {
        await WithFixture(async(open,pg)=>
        {
            await using var db=open("__EFMigrationsHistory");var gate=Gate();
            await db.GetService<IMigrator>().MigrateAsync(Migration(db,Previous));
            db.Settings.Add(Setting("site_title","fixture-old"));await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            await Assert.That(await Capture(db,gate)).IsNull();
            await db.Database.MigrateAsync();await Assert.That(db.Database.HasPendingModelChanges()).IsFalse();
            var start=await Required(db,gate);await Assert.That(start.Revision).IsEqualTo(1L);
            await Assert.That(await SiteTitle(db)).IsEqualTo("fixture-old");
            var service=new SettingService(db,Config(pg));
            await service.SaveAsync([Setting("site_title","fixture-updated")]);var saved=await Required(db,gate);
            await Assert.That(saved.StoreGeneration==start.StoreGeneration&&saved.Revision==start.Revision+1&&saved.RestoreGeneration==start.RestoreGeneration).IsTrue();
            db.ChangeTracker.Clear();await service.SaveAsync([Setting("site_title","fixture-updated")]);
            await Assert.That(await Required(db,gate)).IsEqualTo(saved); // EF emitted no UPDATE
            await service.DefaultAsync("1");db.ChangeTracker.Clear();var reset=await Required(db,gate);
            await Assert.That(reset.Revision==saved.Revision+1&&await SiteTitle(db)=="OpenList").IsTrue();
            await service.SaveAsync([Setting("p2c_fixture_extra","fixture")]);var inserted=await Required(db,gate);
            await Assert.That(inserted.Revision).IsEqualTo(reset.Revision+1);
            await service.DeleteAsync("p2c_fixture_extra");var deleted=await Required(db,gate);
            await Assert.That(deleted.Revision).IsEqualTo(inserted.Revision+1);
            await using(var other=open("__EFMigrationsHistory"))
            {
                // Direct SQL has no ISettingService hook. Real no-op UPDATE still advances.
                await other.Database.ExecuteSqlRawAsync("""UPDATE "x_settings" SET "Value"="Value" WHERE "Key"='site_title';""");
                var noOp=await Required(other,gate);await Assert.That(noOp.Revision).IsEqualTo(deleted.Revision+1);
                await Assert.That(await Required(db,gate)).IsEqualTo(noOp);
                await using(var tx=await other.Database.BeginTransactionAsync())
                {
                    await other.Database.ExecuteSqlRawAsync("""UPDATE "x_settings" SET "Value"='fixture-rollback' WHERE "Key"='site_title';""");
                    await Assert.That((await Required(other,gate)).Revision).IsEqualTo(noOp.Revision+1);
                    await tx.RollbackAsync();
                }
                await Assert.That(await Required(db,gate)).IsEqualTo(noOp);await Assert.That(await SiteTitle(db)).IsEqualTo("OpenList");
                await other.Database.ExecuteSqlRawAsync("""INSERT INTO "x_settings" ("Key","Value","Help","Type","Flag","Options","Group") SELECT 'p2c_raw_fixture',"Value","Help","Type","Flag","Options","Group" FROM "x_settings" WHERE "Key"='site_title';""");
                var rawInsert=await Required(db,gate);await Assert.That(rawInsert.Revision).IsEqualTo(noOp.Revision+1);
                await other.Database.ExecuteSqlRawAsync("""DELETE FROM "x_settings" WHERE "Key"='p2c_raw_fixture';""");
                var rawDelete=await Required(db,gate);await Assert.That(rawDelete.Revision).IsEqualTo(rawInsert.Revision+1);
                if(pg){await other.Database.ExecuteSqlRawAsync("""TRUNCATE TABLE "x_settings";""");await Assert.That((await Required(db,gate)).Revision).IsEqualTo(rawDelete.Revision+1);}
            }
            var beforeDown=await Required(db,gate);await db.GetService<IMigrator>().MigrateAsync(Migration(db,Previous));
            await Assert.That(await Capture(db,gate)).IsNull();
            await db.GetService<IMigrator>().MigrateAsync(Migration(db,Epoch));var up=await Required(db,gate);
            await Assert.That(up.StoreGeneration!=beforeDown.StoreGeneration&&up.Revision==1&&up.RestoreGeneration==beforeDown.RestoreGeneration).IsTrue();
            await Assert.That(await db.Settings.CountAsync()).IsEqualTo(pg?0:1);
        });
    }

    [Test]
    public async Task Missing_guard_and_saturated_epoch_fail_closed_without_secret_projection()
    {
        await WithFixture(async(open,pg)=>
        {
            await using var db=open("__EFMigrationsHistory");var gate=Gate();await db.Database.MigrateAsync();
            db.Settings.Add(Setting("site_title","fixture-only"));await db.SaveChangesAsync();db.ChangeTracker.Clear();
            var before=await Required(db,gate);await Assert.That(db.Database.GetDbConnection().State).IsEqualTo(ConnectionState.Closed);
            await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "x_standalone_provider_config_epoch" SET "Revision"={StandaloneProviderConfigEpochReader.LastRevision-1} WHERE "Id"=1;""");
            await Assert.That((await Required(db,gate)).Revision).IsEqualTo(StandaloneProviderConfigEpochReader.LastRevision-1);
            await db.Database.ExecuteSqlRawAsync("""UPDATE "x_settings" SET "Value"="Value" WHERE "Key"='site_title';""");
            await Assert.That(await Capture(db,gate)).IsNull();
            bool refused=false;
            try{await db.Database.ExecuteSqlRawAsync("""UPDATE "x_settings" SET "Value"='must-not-commit' WHERE "Key"='site_title';""");}
            catch(DbException){refused=true;}
            await Assert.That(refused&&await SiteTitle(db)=="fixture-only").IsTrue();
            await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "x_standalone_provider_config_epoch" SET "Revision"={before.Revision} WHERE "Id"=1;""");
            await Assert.That(await Capture(db,gate)).IsNotNull();
            await db.Database.ExecuteSqlRawAsync(pg?"""ALTER TABLE "x_settings" DISABLE TRIGGER trg_standalone_provider_epoch_rows;""":"""DROP TRIGGER trg_standalone_provider_epoch_update;""");
            await Assert.That(await Capture(db,gate)).IsNull();
            await Assert.That(await SiteTitle(db)).IsEqualTo("fixture-only");
        });
    }

    // A controlled historic schema inspection on the actual synthetic DB.
    private static async Task<bool> Exists(OpenListDbContext db,bool pg,string name)
    {
        var conn=db.Database.GetDbConnection();var opened=conn.State!=ConnectionState.Open;
        if(opened)await conn.OpenAsync();
        try
        {
            await using var command=conn.CreateCommand();
            command.CommandText=pg
                ? "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema=current_schema() AND table_name=@name;"
                : "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=@name;";
            var parameter=command.CreateParameter();parameter.ParameterName="@name";parameter.Value=name;command.Parameters.Add(parameter);
            return Convert.ToInt64(await command.ExecuteScalarAsync())==1;
        }
        finally{if(opened)await conn.CloseAsync();}
    }

    // An archive-shaped negative fixture representing tables genuinely
    // absent at the historic migration observed above. It is NOT an export
    // from an older executable or an authorization to skip any current table.
    private static byte[] WithoutLaterTables(byte[] current,string[] absent,string[] historicMigrations)
    {
        using var input=new ZipArchive(new MemoryStream(current,false),ZipArchiveMode.Read);
        BackupManifest manifest;
        using(var entry=input.GetEntry(FullBackupFormat.ManifestEntry)!.Open())
            manifest=JsonSerializer.Deserialize<BackupManifest>(entry,BackupJson.Options)!;
        var removed=manifest.Tables.Where(t=>absent.Contains(t.Name)).ToArray();
        if(removed.Length!=absent.Length)throw new InvalidOperationException("Missing expected later table fixture.");
        var omit=removed.Select(t=>t.Entry).ToHashSet(StringComparer.Ordinal);
        manifest.Tables.RemoveAll(t=>absent.Contains(t.Name));manifest.Migrations=[..historicMigrations];
        using var output=new MemoryStream();
        using(var zip=new ZipArchive(output,ZipArchiveMode.Create,true))
        {
            foreach(var entry in input.Entries)
            {
                if(omit.Contains(entry.FullName))continue;
                using var target=zip.CreateEntry(entry.FullName).Open();
                if(entry.FullName==FullBackupFormat.ManifestEntry)
                    target.Write(JsonSerializer.SerializeToUtf8Bytes(manifest,BackupJson.Options));
                else{using var source=entry.Open();source.CopyTo(target);}
            }
        }
        return output.ToArray();
    }

    [Test]
    public async Task Actual_old_archive_shape_restore_preserves_local_epoch_and_accepted_failure_invalidates_scope_busy_does_not()
    {
        await WithFixture(async(open,pg)=>
        {
            var gate=Gate();var config=Config(pg).Database;
            await using var db=open("__EFMigrationsHistory");await db.GetService<IMigrator>().MigrateAsync(Migration(db,Previous));
            // Match DbInitializer.InitializeAsync's existing post-migration compatibility path.
            // Keep the true pre-epoch migration target; InitializeAsync would migrate to latest.
            await DbInitializer.MigrateSchemaAsync(db,pg,default);
            db.Users.Add(new User{Username="synthetic-admin",PasswordHash="fixture-not-a-secret",CreatedAt=DateTimeOffset.UtcNow,UpdatedAt=DateTimeOffset.UtcNow});
            db.Settings.AddRange(Setting("site_title","before-epoch"),Setting("p2c_restore_fixture","synthetic-only"));await db.SaveChangesAsync();db.ChangeTracker.Clear();
            var historicMigrations=(await db.Database.GetAppliedMigrationsAsync()).ToArray();
            await Assert.That(historicMigrations.Last()).IsEqualTo(Migration(db,Previous));
            await Assert.That(historicMigrations.Contains(Migration(db,Epoch))).IsFalse();
            await Assert.That(await Capture(db,gate)).IsNull();
            await Assert.That(await Exists(db,pg,StandaloneProviderConfigEpochReader.TableName)).IsFalse();
            string[] laterReaderTables=["x_standalone_text_reader_epoch","x_standalone_text_reader_events",
                "x_standalone_poster_reader_epoch","x_standalone_poster_reader_events"];
            foreach(var table in laterReaderTables)await Assert.That(await Exists(db,pg,table)).IsFalse();
            await Assert.That(await SiteTitle(db)).IsEqualTo("before-epoch");

            // Current backup intentionally requires every current modeled
            // table. Migrate the same synthetic seed to latest, then export
            // a compatible archive with pre-change settings and local raw
            // config epoch excluded; never export using the current EF model
            // against an older partial schema.
            await db.Database.MigrateAsync();
            await DbInitializer.MigrateSchemaAsync(db,pg,default);
            await Assert.That(db.Database.HasPendingModelChanges()).IsFalse();
            foreach(var table in laterReaderTables)await Assert.That(await Exists(db,pg,table)).IsTrue();
            var epoch=await Required(db,gate);
            byte[] compatibleArchive;string[] compatibleTables;
            var backup=new FullBackupService(db,config,gate);
            using(var stream=new MemoryStream())
            {
                var manifest=await backup.ExportAsync(stream,null);compatibleArchive=stream.ToArray();
                compatibleTables=manifest.Tables.Select(t=>t.Name).Order().ToArray();
                await Assert.That(compatibleTables.Contains(StandaloneProviderConfigEpochReader.TableName)).IsFalse();
                foreach(var table in laterReaderTables)await Assert.That(compatibleTables.Contains(table)).IsTrue();
            }
            await Assert.That(BackupSchema.Included(db).Select(x=>x.Name).Order().SequenceEqual(compatibleTables)).IsTrue();

            // The genuinely missing later tables remain a hard restore
            // blocker. This shaped archive is a test fixture, not prior app output.
            var incomplete=WithoutLaterTables(compatibleArchive,laterReaderTables,historicMigrations);
            using(var stream=new MemoryStream(incomplete,false))
            {
                var preview=await backup.PreviewAsync(stream,null);
                await Assert.That(preview.CanRestore).IsFalse();
                foreach(var table in laterReaderTables)
                    await Assert.That(preview.Checks.Any(c=>c.Code=="missing_table" && c.Message.Contains(table,StringComparison.Ordinal))).IsTrue();
            }
            var invalidInserted=0;
            backup.BeforeRowInsertAsync=(_,_)=>{invalidInserted++;return Task.CompletedTask;};
            try
            {
                using var stream=new MemoryStream(incomplete,false);
                await Assert.ThrowsAsync<BackupException>(()=>backup.RestoreAsync(stream,null,null));
                await Assert.That(invalidInserted).IsEqualTo(0);
            }
            finally{backup.BeforeRowInsertAsync=null;}
            var rejected=await Required(db,gate);
            await Assert.That(rejected.StoreGeneration==epoch.StoreGeneration&&rejected.Revision==epoch.Revision&&
                rejected.RestoreGeneration!=epoch.RestoreGeneration&&await SiteTitle(db)=="before-epoch").IsTrue();
            epoch=rejected;
            await db.Database.ExecuteSqlRawAsync("""UPDATE "x_settings" SET "Value"='after-epoch' WHERE "Key"='site_title';""");
            var changed=await Required(db,gate);await Assert.That(changed.Revision).IsEqualTo(epoch.Revision+1);
            using(var stream=new MemoryStream(compatibleArchive,false)){var preview=await backup.PreviewAsync(stream,null);await Assert.That(preview.CanRestore).IsTrue();}
            using(var held=gate.EnterBackgroundOperation())
            {
                bool busy=false;using var stream=new MemoryStream(compatibleArchive,false);
                try{await backup.RestoreAsync(stream,null,null);}catch(BackupException e)when(e.StatusCode==409){busy=true;}
                await Assert.That(busy).IsTrue();await Assert.That(await Required(db,gate)).IsEqualTo(changed);
            }
            using(var stream=new MemoryStream(compatibleArchive,false)){await backup.RestoreAsync(stream,null,null);}
            db.ChangeTracker.Clear();var restored=await Required(db,gate);
            await Assert.That(restored.StoreGeneration==changed.StoreGeneration&&restored.Revision==changed.Revision+4&&restored.RestoreGeneration!=changed.RestoreGeneration&&await SiteTitle(db)=="before-epoch").IsTrue();
            await db.Database.ExecuteSqlRawAsync("""UPDATE "x_settings" SET "Value"='after-success' WHERE "Key"='site_title';""");
            var current=await Required(db,gate);int insertedBeforeFailure=0;
            backup.BeforeRowInsertAsync=(table,n)=>
            {if(table=="x_settings"&&n==1){insertedBeforeFailure++;throw new InvalidOperationException("synthetic second insert fault");}return Task.CompletedTask;};
            bool failed=false;using(var stream=new MemoryStream(compatibleArchive,false)){try{await backup.RestoreAsync(stream,null,null);}catch(Exception){failed=true;}}
            await Assert.That(failed&&insertedBeforeFailure==1).IsTrue();db.ChangeTracker.Clear();var rolled=await Required(db,gate);
            await Assert.That(rolled.StoreGeneration==current.StoreGeneration&&rolled.Revision==current.Revision&&rolled.RestoreGeneration!=current.RestoreGeneration&&await SiteTitle(db)=="after-success").IsTrue();
            var fresh=await Required(db,Gate());await Assert.That(fresh.StoreGeneration==rolled.StoreGeneration&&fresh.Revision==rolled.Revision&&fresh.RestoreGeneration!=rolled.RestoreGeneration).IsTrue();
        });
    }
}
