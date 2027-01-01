using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Hosting;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Services;
using OpenList.Plugin.Hosting;
using OpenList.Plugin.Sample.OfflineCapabilities;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public class PluginConsumerApiTests
{
    private static async Task<JsonElement> Read(HttpResponseMessage resp)
    {
        using(resp)
        {
            await Assert.That((int)resp.StatusCode).IsEqualTo(200);
            return (await resp.Content.ReadFromJsonAsync<JsonElement>()).Clone();
        }
    }
    private static async Task Login(HttpClient client)
    {
        var result=await Read(await client.PostAsJsonAsync("/api/auth/login",new{username="admin",password="admin"}));
        await Assert.That(result.GetProperty("code").GetInt32()).IsEqualTo(200);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",result.GetProperty("data").GetProperty("token").GetString());
    }
    private static void PreparePlugin(string root)
    {
        var target=Path.Combine(root,"preinstalled","samples","offline");
        Directory.CreateDirectory(target);
        var assembly=typeof(OfflineCapabilitiesPlugin).Assembly.Location;
        File.Copy(assembly,Path.Combine(target,Path.GetFileName(assembly)));
        var manifest=new {id="sample.offline-capabilities",version="1.0.0",displayName=new Dictionary<string,string>{{"en-US","Synthetic capabilities"}},
            sdkRange=">=1.1.0 <2.0.0",targetFramework="net10.0",runtimeIds=new[]{"any"},entryAssembly=Path.GetFileName(assembly),
            entryType=typeof(OfflineCapabilitiesPlugin).FullName,capabilities=new[]{"subtitle","download","preview","notification","event"}
                .Select(type=>new{type,providerId="offline",contractVersion="1.0",configSchemaVersion=1}),settings=Array.Empty<object>()};
        File.WriteAllText(Path.Combine(target,"plugin.json"),JsonSerializer.Serialize(manifest));
    }

    [Test]
    public async Task Actual_Authorized_Preview_And_Subtitle_Consumers_Use_Fixture_Files_And_Reject_Stale_Subtitle_Tickets()
    {
        var root=Path.Combine(Path.GetTempPath(),"OpenListPluginConsumer-"+Guid.NewGuid().ToString("N"));
        PreparePlugin(root);
        var variables=new Dictionary<string,string?>
        {
            ["OpenList__Plugins__PreinstalledDirectory"]=Path.Combine(root,"preinstalled"),
            ["OpenList__Plugins__DataDirectory"]=Path.Combine(root,"data"),
            ["OpenList__Plugins__Consumers__Preview__Enabled"]="true",["OpenList__Plugins__Consumers__Preview__ProviderId"]="offline",
            ["OpenList__Plugins__Consumers__Subtitle__Enabled"]="true",["OpenList__Plugins__Consumers__Subtitle__ProviderId"]="offline"
        };
        var prior=variables.ToDictionary(x=>x.Key,x=>Environment.GetEnvironmentVariable(x.Key));
        try
        {
            foreach(var v in variables)Environment.SetEnvironmentVariable(v.Key,v.Value);
            await using var factory=new TestWebAppFactory();
            factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
            using var client=factory.CreateClient();using var guest=factory.CreateClient();using var other=factory.CreateClient();
            await Assert.That(client.BaseAddress!.IsLoopback&&client.BaseAddress.Port!=5244).IsTrue();
            await factory.SeedStorageAsync();
            await factory.WriteFileAsync("qa/notebook.txt",Encoding.UTF8.GetBytes("Synthetic preview document"));
            await factory.WriteFileAsync("qa/episode.mp4",new byte[]{1,2,3,4});
            long itemId,fileId;var now=DateTimeOffset.UtcNow;
            using(var scope=factory.Services.CreateScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var storage=await db.Storages.SingleAsync(x=>x.MountPath=="/test");
                var library=new MediaLibrary{Name="Synthetic QA",Path="/test/qa",Type=MediaLibraryType.Mixed,AutoScan=false,CreatedAt=now,UpdatedAt=now};
                db.Add(library);await db.SaveChangesAsync();
                var item=new MediaItem{LibraryId=library.Id,DirectoryPath=library.Path,Type=MediaLibraryType.TvShow,Title="Synthetic series",Revision=1,CreatedAt=now,UpdatedAt=now};
                db.Add(item);await db.SaveChangesAsync();itemId=item.Id;
                var file=new MediaFile{ItemId=item.Id,Path="/test/qa/episode.mp4",Size=4,Availability=MediaAvailability.Available,Revision=1,CreatedAt=now};
                db.Add(file);await db.SaveChangesAsync();fileId=file.Id;
                await new ResourceGraphFoundation(db).ConfirmLegacyAssociationAsync(
                    new ConfirmLegacyAssociation(Guid.NewGuid(),1,item.Id,item.Revision,file.Id,file.Revision,library.Id,
                        new LegacyAssociationObservation(storage.Id,MountService.ConfiguredIdentity(storage.Id,storage.MountPath,storage.Driver,storage.Addition),file.Path,file.Size)),
                    newUnit:new GraphNewUnitSpec("synthetic-version",2,3,null));
                await db.SaveChangesAsync();
            }
            await Login(client);await Login(other);
            var noAuth=await guest.PostAsJsonAsync("/api/fs/plugin-preview",new{path="/test/qa/notebook.txt"});
            await Assert.That(noAuth.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
            var probe=await Read(await client.PostAsJsonAsync("/api/fs/plugin-preview/availability",new{path="/test/qa/notebook.txt"}));
            await Assert.That(probe.GetProperty("data").GetProperty("available").GetBoolean()).IsTrue();
            var preview=await Read(await client.PostAsJsonAsync("/api/fs/plugin-preview",new{path="/test/qa/notebook.txt"}));
            await Assert.That(preview.GetProperty("data").GetProperty("kind").GetString()).IsEqualTo("text");
            await Assert.That(Encoding.UTF8.GetString(Convert.FromBase64String(preview.GetProperty("data").GetProperty("contentBase64").GetString()!))).IsEqualTo("Synthetic preview document");
            var unsupported=await Read(await client.PostAsJsonAsync("/api/fs/plugin-preview",new{path="/test/qa/episode.mp4"}));
            await Assert.That(unsupported.GetProperty("data").GetProperty("available").GetBoolean()).IsFalse();

            var search=$"/api/media/items/{itemId}/subtitles/plugin-candidates?file_id={fileId}&language=en";
            var verify=$"/api/media/items/{itemId}/subtitles/plugin-candidate/verify";
            async Task<string> Ticket()
            {
                var response=await Read(await client.GetAsync(search));
                await Assert.That(response.GetProperty("code").GetInt32()).IsEqualTo(200);
                var options=response.GetProperty("data");
                await Assert.That(options.GetArrayLength()).IsEqualTo(1);
                var option=options[0];await Assert.That(option.GetProperty("season").GetInt32()).IsEqualTo(2);
                await Assert.That(option.GetProperty("episode").GetInt32()).IsEqualTo(3);
                return option.GetProperty("ticket").GetString()!;
            }
            var ticket=await Ticket();
            var foreign=await Read(await other.PostAsJsonAsync(verify,new{fileId,ticket}));
            await Assert.That(foreign.GetProperty("code").GetInt32()).IsEqualTo(404);
            var accepted=await Read(await client.PostAsJsonAsync(verify,new{fileId,ticket}));
            await Assert.That(accepted.GetProperty("code").GetInt32()).IsEqualTo(200);
            var bytes=Convert.FromBase64String(accepted.GetProperty("data").GetProperty("contentBase64").GetString()!);
            await Assert.That(Encoding.UTF8.GetString(bytes).Contains("Synthetic subtitle")).IsTrue();
            await Assert.That((await Read(await client.PostAsJsonAsync(verify,new{fileId,ticket}))).GetProperty("code").GetInt32()).IsEqualTo(404);
            await Assert.That(Directory.EnumerateFiles(factory.ResolvePath("qa")).Count()).IsEqualTo(2);
            ticket=await Ticket();
            using(var scope=factory.Services.CreateScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var file=await db.MediaFiles.SingleAsync(x=>x.Id==fileId);file.Revision++;await db.SaveChangesAsync();
            }
            await Assert.That((await Read(await client.PostAsJsonAsync(verify,new{fileId,ticket}))).GetProperty("code").GetInt32()).IsEqualTo(409);
            var wrong=await Read(await client.GetAsync(search.Replace("file_id="+fileId,"file_id="+(fileId+9999))));
            await Assert.That(wrong.GetProperty("code").GetInt32()).IsEqualTo(404);

            ticket=await Ticket();
            var host=factory.Services.GetRequiredService<PluginHost>();
            var installer=factory.Services.GetRequiredService<PluginInstaller>();
            var disable=installer.PreviewAction("sample.offline-capabilities","disable");
            installer.ConfirmAction(disable.PreviewId,"disable-consumer-fixture");
            var revoked=await Read(await client.PostAsJsonAsync(verify,new{fileId,ticket}));
            await Assert.That(revoked.GetProperty("code").GetInt32()).IsEqualTo(409);
            var unavailable=await Read(await client.PostAsJsonAsync("/api/fs/plugin-preview",new{path="/test/qa/notebook.txt"}));
            await Assert.That(unavailable.GetProperty("data").GetProperty("available").GetBoolean()).IsFalse();
        }
        finally
        {
            foreach(var v in prior)Environment.SetEnvironmentVariable(v.Key,v.Value);
            try{Directory.Delete(root,true);}catch(IOException){}catch(UnauthorizedAccessException){}
        }
    }

    [Test]
    public async Task Plugin_Consumer_Default_Gates_Are_Closed()
    {
        await using var factory=new TestWebAppFactory();
        using var client=factory.CreateClient();await Login(client);
        var subtitle=await Read(await client.GetAsync("/api/media/subtitles/plugin-enabled"));
        await Assert.That(subtitle.GetProperty("data").GetBoolean()).IsFalse();
        var preview=await Read(await client.PostAsJsonAsync("/api/fs/plugin-preview",new{path="/test/unknown.txt"}));
        await Assert.That(preview.GetProperty("data").GetProperty("available").GetBoolean()).IsFalse();
    }
}