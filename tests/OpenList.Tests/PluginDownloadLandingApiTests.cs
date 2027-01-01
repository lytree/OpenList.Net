using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Endpoints;
using OpenList.Plugin.Download;
using OpenList.Plugin.Hosting;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class PluginDownloadLandingApiTests
{
    private static async Task<JsonElement> Api(HttpClient c,string path,object body)
    {
        using var resp=await c.PostAsJsonAsync("/api/"+path,body);
        await Assert.That((int)resp.StatusCode).IsEqualTo(200);
        return (await resp.Content.ReadFromJsonAsync<JsonElement>()).Clone();
    }
    private static int Code(JsonElement result)=>result.GetProperty("code").GetInt32();
    private static async Task Login(HttpClient c)
    {
        var result=await Api(c,"auth/login",new{username="admin",password="admin"});
        await Assert.That(Code(result)).IsEqualTo(200);
        c.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",result.GetProperty("data").GetProperty("token").GetString());
    }

    [Test]
    public async Task Default_Closed_And_Anonymous_Denied()
    {
        await using var factory=new TestWebAppFactory(false);factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var admin=factory.CreateClient();using var anonymous=factory.CreateClient();await Login(admin);
        const string path="media/manage/resource-intake/libraries/1/plugin-download/preview";
        var input=new{requestId=Guid.NewGuid(),taskId="synthetic-task",artifact="fixture.mp4",targetDirectory="/test"};
        await Assert.That((await anonymous.PostAsJsonAsync("/api/"+path,input)).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(Code(await Api(admin,path,input))).IsEqualTo(403);
        var status=await admin.GetFromJsonAsync<JsonElement>("/api/media/manage/resource-intake/plugin-download/status");
        await Assert.That(status.GetProperty("data").GetProperty("enabled").GetBoolean()).IsFalse();
    }

    [Test]
    public async Task Exact_Owner_Verified_Stage_Durable_Authorization_No_Transfer_And_Changed_Evidence_Refused()
    {
        if(!OperatingSystem.IsWindows())return;
        var root=Path.Combine(Path.GetTempPath(),"ol-landing-qa-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        var browserScript=Environment.GetEnvironmentVariable("OPENLIST_PLUGIN_LANDING_EDGE_SCRIPT");
        var oldDist=Environment.GetEnvironmentVariable("OpenList__DistDir");
        if(!string.IsNullOrWhiteSpace(browserScript)){var dist=Path.GetFullPath(Path.Combine(Path.GetDirectoryName(browserScript)!,".."));if(!File.Exists(Path.Combine(dist,"index.html")))throw new InvalidOperationException("Build isolated frontend first");Environment.SetEnvironmentVariable("OpenList__DistDir",dist);}
        var oldData=Environment.GetEnvironmentVariable("OpenList__Plugins__DataDirectory");
        var oldPackages=Environment.GetEnvironmentVariable("OpenList__Plugins__PreinstalledDirectory");
        Environment.SetEnvironmentVariable("OpenList__Plugins__DataDirectory",Path.Combine(root,"data"));
        Environment.SetEnvironmentVariable("OpenList__Plugins__PreinstalledDirectory",Path.Combine(root,"packages"));
        try
        {
            await using var seedFactory=new TestWebAppFactory(false,s=>
            {
                s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true)));
                s.Replace(ServiceDescriptor.Singleton(new PluginLandingRuntime(true)));
            });
            seedFactory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
            using var seedAdmin=seedFactory.CreateClient();await Login(seedAdmin);
            await seedFactory.SeedStorageAsync();await seedFactory.WriteFileAsync("landing/marker.txt",[1]);
            var bytes=new byte[]{1,2,3,4};var artifact=new DownloadArtifact("fixture.mp4",bytes.Length,Convert.ToHexString(SHA256.HashData(bytes)));
            var source="synthetic:landing-fixture";long owner,library;
            var taskId="plugin-download-fixture";
            PluginDownloadBinding binding;
            using(var scope=seedFactory.Services.CreateScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                owner=await db.Users.Where(u=>u.Username=="admin").Select(u=>u.Id).SingleAsync();
                var lib=new MediaLibrary{Name="Private QA",Path="/test/landing",Private=true,AutoScan=false};
                db.Add(lib);await db.SaveChangesAsync();library=lib.Id;
                db.Add(new MediaGraphConsumerGrant{UserId=owner,LibraryId=library,Allowed=true,Revision=1,ChangedBy=owner,ChangedAt=DateTimeOffset.UtcNow});
                binding=new PluginDownloadBinding(PluginDownloadVault.SourceDigest("fixture-operation"),owner,"offline","sample.offline-capabilities","1.0.0",
                    "default",0,PluginDownloadVault.SourceDigest(source));
                db.BackgroundTasks.Add(new BackgroundTask{Id=taskId,Type=TaskType.PluginDownload,OwnerId=owner,Name="Synthetic fixture",
                    State=TaskState.Succeeded,RecoveryState=TaskRecoveryState.Reconciled,Progress=1,Total=1,CreatedAt=DateTimeOffset.UtcNow,
                    EndTime=DateTimeOffset.UtcNow,Checkpoint="""{"stage":"CandidateVerified"}""",DedupeKey="plugin-download:"+binding.OperationId,
                    Payload=JsonSerializer.Serialize(binding,new JsonSerializerOptions(JsonSerializerDefaults.Web))});
                await db.SaveChangesAsync();
            }
            var host=seedFactory.Services.GetRequiredService<PluginHost>();
            var vault=new PluginDownloadVault(host.Options);
            vault.StoreSource(binding,new DownloadSubmitRequest(binding.OperationId,source,"stage-"+binding.OperationId));
            using(var data=new MemoryStream(bytes))await vault.StageArtifactAsync(binding,artifact,data,default);
            vault.RecordCandidate(new(taskId,binding,[new(artifact,true)]));
            await using var factory=await seedFactory.RestartFixtureAsync();factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
            using var admin=factory.CreateClient();using var second=factory.CreateClient();await Login(admin);await Login(second);
            string prefix=$"media/manage/resource-intake/libraries/{library}/plugin-download";
            async Task<JsonElement> Preview(Guid id,string file="fixture.mp4",string directory="/test/landing")=>
                await Api(admin,prefix+"/preview",new{requestId=id,taskId,artifact=file,targetDirectory=directory});
            async Task<JsonElement> Confirm(HttpClient client,Guid preview,Guid request)=>
                await Api(client,prefix+"/confirm",new{previewId=preview,requestId=request});
            await Assert.That(Code(await Preview(Guid.NewGuid(),"../fixture.mp4"))).IsEqualTo(400);
            await Assert.That(Code(await Preview(Guid.NewGuid(),directory:"/test"))).IsEqualTo(409);
            var staging=Directory.GetFiles(Path.Combine(root,"data","download-candidates","staging"),"*.bin",SearchOption.AllDirectories).Single();
            await File.WriteAllBytesAsync(staging,new byte[]{9,9,9,9});
            await Assert.That(Code(await Preview(Guid.NewGuid()))).IsEqualTo(409);
            await File.WriteAllBytesAsync(staging,bytes);
            var oldPreview=Guid.NewGuid();
            var preview=await Preview(oldPreview);await Assert.That(Code(preview)).IsEqualTo(200);
            await Assert.That(preview.GetProperty("data").GetProperty("targetPath").GetString()).IsEqualTo("/test/landing/fixture.mp4");
            await Assert.That(preview.GetRawText().Contains(staging)).IsFalse();
            await Assert.That(Code(await Confirm(second,oldPreview,Guid.NewGuid()))).IsEqualTo(404);
            async Task Grant(bool value)
            {
                using var scope=factory.Services.CreateScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var grant=await db.Set<MediaGraphConsumerGrant>().SingleAsync();grant.Allowed=value;grant.Revision++;await db.SaveChangesAsync();
            }
            var status=await admin.GetFromJsonAsync<JsonElement>("/api/media/manage/resource-intake/plugin-download/status");
            await Assert.That(status.GetProperty("data").GetProperty("targets").GetArrayLength()).IsEqualTo(1);
            await Grant(false);
            status=await admin.GetFromJsonAsync<JsonElement>("/api/media/manage/resource-intake/plugin-download/status");
            await Assert.That(status.GetProperty("data").GetProperty("targets").GetArrayLength()).IsEqualTo(0);
            await Assert.That(Code(await Confirm(admin,oldPreview,Guid.NewGuid()))).IsEqualTo(409);
            await Grant(true);
            var current=Guid.NewGuid();var p=await Preview(current);await Assert.That(Code(p)).IsEqualTo(200);
            await Assert.That(Code(await Preview(current))).IsEqualTo(200);
            var request=Guid.NewGuid();var receiptCount=4;
            if(!string.IsNullOrWhiteSpace(browserScript))
            {
                var pids=await BrowserAsync(browserScript,admin,taskId);current=pids.Preview;request=pids.Request;receiptCount+=4;
            }
            var confirm=await Confirm(admin,current,request);await Assert.That(Code(confirm)).IsEqualTo(200);
            await Assert.That(confirm.GetProperty("data").GetProperty("state").GetString()).IsEqualTo("authorized_not_transferred");
            await Assert.That(confirm.GetProperty("data").GetProperty("transfer").GetBoolean()).IsFalse();
            await Assert.That((await Confirm(admin,current,request)).GetProperty("data").GetProperty("replay").GetBoolean()).IsTrue();
            await Assert.That(Code(await Confirm(admin,current,Guid.NewGuid()))).IsEqualTo(409);
            await Assert.That(Code(await Preview(Guid.NewGuid()))).IsEqualTo(409);
            using(var scope=factory.Services.CreateScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(receiptCount);
                await Assert.That(await db.Set<ResourceIntakeQueueEntry>().CountAsync()).IsEqualTo(0);
                await Assert.That(await db.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(0);
                await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(0);
                await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(0);
            }
            await Assert.That(File.Exists(factory.ResolvePath("landing/fixture.mp4"))).IsFalse();
            await Assert.That((await File.ReadAllBytesAsync(staging)).SequenceEqual(bytes)).IsTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable("OpenList__DistDir",oldDist);
            Environment.SetEnvironmentVariable("OpenList__Plugins__DataDirectory",oldData);
            Environment.SetEnvironmentVariable("OpenList__Plugins__PreinstalledDirectory",oldPackages);
            Directory.Delete(root,true);
        }
    }
    private static async Task<(Guid Preview,Guid Request)> BrowserAsync(string script,HttpClient admin,string taskId)
    {
        var address=admin.BaseAddress!;if(!address.IsLoopback||address.Port is 5244 or 8787)throw new InvalidOperationException("isolated loopback required");
        var psi=new System.Diagnostics.ProcessStartInfo("node"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,WorkingDirectory=Path.GetDirectoryName(script)!};
        psi.ArgumentList.Add(script);psi.ArgumentList.Add(address.GetLeftPart(UriPartial.Authority));psi.ArgumentList.Add(taskId);
        var token=admin.DefaultRequestHeaders.GetValues("Authorization").Single();psi.Environment["OPENLIST_PLUGIN_LANDING_EDGE_TOKEN"]=token;
        using var process=System.Diagnostics.Process.Start(psi)??throw new InvalidOperationException("Edge unavailable");
        var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try{await process.WaitForExitAsync(timeout.Token);}catch(OperationCanceledException){process.Kill(entireProcessTree:true);throw;}
        var output=(await stdout).Replace(token,"[synthetic token redacted]");Console.WriteLine(output);
        if(process.ExitCode!=0)throw new InvalidOperationException("isolated landing Edge failed: "+(await stderr).Replace(token,"[synthetic token redacted]"));
        var result=output.Split('\n').Single(s=>s.StartsWith("LANDING_CONFIRMED ")).Trim().Split(' ');
        return (Guid.Parse(result[1]),Guid.Parse(result[2]));
    }
}