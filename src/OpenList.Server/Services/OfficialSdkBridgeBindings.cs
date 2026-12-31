using OpenList.Core.Models;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Providers;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Hosting;
using OpenList.Plugin.Scraper;
using OpenList.Plugin.Storage;

namespace OpenList.Server.Services;

/// <summary>
/// Server-side composition for the compiled-in SDK bridges. Callers must supply current
/// authoritative scope and revision checks from the existing mount or media service.
/// No public route can construct a binding, inject credentials, or choose a fallback provider.
/// </summary>
internal sealed class OfficialSdkBridgeBindings(PluginHost host, MountService mount,
    IEnumerable<IMetadataProvider> metadataProviders)
{
    internal Task<IStorageMountSession> OpenStorageAsync(Storage snapshot, long revision, string root,
        Func<CancellationToken, Task<Storage?>> current,
        Func<string, CancellationToken, Task<bool>> authorize, CancellationToken ct = default,
        Func<OfficialStorageWriteAuthorization, CancellationToken, Task<bool>>? authorizeWrite = null)
    {
        var providerId = OfficialStorageSdkCatalog.ProviderIdFor(snapshot.Driver);
        var request = new StorageMountRequest
        {
            RootPath = root,
            Context = new PluginInvocationContext
            {
                InstanceId = $"storage:{snapshot.Id}", ConfigurationRevision = revision, CancellationToken = ct
            }
        };
        return host.OpenTrustedStorageAsync(providerId,
            () => OfficialStorageSdkCatalog.Bind(providerId, mount, snapshot, revision, current, authorize, authorizeWrite), request, ct);
    }

    internal async Task<(IScraperPlugin Plugin, PluginInvocationContext Context)> BindScraperAsync(
        string source, string instanceId, long revision, Func<CancellationToken, Task<bool>> validate,
        IReadOnlyList<string>? trustedHints = null,
        Func<string, CancellationToken, Task<byte[]?>>? trustedCodeArtwork = null, CancellationToken ct = default)
    {
        var providerId = OfficialScraperSdkCatalog.ProviderIdFor(source);
        var context = new PluginInvocationContext
        {
            InstanceId = instanceId, ConfigurationRevision = revision, CancellationToken = ct
        };
        var plugin = await host.BindTrustedScraperAsync(providerId,
            () => OfficialScraperSdkCatalog.Bind(providerId, metadataProviders, instanceId, revision,
                validate, trustedHints, trustedCodeArtwork), context, ct);
        return (plugin, context);
    }
}
