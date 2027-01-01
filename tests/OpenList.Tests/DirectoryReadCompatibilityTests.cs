using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Services;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class DirectoryReadCompatibilityTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Ordinary_root_directory_no_file_missing_private_and_neighbor_read_contract_stays_intact()
    {
        await StandaloneWorkOriginFoundationTests.WithFixture(async (open, pg) =>
        {
            await using var db = open("__EFMigrationsHistory");
            await db.Database.MigrateAsync();
            var publicRoot = new MediaLibrary { Path = "/", Name = "ordinary root" };
            var priv = new MediaLibrary { Path = "/c2-private", Name = "ordinary private", Private = true };
            db.AddRange(publicRoot, priv);
            await db.SaveChangesAsync();
            MediaItem Item(long library,string title,string path) => new()
                { LibraryId = library, Title = title, DirectoryPath = path, CreatedAt = Now, UpdatedAt = Now };
            var fileless = Item(publicRoot.Id,"ordinary catalog only","/c2-public/c2fileless");
            var missing = Item(publicRoot.Id,"ordinary historical missing","/c2-public/c2missing");
            var regular = Item(publicRoot.Id,"ordinary adjacent playable","/c2-public/neighbor");
            var hidden = Item(priv.Id,"private c2secret","/c2-private/c2secret");
            db.AddRange(fileless,missing,regular,hidden);
            await db.SaveChangesAsync();
            db.AddRange(new MediaFile {ItemId=missing.Id,Path=missing.DirectoryPath+"/historical.mkv",Availability=MediaAvailability.Missing,Size=11,CreatedAt=Now},
                new MediaFile {ItemId=regular.Id,Path=regular.DirectoryPath+"/present.mkv",Availability=MediaAvailability.Available,Size=22,CreatedAt=Now},
                new MediaFile {ItemId=hidden.Id,Path=hidden.DirectoryPath+"/secret.mkv",Availability=MediaAvailability.Available,Size=33,CreatedAt=Now});
            const long userId=7;
            db.AddRange(new UserMediaState {UserId=userId,ItemId=fileless.Id,Favorite=true,UpdatedAt=Now},
                new UserMediaState {UserId=userId,ItemId=missing.Id,ProgressSeconds=18,UpdatedAt=Now},
                new UserMediaState {UserId=userId,ItemId=regular.Id,ProgressSeconds=12,UpdatedAt=Now});
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var user = new User { Id = userId, Username = "synthetic reader" };
            var guest = new User { Id = 0 };
            var libraries = new MediaLibraryService(db);
            var catalog = new MediaCatalogService(db, libraries);
            // Exercise the currently supported root display and legacy root="/"
            // branch; ordinary metadata-only rows with real directories stay visible.
            db.FilterMediaDisplay = true;
            const string originPredicate = "\"WorkOrigin\"\\s*=\\s*0";
            await Assert.That(System.Text.RegularExpressions.Regex.IsMatch(db.MediaItems.ToQueryString(),originPredicate)).IsTrue();
            await Assert.That(System.Text.RegularExpressions.Regex.IsMatch(db.MediaItems.IgnoreQueryFilters().ToQueryString(),originPredicate)).IsFalse();
            await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(4);
            await Assert.That(await db.MediaItems.IgnoreQueryFilters().CountAsync()).IsEqualTo(4);
            await Assert.That(await db.MediaItems.IgnoreQueryFilters().CountAsync(i=>i.WorkOrigin!=MediaWorkOrigin.Directory)).IsEqualTo(0);
            await Assert.That(await libraries.CanSeeItemAsync(guest,fileless)).IsTrue();
            await Assert.That(await libraries.CanSeeItemAsync(guest,hidden)).IsFalse();
            await Assert.That(libraries.CanSeeItem(user,missing)).IsTrue();
            await Assert.That(libraries.CanSeeItem(user,fileless)).IsTrue();

            var list=await libraries.ListItemsAsync(new MediaItemQuery {PerPage=50},guest);
            await Assert.That(list.Code).IsEqualTo(200);
            await Assert.That(list.Data!.Total).IsEqualTo(3);
            await Assert.That(list.Data.Content.Select(i=>i.Id).Order()).IsEquivalentTo(new[]{fileless.Id,missing.Id,regular.Id}.Order());
            var favorite=await libraries.ListItemsAsync(new MediaItemQuery {State="favorite",PerPage=50},user);
            await Assert.That(favorite.Data!.Content.Single().Id).IsEqualTo(fileless.Id);
            var detail=await libraries.GetItemAsync(fileless.Id,guest);
            await Assert.That(detail.Code).IsEqualTo(200);
            var dto=JsonSerializer.SerializeToElement(detail.Data);
            await Assert.That(dto.GetProperty("directory_path").GetString()).IsEqualTo(fileless.DirectoryPath);
            await Assert.That(dto.EnumerateObject().Any(p=>p.Name.Contains("origin",StringComparison.OrdinalIgnoreCase)&&p.Name.Contains("work",StringComparison.OrdinalIgnoreCase))).IsFalse();
            await Assert.That((await libraries.GetItemAsync(missing.Id,guest)).Code).IsEqualTo(200);
            await Assert.That((await libraries.GetItemAsync(hidden.Id,guest)).Code).IsEqualTo(404);
            await Assert.That((await libraries.ListItemFilesAsync(fileless.Id,user)).Data!.Count).IsEqualTo(0);
            await Assert.That((await libraries.ListItemFilesAsync(missing.Id,user)).Data!.Count).IsEqualTo(0);
            await Assert.That((await libraries.ListItemFilesAsync(regular.Id,user)).Data!.Single().ItemId).IsEqualTo(regular.Id);
            await Assert.That((await libraries.ListItemFilesAsync(hidden.Id,guest)).Code).IsEqualTo(404);

            var home=await catalog.GetHomeAsync(20,user);
            await Assert.That(home.Code).IsEqualTo(200);
            await Assert.That(home.Data!.RecentlyFavorited.Single().Id).IsEqualTo(fileless.Id);
            await Assert.That(home.Data.ContinueWatching.Select(i=>i.Id).Contains(missing.Id)).IsFalse();
            await Assert.That(home.Data.ContinueWatching.Select(i=>i.Id).Contains(regular.Id)).IsTrue();
            var stats=await catalog.GetStatsAsync(null,user);
            await Assert.That(stats.Data!.ItemCount).IsEqualTo(4);
            await Assert.That(stats.Data.FavoriteCount).IsEqualTo(1);
            var guestStats=await catalog.GetStatsAsync(null,guest);
            await Assert.That(guestStats.Data!.ItemCount).IsEqualTo(3);
            var facets=await catalog.GetFacetsAsync(null,guest);
            await Assert.That(facets.Data!.Total).IsEqualTo(3);
            var search=await catalog.SearchAsync("c2fileless",20,guest);
            await Assert.That(search.Data!.Items.Single().Id).IsEqualTo(fileless.Id);
            await Assert.That((await catalog.SearchAsync("c2secret",20,guest)).Data!.Items.Count).IsEqualTo(0);
            await Assert.That(await db.UserMediaStates.CountAsync(s=>s.UserId==userId)).IsEqualTo(3);
            await Assert.That(await db.MediaFiles.IgnoreQueryFilters().CountAsync(f=>f.ItemId==missing.Id&&f.Availability==MediaAvailability.Missing)).IsEqualTo(1);
            Console.WriteLine($"PASS { (pg ? "PostgreSQL" : "SQLite") }: current directory-only read filter, root/guest/private, ordinary no-file + Missing histories, list/detail/files/search/home/facets/stats and existing DTO preserved.");
        });
    }
}
