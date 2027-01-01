using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OpenList.Core.Configuration;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Backup;
using OpenList.Media.Services;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;

namespace OpenList.Tests;

public sealed class ResourceWorkGraphTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static async Task RejectAsync<T>(Func<Task> action) where T : Exception
    {
        Exception? failure = null;
        try { await action(); }
        catch (Exception ex) { failure = ex; }
        await Assert.That(failure is T).IsTrue();
    }

    [Test]
    public async Task Additive_Graph_Preserves_Legacy_Ids_And_Explicit_Unit_And_Library_Sources()
    {
        await using var fixture = await Fixture.CreateAsync();
        long itemId, file1, file2, file3, library1, library2, storageId, storageId2;
        string identity, identity2;
        await using (var old = fixture.Open())
        {
            var previous = old.Database.GetMigrations().TakeWhile(x => !x.EndsWith("_ResourceWorkGraphFoundation")).Last();
            await old.GetService<IMigrator>().MigrateAsync(previous);
            var stor = new Storage { MountPath = "/fixture", Driver = "Local", Addition = "{}", CreatedAt = Now, UpdatedAt = Now, Modified = Now };
            var mirror = new Storage { MountPath = "/fixture/library/work/mirror", Driver = "Local", Addition = "{}", CreatedAt = Now, UpdatedAt = Now, Modified = Now };
            var a = new MediaLibrary { Name = "Primary", Path = "/fixture/library", CreatedAt = Now, UpdatedAt = Now };
            var b = new MediaLibrary { Name = "Secondary", Path = "/other/library", CreatedAt = Now, UpdatedAt = Now };
            old.AddRange(stor, mirror, a, b);
            await old.SaveChangesAsync();
            storageId = stor.Id; storageId2 = mirror.Id; library1 = a.Id; library2 = b.Id;
            identity = MountService.ConfiguredIdentity(storageId, stor.MountPath, stor.Driver, stor.Addition);
            identity2 = MountService.ConfiguredIdentity(storageId2, mirror.MountPath, mirror.Driver, mirror.Addition);
            // Write using the historical schema, not current EF's newly added WorkOrigin.
            await old.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "x_media_items" ("LibraryId","Type","Title","Revision","Status","DirectoryPath","CreatedAt","UpdatedAt","Provenance","Folded")
                VALUES ({library1},{0},{"Synthetic work"},{7},{0},{"/fixture/library/work"},{Now},{Now},{0},{false});
                """);
            itemId = await old.Database.SqlQuery<long>($"""SELECT "Id" AS "Value" FROM "x_media_items" WHERE "DirectoryPath" = {"/fixture/library/work"}""").SingleAsync();
            MediaFile File(string name) => new() { ItemId = itemId, Path = "/fixture/library/work/" + name,
                Size = 1024, Availability = MediaAvailability.Available, Revision = 9, CreatedAt = Now };
            var f1 = File("one.mp4"); var f2 = File("mirror/two.mp4"); var f3 = File("different.mp4");
            old.AddRange(f1, f2, f3); await old.SaveChangesAsync();
            file1 = f1.Id; file2 = f2.Id; file3 = f3.Id;
            old.AddRange(new UserMediaState { UserId = 18, ItemId = itemId, Favorite = true, UpdatedAt = Now },
                new UserMediaFileState { UserId = 18, ItemId = itemId, FileId = file1, PositionSeconds = 350, DurationSeconds = 1000,
                    AudioTrack = "a0", SubtitleTrack = "s0", LastPlayedAt = Now, UpdatedAt = Now },
                new UserMediaFileState { UserId = 19, ItemId = itemId, FileId = file1, PositionSeconds = 15, UpdatedAt = Now },
                new UserMediaFileState { UserId = 18, ItemId = itemId, FileId = file3, PositionSeconds = 84, UpdatedAt = Now });
            await old.SaveChangesAsync();
        }
        await using (var fresh = fixture.Open())
        {
            await fresh.Database.MigrateAsync();
            await Assert.That(await fresh.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(0);
            await Assert.That(await fresh.MediaFiles.CountAsync()).IsEqualTo(3);
            await Assert.That(await fresh.UserMediaFileStates.CountAsync()).IsEqualTo(3);
            await Assert.That((await fresh.UserMediaStates.SingleAsync()).Favorite).IsTrue();
        }
        ConfirmLegacyAssociation Command(long id, string name, Guid? unit = null, long? revision = null) =>
            new(Guid.NewGuid(), 5, itemId, 7, id, 9, library1,
                new LegacyAssociationObservation(name.StartsWith("mirror/", StringComparison.Ordinal) ? storageId2 : storageId, name.StartsWith("mirror/", StringComparison.Ordinal) ? identity2 : identity, "/fixture/library/work/" + name, 1024), unit, revision);

        var first = Command(file1, "one.mp4");
        AssociationResult source1;
        await using (var db = fixture.Open())
        {
            var service = new ResourceGraphFoundation(db);
            await RejectAsync<InvalidOperationException>(() => service.ConfirmLegacyAssociationAsync(first with { ExpectedFileRevision = 8 }));
            source1 = await service.ConfirmLegacyAssociationAsync(first);
            await Assert.That(source1.FileId).IsEqualTo(file1);
            await Assert.That(source1.ItemId).IsEqualTo(itemId);
            await Assert.That(await service.ConfirmLegacyAssociationAsync(first)).IsEqualTo(source1);
            await RejectAsync<InvalidOperationException>(() => service.ConfirmLegacyAssociationAsync(first with { ActorId = 6 }));
            await RejectAsync<InvalidOperationException>(() => service.ConfirmLegacyAssociationAsync(first with { RequestId = Guid.NewGuid() }));
            await Assert.That(await db.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(1);
        }
        AssociationResult source2, source3;
        await using (var db = fixture.Open())
        {
            var service = new ResourceGraphFoundation(db);
            var third = Command(file3, "different.mp4", source1.UnitId, 1);
            await RejectAsync<InvalidOperationException>(() => service.ConfirmLegacyAssociationAsync(third));
            var second = Command(file2, "mirror/two.mp4", source1.UnitId, 1);
            await RejectAsync<InvalidOperationException>(() => service.ConfirmLegacyAssociationAsync(second with
                { Observation = second.Observation with { StorageIdentity = "changed" } }));
            source2 = await service.ConfirmLegacyAssociationAsync(second);
            await Assert.That(source2.UnitId).IsEqualTo(source1.UnitId);
            await Assert.That(source2.ResourceId != source1.ResourceId).IsTrue();
            source3 = await service.ConfirmLegacyAssociationAsync(Command(file3, "different.mp4"));
            await Assert.That(source3.UnitId != source1.UnitId).IsTrue();
            var membership = new ConfirmLibraryMembership(Guid.NewGuid(), 5, itemId, 1, library2, [file1]);
            await RejectAsync<InvalidOperationException>(() => service.ConfirmMembershipAsync(membership with { FileIds = [long.MaxValue] }));
            var included = await service.ConfirmMembershipAsync(membership);
            await Assert.That(included.OwnershipRevision).IsEqualTo(2);
            await Assert.That(await service.ConfirmMembershipAsync(membership)).IsEqualTo(included);
        }
        await using (var db = fixture.Open())
        {
            await Assert.That((await db.Set<ResourceCatalogEntry>().SingleAsync(x => x.Id == source1.ResourceId)).StorageId).IsEqualTo(storageId);
            await Assert.That((await db.Set<ResourceCatalogEntry>().SingleAsync(x => x.Id == source2.ResourceId)).StorageId).IsEqualTo(storageId2);
            await Assert.That(await db.Set<MediaLibraryItemLink>().CountAsync()).IsEqualTo(2);
            await Assert.That(await db.Set<MediaLibrarySourceLink>().CountAsync(x => x.LibraryId == library1)).IsEqualTo(3);
            await Assert.That(await db.Set<MediaLibrarySourceLink>().CountAsync(x => x.LibraryId == library2)).IsEqualTo(1);
            await Assert.That((await db.Set<MediaLibrarySourceLink>().SingleAsync(x => x.LibraryId == library2)).FileId).IsEqualTo(file1);
            await Assert.That((await db.Set<MediaWorkOwnership>().SingleAsync()).PrimaryLibraryId).IsEqualTo(library1);
            await Assert.That((await db.Set<MediaUnitProgress>().SingleAsync(x => x.UserId == 18 && x.UnitId == source1.UnitId)).PositionSeconds).IsEqualTo(350L);
            await Assert.That((await db.Set<MediaUnitProgress>().SingleAsync(x => x.UserId == 19 && x.UnitId == source2.UnitId)).PositionSeconds).IsEqualTo(15L);
            await Assert.That((await db.Set<MediaUnitProgress>().SingleAsync(x => x.UserId == 18 && x.UnitId == source3.UnitId)).PositionSeconds).IsEqualTo(84L);
            await Assert.That((await db.UserMediaFileStates.SingleAsync(x => x.UserId == 18 && x.FileId == file1)).AudioTrack).IsEqualTo("a0");
            await Assert.That((await db.UserMediaStates.SingleAsync()).Favorite).IsTrue();
            await Assert.That((await db.MediaItems.SingleAsync()).LibraryId).IsEqualTo(library1);
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(3);
            await Assert.That(await db.UserMediaFileStates.CountAsync()).IsEqualTo(3);
            await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(4);
            var audit = await db.Set<ResourceLocationHistory>().FirstAsync();
            audit.CurrentPath = "/changed";
            await RejectAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        }
    }

    [Test]
    public async Task Relational_Constraints_Prevent_Cross_Work_Source_And_Duplicate_Resource_And_Archive_Rebindings()
    {
        await using var fixture = await Fixture.CreateAsync();
        var resource = Guid.NewGuid();
        var unit = Guid.NewGuid();
        await using (var db = fixture.Open())
        {
            await db.Database.MigrateAsync();
            await DbInitializer.MigrateSchemaAsync(db, db.Database.IsNpgsql(), default);
            db.AddRange(new MediaWorkOwnership { ItemId = 11, PrimaryLibraryId = 3 },
                new MediaWorkOwnership { ItemId = 12, PrimaryLibraryId = 3 },
                new ResourceCatalogEntry { Id = resource, StorageId = 1, StorageIdentity = "S", CurrentPath = "/qa/one", ActivePathDigest = "P" },
                new MediaPlaybackUnit { Id = unit, ItemId = 11 },
                new MediaLibraryItemLink { LibraryId = 3, ItemId = 11 },
                new MediaLibraryItemLink { LibraryId = 3, ItemId = 12 },
                new MediaFileResourceLink { FileId = 21, ItemId = 11, UnitId = unit, ResourceId = resource });
            await db.SaveChangesAsync();
        }
        await using (var db = fixture.Open())
        {
            db.Add(new ResourceCatalogEntry { Id = Guid.NewGuid(), StorageId = 1, StorageIdentity = "S", CurrentPath = "/qa/one", ActivePathDigest = "P" });
            await RejectAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
        await using (var db = fixture.Open())
        {
            db.Add(new MediaLibrarySourceLink { LibraryId = 3, ItemId = 12, FileId = 21 });
            await RejectAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
        await using (var db = fixture.Open())
        {
            db.Add(new MediaFileResourceLink { FileId = 22, ItemId = 11, UnitId = unit, ResourceId = resource });
            await RejectAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
        await using (var db = fixture.Open())
        {
            db.Add(new MediaFileResourceLink { FileId = 23, ItemId = 12, UnitId = unit, ResourceId = resource });
            await RejectAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
        await using (var db = fixture.Open())
        {
            await Assert.That(await db.Set<MediaFileResourceLink>().CountAsync()).IsEqualTo(1);
            await Assert.That(await db.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(1);
            await Assert.That(await db.Set<MediaLibrarySourceLink>().CountAsync()).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Full_Backup_Restores_Graph_Keys_Evidence_And_Foreign_Key_Order()
    {
        await using var source = await Fixture.CreateAsync();
        await using var target = await Fixture.CreateAsync();
        var resource = Guid.NewGuid();
        var unit = Guid.NewGuid();
        var operation = Guid.NewGuid();
        const string phrase = "synthetic graph archive phrase";
        await using (var db = source.Open())
        {
            await db.Database.MigrateAsync();
            await DbInitializer.MigrateSchemaAsync(db, db.Database.IsNpgsql(), default);
            db.Add(new User { Id = 7, Username = "admin", PasswordHash = "synthetic-hash", CreatedAt = Now, UpdatedAt = Now });
            db.AddRange(new ResourceCatalogEntry { Id = resource, StorageId = 1, StorageIdentity = "scope", CurrentPath = "/qa/one", ActivePathDigest = "path" },
                new ResourceNativeIdentity { ResourceId = resource, Driver = "synthetic", ScopeDigest = "scope", NativeObjectDigest = "object" },
                new ResourceLocationHistory { ResourceId = resource, OperationId = operation, CurrentPath = "/qa/one", Result = "initial-observation", RecordedAt = Now },
                new ResourceDiscoveryCandidate { ResourceId = resource, LibraryId = 3, ScopeDigest = "scan", ObservedRevision = 1 },
                new MediaWorkOwnership { ItemId = 11, PrimaryLibraryId = 3 },
                new MediaLibraryItemLink { LibraryId = 3, ItemId = 11 },
                new MediaPlaybackUnit { Id = unit, ItemId = 11 },
                new MediaFileResourceLink { FileId = 21, ItemId = 11, UnitId = unit, ResourceId = resource },
                new MediaLibrarySourceLink { LibraryId = 3, ItemId = 11, FileId = 21 },
                new MediaUnitProgress { UserId = 7, UnitId = unit, PositionSeconds = 123, UpdatedAt = Now },
                new ResourceGraphReceipt { RequestId = operation, ActorId = 7, Fingerprint = "receipt", ResultJson = "{}", RecordedAt = Now },
                new ResourceIntakeQueueEntry { LibraryId=3, StorageId=1, StorageIdentity="scope", PathDigest="path", VirtualPath="/qa/one", ObservationDigest="observed", ContextDigest="context", Origin="manual_selection", LastRequestId=operation, ObservedAt=Now });
            await db.SaveChangesAsync();
        }
        byte[] archive;
        await using (var db = source.Open())
        {
            var service = new FullBackupService(db, source.Config, new BackupMaintenanceGate(), TimeProvider.System);
            using var ms = new MemoryStream();
            var manifest = await service.ExportAsync(ms, phrase);
            await Assert.That(manifest.Tables.Count(x => x.Name.StartsWith("x_resource_", StringComparison.Ordinal) && x.Rows > 0)).IsEqualTo(6);
            archive = ms.ToArray();
        }
        await using (var db = target.Open())
        {
            await db.Database.MigrateAsync();
            await DbInitializer.MigrateSchemaAsync(db, db.Database.IsNpgsql(), default);
            // Existing target has synthetic administrator, and none of the graph evidence.
            db.Add(new User { Id = 7, Username = "admin", PasswordHash = "synthetic-hash", CreatedAt = Now, UpdatedAt = Now });
            await db.SaveChangesAsync();
            var service = new FullBackupService(db, target.Config, new BackupMaintenanceGate(), TimeProvider.System);
            using var previewArchive = new MemoryStream(archive, writable: false);
            await Assert.That((await service.PreviewAsync(previewArchive, phrase)).CanRestore).IsTrue();
            var safety = Path.Combine(Path.GetTempPath(), "resource-graph-backup-" + Guid.NewGuid().ToString("N"));
            using var restoreArchive = new MemoryStream(archive, writable: false);
            await service.RestoreAsync(restoreArchive, phrase, safety);
        }
        await using (var db = target.Open())
        {
            await Assert.That((await db.Set<ResourceCatalogEntry>().SingleAsync()).Id).IsEqualTo(resource);
            await Assert.That((await db.Set<ResourceNativeIdentity>().SingleAsync()).ResourceId).IsEqualTo(resource);
            await Assert.That((await db.Set<ResourceLocationHistory>().SingleAsync()).OperationId).IsEqualTo(operation);
            await Assert.That((await db.Set<ResourceDiscoveryCandidate>().SingleAsync()).ResourceId).IsEqualTo(resource);
            await Assert.That((await db.Set<MediaWorkOwnership>().SingleAsync()).PrimaryLibraryId).IsEqualTo(3);
            await Assert.That((await db.Set<MediaLibraryItemLink>().SingleAsync()).ItemId).IsEqualTo(11);
            await Assert.That((await db.Set<MediaPlaybackUnit>().SingleAsync()).Id).IsEqualTo(unit);
            await Assert.That((await db.Set<MediaFileResourceLink>().SingleAsync()).ResourceId).IsEqualTo(resource);
            await Assert.That((await db.Set<MediaLibrarySourceLink>().SingleAsync()).FileId).IsEqualTo(21);
            await Assert.That((await db.Set<MediaUnitProgress>().SingleAsync()).PositionSeconds).IsEqualTo(123L);
            await Assert.That((await db.Set<ResourceGraphReceipt>().SingleAsync()).RequestId).IsEqualTo(operation);
            await Assert.That((await db.Set<ResourceIntakeQueueEntry>().SingleAsync()).Revision).IsEqualTo(1L);
            // Retaining the identical receipt must not allow a stale authority or source row.
            var owner = await db.Set<MediaWorkOwnership>().SingleAsync();
            owner.PrimaryLibraryId = 12; owner.Revision = 2;
            await db.SaveChangesAsync();
            var authorityService = new FullBackupService(db, target.Config, new BackupMaintenanceGate(), TimeProvider.System);
            using (var oldAuthority = new MemoryStream(archive, writable: false))
                await RejectAsync<BackupException>(() => authorityService.RestoreAsync(oldAuthority, phrase,
                    Path.Combine(Path.GetTempPath(), "resource-authority-backup-reject-" + Guid.NewGuid().ToString("N"))));
            await Assert.That((await db.Set<MediaWorkOwnership>().AsNoTracking().SingleAsync()).PrimaryLibraryId).IsEqualTo(12L);
            await Assert.That((await db.Set<MediaWorkOwnership>().AsNoTracking().SingleAsync()).Revision).IsEqualTo(2L);
            await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(1);
            // A known older archive cannot erase a subsequent candidate revision.
            var queue=await db.Set<ResourceIntakeQueueEntry>().SingleAsync(); queue.Revision=2; queue.ObservationDigest="reobserved";
            await db.SaveChangesAsync();
            var queueService=new FullBackupService(db,target.Config,new BackupMaintenanceGate(),TimeProvider.System);
            using(var oldQueue=new MemoryStream(archive,writable:false)) await RejectAsync<BackupException>(()=>queueService.RestoreAsync(oldQueue,phrase,Path.Combine(Path.GetTempPath(),"resource-intake-backup-reject-"+Guid.NewGuid().ToString("N"))));
            await Assert.That((await db.Set<ResourceIntakeQueueEntry>().AsNoTracking().SingleAsync()).Revision).IsEqualTo(2L);
            // A known older archive cannot erase a subsequent graph confirmation receipt.
            var later = Guid.NewGuid();
            db.Add(new ResourceGraphReceipt { RequestId = later, ActorId = 7, Fingerprint = "new-receipt",
                ResultJson = "{}", RecordedAt = Now.AddMinutes(1) });
            await db.SaveChangesAsync();
            var service = new FullBackupService(db, target.Config, new BackupMaintenanceGate(), TimeProvider.System);
            using var oldArchive = new MemoryStream(archive, writable: false);
            await RejectAsync<BackupException>(() => service.RestoreAsync(oldArchive, phrase,
                Path.Combine(Path.GetTempPath(), "resource-graph-backup-reject-" + Guid.NewGuid().ToString("N"))));
            await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(2);
            await Assert.That(await db.Set<ResourceGraphReceipt>().AnyAsync(x => x.RequestId == later)).IsTrue();
            await Assert.That(await db.Set<ResourceLocationHistory>().CountAsync()).IsEqualTo(1);
        }
    }

    [Test]
    public async Task Primary_Metadata_Backup_Preserves_Bytes_And_Unknown_Intent_And_Disables_Pending_Writes()
    {
        await using var source = await Fixture.CreateAsync();
        await using var target = await Fixture.CreateAsync();
        var resource = Guid.NewGuid(); var sidecar = Guid.NewGuid();
        var pending = Guid.NewGuid(); var unknown = Guid.NewGuid(); var confirmation = Guid.NewGuid();
        var bytes = new byte[] { 19, 27, 31, 41 };
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        await using (var db = source.Open())
        {
            await db.Database.MigrateAsync(); await DbInitializer.MigrateSchemaAsync(db, db.Database.IsNpgsql(), default);
            db.Add(new User { Id=7, Username="admin", PasswordHash="synthetic-hash", CreatedAt=Now, UpdatedAt=Now });
            db.AddRange(new MediaWorkOwnership { ItemId=123, PrimaryLibraryId=8, Revision=5 },
                new ResourceCatalogEntry { Id=resource, StorageId=4, StorageIdentity="fixture", CurrentPath="/qa/paper.mp4", ActivePathDigest="fixture" },
                new PrimaryMetadataPolicy { LibraryId=8, Mode="manual", Revision=3 },
                new WorkMetadataRevision { ItemId=123, Revision=1, LibraryId=8, AuthorityRevision=5, PolicyRevision=3, Provider="fixture", ExternalId="a", MetadataJson="{}", CreatedAt=Now },
                new WorkMetadataRevision { ItemId=123, Revision=2, LibraryId=8, AuthorityRevision=5, PolicyRevision=3, Provider="fixture", ExternalId="a", MetadataJson="{}", CreatedAt=Now },
                new WorkMetadataAsset { ItemId=123, Revision=1, Kind="poster", Digest=digest, Bytes=bytes, Source="fixture", ContentType="image/png" },
                new WorkMetadataOperation { Id=confirmation, ItemId=123, LibraryId=8, OwnershipRevision=5, PolicyRevision=3, Source="fixture", State="awaiting_confirmation", CreatedAt=Now },
                new WorkMetadataSyncTarget { Id=sidecar, ItemId=123, ResourceId=resource, ResourceRevision=1, StorageId=4, StorageIdentity="fixture", Path="/qa/paper.nfo", PathDigest="path", Kind="nfo" },
                new WorkMetadataSyncReceipt { Id=pending, TargetId=sidecar, ItemId=123, MetadataRevision=1, AuthorityRevision=5, PolicyRevision=3, TargetRevision=1, State="pending", UpdatedAt=Now },
                new WorkMetadataSyncReceipt { Id=unknown, TargetId=sidecar, ItemId=123, MetadataRevision=2, AuthorityRevision=5, PolicyRevision=3, TargetRevision=1, State="unknown", DesiredDigest=digest, Attempts=1, UpdatedAt=Now });
            await db.SaveChangesAsync();
        }
        byte[] archive;
        await using (var db=source.Open())
        {
            using var data = new MemoryStream();
            await new FullBackupService(db,source.Config,new BackupMaintenanceGate(),TimeProvider.System).ExportAsync(data,null);
            archive=data.ToArray();
        }
        await using (var db=target.Open())
        {
            await db.Database.MigrateAsync(); await DbInitializer.MigrateSchemaAsync(db,db.Database.IsNpgsql(),default);
            db.Add(new User { Id=7, Username="admin", PasswordHash="synthetic-hash", CreatedAt=Now, UpdatedAt=Now });
            await db.SaveChangesAsync();
            var service=new FullBackupService(db,target.Config,new BackupMaintenanceGate(),TimeProvider.System);
            using var data=new MemoryStream(archive,writable:false);
            await service.RestoreAsync(data,null,Path.Combine(Path.GetTempPath(),"primary-metadata-restore-"+Guid.NewGuid().ToString("N")));
            var restoredTarget=await db.Set<WorkMetadataSyncTarget>().AsNoTracking().SingleAsync();
            await Assert.That(restoredTarget.Enabled).IsFalse(); await Assert.That(restoredTarget.Revision).IsEqualTo(2L);
            await Assert.That((await db.Set<WorkMetadataOperation>().SingleAsync()).State).IsEqualTo("superseded");
            await Assert.That((await db.Set<WorkMetadataSyncReceipt>().SingleAsync(x=>x.Id==pending)).State).IsEqualTo("superseded");
            var originalUnknown=await db.Set<WorkMetadataSyncReceipt>().AsNoTracking().SingleAsync(x=>x.Id==unknown);
            await Assert.That(originalUnknown.State).IsEqualTo("unknown"); await Assert.That(originalUnknown.Attempts).IsEqualTo(1);
            await Assert.That((await db.Set<WorkMetadataAsset>().SingleAsync()).Bytes.SequenceEqual(bytes)).IsTrue();
            await Assert.That(await db.Set<WorkMetadataRevision>().CountAsync()).IsEqualTo(2);
            using var older=new MemoryStream(archive,writable:false);
            await RejectAsync<BackupException>(()=>service.RestoreAsync(older,null,Path.Combine(Path.GetTempPath(),"primary-metadata-old-"+Guid.NewGuid().ToString("N"))));
            await Assert.That((await db.Set<WorkMetadataSyncTarget>().AsNoTracking().SingleAsync()).Enabled).IsFalse();
            await Assert.That((await db.Set<WorkMetadataSyncReceipt>().AsNoTracking().SingleAsync(x=>x.Id==unknown)).State).IsEqualTo("unknown");
        }
    }
    [Test]
    public async Task Joined_Intake_Association_Rolls_Back_And_Commits_Queue_And_Explicit_Unit_Together()
    {
        await using var fixture=await Fixture.CreateAsync();long itemId,fileId,libId,storageId,queueId;string identity;
        await using(var db=fixture.Open())
        {
            await db.Database.MigrateAsync();var storage=new Storage {MountPath="/fixture",Driver="Local",Addition="{}",CreatedAt=Now,UpdatedAt=Now,Modified=Now};
            var library=new MediaLibrary {Name="QA",Path="/fixture/qa",Type=MediaLibraryType.Mixed,CreatedAt=Now,UpdatedAt=Now};db.AddRange(storage,library);await db.SaveChangesAsync();libId=library.Id;storageId=storage.Id;identity=MountService.ConfiguredIdentity(storageId,storage.MountPath,storage.Driver,storage.Addition);
            var item=new MediaItem {LibraryId=libId,DirectoryPath="/fixture/qa/tv",Type=MediaLibraryType.TvShow,Title="Synthetic TV",Revision=7,CreatedAt=Now,UpdatedAt=Now};db.Add(item);await db.SaveChangesAsync();itemId=item.Id;
            var file=new MediaFile {ItemId=itemId,Path="/fixture/qa/tv/e1.mp4",Size=4,Revision=2,Availability=MediaAvailability.Available,CreatedAt=Now};db.Add(file);
            var queue=new ResourceIntakeQueueEntry {LibraryId=libId,StorageId=storageId,StorageIdentity=identity,PathDigest="path",VirtualPath=file.Path,ContextDigest="context",ObservationDigest="observed",Origin="manual_selection",ObservedAt=Now,LastRequestId=Guid.NewGuid()};db.Add(queue);await db.SaveChangesAsync();fileId=file.Id;queueId=queue.Id;
        }
        var command=new ConfirmLegacyAssociation(Guid.NewGuid(),5,itemId,7,fileId,2,libId,new LegacyAssociationObservation(storageId,identity,"/fixture/qa/tv/e1.mp4",4));
        var spec=new GraphNewUnitSpec("QA edition",1,1,2);
        await using(var db=fixture.Open())
        {
            await RejectAsync<InvalidOperationException>(()=>new ResourceGraphFoundation(db).ConfirmLegacyAssociationAsync(command,joinTransaction:true,newUnit:spec));
            await using var tx=await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            await new ResourceGraphFoundation(db).ConfirmLegacyAssociationAsync(command,joinTransaction:true,newUnit:spec);
            var row=await db.Set<ResourceIntakeQueueEntry>().SingleAsync(x=>x.Id==queueId);row.Status="admitted";row.Revision++;await db.SaveChangesAsync();await tx.RollbackAsync();
        }
        await using(var db=fixture.Open())
        {
            await Assert.That(await db.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(0);await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(0);
            var row=await db.Set<ResourceIntakeQueueEntry>().SingleAsync(x=>x.Id==queueId);await Assert.That(row.Status).IsEqualTo("pending");
            await using var tx=await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var result=await new ResourceGraphFoundation(db).ConfirmLegacyAssociationAsync(command,joinTransaction:true,newUnit:spec);
            row.Status="admitted";row.Revision++;await db.SaveChangesAsync();await tx.CommitAsync();
            var unit=await db.Set<MediaPlaybackUnit>().SingleAsync(x=>x.Id==result.UnitId);await Assert.That(unit.Season).IsEqualTo(1);await Assert.That(unit.Episode).IsEqualTo(1);await Assert.That(unit.Segment).IsEqualTo(2);await Assert.That(unit.VersionLabel).IsEqualTo("QA edition");
        }
        await using(var db=fixture.Open())
        {
            await Assert.That(await db.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(1);await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(1);await Assert.That((await db.Set<ResourceIntakeQueueEntry>().SingleAsync(x=>x.Id==queueId)).Status).IsEqualTo("admitted");
        }
    }
    [Test]
    public async Task Plugin_Landing_Authorization_Claims_Are_Atomic_And_Backup_Rollback_Is_Refused()
    {
        await using var fixture=await Fixture.CreateAsync();
        Guid authorization=Guid.NewGuid(),claim=Guid.NewGuid();var pathClaim=new PluginLandingQuarantine.Claim(1,8,authorization,Guid.NewGuid(),"/qa/held.mp4",new string('A',64));
        byte[] before,after;Guid review=Guid.NewGuid();
        using(var db=fixture.Open())
        {
            await db.Database.MigrateAsync(); await DbInitializer.MigrateSchemaAsync(db,db.Database.IsNpgsql(),default);
            db.Add(new User{Id=1,Username="admin",PasswordHash="synthetic",CreatedAt=Now,UpdatedAt=Now});
            await db.SaveChangesAsync();
            using var old=new MemoryStream();
            await new FullBackupService(db,fixture.Config,new BackupMaintenanceGate()).ExportAsync(old,null);
            before=old.ToArray();
            await using(var tx=await db.Database.BeginTransactionAsync())
            {
                db.AddRange(
                    new ResourceGraphReceipt{RequestId=authorization,ActorId=1,Fingerprint=new string('A',64),RecordedAt=Now,
                        ResultJson="""{"Kind":"plugin-landing-authorized-v1","State":"authorized_not_transferred"}"""},
                    new ResourceGraphReceipt{RequestId=claim,ActorId=1,Fingerprint=new string('B',64),RecordedAt=Now,
                        ResultJson="""{"Kind":"plugin-landing-authorized-v1","State":"authorized_not_transferred"}"""});
                db.Add(PluginLandingQuarantine.Seal(pathClaim,Now));
                db.Add(new ResourceGraphReceipt{RequestId=review,ActorId=1,Fingerprint=new string('D',64),RecordedAt=Now,ResultJson="""{"Kind":"plugin-landing-review-queued-v1","State":"isolated_pending_review"}"""});
                db.Add(new ResourceIntakeQueueEntry{LibraryId=8,StorageId=4,StorageIdentity="fixture",PathDigest="synthetic-path",VirtualPath=pathClaim.TargetPath,ObservationDigest="synthetic-observation",ContextDigest="synthetic-context",Origin="plugin_landing_review",Size=4,ObservationState="unindexed_review",ObservedAt=Now,LastRequestId=review});
                await db.SaveChangesAsync();await tx.CommitAsync();
            }
            using var saved=new MemoryStream();
            await new FullBackupService(db,fixture.Config,new BackupMaintenanceGate()).ExportAsync(saved,null);
            after=saved.ToArray();
        }
        using(var db=fixture.Open())
        {
            db.Add(new ResourceGraphReceipt{RequestId=claim,ActorId=1,Fingerprint=new string('C',64),RecordedAt=Now,ResultJson="{}"});
            await RejectAsync<DbUpdateException>(()=>db.SaveChangesAsync());
        }
        using(var db=fixture.Open())
        {
            using var prior=new MemoryStream(before,false);
            await RejectAsync<BackupException>(()=>new FullBackupService(db,fixture.Config,new BackupMaintenanceGate()).RestoreAsync(prior,null,null));
            await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(4);
            var queued=await db.Set<ResourceIntakeQueueEntry>().AsNoTracking().SingleAsync();
            await Assert.That(queued.Origin).IsEqualTo("plugin_landing_review");await Assert.That(queued.Status).IsEqualTo("pending");await Assert.That(queued.LastRequestId).IsEqualTo(review);
            await Assert.That(await PluginLandingQuarantine.BlocksRootAsync(db,null,"/qa",default)).IsTrue();
            await Assert.That(await PluginLandingQuarantine.BlocksRootAsync(db,null,"/other",default)).IsFalse();
        }
        await using var imported=await Fixture.CreateAsync();
        using(var db=imported.Open())
        {
            await db.Database.MigrateAsync(); await DbInitializer.MigrateSchemaAsync(db,db.Database.IsNpgsql(),default);using var saved=new MemoryStream(after,false);
            await new FullBackupService(db,imported.Config,new BackupMaintenanceGate()).RestoreAsync(saved,null,null);
            await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(4);
            var queued=await db.Set<ResourceIntakeQueueEntry>().AsNoTracking().SingleAsync();
            await Assert.That(queued.Origin).IsEqualTo("plugin_landing_review");await Assert.That(queued.Status).IsEqualTo("pending");await Assert.That(queued.LastRequestId).IsEqualTo(review);
            await Assert.That(await PluginLandingQuarantine.BlocksRootAsync(db,null,"/qa",default)).IsTrue();
            await Assert.That(await PluginLandingQuarantine.BlocksRootAsync(db,null,"/other",default)).IsFalse();
        }
    }

    [Test]
    public async Task Admitted_Isolated_Resource_Candidate_And_Path_Claim_Cannot_Be_Rolled_Back()
    {
        // Provider-level backup contract; native/HTTP admission is independently exercised in the Windows fixture.
        await using var fixture=await Fixture.CreateAsync();byte[] before,after;var request=Guid.NewGuid();var resourceId=Guid.NewGuid();var reviewId=Guid.NewGuid();
        var claim=new PluginLandingQuarantine.Claim(1,8,Guid.NewGuid(),Guid.NewGuid(),"/qa/landed.mp4",new string('A',64));
        using(var db=fixture.Open())
        {
            await db.Database.MigrateAsync();await DbInitializer.MigrateSchemaAsync(db,db.Database.IsNpgsql(),default);
            db.Add(new User{Id=1,Username="admin",PasswordHash="synthetic",CreatedAt=Now,UpdatedAt=Now});
            db.Add(PluginLandingQuarantine.Seal(claim,Now));
            db.Add(new ResourceGraphReceipt{RequestId=reviewId,ActorId=1,Fingerprint=new string('B',64),ResultJson="""{"Kind":"plugin-landing-review-queued-v1","State":"isolated_pending_review"}""",RecordedAt=Now});
            var q=new ResourceIntakeQueueEntry{LibraryId=8,StorageId=4,StorageIdentity="fixture",PathDigest="synthetic-path",VirtualPath=claim.TargetPath,ObservationDigest="synthetic-observation",ContextDigest="synthetic-context",Origin="plugin_landing_review",Size=4,ObservationState="unindexed_review",ObservedAt=Now,LastRequestId=reviewId};db.Add(q);await db.SaveChangesAsync();
            using(var old=new MemoryStream()){await new FullBackupService(db,fixture.Config,new BackupMaintenanceGate()).ExportAsync(old,null);before=old.ToArray();}
            await using(var tx=await db.Database.BeginTransactionAsync())
            {
                db.AddRange(new ResourceCatalogEntry{Id=resourceId,StorageId=4,StorageIdentity="fixture",CurrentPath=claim.TargetPath,ActivePathDigest="synthetic-path",Size=4,Availability="isolated_candidate"},
                    new ResourceNativeIdentity{ResourceId=resourceId,Driver="Local:NTFS",ScopeDigest=new string('C',64),NativeObjectDigest=new string('D',64)},
                    new ResourceLocationHistory{ResourceId=resourceId,OperationId=request,CurrentPath=claim.TargetPath,Result="plugin-candidate-admitted",RecordedAt=Now},
                    new ResourceDiscoveryCandidate{LibraryId=8,ResourceId=resourceId,ScopeDigest="synthetic-context",ObservedRevision=1,Status="isolated_pending"},
                    new ResourceGraphReceipt{RequestId=request,ActorId=1,Fingerprint=new string('E',64),ResultJson="""{"Kind":"plugin-landing-candidate-admitted-v1","State":"isolated_resource_candidate"}""",RecordedAt=Now});
                q.Status="admitted";q.Revision++;q.LastRequestId=request;await db.SaveChangesAsync();await tx.CommitAsync();
            }
            using(var saved=new MemoryStream()){await new FullBackupService(db,fixture.Config,new BackupMaintenanceGate()).ExportAsync(saved,null);after=saved.ToArray();}
        }
        async Task Verify(OpenListDbContext db)
        {
            var resource=await db.Set<ResourceCatalogEntry>().AsNoTracking().SingleAsync();await Assert.That(resource.Id).IsEqualTo(resourceId);
            await Assert.That(resource.Availability).IsEqualTo("isolated_candidate");await Assert.That((await db.Set<ResourceDiscoveryCandidate>().AsNoTracking().SingleAsync()).Status).IsEqualTo("isolated_pending");
            await Assert.That(await db.Set<ResourceNativeIdentity>().CountAsync()).IsEqualTo(1);await Assert.That(await db.Set<ResourceLocationHistory>().CountAsync()).IsEqualTo(1);
            var queued=await db.Set<ResourceIntakeQueueEntry>().AsNoTracking().SingleAsync();await Assert.That(queued.Status).IsEqualTo("admitted");await Assert.That(queued.Revision).IsEqualTo(2L);await Assert.That(queued.LastRequestId).IsEqualTo(request);
            await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(3);await Assert.That(await PluginLandingQuarantine.MatchesAsync(db,claim,default)).IsTrue();
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(0);await Assert.That(await db.Set<MediaFileResourceLink>().CountAsync()).IsEqualTo(0);
        }
        using(var db=fixture.Open())
        {
            using var old=new MemoryStream(before,false);bool refused=false;
            try{await new FullBackupService(db,fixture.Config,new BackupMaintenanceGate()).RestoreAsync(old,null,null);}
            catch(BackupException ex){refused=ex.Message.Contains("Resource graph restore refused",StringComparison.Ordinal);}
            await Assert.That(refused).IsTrue();await Verify(db);
        }
        await using var imported=await Fixture.CreateAsync();using(var db=imported.Open())
        {
            await db.Database.MigrateAsync();await DbInitializer.MigrateSchemaAsync(db,db.Database.IsNpgsql(),default);using var saved=new MemoryStream(after,false);
            await new FullBackupService(db,imported.Config,new BackupMaintenanceGate()).RestoreAsync(saved,null,null);await Verify(db);
        }
    }

    [Test]
    public async Task Reader_Grant_Migration_And_Backup_Rejects_Revision_Rollback_And_Disables_Imported_Allow()
    {
        await using var source=await Fixture.CreateAsync();
        byte[] archive;
        await using(var db=source.Open())
        {
            var previous=db.Database.GetMigrations().TakeWhile(x=>!x.EndsWith("_MediaGraphConsumerAcl")).Last();
            await db.GetService<IMigrator>().MigrateAsync(previous);
            await db.Database.MigrateAsync();
            await DbInitializer.MigrateSchemaAsync(db,db.Database.IsNpgsql(),default);
            await Assert.That(await db.Set<MediaGraphConsumerGrant>().CountAsync()).IsEqualTo(0);
            db.Add(new User{Id=7,Username="admin",PasswordHash="synthetic",CreatedAt=Now,UpdatedAt=Now});
            db.Add(new MediaGraphConsumerGrant{UserId=7,LibraryId=4,Allowed=true,Revision=1,ChangedBy=7,ChangedAt=Now});
            await db.SaveChangesAsync();
            using var output=new MemoryStream();
            await new FullBackupService(db,source.Config,new BackupMaintenanceGate()).ExportAsync(output,null);
            archive=output.ToArray();
        }
        await using var target=await Fixture.CreateAsync();
        await using(var db=target.Open())
        {
            await db.Database.MigrateAsync();
            await DbInitializer.MigrateSchemaAsync(db,db.Database.IsNpgsql(),default);
            using var input=new MemoryStream(archive,false);
            var service=new FullBackupService(db,target.Config,new BackupMaintenanceGate());
            await service.RestoreAsync(input,null,null);
            var grant=await db.Set<MediaGraphConsumerGrant>().AsNoTracking().SingleAsync();
            await Assert.That(grant.Allowed).IsFalse();
            await Assert.That(grant.Revision).IsEqualTo(2L);
            using var old=new MemoryStream(archive,false);
            await RejectAsync<BackupException>(()=>service.RestoreAsync(old,null,null));
        }
        await using(var db=target.Open())
        {
            var grant=await db.Set<MediaGraphConsumerGrant>().AsNoTracking().SingleAsync();
            await Assert.That(grant.Allowed).IsFalse();
            await Assert.That(grant.Revision).IsEqualTo(2L);
        }
    }

    private sealed class Fixture(string path, string? pg, string? schema, string? fullPg) : IAsyncDisposable
    {
        public static async Task<Fixture> CreateAsync()
        {
            var pg = Environment.GetEnvironmentVariable("OPENLIST_TEST_EMPTY_POSTGRES");
            if (string.IsNullOrEmpty(pg)) return new Fixture(Path.Combine(Path.GetTempPath(), "resource-graph-" + Guid.NewGuid().ToString("N") + ".db"), null, null, null);
            var schema = "rg_" + Guid.NewGuid().ToString("N");
            await using var connection = new Npgsql.NpgsqlConnection(pg);
            await connection.OpenAsync();
            await using var create = new Npgsql.NpgsqlCommand("CREATE SCHEMA " + schema, connection);
            await create.ExecuteNonQueryAsync();
            return new Fixture("", new Npgsql.NpgsqlConnectionStringBuilder(pg) { SearchPath = schema }.ConnectionString, schema, pg);
        }

        public DatabaseConfig Config => new() { Type = pg == null ? "sqlite" : "postgres" };

        public OpenListDbContext Open()
        {
            var builder = new DbContextOptionsBuilder<OpenListDbContext>();
            if (pg == null) builder.UseSqlite("Data Source=" + path, o => o.MigrationsAssembly("OpenList.Migrations.Sqlite"));
            else builder.UseNpgsql(pg, o => o.MigrationsAssembly("OpenList.Migrations.Postgres"));
            return new OpenListDbContext(builder.Options, new DatabaseConfig { Type = pg == null ? "sqlite" : "postgres" });
        }

        public async ValueTask DisposeAsync()
        {
            if (fullPg != null)
            {
                await using var connection = new Npgsql.NpgsqlConnection(fullPg);
                await connection.OpenAsync();
                await using var drop = new Npgsql.NpgsqlCommand("DROP SCHEMA " + schema + " CASCADE", connection);
                await drop.ExecuteNonQueryAsync();
                return;
            }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-shm", "-wal" })
                if (File.Exists(path + suffix)) File.Delete(path + suffix);
        }
    }
}
