using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Subtitle;
using OpenList.Plugin.Download;
using OpenList.Plugin.Preview;
using OpenList.Plugin.Notification;
using OpenList.Plugin.Event;

namespace OpenList.Plugin.Hosting;

public sealed partial class PluginHost
{
    // Both capability type and provider ID participate: two different capability
    // namespaces may share an ID, but duplicate registrations of one type cannot.
    private readonly Dictionary<string, ExtraPluginProvider> _extraProviders = new(StringComparer.OrdinalIgnoreCase);
    private static string Key(string type, string providerId) => type + ":" + providerId;

    private static readonly (string Type, Type Contract)[] ExtraContracts =
    [
        (PluginSdk.SubtitleCapability, typeof(ISubtitlePlugin)),
        (PluginSdk.DownloadCapability, typeof(IDownloadPlugin)),
        (PluginSdk.PreviewCapability, typeof(IPreviewPlugin)),
        (PluginSdk.NotificationCapability, typeof(INotificationPlugin)),
        (PluginSdk.EventCapability, typeof(IEventHandlerPlugin)),
    ];

    internal string? RegisteredExtraOwner(string type, string providerId) =>
        _extraProviders.TryGetValue(Key(type, providerId), out var provider) ? provider.PluginId : null;

    private static (string Code, string Message)? CheckExtraImplementation(PluginManifest manifest, IOpenListPlugin instance)
    {
        foreach (var (type, contract) in ExtraContracts)
        {
            var declared = manifest.Capabilities.Any(c => c.Type.Equals(type, StringComparison.OrdinalIgnoreCase));
            var implements = contract.IsInstanceOfType(instance);
            if (declared && !implements)
                return ("capability.notImplemented", $"Declared capability '{type}' is not implemented.");
            if (!declared && implements)
                return ("capability.undeclared", $"Implemented capability '{type}' is absent from the manifest.");
        }
        return null;
    }

    private void RegisterExtra(PluginCapabilityManifest capability, LoadedPlugin loaded)
    {
        var d = loaded.Descriptor;
        var id = capability.ProviderId;
        ExtraPluginProvider? provider = capability.Type.ToLowerInvariant() switch
        {
            PluginSdk.SubtitleCapability => new PluginSubtitleProvider(this, d, id, (ISubtitlePlugin)loaded.Instance),
            PluginSdk.DownloadCapability => new PluginDownloadProvider(this, d, id, (IDownloadPlugin)loaded.Instance),
            PluginSdk.PreviewCapability => new PluginPreviewProvider(this, d, id, (IPreviewPlugin)loaded.Instance),
            PluginSdk.NotificationCapability => new PluginNotificationProvider(this, d, id, (INotificationPlugin)loaded.Instance),
            PluginSdk.EventCapability => new PluginEventProvider(this, d, id, (IEventHandlerPlugin)loaded.Instance),
            _ => null
        };
        if (provider is not null) _extraProviders.Add(Key(capability.Type, id), provider);
    }
    private bool TryGetExtra<T>(string type, string providerId, out T provider) where T : ExtraPluginProvider
    {
        if (_extraProviders.TryGetValue(Key(type, providerId), out var found) && found is T typed && typed.DispatchAvailable)
        {
            provider = typed;
            return true;
        }
        provider = null!;
        return false;
    }
    public bool TryGetSubtitleProvider(string providerId, out PluginSubtitleProvider provider) =>
        TryGetExtra(PluginSdk.SubtitleCapability, providerId, out provider);
    public bool TryGetDownloadProvider(string providerId, out PluginDownloadProvider provider) =>
        TryGetExtra(PluginSdk.DownloadCapability, providerId, out provider);
    public bool TryGetPreviewProvider(string providerId, out PluginPreviewProvider provider) =>
        TryGetExtra(PluginSdk.PreviewCapability, providerId, out provider);
    public bool TryGetNotificationProvider(string providerId, out PluginNotificationProvider provider) =>
        TryGetExtra(PluginSdk.NotificationCapability, providerId, out provider);
    public bool TryGetEventProvider(string providerId, out PluginEventProvider provider) =>
        TryGetExtra(PluginSdk.EventCapability, providerId, out provider);
}
