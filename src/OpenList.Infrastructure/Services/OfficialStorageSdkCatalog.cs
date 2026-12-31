using OpenList.Core.Models;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Storage;

namespace OpenList.Infrastructure.Services;

/// <summary>
/// Trusted in-process official storage registrations. Manifest data is for host catalog/compatibility
/// validation, not for installation or reflection activation. The host must explicitly create a
/// per-mount binding after authorizing the current storage and must not create a second legacy mount.
/// </summary>
public static class OfficialStorageSdkCatalog
{
    public static string ProviderIdFor(string legacyAlias)
    {
        var alias = OfficialStorageSdkBridge.SupportedDrivers.FirstOrDefault(
            x => x.Equals(legacyAlias, StringComparison.OrdinalIgnoreCase))
            ?? throw PluginErrors.NotSupported("Unknown official storage alias.");
        return "legacy-storage-" + alias.ToLowerInvariant();
    }

    public static IReadOnlyList<PluginManifest> Manifests() =>
        OfficialStorageSdkBridge.SupportedDrivers.Select(alias => new PluginManifest
        {
            Id = "official." + ProviderIdFor(alias), Version = "1.0.0", SdkRange = ">=1.0.0 <2.0.0",
            TargetFramework = "net10.0", RuntimeIds = ["any"],
            DisplayName = new() { ["en-US"] = alias, ["zh-CN"] = alias },
            Description = new() { ["en-US"] = "Existing official driver; read-only SDK bridge, configuration retained in storage administration." },
            EntryAssembly = typeof(OfficialStorageSdkBridge).Assembly.GetName().Name + ".dll",
            EntryType = typeof(OfficialStorageSdkBridge).FullName!,
            LegacyAliases = [alias],
            Capabilities = [new() { Type = PluginSdk.StorageCapability, ProviderId = ProviderIdFor(alias), ContractVersion = "1.0", ConfigSchemaVersion = 1 }],
            Settings = []
        }).ToArray();

    public static IStoragePlugin Bind(string providerId, MountService mount, Storage storage, long revision,
        Func<CancellationToken, Task<Storage?>> current, Func<string, CancellationToken, Task<bool>> authorize,
        Func<OfficialStorageWriteAuthorization, CancellationToken, Task<bool>>? authorizeWrite = null)
    {
        if (providerId != ProviderIdFor(storage.Driver))
            throw PluginErrors.Conflict("Official storage provider alias does not match the mount.");
        return new OfficialStorageSdkBridge(mount, storage, revision, current, authorize, authorizeWrite);
    }
}
