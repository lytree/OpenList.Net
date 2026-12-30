using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Backup;
using OpenList.Core.Configuration;
using OpenList.Media.Domain;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class MediaRootCanonicalPlaybackTests
{
    [Test]
    public async Task Owner_Personal_Playback_Is_Scoped_To_Current_Exact_File_And_Retained()
    {
        await using var factory = new TestWebAppFactory();
        using var owner = factory.CreateClient();
        using var other = factory.CreateClient();
        using var guest = factory.CreateClient();
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("primary/main.mp4", [9,9]);
        await factory.WriteFileAsync("extra/group/a.mp4", [1,2,3,4,5]);
        await factory.WriteFileAsync("extra/group/b.mp4", [6,7,8]);
        await factory.WriteFileAsync("extra/solo.mp4", [3,4,5]);
        var pass=Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("playbackOwner",pass);
        await factory.SeedUserAsync("playbackOther",pass);
        async Task<JsonElement> Api(string path, object? body=null, int code=200, HttpClient? client=null)
        {
            client ??= owner;
            using var response=body==null?await client.GetAsync("/api/"+path):await client.PostAsJsonAsync("/api/"+path,body);
            response.EnsureSuccessStatusCode();
            var json=await response.Content.ReadFromJsonAsync<JsonElement>();
            await Assert.That(json.GetProperty("code").GetInt32()).IsEqualTo(code);
            return json.TryGetProperty("data",out var data)?data:default;
        }
        string ownerToken="";
        foreach(var (client,name) in new[]{(owner,"playbackOwner"),(other,"playbackOther")})
        {
            var login=await Api("auth/login",new {username=name,password=pass},client:client);
            var token=login.GetProperty("token").GetString()!;
            client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",token);
            if(client==owner)ownerToken=token;
        }
        const string libs="media/manage/library/libraries";
        var lib=await Api(libs,new {name="Playback",path="/test/primary",type=2,auto_scan=false,@private=true});
        var id=lib.GetProperty("id").GetInt64();
        var root=libs+"/"+id+"/roots";
        var plan=await Api(root+"/preview",new {paths=new[]{"/test/extra"}});
        var draft=(await Api(root+"/confirm",new {previewId=plan.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")})).GetProperty("drafts")[0];
        var draftId=draft.GetProperty("id").GetInt64();
        var reserve=root+"/"+draftId+"/reservation";
        var r=await Api(reserve+"/preview",new {action="reserve"});
        await Api(reserve+"/confirm",new {previewId=r.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var pilot=root+"/"+draftId+"/pilot";
        async Task<string> Index()
        {
            var p=await Api(pilot+"/preview",new {});
            var grant=await Api(pilot+"/confirm",new {previewId=p.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
            var generation=grant.GetProperty("generation").GetString()!;
            await Api(pilot+"/canonical",new {generation});
            return generation;
        }
        await Api(libs+"/"+id+"/scan",new {});
        for(var n=0;n<100;n++)
        {
            var state=(await Api(libs+"/"+id+"/scan")).GetProperty("state").GetString();
            if(state=="completed") break;
            if(state=="failed"||n==99)throw new Exception("primary scan failed");
            await Task.Delay(100);
        }
        await Api(pilot+"/preview",new {syncCanonical=true},409);
        var generation=await Index();
        var list="media/items?library_id="+id;
        var entries=(await Api(list)).GetProperty("content").EnumerateArray().ToArray();
        await Assert.That(entries.Length).IsEqualTo(3);
        var group=entries.Single(e=>e.GetProperty("directory_path").GetString()=="/test/extra/group").GetProperty("id").GetInt64();
        var main=entries.Single(e=>e.GetProperty("directory_path").GetString()=="/test/primary/main.mp4").GetProperty("id").GetInt64();
        var solo=entries.Single(e=>e.GetProperty("directory_path").GetString()=="/test/extra/solo.mp4").GetProperty("id").GetInt64();
        var files=await Api("media/items/"+group+"/files");
        var a=files[0].GetProperty("id").GetInt64();
        var b=files[1].GetProperty("id").GetInt64();
        var foreign=(await Api("media/items/"+solo+"/files"))[0].GetProperty("id").GetInt64();
        var personal="media/items/"+group+"/state";
        var tokenId=Guid.NewGuid().ToString("N");
        object Beat(long item,long? file,long position,bool closing=false)=>new {token=tokenId,item_id=item,file_id=file,position_seconds=position,duration_seconds=60,closing};
        await Api(personal,new {favorite=true,watch_later=true,progress_seconds=12});
        await Api(personal,code:404,client:other);
        await Api(personal,new {favorite=true},404,other);
        await Api("media/files/"+a+"/state",new {position_seconds=12},404,other);
        await Api("media/watch/report",Beat(group,a,5),404,other);
        await Api("media/watch/report",Beat(group,foreign,5),404);
        await Api("media/watch/report",Beat(main,a,5),404);
        await Api("media/watch/report",Beat(group,null,5),404);
        await Api("media/watch/report",Beat(group,a,5));
        await Api("media/watch/report",Beat(group,b,10),400);
        await Api("media/watch/report",Beat(group,a,12,true));
        await Api("media/watch/report",Beat(group,a,40,true)); // ignored after closing
        var stateOwner=await Api(personal);
        await Assert.That(stateOwner.GetProperty("favorite").GetBoolean()).IsTrue();
        await Assert.That(stateOwner.GetProperty("progress_seconds").GetInt64()).IsEqualTo(12);
        await Assert.That(stateOwner.GetProperty("play_count").GetInt32()).IsEqualTo(1);
        var stateFiles=await Api("media/items/"+group+"/file-states");
        await Assert.That(stateFiles.GetArrayLength()).IsEqualTo(1);
        await Assert.That(stateFiles[0].GetProperty("file_id").GetInt64()).IsEqualTo(a);
        await Assert.That(stateFiles[0].GetProperty("position_seconds").GetInt64()).IsEqualTo(12);
        await Api("media/files/"+a+"/state",new {position_seconds=14});
        await Assert.That((await Api("media/items/"+group+"/file-states"))[0].GetProperty("position_seconds").GetInt64()).IsEqualTo(14);
        await Assert.That((await Api("media/items/states",new {item_ids=new[]{group}})).GetArrayLength()).IsEqualTo(1);
        await Assert.That((await Api("media/items/states",new {item_ids=new[]{group}},client:other)).GetArrayLength()).IsEqualTo(0);
        await Assert.That((await Api("media/favorites")).GetProperty("total").GetInt32()).IsEqualTo(1);
        await Assert.That((await Api("media/favorites",client:other)).GetProperty("total").GetInt32()).IsEqualTo(0);
        var home=await Api("media/home");
        await Assert.That(home.GetProperty("recently_favorited").EnumerateArray().Any(i=>i.GetProperty("id").GetInt64()==group)).IsTrue();
        await Assert.That(home.GetProperty("continue_watching").EnumerateArray().Any(i=>i.GetProperty("id").GetInt64()==group)).IsTrue();
        await Assert.That((await Api("media/stats?library_id="+id)).GetProperty("file_count").GetInt32()).IsEqualTo(4);
        await Assert.That((await Api("media/stats?library_id="+id,client:other)).GetProperty("file_count").GetInt32()).IsEqualTo(1);
        await Assert.That((await Api("media/watch/history"))[0].GetProperty("watched_seconds").GetInt64()).IsEqualTo(7);
        await Assert.That((await Api("media/watch/stats")).GetProperty("total_seconds").GetInt64()).IsEqualTo(7);
        await Assert.That((await Api("media/watch/history",client:other)).GetArrayLength()).IsEqualTo(0);

        // Native video elements use the authenticated first-party stream URL; no
        // external-client/mpv or general resource playback permission is implied.
        var stream="/api/media/items/"+group+"/stream?file="+Uri.EscapeDataString("/test/extra/group/a.mp4");
        using(var req=new HttpRequestMessage(HttpMethod.Get,stream+"&access_token="+Uri.EscapeDataString(ownerToken)))
        {
            req.Headers.Range=new RangeHeaderValue(1,3);
            using var res=await guest.SendAsync(req); // no Authorization header (native video)
            await Assert.That(res.StatusCode).IsEqualTo(HttpStatusCode.PartialContent);
            await Assert.That((await res.Content.ReadAsByteArrayAsync()).SequenceEqual(new byte[]{2,3,4})).IsTrue();
        }
        using(var denied=await guest.GetAsync(stream))await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using(var denied=await other.GetAsync(stream))await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using(var mpv=await owner.PostAsJsonAsync("/api/media/playback/mpv/request",new {itemId=group,fileId=a}))
            await Assert.That((int)mpv.StatusCode is 403 or 404).IsTrue();

        // Combined preview is owner-only, bound to the previously canonical generation.
        await Api(pilot+"/preview",new {syncCanonical=true},403,other);
        var stalePreview=await Api(pilot+"/preview",new {});
        var combinedPreview=await Api(pilot+"/preview",new {syncCanonical=true});
        await Assert.That(combinedPreview.GetProperty("canonical").GetBoolean()).IsTrue();
        var combinedRequest=new {previewId=combinedPreview.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")};
        await factory.WriteFileAsync("extra/new.mp4", [9,8,7]);
        // Synthetic inconsistent grouping makes projection fail AFTER replacement of
        // pilot rows. Both database generations and the receipt must roll back.
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.Id==a).ExecuteUpdateAsync(s=>s.SetProperty(f=>f.ItemId,solo));
        }
        using(var rejected=await owner.PostAsJsonAsync("/api/"+pilot+"/confirm",combinedRequest))
        {
            var failure=await rejected.Content.ReadFromJsonAsync<JsonElement>();
            await Assert.That(failure.GetProperty("code").GetInt32()).IsEqualTo(409);
            await Assert.That(failure.GetProperty("message").GetString()).IsEqualTo("canonical grouping changed; preserve prior association");
        }
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var retained=await db.MediaRootPilots.SingleAsync(p=>p.DraftId==draftId);
            await Assert.That(retained.Generation).IsEqualTo(generation);
            await Assert.That(retained.CanonicalGeneration).IsEqualTo(generation);
            await Assert.That(await db.MediaRootPilotFiles.CountAsync(f=>f.DraftId==draftId)).IsEqualTo(3);
            await Assert.That(await db.MediaItems.IgnoreQueryFilters().AnyAsync(i=>i.DirectoryPath=="/test/extra/new.mp4")).IsFalse();
            await Assert.That(await db.UserMediaStates.CountAsync()).IsEqualTo(1);
            await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.Id==a).ExecuteUpdateAsync(s=>s.SetProperty(f=>f.ItemId,group));
        }
        File.Delete(factory.ResolvePath("extra/new.mp4"));
        var combined=await Api(pilot+"/confirm",combinedRequest);
        var combinedGeneration=combined.GetProperty("generation").GetString()!;
        await Assert.That(combinedGeneration).IsNotEqualTo(generation);
        await Assert.That(combined.GetProperty("canonical").GetBoolean()).IsTrue();
        await Assert.That((await Api(pilot+"/confirm",combinedRequest)).GetProperty("generation").GetString()).IsEqualTo(combinedGeneration);
        await Api(pilot+"/confirm",new {previewId=stalePreview.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")},409);
        await Api("media/watch/report",Beat(group,a,54),409);
        await Assert.That((await Api(personal)).GetProperty("favorite").GetBoolean()).IsTrue();
        await Assert.That((await Api("media/items/"+group+"/files"))[0].GetProperty("id").GetInt64()).IsEqualTo(a);
        await Assert.That((await Api("media/items/"+group+"/file-states"))[0].GetProperty("position_seconds").GetInt64()).IsEqualTo(14);
        await Assert.That((await Api(list)).GetProperty("total").GetInt32()).IsEqualTo(3);
        await Assert.That((await Api(list,client:other)).GetProperty("total").GetInt32()).IsEqualTo(1);

        using var archive=new MemoryStream();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.UserMediaStates.CountAsync()).IsEqualTo(1);
            await Assert.That(await db.UserMediaFileStates.CountAsync()).IsEqualTo(1);
            await Assert.That(await db.MediaWatchSessions.CountAsync()).IsEqualTo(1);
            await Assert.That((await db.MediaWatchSessions.SingleAsync()).SourceRootGeneration).IsEqualTo(generation);
            var config=new DatabaseConfig { Type=db.Database.IsNpgsql()?"postgres":"sqlite" };
            await new FullBackupService(db,config,new BackupMaintenanceGate()).ExportAsync(archive,null);
        }
        archive.Position=0;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var config=new DatabaseConfig { Type=db.Database.IsNpgsql()?"postgres":"sqlite" };
            await new FullBackupService(db,config,new BackupMaintenanceGate()).RestoreAsync(archive,null,null);
            await Assert.That(await db.UserMediaStates.CountAsync()).IsEqualTo(1);
            await Assert.That(await db.UserMediaFileStates.CountAsync()).IsEqualTo(1);
        }
        await Api(pilot+"/preview",new {syncCanonical=true},409);
        await Api(personal,code:404);
        await Api(personal,new {progress_seconds=40},404);
        await Api("media/watch/report",Beat(group,a,40),404);
        await Api("media/files/"+a+"/state",new {position_seconds=40},404);
        await Assert.That((await Api("media/favorites")).GetProperty("total").GetInt32()).IsEqualTo(0);
        await Assert.That((await Api("media/watch/history")).GetArrayLength()).IsEqualTo(0);
        await Assert.That((await Api("media/stats?library_id="+id)).GetProperty("file_count").GetInt32()).IsEqualTo(1);
        using(var denied=await owner.GetAsync(stream))await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var newGeneration=await Index();
        await Assert.That(newGeneration).IsNotEqualTo(generation);
        await Api("media/watch/report",Beat(group,a,55),409);
        await Assert.That((await Api(personal)).GetProperty("progress_seconds").GetInt64()).IsEqualTo(12);
        await Assert.That((await Api("media/items/"+group+"/file-states"))[0].GetProperty("position_seconds").GetInt64()).IsEqualTo(14);
        await Assert.That((await Api("media/watch/stats")).GetProperty("total_seconds").GetInt64()).IsEqualTo(7);
        await Api(pilot+"/disable",new {});
        await Api(pilot+"/canonical/clear",new {},409);
        await Assert.That(File.ReadAllBytes(factory.ResolvePath("extra/group/a.mp4")).SequenceEqual(new byte[]{1,2,3,4,5})).IsTrue();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.UserMediaStates.CountAsync()).IsEqualTo(1);
            await Assert.That(await db.MediaWatchSessions.CountAsync()).IsEqualTo(1);
            await Assert.That((await db.MediaWatchSessions.SingleAsync()).SourceRootGeneration).IsEqualTo(generation);
            await Assert.That(await db.MediaFiles.IgnoreQueryFilters().CountAsync()).IsEqualTo(4);
            var bound=await db.MediaFiles.IgnoreQueryFilters().SingleAsync(f=>f.Id==a);
            await Assert.That(bound.SourceRootGeneration).IsEqualTo(newGeneration);
            await Assert.That(bound.ScrapeEnabled).IsFalse();
        }
    }
}
