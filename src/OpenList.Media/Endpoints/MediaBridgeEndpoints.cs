namespace OpenList.Media.Endpoints;

/// <summary>
/// Bridge registration for not-yet-migrated episode and governance routes. Modules own their
/// handlers; association aliases are registered in the dedicated compatibility layer.
/// </summary>
internal static partial class MediaBridgeEndpoints
{
    internal static void MapMediaBridge(this RouteGroupBuilder g)
    {
        MapEpisodeRoutes(g);
        MapGovernanceRoutes(g);
    }
}
