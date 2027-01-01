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
        var library = manage.MapGroup("/library");
        LibraryManagementEndpoints.MapLibraryManagement(library);
        library.MapLibraryRootDrafts();
        manage.MapGroup("/content-grade").MapContentGradeDrafts();
        MediaBridgeEndpoints.MapAssociationRoutes(manage.MapGroup("/association"));
        LibraryProfileEndpoints.MapProfileManagement(manage.MapGroup("/profile"));
        CleanupEndpoints.MapCleanupRoutes(manage.MapGroup("/cleanup"));
        ReviewEndpoints.MapReviewRoutes(manage.MapGroup("/review"));
        var organize = manage.MapGroup("/organize");
        organize.MapOrganizeOperations();
        organize.MapOrganizeBatches();
        manage.MapGroup("/tasks").MapMediaTaskEndpoints();
        ScrapeManagementEndpoints.MapScrapeManagement(manage.MapGroup("/scrape"));
        manage.MapGroup("/rss").MapRssEndpoints();
        TagEndpoints.MapTagManagement(manage.MapGroup("/tagging"));
        MediaBridgeEndpoints.MapEpisodeRoutes(manage.MapGroup("/episode"));
        MediaBridgeEndpoints.MapGovernanceRoutes(manage.MapGroup("/governance"));
        manage.MapGroup("/catalog").MapCatalogManagement();
        manage.MapResourceGraphManagement();
        manage.MapResourceIntakeCandidates();
        manage.MapPrimaryMetadata();
        manage.MapStandaloneWorks();
        manage.MapStandaloneMetadataGrants();
    }
}
