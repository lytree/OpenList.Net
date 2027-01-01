using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using OpenList.Plugin.Hosting;

// Standalone synthetic process proof: creates only a new temporary fixture
// directory, never accepts a user-supplied production directory.
if (args.Length == 3 && args[0] == "child")
{
    var anchor = JsonSerializer.Deserialize<PluginRootFenceAnchor>(args[1])!;
    try
    {
        using var lease = await PluginRootFence.AcquireForFixtureAsync(anchor, anchor.Path, TimeSpan.FromMilliseconds(250));
        if (args[2] == "maintenance") lease.BeginMaintenance();
        Console.WriteLine($"HELD {lease.Generation}");
        await Console.Out.FlushAsync();
        await Console.In.ReadLineAsync();
        return 0;
    }
    catch (PluginHostException) { Console.WriteLine("DENIED"); return 23; }
}
if (args.Length != 0) return 2;
var sandbox = Path.Combine(Path.GetTempPath(), "OpenListRootFenceFixture-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(sandbox);
var count = 0;
void Pass(string name) { count++; Console.WriteLine($"PASS {name}"); }
void Assert(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
async Task Denied(Func<Task> action)
{
    try { await action(); }
    catch (PluginHostException e) when (e.Code == PluginHostErrorCode.Unavailable) { return; }
    throw new InvalidOperationException("Expected fail-closed rejection.");
}
string NewRoot(string name) => Directory.CreateDirectory(Path.Combine(sandbox, name)).FullName;
Task<PluginRootFence> Acquire(PluginRootFenceAnchor a, string? path = null, int ms = 100) =>
    PluginRootFence.AcquireForFixtureAsync(a, path ?? a.Path, TimeSpan.FromMilliseconds(ms));
async Task DenyClaim(PluginRootFenceAnchor a, string? path = null) =>
    await Denied(async () => { using var lease = await Acquire(a, path); });
Process Child(PluginRootFenceAnchor a, string mode)
{
    var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Missing process path");
    var start = new ProcessStartInfo(executable)
    {
        UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
        RedirectStandardError = true, CreateNoWindow = true
    };
    if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
    start.ArgumentList.Add("child"); start.ArgumentList.Add(JsonSerializer.Serialize(a)); start.ArgumentList.Add(mode);
    return Process.Start(start) ?? throw new InvalidOperationException("Cannot create fixture child");
}
async Task<string?> Line(Process p) => await p.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
async Task Exit(Process p) => await p.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
async Task KillOnlyFixture(Process p)
{
    if (!p.HasExited) p.Kill();
    await Exit(p);
}
async Task DeniedChild(PluginRootFenceAnchor a)
{
    using var p = Child(a, "running");
    try { Assert(await Line(p) == "DENIED", "Child admitted unexpectedly"); await Exit(p); Assert(p.ExitCode == 23, "Child exit"); }
    finally { await KillOnlyFixture(p); }
}
try
{
    var absent = Path.Combine(sandbox, "absent");
    await Denied(() => Task.Run(() => new PluginStateStore(new PluginHostOptions
    { DataDirectory = absent, RequirePrototypeRootFence = true })));
    Assert(!Directory.Exists(absent), "Denied state constructor created data");
    await Denied(() => Task.Run(() => new PluginReceiptStore(new PluginHostOptions
    { DataDirectory = absent, RequirePrototypeRootFence = true })));
    Assert(!Directory.Exists(absent), "Denied receipt constructor created data");
    Pass("missing lease denies state/receipt construction before root creation");

    var old = NewRoot("old"); var marker = Path.Combine(old, "pending-deletions.txt");
    File.WriteAllText(marker, "synthetic-old-evidence");
    await Denied(() => Task.Run(() => PluginRootFence.ProvisionEmptyFixture(old)));
    Assert(File.ReadAllText(marker) == "synthetic-old-evidence", "Old evidence changed");
    Pass("nonempty root cannot be silently enrolled");

    var root = NewRoot("root");
    PluginRootFenceAnchor a;
    try { a = PluginRootFence.ProvisionEmptyFixture(root); }
    catch (PluginHostException e) when (e.Code == PluginHostErrorCode.Unavailable)
    {
        // Unsupported native FS is a tested deny, not positive lease proof.
        Console.WriteLine("UNSUPPORTED_NATIVE_ROOT_REJECTED; positive process tests NOT RUN");
        Console.WriteLine($"TOTAL {count} positive ancillary tests; native filesystem rejection only");
        return 77;
    }
    await DenyClaim(a with { RootId = "wrong" });
    await DenyClaim(a with { LockId = "wrong" });
    await DenyClaim(a with { Nonce = Guid.NewGuid().ToString("N") });
    await DenyClaim(a, Path.Combine(root, "..", Path.GetFileName(root)));
    await DenyClaim(a, NewRoot("different"));
    Pass("trusted original pin/root/path aliases are required");

    // Child must hold the real OS file handle before another independent
    // process and this process try the same lease.
    using (var holder = Child(a, "running"))
    {
        try
        {
            Assert(await Line(holder) == "HELD 1", "First independent process not admitted");
            var watch = Stopwatch.StartNew();
            await DenyClaim(a);
            Assert(watch.Elapsed >= TimeSpan.FromMilliseconds(70), "Contention did not honor timeout");
            await DeniedChild(a);
            using var canceled = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            try { using var unexpected = await PluginRootFence.AcquireForFixtureAsync(a, root,
                TimeSpan.FromSeconds(4), canceled.Token); throw new InvalidOperationException("Cancellation admitted"); }
            catch (OperationCanceledException) { }
            Pass("two independent processes contend; timeout and cancellation stay closed");
            await KillOnlyFixture(holder);
            await DeniedChild(a); await DenyClaim(a);
            Pass("real running process crash releases OS handle but never reopens generation");
        }
        finally { await KillOnlyFixture(holder); }
    }

    var maint = NewRoot("maintenance"); var m = PluginRootFence.ProvisionEmptyFixture(maint);
    using (var holder = Child(m, "maintenance"))
    {
        try
        {
            Assert(await Line(holder) == "HELD 2", "Maintenance intent not durable");
            await KillOnlyFixture(holder);
            await DeniedChild(m); await DenyClaim(m);
            Assert(File.ReadAllText(Path.Combine(maint, ".openlist-root-fence-v1")).Contains("2|maintenance|"), "Intention missing");
            Pass("maintenance generation survives abrupt independent process exit");
        }
        finally { await KillOnlyFixture(holder); }
    }

    var stateRoot = NewRoot("state"); var s = PluginRootFence.ProvisionEmptyFixture(stateRoot);
    using (var lease = await Acquire(s))
    {
        var options = new PluginHostOptions { DataDirectory = stateRoot,
            PreinstalledDirectory = NewRoot("empty-packages"), RequirePrototypeRootFence = true, PrototypeRootFence = lease };
        var store = new PluginStateStore(options);
        var evidence = Path.Combine(stateRoot, "pending-deletions.txt");
        File.WriteAllText(evidence, "synthetic-legacy-sentinel");
        var malformed = Path.Combine(stateRoot, "plugins-state.json");
        File.WriteAllText(malformed, "synthetic-malformed-pending-lifecycle");
        await Denied(() => Task.Run(() => store.RecoverPendingLifecycle()));
        var settings = new PluginSettingsStore(options);
        await Denied(() => settings.ReadAsync("synthetic", "default"));
        Assert(!Directory.Exists(Path.Combine(stateRoot, "settings")) &&
            !Directory.Exists(Path.Combine(stateRoot, ".settings-keys")), "Denied settings access created data");
        await Denied(() => Task.Run(() => new PluginReceiptStore(options)));
        await using (var host = new PluginHost(options, store, settings))
        {
            await Denied(() => Task.Run(() => new PluginInstaller(host, store, null!)));
            await host.LoadAsync();
            Assert(host.IsLoaded && host.StorageProviders.Count == 0 && host.ScraperProviders.Count == 0, "Prototype activated host");
        }
        Assert(File.ReadAllText(evidence) == "synthetic-legacy-sentinel", "Legacy evidence changed");
        Assert(File.ReadAllText(malformed) == "synthetic-malformed-pending-lifecycle", "Malformed lifecycle changed");
        Assert(!lease.CanSealBackup, "Lease falsely authorizes seal");
        lease.BeginMaintenance();
        Assert(lease.Generation == 2, "Wrong generation");
        await Denied(() => Task.Run(() => store.Load()));
        await Denied(() => Task.Run(() => new PluginStateStore(options)));
        Pass("state constructor and recovery deny, maintenance blocks further state access, no activation or cleanup");
    }
    await DenyClaim(s);
    Pass("normal cooperative disposal is not permission to restart");

    var corrupt = NewRoot("corrupt"); var c = PluginRootFence.ProvisionEmptyFixture(corrupt);
    File.AppendAllText(Path.Combine(corrupt, ".openlist-root-fence-v1"), "partial");
    await DenyClaim(c);
    Assert(File.ReadAllText(Path.Combine(corrupt, ".openlist-root-fence-v1")).EndsWith("partial"), "Partial journal repaired");
    Pass("partial append remains immutable evidence and denies startup");

    var replaced = NewRoot("replaced"); var pin = PluginRootFence.ProvisionEmptyFixture(replaced);
    var original = Path.Combine(sandbox, "original");
    Directory.Move(replaced, original);
    Directory.CreateDirectory(replaced);
    File.Copy(Path.Combine(original, ".openlist-root-fence-v1"), Path.Combine(replaced, ".openlist-root-fence-v1"));
    await DenyClaim(pin);
    await DenyClaim(pin, original);
    Pass("root replacement/copy and alternate original pathname denied");

    var faultRoot = NewRoot("fault-latch"); var fault = PluginRootFence.ProvisionEmptyFixture(faultRoot);
    using (var lease = await Acquire(fault))
    {
        await Denied(() => Task.Run(() => lease.RequireRunning(NewRoot("wrong-runtime-root"))));
        await Denied(() => Task.Run(() => lease.RequireRunning(faultRoot)));
    }
    await DenyClaim(fault);
    Pass("wrong live root permanently latches lease closed");
    var fileRoot = NewRoot("lock-replacement"); var f = PluginRootFence.ProvisionEmptyFixture(fileRoot);
    var fenceFile = Path.Combine(fileRoot, ".openlist-root-fence-v1");
    var oldFile = fenceFile + ".original";
    File.Move(fenceFile, oldFile);
    File.Copy(oldFile, fenceFile);
    await DenyClaim(f);
    Pass("same root copied replacement lock inode cannot impersonate anchor");

    var linkRoot = NewRoot("link-target"); var l = PluginRootFence.ProvisionEmptyFixture(linkRoot);
    var link = Path.Combine(sandbox, "symbolic-alias");
    bool linkCreated = false;
    try { Directory.CreateSymbolicLink(link, linkRoot); linkCreated = true; }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
    { Console.WriteLine("SYMLINK_ALIAS_NOT_RUN (platform privilege unavailable)"); }
    if (linkCreated)
    {
        try { await Denied(() => Task.Run(() => PluginRootFence.ProvisionEmptyFixture(link))); await DenyClaim(l, link);
            Pass("actual symbolic-directory alias refused without following"); }
        finally { Directory.Delete(link); }
    }

    Console.WriteLine($"TOTAL {count} passed; 0 failed; no global freeze or restoration permission");
    return 0;
}
finally
{
    // Only the uniquely created synthetic fixture is touched. This process
    // owns every child it started; all child handles have been joined.
    try { Directory.Delete(sandbox, recursive: true); } catch (IOException) { }
}
