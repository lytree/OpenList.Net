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
using OpenList.Media.Services;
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
        const string reviewStatusPath="/api/media/manage/resource-intake/plugin-download/review-status?taskId=synthetic-task";
        var reviews=await admin.GetFromJsonAsync<JsonElement>(reviewStatusPath);await Assert.That(reviews.GetProperty("data").GetProperty("enabled").GetBoolean()).IsFalse();
        await Assert.That(reviews.GetProperty("data").GetProperty("rows").GetArrayLength()).IsEqualTo(0);
        await Assert.That((await anonymous.GetAsync(reviewStatusPath)).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    [Arguments(false,false,false)]
    [Arguments(true,false,false)]
    [Arguments(true,false,true)]
    [Arguments(true,true,false)]
    public async Task Exact_Owner_Verified_Stage_Durable_Authorization_No_Transfer_And_Changed_Evidence_Refused(bool executeFixture,bool compete,bool reviewTamper)
    {
        if(!OperatingSystem.IsWindows())return;
        var root=Path.Combine(Path.GetTempPath(),"ol-landing-qa-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        var browserScript=executeFixture?null:Environment.GetEnvironmentVariable("OPENLIST_PLUGIN_LANDING_EDGE_SCRIPT");
        var reviewScript=executeFixture&&!compete&&!reviewTamper?Environment.GetEnvironmentVariable("OPENLIST_PLUGIN_LANDING_REVIEW_EDGE_SCRIPT"):null;
        var oldDist=Environment.GetEnvironmentVariable("OpenList__DistDir");
        var chosenScript=browserScript??reviewScript;
        if(!string.IsNullOrWhiteSpace(chosenScript)){var dist=Path.GetFullPath(Path.Combine(Path.GetDirectoryName(chosenScript)!,".."));if(!File.Exists(Path.Combine(dist,"index.html")))throw new InvalidOperationException("Build isolated frontend first");Environment.SetEnvironmentVariable("OpenList__DistDir",dist);}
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
                var grant=await db.Set<MediaGraphConsumerGrant>().SingleAsync(g=>g.UserId==owner&&g.LibraryId==library);grant.Allowed=value;grant.Revision++;await db.SaveChangesAsync();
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
            // Test the unbound orchestration using the genuine prior authorization receipt.
            // No route or worker exposes this internal intent method; no native execution is called.
            Guid executeRequest=Guid.NewGuid(),physicalAttempt=Guid.Empty;string authorizationSession;byte[] rival=[7,8,9,10];int reviewReceipts=0,expectedQueue=0;long isolatedQueueId=0;
            using(var scope=factory.Services.CreateScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();var mounted=scope.ServiceProvider.GetRequiredService<OpenList.Infrastructure.Services.MountService>();
                var maintenance=scope.ServiceProvider.GetRequiredService<IOperationMaintenanceGate>();var plugins=factory.Services.GetRequiredService<PluginHost>();
                var saved=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleAsync(r=>r.RequestId==request);
                var auth=JsonSerializer.Deserialize<ResourceGraphManagementEndpoints.LandingAuthorization>(saved.ResultJson)!;authorizationSession=auth.SessionDigest;
                var bad=await ResourceGraphManagementEndpoints.BeginLandingTransferIntentAsync(library,request,executeRequest,owner,new string('0',64),db,mounted,maintenance,plugins,TimeProvider.System,default);
                await Assert.That(bad).IsNull();
                if(executeFixture)await Assert.That(await ResourceGraphManagementEndpoints.BeginLandingTransferIntentAsync(library,request,executeRequest,owner,authorizationSession,db,mounted,maintenance,plugins,TimeProvider.System,default,true)).IsNull();
                var intent=await ResourceGraphManagementEndpoints.BeginLandingTransferIntentAsync(library,request,executeRequest,owner,authorizationSession,db,mounted,maintenance,plugins,TimeProvider.System,default,executeFixture,factory.Services.GetRequiredService<PluginLandingRuntime>(),compete?()=>File.WriteAllBytes(factory.ResolvePath("landing/fixture.mp4"),rival):null);
                await Assert.That(intent).IsNotNull();await Assert.That(intent!.Fresh).IsTrue();physicalAttempt=intent.Attempt.AttemptId;await Assert.That(intent.State).IsEqualTo(executeFixture?(compete?"transfer_review_required":"landed_verified_review_required"):"attempt_recorded_not_executed");
                if(executeFixture){var outcomeRow=await db.Set<ResourceGraphReceipt>().AsNoTracking().SingleAsync(r=>r.ResultJson.Contains("plugin-landing-transfer-outcome-v1"));var outcome=JsonSerializer.Deserialize<ResourceGraphManagementEndpoints.LandingTransferOutcome>(outcomeRow.ResultJson)!;await Assert.That(outcome.CreateAttempted&&outcome.RenameAttempted).IsTrue();await Assert.That(outcome.NativeAttemptResult).IsEqualTo(compete?"ReviewRequired":"LandedAndVerified");await Assert.That(outcome.Native!=null&&outcome.ObservationDigest!=null).IsEqualTo(!compete);}
                await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(receiptCount+(executeFixture?4:3));
                await Assert.That(await PluginLandingQuarantine.BlocksPathAsync(db,mounted,"/test/landing/fixture.mp4",default)).IsTrue();
                var runtime=factory.Services.GetRequiredService<PluginLandingRuntime>();var reviewId=Guid.NewGuid();var reviewRequest=Guid.NewGuid();
                await Assert.That(await ResourceGraphManagementEndpoints.PreviewLandingQueueReviewAsync(library,physicalAttempt,reviewId,owner,authorizationSession,db,mounted,maintenance,plugins,new PluginLandingRuntime(false),TimeProvider.System,default)).IsNull();
                var reviewPreview=await ResourceGraphManagementEndpoints.PreviewLandingQueueReviewAsync(library,physicalAttempt,reviewId,owner,authorizationSession,db,mounted,maintenance,plugins,runtime,TimeProvider.System,default);
                if(!executeFixture||compete){await Assert.That(reviewPreview).IsNull();}
                else
                {
                    await Assert.That(reviewPreview).IsNotNull();await Assert.That(reviewPreview!.Proof.Size).IsEqualTo(bytes.Length);
                    reviewReceipts=1;
                    await Assert.That(await ResourceGraphManagementEndpoints.PreviewLandingQueueReviewAsync(library,physicalAttempt,reviewId,owner,authorizationSession,db,mounted,maintenance,plugins,runtime,TimeProvider.System,default)).IsEqualTo(reviewPreview);
                    await Assert.That(await ResourceGraphManagementEndpoints.ConfirmLandingQueueReviewAsync(library,reviewId,reviewRequest,owner,new string('0',64),db,mounted,maintenance,plugins,runtime,TimeProvider.System,default)).IsNull();
                    if(reviewTamper)await factory.WriteFileAsync("landing/fixture.mp4",rival);
                    var queued=await ResourceGraphManagementEndpoints.ConfirmLandingQueueReviewAsync(library,reviewId,reviewRequest,owner,authorizationSession,db,mounted,maintenance,plugins,runtime,TimeProvider.System,default);
                    if(reviewTamper)await Assert.That(queued).IsNull();
                    else
                    {
                        await Assert.That(queued).IsNotNull();await Assert.That(queued!.State).IsEqualTo("isolated_pending_review");isolatedQueueId=queued.QueueId;reviewReceipts=3;expectedQueue=1;
                        await Assert.That(await ResourceGraphManagementEndpoints.ConfirmLandingQueueReviewAsync(library,reviewId,reviewRequest,owner,authorizationSession,db,mounted,maintenance,plugins,runtime,TimeProvider.System,default)).IsEqualTo(queued);
                        await Assert.That(await ResourceGraphManagementEndpoints.ConfirmLandingQueueReviewAsync(library,reviewId,Guid.NewGuid(),owner,authorizationSession,db,mounted,maintenance,plugins,runtime,TimeProvider.System,default)).IsNull();
                        var qr=await db.Set<ResourceIntakeQueueEntry>().AsNoTracking().SingleAsync();await Assert.That(qr.Origin).IsEqualTo("plugin_landing_review");await Assert.That(qr.Status).IsEqualTo("pending");
                    }
                }
                await Assert.That(await db.Set<ResourceIntakeQueueEntry>().CountAsync()).IsEqualTo(expectedQueue);
                await Assert.That(await db.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(0);await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(0);
            }
                        var reviewStatusPath="/api/media/manage/resource-intake/plugin-download/review-status?taskId="+taskId;
            var publicStatus=await admin.GetFromJsonAsync<JsonElement>(reviewStatusPath);await Assert.That(Code(publicStatus)).IsEqualTo(200);
            var statusData=publicStatus.GetProperty("data");await Assert.That(statusData.GetProperty("readOnly").GetBoolean()).IsTrue();await Assert.That(statusData.GetProperty("transferEnabled").GetBoolean()).IsFalse();await Assert.That(statusData.GetProperty("reviewEnabled").GetBoolean()).IsFalse();
            var publicRow=statusData.GetProperty("rows").EnumerateArray().Single();await Assert.That(publicRow.GetProperty("attemptId").GetGuid()).IsEqualTo(physicalAttempt);
            await Assert.That(publicRow.GetProperty("state").GetString()).IsEqualTo(!executeFixture?"attempt_recorded_review_required":compete?"transfer_review_required":reviewTamper?"evidence_changed_review_required":"isolated_pending_review");
            await Assert.That(publicRow.GetProperty("currentVerified").GetBoolean()).IsEqualTo(executeFixture&&!compete&&!reviewTamper);
            await Assert.That(publicRow.GetProperty("isolatedPending").GetBoolean()).IsEqualTo(expectedQueue==1);
            await Assert.That(publicStatus.GetRawText().Contains("fixture.mp4")||publicStatus.GetRawText().Contains(staging)||publicStatus.GetRawText().Contains(artifact.Sha256!)).IsFalse();
            if(!string.IsNullOrWhiteSpace(reviewScript))await BrowserReviewAsync(reviewScript,admin,taskId);
            var wrongSession=await second.GetFromJsonAsync<JsonElement>(reviewStatusPath);await Assert.That(Code(wrongSession)).IsEqualTo(200);await Assert.That(wrongSession.GetProperty("data").GetProperty("rows").GetArrayLength()).IsEqualTo(0);
            await factory.SeedUserAsync("viewer","viewer");using var viewer=factory.CreateClient();var vl=await Api(viewer,"auth/login",new{username="viewer",password="viewer"});viewer.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",vl.GetProperty("data").GetProperty("token").GetString());
                        // This product treats every signed-in account as a manager (admin policy is authenticated user).
            // Even a different manager with its own explicit allow cannot inspect the original owner's task.
            using(var scope=factory.Services.CreateScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();var viewerId=await db.Users.Where(x=>x.Username=="viewer").Select(x=>x.Id).SingleAsync();
                db.Add(new MediaGraphConsumerGrant{UserId=viewerId,LibraryId=library,Allowed=true,Revision=1,ChangedBy=owner,ChangedAt=DateTimeOffset.UtcNow});await db.SaveChangesAsync();
            }
            var viewerDenied=await viewer.GetFromJsonAsync<JsonElement>(reviewStatusPath);await Assert.That(Code(viewerDenied)).IsEqualTo(404);
            await Grant(false);var revoked=await admin.GetFromJsonAsync<JsonElement>(reviewStatusPath);await Assert.That(Code(revoked)).IsEqualTo(200);await Assert.That(revoked.GetProperty("data").GetProperty("rows").GetArrayLength()).IsEqualTo(0);await Grant(true);
            var logout=await admin.GetFromJsonAsync<JsonElement>("/api/auth/logout");await Assert.That(Code(logout)).IsEqualTo(200);
            await Assert.That((await admin.GetAsync(reviewStatusPath)).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
            await using var restarted=await factory.RestartFixtureAsync();restarted.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var againClient=restarted.CreateClient();await Login(againClient);
            using(var scope=restarted.Services.CreateScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();var mounted=scope.ServiceProvider.GetRequiredService<OpenList.Infrastructure.Services.MountService>();
                var maintenance=scope.ServiceProvider.GetRequiredService<IOperationMaintenanceGate>();var plugins=restarted.Services.GetRequiredService<PluginHost>();
                var retry=await ResourceGraphManagementEndpoints.BeginLandingTransferIntentAsync(library,request,executeRequest,owner,authorizationSession,db,mounted,maintenance,plugins,TimeProvider.System,default);
                await Assert.That(retry).IsNotNull();await Assert.That(retry!.Fresh).IsFalse();await Assert.That(retry.State).IsEqualTo(executeFixture?(compete?"transfer_review_required":"landed_verified_review_required"):"attempt_recorded_review_required");
                await Assert.That(await ResourceGraphManagementEndpoints.BeginLandingTransferIntentAsync(library,request,Guid.NewGuid(),owner,authorizationSession,db,mounted,maintenance,plugins,TimeProvider.System,default)).IsNull();
                await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(receiptCount+(executeFixture?4:3)+reviewReceipts);
                await Assert.That(await db.Set<ResourceIntakeQueueEntry>().CountAsync()).IsEqualTo(expectedQueue);await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(0);
            }
            await Assert.That(File.Exists(restarted.ResolvePath("landing/fixture.mp4"))).IsEqualTo(executeFixture);
            if(executeFixture){await Assert.That((await File.ReadAllBytesAsync(restarted.ResolvePath("landing/fixture.mp4"))).SequenceEqual(compete||reviewTamper?rival:bytes)).IsTrue();await Assert.That(File.Exists(restarted.ResolvePath("landing/ol-landing-"+physicalAttempt.ToString("N")+".olpart"))).IsEqualTo(compete);await Assert.That(Code(await Api(againClient,$"media/manage/library/libraries/{library}/scan",new{}))).IsEqualTo(409);}
            await Assert.That((await File.ReadAllBytesAsync(staging)).SequenceEqual(bytes)).IsTrue();
            if(expectedQueue==1)
            {
                var list=await againClient.GetFromJsonAsync<JsonElement>("/api/"+prefix.Replace("/plugin-download","")+"/queue");
                await Assert.That(Code(list)).IsEqualTo(200);await Assert.That(list.GetProperty("data").GetProperty("candidates").GetArrayLength()).IsEqualTo(0);
                var decide=await Api(againClient,prefix.Replace("/plugin-download","")+"/queue/decision/preview",new{queueId=isolatedQueueId,expectedRevision=1,action="reject",reason="manual"});
                await Assert.That(Code(decide)).IsEqualTo(409);
            }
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
    [Test]
    public async Task Durable_Path_Claim_Quarantines_Ordinary_Preview_And_Legacy_Scan()
    {
        if(!OperatingSystem.IsWindows())return;
        await using var factory=new TestWebAppFactory(false,s=>s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true))));
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var admin=factory.CreateClient();await Login(admin);
        await factory.SeedStorageAsync();await factory.WriteFileAsync("quarantine/held.mp4",[1,2,3]);await factory.WriteFileAsync("quarantine/normal.mp4",[4,5,6]);
        long id,owner;
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();owner=await db.Users.Where(u=>u.Username=="admin").Select(u=>u.Id).SingleAsync();
            var lib=new MediaLibrary{Name="Synthetic quarantine",Path="/test/quarantine",Private=true,AutoScan=false};db.Add(lib);await db.SaveChangesAsync();id=lib.Id;
        }
        var prefix=$"media/manage/resource-intake/libraries/{id}";
        var initial=await Api(admin,prefix+"/preview",new{origin="scan_preview"});await Assert.That(Code(initial)).IsEqualTo(200);
        var old=initial.GetProperty("data");var held=old.GetProperty("candidates").EnumerateArray().Single(x=>x.GetProperty("path").GetString()=="/test/quarantine/held.mp4");
        await Assert.That(old.GetProperty("candidates").GetArrayLength()).IsEqualTo(2);
        const string heldPath="/test/quarantine/held.mp4", normalPath="/test/quarantine/normal.mp4";
        var association=$"media/manage/association/libraries/{id}/selection";
        var oldDirect=await Api(admin,association+"/preview",new{paths=new[]{heldPath},filesOnly=true});
        await Assert.That(Code(oldDirect)).IsEqualTo(200);
        var oldDirectData=oldDirect.GetProperty("data");
        await Assert.That(oldDirectData.GetProperty("rows").GetArrayLength()).IsEqualTo(1);
        await Assert.That(oldDirectData.GetProperty("rows")[0].GetProperty("size").GetInt64()).IsEqualTo(3);
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();var mount=scope.ServiceProvider.GetRequiredService<OpenList.Infrastructure.Services.MountService>();
            var evidence=new PluginLandingQuarantine.Claim(owner,id,Guid.NewGuid(),Guid.NewGuid(),"/test/quarantine/held.mp4",Convert.ToHexString(SHA256.HashData(new byte[]{1,2,3})));
            db.Add(PluginLandingQuarantine.Seal(evidence,DateTimeOffset.UtcNow));await db.SaveChangesAsync();
            await Assert.That(await PluginLandingQuarantine.BlocksPathAsync(db,mount,"/TEST/QUARANTINE/HELD.MP4",default)).IsTrue();
            await Assert.That(await PluginLandingQuarantine.BlocksPathAsync(db,mount,"/test/quarantine/normal.mp4",default)).IsFalse();
            await Assert.That(await PluginLandingQuarantine.BlocksRootAsync(db,mount,"/test/quarantine",default)).IsTrue();
        }
        var stale=await Api(admin,prefix+"/review",new{previewId=old.GetProperty("previewId").GetGuid(),candidateIds=new[]{held.GetProperty("candidateId").GetGuid()}});await Assert.That(Code(stale)).IsEqualTo(409);
        var fresh=await Api(admin,prefix+"/preview",new{origin="scan_preview"});await Assert.That(Code(fresh)).IsEqualTo(200);
        var remaining=fresh.GetProperty("data").GetProperty("candidates").EnumerateArray().ToArray();await Assert.That(remaining.Length).IsEqualTo(1);
        await Assert.That(remaining[0].GetProperty("path").GetString()).IsEqualTo("/test/quarantine/normal.mp4");
        var legacy=await Api(admin,$"media/manage/library/libraries/{id}/scan",new{});await Assert.That(Code(legacy)).IsEqualTo(409);
        async Task<int> ConfirmDirect(JsonElement data,string path)=>Code(await Api(admin,association+"/confirm",new{previewId=data.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N"),paths=new[]{path}}));
        await Assert.That(await ConfirmDirect(oldDirectData,heldPath)).IsEqualTo(409);
        var explicitPreview=await Api(admin,association+"/preview",new{paths=new[]{heldPath},filesOnly=true});
        await Assert.That(Code(explicitPreview)).IsEqualTo(200);
        var explicitData=explicitPreview.GetProperty("data");var blocked=explicitData.GetProperty("rows")[0];
        await Assert.That(blocked.GetProperty("reason").GetString()).IsEqualTo("plugin_landing_path_review_required");
        await Assert.That(blocked.GetProperty("size").GetInt64()).IsEqualTo(0);
        await Assert.That(blocked.GetProperty("stamp").GetInt64()).IsEqualTo(0);
        await Assert.That(await ConfirmDirect(explicitData,heldPath)).IsEqualTo(409);
        var directory=await Api(admin,association+"/preview",new{paths=new[]{"/test/quarantine"}});
        await Assert.That(Code(directory)).IsEqualTo(200);
        var visible=directory.GetProperty("data").GetProperty("rows").EnumerateArray().ToArray();
        await Assert.That(visible.Length).IsEqualTo(1);
        await Assert.That(visible[0].GetProperty("path").GetString()).IsEqualTo(normalPath);
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(0);
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(0);await Assert.That(await db.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(0);
            await Assert.That(await db.Set<ResourceIntakeQueueEntry>().CountAsync()).IsEqualTo(0);
        }
        await Assert.That(await ConfirmDirect(directory.GetProperty("data"),normalPath)).IsEqualTo(200);
        long fileId,itemId;
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var normal=await db.MediaFiles.SingleAsync();await Assert.That(normal.Path).IsEqualTo(normalPath);
            fileId=normal.Id;itemId=normal.ItemId;normal.Availability=MediaAvailability.Missing;await db.SaveChangesAsync();
        }
        var choices=await admin.GetFromJsonAsync<JsonElement>($"/api/media/manage/association/files/{fileId}/relink/candidates");
        await Assert.That(Code(choices)).IsEqualTo(200);
        await Assert.That(choices.GetProperty("data").GetProperty("choices").EnumerateArray().Any(x=>x.GetProperty("path").GetString()==heldPath)).IsFalse();
        var relink=await Api(admin,association+"/preview",new{paths=new[]{heldPath},fileId});
        await Assert.That(Code(relink)).IsEqualTo(200);
        await Assert.That(relink.GetProperty("data").GetProperty("rows")[0].GetProperty("reason").GetString()).IsEqualTo("plugin_landing_path_review_required");
        await Assert.That(await ConfirmDirect(relink.GetProperty("data"),heldPath)).IsEqualTo(409);
        long heldId,heldRevision;
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            // Simulate a historical record discovered after quarantine. This is not an admission.
            var prior=new MediaFile{ItemId=itemId,Path=heldPath,Size=3,Availability=MediaAvailability.Available};
            db.MediaFiles.Add(prior);await db.SaveChangesAsync();heldId=prior.Id;heldRevision=prior.Revision;
        }
        var graph=await Api(admin,$"media/manage/works/{itemId}/resource-graph/association/preview",new{fileId=heldId});
        await Assert.That(Code(graph)).IsEqualTo(409);
        var graphStatus=await admin.GetFromJsonAsync<JsonElement>($"/api/media/manage/works/{itemId}/resource-graph");
        await Assert.That(Code(graphStatus)).IsEqualTo(200);
        await Assert.That(graphStatus.GetProperty("data").GetProperty("files").EnumerateArray().Any(x=>x.GetProperty("path").GetString()==heldPath)).IsFalse();
        var links=await Api(admin,"media/manage/association/files/links",new{paths=new[]{heldPath,normalPath}});
        await Assert.That(Code(links)).IsEqualTo(200);
        await Assert.That(links.GetProperty("data").GetArrayLength()).IsEqualTo(1);
        await Assert.That(links.GetProperty("data")[0].GetProperty("path").GetString()).IsEqualTo(normalPath);
        var display=await Api(admin,$"media/manage/association/files/{heldId}/display",new{libraryId=id,itemId,path=heldPath,revision=heldRevision,hidden=true,requestId=Guid.NewGuid().ToString("N")});
        await Assert.That(Code(display)).IsEqualTo(409);
        // Same physical target under a genuinely mounted alternative VFS path is also held.
        const string aliasPath="/quarantine-alias/held.mp4";
        await Assert.That(Code(await Api(admin,"admin/storage/create",new{mount_path="/quarantine-alias",driver="Local",addition=JsonSerializer.Serialize(new{root_folder_path=factory.ResolvePath("quarantine")})}))).IsEqualTo(200);
        long aliasId,aliasRevision;
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();var mount=scope.ServiceProvider.GetRequiredService<OpenList.Infrastructure.Services.MountService>();
            await Assert.That(await PluginLandingQuarantine.BlocksPathAsync(db,mount,aliasPath,default)).IsTrue();
            var permitted=await PluginLandingQuarantine.AllowedPathsAsync(db,mount,new[]{aliasPath,normalPath},default);
            await Assert.That(permitted!.SetEquals(new[]{normalPath})).IsTrue();
            var alias=new MediaFile{ItemId=itemId,Path=aliasPath,Size=3,Availability=MediaAvailability.Available};
            db.MediaFiles.Add(alias);await db.SaveChangesAsync();aliasId=alias.Id;aliasRevision=alias.Revision;
        }
        var aliasLinks=await Api(admin,"media/manage/association/files/links",new{paths=new[]{aliasPath,normalPath}});
        await Assert.That(Code(aliasLinks)).IsEqualTo(200);await Assert.That(aliasLinks.GetProperty("data").GetArrayLength()).IsEqualTo(1);
        await Assert.That(Code(await Api(admin,$"media/manage/association/files/{aliasId}/display",new{libraryId=id,itemId,path=aliasPath,revision=aliasRevision,hidden=true,requestId=Guid.NewGuid().ToString("N")}))).IsEqualTo(409);
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(0);
            await Assert.That(await db.Set<ResourceIntakeQueueEntry>().CountAsync()).IsEqualTo(0);
            await Assert.That(await db.MediaSuppressions.CountAsync()).IsEqualTo(0);
        }
        await Assert.That((await File.ReadAllBytesAsync(factory.ResolvePath("quarantine/held.mp4"))).SequenceEqual(new byte[]{1,2,3})).IsTrue();
    }
    [Test]
    public async Task Durable_Path_Claim_Quarantines_Reserved_Root_Pilot_And_Canonical_Projection()
    {
        if(!OperatingSystem.IsWindows())return;
        await using var factory=new TestWebAppFactory(false,s=>s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true))));
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var admin=factory.CreateClient();await Login(admin);
        await factory.SeedStorageAsync();await factory.WriteFileAsync("primary/normal.mp4",[4,5,6]);await factory.WriteFileAsync("extra/held.mp4",[1,2,3]);
        async Task<JsonElement> Ok(string path,object body){var response=await Api(admin,path,body);await Assert.That(Code(response)).IsEqualTo(200);return response.GetProperty("data");}
        const string libs="media/manage/library/libraries";
        var lib=await Ok(libs,new{name="Synthetic reserved quarantine",path="/test/primary",type=2,auto_scan=false,@private=true});
        var id=lib.GetProperty("id").GetInt64();var roots=$"{libs}/{id}/roots";
        var draft=await Ok(roots+"/preview",new{paths=new[]{"/test/extra"}});
        var draftId=(await Ok(roots+"/confirm",new{previewId=draft.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")})).GetProperty("drafts")[0].GetProperty("id").GetInt64();
        var reserve=$"{roots}/{draftId}/reservation";var rp=await Ok(reserve+"/preview",new{action="reserve"});
        await Ok(reserve+"/confirm",new{previewId=rp.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var pilot=$"{roots}/{draftId}/pilot";var pp=await Ok(pilot+"/preview",new{});
        var indexed=await Ok(pilot+"/confirm",new{previewId=pp.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")});
        var replay=await Ok(pilot+"/preview",new{});
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var owner=await db.Users.Where(u=>u.Username=="admin").Select(u=>u.Id).SingleAsync();
            var held=new PluginLandingQuarantine.Claim(owner,id,Guid.NewGuid(),Guid.NewGuid(),"/test/extra/held.mp4",Convert.ToHexString(SHA256.HashData(new byte[]{1,2,3})));
            db.Add(PluginLandingQuarantine.Seal(held,DateTimeOffset.UtcNow));await db.SaveChangesAsync();
            await Assert.That(await db.MediaRootPilotFiles.CountAsync()).IsEqualTo(1);
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(0);
        }
        await Assert.That(Code(await Api(admin,pilot+"/canonical",new{generation=indexed.GetProperty("generation").GetString()}))).IsEqualTo(409);
        await Assert.That(Code(await Api(admin,pilot+"/confirm",new{previewId=replay.GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N")}))).IsEqualTo(409);
        await Assert.That(Code(await Api(admin,pilot+"/preview",new{}))).IsEqualTo(409);
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.MediaRootPilotFiles.CountAsync()).IsEqualTo(1);
            await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(0);
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(0);
            await Assert.That(await db.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(0);
        }
        await Assert.That((await File.ReadAllBytesAsync(factory.ResolvePath("extra/held.mp4"))).SequenceEqual(new byte[]{1,2,3})).IsTrue();
    }

    private static async Task BrowserReviewAsync(string script,HttpClient admin,string taskId)
    {
        var address=admin.BaseAddress!;if(!address.IsLoopback||address.Port is 5244 or 8787)throw new InvalidOperationException("isolated loopback required");
        var psi=new System.Diagnostics.ProcessStartInfo("node"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true,WorkingDirectory=Path.GetDirectoryName(script)!};
        psi.ArgumentList.Add(script);psi.ArgumentList.Add(address.GetLeftPart(UriPartial.Authority));psi.ArgumentList.Add(taskId);
        var token=admin.DefaultRequestHeaders.GetValues("Authorization").Single();psi.Environment["OPENLIST_PLUGIN_LANDING_REVIEW_EDGE_TOKEN"]=token;
        using var process=System.Diagnostics.Process.Start(psi)??throw new InvalidOperationException("Edge unavailable");
        var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try{await process.WaitForExitAsync(timeout.Token);}catch(OperationCanceledException){process.Kill(entireProcessTree:true);throw;}
        Console.WriteLine((await stdout).Replace(token,"[synthetic token redacted]"));
        if(process.ExitCode!=0)throw new InvalidOperationException("isolated review status Edge failed: "+(await stderr).Replace(token,"[synthetic token redacted]"));
    }
}