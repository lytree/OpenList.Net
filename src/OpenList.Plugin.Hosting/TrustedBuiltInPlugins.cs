using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Storage;
using OpenList.Plugin.Scraper;
namespace OpenList.Plugin.Hosting;

/// <summary>Host-compiled bridge manifests and per-authorized binding; never disk packages.</summary>
public sealed partial class PluginHost
{
    private readonly Dictionary<string, PluginManifest> _trustedBuiltIns = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PluginDescriptor> _trustedLoaded = new(StringComparer.OrdinalIgnoreCase);

    private void RegisterTrustedBuiltIns(IEnumerable<PluginManifest> manifests)
    {
        foreach (var supplied in manifests)
        {
            var manifest = System.Text.Json.JsonSerializer.Deserialize<PluginManifest>(
                System.Text.Json.JsonSerializer.Serialize(supplied))!;
            if (!manifest.Id.StartsWith("official.", StringComparison.Ordinal) ||
                manifest.Capabilities.Count != 1 || manifest.Settings is { Count: > 0 } ||
                manifest.Capabilities[0].Type is not (PluginSdk.StorageCapability or PluginSdk.ScraperCapability) ||
                PluginManifestValidator.ValidateStructure(manifest).Any(i => i.IsError) ||
                PluginManifestValidator.ValidateCompatibility(manifest, _options, true).Any(i => i.IsError) ||
                _trustedBuiltIns.ContainsKey(manifest.Id) ||
                TrustedProviderOwner(manifest.Capabilities[0].Type, manifest.Capabilities[0].ProviderId) is not null)
                throw new PluginHostException(PluginHostErrorCode.Incompatible, "Invalid trusted built-in plugin registration.");
            _trustedBuiltIns.Add(manifest.Id, manifest);
        }
    }

    private string? TrustedProviderOwner(string type, string providerId)
        => _trustedBuiltIns.Values.FirstOrDefault(m => m.Capabilities.Any(c =>
            c.Type.Equals(type, StringComparison.OrdinalIgnoreCase) &&
            c.ProviderId.Equals(providerId, StringComparison.OrdinalIgnoreCase)))?.Id;

    private void LoadTrustedBuiltIns(PluginStateDocument state)
    {
        foreach (var manifest in _trustedBuiltIns.Values)
        {
            state.Plugins.TryGetValue(manifest.Id, out var entry);
            var enabled = entry?.Enabled ?? true;
            if (!enabled)
            {
                _pending.Add(BuildDescriptor(manifest, "builtin", true, false, null, state,
                    PluginRuntimeStatus.Disabled, null, null, "", true));
                continue;
            }
            if (entry?.DesiredVersion is { } wanted && wanted != manifest.Version)
            {
                _pending.Add(BuildDescriptor(manifest, "builtin", true, true, null, state,
                    PluginRuntimeStatus.Incompatible, "builtin.version", "Built-in bridge version is unavailable.", "", true));
                continue;
            }
            _trustedLoaded.Add(manifest.Id, BuildDescriptor(manifest, "builtin", true, true,
                manifest.Version, state, PluginRuntimeStatus.Loaded, null, null, "", true));
        }
        // Only a fresh host load clears pending re-enable for a compiled-in version.
        var applied = _trustedLoaded.Values.Where(d => state.Plugins.TryGetValue(d.Id, out var e)
            && (e.ActiveVersion != d.Version || e.PendingVersion != null)).ToArray();
        if (applied.Length != 0)
            _stateStore.Mutate(doc =>
            {
                foreach (var d in applied)
                    if (doc.Plugins.TryGetValue(d.Id, out var e) && e.Enabled &&
                        (e.DesiredVersion is null || e.DesiredVersion == d.Version))
                    {
                        e.ActiveVersion = d.Version;
                        e.PendingVersion = null;
                    }
            });
    }

    private PluginDescriptor GetTrustedBinding(string type, string providerId)
    {
        var id = TrustedProviderOwner(type, providerId);
        if (!_loadedOnce || id is null || !_trustedLoaded.TryGetValue(id, out var descriptor) ||
            !IsDispatchAvailable(descriptor))
            throw new PluginException(PluginErrorKind.TemporarilyUnavailable, "Trusted SDK bridge is not available; no legacy fallback was selected.", retryable: false);
        return descriptor;
    }

    private static void ValidateTrustedContext(PluginInvocationContext context)
    {
        if (string.IsNullOrWhiteSpace(context.InstanceId) || context.ConfigurationRevision <= 0 ||
            context.Settings.Count != 0)
            throw PluginErrors.InvalidRequest("An authorized legacy binding and revision are required.");
    }

    /// <summary>The owning service must authorize and bind the precise mount before invocation.
    /// No caller-provided plugin settings are interpreted; retained sessions share the dispatch gate.</summary>
    public async Task<IStorageMountSession> OpenTrustedStorageAsync(string providerId,
        Func<IStoragePlugin> bindAuthorized, StorageMountRequest request, CancellationToken ct = default)
    {
        ValidateTrustedContext(request.Context);
        var descriptor = GetTrustedBinding(PluginSdk.StorageCapability, providerId);
        return await DispatchAsync(descriptor, async () =>
        {
            var instance = bindAuthorized();
            instance.Initialize(new PluginEnvironment(descriptor.Id, descriptor.Version!,
                new PluginHostServices(_loggerFactory, descriptor.Id, TimeProvider.System)));
            var session = await instance.OpenMountAsync(request, ct);
            try { return GuardedStorageSession.Wrap(this, descriptor, session); }
            catch { await session.DisposeAsync(); throw; }
        }, ct);
    }

    /// <summary>A per-authorized-source instance; never a second legacy provider registration.</summary>
    public async Task<IScraperPlugin> BindTrustedScraperAsync(string providerId,
        Func<IScraperPlugin> bindAuthorized, PluginInvocationContext context, CancellationToken ct = default)
    {
        ValidateTrustedContext(context);
        var descriptor = GetTrustedBinding(PluginSdk.ScraperCapability, providerId);
        return await DispatchAsync<IScraperPlugin>(descriptor, () =>
        {
            var instance = bindAuthorized();
            instance.Initialize(new PluginEnvironment(descriptor.Id, descriptor.Version!,
                new PluginHostServices(_loggerFactory, descriptor.Id, TimeProvider.System)));
            return Task.FromResult<IScraperPlugin>(new GuardedScraper(this, descriptor, instance));
        }, ct);
    }
}
