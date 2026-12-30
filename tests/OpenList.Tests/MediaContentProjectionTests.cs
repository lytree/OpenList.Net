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
public sealed class MediaContentProjectionTests
{
    [Test]
    public async Task Empty_Projection_Downgrades_And_Adopts_Missing_Relations()
    {
        await using var factory=new TestWebAppFactory();
        using var client=factory.CreateClient();
        await factory.SeedStorageAsync();
        await using var scope=factory.Services.CreateAsyncScope();
        var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var prior=db.Database.GetMigrations().Last(m=>m.EndsWith("_AddContentPolicyDrafts",StringComparison.Ordinal));
        await db.GetService<IMigrator>().MigrateAsync(prior);
        await Assert.That(await DbInitializer.TableExistsAsync(db,"x_media_content_projections",db.Database.IsNpgsql(),default)).IsFalse();
        await db.Database.MigrateAsync();
        await Assert.That(await db.MediaContentProjections.CountAsync()).IsEqualTo(0);
        await db.Database.ExecuteSqlRawAsync("""DROP TABLE "x_media_content_projection_rows";""");
        await db.Database.ExecuteSqlRawAsync("""DROP TABLE "x_media_content_projections";""");
        await ContentDraftSchema.EnsureAsync(db,db.Database.IsNpgsql(),default);
        await ContentDraftSchema.EnsureAsync(db,db.Database.IsNpgsql(),default);
        await Assert.That(await db.MediaContentProjectionRows.CountAsync()).IsEqualTo(0);
        await Assert.That(await db.Storages.CountAsync()).IsEqualTo(1);
    }

