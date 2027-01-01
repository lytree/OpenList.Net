using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Event;
using OpenList.Plugin.Hosting;
using OpenList.Plugin.Sample.OfflineCapabilities;

// Test executable only. Parent creates a fresh synthetic root, child is
// allowed to operate only on a sibling root with this fixture prefix.
const string Prefix = "OpenListLocalMaintenanceFixture-";
const string EventId = "synthetic-local-crash";
var intent = new string('A',64);
string TempRoot() => Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
void Assert(bool condition,string message) { if(!condition) throw new InvalidOperationException(message); }
async Task<PluginHost> NewHost(string root,PluginWorkflowMaintenanceGate gate)
{
    var options = new PluginHostOptions { DataDirectory=Path.Combine(root,"data"),
        PreinstalledDirectory=Path.Combine(root,"packages"), PrototypeWorkflowMaintenance=gate };
    var host = new PluginHost(options,new PluginStateStore(options),new PluginSettingsStore(options));
    await host.LoadAsync();
    Assert(host.Find("sample.offline-capabilities")?.Status==PluginRuntimeStatus.Loaded,"Fixture provider not loaded");
    return host;
}
if(args.Length==2 && args[0]=="child")
{
    var root=Path.GetFullPath(args[1]);
    if(!string.Equals(Path.GetDirectoryName(root),TempRoot(),OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal) ||
        !Path.GetFileName(root).StartsWith(Prefix,StringComparison.Ordinal) || !Directory.Exists(root))
        return 2;
    var gate=new PluginWorkflowMaintenanceGate();
    await using var host=await NewHost(root,gate);
    var runtime=new PluginWorkflowRuntime(host);
    var evt=runtime.RecordEvent(new PluginEvent(EventId,PluginEventType.ResourceDiscovered,1,
        DateTimeOffset.UtcNow,"resource-fixture","work-fixture",1,EventId,null));
    var binding=runtime.CaptureResourceEventProposalBinding("offline","default");
    var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    async Task<bool> Pending(CancellationToken _)
    { entered.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan); return true; }
    var pending=runtime.DeliverResourceEventProposalOnceAsync(EventId,binding,intent,Pending);
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(10)); // durable Unknown precedes callback
    var coordinator=PluginLocalMaintenanceCoordinator.TryBeginAsync(host,gate,TimeSpan.FromMinutes(4));
    Assert(gate.Activity.Closed && !host.DispatchActivity.AdmissionClosed && !coordinator.IsCompleted,
        "Old claim must keep workflow phase waiting without closing SDK");
    Console.WriteLine("CLAIMED "+Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(binding)));
    await Console.Out.FlushAsync();
    await pending; // Parent intentionally kills own child, never completed.
    return 3;
}
if(args.Length!=0)return 2;
var sandbox=Directory.CreateDirectory(Path.Combine(TempRoot(),Prefix+Guid.NewGuid().ToString("N"))).FullName;
Process? child=null;
try
{
    var package=Directory.CreateDirectory(Path.Combine(sandbox,"packages","sample","offline")).FullName;
    var assembly=typeof(OfflineCapabilitiesPlugin).Assembly.Location;
    File.Copy(assembly,Path.Combine(package,Path.GetFileName(assembly)));
    var manifest=new {id="sample.offline-capabilities",version="1.0.0",displayName=new Dictionary<string,string>{{"en-US","Synthetic local crash probe"}},
        sdkRange=">=1.1.0 <2.0.0",targetFramework="net10.0",runtimeIds=new[]{"any"},entryAssembly=Path.GetFileName(assembly),
        entryType=typeof(OfflineCapabilitiesPlugin).FullName,capabilities=new[]{"subtitle","download","preview","notification","event"}
            .Select(type=>new {type,providerId="offline",contractVersion="1.0",configSchemaVersion=1}),settings=Array.Empty<object>()};
    File.WriteAllText(Path.Combine(package,"plugin.json"),JsonSerializer.Serialize(manifest));
    var executable=Environment.ProcessPath ?? throw new InvalidOperationException("Missing process path");
    var start=new ProcessStartInfo(executable){UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,CreateNoWindow=true};
    if(Path.GetFileNameWithoutExtension(executable).Equals("dotnet",StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
    start.ArgumentList.Add("child");start.ArgumentList.Add(sandbox);
    child=Process.Start(start)??throw new InvalidOperationException("Cannot start synthetic child");
    var ready=await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(25));
    Assert(ready?.StartsWith("CLAIMED ",StringComparison.Ordinal)==true,"Child did not reach durable Claim / local coordination wait");
    var recorded=JsonSerializer.Deserialize<ResourceEventProposalBinding>(Convert.FromBase64String(ready![8..]))!;
    var attemptPath=Directory.EnumerateFiles(Path.Combine(sandbox,"data","workflow-journal","operations"),"*.json").Single();
    var original=File.ReadAllBytes(attemptPath);
    var attempt=JsonSerializer.Deserialize<WorkflowRow>(original)!;
    Assert(attempt.Status==JournalStatus.Unknown && attempt.Attempts==1,"Expected one durable Unknown row");
    child.Kill();await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
    Assert(child.ExitCode!=0,"Expected abrupt process exit");
    Console.WriteLine("PASS actual child killed during durable Unknown and coordinator wait");
    Assert(File.ReadAllBytes(attemptPath).SequenceEqual(original),"Unknown row changed after kill");
    var freshGate=new PluginWorkflowMaintenanceGate();
    await using(var host=await NewHost(sandbox,freshGate))
    {
        var runtime=new PluginWorkflowRuntime(host);
        var before=runtime.ReadResourceEventProposalOnce(EventId,recorded,intent);
        Assert(before.State==PluginOperationState.Unknown && before.Attempts==1,"Unknown not preserved after restart");
        using(var local=await PluginLocalMaintenanceCoordinator.TryBeginAsync(host,freshGate,TimeSpan.Zero) ??
            throw new InvalidOperationException("Fresh process local prototype not acquired"))
        {
            Assert(!local.CanSealBackup&&!local.IsGlobalFreeze&&!local.HasNativeRootFence,"Fresh local drain falsely authorized recovery");
        }
        int calls=0;
        var replay=await runtime.DeliverResourceEventProposalOnceAsync(EventId,recorded,intent,_=>{calls++;return Task.FromResult(true);});
        Assert(replay.State==PluginOperationState.Unknown && replay.Attempts==1 && calls==0,"Unknown claim replayed");
        Assert(File.ReadAllBytes(attemptPath).SequenceEqual(original),"Unknown journal evidence was modified");
    }
    Console.WriteLine("PASS new gate/host does not reissue old Unknown; local token cannot authorize restore");
    Console.WriteLine("TOTAL 2 passed; 0 failed; no cross-process maintenance persistence or freeze permission");
    return 0;
}
finally
{
    if(child is not null)
    {
        if(!child.HasExited)child.Kill();
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        child.Dispose();
    }
    try { Directory.Delete(sandbox,recursive:true); } catch(IOException) { } catch(UnauthorizedAccessException) { }
}
