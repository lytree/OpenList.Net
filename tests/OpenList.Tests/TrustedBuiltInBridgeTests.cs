using System.Text.Json;
using OpenList.Core.Models;
using OpenList.Drivers.Local;
using OpenList.Infrastructure.Services;
using OpenList.Media.Providers;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Hosting;
using OpenList.Plugin.Storage;

namespace OpenList.Tests;

public class TrustedBuiltInBridgeTests
{
    [Test]
    public async Task CompiledCatalog_ActualMountedDriver_ScopedDispatch_ExplicitDisableAndRestart()
    {
        var root = Path.Combine(Path.GetTempPath(), "ol-trusted-bridge-" + Guid.NewGuid().ToString("N"));
        var files = Path.Combine(root, "files");
        Directory.CreateDirectory(files);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(files, "one.txt"), "fixture");
            using var mount = new MountService(driverFactory: _ => new LocalDriver());
            var storage = new Storage { Id = 41, Driver = "Local", MountPath = "/fixture",
                Addition = JsonSerializer.Serialize(new { root_folder_path = files }) };
            await mount.LoadAsync(storage);
            var original = mount.FindMountedDriver("/fixture");
            var providerId = OfficialStorageSdkCatalog.ProviderIdFor("Local");
            var pluginId = "official." + providerId;
            var catalog = OfficialStorageSdkCatalog.Manifests().Concat(OfficialScraperSdkCatalog.Manifests()).ToArray();
            var options = new PluginHostOptions { DataDirectory = Path.Combine(root, "data"),
                PreinstalledDirectory = Path.Combine(root, "packages"), TrustedBuiltInManifests = catalog,
                ReservedProviderIds = new HashSet<string>(catalog.SelectMany(m => m.LegacyAliases ?? []), StringComparer.OrdinalIgnoreCase) };
            var state = new PluginStateStore(options);
            PluginHost CreateHost() => new(options, state, new PluginSettingsStore(options));
            var authorized = true;
            var callCount = 0;
            IStoragePlugin Bind()
            {
                ++callCount;
                return OfficialStorageSdkCatalog.Bind(providerId, mount, storage, 1,
                    _ => Task.FromResult<Storage?>(storage), (_, _) => Task.FromResult(authorized));
            }
            var request = new StorageMountRequest { Context = new PluginInvocationContext { InstanceId = "storage:41", ConfigurationRevision = 1 } };
            await using (var host = CreateHost())
            {
                await host.LoadAsync();
                await Assert.That(host.Describe().Count).IsEqualTo(11);
                await Assert.That(host.Find(pluginId)!.Source).IsEqualTo("builtin");
                await Assert.That(host.Find(pluginId)!.DispatchAvailable).IsTrue();
                // Scope-specific bindings cannot be obtained through the unscoped dynamic registry.
                await Assert.That(host.TryGetStorageProvider(providerId, out _)).IsFalse();
                await using var session = await host.OpenTrustedStorageAsync(providerId, Bind, request);
                await Assert.That(host.DispatchActivity.HeldResources).IsEqualTo(1L);
                await using (var stream = await session.OpenReadAsync("/one.txt", null, null, default))
                {
                    await Assert.That(host.DispatchActivity.HeldResources).IsEqualTo(2L);
                    await Assert.That(await host.TryBeginDispatchDrainAsync(TimeSpan.Zero)).IsNull();
                    await Assert.That(stream.ReadByte()).IsGreaterThanOrEqualTo(0);
                }
                await Assert.That(host.DispatchActivity.HeldResources).IsEqualTo(1L);
                await Assert.That((await session.StatAsync("/one.txt", default)).Size).IsEqualTo(7L);
                await Assert.That(ReferenceEquals(original, mount.FindMountedDriver("/fixture"))).IsTrue();
                authorized = false;
                await Assert.ThrowsAsync<PluginException>(async () => { await session.StatAsync("/one.txt", default); });
                authorized = true;
                var installer = new PluginInstaller(host, state, new PluginReceiptStore(options));
                var disable = installer.PreviewAction(pluginId, "disable");
                await Assert.That(disable.Affects.Any(x => x.Contains("SDK"))).IsTrue();
                installer.ConfirmAction(disable.PreviewId, "builtin-disable");
                await Assert.That(host.Find(pluginId)!.DispatchAvailable).IsFalse();
                await Assert.ThrowsAsync<PluginException>(async () => { await session.StatAsync("/one.txt", default); });
                var previousCalls = callCount;
                await Assert.ThrowsAsync<PluginException>(async () => { await host.OpenTrustedStorageAsync(providerId, Bind, request); });
                await Assert.That(callCount).IsEqualTo(previousCalls);
                var enable = installer.PreviewAction(pluginId, "enable");
                installer.ConfirmAction(enable.PreviewId, "builtin-enable");
                await Assert.That(host.Find(pluginId)!.DispatchAvailable).IsFalse();
                await Assert.ThrowsAsync<PluginException>(async () => { await session.StatAsync("/one.txt", default); });
                await Assert.That(File.ReadAllText(Path.Combine(files, "one.txt"))).IsEqualTo("fixture");
            }
            await using (var restarted = CreateHost())
            {
                await restarted.LoadAsync();
                await Assert.That(restarted.Find(pluginId)!.DispatchAvailable).IsTrue();
                await Assert.That(restarted.Find(pluginId)!.PendingVersion).IsNull();
                await using var session = await restarted.OpenTrustedStorageAsync(providerId, Bind, request);
                await Assert.That((await session.ListAsync(new() { ParentPath = "/" }, default)).Entries.Single().Name).IsEqualTo("one.txt");
                var installer = new PluginInstaller(restarted, state, new PluginReceiptStore(options));
                var rejected = false;
                try { installer.PreviewAction(pluginId, "uninstall"); }
                catch (PluginHostException ex) { rejected = ex.Code == PluginHostErrorCode.Conflict; }
                await Assert.That(rejected).IsTrue();
            }
        }
        finally { Directory.Delete(root, true); }
    }
}
