namespace OpenList.Media.Endpoints;

/// <summary>
/// Bridge registration for not-yet-migrated episode and governance routes. Modules own their
/// handlers; association routes are registered only through the canonical management group.
/// </summary>
internal static partial class MediaBridgeEndpoints
{
    internal static void MapMediaBridge(this RouteGroupBuilder g)
    {
        MapEpisodeRoutes(g);
        MapGovernanceRoutes(g);
    }
}
