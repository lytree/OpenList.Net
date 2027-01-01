using Microsoft.EntityFrameworkCore;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class DirectoryManagementCompatibilityTests
{
    [Test]
    public async Task Existing_ordinary_fileless_work_never_uses_new_directory_derivation()
    {
        await StandaloneWorkOriginFoundationTests.WithFixture(async (open, pg) =>
        {
            await using var db=open("__EFMigrationsHistory");
            await db.Database.MigrateAsync();
            var lib=new MediaLibrary { Name="synthetic directory library", Path="/c3-synthetic" };
            db.Add(lib);
            await db.SaveChangesAsync();
            var ordinary=new MediaItem {LibraryId=lib.Id, Title="ordinary fileless",DirectoryPath="/c3-synthetic/original"};
            var neighbor=new MediaItem {LibraryId=lib.Id, Title="ordinary adjacent",DirectoryPath="/c3-synthetic/neighbor"};
            db.AddRange(ordinary,neighbor);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var existing=await db.MediaItems.AsNoTracking().SingleAsync(i=>i.Id==ordinary.Id);
            const string observed="/c3-synthetic/other/observed.mkv";
            // Choosing a known existing directory-origin work uses its real stored
            // directory even without files. Only a genuinely absent work can use
            // the observed file's parent, and that calculation is not authority.
            await Assert.That(DirectoryWork.IntakeDirectory(existing,observed)).IsEqualTo(existing.DirectoryPath);
            await Assert.That(DirectoryWork.IntakeDirectory(null,observed)).IsEqualTo("/c3-synthetic/other");
            await Assert.That(DirectoryWork.IntakeDirectory(null,"malformed-observation")).IsNull();
            await Assert.That(DirectoryWork.IntakeDirectory(existing,neighbor.DirectoryPath+"/file.mkv")).IsEqualTo(existing.DirectoryPath);
            await Assert.That(await db.MediaItems.IgnoreQueryFilters().CountAsync()).IsEqualTo(2);
            await Assert.That(await db.MediaFiles.IgnoreQueryFilters().CountAsync()).IsEqualTo(0);
            await Assert.That(await db.MediaItems.IgnoreQueryFilters().CountAsync(i=>i.WorkOrigin!=MediaWorkOrigin.Directory)).IsEqualTo(0);
            Console.WriteLine($"PASS { (pg ? "PostgreSQL" : "SQLite") }: real ordinary fileless identity selects its stored directory, new-directory derivation remains separate; zero file/binding writes.");
        });
    }
}
