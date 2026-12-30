using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Configuration;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class MediaContentDraftTests
{
    [Test]
    public async Task Empty_Draft_Tables_Downgrade_Reupgrade_And_Fallback_Are_Additive()
    {
        await using var factory = new TestWebAppFactory();
        using var client=factory.CreateClient();
        await factory.SeedStorageAsync();
        await using var scope=factory.Services.CreateAsyncScope();
        var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var prior=db.Database.GetMigrations().Last(m=>m.EndsWith("_BindCanonicalWatchGeneration",StringComparison.Ordinal));
        await db.GetService<IMigrator>().MigrateAsync(prior);
        await Assert.That(await DbInitializer.TableExistsAsync(db,"x_media_content_drafts",db.Database.IsNpgsql(),default)).IsFalse();
        await db.Database.MigrateAsync();
        await Assert.That(await db.MediaContentDrafts.CountAsync()).IsEqualTo(0);
        // Synthetic legacy partial/EnsureCreated fallback only, no persisted drafts.
        await db.Database.ExecuteSqlRawAsync("""DROP TABLE "x_media_content_draft_rules";""");
        await db.Database.ExecuteSqlRawAsync("""DROP TABLE "x_media_content_drafts";""");
        await ContentDraftSchema.EnsureAsync(db,db.Database.IsNpgsql(),default);
        await ContentDraftSchema.EnsureAsync(db,db.Database.IsNpgsql(),default);
        await Assert.That(await db.MediaContentDraftRules.CountAsync()).IsEqualTo(0);
        await Assert.That(await db.Storages.CountAsync()).IsEqualTo(1);
    }

    [Test]
    public async Task Content_Draft_Inherits_Restrictive_Parents_And_Never_Changes_Current_Access()
    {
        await using var factory=new TestWebAppFactory();
        using var owner=factory.CreateClient();using var other=factory.CreateClient();using var guest=factory.CreateClient();
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("primary/Movies/a.mp4",[1,2,3]);
        await factory.WriteFileAsync("primary/Movies/Nested/b.mp4",[4,5]);
        await factory.WriteFileAsync("primary/Movies2/c.mp4",[6,7]);
        await factory.WriteFileAsync("privateprimary/one.mp4",[8,9]);
        await factory.WriteFileAsync("extra/extra.mp4",[10,11]);
        var pass=Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("gradeOwner",pass);await factory.SeedUserAsync("gradeOther",pass);
        async Task<JsonElement> Api(string path,object? body=null,int code=200,HttpClient? client=null)
        {
            client??=owner;
            using var response=body==null?await client.GetAsync("/api/"+path):await client.PostAsJsonAsync("/api/"+path,body);
            response.EnsureSuccessStatusCode();var json=await response.Content.ReadFromJsonAsync<JsonElement>();
            await Assert.That(json.GetProperty("code").GetInt32()).IsEqualTo(code);
            return json.TryGetProperty("data",out var data)?data:default;
        }
        foreach(var (client,name) in new[]{(owner,"gradeOwner"),(other,"gradeOther")})
        {
            var login=await Api("auth/login",new{username=name,password=pass},client:client);
            client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",login.GetProperty("token").GetString());
        }
        const string libs="media/manage/library/libraries";
        var library=await Api(libs,new{name="Grade public",path="/test/primary",type=2,auto_scan=false,@private=false});
        var id=library.GetProperty("id").GetInt64();string path="media/manage/content-grade/libraries/"+id;
        async Task Scan(long libraryId)
        {
            await Api(libs+"/"+libraryId+"/scan",new{});
            for(var n=0;n<100;n++)
            {
                var progress=(await Api(libs+"/"+libraryId+"/scan")).GetProperty("state").GetString();
                if(progress=="completed")return;
                if(progress=="failed"||n==99)throw new Exception("scan failed");
                await Task.Delay(100);
            }
        }
        await Scan(id);
        string publicList="media/items?library_id="+id;
        var guestCount=(await Api(publicList,client:guest)).GetProperty("total").GetInt32();
        await Assert.That(guestCount>0).IsTrue();
        using(var unauthorized=await guest.GetAsync("/api/"+path))
            await Assert.That(unauthorized.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden).IsTrue();
        var initial=await Api(path);
        await Assert.That(initial.GetProperty("revision").GetInt64()).IsEqualTo(0);
        await Assert.That(initial.GetProperty("enforced").GetBoolean()).IsFalse();
        var files=(await Api(path+"/files?rootDraftId=0")).GetProperty("content").EnumerateArray().ToArray();
        await Assert.That(files.Length).IsEqualTo(3);
        long FileId(string p)=>files.Single(f=>f.GetProperty("relativePath").GetString()==p).GetProperty("fileId").GetInt64();
        var aid=FileId("Movies/a.mp4");
        object Default(long rev)=>new{expectedRevision=rev,scope="library",rootDraftId=0,category="General",grade="ordinary",visibility="public",review="approved"};
        var abandoned=await Api(path+"/preview",Default(0));
        await Assert.That(abandoned.GetProperty("indexedFiles").GetInt32()).IsEqualTo(3);
        await Assert.That(abandoned.GetProperty("changedFiles").GetInt32()).IsEqualTo(3);
        await Assert.That(abandoned.GetProperty("proposedPublicCandidates").GetInt32()).IsEqualTo(3);
        await Assert.That((await Api(path)).GetProperty("revision").GetInt64()).IsEqualTo(0);
        await Api(path+"/confirm",new{previewId=abandoned.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")},409,other);
        async Task<(JsonElement Preview,object Confirmation,JsonElement Result)> Save(object command)
        {
            var p=await Api(path+"/preview",command);
            await Assert.That(p.GetProperty("enforced").GetBoolean()).IsFalse();
            var request=new{previewId=p.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")};
            var result=await Api(path+"/confirm",request);await Assert.That(result.GetProperty("enforced").GetBoolean()).IsFalse();
            return(p,request,result);
        }
        var first=await Save(Default(0));
        await Assert.That(first.Result.GetProperty("revision").GetInt64()).IsEqualTo(1);
        await Assert.That((await Api(path+"/confirm",first.Confirmation)).GetProperty("revision").GetInt64()).IsEqualTo(1);
        await Api(path+"/confirm",new{previewId=abandoned.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")},409);
        var dir=await Save(new{expectedRevision=1,scope="directory",relativePath="Movies",rootDraftId=0,category="Restricted parent",grade="restricted",visibility="private",review="rejected"});
        await Assert.That(dir.Preview.GetProperty("indexedFiles").GetInt32()).IsEqualTo(2);
        await Assert.That(dir.Preview.GetProperty("proposedPublicCandidates").GetInt32()).IsEqualTo(0);
        await Api(path+"/preview",new{expectedRevision=2,scope="directory",relativePath="movies",rootDraftId=0,grade="ordinary"},409);
        await Api(path+"/preview",new{expectedRevision=2,scope="directory",relativePath="../privateprimary",rootDraftId=0,grade="ordinary"},400);
        var nested=await Save(new{expectedRevision=2,scope="directory",relativePath="Movies/Nested",rootDraftId=0,category="Nested",grade="ordinary",visibility="public",review="approved"});
        var nestedValue=nested.Preview.GetProperty("samples")[0].GetProperty("after");
        await Assert.That(nestedValue.GetProperty("category").GetString()).IsEqualTo("Nested");
        await Assert.That(nestedValue.GetProperty("grade").GetString()).IsEqualTo("restricted");
        await Assert.That(nestedValue.GetProperty("visibility").GetString()).IsEqualTo("private");
        await Assert.That(nestedValue.GetProperty("review").GetString()).IsEqualTo("rejected");
        var file=await Save(new{expectedRevision=3,scope="file",rootDraftId=0,fileId=aid,category="Manual",grade="ordinary",visibility="public",review="approved"});
        var manual=file.Preview.GetProperty("samples")[0].GetProperty("after");
        await Assert.That(manual.GetProperty("category").GetString()).IsEqualTo("Manual");
        await Assert.That(manual.GetProperty("publicCandidate").GetBoolean()).IsFalse();
        var proposed=(await Api(path+"/files?rootDraftId=0")).GetProperty("content").EnumerateArray().ToArray();
        var sibling=proposed.Single(f=>f.GetProperty("relativePath").GetString()=="Movies2/c.mp4").GetProperty("effective");
        await Assert.That(sibling.GetProperty("publicCandidate").GetBoolean()).IsTrue();
        await Assert.That((await Api(publicList,client:guest)).GetProperty("total").GetInt32()).IsEqualTo(guestCount);
        // Actual direct bytes remain available under the old (public) policy; a
        // draft is emphatically not an implemented visibility restriction.
        var guestItems=(await Api(publicList,client:guest)).GetProperty("content").EnumerateArray().ToArray();
        string? stream=null;
        foreach(var item in guestItems)
        {
            var itemId=item.GetProperty("id").GetInt64();
            var visibleFiles=(await Api("media/items/"+itemId+"/files",client:guest)).EnumerateArray().ToArray();
            if(visibleFiles.Any(f=>f.GetProperty("id").GetInt64()==aid))stream="/api/media/items/"+itemId+"/stream?file="+Uri.EscapeDataString("/test/primary/Movies/a.mp4");
        }
        await Assert.That(stream).IsNotNull();
        using(var req=new HttpRequestMessage(HttpMethod.Get,stream))
        {
            req.Headers.Range=new System.Net.Http.Headers.RangeHeaderValue(0,1);
            using var response=await guest.SendAsync(req);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.PartialContent);
            await Assert.That((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(new byte[]{1,2})).IsTrue();
        }
        var stale=await Api(path+"/preview",new{expectedRevision=4,scope="file",fileId=aid,rootDraftId=0,category="Stale"});
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.Id==aid).ExecuteUpdateAsync(s=>s.SetProperty(f=>f.Revision,f=>f.Revision+1));
        }
        await Api(path+"/confirm",new{previewId=stale.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")},409);
        var status=await Api(path);await Assert.That(status.GetProperty("revision").GetInt64()).IsEqualTo(4);
        await Assert.That(status.GetProperty("rules").EnumerateArray().Single(r=>r.GetProperty("scope").GetString()=="file").GetProperty("needsReview").GetBoolean()).IsTrue();
        var removal=await Save(new{expectedRevision=4,scope="file",fileId=aid,rootDraftId=0,remove=true});
        await Assert.That(removal.Result.GetProperty("revision").GetInt64()).IsEqualTo(5);

        var priv=await Api(libs,new{name="Grade private",path="/test/privateprimary",type=2,auto_scan=false,@private=true});
        var privateId=priv.GetProperty("id").GetInt64();var roots=libs+"/"+privateId+"/roots";
        var draft=await Api(roots+"/preview",new{paths=new[]{"/test/extra"}});
        var draftId=(await Api(roots+"/confirm",new{previewId=draft.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")}))
            .GetProperty("drafts")[0].GetProperty("id").GetInt64();
        var reservation=roots+"/"+draftId+"/reservation";var rp=await Api(reservation+"/preview",new{action="reserve"});
        await Api(reservation+"/confirm",new{previewId=rp.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var pilot=roots+"/"+draftId+"/pilot";var pp=await Api(pilot+"/preview",new{});
        var indexed=await Api(pilot+"/confirm",new{previewId=pp.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        await Api(pilot+"/canonical",new{generation=indexed.GetProperty("generation").GetString()});
        var privatePath="media/manage/content-grade/libraries/"+privateId;
        await Assert.That((await Api(privatePath)).GetProperty("roots").GetArrayLength()).IsEqualTo(2);
        await Assert.That((await Api(privatePath,client:other)).GetProperty("roots").GetArrayLength()).IsEqualTo(1);
        await Api(privatePath+"/files?rootDraftId="+draftId,code:409,client:other);
        var extra=(await Api(privatePath+"/files?rootDraftId="+draftId)).GetProperty("content")[0].GetProperty("fileId").GetInt64();
        path=privatePath;
        var privateRule=await Save(new{expectedRevision=0,scope="file",rootDraftId=draftId,fileId=extra,grade="ordinary",visibility="public",review="approved"});
        await Assert.That(privateRule.Preview.GetProperty("proposedPublicCandidates").GetInt32()).IsEqualTo(0);
        await Assert.That((await Api(privatePath,client:other)).GetProperty("rules").GetArrayLength()).IsEqualTo(0);
        await Api(privatePath+"/preview",new{expectedRevision=1,scope="library",grade="ordinary"},409,other);
        using var archive=new MemoryStream();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.MediaContentDrafts.CountAsync()).IsEqualTo(2);
            await Assert.That(await db.MediaContentDraftRules.CountAsync()).IsEqualTo(4);
            var prior=db.Database.GetMigrations().Last(m=>m.EndsWith("_BindCanonicalWatchGeneration",StringComparison.Ordinal));
            bool refused=false;
            try{await db.GetService<IMigrator>().MigrateAsync(prior);}
            catch(System.Data.Common.DbException ex){refused=ex is Npgsql.PostgresException pg&&pg.SqlState=="P0001"&&pg.MessageText.Contains("Clear content policy draft rules")||ex is Microsoft.Data.Sqlite.SqliteException sqlite&&sqlite.SqliteErrorCode==19;}
            await Assert.That(refused).IsTrue();
            await db.Database.MigrateAsync();
            var config=new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"};
            await new FullBackupService(db,config,new BackupMaintenanceGate()).ExportAsync(archive,null);
        }
        archive.Position=0;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var config=new DatabaseConfig{Type=db.Database.IsNpgsql()?"postgres":"sqlite"};
            await new FullBackupService(db,config,new BackupMaintenanceGate()).RestoreAsync(archive,null,null);
            await Assert.That(await db.MediaContentDrafts.CountAsync()).IsEqualTo(2);
            await Assert.That(await db.MediaContentDraftRules.CountAsync()).IsEqualTo(4);
        }
        await Assert.That((await Api(privatePath)).GetProperty("hasUnverifiedRules").GetBoolean()).IsTrue();
        await Api(privatePath+"/files?rootDraftId="+draftId,code:409);
        await Assert.That((await Api(publicList,client:guest)).GetProperty("total").GetInt32()).IsEqualTo(guestCount);
        await Assert.That(File.ReadAllBytes(factory.ResolvePath("primary/Movies/a.mp4")).SequenceEqual(new byte[]{1,2,3})).IsTrue();
    }
}
