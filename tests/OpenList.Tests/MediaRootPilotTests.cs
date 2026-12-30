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
public sealed class MediaRootPilotTests
{
    [Test]
    public async Task Private_Local_Pilot_Indexes_And_Streams_Only_Confirmed_Current_Generation()
    {
        await using var factory = new TestWebAppFactory();
        using var admin = factory.CreateClient();
        using var other = factory.CreateClient();
        using var guest = factory.CreateClient();
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("primary/primary.mp4", [2,3]);
        await factory.WriteFileAsync("extra/a.mp4", [1,2,3,4,5]);
        await factory.WriteFileAsync("extra/b.mp4", [6,7,8]);
        await factory.WriteFileAsync("extra/excluded.mp4", [9]);
        await factory.WriteFileAsync("extra/meta.nfo", [8,8,8]);
        Directory.CreateDirectory(factory.ResolvePath("public"));
        Directory.CreateDirectory(factory.ResolvePath("public-extra"));
        var pass = Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("pilotOwner", pass);
        await factory.SeedUserAsync("pilotOther", pass);
        async Task<JsonElement> Api(string path, object? body=null, int code=200, HttpClient? client=null)
        {
            client ??= admin;
            using var response = body == null ? await client.GetAsync("/api/"+path) : await client.PostAsJsonAsync("/api/"+path,body);
            response.EnsureSuccessStatusCode();
            var json=await response.Content.ReadFromJsonAsync<JsonElement>();
            await Assert.That(json.GetProperty("code").GetInt32()).IsEqualTo(code);
            return json.TryGetProperty("data", out var data) ? data : default;
        }
        foreach(var (client, name) in new[] {(admin,"pilotOwner"),(other,"pilotOther")})
        {
            var login=await Api("auth/login",new {username=name,password=pass},client:client);
            client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",login.GetProperty("token").GetString());
        }
        const string libs="media/manage/library/libraries";
        var lib=await Api(libs,new {name="Pilot",path="/test/primary",type=2,auto_scan=false,@private=true,exclude_regexes="excluded\\.mp4$"});
        var id=lib.GetProperty("id").GetInt64();
        var pub=await Api(libs,new {name="Public",path="/test/public",type=2,auto_scan=false,@private=false});
        var pubId=pub.GetProperty("id").GetInt64();
        async Task<long> Reserve(long libraryId,string path)
        {
            var route=$"{libs}/{libraryId}/roots";
            var draft=await Api(route+"/preview",new {paths=new[]{path}});
            var staged=await Api(route+"/confirm",new {previewId=draft.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
            var draftId=staged.GetProperty("drafts")[0].GetProperty("id").GetInt64();
            var reservation=route+"/"+draftId+"/reservation";
            var preview=await Api(reservation+"/preview",new {action="reserve"});
            await Api(reservation+"/confirm",new {previewId=preview.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
            return draftId;
        }
        var draftId=await Reserve(id,"/test/extra");
        var publicDraft=await Reserve(pubId,"/test/public-extra");
        var baseRoute=$"{libs}/{id}/roots/{draftId}";
        var pilot=baseRoute+"/pilot";
        await Api($"{libs}/{pubId}/roots/{publicDraft}/pilot/preview",new {},409);
        var before=await Api(pilot);
        await Assert.That(before.GetProperty("status").GetString()).IsEqualTo("not_indexed");
        var release=await Api(baseRoute+"/reservation/preview",new {action="release"});
        var preview=await Api(pilot+"/preview",new {});
        var confirm=new {previewId=preview.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")};
        await Api(pilot+"/confirm",confirm,409,other);
        var grant=await Api(pilot+"/confirm",confirm);
        await Assert.That(grant.GetProperty("canonical").GetBoolean()).IsFalse();
        await Assert.That(grant.GetProperty("status").GetString()).IsEqualTo("ready");
        await Assert.That(grant.GetProperty("fileCount").GetInt32()).IsEqualTo(2);
        await Api(libs+"/"+id+"/update",new {@private=false},409);
        var gen=grant.GetProperty("generation").GetString()!;
        await Assert.That((await Api(pilot+"/confirm",confirm)).GetProperty("generation").GetString()).IsEqualTo(gen);
        await Api(baseRoute+"/reservation/preview",new {action="release"},409);
        await Api(baseRoute+"/reservation/confirm",new {previewId=release.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")},409);
        var restricted=await Api(pilot,client:other);
        await Assert.That(restricted.GetProperty("status").GetString()).IsEqualTo("restricted");
        await Assert.That(restricted.GetProperty("fileCount").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Api(pilot+"/files?generation="+gen,code:409,client:other);
        using(var anon=await guest.GetAsync("/api/"+pilot+"/files?generation="+gen)) await Assert.That((int)anon.StatusCode).IsEqualTo(401);
        var page1=await Api(pilot+"/files?generation="+gen+"&page=1&perPage=1");
        var page2=await Api(pilot+"/files?generation="+gen+"&page=2&perPage=1");
        await Assert.That(page1.GetProperty("total").GetInt32()).IsEqualTo(2);
        await Assert.That(page1.GetProperty("content")[0].GetProperty("relativePath").GetString()).IsEqualTo("a.mp4");
        await Assert.That(page2.GetProperty("content")[0].GetProperty("relativePath").GetString()).IsEqualTo("b.mp4");
        var browse="media/libraries/"+id+"/additional-sources";
        var sources=await Api(browse);
        await Assert.That(sources.GetArrayLength()).IsEqualTo(1);
        await Assert.That(sources[0].GetProperty("generation").GetString()).IsEqualTo(gen);
        await Assert.That((await Api(browse,client:other)).GetArrayLength()).IsEqualTo(0);
        await Assert.That((await Api("media/libraries/"+pubId+"/additional-sources")).GetArrayLength()).IsEqualTo(0);
        using(var anon=await guest.GetAsync("/api/"+browse)) await Assert.That((int)anon.StatusCode).IsEqualTo(401);
        var browsePage=await Api(browse+"/"+draftId+"/files?generation="+gen+"&page=2&perPage=1");
        await Assert.That(browsePage.GetProperty("content")[0].GetProperty("relativePath").GetString()).IsEqualTo("b.mp4");
        await Api(browse+"/"+draftId+"/files?generation="+gen,code:409,client:other);
        using(var range = new HttpRequestMessage(HttpMethod.Get,"/api/"+browse+"/"+draftId+"/"+gen+"/files/1/stream"))
        {
            range.Headers.Range = new RangeHeaderValue(0,1);
            using var read=await admin.SendAsync(range);
            await Assert.That(read.StatusCode).IsEqualTo(HttpStatusCode.PartialContent);
            await Assert.That((await read.Content.ReadAsByteArrayAsync()).SequenceEqual(new byte[]{1,2})).IsTrue();
        }
        using(var deniedBrowse=await other.GetAsync("/api/"+browse+"/"+draftId+"/"+gen+"/files/1/stream"))
            await Assert.That(deniedBrowse.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var stream="/api/"+pilot+"/"+gen+"/files/1/stream";
        using(var read=await admin.GetAsync(stream))
        {
            await Assert.That(read.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That((await read.Content.ReadAsByteArrayAsync()).SequenceEqual(new byte[]{1,2,3,4,5})).IsTrue();
        }
        using(var range=new HttpRequestMessage(HttpMethod.Get,stream))
        {
            range.Headers.Range=new RangeHeaderValue(1,3);
            using var partial=await admin.SendAsync(range);
            await Assert.That(partial.StatusCode).IsEqualTo(HttpStatusCode.PartialContent);
            await Assert.That((await partial.Content.ReadAsByteArrayAsync()).SequenceEqual(new byte[]{2,3,4})).IsTrue();
        }
        using(var head=new HttpRequestMessage(HttpMethod.Head,stream))
        using(var response=await admin.SendAsync(head)) await Assert.That(response.Content.Headers.ContentLength).IsEqualTo(5L);
        using(var denied=await other.GetAsync(stream)) await Assert.That(denied.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using(var anon=await guest.GetAsync(stream)) await Assert.That((int)anon.StatusCode).IsEqualTo(401);

        await factory.WriteFileAsync("extra/a.mp4", [1,2,3,4,5,6]);
        using(var changed=await admin.GetAsync(stream)) await Assert.That(changed.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var freshPreview=await Api(pilot+"/preview",new {});
        var refreshed=await Api(pilot+"/confirm",new {previewId=freshPreview.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var freshGen=refreshed.GetProperty("generation").GetString()!;
        await Assert.That(freshGen).IsNotEqualTo(gen);
        using(var stale=await admin.GetAsync(stream)) await Assert.That(stale.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Api(pilot+"/files?generation="+gen,code:409);
        // Restoring an archive in the same service/mount epoch must not restore grants.
        using var archive=new MemoryStream();
        await using (var backupScope=factory.Services.CreateAsyncScope())
        {
            var db=backupScope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var config=new DatabaseConfig { Type=db.Database.IsNpgsql()?"postgres":"sqlite" };
            var backup=new FullBackupService(db,config,new BackupMaintenanceGate());
            var manifest=await backup.ExportAsync(archive,null);
            await Assert.That(manifest.Tables.Single(t=>t.Name=="x_media_root_pilots").Rows).IsEqualTo(1L);
            await Assert.That(manifest.Tables.Single(t=>t.Name=="x_media_root_pilot_files").Rows).IsEqualTo(2L);
        }
        archive.Position=0;
        await using (var restoreScope=factory.Services.CreateAsyncScope())
        {
            var db=restoreScope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var config=new DatabaseConfig { Type=db.Database.IsNpgsql()?"postgres":"sqlite" };
            var restored=await new FullBackupService(db,config,new BackupMaintenanceGate()).RestoreAsync(archive,null,null);
            await Assert.That(restored.Warnings.Any(w=>w.Contains("explicit reindex",StringComparison.Ordinal))).IsTrue();
            var old=await db.MediaRootPilots.AsNoTracking().SingleAsync();
            await Assert.That(old.Enabled).IsFalse();
            await Assert.That(old.Generation).IsNotEqualTo(freshGen);
            await Assert.That(await db.MediaRootPilotFiles.CountAsync()).IsEqualTo(2);
        }
        await Api(pilot+"/files?generation="+freshGen,code:409);
        using(var restored=await admin.GetAsync("/api/"+pilot+"/"+freshGen+"/files/1/stream"))
            await Assert.That(restored.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Api(pilot+"/disable",new {});
        await Assert.That((await Api(browse)).GetArrayLength()).IsEqualTo(0);
        await Api(pilot+"/files?generation="+freshGen,code:409);
        using(var disabled=await admin.GetAsync("/api/"+pilot+"/"+freshGen+"/files/1/stream")) await Assert.That(disabled.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Api(pilot+"/confirm",confirm,409);
        await using(var scope=factory.Services.CreateAsyncScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(0);
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(0);
            await Assert.That(await db.MediaScanLogs.CountAsync()).IsEqualTo(0);
            await Assert.That(await db.MediaRootPilotFiles.CountAsync()).IsEqualTo(2);
            await Assert.That((await db.MediaRootPilots.SingleAsync()).Enabled).IsFalse();
        }
        var releaseAgain=await Api(baseRoute+"/reservation/preview",new {action="release"});
        await Api(baseRoute+"/reservation/confirm",new {previewId=releaseAgain.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        await Assert.That((await File.ReadAllBytesAsync(factory.ResolvePath("extra/a.mp4"))).SequenceEqual(new byte[]{1,2,3,4,5,6})).IsTrue();
        await Assert.That((await File.ReadAllBytesAsync(factory.ResolvePath("extra/excluded.mp4"))).SequenceEqual(new byte[]{9})).IsTrue();
    }
}
