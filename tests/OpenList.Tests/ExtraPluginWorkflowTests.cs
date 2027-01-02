using System.Text;
using System.Text.Json;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Hosting;
using OpenList.Plugin.Subtitle;
using OpenList.Plugin.Download;
using OpenList.Plugin.Preview;
using OpenList.Plugin.Notification;
using OpenList.Plugin.Event;
using OpenList.Plugin.Sample.OfflineCapabilities;

namespace OpenList.Tests;

public class ExtraPluginWorkflowTests
{
    private sealed class Fixture : IDisposable
    {
        public string Root {get;} = Path.Combine(Path.GetTempPath(),"OpenListExtra-"+Guid.NewGuid().ToString("N"));
        public PluginHostOptions Options {get;}
        public Fixture(bool preinstalled=true, PluginWorkflowMaintenanceGate? workflow=null)
        {
            Options = new() {DataDirectory=Path.Combine(Root,"data"),PreinstalledDirectory=Path.Combine(Root,"preinstalled"),PrototypeWorkflowMaintenance=workflow};
            if(!preinstalled) return;
            var path=Path.Combine(Options.PreinstalledDirectory,"samples","offline");
            Directory.CreateDirectory(path);
            var assembly=typeof(OfflineCapabilitiesPlugin).Assembly.Location;
            File.Copy(assembly,Path.Combine(path,Path.GetFileName(assembly)));
            var manifest = new {id="sample.offline-capabilities", version="1.0.0", displayName=new Dictionary<string,string>{{"en-US","Offline fixture"}},
                sdkRange=">=1.1.0 <2.0.0", targetFramework="net10.0", runtimeIds=new[]{"any"},
                entryAssembly=Path.GetFileName(assembly), entryType=typeof(OfflineCapabilitiesPlugin).FullName,
                capabilities=new[]{"subtitle","download","preview","notification","event"}.Select(t=>new {type=t,providerId="offline",contractVersion="1.0",configSchemaVersion=1}),settings=Array.Empty<object>()};
            File.WriteAllText(Path.Combine(path,"plugin.json"),JsonSerializer.Serialize(manifest));
        }
        public async Task<PluginHost> Load()
        {
            var host=new PluginHost(Options,new PluginStateStore(Options),new PluginSettingsStore(Options));
            await host.LoadAsync();
            return host;
        }
        public void Dispose(){ try { if(Directory.Exists(Root)) Directory.Delete(Root,true); } catch(IOException) { } catch(UnauthorizedAccessException) { } }
    }

    private static async Task Denied(Func<Task> f)
    {
        bool denied=false;
        try {await f();} catch(PluginException){denied=true;}
        await Assert.That(denied).IsTrue();
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now {get;set;}=DateTimeOffset.Parse("2027-01-01T00:00:00Z");
        public override DateTimeOffset GetUtcNow()=>Now;
    }

    [Test]
    public async Task Actual_Assembly_Registers_All_Contracts_And_Filters_Subtitles()
    {
        using var f=new Fixture(); await using var host=await f.Load();
        await Assert.That(host.Find("sample.offline-capabilities")!.Status).IsEqualTo(PluginRuntimeStatus.Loaded);
        await Assert.That(host.Find("sample.offline-capabilities")!.Capabilities.All(c=>c.Implemented)).IsTrue();
        await Assert.That(host.TryGetSubtitleProvider("offline",out var p)).IsTrue();
        await Assert.That(host.TryGetDownloadProvider("offline",out _)).IsTrue();
        await Assert.That(host.TryGetPreviewProvider("offline",out _)).IsTrue();
        await Assert.That(host.TryGetNotificationProvider("offline",out _)).IsTrue();
        await Assert.That(host.TryGetEventProvider("offline",out _)).IsTrue();
        var r=new SubtitleSearchRequest("work","episode-1","Synthetic title","en",1,1);
        var candidates=await p.SearchAsync("default",r);
        await Assert.That(candidates.Candidates.Count).IsEqualTo(1);
        var result=await p.DownloadAsync("default",new(r,candidates.Candidates.Single(),1024));
        await Assert.That(Encoding.UTF8.GetString(result.Content.Span).Contains("Synthetic subtitle")).IsTrue();
        await Denied(()=>p.DownloadAsync("default",new(r,candidates.Candidates.Single() with {Episode=2},1024)));
    }

    [Test]
    public async Task Preview_Requires_Authorization_Readonly_Stream_And_Fallback()
    {
        using var f=new Fixture(); await using var host=await f.Load();
        host.TryGetPreviewProvider("offline",out var p);
        var opens=0; var checks=0; var data=Encoding.UTF8.GetBytes("Synthetic preview");
        AuthorizedPreviewSource source=new("txt",data.Length,_=>ValueTask.FromResult(++checks<4),_=>{opens++;return Task.FromResult<Stream>(new MemoryStream(data));});
        var result=await p.CreatePreviewAsync("default",source,1000);
        await Assert.That(result.Outcome).IsEqualTo(PreviewOutcome.Rendered);
        await Assert.That(opens).IsEqualTo(1);
        var missing=await p.CreatePreviewAsync("default",source with {Extension="zip",CheckAccess=_=>ValueTask.FromResult(true)},1000);
        await Assert.That(missing.Outcome).IsEqualTo(PreviewOutcome.Unsupported);
        await Assert.That(opens).IsEqualTo(1);
        checks=1;
        await Denied(()=>p.CreatePreviewAsync("default",source,1000));
        await Assert.That(opens).IsEqualTo(2);
        await Denied(()=>p.CreatePreviewAsync("default",source with {CheckAccess=_=>ValueTask.FromResult(true)},2));
    }

    [Test]
    public async Task Download_Receipt_Replays_And_Lost_Submit_Is_Reconciled_Without_Resubmission()
    {
        using var f=new Fixture(); await using var host=await f.Load();
        var runtime=new PluginWorkflowRuntime(host);
        var request=new DownloadSubmitRequest("operation","synthetic:lost","stage-grant");
        var first=await runtime.SubmitDownloadAsync("offline","default",request);
        await Assert.That(first.State).IsEqualTo(PluginOperationState.Unknown);
        var recovered=await runtime.RecoverDownloadAsync("offline","default",request);
        await Assert.That(recovered.State).IsEqualTo(DownloadState.Completed);
        var replay=await new PluginWorkflowRuntime(host).SubmitDownloadAsync("offline","default",request);
        await Assert.That(replay.State).IsEqualTo(PluginOperationState.Completed);
        await Assert.That(replay.Attempts).IsEqualTo(1);
        await runtime.VerifyDownloadArtifactAsync("offline","default",request,recovered.Artifacts!.Single());
        await using var stream=await runtime.OpenDownloadArtifactAsync("offline","default",request,recovered.Artifacts!.Single(),1,2);
        using var output=new MemoryStream(); await stream.CopyToAsync(output);
        await Assert.That(Convert.ToHexString(output.ToArray())).IsEqualTo("0203");
        await Assert.That(host.DispatchActivity.HeldResources).IsEqualTo(1L);
        await Assert.That(await host.TryBeginDispatchDrainAsync(TimeSpan.Zero)).IsNull();
        await stream.DisposeAsync();
        await Assert.That(host.DispatchActivity.HeldResources).IsEqualTo(0L);
        await Denied(()=>runtime.SubmitDownloadAsync("offline","default",request with {Source="synthetic:other"}));
        var cancelled=await runtime.CancelDownloadAsync("offline","default",request,"cancel-1");
        await Assert.That(cancelled.State).IsEqualTo(PluginOperationState.Completed);
        await Denied(()=>runtime.CancelDownloadAsync("offline","default",request,"cancel-2"));
        var invalid=new DownloadSubmitRequest("invalid","synthetic:invalid","stage-grant");
        await runtime.SubmitDownloadAsync("offline","default",invalid);
        await Denied(()=>runtime.RecoverDownloadAsync("offline","default",invalid));
        string journal=string.Join("",Directory.EnumerateFiles(Path.Combine(f.Options.DataDirectory,"workflow-journal"),"*.json",SearchOption.AllDirectories).Select(File.ReadAllText));
        await Assert.That(journal.Contains("synthetic:lost")).IsFalse();
    }

