namespace OpenList.Media.Endpoints;

/// <summary>
/// Central registration for migrated legacy media-management URLs. No domain handlers
/// live here: a legacy and a canonical call use the same services, validation, locks,
/// confirmation tokens and persisted decisions. Keep the route aliases until client
/// migration is verified; do not copy endpoints or redirect POST requests.
/// </summary>
internal static class LegacyMediaManagementEndpoints
{
    internal static void MapLegacyMediaManagement(this RouteGroupBuilder media)
    {
        var legacy = media.MapGroup("").WithTags("LegacyMediaManagement");
        MediaBridgeEndpoints.MapAssociationRoutes(legacy);
        LibraryProfileEndpoints.MapProfileManagement(legacy);
        CleanupEndpoints.MapCleanupRoutes(legacy.MapGroup("/cleanup"));
        ReviewEndpoints.MapReviewRoutes(legacy, "/review");
        TagEndpoints.MapTagManagement(legacy);
    }
}
