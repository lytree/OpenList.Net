using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using System.Data.Common;
using System.Data;
using System.Text.Json.Nodes;
using System.Text;
using OpenList.Core.Configuration;
using OpenList.Core.Models;
using OpenList.Infrastructure.Backup;
using Microsoft.EntityFrameworkCore.Storage;
using static OpenList.Tests.StandaloneWorkOriginFoundationTests;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class StandaloneWorkNoFileSchemaTests
{
    [Test]
    public async Task Registered_migration_preserves_ordinary_rows_and_enforces_bidirectional_no_file_invariant()
    {
        await WithFixture(async (open,pg)=>
        {
            await using var db=open("__EFMigrationsHistory");
            var old=db.Database.GetMigrations().Single(m=>m.EndsWith("_DirectoryOnlyWorkOrigin",StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(old);
            var ids=await StandaloneWorkSchemaRehearsalTests.Seed(db,explicitIds:!pg);
            const long orphan=950001, standalone=950002;
            var orphanFile=new MediaFile{ItemId=orphan,Path="/synthetic/rehearsal/orphan.mp4",Size=1,CreatedAt=DateTimeOffset.UtcNow};
            db.Add(orphanFile);await db.SaveChangesAsync();db.ChangeTracker.Clear();
            await db.Database.MigrateAsync();
            await DbInitializer.MigrateSchemaAsync(db,pg,default);
            await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(3);
            await Assert.That(await db.MediaFiles.IgnoreQueryFilters().CountAsync()).IsEqualTo(3);
            await Assert.That(await db.MediaFiles.IgnoreQueryFilters().AnyAsync(f=>f.Id==orphanFile.Id&&f.ItemId==orphan)).IsTrue();
            await Assert.That(await db.UserMediaStates.CountAsync()).IsEqualTo(2);
            await Assert.That(await db.MediaWatchSessions.CountAsync()).IsEqualTo(1);
            await Assert.That(await db.MediaItems.AnyAsync(i=>i.Id==ids.Fileless&&i.DirectoryPath=="/synthetic/rehearsal/fileless")).IsTrue();
            await Assert.That(await db.MediaFiles.IgnoreQueryFilters().AnyAsync(f=>f.ItemId==ids.Missing&&f.Availability==MediaAvailability.Missing)).IsTrue();
            var at=DateTimeOffset.UtcNow;
            async Task Insert(long id) => await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "x_media_items" ("Id","LibraryId","Type","Title","Revision","Status","DirectoryPath","WorkOrigin","CreatedAt","UpdatedAt","Provenance","Folded")
                VALUES ({id},{ids.Library},0,'Synthetic no-file identity',1,0,NULL,1,{at},{at},0,FALSE);
                """);
            async Task Refuse(Func<Task> action,bool shape=false)
            {
                bool rejected=false;
                try { await action(); }
                catch(Exception failure) when(failure is DbException or DbUpdateException) { var ex=failure is DbUpdateException?failure.InnerException:failure; rejected=(ex is Microsoft.Data.Sqlite.SqliteException sqlite&&sqlite.SqliteErrorCode==19 || ex is Npgsql.PostgresException postgres&&postgres.SqlState=="23514")&&(shape||ex.Message.Contains("standalone work cannot have files",StringComparison.Ordinal)); }
                db.ChangeTracker.Clear();
                await Assert.That(rejected).IsTrue();
            }
            await Refuse(()=>Insert(orphan));
            await Insert(standalone);
            await Assert.That(await db.MediaItems.IgnoreQueryFilters().AnyAsync(i=>i.Id==standalone&&i.WorkOrigin==MediaWorkOrigin.Standalone&&i.DirectoryPath==null)).IsTrue();
            await Assert.That(await db.MediaItems.AnyAsync(i=>i.Id==standalone)).IsFalse();
            await Refuse(async()=>{
                db.Add(new MediaFile{ItemId=standalone,Path="/synthetic/rehearsal/never-attached.mp4",Size=0,CreatedAt=at});
                await db.SaveChangesAsync();
            });
            await Refuse(async()=>await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "x_media_files" SET "ItemId"={standalone} WHERE "Id"={orphanFile.Id};"""));
            await Refuse(async()=>await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "x_media_items" SET "WorkOrigin"=1,"DirectoryPath"=NULL WHERE "Id"={ids.Missing};"""));
            await Refuse(async()=>await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "x_media_items" SET "DirectoryPath"=NULL WHERE "Id"={ids.Fileless};"""),shape:true);
            await Assert.That(await db.MediaFiles.IgnoreQueryFilters().AnyAsync(f=>f.ItemId==standalone)).IsFalse();
            await Assert.That(await db.MediaFiles.IgnoreQueryFilters().AnyAsync(f=>f.Id==orphanFile.Id&&f.ItemId==orphan)).IsTrue();
            // Preserve ordinary ID reuse semantics when attaching a genuine directory
            // identity after the historical orphan, not a fake standalone path.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "x_media_items" ("Id","LibraryId","Type","Title","Revision","Status","DirectoryPath","CreatedAt","UpdatedAt","Provenance","Folded")
                VALUES ({orphan},{ids.Library},0,'Synthetic directory',1,0,{"/synthetic/rehearsal/orphan-dir"},{at},{at},0,FALSE);
                """);
            await Assert.That(await db.MediaItems.AnyAsync(i=>i.Id==orphan&&i.WorkOrigin==MediaWorkOrigin.Directory)).IsTrue();
            // No-file guard downgrade must fail before removing that guard or
            // coercing NULL. Later empty additive migrations may already have
            // legitimately completed their own Down steps before this refusal.
            bool downgradeRefused=false;
            try{await db.GetService<IMigrator>().MigrateAsync(old);}
            catch(DbException ex){downgradeRefused=ex is Microsoft.Data.Sqlite.SqliteException sqlite&&sqlite.SqliteErrorCode==19 || ex is Npgsql.PostgresException postgres&&postgres.MessageText.Contains("standalone works prevent downgrade",StringComparison.Ordinal);}
            await Assert.That(downgradeRefused).IsTrue();
            var afterRefusal=(await db.Database.GetAppliedMigrationsAsync()).ToArray();
            await Assert.That(afterRefusal.Any(m=>m.EndsWith("_StandaloneWorkNoFileGuard",StringComparison.Ordinal))).IsTrue();
            await MediaWorkOriginSchema.EnsureStandaloneShapeAsync(db,pg,adoptingLegacy:false,default);
            await Assert.That(await db.MediaItems.IgnoreQueryFilters().AnyAsync(i=>i.Id==standalone&&i.DirectoryPath==null)).IsTrue();
            await Refuse(async()=>{
                db.Add(new MediaFile{ItemId=standalone,Path="/synthetic/rehearsal/refused-down-never-attached.mp4",Size=0,CreatedAt=at});
                await db.SaveChangesAsync();
            });
            await Assert.That(await db.MediaFiles.IgnoreQueryFilters().AnyAsync(f=>f.ItemId==standalone)).IsFalse();
            // FullBackup uses the current EF model: reapply the empty later
            // migrations in this synthetic fixture, never skip missing tables.
            var allMigrations=db.Database.GetMigrations().ToArray();
            Console.WriteLine("Actual applied migration count after guarded downgrade refusal: "+afterRefusal.Length+" / "+allMigrations.Length);
            await db.Database.MigrateAsync();
            await DbInitializer.MigrateSchemaAsync(db,pg,default);
            await Assert.That((await db.Database.GetAppliedMigrationsAsync()).SequenceEqual(allMigrations)).IsTrue();
            await Assert.That(db.Database.HasPendingModelChanges()).IsFalse();
            await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(4);
            await Assert.That(await db.MediaFiles.IgnoreQueryFilters().CountAsync()).IsEqualTo(3);
            await Assert.That(await db.UserMediaStates.CountAsync()).IsEqualTo(2);
            await Assert.That(await db.MediaWatchSessions.CountAsync()).IsEqualTo(1);
            await Assert.That(await db.MediaItems.IgnoreQueryFilters().AnyAsync(i=>i.Id==standalone&&i.WorkOrigin==MediaWorkOrigin.Standalone&&i.DirectoryPath==null)).IsTrue();
            await Assert.That(await db.MediaFiles.IgnoreQueryFilters().AnyAsync(f=>f.Id==orphanFile.Id&&f.ItemId==orphan)).IsTrue();
            db.Add(new User{Username="synthetic-standalone-admin",PasswordHash="synthetic",CreatedAt=at,UpdatedAt=at});
            db.Add(new MediaFile{ItemId=950003,Path="/synthetic/rehearsal/retained-orphan.mp4",Size=2,CreatedAt=at});
            await db.SaveChangesAsync();db.ChangeTracker.Clear();
            var backup=new FullBackupService(db,new DatabaseConfig{Type=pg?"postgres":"sqlite"},new BackupMaintenanceGate());
            using var archive=new MemoryStream();await backup.ExportAsync(archive,null);archive.Position=0;
            var preview=await backup.PreviewAsync(archive,null);if(!preview.CanRestore)throw new InvalidOperationException(string.Join("; ",preview.Errors));await Assert.That(preview.CanRestore).IsTrue();
            // Invalid synthetic archive with otherwise valid row hash/count. The
            // preview must reject the association before any restore DML.
            var bytes=archive.ToArray();
            var rows=JsonNode.Parse(FullBackupTests.ReadZipEntry(bytes,FullBackupTests.FindManifestEntry(bytes,"x_media_files")))!.AsArray();
            rows[0]!["ItemId"]=standalone;
            var impossible=FullBackupTests.RewriteTableRows(bytes,"x_media_files",Encoding.UTF8.GetBytes(rows.ToJsonString()),rows.Count);
            using(var invalid=new MemoryStream(impossible,writable:false))
            {
                var denied=await backup.PreviewAsync(invalid,null);
                await Assert.That(denied.CanRestore).IsFalse();
                await Assert.That(denied.Errors.Any(x=>x.Contains("Standalone work cannot have associated files",StringComparison.Ordinal))).IsTrue();
            }
            await db.MediaItems.IgnoreQueryFilters().Where(i=>i.Id==standalone).ExecuteUpdateAsync(u=>u.SetProperty(x=>x.Title,"synthetic changed"));
            archive.Position=0;await backup.RestoreAsync(archive,null,null);db.ChangeTracker.Clear();
            await Assert.That(await db.MediaItems.IgnoreQueryFilters().AnyAsync(i=>i.Id==standalone&&i.WorkOrigin==MediaWorkOrigin.Standalone&&i.DirectoryPath==null&&i.Title=="Synthetic no-file identity")).IsTrue();
            await Assert.That(await db.MediaItems.AnyAsync(i=>i.Id==standalone)).IsFalse();
            await Assert.That(await db.MediaFiles.IgnoreQueryFilters().AnyAsync(f=>f.ItemId==standalone)).IsFalse();
            await Assert.That(await db.MediaFiles.IgnoreQueryFilters().AnyAsync(f=>f.ItemId==950003)).IsTrue();
            await Refuse(async()=>{db.Add(new MediaFile{ItemId=standalone,Path="/synthetic/rehearsal/still-denied.mp4",CreatedAt=at});await db.SaveChangesAsync();});
        });
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Opposing_writer_cannot_commit_with_standalone(bool fileFirst)
    {
        await WithFixture(async(open,pg)=>
        {
            await using var setup=open("__EFMigrationsHistory");await setup.Database.MigrateAsync();
            await DbInitializer.MigrateSchemaAsync(setup,pg,default);
            var library=new MediaLibrary{Name="Synthetic concurrency",Path="/synthetic/concurrency",CreatedAt=DateTimeOffset.UtcNow,UpdatedAt=DateTimeOffset.UtcNow};
            setup.Add(library);await setup.SaveChangesAsync();
            foreach(var level in pg?new[]{IsolationLevel.ReadCommitted,IsolationLevel.RepeatableRead}:new[]{IsolationLevel.Serializable})
            {
                var id=950010+(int)level;
                async Task Write(OpenListDbContext db,bool file)
                {
                    if(file){db.Add(new MediaFile{ItemId=id,Path="/synthetic/concurrency/"+id+".mp4",CreatedAt=DateTimeOffset.UtcNow});await db.SaveChangesAsync();}
                    else await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO "x_media_items" ("Id","LibraryId","Type","Title","Revision","Status","DirectoryPath","WorkOrigin","CreatedAt","UpdatedAt","Provenance","Folded")
                        VALUES ({id},{library.Id},0,'Synthetic concurrence',1,0,NULL,1,{DateTimeOffset.UtcNow},{DateTimeOffset.UtcNow},0,FALSE);
                        """);
                }
                await using var first=open("__EFMigrationsHistory");
                await using var firstTx=await first.Database.BeginTransactionAsync(level);
                await Write(first,fileFirst);
                var attempting=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var competing=Task.Run(async()=>{
                    try
                    {
                        await using var second=open("__EFMigrationsHistory");
                        // SQLite's immediate transaction may itself wait for the
                        // first writer. PostgreSQL takes an old RR snapshot before
                        // the competing write, not only after the first commit.
                        if(!pg)attempting.TrySetResult();
                        await using var secondTx=await second.Database.BeginTransactionAsync(level);
                        if(pg){_ = await second.MediaItems.IgnoreQueryFilters().CountAsync();attempting.TrySetResult();}
                        await Write(second,!fileFirst);await secondTx.CommitAsync();return false;
                    }
                    catch(Exception failure) when(failure is DbException or DbUpdateException)
                    {
                        attempting.TrySetResult();var ex=failure is DbUpdateException?failure.InnerException:failure;
                        return ex is Microsoft.Data.Sqlite.SqliteException sqlite&&sqlite.SqliteErrorCode is 19 or 5 ||
                            ex is Npgsql.PostgresException postgres&&postgres.SqlState is "23514" or "40001";
                    }
                    // Npgsql EF wraps the RR serialization rejection from SaveChangesAsync.
                    catch(InvalidOperationException failure) when(pg&&level==IsolationLevel.RepeatableRead&&
                        failure.InnerException is DbUpdateException{InnerException:Npgsql.PostgresException{SqlState:"40001"}})
                    {
                        attempting.TrySetResult();return true;
                    }
                });
                await attempting.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await Task.Delay(100);
                if(pg)await Assert.That(competing.IsCompleted).IsFalse();
                await firstTx.CommitAsync();
                await Assert.That(await competing.WaitAsync(TimeSpan.FromSeconds(40))).IsTrue();
                await Assert.That(await setup.MediaItems.IgnoreQueryFilters().AnyAsync(i=>i.Id==id&&i.WorkOrigin==MediaWorkOrigin.Standalone)).IsEqualTo(!fileFirst);
                await Assert.That(await setup.MediaFiles.IgnoreQueryFilters().AnyAsync(f=>f.ItemId==id)).IsEqualTo(fileFirst);
            }
        });
    }
}
