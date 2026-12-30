using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Configuration;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class MediaRootBatchTests
{
    [Test]
    public async Task Batch_Only_Explicit_Owned_Canonical_Roots_Keep_Per_Root_Transactions_And_Receipts()
    {
        await using var factory = new TestWebAppFactory();
        using var owner = factory.CreateClient();
        using var other = factory.CreateClient();
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("primary/main.mp4", [1,2]);
        await factory.WriteFileAsync("first/first.mp4", [3,4]);
        await factory.WriteFileAsync("second/a.mp4", [5,6]);
        await factory.WriteFileAsync("second/b.mp4", [7,8]);
        await factory.WriteFileAsync("third/not_indexed.mp4", [9,10]);
        var pass=Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("batchOwner",pass);
        await factory.SeedUserAsync("batchOther",pass);
        async Task<JsonElement> Api(string path, object? body=null, int code=200, HttpClient? client=null)
        {
            client ??= owner;
            using var response=body==null?await client.GetAsync("/api/"+path):await client.PostAsJsonAsync("/api/"+path,body);
            response.EnsureSuccessStatusCode();
            var json=await response.Content.ReadFromJsonAsync<JsonElement>();
            await Assert.That(json.GetProperty("code").GetInt32()).IsEqualTo(code);
            return json.TryGetProperty("data",out var data)?data:default;
        }
        foreach(var (client,name) in new[]{(owner,"batchOwner"),(other,"batchOther")})
        {
            var login=await Api("auth/login",new {username=name,password=pass},client:client);
            client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",login.GetProperty("token").GetString());
        }
        const string libs="media/manage/library/libraries";
        var lib=await Api(libs,new {name="Batch",path="/test/primary",type=2,auto_scan=false,@private=true});
        var id=lib.GetProperty("id").GetInt64();
        var roots=libs+"/"+id+"/roots";
        var draftPlan=await Api(roots+"/preview",new {paths=new[]{"/test/first","/test/second","/test/third"}});
        var drafts=(await Api(roots+"/confirm",new {previewId=draftPlan.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")}))
            .GetProperty("drafts").EnumerateArray().ToArray();
        long Root(string p)=>drafts.Single(d=>d.GetProperty("path").GetString()==p).GetProperty("id").GetInt64();
        var first=Root("/test/first"); var second=Root("/test/second"); var third=Root("/test/third");
        foreach(var d in new[]{first,second,third})
        {
            var reserve=roots+"/"+d+"/reservation";
            var plan=await Api(reserve+"/preview",new {action="reserve"});
            await Api(reserve+"/confirm",new {previewId=plan.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        }
        async Task<string> Canonical(long d)
        {
            var pilot=roots+"/"+d+"/pilot";
            var preview=await Api(pilot+"/preview",new {});
            var indexed=await Api(pilot+"/confirm",new {previewId=preview.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
            var generation=indexed.GetProperty("generation").GetString()!;
            await Api(pilot+"/canonical",new {generation});
            return generation;
        }
        var g1=await Canonical(first);var g2=await Canonical(second);
        string batch=roots+"/batch";
        var candidates=await Api(batch+"/candidates");
        await Assert.That(candidates.GetProperty("roots").GetArrayLength()).IsEqualTo(2);
        await Assert.That((await Api(batch+"/candidates",client:other)).GetProperty("roots").GetArrayLength()).IsEqualTo(0);
        await Api(batch+"/preview",new {draftIds=new[]{first,third}},409);
        await Api(batch+"/preview",new {draftIds=new[]{first,first}},400);
        await Api(batch+"/preview",new {draftIds=new[]{first}},409,other);
        await Assert.That((await Api(batch+"/latest")).ValueKind).IsEqualTo(JsonValueKind.Null);
        var abandoned=await Api(batch+"/preview",new {draftIds=new[]{first,second}});
        await Assert.That((await Api(batch+"/latest")).ValueKind).IsEqualTo(JsonValueKind.Null);
        // Other administrators cannot consume an owner's preview.
        await Api(batch+"/confirm",new {previewId=abandoned.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")},409,other);
        var planBatch=await Api(batch+"/preview",new {draftIds=new[]{second,first}});
        var requestId=Guid.NewGuid().ToString("N");
        var input=new {previewId=planBatch.GetProperty("previewId").GetString(),requestId};
        var items=(await Api("media/items?library_id="+id)).GetProperty("content").EnumerateArray().ToArray();
        long Item(string path)=>items.Single(i=>i.GetProperty("directory_path").GetString()==path).GetProperty("id").GetInt64();
        long i1=Item("/test/first/first.mp4"),i2=Item("/test/second/a.mp4"),i3=Item("/test/second/b.mp4");
        var a=(await Api("media/items/"+i2+"/files"))[0].GetProperty("id").GetInt64();
        var f1=(await Api("media/items/"+i1+"/files"))[0].GetProperty("id").GetInt64();
        await Api("media/items/"+i1+"/state",new {favorite=true,progress_seconds=12});
        await factory.WriteFileAsync("first/new.mp4", [11,12]);
        await factory.WriteFileAsync("second/new.mp4", [13,14]);
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.Id==a).ExecuteUpdateAsync(s=>s.SetProperty(f=>f.ItemId,i3));
        }
        var result=await Api(batch+"/confirm",input);
        await Assert.That(result.GetProperty("status").GetString()).IsEqualTo("partial_or_review");
        var rows=result.GetProperty("roots").EnumerateArray().ToArray();
        await Assert.That(rows[0].GetProperty("draftId").GetInt64()).IsEqualTo(first);
        await Assert.That(rows[0].GetProperty("status").GetString()).IsEqualTo("completed");
        var ng1=rows[0].GetProperty("generation").GetString()!;
        await Assert.That(ng1).IsNotEqualTo(g1);
        await Assert.That(rows[1].GetProperty("draftId").GetInt64()).IsEqualTo(second);
        await Assert.That(rows[1].GetProperty("status").GetString()).IsEqualTo("failed");
        await Assert.That(rows[1].GetProperty("message").GetString()).IsEqualTo("canonical grouping changed; preserve prior association");
        await Assert.That((await Api(roots+"/"+first+"/pilot")).GetProperty("generation").GetString()).IsEqualTo(ng1);
        await Assert.That((await Api(roots+"/"+second+"/pilot")).GetProperty("generation").GetString()).IsEqualTo(g2);
        await Assert.That((await Api(roots+"/"+third+"/pilot")).GetProperty("status").GetString()).IsEqualTo("not_indexed");
        await Assert.That((await Api("media/items/"+i1+"/files"))[0].GetProperty("id").GetInt64()).IsEqualTo(f1);
        await Assert.That((await Api("media/items/"+i1+"/state")).GetProperty("favorite").GetBoolean()).IsTrue();
        await Assert.That((await Api(batch+"/latest")).GetProperty("requestId").GetString()).IsEqualTo(requestId);
        await Assert.That((await Api(batch+"/latest",client:other)).ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That((await Api(batch+"/receipts/"+requestId,client:other)).ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That((await Api(batch+"/receipts/"+Guid.NewGuid().ToString("N"))).ValueKind).IsEqualTo(JsonValueKind.Null);
        await Api(batch+"/confirm",new {previewId=abandoned.GetProperty("previewId").GetString(),requestId},409);
        // Simulate loss of the outer result after first transaction and interrupted
        // second transaction. The committed child receipt is historical proof only;
        // an unconfirmed child must remain review-required, never replayed.
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var row=await db.Set<MediaDecision>().SingleAsync(r=>r.RequestId=="root-batch:"+id+":"+requestId);
            var raw=JsonNode.Parse(row.Result)!;
            raw["Entries"]![0]!["Status"]="running";raw["Entries"]![0]!["Generation"]=null;
            raw["Entries"]![1]!["Status"]="running";raw["Entries"]![1]!["Message"]=null;
            row.Result=raw.ToJsonString();
            await db.MediaFiles.IgnoreQueryFilters().Where(f=>f.Id==a).ExecuteUpdateAsync(s=>s.SetProperty(f=>f.ItemId,i2));
            await db.SaveChangesAsync();
        }
        var historical=await Api(batch+"/latest");
        await Assert.That(historical.GetProperty("roots")[0].GetProperty("status").GetString()).IsEqualTo("completed");
        await Assert.That(historical.GetProperty("roots")[1].GetProperty("status").GetString()).IsEqualTo("needs_review");
        await Assert.That((await Api(batch+"/confirm",input)).GetProperty("roots")[1].GetProperty("status").GetString()).IsEqualTo("needs_review");
        await Assert.That((await Api(roots+"/"+second+"/pilot")).GetProperty("generation").GetString()).IsEqualTo(g2);
        var stale=await Api(batch+"/confirm",new {previewId=abandoned.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        await Assert.That(stale.GetProperty("roots")[0].GetProperty("status").GetString()).IsEqualTo("failed");
        // Root two was still current when the abandoned preview was issued; its
        // explicit confirmation may legitimately succeed, never root one again.
        await Assert.That((await Api(roots+"/"+first+"/pilot")).GetProperty("generation").GetString()).IsEqualTo(ng1);
        var repaired=await Api(batch+"/preview",new {draftIds=new[]{second}});
        var repairedId=Guid.NewGuid().ToString("N");
        var fresh=await Api(batch+"/confirm",new {previewId=repaired.GetProperty("previewId").GetString(),requestId=repairedId});
        await Assert.That(fresh.GetProperty("status").GetString()).IsEqualTo("completed");
        await Assert.That((await Api(batch+"/receipts/"+requestId)).GetProperty("roots")[1].GetProperty("status").GetString()).IsEqualTo("needs_review");
        await Assert.That((await Api("media/items/"+i2+"/files"))[0].GetProperty("id").GetInt64()).IsEqualTo(a);
        await Assert.That(File.ReadAllBytes(factory.ResolvePath("first/first.mp4")).SequenceEqual(new byte[]{3,4})).IsTrue();
        await Assert.That(File.ReadAllBytes(factory.ResolvePath("second/a.mp4")).SequenceEqual(new byte[]{5,6})).IsTrue();

        using var archive=new MemoryStream();
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var config=new DatabaseConfig { Type=db.Database.IsNpgsql()?"postgres":"sqlite" };
            await new FullBackupService(db,config,new BackupMaintenanceGate()).ExportAsync(archive,null);
        }
        archive.Position=0;
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var config=new DatabaseConfig { Type=db.Database.IsNpgsql()?"postgres":"sqlite" };
            await new FullBackupService(db,config,new BackupMaintenanceGate()).RestoreAsync(archive,null,null);
        }
        await Assert.That((await Api(batch+"/latest")).GetProperty("requestId").GetString()).IsEqualTo(repairedId);
        await Assert.That((await Api(batch+"/candidates")).GetProperty("roots").GetArrayLength()).IsEqualTo(0);
        await Assert.That((await Api(batch+"/latest",client:other)).ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That((await Api(batch+"/receipts/"+requestId,client:other)).ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That((await Api(batch+"/receipts/"+Guid.NewGuid().ToString("N"))).ValueKind).IsEqualTo(JsonValueKind.Null);
    }
}
