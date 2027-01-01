using Microsoft.EntityFrameworkCore;
using OpenList.Core.Configuration;
using OpenList.Core.Models;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class DirectoryBackupDeleteCompatibilityTests
{
    private static readonly DateTimeOffset Now=new(2027,1,1,0,0,0,TimeSpan.Zero);

    [Test]
    public async Task Same_version_backup_restores_ordinary_raw_directory_history_and_explicit_test_library_removal_respects_neighbor()
    {
        await StandaloneWorkOriginFoundationTests.WithFixture(async(open,pg)=>
        {
            await using var db=open("__EFMigrationsHistory");
            await db.Database.MigrateAsync();
            // Match the normal startup compatibility pass before exporting every mapped table.
            await DbInitializer.MigrateSchemaAsync(db,pg,default);
            var admin=new User { Username="synthetic-admin", PasswordHash="synthetic", CreatedAt=Now, UpdatedAt=Now };
            var target=new MediaLibrary { Name="synthetic target",Path="/c4-synthetic",CreatedAt=Now,UpdatedAt=Now };
            var neighbor=new MediaLibrary { Name="synthetic neighbor",Path="/c4-neighbor",CreatedAt=Now,UpdatedAt=Now };
            db.AddRange(admin,target,neighbor);
            await db.SaveChangesAsync();
            var fileless=new MediaItem {LibraryId=target.Id,Title="ordinary no files",DirectoryPath=target.Path+"/catalog",CreatedAt=Now,UpdatedAt=Now};
            var missing=new MediaItem {LibraryId=target.Id,Title="ordinary folded historical",DirectoryPath=target.Path+"/history",Folded=true,CreatedAt=Now,UpdatedAt=Now};
            var adjacent=new MediaItem {LibraryId=neighbor.Id,Title="ordinary next",DirectoryPath=neighbor.Path+"/next",CreatedAt=Now,UpdatedAt=Now};
            db.AddRange(fileless,missing,adjacent);
            await db.SaveChangesAsync();
            var lost=new MediaFile {ItemId=missing.Id,Path=missing.DirectoryPath+"/lost.mkv",Availability=MediaAvailability.Missing,Size=11,CreatedAt=Now};
            var present=new MediaFile {ItemId=adjacent.Id,Path=adjacent.DirectoryPath+"/present.mkv",Availability=MediaAvailability.Available,Size=22,CreatedAt=Now};
            db.AddRange(lost,present,new UserMediaState{UserId=admin.Id,ItemId=fileless.Id,Favorite=true,UpdatedAt=Now},
                new UserMediaState{UserId=admin.Id,ItemId=missing.Id,ProgressSeconds=41,UpdatedAt=Now},
                new UserMediaState{UserId=admin.Id,ItemId=adjacent.Id,Favorite=true,UpdatedAt=Now});
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var config=new DatabaseConfig{Type=pg?"postgres":"sqlite"};
            var backup=new FullBackupService(db,config,new BackupMaintenanceGate());
            using var archive=new MemoryStream();
            await backup.ExportAsync(archive,null);
            archive.Position=0;
            var preview=await backup.PreviewAsync(archive,null);
            await Assert.That(preview.CanRestore).IsTrue();
            await db.MediaItems.Where(i=>i.Id==fileless.Id).ExecuteUpdateAsync(u=>u.SetProperty(x=>x.Title,"synthetic changed after export"));
            archive.Position=0;
            var restored=await backup.RestoreAsync(archive,null,null);
            await Assert.That(restored.RestoredRows>0).IsTrue();
            db.ChangeTracker.Clear();
            var rows=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().OrderBy(i=>i.Id).ToListAsync();
            await Assert.That(rows.Select(i=>i.Id).Order()).IsEquivalentTo(new[]{fileless.Id,missing.Id,adjacent.Id}.Order());
            await Assert.That(rows.All(i=>i.WorkOrigin==MediaWorkOrigin.Directory)).IsTrue();
            await Assert.That(rows.Single(i=>i.Id==fileless.Id).Title).IsEqualTo(fileless.Title);
            await Assert.That(rows.Single(i=>i.Id==missing.Id).Folded).IsTrue();
            await Assert.That(rows.Single(i=>i.Id==missing.Id).DirectoryPath).IsEqualTo(missing.DirectoryPath);
            await Assert.That(await db.MediaFiles.IgnoreQueryFilters().CountAsync(f=>f.ItemId==fileless.Id)).IsEqualTo(0);
            var historic=await db.MediaFiles.IgnoreQueryFilters().SingleAsync(f=>f.Id==lost.Id);
            await Assert.That(historic.Availability).IsEqualTo(MediaAvailability.Missing);
            await Assert.That(historic.ItemId).IsEqualTo(missing.Id);
            await Assert.That((await db.UserMediaStates.SingleAsync(s=>s.ItemId==fileless.Id)).Favorite).IsTrue();
            await Assert.That((await db.UserMediaStates.SingleAsync(s=>s.ItemId==missing.Id)).ProgressSeconds).IsEqualTo(41L);
            db.ChangeTracker.Clear();

            // Explicit synthetic admin library delete; only DB rows in this fresh
            // disposable fixture. No actual filesystem, mount or user data used.
            var libraries=new MediaLibraryService(db);
            var removed=await libraries.DeleteAsync(target.Id,admin);
            await Assert.That(removed.Code).IsEqualTo(200);
            await Assert.That(await db.MediaLibraries.CountAsync()).IsEqualTo(1);
            await Assert.That((await db.MediaItems.IgnoreQueryFilters().SingleAsync()).Id).IsEqualTo(adjacent.Id);
            await Assert.That((await db.MediaFiles.IgnoreQueryFilters().SingleAsync()).Id).IsEqualTo(present.Id);
            await Assert.That((await db.UserMediaStates.SingleAsync()).ItemId).IsEqualTo(adjacent.Id);
            await Assert.That((await db.MediaItems.IgnoreQueryFilters().SingleAsync()).DirectoryPath).IsEqualTo(adjacent.DirectoryPath);
            Console.WriteLine($"PASS { (pg ? "PostgreSQL" : "SQLite") }: genuine same-version backup restore retained ordinary no-file, folded Missing, IDs and histories; explicit synthetic library deletion included raw folded rows and kept neighboring data.");
        });
    }
}
