using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Endpoints;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class StandaloneWorkManagementApiTests
{
    private const string Path="media/manage/standalone-works";
    // Preserve real elapsed/UTC timing while making the sub-microsecond
    // digit deterministic for the cross-provider receipt round-trip.
    private sealed class FractionalClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            var ticks=DateTimeOffset.UtcNow.UtcTicks;
            return new DateTimeOffset(ticks-ticks%10+7,TimeSpan.Zero);
        }
    }
    private static async Task<JsonElement> Api(HttpClient client,string path,object? body=null,int code=200)
    {
        using var response=body==null?await client.GetAsync("/api/"+path):await client.PostAsJsonAsync("/api/"+path,body);
        await Assert.That((int)response.StatusCode).IsEqualTo(200);
        var json=await response.Content.ReadFromJsonAsync<JsonElement>();
        if(json.GetProperty("code").GetInt32()!=code)throw new InvalidOperationException("Expected "+code+" for "+path+", actual "+json);
        return json.TryGetProperty("data",out var data)?data:default;
    }
    private static async Task Login(HttpClient client,string name="admin",string password="admin")
    {
        var login=await Api(client,"auth/login",new {username=name,password});
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",login.GetProperty("token").GetString());
    }
    [Test]
    public async Task Default_gate_has_no_library_or_creation_access()
    {
        using var database=await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory=new TestWebAppFactory();
        if(database.IsPostgres)factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var admin=factory.CreateClient();await database.VerifyHostAsync(factory,admin);await Login(admin);
        await Assert.That((await Api(admin,Path+"/capability")).GetProperty("enabled").GetBoolean()).IsFalse();
        await Api(admin,Path+"/libraries",code:403);
        await Api(admin,Path+"/libraries/1/preview",new {title="not opened",type=0},403);
        await Api(admin,Path+"/libraries/1/confirm",new {previewId=Guid.NewGuid(),requestId=Guid.NewGuid()},403);
        await using var scope=factory.Services.CreateAsyncScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        await Assert.That(await db.MediaItems.IgnoreQueryFilters().AnyAsync(i=>i.WorkOrigin==MediaWorkOrigin.Standalone)).IsFalse();
    }
    [Test]
    public async Task Explicit_admin_private_library_creates_real_distinct_null_ids_with_atomic_receipt_and_preserves_legacy_history()
    {
        using var database=await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory=new TestWebAppFactory(false,s=>{
            s.Replace(ServiceDescriptor.Singleton(new StandaloneWorkRuntime(true,1)));s.AddSingleton(new GlobalTokenEpoch(null));
            s.Replace(ServiceDescriptor.Singleton<TimeProvider>(new FractionalClock()));
        });
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var admin=factory.CreateClient();using var ordinary=factory.CreateClient();
        await database.VerifyHostAsync(factory,admin);
        await factory.SeedStorageAsync();await factory.WriteFileAsync("standalone-fixture/ordinary.txt",[1]);await factory.WriteFileAsync("public-fixture/ordinary.txt",[2]);
        await factory.SeedUserAsync("standalone-reader","synthetic-reader-pass");await Login(admin);await Login(ordinary,"standalone-reader","synthetic-reader-pass");
        await Assert.That((await Api(admin,Path+"/capability")).GetProperty("enabled").GetBoolean()).IsTrue();
        await Api(ordinary,Path+"/libraries",code:403);
        const string libs="media/manage/library/libraries";
        var library=await Api(admin,libs,new {name="Standalone synthetic private",path="/test/standalone-fixture",type=2,auto_scan=false,@private=true});
        var libraryId=library.GetProperty("id").GetInt64();
        var pub=await Api(admin,libs,new {name="Synthetic public",path="/test/public-fixture",type=2,auto_scan=false,@private=false});
        var publicId=pub.GetProperty("id").GetInt64();
        var eligible=(await Api(admin,Path+"/libraries")).GetProperty("libraries").EnumerateArray().ToArray();
        await Assert.That(eligible.Select(x=>x.GetProperty("id").GetInt64()).SequenceEqual(new[]{libraryId})).IsTrue();
        await Api(admin,Path+"/libraries/"+publicId+"/preview",new {title="not an eligible library",type=0},404);
        long ordinaryId;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();var at=DateTimeOffset.UtcNow;
            var legacy=new MediaItem{LibraryId=libraryId,DirectoryPath="/test/standalone-fixture",Title="Ordinary old catalog",Status=MediaItemStatus.Ignored,UpdatedAt=at,CreatedAt=at};
            db.Add(legacy);await db.SaveChangesAsync();ordinaryId=legacy.Id;
            db.Add(new UserMediaState{UserId=1,ItemId=legacy.Id,Favorite=true,ProgressSeconds=13,UpdatedAt=at});await db.SaveChangesAsync();
        }
        var route=Path+"/libraries/"+libraryId;
        var metadata=new {title="Synthetic no-file work",type=0,originalTitle="Original",year=2026,overview="Metadata only"};
        await Api(admin,route+"/preview",new {title="",type=0},400);
        async Task<Guid> Preview()
        {
            var preview=await Api(admin,route+"/preview",metadata);
            await Assert.That(preview.GetProperty("directoryPath").ValueKind).IsEqualTo(JsonValueKind.Null);
            await Assert.That(preview.GetProperty("fileCount").GetInt32()).IsEqualTo(0);
            await Assert.That(preview.GetProperty("playbackGrant").GetBoolean()).IsFalse();
            return preview.GetProperty("previewId").GetGuid();
        }
        var previewId=await Preview();var requestId=Guid.NewGuid();
        var first=await Api(admin,route+"/confirm",new {previewId,requestId});
        var firstId=first.GetProperty("result").GetProperty("itemId").GetInt64();
        await Assert.That(first.GetProperty("directoryPath").ValueKind).IsEqualTo(JsonValueKind.Null);
        // The received result and stored immutable receipt must both agree
        // exactly with the timestamp actually persisted by this provider.
        await Assert.That(factory.Services.GetRequiredService<TimeProvider>().GetUtcNow().UtcTicks%10).IsEqualTo(7L);
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var persisted=await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i=>i.Id==firstId&&i.LibraryId==libraryId);
            var receipt=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleAsync(r=>r.RequestId==requestId);
            using var document=JsonDocument.Parse(receipt.ResultJson);
            var receiptAt=document.RootElement.GetProperty("Result").GetProperty("CreatedAt").GetDateTimeOffset();
            var firstAt=first.GetProperty("result").GetProperty("createdAt").GetDateTimeOffset();
            await Assert.That(persisted.CreatedAt.UtcTicks%10).IsEqualTo(db.Database.IsNpgsql()?0L:7L);
            await Assert.That(firstAt).IsEqualTo(persisted.CreatedAt);
            await Assert.That(receiptAt).IsEqualTo(persisted.CreatedAt);
        }
        var replay=await Api(admin,route+"/confirm",new {previewId,requestId});
        await Assert.That(replay.GetProperty("result").GetProperty("itemId").GetInt64()).IsEqualTo(firstId);
        await Api(admin,route+"/confirm",new {previewId,requestId=Guid.NewGuid()},409);
        var secondPreview=await Preview();var second=await Api(admin,route+"/confirm",new {previewId=secondPreview,requestId=Guid.NewGuid()});
        var secondId=second.GetProperty("result").GetProperty("itemId").GetInt64();
        await Assert.That(secondId>firstId&&firstId>ordinaryId).IsTrue();
        var list=await Api(admin,route);
        await Assert.That(list.GetProperty("works").EnumerateArray().Select(x=>x.GetProperty("itemId").GetInt64()).SequenceEqual(new[]{firstId,secondId})).IsTrue();
        var regular=await Api(admin,"media/items?library_id="+libraryId);
        await Assert.That(regular.GetProperty("total").GetInt32()).IsEqualTo(1);
        await Api(admin,"media/items/"+firstId,code:404);await Api(ordinary,"media/items/"+firstId,code:404);
        // Put a legitimate historical orphan at the next synthetic SQLite identity;
        // the admin creation transaction must not assume that history is its own.
        var historicNext=secondId+1;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            db.Add(new UserMediaState{UserId=1,ItemId=historicNext,WatchLater=true,ProgressSeconds=29,UpdatedAt=DateTimeOffset.UtcNow});await db.SaveChangesAsync();
        }
        var conflicted=await Preview();await Api(admin,route+"/confirm",new {previewId=conflicted,requestId=Guid.NewGuid()},409);
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var works=await db.MediaItems.IgnoreQueryFilters().Where(i=>i.WorkOrigin==MediaWorkOrigin.Standalone).OrderBy(i=>i.Id).ToListAsync();
            await Assert.That(works.Select(i=>i.Id).SequenceEqual(new[]{firstId,secondId})).IsTrue();
            await Assert.That(works.All(i=>i.DirectoryPath==null&&i.SourceRootDraftId==null&&i.Status==MediaItemStatus.Ignored)).IsTrue();
            await Assert.That(await db.MediaFiles.IgnoreQueryFilters().AnyAsync(f=>f.ItemId==firstId||f.ItemId==secondId)).IsFalse();
            await Assert.That(await db.Set<MediaTextIndex>().AnyAsync(t=>t.ItemId==firstId||t.ItemId==secondId)).IsFalse();
            await Assert.That(await db.Set<MediaTextIndex>().AnyAsync(t=>t.ItemId==ordinaryId)).IsTrue();
            await Assert.That(await db.Set<MediaPlaybackUnit>().AnyAsync(u=>u.ItemId==firstId||u.ItemId==secondId)).IsFalse();
            await Assert.That(await db.Set<MediaFileResourceLink>().AnyAsync(f=>f.ItemId==firstId||f.ItemId==secondId)).IsFalse();
            await Assert.That(await db.Set<MediaLibrarySourceLink>().AnyAsync(f=>f.ItemId==firstId||f.ItemId==secondId)).IsFalse();
            await Assert.That(await db.Set<MediaWorkOwnership>().CountAsync(o=>o.PrimaryLibraryId==libraryId&& (o.ItemId==firstId||o.ItemId==secondId))).IsEqualTo(2);
            await Assert.That(await db.Set<MediaLibraryItemLink>().CountAsync(o=>o.LibraryId==libraryId&& (o.ItemId==firstId||o.ItemId==secondId))).IsEqualTo(2);
            await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync(r=>r.ResultJson.Contains("standalone_metadata_create"))).IsEqualTo(2);
            await Assert.That((await db.UserMediaStates.SingleAsync(s=>s.ItemId==ordinaryId)).ProgressSeconds).IsEqualTo(13L);
            await Assert.That((await db.UserMediaStates.SingleAsync(s=>s.ItemId==historicNext)).ProgressSeconds).IsEqualTo(29L);
            await Assert.That(await db.MediaItems.IgnoreQueryFilters().AnyAsync(i=>i.Id==historicNext)).IsFalse();
        }
        var stale=await Preview();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();await db.MediaLibraries.Where(l=>l.Id==libraryId).ExecuteUpdateAsync(u=>u.SetProperty(l=>l.Name,"Synthetic changed"));
        }
        await Api(admin,route+"/confirm",new {previewId=stale,requestId=Guid.NewGuid()},409);
        // Do not relax current result equality: a later real (synthetic)
        // metadata change must still make the old immutable receipt inert.
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.MediaItems.IgnoreQueryFilters().Where(i=>i.Id==firstId&&i.LibraryId==libraryId)
                .ExecuteUpdateAsync(s=>s.SetProperty(i=>i.Title,"Synthetic later title"))).IsEqualTo(1);
        }
        using var rejected=await admin.PostAsJsonAsync("/api/"+route+"/confirm",new {previewId,requestId});
        await Assert.That((int)rejected.StatusCode).IsEqualTo(200);
        var denied=await rejected.Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That(denied.GetProperty("code").GetInt32()).IsEqualTo(409);
        await Assert.That(denied.GetProperty("message").GetString()).IsEqualTo("standalone_receipt_review_required");
    }

    [Test]
    public async Task Standalone_admin_UI_creates_metadata_only_in_real_isolated_edge()
    {
        var script=Environment.GetEnvironmentVariable("OPENLIST_STANDALONE_UI_EDGE_SCRIPT");
        if(string.IsNullOrWhiteSpace(script))return;
        await using var factory=new TestWebAppFactory(false,s=>{s.Replace(ServiceDescriptor.Singleton(new StandaloneWorkRuntime(true,1)));s.AddSingleton(new GlobalTokenEpoch(null));});
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var admin=factory.CreateClient();
        await factory.SeedStorageAsync();await factory.WriteFileAsync("edge-standalone-fixture/ordinary.txt",[1]);await Login(admin);
        var lib=await Api(admin,"media/manage/library/libraries",new {name="Synthetic Edge private",path="/test/edge-standalone-fixture",type=2,auto_scan=false,@private=true});
        var id=lib.GetProperty("id").GetInt64();
        var processInfo=new System.Diagnostics.ProcessStartInfo("node"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,WorkingDirectory=System.IO.Path.GetDirectoryName(script)!};
        foreach(var arg in new[]{script,admin.BaseAddress!.GetLeftPart(UriPartial.Authority),id.ToString()})processInfo.ArgumentList.Add(arg);
        var token=admin.DefaultRequestHeaders.GetValues("Authorization").Single();processInfo.Environment["OPENLIST_STANDALONE_UI_TOKEN"]=token;
        using var process=System.Diagnostics.Process.Start(processInfo)??throw new InvalidOperationException("Edge unavailable");
        var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try{await process.WaitForExitAsync(timeout.Token);}catch(OperationCanceledException){process.Kill(entireProcessTree:true);throw;}
        var output=(await stdout).Replace(token,"[synthetic token redacted]");Console.WriteLine(output);
        if(process.ExitCode!=0)throw new InvalidOperationException(output+"\n"+(await stderr).Replace(token,"[synthetic token redacted]"));
        await Assert.That(output.Contains("PASS exact one real admin work",StringComparison.Ordinal)).IsTrue();
        await using var scope=factory.Services.CreateAsyncScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var item=await db.MediaItems.IgnoreQueryFilters().SingleAsync(i=>i.WorkOrigin==MediaWorkOrigin.Standalone);
        await Assert.That(item.DirectoryPath==null&&item.LibraryId==id&&item.Title=="Synthetic Edge standalone").IsTrue();
        await Assert.That(await db.MediaFiles.IgnoreQueryFilters().AnyAsync(f=>f.ItemId==item.Id)).IsFalse();
        await Assert.That(await db.Set<MediaPlaybackUnit>().AnyAsync(u=>u.ItemId==item.Id)).IsFalse();
        await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(1);
    }
}
