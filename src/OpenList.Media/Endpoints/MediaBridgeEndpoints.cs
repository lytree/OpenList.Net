namespace OpenList.Media.Endpoints;

/// <summary>
/// Compatibility facade for existing media bridge clients. Business modules own their
/// route registration and handlers; management routes are grouped and explicitly authorized.
/// </summary>
internal static partial class MediaBridgeEndpoints
{
    internal static void MapMediaBridge(this RouteGroupBuilder g)
    {
        MapAssociationRoutes(g); // legacy contracts retained
        MapAssociationRoutes(g.MapGroup("/manage/association").WithTags("MediaAssociation").RequireAuthorization("admin"));
        MapEpisodeRoutes(g);
        MapGovernanceRoutes(g);
    }
}
