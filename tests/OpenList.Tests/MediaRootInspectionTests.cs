using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public class MediaRootInspectionTests
{
    [Test]
    public async Task Inspection_Reads_All_Reserved_Roots_And_Primary_But_Does_Not_Index_Or_Grant_Ownership()
    {
        await using var factory = new TestWebAppFactory();
        using var admin = factory.CreateClient();
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("primary/show/a.mp4", [1,2,3]);
        await factory.WriteFileAsync("primary/other/foreign.mp4", [8,9]);
        await factory.WriteFileAsync("extra/qualifying.mp4", [4,5,6,7]);
        await factory.WriteFileAsync("extra/excluded.mp4", [0]);
        await factory.WriteFileAsync("extra/notes.nfo", [9,9,9]);
        Directory.CreateDirectory(factory.ResolvePath("empty"));
        var password=Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("inspectionTester",password);
        await factory.SeedUserAsync("inspectionOther",password);
        async Task<JsonElement> Api(string route, object? body=null, int code=200, HttpClient? client=null)
        {
            client ??= admin;
            using var res = body==null?await client.GetAsync("/api/"+route):await client.PostAsJsonAsync("/api/"+route,body);
            res.EnsureSuccessStatusCode();
            var json=await res.Content.ReadFromJsonAsync<JsonElement>();
            await Assert.That(json.GetProperty("code").GetInt32()).IsEqualTo(code);
            return json.TryGetProperty("data",out var data)?data:default;
        }
        var login=await Api("auth/login",new {username="inspectionTester",password});
        admin.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",login.GetProperty("token").GetString());
        using var other=factory.CreateClient();
        var otherLogin=await Api("auth/login",new {username="inspectionOther",password},client:other);
        other.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",otherLogin.GetProperty("token").GetString());
        const string libs="media/manage/library/libraries";
        var lib=await Api(libs,new {name="Inspection",path="/test/primary",type=2,auto_scan=false,@private=true,exclude_regexes="excluded\\.mp4$"});
        var id=lib.GetProperty("id").GetInt64();
        await Api(libs,new {name="Nested owner",path="/test/primary/other",type=2,auto_scan=false,@private=true});
        var roots=$"{libs}/{id}/roots";
        var inspect=roots+"/inspection";
        await Api(inspect,new {},409);
        var empty=await Api(inspect+"/latest");
        await Assert.That(empty.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined).IsTrue();
        var draftPreview=await Api(roots+"/preview",new {paths=new[]{"/test/extra","/test/empty"}});
        var staged=await Api(roots+"/confirm",new {previewId=draftPreview.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        foreach(var draft in staged.GetProperty("drafts").EnumerateArray())
        {
            var endpoint=roots+"/"+draft.GetProperty("id").GetInt64()+"/reservation";
            var p=await Api(endpoint+"/preview",new {action="reserve"});
            await Api(endpoint+"/confirm",new {previewId=p.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        }
        var report=await Api(inspect,new {});
        await Assert.That(report.GetProperty("status").GetString()).IsEqualTo("complete_read_only");
        await Assert.That(report.GetProperty("canActivate").GetBoolean()).IsFalse();
        var rows=report.GetProperty("roots").EnumerateArray().ToArray();
        await Assert.That(rows.Length).IsEqualTo(3);
        var primary=rows.Single(r=>r.GetProperty("kind").GetString()=="primary");
        var additional=rows.Single(r=>r.GetProperty("path").GetString()=="/test/extra");
        var zero=rows.Single(r=>r.GetProperty("path").GetString()=="/test/empty");
        await Assert.That(primary.GetProperty("videos").GetInt32()).IsEqualTo(1);
        await Assert.That(primary.GetProperty("skippedBoundaries").GetInt32()).IsEqualTo(1);
        await Assert.That(primary.GetProperty("bytes").GetInt64()).IsEqualTo(3);
        await Assert.That(additional.GetProperty("videos").GetInt32()).IsEqualTo(1);
        await Assert.That(additional.GetProperty("filteredVideos").GetInt32()).IsEqualTo(1);
        await Assert.That(additional.GetProperty("bytes").GetInt64()).IsEqualTo(4);
        await Assert.That(zero.GetProperty("directories").GetInt32()).IsEqualTo(1);
        await Assert.That(zero.GetProperty("videos").GetInt32()).IsEqualTo(0);
        var latest=await Api(inspect+"/latest");
        await Assert.That(latest.GetProperty("id").GetString()).IsEqualTo(report.GetProperty("id").GetString());
        await Assert.That(latest.GetProperty("status").GetString()).IsEqualTo("historical_read_only");
        var otherLatest=await Api(inspect+"/latest",client:other);
        await Assert.That(otherLatest.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined).IsTrue();
        using var guest=factory.CreateClient();
        using var denied=await guest.PostAsJsonAsync("/api/"+inspect,new {});
        await Assert.That((int)denied.StatusCode).IsEqualTo(401);
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(0);
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(0);
            await Assert.That(await db.MediaScanLogs.CountAsync()).IsEqualTo(0);
            var decisions=await db.Set<MediaDecision>().AsNoTracking().Where(d=>d.RequestId.StartsWith("root-inspection:")).ToListAsync();
            await Assert.That(decisions.Count).IsEqualTo(1);
            await Assert.That(decisions[0].Input.Contains("qualifying.mp4")).IsFalse();
            await Assert.That(decisions[0].Result.Contains("qualifying.mp4")).IsFalse();
            var ownership=await OpenList.Media.Services.MediaActiveRootResolver.CaptureAsync(db,default);
            await Assert.That(ownership.Resolve("/test/extra/qualifying.mp4")).IsNull();
            await Assert.That(ownership.OwnsForMutation(id,"/test/extra/qualifying.mp4")).IsFalse();
        }
        await Assert.That((await File.ReadAllBytesAsync(factory.ResolvePath("extra/qualifying.mp4"))).SequenceEqual(new byte[]{4,5,6,7})).IsTrue();
    }

    [Test]
    public async Task Incomplete_Deep_Traversal_And_Disabled_Mount_Never_Replace_Previous_Inspection()
    {
        await using var factory=new TestWebAppFactory();
        using var admin=factory.CreateClient();
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("primary/a.mp4",[1,2,3]);
        await factory.WriteFileAsync("extra/b.mp4",[4,5,6]);
        var password=Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("inspectionLimits",password);
        async Task<JsonElement> Api(string route,object? body=null,int code=200)
        {
            using var res=body==null?await admin.GetAsync("/api/"+route):await admin.PostAsJsonAsync("/api/"+route,body);
            res.EnsureSuccessStatusCode();
            var json=await res.Content.ReadFromJsonAsync<JsonElement>();
            await Assert.That(json.GetProperty("code").GetInt32()).IsEqualTo(code);
            return json.TryGetProperty("data",out var data)?data:default;
        }
        var token=await Api("auth/login",new{username="inspectionLimits",password});
        admin.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",token.GetProperty("token").GetString());
        var lib=await Api("media/manage/library/libraries",new{name="Limits",path="/test/primary",type=2,auto_scan=false});
        var id=lib.GetProperty("id").GetInt64();
        var roots=$"media/manage/library/libraries/{id}/roots";
        var p=await Api(roots+"/preview",new{paths=new[]{"/test/extra"}});
        var staged=await Api(roots+"/confirm",new{previewId=p.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var draftId=staged.GetProperty("drafts")[0].GetProperty("id").GetInt64();
        var reservation=roots+"/"+draftId+"/reservation";
        var preview=await Api(reservation+"/preview",new{action="reserve"});
        await Api(reservation+"/confirm",new{previewId=preview.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var inspect=roots+"/inspection";
        var first=await Api(inspect,new{});
        long storageId;
        await using(var scope=factory.Services.CreateAsyncScope())
            storageId=await scope.ServiceProvider.GetRequiredService<OpenListDbContext>().Storages.Select(s=>s.Id).SingleAsync();
        await Api("admin/storage/disable?id="+storageId,new{});
        await Api(inspect,new{},409);
        await Assert.That((await Api(inspect+"/latest")).GetProperty("id").GetString()).IsEqualTo(first.GetProperty("id").GetString());
        await Api("admin/storage/enable?id="+storageId,new{});
        // New explicit inspection is allowed if the durable mount configuration is
        // unchanged; historic runtime epochs are not used as activation evidence.
        var second=await Api(inspect,new{});
        await Assert.That(second.GetProperty("id").GetString()).IsNotEqualTo(first.GetProperty("id").GetString());
        await factory.WriteFileAsync("extra/"+string.Join("/",Enumerable.Repeat("d",66))+"/deep.mp4",[7]);
        await Api(inspect,new{},409);
        await Assert.That((await Api(inspect+"/latest")).GetProperty("id").GetString()).IsEqualTo(second.GetProperty("id").GetString());
        await using var local=factory.Services.CreateAsyncScope();
        var db=local.ServiceProvider.GetRequiredService<OpenListDbContext>();
        await Assert.That(await db.Set<MediaDecision>().CountAsync(d=>d.RequestId.StartsWith("root-inspection:"))).IsEqualTo(2);
        await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(0);
        await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(0);
        await Assert.That(await db.MediaScanLogs.CountAsync()).IsEqualTo(0);
    }
}