    [Test]
    public async Task Notifications_Retry_Just_Confirmed_Failure_And_Replay_Persisted_Receipt()
    {
        using var f=new Fixture(); var clock=new Clock();
        var r=new NotificationRequest("retry",NotificationTopic.ScanCompleted,1);
        var unknown=new NotificationRequest("unknown",NotificationTopic.TaskFailed,2);
        await using(var host=await f.Load())
        {
            var runtime=new PluginWorkflowRuntime(host,clock);
            var initial=await runtime.DeliverNotificationAsync("offline","default",r);
            await Assert.That(initial.State).IsEqualTo(PluginOperationState.RetryLater);
            var early=await runtime.DeliverNotificationAsync("offline","default",r);
            await Assert.That(early.Attempts).IsEqualTo(1);
            clock.Now+=TimeSpan.FromSeconds(3);
            var done=await runtime.DeliverNotificationAsync("offline","default",r);
            await Assert.That(done.State).IsEqualTo(PluginOperationState.Completed);
            await Assert.That(done.Attempts).IsEqualTo(2);
            var u=await runtime.DeliverNotificationAsync("offline","default",unknown);
            await Assert.That(u.State).IsEqualTo(PluginOperationState.Unknown);
        }
        await using var fresh=await f.Load();
        var next=new PluginWorkflowRuntime(fresh,clock);
        await Assert.That((await next.DeliverNotificationAsync("offline","default",r)).Attempts).IsEqualTo(2);
        await Assert.That((await next.DeliverNotificationAsync("offline","default",unknown)).Attempts).IsEqualTo(1);
        await Denied(()=>next.DeliverNotificationAsync("offline","default",r with {Count=2}));
    }