    [Test]
    public async Task Candidate_Is_Conservative_Complete_Bound_To_Revision_And_Not_Enforced()
    {
        await using var factory=new TestWebAppFactory();
        using var owner=factory.CreateClient();using var other=factory.CreateClient();using var guest=factory.CreateClient();
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("primary/a.mp4",[1,2,3]);
        await factory.WriteFileAsync("primary/b.mp4",[4,5,6]);
        await factory.WriteFileAsync("primary/c.mp4",[7,8,9]);
        var pass=Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("projectionOwner",pass);await factory.SeedUserAsync("projectionOther",pass);
        async Task<JsonElement> Api(string path,object? body=null,int code=200,HttpClient? client=null)
        {
            client??=owner;
            using var r=body==null?await client.GetAsync("/api/"+path):await client.PostAsJsonAsync("/api/"+path,body);
            r.EnsureSuccessStatusCode();var json=await r.Content.ReadFromJsonAsync<JsonElement>();
            await Assert.That(json.GetProperty("code").GetInt32()).IsEqualTo(code);
            return json.TryGetProperty("data",out var data)?data:default;
        }
        foreach(var (client,name) in new[]{(owner,"projectionOwner"),(other,"projectionOther")})
        {
            var login=await Api("auth/login",new{username=name,password=pass},client:client);
            client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",login.GetProperty("token").GetString());
        }
        var lib=await Api("media/manage/library/libraries",new{name="Projection",path="/test/primary",type=2,auto_scan=false,@private=false});
        var id=lib.GetProperty("id").GetInt64();var scan="media/manage/library/libraries/"+id+"/scan";
        await Api(scan,new{});
        for(var n=0;n<100;n++)
        {
            var state=(await Api(scan)).GetProperty("state").GetString();
            if(state=="completed")break;
            if(state=="failed"||n==99)throw new Exception("scan failed");
            await Task.Delay(100);
        }
        string grade="media/manage/content-grade/libraries/"+id,projection=grade+"/projection";
        var publicList="media/items?library_id="+id;
        var oldTotal=(await Api(publicList,client:guest)).GetProperty("total").GetInt32();
        await Assert.That(oldTotal>0).IsTrue();
        using(var denied=await guest.GetAsync("/api/"+projection))
            await Assert.That(denied.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden).IsTrue();
        var files=(await Api(grade+"/files?rootDraftId=0")).GetProperty("content").EnumerateArray().ToArray();
        long FileId(string p)=>files.Single(f=>f.GetProperty("relativePath").GetString()==p).GetProperty("fileId").GetInt64();
        var a=FileId("a.mp4");var b=FileId("b.mp4");var c=FileId("c.mp4");
        async Task Save(object command)
        {
            var p=await Api(grade+"/preview",command);
            await Api(grade+"/confirm",new{previewId=p.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        }
        await Save(new{expectedRevision=0,scope="library",rootDraftId=0,grade="ordinary",visibility="public",review="approved"});
        await Save(new{expectedRevision=1,scope="file",rootDraftId=0,fileId=b,grade="restricted",review="approved"});
        await Save(new{expectedRevision=2,scope="file",rootDraftId=0,fileId=c,review="pending"});
        long mixedItem, metadataItem;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            // Force a real mixed-constituent item plus a no-file item; the
            // conservative item candidate must not leak metadata for either.
            mixedItem=await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.Id==a).Select(f=>f.ItemId).SingleAsync();
            await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.Id==c).ExecuteUpdateAsync(s=>s.SetProperty(f=>f.ItemId,mixedItem));
            var nofile=new MediaItem{LibraryId=id,Title="Synthetic metadata-only",Type=MediaLibraryType.Movie};
            db.MediaItems.Add(nofile);await db.SaveChangesAsync();metadataItem=nofile.Id;
            await Assert.That(await db.MediaContentProjections.CountAsync()).IsEqualTo(0);
        }
        var before=(await Api(publicList,client:guest)).GetProperty("total").GetInt32();
        await Api(projection+"/preview",new{expectedRevision=2},409);
        var p=await Api(projection+"/preview",new{expectedRevision=3});
        await Assert.That(p.GetProperty("fileCount").GetInt32()).IsEqualTo(3);
        await Assert.That(p.GetProperty("blockedItems").GetInt32()>=2).IsTrue();
        await Assert.That(p.GetProperty("enforced").GetBoolean()).IsFalse();
        var input=new{previewId=p.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")};
        await Api(projection+"/confirm",input,409,other);
        await Assert.That((await Api(projection)).GetProperty("projectionId").ValueKind).IsEqualTo(JsonValueKind.Null);
        var saved=await Api(projection+"/confirm",input);var pid=saved.GetProperty("projectionId").GetString();
        await Assert.That(saved.GetProperty("current").GetBoolean()).IsTrue();
        await Assert.That((await Api(projection+"/confirm",input)).GetProperty("projectionId").GetString()).IsEqualTo(pid);
        await Api(projection+"/rows?projectionId="+pid,code:409,client:other);
        var page=(await Api(projection+"/rows?projectionId="+pid)).GetProperty("content").EnumerateArray().ToArray();
        JsonElement Row(long fileId)=>page.Single(r=>r.GetProperty("fileId").GetInt64()==fileId);
        await Assert.That(Row(a).GetProperty("candidate").GetString()).IsEqualTo("public");
        await Assert.That(Row(b).GetProperty("candidate").GetString()).IsEqualTo("authenticated");
        await Assert.That(Row(c).GetProperty("candidate").GetString()).IsEqualTo("blocked");
        await Assert.That(page.Single(r=>r.GetProperty("itemId").GetInt64()==mixedItem&&r.GetProperty("fileId").GetInt64()==0).GetProperty("candidate").GetString()).IsEqualTo("blocked");
        await Assert.That(page.Single(r=>r.GetProperty("itemId").GetInt64()==metadataItem).GetProperty("reason").GetString()).IsEqualTo("no_indexed_files");
        await Assert.That((await Api(publicList,client:guest)).GetProperty("total").GetInt32()).IsEqualTo(before);
        using(var req=new HttpRequestMessage(HttpMethod.Get,"/api/media/items/"+mixedItem+"/stream?file="+Uri.EscapeDataString("/test/primary/c.mp4")))
        {
            req.Headers.Range=new System.Net.Http.Headers.RangeHeaderValue(0,1);
            using var response=await guest.SendAsync(req);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.PartialContent);
            await Assert.That((await response.Content.ReadAsByteArrayAsync()).SequenceEqual(new byte[]{7,8})).IsTrue();
        }
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            db.MediaSuppressions.Add(new MediaDisplaySuppression{FileId=a,ItemId=mixedItem,LibraryId=id});
            await db.SaveChangesAsync();
        }
        await Assert.That((await Api(projection)).GetProperty("current").GetBoolean()).IsFalse();
        var hiddenPreview=await Api(projection+"/preview",new{expectedRevision=3,expectedProjectionId=pid});
        var hiddenSaved=await Api(projection+"/confirm",new{previewId=hiddenPreview.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        pid=hiddenSaved.GetProperty("projectionId").GetString();
        var hiddenRows=(await Api(projection+"/rows?projectionId="+pid)).GetProperty("content").EnumerateArray().ToArray();
        await Assert.That(hiddenRows.Single(r=>r.GetProperty("fileId").GetInt64()==a).GetProperty("reason").GetString()).IsEqualTo("suppressed");
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.MediaSuppressions.Where(r=>r.FileId==a).ExecuteDeleteAsync();
        }
        var restoredPreview=await Api(projection+"/preview",new{expectedRevision=3,expectedProjectionId=pid});
        var restored=await Api(projection+"/confirm",new{previewId=restoredPreview.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        pid=restored.GetProperty("projectionId").GetString();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.MediaContentProjectionRows.Where(r=>r.LibraryId==id&&r.FileId==c)
                .ExecuteUpdateAsync(s=>s.SetProperty(r=>r.Candidate,"public"));
        }
        await Assert.That((await Api(projection)).GetProperty("current").GetBoolean()).IsFalse();
        await Api(projection+"/rows?projectionId="+pid,code:409);
        var stale=await Api(projection+"/preview",new{expectedRevision=3,expectedProjectionId=pid});
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.Id==a).ExecuteUpdateAsync(s=>s.SetProperty(f=>f.Revision,f=>f.Revision+1));
        }
        await Api(projection+"/confirm",new{previewId=stale.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")},409);
        await Assert.That((await Api(projection)).GetProperty("current").GetBoolean()).IsFalse();
        await Api(projection+"/rows?projectionId="+pid,code:409);
        var refresh=await Api(projection+"/preview",new{expectedRevision=3,expectedProjectionId=pid});
        var latest=await Api(projection+"/confirm",new{previewId=refresh.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        await Assert.That(latest.GetProperty("projectionId").GetString()!=pid).IsTrue();
        using var archive=new MemoryStream();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.MediaContentProjections.CountAsync()).IsEqualTo(1);
            await Assert.That(await db.MediaContentProjectionRows.CountAsync()).IsEqualTo(latest.GetProperty("itemCount").GetInt32()+3);
            var prior=db.Database.GetMigrations().Last(m=>m.EndsWith("_AddContentPolicyDrafts",StringComparison.Ordinal));
            bool refused=false;
            try{await db.GetService<IMigrator>().MigrateAsync(prior);}
            catch(System.Data.Common.DbException ex){refused=ex is Npgsql.PostgresException pg&&pg.SqlState=="P0001"&&pg.MessageText.Contains("Clear content policy candidate")||ex is Microsoft.Data.Sqlite.SqliteException sqlite&&sqlite.SqliteErrorCode==19;}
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
            await Assert.That(await db.MediaContentProjections.CountAsync()).IsEqualTo(1);
            await Assert.That(await db.MediaContentProjectionRows.CountAsync()).IsEqualTo(latest.GetProperty("itemCount").GetInt32()+3);
        }
        await Assert.That((await Api(publicList,client:guest)).GetProperty("total").GetInt32()).IsEqualTo(before);
        await Assert.That(File.ReadAllBytes(factory.ResolvePath("primary/c.mp4")).SequenceEqual(new byte[]{7,8,9})).IsTrue();
    }
}