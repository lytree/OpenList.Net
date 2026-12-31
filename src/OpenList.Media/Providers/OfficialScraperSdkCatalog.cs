using OpenList.Media.Domain.Abstractions;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Scraper;

namespace OpenList.Media.Providers;

/// <summary>
/// Official scraper manifest metadata and trusted legacy instance factory. This is not an installable
/// external package; source configuration/credentials stay with the existing media setting service.
/// </summary>
public static class OfficialScraperSdkCatalog
{
    public static string ProviderIdFor(string alias) =>
        OfficialScraperSdkAdapter.SupportedSources.Contains(alias, StringComparer.Ordinal)
            ? "legacy-scraper-" + alias
            : throw PluginErrors.NotSupported("Unknown official scraper alias.");

    public static IReadOnlyList<PluginManifest> Manifests() =>
        OfficialScraperSdkAdapter.SupportedSources.Select(alias => new PluginManifest
        {
            Id = "official." + ProviderIdFor(alias), Version = "1.0.0", SdkRange = ">=1.0.0 <2.0.0",
            TargetFramework = "net10.0", RuntimeIds = ["any"],
            DisplayName = new() { ["en-US"] = alias, ["zh-CN"] = alias },
            Description = new() { ["en-US"] = "Existing official metadata source; read-only SDK bridge, configuration retained in media administration." },
            EntryAssembly = typeof(OfficialScraperSdkAdapter).Assembly.GetName().Name + ".dll",
            EntryType = typeof(OfficialScraperSdkAdapter).FullName!,
            LegacyAliases = [alias],
            Capabilities = [new() { Type = PluginSdk.ScraperCapability, ProviderId = ProviderIdFor(alias), ContractVersion = "1.0", ConfigSchemaVersion = 1 }],
            Settings = []
        }).ToArray();

    public static IScraperPlugin Bind(string providerId, IEnumerable<IMetadataProvider> legacyProviders,
        string instanceId, long revision, Func<CancellationToken, Task<bool>> validate, IReadOnlyList<string>? trustedHints = null,
        Func<string, CancellationToken, Task<byte[]?>>? trustedCodeArtwork = null)
    {
        var alias = OfficialScraperSdkAdapter.SupportedSources.SingleOrDefault(x => ProviderIdFor(x) == providerId)
            ?? throw PluginErrors.NotSupported("Unknown official scraper provider.");
        var matches = legacyProviders.Where(x => x.Name.Equals(alias, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length > 1) throw PluginErrors.Conflict("Official scraper source is registered more than once.");
        if (matches.Length == 0) throw PluginErrors.NotConfigured("Official scraper source is not registered.");
        return new OfficialScraperSdkAdapter(matches[0], instanceId, revision, validate, trustedHints, trustedCodeArtwork ?? (alias == "code" ? OfficialCodeArtworkSdkReader.ReadAsync : null));
    }
}
