using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Backup;
using OpenList.Core.Configuration;
using OpenList.Media.Domain;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class MediaRootCanonicalTests
{
    [Test]
    public async Task Bound_Canonical_Items_Are_Visible_Only_To_Current_Owner_And_Keep_Ids()
    {
        await using var factory = new TestWebAppFactory();
        using var owner = factory.CreateClient();
        using var other = factory.CreateClient();
        using var guest = factory.CreateClient();
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("primary/primary.mp4", [2,3]);
        await factory.WriteFileAsync("extra/a.mp4", [1,2,3,4,5]);
        await factory.WriteFileAsync("extra/b.mp4", [6,7,8]);
        var pass = Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("canonicalOwner", pass);
        await factory.SeedUserAsync("canonicalOther", pass);
        async Task<JsonElement> Api(string path, object? body=null, int code=200, HttpClient? client=null)
        {
            client ??= owner;
            using var response = body == null ? await client.GetAsync("/api/"+path) : await client.PostAsJsonAsync("/api/"+path,body);
            response.EnsureSuccessStatusCode();
            var json=await response.Content.ReadFromJsonAsync<JsonElement>();
            await Assert.That(json.GetProperty("code").GetInt32()).IsEqualTo(code);
            return json.TryGetProperty("data", out var data) ? data : default;
        }
        foreach(var (client, name) in new[] {(owner,"canonicalOwner"),(other,"canonicalOther")})
        {
            var login=await Api("auth/login",new {username=name,password=pass},client:client);
            client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",login.GetProperty("token").GetString());
        }
        const string libs="media/manage/library/libraries";
        var lib=await Api(libs,new {name="Canonical",path="/test/primary",type=2,auto_scan=false,@private=true});
        var id=lib.GetProperty("id").GetInt64();
        var root=libs+"/"+id+"/roots";
        var draft=await Api(root+"/preview",new {paths=new[]{"/test/extra"}});
        var staged=await Api(root+"/confirm",new {previewId=draft.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var draftId=staged.GetProperty("drafts")[0].GetProperty("id").GetInt64();
        var reservation=root+"/"+draftId+"/reservation";
        var reserve=await Api(reservation+"/preview",new {action="reserve"});
        await Api(reservation+"/confirm",new {previewId=reserve.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var pilot=root+"/"+draftId+"/pilot";
        async Task<string> Index()
        {
            var preview=await Api(pilot+"/preview",new {});
            var grant=await Api(pilot+"/confirm",new {previewId=preview.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
            return grant.GetProperty("generation").GetString()!;
        }
        async Task ScanPrimary()
        {
            await Api(libs+"/"+id+"/scan",new {});
            for(var n=0;n<100;n++)
            {
                var progress=await Api(libs+"/"+id+"/scan");
                var state=progress.GetProperty("state").GetString();
                if(state=="completed") return;
                if(state=="failed") throw new Exception("primary scan failed: "+progress);
                await Task.Delay(100);
            }
            throw new TimeoutException("primary scan");
        }
        var normal="media/items?library_id="+id+"&sort=title";
        var browse="media/libraries/"+id+"/additional-sources";
        await ScanPrimary();
        var primary=(await Api(normal)).GetProperty("content")[0].GetProperty("id").GetInt64();
        var gen=await Index();
        await Api(pilot+"/canonical",new {generation=gen},409,other);
        await Assert.That((await Api(normal)).GetProperty("total").GetInt32()).IsEqualTo(1);
        await Assert.That((await Api(pilot+"/canonical",new {generation=gen})).GetProperty("canonical").GetBoolean()).IsTrue();
        await Api(pilot+"/canonical",new {generation=gen}); // idempotent
        var rows=(await Api(normal)).GetProperty("content").EnumerateArray().ToArray();
        await Assert.That(rows.Length).IsEqualTo(3);
        var posted=await Api("media/items/query",new {library_id=id,keyword="a",sort="title"});
        await Assert.That(posted.GetProperty("content").EnumerateArray().Any(i=>i.GetProperty("directory_path").GetString()=="/test/extra/a.mp4")).IsTrue();
        var denied=await Api("media/items/query",new {library_id=id,keyword="a"},client:other);
        await Assert.That(denied.GetProperty("content").EnumerateArray().Any(i=>i.GetProperty("directory_path").GetString()=="/test/extra/a.mp4")).IsFalse();
        await Assert.That((await Api(normal,client:other)).GetProperty("total").GetInt32()).IsEqualTo(1);
        await Api(normal,code:404,client:guest);
        await Assert.That((await Api(browse)).GetArrayLength()).IsEqualTo(0);
        var a=rows.Single(r=>r.GetProperty("directory_path").GetString()=="/test/extra/a.mp4");
        var aid=a.GetProperty("id").GetInt64();
        await Assert.That(a.GetProperty("additional_read_only").GetBoolean()).IsTrue();
        await Api("media/items/"+aid,code:404,client:other);
        await Api("media/items/"+aid,code:404,client:guest);
        var afiles=await Api("media/items/"+aid+"/files");
        var fid=afiles[0].GetProperty("id").GetInt64();
        await Assert.That(afiles.GetArrayLength()).IsEqualTo(1);
        await Api("media/items/"+aid+"/files",code:404,client:other);
        await Api("media/items/"+aid+"/state",new {favorite=true},404,other);
        var stream="/api/media/items/"+aid+"/stream?file="+Uri.EscapeDataString("/test/extra/a.mp4");
        using(var range=new HttpRequestMessage(HttpMethod.Get,stream))
        {
            range.Headers.Range=new RangeHeaderValue(1,3);
            using var res=await owner.SendAsync(range);
            await Assert.That(res.StatusCode).IsEqualTo(HttpStatusCode.PartialContent);
            await Assert.That((await res.Content.ReadAsByteArrayAsync()).SequenceEqual(new byte[]{2,3,4})).IsTrue();
        }
        using(var res=await other.GetAsync(stream)) await Assert.That(res.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using(var res=await guest.GetAsync(stream)) await Assert.That(res.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(1);
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(1);
            var bound=await db.MediaFiles.IgnoreQueryFilters().SingleAsync(f=>f.Id==fid);
            var work=await db.MediaItems.IgnoreQueryFilters().SingleAsync(i=>i.Id==aid);
            await Assert.That(work.WorkOrigin).IsEqualTo(MediaWorkOrigin.Directory);
            await Assert.That(work.DirectoryPath).IsEqualTo("/test/extra/a.mp4");
            await Assert.That(bound.ItemId).IsEqualTo(work.Id);
            await Assert.That(bound.SourceRootDraftId).IsEqualTo(draftId);
            await Assert.That(bound.SourceRootGeneration).IsEqualTo(gen);
            await Assert.That(bound.ScrapeEnabled).IsFalse();
            await Assert.That(await db.UserMediaStates.CountAsync()).IsEqualTo(0);
            var prior=db.Database.GetMigrations().Last(m=>m.EndsWith("_AddMediaRootPilotIndex",StringComparison.Ordinal));
            bool refused=false;
            try { await db.GetService<IMigrator>().MigrateAsync(prior); }
            catch(System.Data.Common.DbException ex)
            {
                refused=ex is Npgsql.PostgresException pg && pg.SqlState=="P0001" &&
                    pg.MessageText.Contains("Clear additional-root canonical identities",StringComparison.Ordinal) ||
                    ex is Microsoft.Data.Sqlite.SqliteException sqlite && sqlite.SqliteErrorCode==19;
            }
            await Assert.That(refused).IsTrue();
            db.ChangeTracker.Clear();
            // A newer empty watch-generation migration may already have rolled back.
            await db.Database.MigrateAsync();
            await Assert.That(await db.MediaFiles.IgnoreQueryFilters().AnyAsync(f=>f.Id==fid && f.SourceRootDraftId==draftId)).IsTrue();
        }
        // Arbitrary historical rows under this reservation must never turn into trusted
        // canonical records or let a stale proof reveal the legitimate ones.
        long foreignId;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var foreign=new MediaItem { LibraryId=id, DirectoryPath="/test/extra/foreign.mp4", Title="Foreign",
                Type=MediaLibraryType.Movie, CreatedAt=DateTimeOffset.UtcNow, UpdatedAt=DateTimeOffset.UtcNow };
            db.MediaItems.Add(foreign);
            await db.SaveChangesAsync();
            foreignId=foreign.Id;
        }
        await Assert.That((await Api(normal)).GetProperty("total").GetInt32()).IsEqualTo(1);
        await Api(pilot+"/canonical",new {generation=gen},409);
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.MediaItems.IgnoreQueryFilters().Where(i=>i.Id==foreignId).ExecuteDeleteAsync();
        }
        // Primary scan does not alter additional-source rows or consume root permission.
        await ScanPrimary();
        await Assert.That((await Api("media/items/"+aid+"/files"))[0].GetProperty("id").GetInt64()).IsEqualTo(fid);
        using var archive=new MemoryStream();
        await using (var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var config=new DatabaseConfig { Type=db.Database.IsNpgsql()?"postgres":"sqlite" };
            await new FullBackupService(db,config,new BackupMaintenanceGate()).ExportAsync(archive,null);
        }
        archive.Position=0;
        await using (var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var config=new DatabaseConfig { Type=db.Database.IsNpgsql()?"postgres":"sqlite" };
            await new FullBackupService(db,config,new BackupMaintenanceGate()).RestoreAsync(archive,null,null);
            await Assert.That(await db.MediaItems.IgnoreQueryFilters().CountAsync(i=>i.SourceRootDraftId==draftId)).IsEqualTo(2);
        }
        await Assert.That((await Api(normal)).GetProperty("total").GetInt32()).IsEqualTo(1);
        using(var res=await owner.GetAsync(stream)) await Assert.That(res.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Api(reservation+"/preview",new {action="release"},409);
        File.Delete(factory.ResolvePath("extra/b.mp4"));
        var newGen=await Index();
        await Api(pilot+"/canonical",new {generation=gen},409);
        await Api(pilot+"/canonical",new {generation=newGen});
        var again=(await Api(normal)).GetProperty("content").EnumerateArray().ToArray();
        await Assert.That(again.Length).IsEqualTo(2);
        await Assert.That(again.Any(i=>i.GetProperty("id").GetInt64()==primary)).IsTrue();
        await Assert.That(again.Any(i=>i.GetProperty("id").GetInt64()==aid)).IsTrue();
        await Assert.That((await Api("media/items/"+aid+"/files"))[0].GetProperty("id").GetInt64()).IsEqualTo(fid);
        await Api(pilot+"/disable",new {});
        await Assert.That((await Api(normal)).GetProperty("total").GetInt32()).IsEqualTo(1);
        await Api(reservation+"/preview",new {action="release"},409);
        await Api(pilot+"/canonical/clear",new {},409,other);
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var uid=await db.Users.Where(u=>u.Username=="canonicalOwner").Select(u=>u.Id).SingleAsync();
            db.UserMediaStates.Add(new UserMediaState { UserId=uid, ItemId=aid, Favorite=true, UpdatedAt=DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        await Api(pilot+"/canonical/clear",new {},409);
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.UserMediaStates.AnyAsync(s=>s.ItemId==aid && s.Favorite)).IsTrue();
            await db.UserMediaStates.Where(s=>s.ItemId==aid).ExecuteDeleteAsync();
        }
        await Api(pilot+"/canonical/clear",new {});
        var release=await Api(reservation+"/preview",new {action="release"});
        await Api(reservation+"/confirm",new {previewId=release.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        await Assert.That(File.ReadAllBytes(factory.ResolvePath("extra/a.mp4")).SequenceEqual(new byte[]{1,2,3,4,5})).IsTrue();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.MediaItems.IgnoreQueryFilters().CountAsync()).IsEqualTo(1);
            await Assert.That(await db.MediaFiles.IgnoreQueryFilters().CountAsync()).IsEqualTo(1);
            var prior=db.Database.GetMigrations().Last(m=>m.EndsWith("_AddMediaRootPilotIndex",StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(prior);
            await db.Database.MigrateAsync();
            await Assert.That(await db.MediaItems.IgnoreQueryFilters().AnyAsync(i=>i.Id==primary)).IsTrue();
            await Assert.That(await db.MediaFiles.IgnoreQueryFilters().CountAsync()).IsEqualTo(1);
        }
    }
}
