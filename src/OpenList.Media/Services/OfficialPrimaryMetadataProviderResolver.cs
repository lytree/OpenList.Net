using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Providers;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Hosting;

namespace OpenList.Media.Services;

/// <summary>Only the primary authority may obtain a fresh official scraper binding. The current
/// ownership, policy, item revision, full fingerprint and protected/publication checks are shared
/// with the primary write path; every downstream SDK call rechecks them.</summary>
internal sealed class OfficialPrimaryMetadataProviderResolver(
    OpenListDbContext db, PluginHost host, IEnumerable<IMetadataProvider> legacyProviders)
    : IPrimaryMetadataProviderResolver
{
    public async Task<bool> IsKnownSourceAsync(long libraryId, string source, CancellationToken ct)
    {
        if (!OfficialScraperSdkAdapter.SupportedSources.Contains(source, StringComparer.Ordinal)) return false;
        return await db.MediaLibraries.AsNoTracking().AnyAsync(x => x.Id == libraryId, ct);
    }

    public async Task<IReadOnlyList<PrimaryMetadataSourceStatus>?> ListSourcesAsync(long libraryId, CancellationToken ct)
    {
        if (!await db.MediaLibraries.AsNoTracking().AnyAsync(x => x.Id == libraryId, ct)) return null;
        var result = new List<PrimaryMetadataSourceStatus>();
        foreach (var source in OfficialScraperSdkAdapter.SupportedSources)
        {
            ct.ThrowIfCancellationRequested();
            var matches = legacyProviders.Where(p => p.Name == source).Take(2).ToArray();
            var status = matches.Length != 1 ? "unavailable" :
                host.Find("official." + OfficialScraperSdkCatalog.ProviderIdFor(source))?.DispatchAvailable != true ? "disabled" :
                await matches[0].IsConfiguredAsync(ct) ? "configured" : "unconfigured";
            result.Add(new(source, status));
        }
        return result;
    }

    public async Task<IMetadataProvider?> ResolveAsync(PrimaryMetadataProviderContext expected, string source,
        CancellationToken ct)
    {
        if (!OfficialScraperSdkAdapter.SupportedSources.Contains(source, StringComparer.Ordinal)) return null;
        var provider = legacyProviders.Where(p => p.Name == source).Take(2).ToArray();
        if (provider.Length != 1) return null;
        var providerId = OfficialScraperSdkCatalog.ProviderIdFor(source);
        async Task<bool> Validate(CancellationToken cancellationToken)
        {
            var current = await PrimaryMetadataService.CaptureAsync(db, expected.ItemId, cancellationToken);
            return current?.Stamp == new PrimaryMetadataStamp(expected.ItemId, expected.LibraryId,
                expected.OwnershipRevision, expected.PolicyRevision, expected.ItemRevision, expected.ItemFingerprint) &&
                PrimaryMetadataService.Sources(current.Policy).Contains(source, StringComparer.Ordinal) &&
                host.Find("official." + providerId)?.DispatchAvailable == true &&
                await provider[0].IsConfiguredAsync(cancellationToken);
        }
        if (!await Validate(ct)) return null;

        // New request scope on every preview and apply. The SDK holds old settings only on the original
        // provider and can never accept a caller's external settings/credentials/URLs.
        var instance = "primary:" + Guid.NewGuid().ToString("N");
        var context = new PluginInvocationContext { InstanceId = instance,
            ConfigurationRevision = expected.PolicyRevision, CancellationToken = ct };
        try
        {
            var plugin = await host.BindTrustedScraperAsync(providerId,
                () => OfficialScraperSdkCatalog.Bind(providerId, provider, instance, expected.PolicyRevision, Validate),
                context, ct);
            return new OfficialPrimaryMetadataProvider(source, plugin, context, Validate);
        }
        catch (PluginException e) when (e.Kind == PluginErrorKind.TemporarilyUnavailable || e.Kind == PluginErrorKind.NotConfigured)
        {
            // A disabled or restarting source is not a signal to switch to a different provider.
            return null;
        }
    }
}