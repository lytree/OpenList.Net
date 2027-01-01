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
            // Library query scope is part of the selected file grant even in the compatibility path.
            var scopedResponse=await Read(await client.GetAsync(search+"&library_id=1"));
            await Assert.That(scopedResponse.GetProperty("code").GetInt32()).IsEqualTo(200);
            var scopedTicket=scopedResponse.GetProperty("data")[0].GetProperty("ticket").GetString()!;
            await Assert.That((await Read(await client.PostAsJsonAsync(verify+"?library_id=2",new{fileId,ticket=scopedTicket}))).GetProperty("code").GetInt32()).IsEqualTo(409);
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
        var unavailable=await Read(await client.GetAsync("/api/task/plugin_download/dispatch-availability?tid=missing-task"));
        await Assert.That(unavailable.GetProperty("data").GetProperty("notification").GetBoolean()).IsFalse();
        await Assert.That(unavailable.GetProperty("data").GetProperty("event").GetBoolean()).IsFalse();
        await Assert.That((await Read(await client.GetAsync("/api/task/plugin_download/dispatch-preview?tid=missing-task&kind=notification"))).GetProperty("code").GetInt32()).IsEqualTo(404);
    }
    [Test]
    public async Task Actual_Plugin_Download_Persists_Candidate_Without_Transfer_And_Rejects_Replay_Changes()
    {
        var root=Path.Combine(Path.GetTempPath(),"OpenListPluginDownload-"+Guid.NewGuid().ToString("N"));PreparePlugin(root);
        var variables=new Dictionary<string,string?>
        {
            ["OpenList__Plugins__PreinstalledDirectory"]=Path.Combine(root,"preinstalled"),
            ["OpenList__Plugins__DataDirectory"]=Path.Combine(root,"data"),
            ["OpenList__Plugins__Consumers__Download__Enabled"]="true",
            ["OpenList__Plugins__Consumers__Download__ProviderId"]="offline",
            ["OpenList__Plugins__Consumers__Notification__Enabled"]="true",["OpenList__Plugins__Consumers__Notification__ProviderId"]="offline",
            ["OpenList__Plugins__Consumers__Event__Enabled"]="true",["OpenList__Plugins__Consumers__Event__ProviderId"]="offline"
        };
        var browserScript=Environment.GetEnvironmentVariable("OPENLIST_PLUGIN_DOWNLOAD_EDGE_SCRIPT");
        if(!string.IsNullOrWhiteSpace(browserScript))
        {
            if(!OperatingSystem.IsWindows()||!File.Exists(browserScript))throw new InvalidOperationException("invalid isolated Edge script");
            var dist=Path.GetFullPath(Path.Combine(Path.GetDirectoryName(browserScript)!,".."));
            if(!File.Exists(Path.Combine(dist,"index.html")))throw new InvalidOperationException("Build the isolated frontend for Edge acceptance.");
            variables["OpenList__DistDir"]=dist;
        }
        var prior=variables.ToDictionary(x=>x.Key,x=>Environment.GetEnvironmentVariable(x.Key));
        try
        {
            foreach(var v in variables)Environment.SetEnvironmentVariable(v.Key,v.Value);
            await using var factory=new TestWebAppFactory();factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
            using var client=factory.CreateClient();using var guest=factory.CreateClient();await Login(client);
            await Assert.That((await guest.GetAsync("/api/task/plugin_download/availability")).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
            await Assert.That((await Read(await client.GetAsync("/api/task/plugin_download/availability"))).GetProperty("data").GetBoolean()).IsTrue();
            async Task<JsonElement> Submit(string source)=>await Read(await client.PostAsJsonAsync("/api/task/plugin_download/submit",new{source}));
            var result=await Submit("synthetic:lost");await Assert.That(result.GetProperty("code").GetInt32()).IsEqualTo(200);
            var id=result.GetProperty("data").GetProperty("taskId").GetString()!;
            var duplicate=await Submit("synthetic:lost");await Assert.That(duplicate.GetProperty("data").GetProperty("taskId").GetString()).IsEqualTo(id);
            var candidate=default(JsonElement);
            for(var attempt=0;attempt<100;attempt++)
            {
                candidate=await Read(await client.GetAsync("/api/task/plugin_download/candidate?tid="+id));
                if(candidate.GetProperty("code").GetInt32()==200)break;
                await Task.Delay(100);
            }
            await Assert.That(candidate.GetProperty("code").GetInt32()).IsEqualTo(200);
            var file=candidate.GetProperty("data").GetProperty("candidates")[0];
            await Assert.That(file.GetProperty("artifact").GetProperty("relativePath").GetString()).IsEqualTo("synthetic.bin");
            await Assert.That(file.GetProperty("verified").GetBoolean()).IsTrue();
            await Assert.That(file.GetProperty("artifact").GetProperty("size").GetInt64()).IsEqualTo(3);
            await Assert.That(new PluginWorkflowRuntime(factory.Services.GetRequiredService<PluginHost>()).ListEvents().Count).IsEqualTo(0);
            if(!string.IsNullOrWhiteSpace(browserScript))
            {
                var address=client.BaseAddress!;
                await Assert.That(address.IsLoopback&&address.Port!=5244&&address.Port!=8787).IsTrue();
                var psi=new System.Diagnostics.ProcessStartInfo("node")
                {UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,WorkingDirectory=Path.GetDirectoryName(browserScript)!};
                psi.ArgumentList.Add(browserScript);psi.ArgumentList.Add(address.GetLeftPart(UriPartial.Authority));psi.ArgumentList.Add(id);
                var token=client.DefaultRequestHeaders.GetValues("Authorization").Single();
                psi.Environment["OPENLIST_PLUGIN_DOWNLOAD_EDGE_TOKEN"]=token;
                using var process=System.Diagnostics.Process.Start(psi)??throw new InvalidOperationException("Edge unavailable");
                var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();
                using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
                try{await process.WaitForExitAsync(timeout.Token);}
                catch(OperationCanceledException){process.Kill(entireProcessTree:true);throw;}
                Console.WriteLine((await stdout).Replace(token,"[synthetic token redacted]"));
                if(process.ExitCode!=0)throw new InvalidOperationException("isolated download Edge failed: "+(await stderr).Replace(token,"[synthetic token redacted]"));
            }
            using(var scope=factory.Services.CreateScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var tasks=await db.BackgroundTasks.Where(x=>x.Type==OpenList.Core.Interfaces.TaskType.PluginDownload).ToListAsync();
                await Assert.That(tasks.Count).IsEqualTo(1);
                await Assert.That(tasks[0].Payload!.Contains("synthetic:lost")).IsFalse();
                await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(0);
                await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(0);
            }
            // Completion, owner and verified staging receipt must all be true before the business event exists.
            async Task<JsonElement> Preview(string kind)
            {
                JsonElement response=default;
                for(var i=0;i<100;i++)
                {
                    response=await Read(await client.GetAsync("/api/task/plugin_download/dispatch-preview?tid="+id+"&kind="+kind));
                    if(response.GetProperty("code").GetInt32()==200)break;
                    await Task.Delay(100);
                }
                await Assert.That(response.GetProperty("code").GetInt32()).IsEqualTo(200);
                return response.GetProperty("data").Clone();
            }
            async Task<JsonElement> Confirm(PluginBusinessDispatchReview review)=>
                await Read(await client.PostAsJsonAsync("/api/task/plugin_download/dispatch-confirm",new{review}));
            await Assert.That((await guest.GetAsync("/api/task/plugin_download/dispatch-preview?tid="+id+"&kind=notification")).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
            var notify=(await Preview("notification")).Deserialize<PluginBusinessDispatchReview>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            var evt=(await Preview("event")).Deserialize<PluginBusinessDispatchReview>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            await Assert.That(notify.Count).IsEqualTo(1);
            var available=await Read(await client.GetAsync("/api/task/plugin_download/dispatch-availability?tid="+id));
            await Assert.That(available.GetProperty("data").GetProperty("notification").GetBoolean()).IsTrue();
            await Assert.That(available.GetProperty("data").GetProperty("event").GetBoolean()).IsTrue();
            await Assert.That((await Confirm(notify with{Target=notify.Target with{ConfigurationRevision=notify.Target.ConfigurationRevision+1}})).GetProperty("code").GetInt32()).IsEqualTo(409);
            await Assert.That(notify.CompletionId).IsEqualTo(evt.CompletionId);
            await Assert.That((await Confirm(notify with{Count=2})).GetProperty("code").GetInt32()).IsEqualTo(409);
            var delivered=await Confirm(notify);
            await Assert.That(delivered.GetProperty("code").GetInt32()).IsEqualTo(200);
            await Assert.That(delivered.GetProperty("data").GetProperty("state").GetString()).IsEqualTo("Completed");
            await Assert.That(delivered.GetProperty("data").GetProperty("attempts").GetInt32()).IsEqualTo(1);
            var replay=await Confirm(notify);
            await Assert.That(replay.GetProperty("data").GetProperty("attempts").GetInt32()).IsEqualTo(1);
            var handled=await Confirm(evt);
            await Assert.That(handled.GetProperty("code").GetInt32()).IsEqualTo(200);
            await Assert.That(handled.GetProperty("data").GetProperty("state").GetString()).IsEqualTo("Completed");
            await Assert.That(handled.GetProperty("data").GetProperty("proposalCount").GetInt32()).IsEqualTo(0);
            var runtime=new PluginWorkflowRuntime(factory.Services.GetRequiredService<PluginHost>());
            var recorded=runtime.FindEvent(notify.CompletionId);
            await Assert.That(recorded is not null&&recorded.ResourceId is null&&recorded.WorkId is null&&recorded.CausationId is null).IsTrue();
            await Assert.That(Directory.GetFiles(Path.Combine(root,"data","download-candidates"),"*.review-*.json").Length).IsEqualTo(2);
            using(var scope=factory.Services.CreateScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(0);
                await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(0);
            }
            var vault=Path.Combine(root,"data","download-candidates");
            await Assert.That(Directory.GetFiles(vault,"*.source.json").Length).IsEqualTo(1);
            await Assert.That(File.ReadAllBytes(Directory.GetFiles(Path.Combine(vault,"staging"),"*.bin",SearchOption.AllDirectories).Single()).SequenceEqual(new byte[]{1,2,3})).IsTrue();
            await Assert.That(File.ReadAllText(Directory.GetFiles(vault,"*.source.json").Single()).Contains("synthetic:lost")).IsFalse();
            var disabled=factory.Services.GetRequiredService<PluginInstaller>().PreviewAction("sample.offline-capabilities","disable");
            factory.Services.GetRequiredService<PluginInstaller>().ConfirmAction(disabled.PreviewId,"disable-download-fixture");
            await Assert.That((await Submit("synthetic:other")).GetProperty("code").GetInt32()).IsEqualTo(404);
            var closed=await Read(await client.GetAsync("/api/task/plugin_download/dispatch-availability?tid="+id));
            await Assert.That(closed.GetProperty("data").GetProperty("notification").GetBoolean()).IsFalse();
            await Assert.That(closed.GetProperty("data").GetProperty("event").GetBoolean()).IsFalse();
            await Assert.That((await Confirm(notify)).GetProperty("code").GetInt32()).IsNotEqualTo(200);
        }
        finally
        {
            foreach(var v in prior)Environment.SetEnvironmentVariable(v.Key,v.Value);
            try{Directory.Delete(root,true);}catch(IOException){}catch(UnauthorizedAccessException){}
        }
    }

    [Test]
    public async Task Actual_Opt_In_Business_Observer_Records_Verified_Completion_Once_Without_Automatic_Dispatch()
    {
        var root=Path.Combine(Path.GetTempPath(),"OpenListBusinessObserver-"+Guid.NewGuid().ToString("N"));PreparePlugin(root);
        var variables=new Dictionary<string,string?>
        {
            ["OpenList__Plugins__PreinstalledDirectory"]=Path.Combine(root,"preinstalled"),
            ["OpenList__Plugins__DataDirectory"]=Path.Combine(root,"data"),
            ["OpenList__Plugins__Consumers__Download__Enabled"]="true",
            ["OpenList__Plugins__Consumers__Download__ProviderId"]="offline",
            ["OpenList__Plugins__Consumers__EventCapture__Enabled"]="true",
            ["OpenList__Plugins__Consumers__EventCapture__PollSeconds"]="5",
            ["OpenList__Plugins__Consumers__Notification__Enabled"]="false",
            ["OpenList__Plugins__Consumers__Event__Enabled"]="false"
        };
        var prior=variables.ToDictionary(x=>x.Key,x=>Environment.GetEnvironmentVariable(x.Key));
        try
        {
            foreach(var v in variables)Environment.SetEnvironmentVariable(v.Key,v.Value);
            await using var factory=new TestWebAppFactory();factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
            using var client=factory.CreateClient();await Login(client);
            await Assert.That(client.BaseAddress!.IsLoopback&&client.BaseAddress.Port!=5244).IsTrue();
            var runtime=new PluginWorkflowRuntime(factory.Services.GetRequiredService<PluginHost>());
            await Assert.That(runtime.ListEvents().Count).IsEqualTo(0);
            var submitted=await Read(await client.PostAsJsonAsync("/api/task/plugin_download/submit",new{source="synthetic:observer"}));
            await Assert.That(submitted.GetProperty("code").GetInt32()).IsEqualTo(200);
            var id=submitted.GetProperty("data").GetProperty("taskId").GetString()!;
            // Observe the actual hosted timer; no direct capture call before the event appears.
            for(var i=0;i<200&&runtime.ListEvents().Count==0;i++)await Task.Delay(100);
            var record=runtime.ListEvents().Single();
            await Assert.That(record.Type.ToString()).IsEqualTo("DownloadCompleted");
            await Assert.That(record.ResourceId is null&&record.WorkId is null&&record.CausationId is null).IsTrue();
            var svc=factory.Services.GetRequiredService<OpenList.Server.Services.PluginBusinessDispatchService>();
            await svc.CapturePageAsync(0,CancellationToken.None);await svc.CapturePageAsync(0,CancellationToken.None);
            await Assert.That(runtime.ListEvents().Count).IsEqualTo(1);
            await Assert.That(runtime.ListEvents()[0]).IsEqualTo(record);
            var availability=await Read(await client.GetAsync("/api/task/plugin_download/dispatch-availability?tid="+id));
            await Assert.That(availability.GetProperty("data").GetProperty("reviewEventRecorded").GetBoolean()).IsTrue();
            await Assert.That(availability.GetProperty("data").GetProperty("notification").GetBoolean()).IsFalse();
            await Assert.That(availability.GetProperty("data").GetProperty("event").GetBoolean()).IsFalse();
            await Assert.That(Directory.GetFiles(Path.Combine(root,"data","download-candidates"),"*.review-*.json").Length).IsEqualTo(0);
            using var scope=factory.Services.CreateScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(0);
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(0);
        }
        finally
        {
            foreach(var v in prior)Environment.SetEnvironmentVariable(v.Key,v.Value);
            try{Directory.Delete(root,true);}catch(IOException){}catch(UnauthorizedAccessException){}
        }
    }
}
