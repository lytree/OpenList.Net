using System.Data;
using System.Data.Common;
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
            byte[] oldArchive;string[] oldTables;
            var backup=new FullBackupService(db,config,gate);
            using(var stream=new MemoryStream())
            {
                var manifest=await backup.ExportAsync(stream,null);oldArchive=stream.ToArray();oldTables=manifest.Tables.Select(t=>t.Name).Order().ToArray();
                await Assert.That(oldTables.Contains(StandaloneProviderConfigEpochReader.TableName)).IsFalse();
            }
            await db.Database.MigrateAsync();var epoch=await Required(db,gate);
            await Assert.That(BackupSchema.Included(db).Select(x=>x.Name).Order().SequenceEqual(oldTables)).IsTrue();
            await db.Database.ExecuteSqlRawAsync("""UPDATE "x_settings" SET "Value"='after-epoch' WHERE "Key"='site_title';""");
            var changed=await Required(db,gate);await Assert.That(changed.Revision).IsEqualTo(epoch.Revision+1);
            using(var stream=new MemoryStream(oldArchive,false)){var preview=await backup.PreviewAsync(stream,null);await Assert.That(preview.CanRestore).IsTrue();}
            using(var held=gate.EnterBackgroundOperation())
            {
                bool busy=false;using var stream=new MemoryStream(oldArchive,false);
                try{await backup.RestoreAsync(stream,null,null);}catch(BackupException e)when(e.StatusCode==409){busy=true;}
                await Assert.That(busy).IsTrue();await Assert.That(await Required(db,gate)).IsEqualTo(changed);
            }
            using(var stream=new MemoryStream(oldArchive,false)){await backup.RestoreAsync(stream,null,null);}
            db.ChangeTracker.Clear();var restored=await Required(db,gate);
            await Assert.That(restored.StoreGeneration==changed.StoreGeneration&&restored.Revision==changed.Revision+4&&restored.RestoreGeneration!=changed.RestoreGeneration&&await SiteTitle(db)=="before-epoch").IsTrue();
            await db.Database.ExecuteSqlRawAsync("""UPDATE "x_settings" SET "Value"='after-success' WHERE "Key"='site_title';""");
            var current=await Required(db,gate);int insertedBeforeFailure=0;
            backup.BeforeRowInsertAsync=(table,n)=>
            {if(table=="x_settings"&&n==1){insertedBeforeFailure++;throw new InvalidOperationException("synthetic second insert fault");}return Task.CompletedTask;};
            bool failed=false;using(var stream=new MemoryStream(oldArchive,false)){try{await backup.RestoreAsync(stream,null,null);}catch(Exception){failed=true;}}
            await Assert.That(failed&&insertedBeforeFailure==1).IsTrue();db.ChangeTracker.Clear();var rolled=await Required(db,gate);
            await Assert.That(rolled.StoreGeneration==current.StoreGeneration&&rolled.Revision==current.Revision&&rolled.RestoreGeneration!=current.RestoreGeneration&&await SiteTitle(db)=="after-success").IsTrue();
            var fresh=await Required(db,Gate());await Assert.That(fresh.StoreGeneration==rolled.StoreGeneration&&fresh.Revision==rolled.Revision&&fresh.RestoreGeneration!=rolled.RestoreGeneration).IsTrue();
        });
    }
}
