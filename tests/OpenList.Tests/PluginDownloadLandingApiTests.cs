using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenList.Core.Interfaces;
using OpenList.Core.Configuration;
using OpenList.Infrastructure.Backup;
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
        const string admission="media/manage/resource-intake/libraries/1/plugin-download/admission";
        var pending=new{requestId=Guid.NewGuid(),attemptId=Guid.NewGuid()};
        await Assert.That((await anonymous.PostAsJsonAsync("/api/"+admission+"/preview",pending)).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(Code(await Api(admin,admission+"/preview",pending))).IsEqualTo(403);
        await Assert.That(Code(await Api(admin,admission+"/confirm",new{requestId=Guid.NewGuid(),previewId=Guid.NewGuid()}))).IsEqualTo(403);
    }

    [Test]
    [Arguments(false,false,false,"none")]
    [Arguments(true,false,false,"none")]
    [Arguments(true,false,true,"none")]
    [Arguments(true,true,false,"none")]
    [Arguments(true,false,false,"success")]
    [Arguments(true,false,false,"tamper")]
    [Arguments(true,false,false,"revoke")]
    [Arguments(true,false,false,"source_tamper")]
    [Arguments(false,false,false,"unknown")]
    [Arguments(true,true,false,"unknown")]
    public async Task Exact_Owner_Verified_Stage_Durable_Authorization_No_Transfer_And_Changed_Evidence_Refused(bool executeFixture,bool compete,bool reviewTamper,string admissionMode)
    {
        if(!OperatingSystem.IsWindows())return;
        var root=Path.Combine(Path.GetTempPath(),"ol-landing-qa-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        var browserScript=executeFixture||admissionMode!="none"?null:Environment.GetEnvironmentVariable("OPENLIST_PLUGIN_LANDING_EDGE_SCRIPT");
        var reviewScript=executeFixture&&!compete&&!reviewTamper&&admissionMode=="none"?Environment.GetEnvironmentVariable("OPENLIST_PLUGIN_LANDING_REVIEW_EDGE_SCRIPT"):null;
        var admissionScript=admissionMode=="success"?Environment.GetEnvironmentVariable("OPENLIST_PLUGIN_LANDING_ADMISSION_EDGE_SCRIPT"):null;
        var oldDist=Environment.GetEnvironmentVariable("OpenList__DistDir");
        var chosenScript=browserScript??reviewScript??admissionScript;
        if(!string.IsNullOrWhiteSpace(chosenScript)){var dist=Path.GetFullPath(Path.Combine(Path.GetDirectoryName(chosenScript)!,".."));if(!File.Exists(Path.Combine(dist,"index.html")))throw new InvalidOperationException("Build isolated frontend first");Environment.SetEnvironmentVariable("OpenList__DistDir",dist);}
        var oldData=Environment.GetEnvironmentVariable("OpenList__Plugins__DataDirectory");
        var oldPackages=Environment.GetEnvironmentVariable("OpenList__Plugins__PreinstalledDirectory");
        var oldJellyfin=Environment.GetEnvironmentVariable("OPENLIST_JELLYFIN");
        if(admissionMode=="success")Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN","1");
        Environment.SetEnvironmentVariable("OpenList__Plugins__DataDirectory",Path.Combine(root,"data"));
        Environment.SetEnvironmentVariable("OpenList__Plugins__PreinstalledDirectory",Path.Combine(root,"packages"));
        try
        {
            await using var seedFactory=new TestWebAppFactory(false,s=>
            {
                s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true)));
                s.Replace(ServiceDescriptor.Singleton(new PluginLandingRuntime(true,admissionMode!="none")));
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
            int admissionReceipts=0;Guid recordedResource=Guid.Empty;Guid finalPreview=Guid.Empty,finalRequest=Guid.Empty;
            if(admissionMode!="none")
            {
                var admission=prefix+"/admission";var input=new{requestId=Guid.NewGuid(),attemptId=physicalAttempt};
                await Assert.That(statusData.GetProperty("candidateAdmissionEnabled").GetBoolean()).IsTrue();
                await Assert.That(Code(await Api(second,admission+"/preview",input))).IsEqualTo(404);
                await Assert.That(Code(await Api(viewer,admission+"/preview",input))).IsEqualTo(404);
                var approved=await Api(admin,admission+"/preview",input);
                if(expectedQueue==0)await Assert.That(Code(approved)).IsEqualTo(409);
                else
                {
                    await Assert.That(Code(approved)).IsEqualTo(200);finalPreview=approved.GetProperty("data").GetProperty("previewId").GetGuid();
                    await Assert.That(approved.GetRawText().Contains("fixture.mp4")||approved.GetRawText().Contains(artifact.Sha256!)||approved.GetRawText().Contains(staging)).IsFalse();
                    await Assert.That(Code(await Api(admin,admission+"/preview",input))).IsEqualTo(200);admissionReceipts=1;
                    finalRequest=Guid.NewGuid();var confirmInput=new{requestId=finalRequest,previewId=finalPreview};
                    await Assert.That(Code(await Api(second,admission+"/confirm",confirmInput))).IsEqualTo(404);
                    await Assert.That(Code(await Api(viewer,admission+"/confirm",confirmInput))).IsEqualTo(404);
                    byte[] archive=[];
                    using(var scope=factory.Services.CreateScope())
                    {
                        var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                        await Assert.That(await db.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(0);
                        await Assert.That(await db.Set<ResourceDiscoveryCandidate>().CountAsync()).IsEqualTo(0);
                        if(admissionMode=="success")
                        {
                            using var before=new MemoryStream();await new FullBackupService(db,new DatabaseConfig{Type="sqlite"},new BackupMaintenanceGate()).ExportAsync(before,null);archive=before.ToArray();
                        }
                    }
                    if(admissionMode=="tamper")await factory.WriteFileAsync("landing/fixture.mp4",rival);
                    if(admissionMode=="revoke")await Grant(false);
                    if(admissionMode=="source_tamper")await File.WriteAllBytesAsync(staging,rival);
                    if(admissionMode=="review_receipt_changed")
                    {
                        using var scope=factory.Services.CreateScope();var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                        var pending=await db.Set<ResourceIntakeQueueEntry>().AsNoTracking().SingleAsync();
                        var ledger=await db.Set<ResourceGraphReceipt>().SingleAsync(x=>x.RequestId==pending.LastRequestId);ledger.Fingerprint=new string('F',64);
                        bool appendOnly=false;try{await db.SaveChangesAsync();}catch(InvalidOperationException ex)when(ex.Message.Contains("resource graph audit history is append-only",StringComparison.Ordinal)){appendOnly=true;}
                        await Assert.That(appendOnly).IsTrue();db.ChangeTracker.Clear();
                        // Simulate out-of-band database corruption only in this isolated temporary SQLite fixture;
                        // ordinary EF mutation was proved rejected above. No production path or guard is changed.
                        await Assert.That(db.Database.IsSqlite()).IsTrue();
                        await Assert.That(await db.Set<ResourceGraphReceipt>().Where(x=>x.RequestId==pending.LastRequestId).ExecuteUpdateAsync(u=>u.SetProperty(x=>x.Fingerprint,new string('F',64)))).IsEqualTo(1);
                    }
                    if(!string.IsNullOrWhiteSpace(admissionScript))
                    {
                        var ids=await BrowserAsync(admissionScript,admin,taskId);finalPreview=ids.Preview;finalRequest=ids.Request;
                        confirmInput=new{requestId=finalRequest,previewId=finalPreview};
                    }
                    var result=await Api(admin,admission+"/confirm",confirmInput);
                    if(admissionMode!="success")await Assert.That(Code(result)).IsEqualTo(409);
                    else
                    {
                        await Assert.That(Code(result)).IsEqualTo(200);var r=result.GetProperty("data");recordedResource=r.GetProperty("resourceId").GetGuid();
                        await Assert.That(r.GetProperty("state").GetString()).IsEqualTo("isolated_resource_candidate");
                        await Assert.That(r.GetProperty("createdNow").GetBoolean()&&r.GetProperty("currentVerified").GetBoolean()).IsEqualTo(string.IsNullOrWhiteSpace(admissionScript));
                        await Assert.That(r.GetProperty("replay").GetBoolean()).IsEqualTo(!string.IsNullOrWhiteSpace(admissionScript));
                        await Assert.That(r.GetProperty("playbackGrant").GetBoolean()||r.GetProperty("workAssociated").GetBoolean()||r.GetProperty("transfer").GetBoolean()).IsFalse();
                        var replay=await Api(admin,admission+"/confirm",confirmInput);await Assert.That(Code(replay)).IsEqualTo(200);
                        await Assert.That(replay.GetProperty("data").GetProperty("resourceId").GetGuid()).IsEqualTo(recordedResource);
                        await Assert.That(replay.GetProperty("data").GetProperty("replay").GetBoolean()).IsTrue();
                        await Assert.That(replay.GetProperty("data").GetProperty("currentVerified").GetBoolean()).IsFalse();
                        await Assert.That(Code(await Api(admin,admission+"/confirm",new{previewId=finalPreview,requestId=Guid.NewGuid()}))).IsEqualTo(409);
                        await Assert.That(Code(await Api(admin,admission+"/preview",new{requestId=Guid.NewGuid(),attemptId=physicalAttempt}))).IsEqualTo(409);
                        admissionReceipts=string.IsNullOrWhiteSpace(admissionScript)?3:7;
                        var historical=await admin.GetFromJsonAsync<JsonElement>(reviewStatusPath);var h=historical.GetProperty("data").GetProperty("rows")[0];
                        await Assert.That(h.GetProperty("state").GetString()).IsEqualTo("isolated_resource_candidate");
                        await Assert.That(h.GetProperty("isolatedPending").GetBoolean()||h.GetProperty("currentVerified").GetBoolean()).IsFalse();
                        await Assert.That(h.GetRawText().Contains(recordedResource.ToString())).IsFalse();
                        using(var scope=factory.Services.CreateScope())
                        {
                            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                            var resource=await db.Set<ResourceCatalogEntry>().SingleAsync();var candidate=await db.Set<ResourceDiscoveryCandidate>().SingleAsync();
                            await Assert.That(resource.Id).IsEqualTo(recordedResource);await Assert.That(resource.Availability).IsEqualTo("isolated_candidate");
                            await Assert.That(resource.CurrentPath).IsEqualTo("/test/landing/fixture.mp4");await Assert.That(resource.Size).IsEqualTo((long)bytes.Length);
                            var readMount=scope.ServiceProvider.GetRequiredService<OpenList.Infrastructure.Services.MountService>();
                            var originalFence=await MediaRootReadScope.CaptureAsync(db,readMount,default);
                            await Assert.That(originalFence.AllowsFile(resource.CurrentPath)).IsFalse();
                            var noAliasProof=await MediaRootReadScope.CaptureAsync(db,null,default);
                            await Assert.That(noAliasProof.AllowsFile(resource.CurrentPath)).IsFalse();
                            await Assert.That(candidate.Status).IsEqualTo("isolated_pending");await Assert.That(candidate.ResourceId).IsEqualTo(recordedResource);
                            await Assert.That(await db.Set<ResourceNativeIdentity>().CountAsync()).IsEqualTo(1);await Assert.That(await db.Set<ResourceLocationHistory>().CountAsync()).IsEqualTo(1);
                            var row=await db.Set<ResourceIntakeQueueEntry>().AsNoTracking().SingleAsync();await Assert.That(row.Status).IsEqualTo("admitted");
                            await Assert.That(row.Origin).IsEqualTo("plugin_landing_review");await Assert.That(row.Revision).IsEqualTo(2L);await Assert.That(row.LastRequestId).IsEqualTo(finalRequest);
                            await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(0);await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(0);
                            await Assert.That(await db.Set<MediaPlaybackUnit>().CountAsync()).IsEqualTo(0);await Assert.That(await db.Set<MediaFileResourceLink>().CountAsync()).IsEqualTo(0);
                            await Assert.That(await db.Set<MediaGraphConsumerGrant>().CountAsync()).IsEqualTo(2);
                            var stored=scope.ServiceProvider.GetRequiredService<OpenList.Infrastructure.Services.MountService>();
                            await Assert.That(await PluginLandingQuarantine.BlocksPathAsync(db,stored,resource.CurrentPath,default)).IsTrue();
                            bool refused=false;using var oldArchive=new MemoryStream(archive,false);
                            try{await new FullBackupService(db,new DatabaseConfig{Type="sqlite"},new BackupMaintenanceGate()).RestoreAsync(oldArchive,null,Path.Combine(root,"synthetic-safety"));}
                            catch(BackupException ex){refused=ex.Message.Contains("Resource graph restore refused",StringComparison.Ordinal);}
                            await Assert.That(refused).IsTrue();
                            await Assert.That(await db.Set<ResourceCatalogEntry>().AsNoTracking().CountAsync()).IsEqualTo(1);
                        }
                        var oldItems=await admin.GetFromJsonAsync<JsonElement>($"/api/media/items?library_id={library}&keyword=fixture");
                        await Assert.That(Code(oldItems)).IsEqualTo(200);await Assert.That(oldItems.GetProperty("data").GetProperty("total").GetInt32()).IsEqualTo(0);
                        var oldSelection=await Api(admin,$"media/manage/association/libraries/{library}/selection/preview",new{paths=new[]{"/test/landing/fixture.mp4"},filesOnly=true});
                        await Assert.That(oldSelection.GetProperty("data").GetProperty("rows")[0].GetProperty("reason").GetString()).IsEqualTo("plugin_landing_path_review_required");
                        var denied=await Api(admin,$"media/manage/association/libraries/{library}/selection/confirm",new{previewId=oldSelection.GetProperty("data").GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N"),paths=new[]{"/test/landing/fixture.mp4"}});
                        await Assert.That(Code(denied)).IsEqualTo(409);
                        var oldLinks=await Api(admin,"media/manage/association/files/links",new{paths=new[]{"/test/landing/fixture.mp4"}});await Assert.That(oldLinks.GetProperty("data").GetArrayLength()).IsEqualTo(0);
                        using var jelly=factory.CreateClient();using var authReq=new HttpRequestMessage(HttpMethod.Post,"/jellyfin/Users/AuthenticateByName"){Content=JsonContent.Create(new{Username="admin",Pw="admin"})};
                        authReq.Headers.TryAddWithoutValidation("Authorization","MediaBrowser Client=\"QA\", Device=\"Synthetic\", DeviceId=\"landing-isolation\", Version=\"1\"");
                        using var jauth=await jelly.SendAsync(authReq);await Assert.That(jauth.StatusCode).IsEqualTo(HttpStatusCode.OK);
                        var jtoken=(await jauth.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("AccessToken").GetString();jelly.DefaultRequestHeaders.TryAddWithoutValidation("X-Emby-Token",jtoken);
                        using var jlist=await jelly.GetAsync("/jellyfin/Items?Recursive=true&SearchTerm=fixture");await Assert.That(jlist.StatusCode).IsEqualTo(HttpStatusCode.OK);
                        await Assert.That((await jlist.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("TotalRecordCount").GetInt32()).IsEqualTo(0);
                    }
                    if(admissionMode=="revoke")await Grant(true);
                    if(admissionMode=="source_tamper")await File.WriteAllBytesAsync(staging,bytes);
                }
            }
            await Grant(false);var revoked=await admin.GetFromJsonAsync<JsonElement>(reviewStatusPath);await Assert.That(Code(revoked)).IsEqualTo(200);await Assert.That(revoked.GetProperty("data").GetProperty("rows").GetArrayLength()).IsEqualTo(0);await Grant(true);
            var logout=await admin.GetFromJsonAsync<JsonElement>("/api/auth/logout");await Assert.That(Code(logout)).IsEqualTo(200);
            await Assert.That((await admin.GetAsync(reviewStatusPath)).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
            await using var restarted=await factory.RestartFixtureAsync();restarted.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var againClient=restarted.CreateClient();await Login(againClient);
            if(recordedResource!=Guid.Empty)
            {
                await Assert.That(Code(await Api(againClient,prefix+"/admission/confirm",new{requestId=finalRequest,previewId=finalPreview}))).IsEqualTo(404);
            }
            using(var scope=restarted.Services.CreateScope())
            {
                var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();var mounted=scope.ServiceProvider.GetRequiredService<OpenList.Infrastructure.Services.MountService>();
                var maintenance=scope.ServiceProvider.GetRequiredService<IOperationMaintenanceGate>();var plugins=restarted.Services.GetRequiredService<PluginHost>();
                var retry=await ResourceGraphManagementEndpoints.BeginLandingTransferIntentAsync(library,request,executeRequest,owner,authorizationSession,db,mounted,maintenance,plugins,TimeProvider.System,default);
                await Assert.That(retry).IsNotNull();await Assert.That(retry!.Fresh).IsFalse();await Assert.That(retry.State).IsEqualTo(executeFixture?(compete?"transfer_review_required":"landed_verified_review_required"):"attempt_recorded_review_required");
                await Assert.That(await ResourceGraphManagementEndpoints.BeginLandingTransferIntentAsync(library,request,Guid.NewGuid(),owner,authorizationSession,db,mounted,maintenance,plugins,TimeProvider.System,default)).IsNull();
                await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(receiptCount+(executeFixture?4:3)+reviewReceipts+admissionReceipts);
                await Assert.That(await db.Set<ResourceIntakeQueueEntry>().CountAsync()).IsEqualTo(expectedQueue);await Assert.That(await db.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(recordedResource==Guid.Empty?0:1);await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(0);
                // Restarted fixture has the candidate/transfer feature gates disabled.
                // Permanent read quarantine must not fall back to legacy visibility.
                var restartedRead=await MediaRootReadScope.CaptureAsync(db,mounted,default);
                await Assert.That(restartedRead.AllowsFile("/test/landing/fixture.mp4")).IsFalse();
            }
            await Assert.That(File.Exists(restarted.ResolvePath("landing/fixture.mp4"))).IsEqualTo(executeFixture);
            if(executeFixture){await Assert.That((await File.ReadAllBytesAsync(restarted.ResolvePath("landing/fixture.mp4"))).SequenceEqual(compete||reviewTamper||admissionMode=="tamper"?rival:bytes)).IsTrue();await Assert.That(File.Exists(restarted.ResolvePath("landing/ol-landing-"+physicalAttempt.ToString("N")+".olpart"))).IsEqualTo(compete);await Assert.That(Code(await Api(againClient,$"media/manage/library/libraries/{library}/scan",new{}))).IsEqualTo(409);}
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
            Environment.SetEnvironmentVariable("OPENLIST_JELLYFIN",oldJellyfin);
            Environment.SetEnvironmentVariable("OpenList__Plugins__DataDirectory",oldData);
            Environment.SetEnvironmentVariable("OpenList__Plugins__PreinstalledDirectory",oldPackages);
            Directory.Delete(root,true);
        }
    }
    [Test]
    public Task Immutable_Review_Ledger_Guard_And_Corrupt_Receipt_Refuse_Admission()=>
        Exact_Owner_Verified_Stage_Durable_Authorization_No_Transfer_And_Changed_Evidence_Refused(true,false,false,"review_receipt_changed");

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
    public async Task Personal_State_And_Marks_Deny_Permanent_Claim_Without_Losing_Adjacent_Old_History()
    {
        // The regular association endpoint creates the initial MediaFile IDs.
        // No test-created fake consumer association is used.
        await using var factory=new TestWebAppFactory(false);
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var client=factory.CreateClient();await Login(client);
        await factory.SeedStorageAsync();
        const string heldPath="/test/personal-history/held.mp4",normalPath="/test/personal-history/normal.mp4";
        await factory.WriteFileAsync("personal-history/held.mp4",[1,2,3]);
        await factory.WriteFileAsync("personal-history/normal.mp4",[4,5,6]);
        long library,owner;
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            owner=await db.Users.Where(u=>u.Username=="admin").Select(u=>u.Id).SingleAsync();
            var lib=new MediaLibrary{Name="Personal history fixture",Path="/test/personal-history",Private=true,AutoScan=false};
            db.Add(lib);await db.SaveChangesAsync();library=lib.Id;
        }
        var association=$"media/manage/association/libraries/{library}/selection";
        var preview=await Api(client,association+"/preview",new{paths=new[]{heldPath,normalPath},filesOnly=true});
        await Assert.That(Code(preview)).IsEqualTo(200);
        await Assert.That(Code(await Api(client,association+"/confirm",new{previewId=preview.GetProperty("data").GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N"),paths=new[]{heldPath,normalPath}}))).IsEqualTo(200);
        long held,normal,heldItem,normalItem;
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var files=await db.MediaFiles.AsNoTracking().ToListAsync();
            await Assert.That(files.Count).IsEqualTo(2);
            var h=files.Single(f=>f.Path==heldPath);var n=files.Single(f=>f.Path==normalPath);
            held=h.Id;heldItem=h.ItemId;normal=n.Id;normalItem=n.ItemId;
        }
        async Task<JsonElement> Get(string path)
        {
            using var response=await client.GetAsync("/api/"+path);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(response.Headers.CacheControl?.NoStore==true).IsTrue();
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).Clone();
        }
        async Task<int> Report(long item,long? file,string token,long position)=>
            Code(await Api(client,"media/watch/report",new{item_id=item,file_id=file,token,position_seconds=position,duration_seconds=100}));
        async Task<int> Marks(long file,int revision,int time)=>
            Code(await Api(client,$"media/files/{file}/bookmarks",new{marks=new[]{time},intro=0,outro=0,version=revision}));
        await Assert.That(await Marks(held,0,12)).IsEqualTo(200);
        await Assert.That(await Marks(normal,0,15)).IsEqualTo(200);
        await Assert.That(await Report(heldItem,held,"fixture-held",10)).IsEqualTo(200);
        await Assert.That(await Report(heldItem,held,"fixture-held",20)).IsEqualTo(200);
        await Assert.That(await Report(normalItem,normal,"fixture-normal",5)).IsEqualTo(200);
        await Assert.That(await Report(normalItem,normal,"fixture-normal",10)).IsEqualTo(200);
        await Assert.That(Code(await Api(client,$"media/files/{held}/state",new{position_seconds=22}))).IsEqualTo(200);
        await Assert.That(Code(await Api(client,$"media/files/{normal}/state",new{position_seconds=16}))).IsEqualTo(200);
        // Remove only the created synthetic normal file to prove that the old Missing record does not require bytes.
        var missingPhysical=factory.ResolvePath("personal-history/normal.mp4");
        File.Delete(missingPhysical);await Assert.That(File.Exists(missingPhysical)).IsFalse();
        // Historical status change on actual API-created rows; never add another source.
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var files=await db.MediaFiles.Where(f=>f.Id==held||f.Id==normal).ToListAsync();
            foreach(var file in files)file.Availability=MediaAvailability.Missing;
            await db.SaveChangesAsync();
            var claim=new PluginLandingQuarantine.Claim(owner,library,Guid.NewGuid(),Guid.NewGuid(),heldPath,
                Convert.ToHexString(SHA256.HashData(new byte[]{1,2,3})));
            db.Add(PluginLandingQuarantine.Seal(claim,DateTimeOffset.UtcNow));await db.SaveChangesAsync();
        }
        var heldStates=await Get($"media/items/{heldItem}/file-states");
        await Assert.That(Code(heldStates)).IsEqualTo(200);
        await Assert.That(heldStates.GetProperty("data").EnumerateArray().Any(x=>x.GetProperty("file_id").GetInt64()==held)).IsFalse();
        var normalStates=await Get($"media/items/{normalItem}/file-states");
        await Assert.That(normalStates.GetProperty("data").EnumerateArray().Single(x=>x.GetProperty("file_id").GetInt64()==normal).GetProperty("position_seconds").GetInt64()).IsEqualTo(16L);
        await Assert.That(Code(await Get($"media/files/{held}/bookmarks"))).IsEqualTo(404);
        await Assert.That(Code(await Get($"media/files/{normal}/bookmarks"))).IsEqualTo(200);
        await Assert.That(await Marks(held,1,44)).IsEqualTo(404);
        await Assert.That(await Marks(normal,1,17)).IsEqualTo(200);
        await Assert.That(Code(await Api(client,$"media/files/{held}/state",new{position_seconds=55}))).IsEqualTo(404);
        await Assert.That(Code(await Api(client,$"media/files/{normal}/state",new{position_seconds=18}))).IsEqualTo(200);
        var missing=await Get($"media/items/{heldItem}/missing");
        await Assert.That(Code(missing)).IsEqualTo(200);
        await Assert.That(missing.GetProperty("data").EnumerateArray().Any(x=>x.GetProperty("name").GetString()=="held.mp4")).IsFalse();
        var adjacent=await Get($"media/items/{normalItem}/missing");
        await Assert.That(adjacent.GetProperty("data").EnumerateArray().Any(x=>x.GetProperty("name").GetString()=="normal.mp4")).IsTrue();
        await Assert.That(await Report(heldItem,held,"fixture-held",30)).IsEqualTo(404);
        await Assert.That(await Report(heldItem,null,"fixture-held",30)).IsEqualTo(404);
        await Assert.That(await Report(heldItem,held,"fixture-new-held",40)).IsEqualTo(404);
        await Assert.That(await Report(normalItem,normal,"fixture-normal",15)).IsEqualTo(200);
        var history=await Get("media/watch/history?days=0");
        await Assert.That(history.GetProperty("data").EnumerateArray().Sum(x=>x.GetProperty("watched_seconds").GetInt64())).IsEqualTo(10L);
        var clear=await Api(client,$"media/items/{heldItem}/progress/clear",new{});
        await Assert.That(Code(clear)).IsEqualTo(heldItem==normalItem?200:404);
        if(heldItem!=normalItem)await Assert.That(Code(await Api(client,$"media/items/{normalItem}/progress/clear",new{}))).IsEqualTo(200);
        var stats=await Get("media/watch/stats?days=0");
        await Assert.That(stats.GetProperty("data").GetProperty("total_seconds").GetInt64()).IsEqualTo(10L);
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That((await db.Set<PlaybackMarks>().AsNoTracking().SingleAsync(x=>x.FileId==held)).Version).IsEqualTo(1);
            await Assert.That((await db.UserMediaFileStates.AsNoTracking().SingleAsync(x=>x.FileId==held)).PositionSeconds).IsEqualTo(22L);
            await Assert.That((await db.MediaWatchSessions.AsNoTracking().SingleAsync(x=>x.Token=="fixture-held")).LastPositionSeconds).IsEqualTo(20L);
            await Assert.That(await db.MediaWatchSessions.CountAsync()).IsEqualTo(2);
            // Deliberately damage only this synthetic ledger marker. The exact
            // deterministic request key remains and must still deny the old source.
            var ledger=await db.Set<ResourceGraphReceipt>().SingleAsync(x=>x.RequestId==PluginLandingQuarantine.Key(heldPath));
            ledger.Fingerprint="synthetic-corrupt-marker";bool blocked=false;
            try{await db.SaveChangesAsync();}catch(InvalidOperationException ex)when(ex.Message.Contains("resource graph audit history is append-only",StringComparison.Ordinal)){blocked=true;}
            await Assert.That(blocked).IsTrue();db.ChangeTracker.Clear();
            await Assert.That(db.Database.IsSqlite()).IsTrue();
            await Assert.That(await db.Set<ResourceGraphReceipt>().Where(x=>x.RequestId==PluginLandingQuarantine.Key(heldPath)).ExecuteUpdateAsync(u=>u.SetProperty(x=>x.Fingerprint,"synthetic-corrupt-marker"))).IsEqualTo(1);
        }
        await Assert.That(Code(await Get($"media/files/{held}/bookmarks"))).IsEqualTo(404);
        await Assert.That(Code(await Api(client,$"media/files/{held}/state",new{position_seconds=99}))).IsEqualTo(404);
        await Assert.That(Code(await Get($"media/files/{normal}/bookmarks"))).IsEqualTo(200);
    }

    [Test]
    public async Task Personal_Item_Aggregates_Project_Current_Claim_Scope_Without_Rewriting_History()
    {
        await using var factory=new TestWebAppFactory(false);
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var client=factory.CreateClient();await Login(client);await factory.SeedStorageAsync();
        var names=new[]{"mixed/held.mp4","mixed/normal.mp4","isolated/only.mp4","adjacent/other.mp4","missing/old.mp4"};
        foreach(var name in names)await factory.WriteFileAsync("personal-aggregate/"+name,[1,2,3]);
        var paths=names.Select(name=>"/test/personal-aggregate/"+name).ToArray();
        long library,owner;
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            owner=await db.Users.Where(u=>u.Username=="admin").Select(u=>u.Id).SingleAsync();
            var lib=new MediaLibrary{Name="Personal aggregate fixture",Path="/test/personal-aggregate",Private=true,AutoScan=false};
            db.Add(lib);await db.SaveChangesAsync();library=lib.Id;
        }
        var association=$"media/manage/association/libraries/{library}/selection";
        var preview=await Api(client,association+"/preview",new{paths,filesOnly=true});
        await Assert.That(Code(preview)).IsEqualTo(200);
        await Assert.That(Code(await Api(client,association+"/confirm",new{previewId=preview.GetProperty("data").GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N"),paths}))).IsEqualTo(200);
        Dictionary<string,(long File,long Item)> entries;
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            entries=(await db.MediaFiles.AsNoTracking().ToListAsync()).ToDictionary(f=>f.Path,f=>(f.Id,f.ItemId));
        }
        var held=entries[paths[0]];var normal=entries[paths[1]];var hidden=entries[paths[2]];var next=entries[paths[3]];var missing=entries[paths[4]];
        await Assert.That(held.Item).IsEqualTo(normal.Item);
        await Assert.That(new[]{held.Item,hidden.Item,next.Item,missing.Item}.Distinct().Count()).IsEqualTo(4);
        async Task<JsonElement> Get(string path){using var reply=await client.GetAsync("/api/"+path);await Assert.That(reply.StatusCode).IsEqualTo(HttpStatusCode.OK);return (await reply.Content.ReadFromJsonAsync<JsonElement>()).Clone();}
        async Task Write(string path,object body,int code=200)=>await Assert.That(Code(await Api(client,path,body))).IsEqualTo(code);
        async Task Report(long item,long? file,string token,long position)=>await Write("media/watch/report",new{item_id=item,file_id=file,token,position_seconds=position,duration_seconds=100});
        static long[] Ids(JsonElement array,string key="id")=>array.EnumerateArray().Select(x=>x.GetProperty(key).GetInt64()).ToArray();
        foreach(var item in new[]{held.Item,hidden.Item,next.Item,missing.Item})await Write($"media/items/{item}/state",new{favorite=true,watch_later=true,flagged=true});
        await Write($"media/items/{held.Item}/state",new{watched=true});
        await Report(normal.Item,normal.File,"normal",2);await Report(normal.Item,normal.File,"normal",7);
        await Write($"media/files/{normal.File}/state",new{position_seconds=17,watched=false});
        await Task.Delay(20);
        await Report(next.Item,next.File,"adjacent",2);await Report(next.Item,next.File,"adjacent",9);
        await Write($"media/files/{next.File}/state",new{position_seconds=19});
        await Report(next.Item,null,"adjacent-fileless",0);await Report(next.Item,null,"adjacent-fileless",4);
        await Write($"media/items/{next.Item}/state",new{progress_seconds=19});
        await Task.Delay(20);
        await Report(held.Item,held.File,"held",20);await Report(held.Item,held.File,"held",55);
        await Write($"media/files/{held.File}/state",new{position_seconds=55,watched=true});
        await Report(held.Item,null,"mixed-fileless",20);await Report(held.Item,null,"mixed-fileless",80);
        await Write($"media/items/{held.Item}/state",new{progress_seconds=80});
        await Report(hidden.Item,hidden.File,"hidden",10);await Report(hidden.Item,hidden.File,"hidden",45);
        await Write($"media/items/{hidden.Item}/state",new{watched=true});
        await Write($"media/files/{missing.File}/state",new{position_seconds=11});
        await Write($"media/items/{missing.Item}/state",new{progress_seconds=11});
        await Task.Delay(20);await Write($"media/items/{hidden.Item}/state",new{favorite=true});
        // Keep actual API-created source identity; assign distinct synthetic probe metadata to the existing rows.
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var source=await db.MediaFiles.Where(f=>paths.Contains(f.Path)).ToListAsync();
            foreach(var file in source)file.DurationSeconds=10*(Array.IndexOf(paths,file.Path)+1);
            var newest=await db.MediaItems.SingleAsync(i=>i.Id==hidden.Item);newest.CreatedAt=DateTimeOffset.UtcNow.AddMinutes(1);
            await db.SaveChangesAsync();
        }
        var baseline=(await Get($"media/stats?library_id={library}")).GetProperty("data");
        await Assert.That(baseline.GetProperty("item_count").GetInt32()).IsEqualTo(4);
        await Assert.That(baseline.GetProperty("file_count").GetInt32()).IsEqualTo(5);
        await Assert.That(baseline.GetProperty("total_bytes").GetInt64()).IsEqualTo(15L);
        await Assert.That(baseline.GetProperty("total_duration_seconds").GetInt64()).IsEqualTo(150L);
        await Assert.That(baseline.GetProperty("watched_count").GetInt32()).IsEqualTo(2);
        await Assert.That(baseline.GetProperty("favorite_count").GetInt32()).IsEqualTo(4);
        var baselineHome=(await Get("media/home?limit=1")).GetProperty("data");
        await Assert.That(Ids(baselineHome.GetProperty("recently_added")).SequenceEqual(new[]{hidden.Item})).IsTrue();
        await Assert.That(Ids(baselineHome.GetProperty("recently_favorited")).SequenceEqual(new[]{hidden.Item})).IsTrue();
        var physical=factory.ResolvePath("personal-aggregate/"+names[4]);File.Delete(physical);
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var f=await db.MediaFiles.SingleAsync(x=>x.Id==missing.File);f.Availability=MediaAvailability.Missing;
            foreach(var path in new[]{paths[0],paths[2]})db.Add(PluginLandingQuarantine.Seal(new PluginLandingQuarantine.Claim(owner,library,Guid.NewGuid(),Guid.NewGuid(),path,Convert.ToHexString(SHA256.HashData(new byte[]{1,2,3}))),DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        }
        for(int i=0;i<2;i++)
        {
            await Assert.That(Code(await Get($"media/items/{hidden.Item}/state"))).IsEqualTo(404);
            await Assert.That(Code(await Get($"media/items/{hidden.Item}"))).IsEqualTo(404);
            await Assert.That(Code(await Get($"media/items/{held.Item}"))).IsEqualTo(200);
            var mixed=(await Get($"media/items/{held.Item}/state")).GetProperty("data");
            await Assert.That(mixed.GetProperty("progress_seconds").GetInt64()).IsEqualTo(17L);
            await Assert.That(mixed.GetProperty("play_count").GetInt32()).IsEqualTo(1);
            await Assert.That(mixed.GetProperty("play_seconds").GetInt64()).IsEqualTo(5L);
            await Assert.That(mixed.GetProperty("favorite").GetBoolean()).IsTrue();
            await Assert.That((await Get($"media/items/{missing.Item}/state")).GetProperty("data").GetProperty("progress_seconds").GetInt64()).IsEqualTo(11L);
            var batch=(await Api(client,"media/items/states",new{item_ids=new[]{hidden.Item,held.Item,missing.Item,next.Item}})).GetProperty("data");
            await Assert.That(Ids(batch,"item_id").SequenceEqual(new[]{held.Item,missing.Item,next.Item})).IsTrue();
            foreach(var list in new[]{"favorites","watch-later","flagged","unseen"})
            {
                var dto=(await Get($"media/{list}?page=1&per_page=2")).GetProperty("data");
                var tail=(await Get($"media/{list}?page=2&per_page=2")).GetProperty("data");
                await Assert.That(dto.GetProperty("total").GetInt32()).IsEqualTo(3);
                await Assert.That(Ids(dto.GetProperty("content")).Concat(Ids(tail.GetProperty("content"))).Order().SequenceEqual(new[]{held.Item,next.Item,missing.Item}.Order())).IsTrue();
            }
            foreach(var route in new[]{"media/stats",$"media/stats?library_id={library}"})
            {
                var totals=(await Get(route)).GetProperty("data");
                await Assert.That(totals.GetProperty("item_count").GetInt32()).IsEqualTo(3);
                await Assert.That(totals.GetProperty("file_count").GetInt32()).IsEqualTo(3);
                await Assert.That(totals.GetProperty("total_bytes").GetInt64()).IsEqualTo(9L);
                await Assert.That(totals.GetProperty("total_duration_seconds").GetInt64()).IsEqualTo(110L);
                await Assert.That(totals.GetProperty("watched_count").GetInt32()).IsEqualTo(0);
                await Assert.That(totals.GetProperty("favorite_count").GetInt32()).IsEqualTo(3);
            }
            var home=(await Get("media/home?limit=10")).GetProperty("data");
            await Assert.That(Ids(home.GetProperty("recently_added")).Order().SequenceEqual(new[]{held.Item,next.Item,missing.Item}.Order())).IsTrue();
            await Assert.That(Ids(home.GetProperty("recently_favorited")).Order().SequenceEqual(new[]{held.Item,next.Item,missing.Item}.Order())).IsTrue();
            await Assert.That(Ids(home.GetProperty("continue_watching")).SequenceEqual(new[]{next.Item,held.Item})).IsTrue();
            var limited=(await Get("media/home?limit=1")).GetProperty("data");
            await Assert.That(Ids(limited.GetProperty("continue_watching")).SequenceEqual(new[]{next.Item})).IsTrue();
            await Assert.That(Ids(limited.GetProperty("recently_added")).Length).IsEqualTo(1);
            await Assert.That(Ids(limited.GetProperty("recently_favorited")).Length).IsEqualTo(1);
            await Assert.That(!Ids(limited.GetProperty("recently_added")).Contains(hidden.Item)&&!Ids(limited.GetProperty("recently_favorited")).Contains(hidden.Item)).IsTrue();            var progress=(await Get("media/in-progress?page=1&per_page=2")).GetProperty("data");
            await Assert.That(progress.GetProperty("total").GetInt32()).IsEqualTo(2);
            await Assert.That(Ids(progress.GetProperty("content")).SequenceEqual(new[]{next.Item,held.Item})).IsTrue();
            var history=(await Get("media/watch/history?days=0")).GetProperty("data");
            await Assert.That(Ids(history,"item_id").Order().SequenceEqual(new[]{held.Item,next.Item}.Order())).IsTrue();
            await Assert.That(history.EnumerateArray().Single(x=>x.GetProperty("item_id").GetInt64()==held.Item).GetProperty("play_count").GetInt32()).IsEqualTo(1);
            await Assert.That((await Get("media/watch/stats?days=0")).GetProperty("data").GetProperty("total_seconds").GetInt64()).IsEqualTo(16L);
            var taste=(await Get("media/taste?days=0")).GetProperty("data");
            await Assert.That(taste.GetProperty("favoriteCount").GetInt32()).IsEqualTo(3);
            await Assert.That(taste.GetProperty("totalWatchSeconds").GetInt64()).IsEqualTo(27L);
        }
        await Write("media/watch/report",new{item_id=held.Item,token="mixed-fileless",position_seconds=99},404);
        await Write("media/watch/report",new{item_id=held.Item,token="mixed-new-fileless",position_seconds=99},404);
        await Write($"media/items/{hidden.Item}/state",new{favorite=false},404);
        await Write($"media/items/{held.Item}/state",new{progress_seconds=99},409);
        await Write($"media/items/{held.Item}/state",new{watch_later=false});
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var rows=await db.UserMediaStates.AsNoTracking().Where(s=>s.UserId==owner).ToListAsync();
            await Assert.That(rows.Single(s=>s.ItemId==hidden.Item).Favorite).IsTrue();
            await Assert.That(rows.Single(s=>s.ItemId==held.Item).ProgressSeconds).IsEqualTo(80L);
            await Assert.That(rows.Single(s=>s.ItemId==held.Item).WatchLater).IsFalse();
            await Assert.That(await db.MediaWatchSessions.CountAsync()).IsEqualTo(6);
            await Assert.That((await db.UserMediaFileStates.AsNoTracking().SingleAsync(x=>x.FileId==held.File)).PositionSeconds).IsEqualTo(55L);
        }
    }
    [Test]
    public async Task Personal_Resources_Reject_Stale_File_Link_To_Isolated_ResourceId()
    {
        if(!OperatingSystem.IsWindows())return;
        await using var factory=new TestWebAppFactory(false,s=>s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true))));
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var client=factory.CreateClient();await Login(client);
        await factory.SeedStorageAsync();
        const string filePath="/test/resource-history/one.mp4";
        await factory.WriteFileAsync("resource-history/one.mp4",[1,2,3]);
        long library;
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var lib=new MediaLibrary{Name="Resource history fixture",Path="/test/resource-history",Private=true,AutoScan=false};
            db.Add(lib);await db.SaveChangesAsync();library=lib.Id;
        }
        var association=$"media/manage/association/libraries/{library}/selection";
        var preview=await Api(client,association+"/preview",new{paths=new[]{filePath},filesOnly=true});
        await Assert.That(Code(preview)).IsEqualTo(200);
        await Assert.That(Code(await Api(client,association+"/confirm",new{previewId=preview.GetProperty("data").GetProperty("previewId").GetString(),requestId=Guid.NewGuid().ToString("N"),paths=new[]{filePath}}))).IsEqualTo(200);
        long file,item;
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var record=await db.MediaFiles.AsNoTracking().SingleAsync();file=record.Id;item=record.ItemId;
        }
        // A full real scan establishes the Available source coverage required by graph admission.
        await Assert.That(Code(await Api(client,$"media/manage/library/libraries/{library}/scan",new{}))).IsEqualTo(200);
        MediaScanLog? scan=null;
        for(var i=0;i<200;i++){using var verify=factory.Services.CreateScope();scan=await verify.ServiceProvider.GetRequiredService<OpenListDbContext>().MediaScanLogs.AsNoTracking().Where(x=>x.LibraryId==library&&x.FinishedAt!=null).OrderByDescending(x=>x.Id).FirstOrDefaultAsync();if(scan!=null)break;await Task.Delay(100);}
        await Assert.That(scan?.Coverage).IsEqualTo("complete");
        var graph=$"media/manage/works/{item}/resource-graph";
        var plan=await Api(client,graph+"/association/preview",new{fileId=file});
        await Assert.That(Code(plan)).IsEqualTo(200);
        var confirmed=await Api(client,graph+"/association/confirm",new{previewId=plan.GetProperty("data").GetProperty("previewId").GetGuid(),requestId=Guid.NewGuid()});
        await Assert.That(Code(confirmed)).IsEqualTo(200);
        var status=await client.GetFromJsonAsync<JsonElement>("/api/"+graph);
        await Assert.That(status.GetProperty("data").GetProperty("readerGrantsEnabled").GetBoolean()).IsFalse();
        await Assert.That(Code(await Api(client,$"media/files/{file}/bookmarks",new{marks=new[]{1},intro=0,outro=0,version=0}))).IsEqualTo(200);
        await Assert.That(Code(await Api(client,$"media/files/{file}/state",new{position_seconds=8}))).IsEqualTo(200);
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var mount=scope.ServiceProvider.GetRequiredService<OpenList.Infrastructure.Services.MountService>();
            var link=await db.Set<MediaFileResourceLink>().SingleAsync();
            var resource=await db.Set<ResourceCatalogEntry>().SingleAsync(x=>x.Id==link.ResourceId);
            // Simulate inconsistent historical projection of a previously real linked
            // resource. No fake MediaFile/ownership/association is created.
            resource.CurrentPath="/test/resource-history/isolated-other.mp4";resource.Availability="isolated_candidate";
            await db.SaveChangesAsync();
            await Assert.That(await PluginLandingQuarantine.AllowsReadPathAsync(db,mount,filePath,default)).IsTrue();
            await Assert.That((await PluginLandingQuarantine.FilterMediaFileIdsAsync(db,[file],default)).Contains(file)).IsFalse();
        }
        var marks=await client.GetFromJsonAsync<JsonElement>($"/api/media/files/{file}/bookmarks");
        await Assert.That(Code(marks)).IsEqualTo(404);
        await Assert.That(Code(await Api(client,$"media/files/{file}/state",new{position_seconds=99}))).IsEqualTo(404);
        await Assert.That(Code(await Api(client,"media/watch/report",new{item_id=item,token="isolated-item-only",position_seconds=1}))).IsEqualTo(404);
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That((await db.UserMediaFileStates.AsNoTracking().SingleAsync(x=>x.FileId==file)).PositionSeconds).IsEqualTo(8L);
            await Assert.That((await db.Set<PlaybackMarks>().AsNoTracking().SingleAsync(x=>x.FileId==file)).Version).IsEqualTo(1);
        }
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
            var read=await MediaRootReadScope.CaptureAsync(db,mount,default);
            await Assert.That(read.AllowsFile(heldPath)).IsFalse();
            await Assert.That(read.AllowsFile("/TEST/QUARANTINE/HELD.MP4")).IsFalse();
            await Assert.That(read.AllowsOwnedFile(id,normalPath)).IsTrue();
            await Assert.That((await MediaRootReadScope.CaptureAsync(db,null,default)).AllowsFile(normalPath)).IsFalse();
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
            fileId=normal.Id;itemId=normal.ItemId;
            // Normal file was admitted by the ordinary explicit API above, after the
            // sibling quarantine already existed; no synthetic legacy association is added.
            using(var normalRead=await admin.GetAsync($"/api/media/items/{itemId}/stream?file={Uri.EscapeDataString(normalPath)}"))
            {
                await Assert.That(normalRead.StatusCode).IsEqualTo(HttpStatusCode.OK);
                await Assert.That((await normalRead.Content.ReadAsByteArrayAsync()).SequenceEqual(new byte[]{4,5,6})).IsTrue();
            }
            normal.Availability=MediaAvailability.Missing;await db.SaveChangesAsync();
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
        // Existing historical-row denial fixture above is unchanged. Test actual old
        // consumer paths, not a new association or a playback permission.
        var ordinaryFiles=await admin.GetFromJsonAsync<JsonElement>($"/api/media/items/{itemId}/files");
        await Assert.That(Code(ordinaryFiles)).IsEqualTo(200);
        await Assert.That(ordinaryFiles.GetProperty("data").EnumerateArray().Any(f=>f.GetProperty("id").GetInt64()==heldId)).IsFalse();
        var heldStream=$"/api/media/items/{itemId}/stream?file={Uri.EscapeDataString(heldPath)}";
        using(var heldGet=await admin.GetAsync(heldStream))await Assert.That(heldGet.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using(var req=new HttpRequestMessage(HttpMethod.Head,heldStream))using(var heldHead=await admin.SendAsync(req))await Assert.That(heldHead.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        using(var resolve=await admin.PostAsJsonAsync("/api/media/playback/resolve",new{itemId,fileId=heldId}))
            await Assert.That(resolve.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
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
            var readAlias=await MediaRootReadScope.CaptureAsync(db,mount,default);
            await Assert.That(readAlias.AllowsFile(aliasPath)).IsFalse();
            await Assert.That(readAlias.AllowsOwnedFile(id,normalPath)).IsTrue();
            var permitted=await PluginLandingQuarantine.AllowedPathsAsync(db,mount,new[]{aliasPath,normalPath},default);
            await Assert.That(permitted!.SetEquals(new[]{normalPath})).IsTrue();
            var alias=new MediaFile{ItemId=itemId,Path=aliasPath,Size=3,Availability=MediaAvailability.Available};
            db.MediaFiles.Add(alias);await db.SaveChangesAsync();aliasId=alias.Id;aliasRevision=alias.Revision;
        }
        using(var aliasRead=await admin.GetAsync($"/api/media/items/{itemId}/stream?file={Uri.EscapeDataString(aliasPath)}"))
            await Assert.That(aliasRead.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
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
        // Corrupt an already-existing claim marker strictly in temporary SQLite to
        // verify exact-key rejection independent of marker parsing. No extra MediaFile
        // association is created. The normal claim mutation path remains append-only.
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var mount=scope.ServiceProvider.GetRequiredService<OpenList.Infrastructure.Services.MountService>();
            var key=PluginLandingQuarantine.Key(heldPath);
            var ledger=await db.Set<ResourceGraphReceipt>().SingleAsync(r=>r.RequestId==key);
            ledger.Fingerprint=new string('C',64);bool markerMutationBlocked=false;
            try{await db.SaveChangesAsync();}catch(InvalidOperationException ex)when(ex.Message.Contains("resource graph audit history is append-only",StringComparison.Ordinal)){markerMutationBlocked=true;}
            await Assert.That(markerMutationBlocked).IsTrue();db.ChangeTracker.Clear();
            await Assert.That(db.Database.IsSqlite()).IsTrue();
            await Assert.That(await db.Set<ResourceGraphReceipt>().Where(r=>r.RequestId==key).ExecuteUpdateAsync(u=>u.SetProperty(r=>r.Fingerprint,new string('C',64)))).IsEqualTo(1);
            await Assert.That((await PluginLandingQuarantine.CaptureReadPathsAsync(db,default))!.Length).IsEqualTo(0);
            var exact=await PluginLandingQuarantine.AllowedReadPathsAsync(db,mount,new[]{heldPath,normalPath,"/TEST/QUARANTINE/HELD.MP4"},default);
            await Assert.That(exact!.SetEquals(new[]{normalPath})).IsTrue();
        }
        var corruptedFiles=await admin.GetFromJsonAsync<JsonElement>($"/api/media/items/{itemId}/files");
        await Assert.That(Code(corruptedFiles)).IsEqualTo(200);
        await Assert.That(corruptedFiles.GetProperty("data").EnumerateArray().Any(f=>f.GetProperty("id").GetInt64()==heldId)).IsFalse();
        using(var heldAfterMarkerDamage=await admin.GetAsync(heldStream))
            await Assert.That(heldAfterMarkerDamage.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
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