    [Test]
    public async Task Explicit_Resource_Proposal_Once_Binds_Lifecycle_Intent_And_Subject_Without_Retry()
    {
        using var f=new Fixture();var clock=new Clock();await using var host=await f.Load();
        var runtime=new PluginWorkflowRuntime(host,clock);
        PluginEvent Event(string id)=>new(id,PluginEventType.ResourceDiscovered,1,clock.Now,"resource-1","work-1",1,id,null);
        var evt=runtime.RecordEvent(Event("actual-review-1"));
        var binding=runtime.CaptureResourceEventProposalBinding("offline","default");
        var intent=new string('A',64);var checks=0;
        Task<bool> Auth(CancellationToken _){checks++;return Task.FromResult(true);}
        var first=await runtime.DeliverResourceEventProposalOnceAsync(evt.EventId,binding,intent,Auth);
        await Assert.That(first.State).IsEqualTo(PluginOperationState.Completed);await Assert.That(first.Attempts).IsEqualTo(1);
        await Assert.That(first.Receipt!.Actions.Single().SubjectId).IsEqualTo(evt.ResourceId);
        var afterChecks=checks;await Assert.That(afterChecks>=4).IsTrue();
        var repeated=await new PluginWorkflowRuntime(host,clock).DeliverResourceEventProposalOnceAsync(evt.EventId,binding,intent,Auth);
        await Assert.That(repeated.State).IsEqualTo(PluginOperationState.Completed);await Assert.That(repeated.Attempts).IsEqualTo(1);
        await Assert.That(checks).IsEqualTo(afterChecks);
        await Assert.That(runtime.ReadResourceEventProposalOnce(evt.EventId,binding,intent).Receipt!.Actions.Single()).IsEqualTo(first.Receipt.Actions.Single());
        await Denied(()=>runtime.DeliverEventAsync("offline","default",evt.EventId));
        await Denied(()=>runtime.DeliverResourceEventProposalOnceAsync(evt.EventId,binding,new string('B',64),Auth));
        foreach(var instance in new[]{"qa-retry","qa-unknown","qa-wrong-subject"})
        {
            var e=runtime.RecordEvent(Event("review-"+instance));var b=runtime.CaptureResourceEventProposalBinding("offline",instance);
            var a=await runtime.DeliverResourceEventProposalOnceAsync(e.EventId,b,intent,Auth);
            await Assert.That(a.State).IsEqualTo(PluginOperationState.Unknown);await Assert.That(a.Attempts).IsEqualTo(1);await Assert.That(a.NextAttemptAt).IsNull();
            var before=checks;clock.Now=clock.Now.AddHours(1);
            await Assert.That((await runtime.DeliverResourceEventProposalOnceAsync(e.EventId,b,intent,Auth)).State).IsEqualTo(PluginOperationState.Unknown);
            await Assert.That(checks).IsEqualTo(before);await Assert.That(runtime.ReadResourceEventProposalOnce(e.EventId,b,intent).Receipt).IsNull();
        }
        var denied=runtime.RecordEvent(Event("review-owner-denied"));
        var noAuthority=await runtime.DeliverResourceEventProposalOnceAsync(denied.EventId,binding,intent,_=>Task.FromResult(false));
        await Assert.That(noAuthority.State).IsEqualTo(PluginOperationState.Unknown);await Assert.That(noAuthority.Attempts).IsEqualTo(1);
        var prevented=checks;await runtime.DeliverResourceEventProposalOnceAsync(denied.EventId,binding,intent,Auth);await Assert.That(checks).IsEqualTo(prevented);
        var other=runtime.RecordEvent(Event("review-lifecycle-changed"));
        var stale=runtime.CaptureResourceEventProposalBinding("offline","default");var admitted=host.Find("sample.offline-capabilities")!.CompletedDispatchCount;
        var changed=false;
        Task<bool> ChangeLifecycle(CancellationToken _)
        {
            if(!changed)
            {
                changed=true;host.StateStore.Mutate(state=>state.Plugins["sample.lifecycle-change"]=new PluginStateEntry{Enabled=false});
            }
            return Task.FromResult(true);
        }
        var conflict=await runtime.DeliverResourceEventProposalOnceAsync(other.EventId,stale,intent,ChangeLifecycle);
        await Assert.That(conflict.State).IsEqualTo(PluginOperationState.Unknown);
        await Assert.That(host.Find("sample.offline-capabilities")!.CompletedDispatchCount).IsEqualTo(admitted);
        await Assert.That(runtime.ReadResourceEventProposalOnce(other.EventId,stale,intent).Attempts).IsEqualTo(1);
        // New lifecycle capture cannot overwrite an already attempted operation.
        await Denied(()=>runtime.DeliverResourceEventProposalOnceAsync(other.EventId,runtime.CaptureResourceEventProposalBinding("offline","default"),intent,Auth));
        await Denied(()=>runtime.DeliverResourceEventProposalOnceAsync(evt.EventId,binding,"invalid-intent",Auth));
        var descendant=runtime.RecordEvent(new PluginEvent("not-root",PluginEventType.ResourceDiscovered,1,clock.Now,"other-resource","work-1",2,evt.EventId,evt.EventId));
        await Denied(()=>runtime.DeliverResourceEventProposalOnceAsync(descendant.EventId,binding,intent,Auth));
    }
    [Test]
    public async Task Event_Proposals_Durable_And_Causation_Loop_Rejected()
    {
        using var f=new Fixture(); var clock=new Clock(); await using var host=await f.Load();
        var runtime=new PluginWorkflowRuntime(host,clock);
        var e=new PluginEvent("event-1",PluginEventType.ScanCompleted,1,clock.Now,"resource-1",null,1,"correlation",null);
        runtime.RecordEvent(e); runtime.RecordEvent(e);
        await Assert.That(runtime.ListEvents().Count).IsEqualTo(1);
        var received=await runtime.DeliverEventAsync("offline","default",e.EventId);
        await Assert.That(received.State).IsEqualTo(PluginOperationState.Completed);
        await Assert.That(received.Receipt!.Actions.Single().SubjectId).IsEqualTo("resource-1");
        var next=new PluginWorkflowRuntime(host,clock);
        await Assert.That(next.FindEvent(e.EventId)).IsEqualTo(e);
        await Assert.That((await next.DeliverEventAsync("offline","default",e.EventId)).Attempts).IsEqualTo(1);
        await Denied(()=>Task.FromResult(next.RecordEvent(e with {EventId="event-2",CausationId=e.EventId})));
        await Denied(()=>Task.FromResult(next.RecordEvent(e with {Revision=2})));
    }
    [Test]
    public async Task Settings_Protection_Atomic_Migration_And_Scope_Binding()
    {
        using var f=new Fixture();
        var store=new PluginSettingsStore(f.Options);
        var path=Path.Combine(f.Options.DataDirectory,"settings","sample.offline-capabilities","default.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var raw="""{"revision":7,"values":{"token":"test-only-secret"}}""";
        File.WriteAllText(path,raw);
        await Assert.That(store.GetSnapshot("sample.offline-capabilities","default").Revision).IsEqualTo(7L);
        var ciphertext=File.ReadAllText(path);
        await Assert.That(ciphertext.Contains("test-only-secret")).IsFalse();
        await Assert.That(ciphertext.Contains("schemaVersion")).IsTrue();
        await Assert.That(new PluginSettingsStore(f.Options).GetRawValues("sample.offline-capabilities","default")["token"]).IsEqualTo("test-only-secret");
        var copy=Path.Combine(Path.GetDirectoryName(path)!,"another.json");
        File.WriteAllText(copy,ciphertext);
        bool denied=false;
        try {store.GetRawValues("sample.offline-capabilities","another");}
        catch(PluginHostException ex) when(ex.Code==PluginHostErrorCode.Unavailable){denied=true;}
        await Assert.That(denied).IsTrue();
        await Assert.That(File.ReadAllText(copy)).IsEqualTo(ciphertext);
    }
    [Test]
    public async Task Pending_Install_Recovers_Both_Move_Boundaries_With_Atomic_Receipt()
    {
        using var f=new Fixture();
        var store=new PluginStateStore(f.Options);
        foreach(var afterMove in new[]{false,true})
        {
            var id=afterMove?"sample.crash-postmove":"sample.crash-premove";
            var stagingName=".staging-"+Guid.NewGuid().ToString("N");
            var package=Path.Combine(f.Options.DataDirectory,"packages",id);
            var staging=Path.Combine(package,stagingName);
            var final=Path.Combine(package,"1.0.0");
            Directory.CreateDirectory(staging);
            File.WriteAllText(Path.Combine(staging,"fixture.txt"),"synthetic-package");
            var receipt=new PluginReceiptRecord{RequestId="request-"+id,Action="install.confirm",Fingerprint="fingerprint",ResultJson="{\"accepted\":true}"};
            store.BeginPendingInstall(new(id,"1.0.0",stagingName,PluginStateStore.HashPackageTree(staging,f.Options),null,
                new PluginStateEntry{Enabled=true,DesiredVersion="1.0.0",PendingVersion="1.0.0"},receipt));
            if(afterMove) Directory.Move(staging,final);
            var persisted=new PluginStateStore(f.Options);
            var result=persisted.RecoverPendingLifecycle();
            await Assert.That(result.PendingInstall).IsNull();
            await Assert.That(result.Plugins[id].DesiredVersion).IsEqualTo("1.0.0");
            await Assert.That(Directory.Exists(final)).IsTrue();
            await Assert.That(new PluginReceiptStore(f.Options).TryReplay(receipt.RequestId,receipt.Fingerprint)).IsEqualTo(receipt.ResultJson);
        }
    }

    [Test]
    public async Task Pending_Install_Rejects_Changed_Extracted_Bytes_Without_State_Or_Receipt()
    {
        using var f=new Fixture();
        var store=new PluginStateStore(f.Options);
        var id="sample.crash-invalid";
        var stagingName=".staging-"+Guid.NewGuid().ToString("N");
        var staging=Path.Combine(f.Options.DataDirectory,"packages",id,stagingName);
        Directory.CreateDirectory(staging);
        var file=Path.Combine(staging,"fixture.txt");
        File.WriteAllText(file,"synthetic-package");
        var receipt=new PluginReceiptRecord{RequestId="request-invalid",Action="install.confirm",Fingerprint="fingerprint",ResultJson="{}"};
        store.BeginPendingInstall(new(id,"1.0.0",stagingName,PluginStateStore.HashPackageTree(staging,f.Options),null,
            new PluginStateEntry{Enabled=true,DesiredVersion="1.0.0",PendingVersion="1.0.0"},receipt));
        File.WriteAllText(file,"modified-package");
        bool denied=false;
        try {new PluginStateStore(f.Options).RecoverPendingLifecycle();}
        catch(PluginHostException ex) when(ex.Code==PluginHostErrorCode.Unavailable){denied=true;}
        await Assert.That(denied).IsTrue();
        var state=store.Load();
        await Assert.That(state.PendingInstall is not null).IsTrue();
        await Assert.That(state.Plugins.ContainsKey(id)).IsFalse();
        await Assert.That(state.LifecycleReceipts.ContainsKey(receipt.RequestId)).IsFalse();
        await Assert.That(File.ReadAllText(file)).IsEqualTo("modified-package");
    }
    [Test]
    public async Task Legacy_Pending_Deletion_Migration_Preserves_Exact_Evidence_And_Never_Deletes_Reinstalled()
    {
        using var f=new Fixture();
        var store=new PluginStateStore(f.Options);
        var root=Path.Combine(f.Options.DataDirectory,"packages");
        var removed="sample.legacy-removed"; var active="sample.legacy-active";
        var stale=Path.Combine(root,removed); var live=Path.Combine(root,active);
        Directory.CreateDirectory(stale);Directory.CreateDirectory(live);
        File.WriteAllText(Path.Combine(stale,"old.txt"),"stale");
        File.WriteAllText(Path.Combine(live,"safe.txt"),"active");
        store.Mutate(s=>s.Plugins.Add(active,new PluginStateEntry{Enabled=true,DesiredVersion="1.0.0"}));
        var legacy=Path.Combine(f.Options.DataDirectory,"pending-deletions.txt");
        var bytes=Encoding.UTF8.GetBytes("packages/"+removed+"\npackages/"+active+"\n../outside\n");
        File.WriteAllBytes(legacy,bytes);
        var state=store.RecoverPendingLifecycle();
        var digest=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        var archive=Path.Combine(f.Options.DataDirectory,"pending-deletions.legacy."+digest+".txt");
        await Assert.That(File.Exists(legacy)).IsFalse();
        await Assert.That(Convert.ToHexString(File.ReadAllBytes(archive))).IsEqualTo(Convert.ToHexString(bytes));
        await Assert.That(state.LegacyDeletionMigrations[digest].RejectedLines).IsEqualTo(1);
        await Assert.That(state.LegacyDeletionMigrations[digest].ActiveLines).IsEqualTo(1);
        await Assert.That(Directory.Exists(stale)).IsFalse();
        await Assert.That(File.Exists(Path.Combine(live,"safe.txt"))).IsTrue();
        // Simulate restored old queue and reinstalled plugin. The same approved
        // migration fingerprint is replayed, not a new delete authorization.
        Directory.CreateDirectory(stale);File.WriteAllText(Path.Combine(stale,"new.txt"),"reinstalled");
        store.Mutate(s=>s.Plugins.Add(removed,new PluginStateEntry{Enabled=true,DesiredVersion="2.0.0"}));
        File.WriteAllBytes(legacy,bytes);
        var recovered=new PluginStateStore(f.Options).RecoverPendingLifecycle();
        await Assert.That(recovered.LegacyDeletionMigrations.Count).IsEqualTo(1);
        await Assert.That(File.Exists(Path.Combine(stale,"new.txt"))).IsTrue();
    }

    [Test]
    public async Task Notification_Frequency_Is_Persisted_Per_Scope_And_Replays_Not_Charged()
    {
        using var f=new Fixture();await using var host=await f.Load();var clock=new Clock();
        var runtime=new PluginWorkflowRuntime(host,clock);
        for(var i=0;i<30;i++)
            await Assert.That((await runtime.DeliverNotificationAsync("offline","default",new("message-"+i,NotificationTopic.TaskFailed,1))).State).IsEqualTo(PluginOperationState.Completed);
        var fresh=new PluginWorkflowRuntime(host,clock);
        await Denied(()=>fresh.DeliverNotificationAsync("offline","default",new("message-30",NotificationTopic.TaskFailed,1)));
        await Assert.That((await fresh.DeliverNotificationAsync("offline","default",new("message-0",NotificationTopic.TaskFailed,1))).Attempts).IsEqualTo(1);
        clock.Now+=TimeSpan.FromMinutes(2);
        await Assert.That((await fresh.DeliverNotificationAsync("offline","default",new("message-30",NotificationTopic.TaskFailed,1))).State).IsEqualTo(PluginOperationState.Completed);
    }

    [Test]
    public async Task Disabled_Extra_Provider_Rejects_Retained_Reference()
    {
        using var f=new Fixture(); await using var host=await f.Load();
        host.TryGetSubtitleProvider("offline",out var retained);
        var state=new PluginStateStore(f.Options);
        var installer=new PluginInstaller(host,state,new PluginReceiptStore(f.Options));
        var preview=installer.PreviewAction("sample.offline-capabilities","disable");
        installer.ConfirmAction(preview.PreviewId,"disable-extra");
        await Assert.That(host.TryGetSubtitleProvider("offline",out _)).IsFalse();
        await Denied(()=>retained.SearchAsync("default",new("work","unit","Synthetic","en")));
    }
    [Test]
    public async Task Optional_Sample_Zip_Requires_Explicit_Install_Then_Loads_All_Five_Contracts()
    {
        using var hostFixture=new Fixture(preinstalled:false);
        using var sampleFixture=new Fixture();
        var package=Environment.GetEnvironmentVariable("OPENLIST_EXTRA_PUBLISHED_ZIP");
        if(string.IsNullOrEmpty(package))
        {
            package=Path.Combine(sampleFixture.Root,"sample.zip");
            System.IO.Compression.ZipFile.CreateFromDirectory(Path.Combine(sampleFixture.Options.PreinstalledDirectory,"samples","offline"),package);
        }
        // The actually published package, when supplied, is opened read-only.
        await using(var host=await hostFixture.Load())
        {
            await Assert.That(host.TryGetSubtitleProvider("offline",out _)).IsFalse();
            var store=new PluginStateStore(hostFixture.Options);
            var installer=new PluginInstaller(host,store,new PluginReceiptStore(hostFixture.Options));
            await using var input=File.OpenRead(package);
            var preview=await installer.CreateInstallPreviewAsync(input,input.Length);
            await Assert.That(preview.Valid).IsTrue();
            await installer.ConfirmInstallAsync(preview.PreviewId,"install-offline-capabilities");
            await Assert.That(host.TryGetSubtitleProvider("offline",out _)).IsFalse();
        }
        await using var fresh=await hostFixture.Load();
        await Assert.That(fresh.TryGetSubtitleProvider("offline",out _)).IsTrue();
        await Assert.That(fresh.TryGetDownloadProvider("offline",out _)).IsTrue();
        await Assert.That(fresh.TryGetPreviewProvider("offline",out _)).IsTrue();
        await Assert.That(fresh.TryGetNotificationProvider("offline",out _)).IsTrue();
        await Assert.That(fresh.TryGetEventProvider("offline",out _)).IsTrue();
    }
    [Test]
    public async Task Retry_Only_Requires_Durable_Original_Claim_And_Does_Not_Reissue_Unknown()
    {
        using var f=new Fixture();await using var host=await f.Load();var clock=new Clock();var runtime=new PluginWorkflowRuntime(host,clock);
        var binding=runtime.CaptureNotificationBinding("offline","qa-retry");
        var request=new NotificationRequest("reviewed-retry",NotificationTopic.DownloadCompleted,1);
        Task<bool> Allowed(CancellationToken _)=>Task.FromResult(true);
        await Denied(()=>runtime.DeliverNotificationAsync("offline","qa-retry",request,expected:binding,retryOnly:true,retryAuthorization:Allowed));
        await Assert.That((await runtime.DeliverNotificationAsync("offline","qa-retry",request,expected:binding)).State).IsEqualTo(PluginOperationState.RetryLater);
        await Assert.That((await runtime.DeliverNotificationAsync("offline","qa-retry",request,expected:binding,retryOnly:true,retryAuthorization:Allowed)).Attempts).IsEqualTo(1);
        clock.Now+=TimeSpan.FromSeconds(3);
        // New runtime reads the same durable journal. Two simultaneous retries have a single claimant.
        var fresh=new PluginWorkflowRuntime(host,clock);
        await Task.WhenAll(Enumerable.Range(0,2).Select(_=>fresh.DeliverNotificationAsync("offline","qa-retry",request,expected:binding,retryOnly:true,retryAuthorization:Allowed)));
        var finished=fresh.ReadReviewedNotification(request,binding);await Assert.That(finished.State).IsEqualTo(PluginOperationState.Completed);
        await Assert.That(finished.Attempts).IsEqualTo(2);
        var unknown=new NotificationRequest("unknown",NotificationTopic.DownloadCompleted,1);
        var unknownBinding=fresh.CaptureNotificationBinding("offline","default");
        await Assert.That((await fresh.DeliverNotificationAsync("offline","default",unknown)).State).IsEqualTo(PluginOperationState.Unknown);
        clock.Now+=TimeSpan.FromMinutes(5);
        await Assert.That((await fresh.DeliverNotificationAsync("offline","default",unknown,expected:unknownBinding,retryOnly:true,retryAuthorization:Allowed)).Attempts).IsEqualTo(1);
        var rejected=new NotificationRequest("reviewed-revocation",NotificationTopic.DownloadCompleted,1);
        await Assert.That((await fresh.DeliverNotificationAsync("offline","qa-retry",rejected,expected:binding)).State).IsEqualTo(PluginOperationState.RetryLater);
        clock.Now+=TimeSpan.FromSeconds(3);
        var denied=await fresh.DeliverNotificationAsync("offline","qa-retry",rejected,expected:binding,retryOnly:true,retryAuthorization:_=>Task.FromResult(false));
        await Assert.That(denied.State).IsEqualTo(PluginOperationState.Unknown);
        await Assert.That((await fresh.DeliverNotificationAsync("offline","qa-retry",rejected,expected:binding,retryOnly:true,retryAuthorization:Allowed)).Attempts).IsEqualTo(2);
    }

    private static async Task WorkflowDenied(Func<Task> action)
    {
        PluginException? denied=null;
        try { await action(); } catch(PluginException ex) { denied=ex; }
        await Assert.That(denied).IsNotNull();
        await Assert.That(denied!.Kind).IsEqualTo(PluginErrorKind.TemporarilyUnavailable);
        await Assert.That(denied.Retryable).IsFalse();
    }

    private static PluginEvent FixtureEvent(string id,Clock clock) =>
        new(id,PluginEventType.ResourceDiscovered,1,clock.Now,"resource-1","work-1",1,id,null);

    private static WorkflowRow DurableAttempt(Fixture f)
    {
        var path=Directory.EnumerateFiles(Path.Combine(f.Options.DataDirectory,"workflow-journal","operations"),"*.json").Single();
        return JsonSerializer.Deserialize<WorkflowRow>(File.ReadAllBytes(path))!;
    }

    [Test]
    public async Task Workflow_Maintenance_Waits_Through_Real_Provider_And_Durable_Completion_Across_Runtimes()
    {
        var gate=new PluginWorkflowMaintenanceGate();
        using var f=new Fixture(workflow:gate); await using var host=await f.Load();
        var clock=new Clock(); var one=new PluginWorkflowRuntime(host,clock); var two=new PluginWorkflowRuntime(host,clock);
        var evt=one.RecordEvent(FixtureEvent("wf-held-proposal",clock));
        var binding=one.CaptureResourceEventProposalBinding("offline","qa-hold");
        var intent=new string('A',64);
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var once=0;
        async Task<bool> Authorize(CancellationToken ct)
        {
            if(Interlocked.Increment(ref once)==1)
            { entered.TrySetResult(); await resume.Task.WaitAsync(ct); }
            return true;
        }
        using var safety=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var inFlight=one.DeliverResourceEventProposalOnceAsync(evt.EventId,binding,intent,Authorize,safety.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(DurableAttempt(f).Status).IsEqualTo(JournalStatus.Unknown);
            await Assert.That(gate.Activity.Active).IsEqualTo(1L);
            var drain=gate.TryBeginDrainAsync(TimeSpan.FromSeconds(10));
            await Assert.That(gate.Activity.Closed).IsTrue();
            await Assert.That(drain.IsCompleted).IsFalse();
            await WorkflowDenied(()=>Task.Run(()=>two.RecordEvent(FixtureEvent("wf-forbidden",clock))));
            await WorkflowDenied(()=>Task.Run(()=>two.FindEvent(evt.EventId)));
            await WorkflowDenied(()=>Task.Run(()=>two.ListEvents()));
            await WorkflowDenied(()=>Task.Run(()=>two.CaptureEventBinding("offline","default")));
            await WorkflowDenied(()=>Task.Run(()=>two.CaptureNotificationBinding("offline","default")));
            await WorkflowDenied(()=>Task.Run(()=>two.CaptureResourceEventProposalBinding("offline","default")));
            await WorkflowDenied(()=>Task.Run(()=>two.ReadResourceEventProposalOnce(evt.EventId,binding,intent)));
            await WorkflowDenied(()=>two.DeliverResourceEventProposalOnceAsync(evt.EventId,binding,intent,Authorize));
            await WorkflowDenied(()=>two.DeliverEventAsync("offline","default",evt.EventId));
            var notification=new NotificationRequest("forbidden",NotificationTopic.DownloadCompleted,1);
            await WorkflowDenied(()=>two.DeliverNotificationAsync("offline","default",notification));
            var download=new DownloadSubmitRequest("wf-forbidden-download","synthetic:ok","stage-grant");
            await WorkflowDenied(()=>two.SubmitDownloadAsync("offline","default",download));
            await WorkflowDenied(()=>two.RecoverDownloadAsync("offline","default",download));
            await WorkflowDenied(()=>two.CancelDownloadAsync("offline","default",download,"cancel"));
            await WorkflowDenied(()=>two.OpenDownloadArtifactAsync("offline","default",download,new DownloadArtifact("fixture",1)));

            var raw=new PluginWorkflowJournal(f.Options.DataDirectory,clock,gate);
            await WorkflowDenied(()=>Task.Run(()=>raw.RecordEvent(FixtureEvent("wf-bypass",clock))));
            using(var foreign=new PluginWorkflowMaintenanceGate().Enter())
                await WorkflowDenied(()=>Task.Run(()=>raw.FindEvent(evt.EventId,foreign)));
            await Assert.That(DurableAttempt(f).Status).IsEqualTo(JournalStatus.Unknown);
            resume.TrySetResult();
            // The real offline sample qa-hold delays in its provider body.
            // The maintenance barrier must outlive both its SDK call and
            // subsequent actual durable Complete.
            var limit=DateTime.UtcNow.AddSeconds(5);
            while(host.DispatchActivity.ActiveCalls==0 && !inFlight.IsCompleted && DateTime.UtcNow<limit)
                await Task.Delay(10);
            await Assert.That(host.DispatchActivity.ActiveCalls>0).IsTrue();
            await Assert.That(drain.IsCompleted).IsFalse();
            var result=await inFlight.WaitAsync(TimeSpan.FromSeconds(8));
            using var settled=await drain.WaitAsync(TimeSpan.FromSeconds(5)) ?? throw new InvalidOperationException("Drain refused");
            await Assert.That(result.State).IsEqualTo(PluginOperationState.Completed);
            await Assert.That(DurableAttempt(f).Status).IsEqualTo(JournalStatus.Completed);
            await Assert.That(DurableAttempt(f).Attempts).IsEqualTo(1);
            await Assert.That(gate.Activity.Active).IsEqualTo(0L);
            await Assert.That(settled.CanSealBackup).IsFalse();
            await Assert.That(settled.IsGlobalFreeze).IsFalse();
            await WorkflowDenied(()=>Task.Run(()=>two.FindEvent(evt.EventId)));
            settled.Dispose();
            var checks=once;
            await Assert.That((await two.DeliverResourceEventProposalOnceAsync(evt.EventId,binding,intent,Authorize)).Attempts).IsEqualTo(1);
            await Assert.That(once).IsEqualTo(checks);
        }
        finally { resume.TrySetResult(); safety.Cancel(); try { await inFlight; } catch(PluginException) { } catch(OperationCanceledException) { } }
    }

    [Test]
    public async Task Workflow_Maintenance_Timeout_Cancel_And_Unknown_Claim_Never_Reissue()
    {
        var gate=new PluginWorkflowMaintenanceGate();
        using var f=new Fixture(workflow:gate); await using var host=await f.Load();
        var clock=new Clock(); var runtime=new PluginWorkflowRuntime(host,clock);
        var evt=runtime.RecordEvent(FixtureEvent("wf-cancel",clock));
        var binding=runtime.CaptureResourceEventProposalBinding("offline","default");
        var intent=new string('B',64);
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var operationCancel=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task<bool> Block(CancellationToken ct)
        { entered.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan,ct); return true; }
        var pending=runtime.DeliverResourceEventProposalOnceAsync(evt.EventId,binding,intent,Block,operationCancel.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(await gate.TryBeginDrainAsync(TimeSpan.Zero)).IsNull();
            await Assert.That(gate.Activity.Closed).IsFalse();
            using(var cancel=new CancellationTokenSource())
            {
                var waiting=gate.TryBeginDrainAsync(TimeSpan.FromSeconds(10),cancel.Token);
                cancel.Cancel(); bool canceled=false;
                try { await waiting; } catch(OperationCanceledException) { canceled=true; }
                await Assert.That(canceled).IsTrue(); await Assert.That(gate.Activity.Closed).IsFalse();
            }
            var final=gate.TryBeginDrainAsync(TimeSpan.FromSeconds(10));
            operationCancel.Cancel();
            bool operationCanceled=false;
            try { await pending; } catch(OperationCanceledException) { operationCanceled=true; }
            await Assert.That(operationCanceled).IsTrue();
            using var local=await final ?? throw new InvalidOperationException("Local drain was not obtained");
            await Assert.That(DurableAttempt(f).Status).IsEqualTo(JournalStatus.Unknown);
            await Assert.That(DurableAttempt(f).Attempts).IsEqualTo(1);
            await Assert.That(gate.Activity.JournalUncertain).IsFalse();
            local.Dispose();
            var replayed=0;
            var replay=await new PluginWorkflowRuntime(host,clock).DeliverResourceEventProposalOnceAsync(evt.EventId,binding,intent,_=>{replayed++;return Task.FromResult(true);});
            await Assert.That(replay.State).IsEqualTo(PluginOperationState.Unknown);
            await Assert.That(replayed).IsEqualTo(0);
            await Assert.That(DurableAttempt(f).Attempts).IsEqualTo(1);
        }
        finally { operationCancel.Cancel(); try { await pending; } catch(OperationCanceledException) { } }
    }

    [Test]
    public async Task Workflow_Maintenance_Existing_Reviewed_Retry_May_Complete_But_New_Retry_Is_Denied()
    {
        var gate=new PluginWorkflowMaintenanceGate();
        using var f=new Fixture(workflow:gate); await using var host=await f.Load();
        var clock=new Clock(); var one=new PluginWorkflowRuntime(host,clock); var two=new PluginWorkflowRuntime(host,clock);
        var request=new NotificationRequest("wf-reviewed-retry",NotificationTopic.DownloadCompleted,1);
        var binding=one.CaptureNotificationBinding("offline","qa-retry");
        var first=await one.DeliverNotificationAsync("offline","qa-retry",request,expected:binding);
        await Assert.That(first.State).IsEqualTo(PluginOperationState.RetryLater);
        await Assert.That(DurableAttempt(f).Status).IsEqualTo(JournalStatus.RetryLater);
        clock.Now+=TimeSpan.FromSeconds(3);
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Auth(CancellationToken ct) { entered.TrySetResult(); await resume.Task.WaitAsync(ct); return true; }
        using var safety=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var pending=one.DeliverNotificationAsync("offline","qa-retry",request,safety.Token,binding,true,Auth);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(DurableAttempt(f).Status).IsEqualTo(JournalStatus.Unknown);
            await Assert.That(DurableAttempt(f).Attempts).IsEqualTo(2);
            var drain=gate.TryBeginDrainAsync(TimeSpan.FromSeconds(10));
            await WorkflowDenied(()=>two.DeliverNotificationAsync("offline","qa-retry",request,expected:binding,retryOnly:true,retryAuthorization:Auth));
            await Assert.That(drain.IsCompleted).IsFalse();
            resume.TrySetResult();
            await Assert.That((await pending).State).IsEqualTo(PluginOperationState.Completed);
            using var held=await drain ?? throw new InvalidOperationException("Local drain was not obtained");
            await Assert.That(DurableAttempt(f).Status).IsEqualTo(JournalStatus.Completed);
            await Assert.That(DurableAttempt(f).Attempts).IsEqualTo(2);
        }
        finally { resume.TrySetResult(); safety.Cancel(); try { await pending; } catch(OperationCanceledException) { } }
    }

    [Test]
    public async Task Workflow_Maintenance_Actual_Journal_Claim_Write_Failure_Latches_Admission()
    {
        var gate=new PluginWorkflowMaintenanceGate();
        using var f=new Fixture(workflow:gate); await using var host=await f.Load();
        var clock=new Clock(); var runtime=new PluginWorkflowRuntime(host,clock);
        var e=FixtureEvent("wf-event-collision",clock);
        var key=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(e.EventId)));
        var blocked=Path.Combine(f.Options.DataDirectory,"workflow-journal","events",key+".json");
        Directory.CreateDirectory(blocked); // real destination collision, no mocked IO
        await WorkflowDenied(()=>Task.Run(()=>runtime.RecordEvent(e)));
        await Assert.That(gate.Activity.JournalUncertain).IsTrue();
        await Assert.That(gate.Activity.Active).IsEqualTo(0L);
        await Assert.That(await gate.TryBeginDrainAsync(TimeSpan.Zero)).IsNull();
        await WorkflowDenied(()=>Task.Run(()=>new PluginWorkflowRuntime(host,clock).RecordEvent(FixtureEvent("wf-after-fault",clock))));
        await Assert.That(Directory.Exists(blocked)).IsTrue();
    }

    [Test]
    public async Task Workflow_Maintenance_Uncertain_Completion_Does_Not_Plan_Another_Event_Retry()
    {
        var gate=new PluginWorkflowMaintenanceGate();
        using var f=new Fixture(workflow:gate); await using var host=await f.Load();
        var clock=new Clock(); var runtime=new PluginWorkflowRuntime(host,clock);
        var e=runtime.RecordEvent(FixtureEvent("wf-corrupt-complete",clock));
        var binding=runtime.CaptureEventBinding("offline","qa-retry");
        var initial=await runtime.DeliverEventAsync("offline","qa-retry",e.EventId,expected:binding);
        await Assert.That(initial.State).IsEqualTo(PluginOperationState.RetryLater);
        clock.Now+=TimeSpan.FromSeconds(3);
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Auth(CancellationToken ct){entered.TrySetResult();await resume.Task.WaitAsync(ct);return true;}
        using var safety=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var pending=runtime.DeliverEventAsync("offline","qa-retry",e.EventId,safety.Token,binding,true,Auth);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var path=Directory.EnumerateFiles(Path.Combine(f.Options.DataDirectory,"workflow-journal","operations"),"*.json").Single();
            await Assert.That(DurableAttempt(f).Status).IsEqualTo(JournalStatus.Unknown);
            var original=File.ReadAllBytes(path);
            // Synthetic corruption between durable claim and provider response,
            // preserving the exact unknown row separately for inspection.
            File.WriteAllBytes(Path.Combine(f.Root,"synthetic-original-unknown.json"),original);
            File.WriteAllText(path,"synthetic-inconsistent-journal");
            var waiting=gate.TryBeginDrainAsync(TimeSpan.FromSeconds(10));
            resume.TrySetResult();
            var result=await pending.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(result.State).IsEqualTo(PluginOperationState.Unknown);
            await Assert.That(result.Attempts).IsEqualTo(2);
            await Assert.That(await waiting).IsNull();
            await Assert.That(gate.Activity.JournalUncertain).IsTrue();
            await Assert.That(File.ReadAllText(path)).IsEqualTo("synthetic-inconsistent-journal");
            await WorkflowDenied(()=>runtime.DeliverEventAsync("offline","qa-retry",e.EventId,expected:binding,retryOnly:true,retryAuthorization:Auth));
            await Assert.That(await gate.TryBeginDrainAsync(TimeSpan.Zero)).IsNull();
        }
        finally { resume.TrySetResult(); safety.Cancel(); try { await pending; } catch(OperationCanceledException) { } }
    }

    [Test]
    public async Task Workflow_Maintenance_Artifact_Stream_Remains_An_Independent_F1A_Resource()
    {
        var gate=new PluginWorkflowMaintenanceGate();
        using var f=new Fixture(workflow:gate); await using var host=await f.Load();
        var runtime=new PluginWorkflowRuntime(host);
        var request=new DownloadSubmitRequest("wf-download","synthetic:lost","stage-grant");
        await Assert.That((await runtime.SubmitDownloadAsync("offline","default",request)).State).IsEqualTo(PluginOperationState.Unknown);
        var recovered=await runtime.RecoverDownloadAsync("offline","default",request);
        var artifact=recovered.Artifacts!.Single();
        await using var stream=await runtime.OpenDownloadArtifactAsync("offline","default",request,artifact,1,2);
        await Assert.That(host.DispatchActivity.HeldResources).IsEqualTo(1L);
        using var local=await gate.TryBeginDrainAsync(TimeSpan.Zero) ?? throw new InvalidOperationException("Local journal drain refused");
        await Assert.That(local.CanSealBackup).IsFalse();
        await Assert.That(await host.TryBeginDispatchDrainAsync(TimeSpan.Zero)).IsNull();
        await WorkflowDenied(()=>runtime.OpenDownloadArtifactAsync("offline","default",request,artifact));
        using var buffer=new MemoryStream();await stream.CopyToAsync(buffer);
        await Assert.That(Convert.ToHexString(buffer.ToArray())).IsEqualTo("0203");
        await stream.DisposeAsync();
        await Assert.That(host.DispatchActivity.HeldResources).IsEqualTo(0L);
    }

    [Test]
    public async Task Workflow_Maintenance_Explicit_Permit_PlanRetry_And_Root_Identity_Are_Not_Implicit()
    {
        var gate=new PluginWorkflowMaintenanceGate();
        using var f=new Fixture(workflow:gate); await using var host=await f.Load();
        var clock=new Clock(); var runtime=new PluginWorkflowRuntime(host,clock);
        var journal=new PluginWorkflowJournal(f.Options.DataDirectory,clock,gate);
        var binding=new PluginOperationBinding("fixture","fixture","1","default",0);
        var id="wf-direct-durable";
        var digest=PluginWorkflowJournal.Digest("synthetic");
        await WorkflowDenied(()=>Task.Run(()=>journal.Claim("event-delivery",binding,id,digest,3)));
        using(var forged=new PluginWorkflowMaintenanceGate.Permit(gate))
            await WorkflowDenied(()=>Task.Run(()=>journal.Claim("event-delivery",binding,id,digest,3,permit:forged)));
        await Assert.That(gate.Activity.Active).IsEqualTo(0L);
        using var permit=gate.Enter();
        var unenrolled=new PluginWorkflowJournal(f.Options.DataDirectory,clock);
        await WorkflowDenied(()=>Task.Run(()=>unenrolled.Claim("event-delivery",binding,id,digest,3,permit:permit)));
        await WorkflowDenied(()=>Task.Run(()=>new PluginWorkflowJournal(Path.Combine(f.Root,"foreign-root"),clock,gate)));
        var claim=journal.Claim("event-delivery",binding,id,digest,3,permit:permit);
        var drain=gate.TryBeginDrainAsync(TimeSpan.FromSeconds(10));
        await Assert.That(drain.IsCompleted).IsFalse();
        var next=journal.PlanRetry<EventHandlerResult>(claim.Row,null,TimeSpan.FromSeconds(2),permit);
        await Assert.That(next.Status).IsEqualTo(JournalStatus.RetryLater);
        await Assert.That(next.Attempts).IsEqualTo(1);
        permit.Dispose();
        using var settled=await drain ?? throw new InvalidOperationException("Direct admitted durable plan was not drained");
        await WorkflowDenied(()=>Task.Run(()=>journal.Claim("event-delivery",binding,id,digest,3,permit:permit)));
        using(var different=new Fixture(workflow:gate))
        await using(var otherHost=await different.Load())
            await WorkflowDenied(()=>Task.Run(()=>new PluginWorkflowRuntime(otherHost,clock)));
        await Assert.That(DurableAttempt(f).Status).IsEqualTo(JournalStatus.RetryLater);
    }

    private static async Task<Stream> HoldActualDownload(PluginWorkflowRuntime runtime,string id)
    {
        var request=new DownloadSubmitRequest(id,"synthetic:lost","stage-grant");
        await Assert.That((await runtime.SubmitDownloadAsync("offline","default",request)).State).IsEqualTo(PluginOperationState.Unknown);
        var recovered=await runtime.RecoverDownloadAsync("offline","default",request);
        return await runtime.OpenDownloadArtifactAsync("offline","default",request,recovered.Artifacts!.Single(),1,2);
    }
    private static async Task Until(Func<bool> condition)
    {
        var until=DateTime.UtcNow.AddSeconds(8);
        while(!condition() && DateTime.UtcNow<until) await Task.Delay(10);
        await Assert.That(condition()).IsTrue();
    }
    private static WorkflowRow AttemptById(Fixture f,string id) =>
        Directory.EnumerateFiles(Path.Combine(f.Options.DataDirectory,"workflow-journal","operations"),"*.json")
            .Select(p=>JsonSerializer.Deserialize<WorkflowRow>(File.ReadAllBytes(p))!).Single(r=>r.Id==id);

    [Test]
    public async Task Local_Maintenance_Coordinator_Drains_Old_Claim_Before_Closing_Sdk_And_Waits_Real_Stream()
    {
        var gate=new PluginWorkflowMaintenanceGate();
        using var f=new Fixture(workflow:gate);await using var host=await f.Load();
        var clock=new Clock();var runtime=new PluginWorkflowRuntime(host,clock);
        var another=new PluginWorkflowRuntime(host,clock);
        await using var stream=await HoldActualDownload(runtime,"local-d-closing-stream");
        await Assert.That(host.TryGetPreviewProvider("offline",out var preview)).IsTrue();
        var evt=runtime.RecordEvent(FixtureEvent("local-d-held-claim",clock));
        var binding=runtime.CaptureResourceEventProposalBinding("offline","qa-hold");
        var intent=new string('D',64); var checks=0;
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Auth(CancellationToken ct)
        { if(Interlocked.Increment(ref checks)==1){entered.TrySetResult();await release.Task.WaitAsync(ct);}return true; }
        using var safety=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var inFlight=runtime.DeliverResourceEventProposalOnceAsync(evt.EventId,binding,intent,Auth,safety.Token);
        Task<PluginLocalMaintenanceLease?>? draining=null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(AttemptById(f,evt.EventId).Status).IsEqualTo(JournalStatus.Unknown);
            draining=PluginLocalMaintenanceCoordinator.TryBeginAsync(host,gate,TimeSpan.FromSeconds(12),safety.Token);
            await Until(()=>gate.Activity.Closed);
            await Assert.That(host.DispatchActivity.AdmissionClosed).IsFalse();
            await Assert.That(draining.IsCompleted).IsFalse();
            await WorkflowDenied(()=>Task.Run(()=>another.RecordEvent(FixtureEvent("local-d-denied",clock))));
            await Assert.That((await preview.DescribeFormatsAsync("default")).Count).IsGreaterThan(0);
            release.TrySetResult();
            // Existing actual claim can still enter its real provider while
            // workflow admission is closed, otherwise it would self-lock.
            await Until(()=>host.DispatchActivity.ActiveCalls>0);
            await Assert.That(host.DispatchActivity.AdmissionClosed).IsFalse();
            await Assert.That((await inFlight.WaitAsync(TimeSpan.FromSeconds(8))).State).IsEqualTo(PluginOperationState.Completed);
            await Until(()=>host.DispatchActivity.AdmissionClosed);
            await Assert.That(AttemptById(f,evt.EventId).Status).IsEqualTo(JournalStatus.Completed);
            await Assert.That(gate.Activity.Active).IsEqualTo(0L);
            await Assert.That(host.DispatchActivity.HeldResources).IsEqualTo(1L);
            await Assert.That(draining.IsCompleted).IsFalse();
            await WorkflowDenied(()=>preview.DescribeFormatsAsync("default"));
            await WorkflowDenied(()=>Task.Run(()=>another.FindEvent(evt.EventId)));
            using var bytes=new MemoryStream();await stream.CopyToAsync(bytes);
            await Assert.That(Convert.ToHexString(bytes.ToArray())).IsEqualTo("0203");
            await stream.DisposeAsync();
            using var local=await draining.WaitAsync(TimeSpan.FromSeconds(6)) ?? throw new InvalidOperationException("Composite local drain refused");
            await Assert.That(local.CanSealBackup).IsFalse();
            await Assert.That(local.IsGlobalFreeze).IsFalse();
            await Assert.That(local.HasNativeRootFence).IsFalse();
            await Assert.That(gate.Activity.Closed).IsTrue();
            await Assert.That(host.DispatchActivity.AdmissionClosed).IsTrue();
            await Assert.That(await PluginLocalMaintenanceCoordinator.TryBeginAsync(host,gate,TimeSpan.Zero)).IsNull();
            await Assert.That(await host.TryBeginDispatchDrainAsync(TimeSpan.Zero)).IsNull();
            await Assert.That(await gate.TryBeginDrainAsync(TimeSpan.Zero)).IsNull();
            local.Dispose();
            await Assert.That(gate.Activity.Closed).IsFalse();
            await Assert.That(host.DispatchActivity.AdmissionClosed).IsFalse();
            await Assert.That((await preview.DescribeFormatsAsync("default")).Count).IsGreaterThan(0);
            await Assert.That(another.FindEvent(evt.EventId)).IsNotNull();
            await Assert.That(AttemptById(f,evt.EventId).Attempts).IsEqualTo(1);
        }
        finally
        {
            release.TrySetResult();safety.Cancel();
            try { await inFlight; } catch(PluginException) { } catch(OperationCanceledException) { }
            if(draining is not null)try { (await draining)?.Dispose(); } catch(OperationCanceledException) { }
        }
    }

    // A test-only monotonic clock with real one-shot timer callbacks. The
    // registration signals are published only after a timer is installed;
    // advancing time never relies on a thread pool scheduling window.
    private sealed class ManualDrainTimeProvider : TimeProvider
    {
        private readonly object _sync = new();
        private readonly List<ManualTimer> _timers = [];
        private readonly TaskCompletionSource<TimeSpan>[] _registered =
        [
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            new(TaskCreationOptions.RunContinuationsAsynchronously)
        ];
        private long _timestamp;
        private int _fired;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() { lock (_sync) return _timestamp; }
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp());
        internal int Fired { get { lock (_sync) return _fired; } }
        internal Task<TimeSpan> Registered(int index) => _registered[index].Task;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ArgumentNullException.ThrowIfNull(callback);
            lock (_sync)
            {
                if (_timers.Count >= _registered.Length)
                    throw new InvalidOperationException("Expected exactly two drain timer registrations.");
                var timer = new ManualTimer(this, callback, state);
                timer.Change(dueTime, period);
                int index = _timers.Count;
                _timers.Add(timer);
                _registered[index].SetResult(dueTime);
                return timer;
            }
        }

        internal void Advance(TimeSpan delta)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(delta, TimeSpan.Zero);
            var due = new List<(ManualTimer Timer, long Version)>();
            lock (_sync)
            {
                _timestamp = checked(_timestamp + delta.Ticks);
                foreach (var timer in _timers)
                    if (timer.Armed && timer.DueAt <= _timestamp)
                    {
                        timer.Armed = false;
                        due.Add((timer, timer.Version));
                    }
            }
            foreach (var (timer, version) in due) timer.Fire(version);
        }

        private sealed class ManualTimer(ManualDrainTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            private bool _disposed;
            internal bool Armed { get; set; }
            internal long DueAt { get; private set; }
            internal long Version { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (period != Timeout.InfiniteTimeSpan)
                    throw new ArgumentException("Only one-shot drain timers are expected.", nameof(period));
                if (dueTime < TimeSpan.Zero && dueTime != Timeout.InfiniteTimeSpan)
                    throw new ArgumentOutOfRangeException(nameof(dueTime));
                lock (owner._sync)
                {
                    if (_disposed) return false;
                    Version++;
                    Armed = dueTime != Timeout.InfiniteTimeSpan;
                    DueAt = Armed ? checked(owner._timestamp + dueTime.Ticks) : long.MaxValue;
                    return true;
                }
            }

            internal void Fire(long version)
            {
                lock (owner._sync)
                {
                    if (_disposed || Version != version || Armed) return;
                    Version++;
                    owner._fired++;
                }
                // The callback may dispose the timer or complete the awaited
                // task, so it must run outside the clock lock.
                callback(state);
            }

            public void Dispose()
            {
                lock (owner._sync)
                {
                    if (_disposed) return;
                    _disposed = true;
                    Armed = false;
                    Version++;
                }
            }

            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    [Test]
    public async Task Local_Maintenance_Coordinator_Uses_One_Deadline_And_Does_Not_Force_Stream_Close()
    {
        var gate=new PluginWorkflowMaintenanceGate();
        using var f=new Fixture(workflow:gate);await using var host=await f.Load();
        var runtime=new PluginWorkflowRuntime(host);
        await using var stream=await HoldActualDownload(runtime,"local-d-deadline");
        using var permit=gate.Enter();
        var clock=new ManualDrainTimeProvider();
        using var stop=new CancellationTokenSource();
        // Real-time waits are only watchdogs for a stuck test. The fake
        // clock, not wall time or scheduling, decides the actual deadline.
        var watchdog=TimeSpan.FromSeconds(30);
        var drain=PluginLocalMaintenanceCoordinator.TryBeginAsync(host,gate,TimeSpan.FromSeconds(3),clock,stop.Token);
        try
        {
            await Assert.That(await clock.Registered(0).WaitAsync(watchdog)).IsEqualTo(TimeSpan.FromSeconds(3));
            await Assert.That(gate.Activity.Closed).IsTrue();
            await Assert.That(host.DispatchActivity.AdmissionClosed).IsFalse();
            clock.Advance(TimeSpan.FromMilliseconds(1800));
            await Assert.That(clock.Fired).IsEqualTo(0);
            permit.Dispose();
            // Registration is the actual SDK WaitAsync timer, not an
            // admission flag that can become visible before it is installed.
            await Assert.That(await clock.Registered(1).WaitAsync(watchdog)).IsEqualTo(TimeSpan.FromMilliseconds(1200));
            await Assert.That(host.DispatchActivity.AdmissionClosed).IsTrue();
            await Assert.That(drain.IsCompleted).IsFalse();
            clock.Advance(TimeSpan.FromMilliseconds(1199));
            await Assert.That(clock.Fired).IsEqualTo(0);
            await Assert.That(drain.IsCompleted).IsFalse();
            await Assert.That(gate.Activity.Closed).IsTrue();
            await Assert.That(host.DispatchActivity.AdmissionClosed).IsTrue();
            clock.Advance(TimeSpan.FromMilliseconds(1));
            await Assert.That(clock.Fired).IsEqualTo(1);
            using var local=await drain.WaitAsync(watchdog);
            await Assert.That(local).IsNull();
            await Assert.That(gate.Activity.Closed).IsFalse();
            await Assert.That(host.DispatchActivity.AdmissionClosed).IsFalse();
            await Assert.That(host.DispatchActivity.HeldResources).IsEqualTo(1L);
            using var bytes=new MemoryStream();await stream.CopyToAsync(bytes);
            await Assert.That(Convert.ToHexString(bytes.ToArray())).IsEqualTo("0203");
        }
        finally
        {
            // Failure of an assertion must not leave an attempted admission
            // barrier waiting on a virtual clock that will no longer advance.
            permit.Dispose();
            stop.Cancel();
            try { (await drain.WaitAsync(watchdog))?.Dispose(); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    [Test]
    public async Task Local_Maintenance_Coordinator_Cancel_During_Sdk_Wait_Only_Releases_Original_Tokens()
    {
        var gate=new PluginWorkflowMaintenanceGate();
        using var f=new Fixture(workflow:gate);await using var host=await f.Load();
        var runtime=new PluginWorkflowRuntime(host);
        await using var stream=await HoldActualDownload(runtime,"local-d-cancel");
        using var cancel=new CancellationTokenSource();
        var draining=PluginLocalMaintenanceCoordinator.TryBeginAsync(host,gate,TimeSpan.FromSeconds(10),cancel.Token);
        await Until(()=>gate.Activity.Closed && host.DispatchActivity.AdmissionClosed);
        cancel.Cancel();
        bool canceled=false;
        try { using var unexpected=await draining; } catch(OperationCanceledException){canceled=true;}
        await Assert.That(canceled).IsTrue();
        await Assert.That(gate.Activity.Closed).IsFalse();
        await Assert.That(host.DispatchActivity.AdmissionClosed).IsFalse();
        await Assert.That(host.DispatchActivity.HeldResources).IsEqualTo(1L);
        await stream.DisposeAsync();
        using var next=await PluginLocalMaintenanceCoordinator.TryBeginAsync(host,gate,TimeSpan.Zero);
        await Assert.That(next).IsNotNull();
    }

    [Test]
    public async Task Local_Maintenance_Coordinator_Does_Not_Release_Independent_Existing_Drain_Tokens()
    {
        var gate=new PluginWorkflowMaintenanceGate();
        using var f=new Fixture(workflow:gate);await using var host=await f.Load();
        _=new PluginWorkflowRuntime(host);
        using(var existing=await host.TryBeginDispatchDrainAsync(TimeSpan.Zero) ?? throw new InvalidOperationException("SDK drain missing"))
        {
            await Assert.That(await PluginLocalMaintenanceCoordinator.TryBeginAsync(host,gate,TimeSpan.Zero)).IsNull();
            await Assert.That(host.DispatchActivity.AdmissionClosed).IsTrue();
            await Assert.That(gate.Activity.Closed).IsFalse();
        }
        using(var existing=await gate.TryBeginDrainAsync(TimeSpan.Zero) ?? throw new InvalidOperationException("Workflow drain missing"))
        {
            await Assert.That(await PluginLocalMaintenanceCoordinator.TryBeginAsync(host,gate,TimeSpan.Zero)).IsNull();
            await Assert.That(gate.Activity.Closed).IsTrue();
            await Assert.That(host.DispatchActivity.AdmissionClosed).IsFalse();
        }
        using var both=await PluginLocalMaintenanceCoordinator.TryBeginAsync(host,gate,TimeSpan.Zero)
            ?? throw new InvalidOperationException("Composite drain missing");
        await Assert.That(await PluginLocalMaintenanceCoordinator.TryBeginAsync(host,gate,TimeSpan.Zero)).IsNull();
        await Assert.That(gate.Activity.Closed && host.DispatchActivity.AdmissionClosed).IsTrue();
    }

    [Test]
    public async Task Local_Maintenance_Coordinator_Requires_Exact_Enrolled_Host_And_Rejects_Root_Prototype()
    {
        var gate=new PluginWorkflowMaintenanceGate();
        using var f=new Fixture(workflow:gate);await using var host=await f.Load();
        await Assert.That(await PluginLocalMaintenanceCoordinator.TryBeginAsync(host,gate,TimeSpan.Zero)).IsNull();
        _=new PluginWorkflowRuntime(host); // explicit actual gate enrollment
        await using(var another=new PluginHost(f.Options,new PluginStateStore(f.Options),new PluginSettingsStore(f.Options)))
        {
            // Same configured root and even same options object are not
            // proof of ownership of the originally enrolled Host.
            await WorkflowDenied(()=>Task.Run(()=>new PluginWorkflowRuntime(another)));
            await Assert.That(await PluginLocalMaintenanceCoordinator.TryBeginAsync(another,gate,TimeSpan.Zero)).IsNull();
            await Assert.That(another.DispatchActivity.AdmissionClosed).IsFalse();
        }
        await Assert.That(await PluginLocalMaintenanceCoordinator.TryBeginAsync(host,new PluginWorkflowMaintenanceGate(),TimeSpan.Zero)).IsNull();
        var rootMode=new PluginHostOptions{DataDirectory=f.Options.DataDirectory,RequirePrototypeRootFence=true,PrototypeWorkflowMaintenance=gate};
        // Synthetic mismatched dependencies intentionally demonstrate the
        // coordinator's direct root flag denial before any provider loading.
        await using(var rootHost=new PluginHost(rootMode,new PluginStateStore(f.Options),new PluginSettingsStore(f.Options)))
        {
            await Assert.That(await PluginLocalMaintenanceCoordinator.TryBeginAsync(rootHost,gate,TimeSpan.Zero)).IsNull();
            await Denied(()=>Task.Run(()=>new PluginWorkflowRuntime(rootHost)));
            await Assert.That(rootHost.DispatchActivity.AdmissionClosed).IsFalse();
        }
        await Assert.That(gate.Activity.Closed || host.DispatchActivity.AdmissionClosed).IsFalse();
        var original=f.Options.DataDirectory;
        f.Options.DataDirectory=Path.Combine(f.Root,"changed-root");
        try { await Assert.That(await PluginLocalMaintenanceCoordinator.TryBeginAsync(host,gate,TimeSpan.Zero)).IsNull(); }
        finally { f.Options.DataDirectory=original; }
        using var accepted=await PluginLocalMaintenanceCoordinator.TryBeginAsync(host,gate,TimeSpan.Zero);
        await Assert.That(accepted).IsNotNull();
    }

    private sealed class LocalFailedClose : MemoryStream
    {
        public int Attempts;
        public override ValueTask DisposeAsync()
        { Interlocked.Increment(ref Attempts);return ValueTask.FromException(new IOException("synthetic uncertain SDK disposal")); }
    }

    [Test]
    public async Task Local_Maintenance_Coordinator_Leaves_Sdk_Unknown_Resource_Count_And_Rejects_Future_Drains()
    {
        var gate=new PluginWorkflowMaintenanceGate();
        using var f=new Fixture(workflow:gate);await using var host=await f.Load();
        _=new PluginWorkflowRuntime(host);
        var descriptor=host.Find("sample.offline-capabilities")!;
        var inner=new LocalFailedClose();
        await using var held=await host.DispatchWithLifetimeAsync(descriptor,call=>Task.FromResult(call.RetainStream(inner)),default);
        var attempt=PluginLocalMaintenanceCoordinator.TryBeginAsync(host,gate,TimeSpan.FromSeconds(10));
        await Until(()=>gate.Activity.Closed && host.DispatchActivity.AdmissionClosed);
        await Assert.ThrowsAsync<IOException>(async()=>await held.DisposeAsync());
        await Assert.That(await attempt).IsNull();
        await Assert.That(host.DispatchActivity.HeldResources).IsEqualTo(1L);
        await Assert.That(host.DispatchActivity.DisposalUncertain).IsTrue();
        await Assert.That(gate.Activity.Closed).IsFalse();
        await held.DisposeAsync(); // duplicate close may never erase uncertain count
        await Assert.That(inner.Attempts).IsEqualTo(1);
        await Assert.That(await PluginLocalMaintenanceCoordinator.TryBeginAsync(host,gate,TimeSpan.Zero)).IsNull();
        await Assert.That(host.DispatchActivity.HeldResources).IsEqualTo(1L);
    }

    [Test]
    public async Task Local_Maintenance_Coordinator_Leaves_Workflow_Journal_Fault_Closed()
    {
        var gate=new PluginWorkflowMaintenanceGate();
        using var f=new Fixture(workflow:gate);await using var host=await f.Load();
        var runtime=new PluginWorkflowRuntime(host);var clock=new Clock();
        var e=FixtureEvent("local-d-journal-collision",clock);
        var key=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(e.EventId)));
        var collision=Path.Combine(f.Options.DataDirectory,"workflow-journal","events",key+".json");
        Directory.CreateDirectory(collision);
        await WorkflowDenied(()=>Task.Run(()=>runtime.RecordEvent(e)));
        await Assert.That(gate.Activity.JournalUncertain).IsTrue();
        await Assert.That(await PluginLocalMaintenanceCoordinator.TryBeginAsync(host,gate,TimeSpan.Zero)).IsNull();
        await Assert.That(gate.Activity.Closed).IsTrue();
        await Assert.That(host.DispatchActivity.AdmissionClosed).IsFalse();
        await Assert.That(Directory.Exists(collision)).IsTrue();
    }

    private sealed class RecordingLocalRelease(Action action) : IDisposable
    { public void Dispose() => action(); }

    [Test]
    public async Task Local_Maintenance_Coordinator_Lease_Releases_In_Reverse_And_Does_Not_Guess_Thaw_On_Error()
    {
        var order=new List<string>();
        using(var lease=new PluginLocalMaintenanceLease(new RecordingLocalRelease(()=>order.Add("sdk")),new RecordingLocalRelease(()=>order.Add("workflow"))))
        { lease.Dispose();lease.Dispose(); }
        await Assert.That(string.Join(",",order)).IsEqualTo("sdk,workflow");
        order.Clear();
        using(var lease=new PluginLocalMaintenanceLease(new RecordingLocalRelease(()=>{order.Add("sdk");throw new IOException("synthetic release failure");}),new RecordingLocalRelease(()=>order.Add("workflow"))))
        {
            bool fail=false;try{lease.Dispose();}catch(IOException){fail=true;}
            await Assert.That(fail).IsTrue();lease.Dispose();
        }
        // An uncertain SDK release must never reopen workflow behind it.
        await Assert.That(string.Join(",",order)).IsEqualTo("sdk");
    }
}
