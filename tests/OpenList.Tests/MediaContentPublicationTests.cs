using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Configuration;
using OpenList.Core.Models;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Endpoints;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class MediaContentPublicationTests
{
    private static async Task<JsonElement> Api(HttpClient client,string path,object? body=null,int code=200)
    {
        using var response=body==null?await client.GetAsync("/api/"+path):await client.PostAsJsonAsync("/api/"+path,body);
        response.EnsureSuccessStatusCode();
        var json=await response.Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That(json.GetProperty("code").GetInt32()).IsEqualTo(code);
        return json.TryGetProperty("data",out var data)?data:default;
    }
    private static async Task Login(HttpClient client,string name,string password)
    {
        var login=await Api(client,"auth/login",new{username=name,password});
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",login.GetProperty("token").GetString());
    }
    private static async Task<long> CreateAndScan(HttpClient client,string path,bool priv=false)
    {
        const string libs="media/manage/library/libraries";
        var lib=await Api(client,libs,new{name=path,path,type=2,auto_scan=false,@private=priv});
        var id=lib.GetProperty("id").GetInt64();var scan=libs+"/"+id+"/scan";
        await Api(client,scan,new{});
        for(var n=0;n<200;n++)
        {
            var state=(await Api(client,scan)).GetProperty("state").GetString();
            if(state=="completed")return id;
            if(state=="failed"||n==199)throw new Exception("scan failed");
            await Task.Delay(100);
        }
        throw new Exception("scan timeout");
    }
    private static async Task Save(HttpClient owner,string grade,object command)
    {
        var p=await Api(owner,grade+"/preview",command);
        await Api(owner,grade+"/confirm",new{previewId=p.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
    }
    private static async Task<string> Freeze(TestWebAppFactory factory,HttpClient owner,long id,long revision,long actor)
    {
        var projection="media/manage/content-grade/libraries/"+id+"/projection";
        var p=await Api(owner,projection+"/preview",new{expectedRevision=revision});
        var result=await Api(owner,projection+"/confirm",new{previewId=p.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var candidate=result.GetProperty("projectionId").GetString()!;
        await using var scope=factory.Services.CreateAsyncScope();
        var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var mount=scope.ServiceProvider.GetRequiredService<MountService>();
        var published=await LibraryRootDraftEndpoints.FreezeContentPublicationAsync(actor,id,candidate,db,mount,default);
        await Assert.That(published).IsNotNull();
        await Assert.That(await LibraryRootDraftEndpoints.FreezeContentPublicationAsync(actor,id,candidate,db,mount,default)).IsNull();
        return published!;
    }

    [Test]
    public async Task Experimental_Frozen_Publication_Real_Kestrel_Intersects_Source_ACL_And_Fails_Closed()
    {
        var previous=Environment.GetEnvironmentVariable("OPENLIST_JELLYFIN");
        Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN","1");
        try
        {
            await using var factory=new TestWebAppFactory(contentRuntime:true);
            factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
            using var owner=factory.CreateClient();using var guest=factory.CreateClient();using var other=factory.CreateClient();
            var address=guest.BaseAddress!;
            await Assert.That(address.IsLoopback&&address.Port!=5244&&address.Port>0).IsTrue();
            await factory.SeedStorageAsync();
            var fixtureNames=new[]{"Public/pub","Restricted/restricted","Pending/pending","Meta/privateclip","Hidden/hiddenclip",
                "Changed/changed","Revision/revision","Mixed/mixfirst","Mixed2/mixsecond"};
            foreach(var path in fixtureNames)await factory.WriteFileAsync("primary/"+path+".mp4",[1,2,3,4]);
            await factory.WriteFileAsync("legacy/legacy.mp4",[5,6,7]);
            await factory.WriteFileAsync("priv/private.mp4",[8,9,10]);
            var pass=Guid.NewGuid().ToString("N");
            await factory.SeedUserAsync("policyOwner",pass);await factory.SeedUserAsync("policyOther",pass);
            await Login(owner,"policyOwner",pass);await Login(other,"policyOther",pass);
            var id=await CreateAndScan(owner,"/test/primary");
            var legacy=await CreateAndScan(owner,"/test/legacy");
            var priv=await CreateAndScan(owner,"/test/priv",true);
            long actor;
            Dictionary<string,(long File,long Item,string Path)> entries;
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                actor=await db.Users.Where(u=>u.Username=="policyOwner").Select(u=>u.Id).SingleAsync();
                var files=await (from f in db.MediaFiles.IgnoreQueryFilters() join i in db.MediaItems.IgnoreQueryFilters()
                                 on f.ItemId equals i.Id where i.LibraryId==id select f).AsNoTracking().ToListAsync();
                entries=files.ToDictionary(f=>Path.GetFileNameWithoutExtension(f.Path),f=>(f.Id,f.ItemId,f.Path));
                // A real mixed item, one constituent will be pending and therefore
                // must block the entire item and even the public constituent's bytes.
                var first=entries["mixfirst"];var second=entries["mixsecond"];
                await db.MediaItems.IgnoreQueryFilters().Where(i=>i.Id==entries["pub"].Item)
                    .ExecuteUpdateAsync(s=>s.SetProperty(i=>i.PosterPath,entries["pending"].Path));
                await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.Id==second.File)
                    .ExecuteUpdateAsync(s=>s.SetProperty(f=>f.ItemId,first.Item));
                entries["mixsecond"]=(second.File,first.Item,second.Path);
            }
            var grade="media/manage/content-grade/libraries/"+id;
            await Save(owner,grade,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
            await Save(owner,grade,new{expectedRevision=1,scope="file",fileId=entries["restricted"].File,grade="restricted",review="approved"});
            await Save(owner,grade,new{expectedRevision=2,scope="file",fileId=entries["pending"].File,review="pending"});
            await Save(owner,grade,new{expectedRevision=3,scope="file",fileId=entries["mixsecond"].File,review="pending"});
            string list="media/items?library_id="+id;
            var old=(await Api(guest,list)).GetProperty("content").EnumerateArray().Select(i=>i.GetProperty("id").GetInt64()).ToHashSet();
            await Assert.That(old.Contains(entries["pending"].Item)).IsTrue();
            var frozen=await Freeze(factory,owner,id,4,actor);
            Console.WriteLine("REAL KESTREL loopback port="+address.Port+" publication="+frozen);
            async Task<HashSet<long>> ReadIds(HttpClient client,string path)
                => (await Api(client,path)).GetProperty("content").EnumerateArray().Select(i=>i.GetProperty("id").GetInt64()).ToHashSet();
            async Task CheckStream(HttpClient client,string key,HttpStatusCode status,bool head=false)
            {
                var entry=entries[key];
                using var req=new HttpRequestMessage(head?HttpMethod.Head:HttpMethod.Get,
                    "/api/media/items/"+entry.Item+"/stream?file="+Uri.EscapeDataString(entry.Path));
                if(!head)req.Headers.Range=new System.Net.Http.Headers.RangeHeaderValue(0,1);
                using var response=await client.SendAsync(req);
                await Assert.That(response.StatusCode).IsEqualTo(status);
                if(status==HttpStatusCode.PartialContent)
                    await Assert.That((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(new byte[]{1,2})).IsTrue();
            }
            var anon=await ReadIds(guest,list);
            await Assert.That(anon.Contains(entries["pub"].Item)).IsTrue();
            await Assert.That(anon.Contains(entries["restricted"].Item)).IsFalse();
            await Assert.That(anon.Contains(entries["pending"].Item)).IsFalse();
            await Assert.That(anon.Contains(entries["mixfirst"].Item)).IsFalse();
            var authenticated=await ReadIds(owner,list);
            await Assert.That(authenticated.Contains(entries["restricted"].Item)).IsTrue();
            await Assert.That(authenticated.Contains(entries["pending"].Item)).IsFalse();
            await Assert.That((await ReadIds(other,list)).Contains(entries["restricted"].Item)).IsTrue();
            var detail=await Api(guest,"media/items/"+entries["pub"].Item);
            await Assert.That(!detail.TryGetProperty("poster_path",out var poster)||poster.ValueKind==JsonValueKind.Null).IsTrue();
            await CheckStream(guest,"pub",HttpStatusCode.PartialContent);
            await CheckStream(guest,"pub",HttpStatusCode.OK,head:true);
            await CheckStream(guest,"restricted",HttpStatusCode.NotFound);
            await CheckStream(owner,"restricted",HttpStatusCode.PartialContent);
            await CheckStream(owner,"pending",HttpStatusCode.NotFound);
            await CheckStream(guest,"mixfirst",HttpStatusCode.NotFound);
            await Api(guest,"media/items/"+entries["restricted"].Item,code:404);
            await Api(owner,"media/items/"+entries["pending"].Item+"/files",code:404);
            var q=await Api(guest,"media/items/query",new{library_id=id,page=1,per_page=200});
            await Assert.That(q.GetProperty("total").GetInt32()).IsEqualTo(anon.Count);
            var stats=await Api(guest,"media/stats?library_id="+id);
            await Assert.That(stats.GetProperty("item_count").GetInt32()).IsEqualTo(anon.Count);
            var home=await Api(guest,"media/home?limit=60");
            await Assert.That(home.GetProperty("recently_added").EnumerateArray().Any(i=>i.GetProperty("id").GetInt64()==entries["pending"].Item)).IsFalse();
            await Api(guest,"media/facets?library_id="+id);
            await Assert.That((await Api(guest,"media/search?q=pending")).GetProperty("items").GetArrayLength()).IsEqualTo(0);
            await Assert.That((await ReadIds(guest,"media/items?library_id="+legacy)).Count).IsEqualTo(1);
            await Api(guest,"media/items?library_id="+priv,code:404);
            using(var blocked=await guest.GetAsync("/jellyfin/System/Info/Public"))
                await Assert.That(blocked.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
            // Incomplete consumers cannot accidentally run in experimental mode.
            await Api(guest,"media/items/"+entries["pub"].Item+"/credits",code:409);

            // Resource ACL is evaluated live, not copied from a stale snapshot.
            await factory.SeedMetaAsync(new Meta{Path="/test/primary/Meta",Password="qa-secret",PSub=true});
            await factory.SeedMetaAsync(new Meta{Path="/test/primary/Hidden",Hide="^hiddenclip[.]mp4$",HideSub=true});
            var afterAcl=await ReadIds(guest,list);
            await Assert.That(afterAcl.Contains(entries["privateclip"].Item)).IsFalse();
            await Assert.That(afterAcl.Contains(entries["hiddenclip"].Item)).IsFalse();
            await CheckStream(guest,"privateclip",HttpStatusCode.NotFound);
            await CheckStream(guest,"hiddenclip",HttpStatusCode.NotFound);
            await CheckStream(owner,"privateclip",HttpStatusCode.PartialContent);
            await CheckStream(owner,"hiddenclip",HttpStatusCode.PartialContent);
            // A draft edit does not change the independently frozen publication.
            await Save(owner,grade,new{expectedRevision=4,scope="library",grade="restricted",visibility="private",review="rejected"});
            var candidatePath=grade+"/projection";
            var oldCandidate=(await Api(owner,candidatePath)).GetProperty("projectionId").GetString();
            var renewedPreview=await Api(owner,candidatePath+"/preview",new{expectedRevision=5,expectedProjectionId=oldCandidate});
            var renewed=await Api(owner,candidatePath+"/confirm",new{previewId=renewedPreview.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
            await Assert.That(renewed.GetProperty("projectionId").GetString()!=oldCandidate).IsTrue();
            detail=await Api(guest,"media/items/"+entries["pub"].Item);
            await Assert.That(!detail.TryGetProperty("poster_path",out poster)||poster.ValueKind==JsonValueKind.Null).IsTrue();
            await CheckStream(guest,"pub",HttpStatusCode.PartialContent);
            // Same-size changes with a changed physical file stamp, and index
            // revision changes, fail closed even if the ID remains stable.
            var changed=factory.ResolvePath("primary/Changed/changed.mp4");
            File.WriteAllBytes(changed,[9,9,9,9]);File.SetLastWriteTimeUtc(changed,DateTime.UtcNow.AddMinutes(-5));
            await CheckStream(guest,"changed",HttpStatusCode.NotFound);
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.Id==entries["revision"].File)
                    .ExecuteUpdateAsync(s=>s.SetProperty(f=>f.Revision,f=>f.Revision+1));
                await factory.WriteFileAsync("primary/Public/new.mp4",[7,7,7]);
                db.MediaFiles.Add(new MediaFile{ItemId=entries["pub"].Item,Path="/test/primary/Public/new.mp4",Size=3,Availability=MediaAvailability.Available});
                await factory.WriteFileAsync("primary/New/new-item.mp4",[9,8,7]);
                var newItem=new MediaItem{LibraryId=id,Type=MediaLibraryType.Movie,Title="New Unreviewed Item",DirectoryPath="/test/primary/New"};
                db.MediaItems.Add(newItem);await db.SaveChangesAsync();
                db.MediaFiles.Add(new MediaFile{ItemId=newItem.Id,Path="/test/primary/New/new-item.mp4",Size=3,Availability=MediaAvailability.Available});
                await db.SaveChangesAsync();
                entries["new-item"]=(await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.ItemId==newItem.Id).Select(f=>f.Id).SingleAsync(),newItem.Id,"/test/primary/New/new-item.mp4");
            }
            await CheckStream(guest,"new-item",HttpStatusCode.NotFound);
            await Api(owner,"media/items/"+entries["new-item"].Item,code:404);
            await CheckStream(guest,"revision",HttpStatusCode.NotFound);
            await CheckStream(guest,"pub",HttpStatusCode.NotFound);
            await Api(owner,"media/items/"+entries["pub"].Item+"/files",code:404);
            await Assert.That((await ReadIds(guest,"media/items?library_id="+legacy)).Count).IsEqualTo(1);
            // Publication corruption excludes the entire protected library, not
            // an inferred open fallback; legacy remains unaffected.
            using var archive=new MemoryStream();
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await Assert.That(await db.MediaContentPublications.CountAsync()).IsEqualTo(1);
                var header=await db.MediaContentPublications.SingleAsync();
                await Assert.That(header.PublicationId).IsEqualTo(frozen);
                var prior=db.Database.GetMigrations().Last(m=>m.EndsWith("_AddContentPolicyProjection",StringComparison.Ordinal));
                bool refused=false;
                try{await db.GetService<IMigrator>().MigrateAsync(prior);}
                catch(System.Data.Common.DbException ex){refused=ex is Npgsql.PostgresException pg&&pg.SqlState=="P0001"&&pg.MessageText.Contains("Clear content publication")||ex is Microsoft.Data.Sqlite.SqliteException sqlite&&sqlite.SqliteErrorCode==19;}
                await Assert.That(refused).IsTrue();
                await db.Database.MigrateAsync();
                var config=new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"};
                await new FullBackupService(db,config,new BackupMaintenanceGate()).ExportAsync(archive,null);
                await db.MediaContentPublishedRows.Where(r=>r.LibraryId==id&&r.FileId==entries["restricted"].File)
                    .ExecuteUpdateAsync(s=>s.SetProperty(r=>r.Audience,"public"));
            }
            await Api(guest,list,code:404);
            await CheckStream(owner,"restricted",HttpStatusCode.NotFound);
            archive.Position=0;
            await using(var scope=factory.Services.CreateAsyncScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var config=new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"};
                await new FullBackupService(db,config,new BackupMaintenanceGate()).RestoreAsync(archive,null,null);
                await Assert.That(await db.MediaContentPublications.CountAsync()).IsEqualTo(1);
                await Assert.That(await db.MediaContentPublishedRows.CountAsync()).IsEqualTo((await db.MediaContentPublications.SingleAsync()).ItemCount+(await db.MediaContentPublications.SingleAsync()).FileCount);
            }
            await CheckStream(guest,"pending",HttpStatusCode.NotFound);
        }
        finally{Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN",previous);}
    }

    [Test]
    public async Task Private_Additional_Root_Publication_Does_Not_Expand_Owner_Authority()
    {
        await using var factory=new TestWebAppFactory(contentRuntime:true);
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var owner=factory.CreateClient();using var other=factory.CreateClient();using var guest=factory.CreateClient();
        await Assert.That(guest.BaseAddress!.IsLoopback&&guest.BaseAddress.Port!=5244).IsTrue();
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("primary/main.mp4",[1,2,3]);
        await factory.WriteFileAsync("extra/additional.mp4",[4,5,6]);
        var pass=Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("additionalOwner",pass);await factory.SeedUserAsync("additionalOther",pass);
        await Login(owner,"additionalOwner",pass);await Login(other,"additionalOther",pass);
        var id=await CreateAndScan(owner,"/test/primary",true);
        var roots="media/manage/library/libraries/"+id+"/roots";
        var p=await Api(owner,roots+"/preview",new{paths=new[]{"/test/extra"}});
        var root=(await Api(owner,roots+"/confirm",new{previewId=p.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")}))
            .GetProperty("drafts")[0].GetProperty("id").GetInt64();
        var res=roots+"/"+root+"/reservation";var preview=await Api(owner,res+"/preview",new{action="reserve"});
        await Api(owner,res+"/confirm",new{previewId=preview.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var pilot=roots+"/"+root+"/pilot";var pp=await Api(owner,pilot+"/preview",new{});
        var grant=await Api(owner,pilot+"/confirm",new{previewId=pp.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        await Api(owner,pilot+"/canonical",new{generation=grant.GetProperty("generation").GetString()});
        var grade="media/manage/content-grade/libraries/"+id;
        await Save(owner,grade,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
        long actor;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            actor=await db.Users.Where(u=>u.Username=="additionalOwner").Select(u=>u.Id).SingleAsync();
        }
        await Freeze(factory,owner,id,1,actor);
        string list="media/items?library_id="+id;
        var items=(await Api(owner,list)).GetProperty("content").EnumerateArray().ToArray();
        await Assert.That(items.Length).IsEqualTo(2);
        var extra=items.Single(i=>i.GetProperty("directory_path").GetString()=="/test/extra/additional.mp4").GetProperty("id").GetInt64();
        await Assert.That((await Api(other,list)).GetProperty("total").GetInt32()).IsEqualTo(1);
        await Api(guest,list,code:404);
        var stream="/api/media/items/"+extra+"/stream?file="+Uri.EscapeDataString("/test/extra/additional.mp4");
        using(var req=new HttpRequestMessage(HttpMethod.Get,stream))
        {
            req.Headers.Range=new System.Net.Http.Headers.RangeHeaderValue(0,1);
            using var response=await owner.SendAsync(req);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.PartialContent);
            await Assert.That((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(new byte[]{4,5})).IsTrue();
        }
        using(var response=await other.GetAsync(stream))await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Api(owner,pilot+"/disable",new{});
        using(var response=await owner.GetAsync(stream))await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Api(owner,list,code:404);
        await Assert.That(File.ReadAllBytes(factory.ResolvePath("extra/additional.mp4")).SequenceEqual(new byte[]{4,5,6})).IsTrue();
    }

    [Test]
    public async Task Production_Default_Does_Not_Activate_Stored_Publication()
    {
        await using var factory=new TestWebAppFactory();
        using var owner=factory.CreateClient();using var guest=factory.CreateClient();
        await factory.SeedStorageAsync();await factory.WriteFileAsync("primary/one.mp4",[1,2,3]);
        var pass=Guid.NewGuid().ToString("N");await factory.SeedUserAsync("defaultOwner",pass);await Login(owner,"defaultOwner",pass);
        var id=await CreateAndScan(owner,"/test/primary");
        var grade="media/manage/content-grade/libraries/"+id;
        await Save(owner,grade,new{expectedRevision=0,scope="library",grade="restricted",visibility="private",review="rejected"});
        long actor;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            actor=await db.Users.Where(u=>u.Username=="defaultOwner").Select(u=>u.Id).SingleAsync();
            await Assert.That(scope.ServiceProvider.GetRequiredService<ContentPublicationRuntime>().IsolatedEnabled).IsFalse();
        }
        await Freeze(factory,owner,id,1,actor);
        var list=await Api(guest,"media/items?library_id="+id);
        await Assert.That(list.GetProperty("total").GetInt32()).IsEqualTo(1);
        var item=list.GetProperty("content")[0].GetProperty("id").GetInt64();
        using var response=await guest.GetAsync("/api/media/items/"+item+"/stream?file="+Uri.EscapeDataString("/test/primary/one.mp4"));
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task Empty_Publication_Migrates_And_Repairs_Missing_Tables()
    {
        await using var factory=new TestWebAppFactory();
        using var client=factory.CreateClient();await factory.SeedStorageAsync();
        await using var scope=factory.Services.CreateAsyncScope();
        var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var prior=db.Database.GetMigrations().Last(m=>m.EndsWith("_AddContentPolicyProjection",StringComparison.Ordinal));
        await db.GetService<IMigrator>().MigrateAsync(prior);
        await Assert.That(await DbInitializer.TableExistsAsync(db,"x_media_content_publications",db.Database.IsNpgsql(),default)).IsFalse();
        await db.Database.MigrateAsync();
        await Assert.That(await db.MediaContentPublications.CountAsync()).IsEqualTo(0);
        await db.Database.ExecuteSqlRawAsync("""DROP TABLE "x_media_content_published_rows";""");
        await db.Database.ExecuteSqlRawAsync("""DROP TABLE "x_media_content_publications";""");
        await ContentDraftSchema.EnsureAsync(db,db.Database.IsNpgsql(),default);
        await ContentDraftSchema.EnsureAsync(db,db.Database.IsNpgsql(),default);
        await Assert.That(await db.MediaContentPublishedRows.CountAsync()).IsEqualTo(0);
        await Assert.That(await db.Storages.CountAsync()).IsEqualTo(1);
    }
}