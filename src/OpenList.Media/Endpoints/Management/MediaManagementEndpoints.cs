namespace OpenList.Media.Endpoints;

/// <summary>
/// Canonical administrator API. Each module registers relative routes on its own group.
/// Public browsing, playback and protocol endpoints remain outside management.
/// </summary>
internal static class MediaManagementEndpoints
{
    internal static void MapMediaManagement(this RouteGroupBuilder media)
    {
        var manage = media.MapGroup("/manage").RequireAuthorization("admin").WithTags("MediaManagement");
        LibraryManagementEndpoints.MapLibraryManagement(manage.MapGroup("/library"));
        MediaBridgeEndpoints.MapAssociationRoutes(manage.MapGroup("/association"));
        LibraryProfileEndpoints.MapProfileManagement(manage.MapGroup("/profile"));
        CleanupEndpoints.MapCleanupRoutes(manage.MapGroup("/cleanup"));
        ReviewEndpoints.MapReviewRoutes(manage.MapGroup("/review"));
        TagEndpoints.MapTagManagement(manage.MapGroup("/tagging"));
    }
}
