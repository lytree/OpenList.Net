using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Endpoints;
using OpenList.Media.Services;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class MediaContentPersonalTests
{
    private static async Task<JsonElement> Api(HttpClient client,string path,object? body=null,int code=200)
    {
        using var response=body==null?await client.GetAsync("/api/"+path):await client.PostAsJsonAsync("/api/"+path,body);
        response.EnsureSuccessStatusCode();
        var json=await response.Content.ReadFromJsonAsync<JsonElement>();
        if(json.GetProperty("code").GetInt32()!=code)
            throw new InvalidOperationException($"{path}: expected {code}, got {json}");
        return json.TryGetProperty("data",out var data)?data:default;
    }
    private static async Task Login(HttpClient client,string name,string password)
    {
        var r=await Api(client,"auth/login",new{username=name,password});
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",r.GetProperty("token").GetString());
    }
    private static async Task<long> Scan(HttpClient client,string path,bool priv=false)
    {
        string libs="media/manage/library/libraries";
        var id=(await Api(client,libs,new{name=path,path,type=2,auto_scan=false,@private=priv})).GetProperty("id").GetInt64();
        var scan=libs+"/"+id+"/scan";await Api(client,scan,new{});
        for(var i=0;i<180;i++)
        {
            var state=(await Api(client,scan)).GetProperty("state").GetString();
            if(state=="completed")return id;
            if(state=="failed")throw new InvalidOperationException("scan failed");
            await Task.Delay(100);
        }
        throw new InvalidOperationException("scan timeout");
    }
    private static async Task Save(HttpClient client,string grade,object body)
    {
        var p=await Api(client,grade+"/preview",body);
        await Api(client,grade+"/confirm",new{previewId=p.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
    }
    private static async Task Freeze(TestWebAppFactory f,HttpClient owner,long id,long revision,long actor)
    {
        var endpoint="media/manage/content-grade/libraries/"+id+"/projection";
        var p=await Api(owner,endpoint+"/preview",new{expectedRevision=revision});
        var candidate=await Api(owner,endpoint+"/confirm",new{previewId=p.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        await using var scope=f.Services.CreateAsyncScope();
        var frozen=await LibraryRootDraftEndpoints.FreezeContentPublicationAsync(actor,id,candidate.GetProperty("projectionId").GetString()!,
            scope.ServiceProvider.GetRequiredService<OpenListDbContext>(),scope.ServiceProvider.GetRequiredService<MountService>(),default);
        await Assert.That(frozen).IsNotNull();
    }
    private static long[] Ids(JsonElement rows,string key="id")=>rows.EnumerateArray().Select(i=>i.GetProperty(key).GetInt64()).ToArray();
    private static async Task CheckPage(HttpClient owner,string path,long[] expected)
    {
        var page=await Api(owner,path);
        await Assert.That(page.GetProperty("total").GetInt32()).IsEqualTo(expected.Length);
        await Assert.That(Ids(page.GetProperty("content")).Order().SequenceEqual(expected.Order())).IsTrue();
    }
    private static async Task Watch(HttpClient owner,long item,long file,string token,int seconds,int code=200)
    {
        await Api(owner,"media/watch/report",new{item_id=item,file_id=file,token,position_seconds=seconds,duration_seconds=120},code);
    }

    // The hook runs only inside the isolated test host after the real playlist
    // service has saved, but before the endpoint's transaction commits.
    private sealed class HookPlaylist(IMediaPlaylistService inner,Action postSave) : IMediaPlaylistService
    {
        public Task<Resp<List<MediaPlaylistSummary>>> ListAsync(User u,CancellationToken ct=default)=>inner.ListAsync(u,ct);
        public Task<Resp<MediaPlaylistDetail>> GetAsync(long id,User u,CancellationToken ct=default)=>inner.GetAsync(id,u,ct);
        public Task<Resp<MediaPlaylistSummary>> CreateAsync(CreateMediaPlaylistReq req,User u,CancellationToken ct=default)=>inner.CreateAsync(req,u,ct);
        public async Task<Resp<MediaPlaylistSummary>> UpdateAsync(long id,UpdateMediaPlaylistReq req,User u,CancellationToken ct=default)
        {var r=await inner.UpdateAsync(id,req,u,ct);if(r.Code==200)postSave();return r;}
        public Task<Resp> DeleteAsync(long id,User u,CancellationToken ct=default)=>inner.DeleteAsync(id,u,ct);
        public Task<Resp<MediaPlaylistDetail>> AddItemAsync(long id,long item,User u,CancellationToken ct=default)=>inner.AddItemAsync(id,item,u,ct);
        public Task<Resp<MediaPlaylistDetail>> RemoveItemAsync(long id,long item,User u,CancellationToken ct=default)=>inner.RemoveItemAsync(id,item,u,ct);
        public Task<Resp<MediaPlaylistDetail>> ReorderAsync(long id,IReadOnlyList<long> ids,User u,CancellationToken ct=default)=>inner.ReorderAsync(id,ids,u,ct);
    }

    [Test]
    public async Task Frozen_Publication_Personal_Consumers_Keep_Hidden_History_And_Roll_Back_Stale_Write()
    {
        Action? hook=null;
        await using var f=new TestWebAppFactory(true,services=>services.Replace(ServiceDescriptor.Scoped<IMediaPlaylistService>(sp=>
            new HookPlaylist(new MediaPlaylistService(sp.GetRequiredService<OpenListDbContext>(),
                sp.GetRequiredService<IMediaLibraryService>()),()=>hook?.Invoke()))));
        f.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var owner=f.CreateClient();using var other=f.CreateClient();using var guest=f.CreateClient();
        await Assert.That(owner.BaseAddress!.IsLoopback&&owner.BaseAddress.Port!=5244&&owner.BaseAddress.Port>0).IsTrue();
        await f.SeedStorageAsync();
        foreach(var path in new[]{"Public/a","Public/a2","Pending/hidden","Second/b"})
            await f.WriteFileAsync("primary/"+path+".mp4",[1,2,3,4]);
        await f.WriteFileAsync("legacy/legacy.mp4",[5,6,7]);
        string pass=Guid.NewGuid().ToString("N");
        await f.SeedUserAsync("personalOwner",pass);await f.SeedUserAsync("personalOther",pass);
        await Login(owner,"personalOwner",pass);await Login(other,"personalOther",pass);
        var id=await Scan(owner,"/test/primary");var legacyLib=await Scan(owner,"/test/legacy");
        long actor,otherActor;
        Dictionary<string,(long File,long Item)> entries;
        await using(var scope=f.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            actor=await db.Users.Where(u=>u.Username=="personalOwner").Select(u=>u.Id).SingleAsync();
            otherActor=await db.Users.Where(u=>u.Username=="personalOther").Select(u=>u.Id).SingleAsync();
            var files=await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().ToListAsync();
            entries=files.ToDictionary(row=>Path.GetFileNameWithoutExtension(row.Path),row=>(row.Id,row.ItemId));
            var a=entries["a"];var a2=entries["a2"];
            if(a.Item!=a2.Item)
            {
                await db.MediaFiles.IgnoreQueryFilters().Where(row=>row.Id==a2.File).ExecuteUpdateAsync(s=>s.SetProperty(row=>row.ItemId,a.Item));
                entries["a2"]=(a2.File,a.Item);
            }
            await db.MediaItems.IgnoreQueryFilters().Where(i=>i.Id==a.Item)
                .ExecuteUpdateAsync(s=>s.SetProperty(i=>i.PosterPath,"/test/primary/Pending/hidden.mp4"));
        }
        var aId=entries["a"].Item;var aFile=entries["a"].File;var a2File=entries["a2"].File;
        var hidden=entries["hidden"].Item;var hiddenFile=entries["hidden"].File;
        var bId=entries["b"].Item;var bFile=entries["b"].File;
        var legacy=entries["legacy"].Item;var legacyFile=entries["legacy"].File;
        foreach(var key in new[]{"a","hidden","b","legacy"})
        {
            var e=entries[key];
            await Api(owner,"media/items/"+e.Item+"/state",new{favorite=true,watch_later=true,flagged=true,progress_seconds=15});
            await Api(owner,"media/files/"+e.File+"/state",new{position_seconds=15,duration_seconds=120});
            await Watch(owner,e.Item,e.File,key+"-session",0);
            await Watch(owner,e.Item,e.File,key+"-session",10);
            await Api(owner,"media/files/"+e.File+"/bookmarks",new{marks=new[]{5.0},intro=1.0,outro=2.0,version=0});
        }
        await Api(other,"media/items/"+aId+"/state",new{favorite=false,progress_seconds=3});
        var playlist=(await Api(owner,"media/playlists",new{name="Original playlist"})).GetProperty("id").GetInt64();
        var list="media/playlists/"+playlist;
        foreach(var item in new[]{aId,hidden,legacy,bId})await Api(owner,list+"/items",new{item_id=item});
        string grade="media/manage/content-grade/libraries/"+id;
        await Save(owner,grade,new{expectedRevision=0,scope="library",grade="ordinary",visibility="public",review="approved"});
        await Save(owner,grade,new{expectedRevision=1,scope="file",fileId=hiddenFile,review="pending"});
        await Freeze(f,owner,id,2,actor);
        var expected=new[]{aId,bId,legacy};
        foreach(var path in new[]{"media/favorites","media/in-progress","media/watch-later","media/flagged"})
            await CheckPage(owner,path,expected);
        var unseen=await Api(owner,"media/unseen?library_id="+id);
        await Assert.That(!Ids(unseen.GetProperty("content")).Contains(hidden)).IsTrue();
        var batch=await Api(owner,"media/items/states",new{item_ids=new[]{aId,hidden,legacy,bId}});
        await Assert.That(Ids(batch,"item_id").SequenceEqual(new[]{aId,legacy,bId})).IsTrue();
        await Api(owner,"media/items/"+hidden+"/state",code:404);
        await Api(owner,"media/items/"+hidden+"/state",new{favorite=false},404);
        await Api(owner,"media/files/"+hiddenFile+"/state",new{position_seconds=0},404);
        await Api(owner,"media/files/"+hiddenFile+"/bookmarks",code:404);
        await Api(owner,"media/files/"+hiddenFile+"/bookmarks",new{marks=new[]{8.0},intro=0,outro=0,version=1},404);
        await Watch(owner,hidden,hiddenFile,"denied",1,404);
        await Watch(owner,legacy,hiddenFile,"cross-file",1,404);
        await Watch(owner,aId,a2File,"a-session",11,400);
        await Api(owner,"media/watch/report",new{item_id=aId,token="no-file",position_seconds=1},404);
        await Watch(owner,aId,aFile,"a-session",20);
        await Api(owner,"media/files/"+aFile+"/state",new{position_seconds=26});
        await Api(owner,"media/files/"+aFile+"/bookmarks",new{marks=new[]{12.0},intro=2.0,outro=3.0,version=1});
        await Assert.That((await Api(owner,"media/files/"+aFile+"/bookmarks")).GetProperty("marks")[0].GetDouble()).IsEqualTo(12);
        await Assert.That((await Api(other,"media/items/"+aId+"/state")).GetProperty("progress_seconds").GetInt32()).IsEqualTo(3);
        await Api(other,list,code:404);
        using(var denied=await guest.GetAsync("/api/media/favorites"))await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);

        var history=await Api(owner,"media/watch/history?days=30&limit=200");
        await Assert.That(Ids(history,"item_id").Order().SequenceEqual(expected.Order())).IsTrue();
        await Assert.That((await Api(owner,"media/watch/stats?days=30")).GetProperty("total_seconds").GetInt64()).IsEqualTo(40L);
        var taste=await Api(owner,"media/taste?days=30");
        await Assert.That(taste.GetProperty("favoriteCount").GetInt32()).IsEqualTo(3);
        await Assert.That(taste.GetProperty("totalWatchSeconds").GetInt64()).IsEqualTo(40L);
        var statePage=await Api(owner,"media/favorites");
        var aDto=statePage.GetProperty("content").EnumerateArray().Single(x=>x.GetProperty("id").GetInt64()==aId);
        await Assert.That(!aDto.TryGetProperty("poster_path",out var poster)||poster.ValueKind==JsonValueKind.Null).IsTrue();

        var summaries=await Api(owner,"media/playlists");
        var summary=summaries.EnumerateArray().Single();
        await Assert.That(summary.GetProperty("item_count").GetInt32()).IsEqualTo(3);
        await Assert.That(summary.GetProperty("preview_item_ids").EnumerateArray().All(x=>x.GetInt64()!=hidden)).IsTrue();
        await Assert.That(Ids((await Api(owner,list)).GetProperty("items")).SequenceEqual(new[]{aId,legacy,bId})).IsTrue();
        var renamed=await Api(owner,list+"/update",new{name="Renamed"});
        await Assert.That(renamed.GetProperty("item_count").GetInt32()).IsEqualTo(3);
        var reordered=await Api(owner,list+"/items/reorder",new{item_ids=new[]{bId,aId,legacy}});
        await Assert.That(Ids(reordered.GetProperty("items")).SequenceEqual(new[]{bId,aId,legacy})).IsTrue();
        await Api(owner,list+"/items/reorder",new{item_ids=new[]{hidden,bId}},404);
        await Api(owner,list+"/items/remove",new{item_id=hidden},404);
        await Api(owner,list+"/items",new{item_id=hidden},404);
        await Api(owner,"media/playlists/add",new{item_id=hidden,name="Must rollback"},404);
        await Assert.That((await Api(owner,"media/playlists")).GetArrayLength()).IsEqualTo(1);
        await using(var scope=f.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var raw=await db.MediaPlaylistItems.AsNoTracking().Where(x=>x.PlaylistId==playlist).OrderBy(x=>x.Position).Select(x=>x.ItemId).ToArrayAsync();
            await Assert.That(raw.SequenceEqual(new[]{bId,hidden,aId,legacy})).IsTrue();
            await Assert.That(await db.UserMediaStates.AnyAsync(x=>x.UserId==actor&&x.ItemId==hidden&&x.Favorite)).IsTrue();
            await Assert.That(await db.UserMediaFileStates.AnyAsync(x=>x.UserId==actor&&x.FileId==hiddenFile)).IsTrue();
            await Assert.That(await db.MediaWatchSessions.AnyAsync(x=>x.UserId==actor&&x.Token=="hidden-session")).IsTrue();
            await Assert.That(await db.MediaWatchSessions.AnyAsync(x=>x.Token=="cross-file"||x.Token=="denied"||x.Token=="no-file")).IsFalse();
            await Assert.That(await db.Set<PlaybackMarks>().AnyAsync(x=>x.UserId==actor&&x.FileId==hiddenFile&&x.Version==1)).IsTrue();
            await Assert.That(await db.MediaPlaylists.CountAsync()).IsEqualTo(1);
            // A stale historical file-state row from another item is not
            // exposed under a currently visible published item.
            db.UserMediaFileStates.Add(new UserMediaFileState{UserId=otherActor,ItemId=aId,FileId=hiddenFile,PositionSeconds=19});
            await db.SaveChangesAsync();
        }
        await Assert.That((await Api(other,"media/items/"+aId+"/file-states")).GetArrayLength()).IsEqualTo(0);

        // Simulate a physical source change exactly after the service has saved
        // an operation, and prove the independent scope recheck rolls it back.
        var physical=f.ResolvePath("primary/Second/b.mp4");
        hook=()=>File.SetLastWriteTimeUtc(physical,DateTime.UtcNow.AddMinutes(-8));
        await Api(owner,list+"/update",new{name="Must not commit"},409);
        hook=null;
        await Assert.That((await Api(owner,list)).GetProperty("name").GetString()).IsEqualTo("Renamed");
        await Api(owner,"media/items/"+bId+"/state",new{favorite=false},404);
        await using(var scope=f.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.MediaPlaylists.AsNoTracking().Where(x=>x.Id==playlist).Select(x=>x.Name).SingleAsync()).IsEqualTo("Renamed");
            await Assert.That(await db.UserMediaStates.AnyAsync(x=>x.UserId==actor&&x.ItemId==bId&&x.Favorite)).IsTrue();
        }
        // Progress clear touches current eligible files only.
        await Api(owner,"media/items/"+aId+"/progress/clear",new{});
        await Assert.That((await Api(owner,"media/items/"+aId+"/state")).GetProperty("progress_seconds").GetInt32()).IsEqualTo(0);
        await Assert.That(File.ReadAllBytes(f.ResolvePath("primary/Pending/hidden.mp4")).SequenceEqual(new byte[]{1,2,3,4})).IsTrue();
    }
}