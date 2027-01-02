using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Backup;

/// <summary>
/// Narrow cross-assembly historical-consistency check. The caller must supply
/// the complete scoped inventory and independently authenticate and verify all
/// current authority. This boolean is not an authorization, asset or grant.
/// </summary>
public static class StandaloneProviderHistoryValidation
{
    public static bool VerifyFirstApplication(MediaItem item, long historicalActorId,
        IReadOnlyList<WorkMetadataRevision> history, IReadOnlyList<ResourceGraphReceipt> receipts,
        IReadOnlyList<StandaloneProviderTextEvent> events)
        => StandaloneProviderHistoryVerifier.VerifyFirstApplication(item, historicalActorId, history, receipts, events);

    public static string? CompletedMixedHistoryDigest(MediaItem item, long historicalActorId,
        IReadOnlyList<WorkMetadataRevision> history, IReadOnlyList<ResourceGraphReceipt> receipts,
        IReadOnlyList<StandaloneProviderTextEvent> events)
        => StandaloneProviderHistoryVerifier.CompletedMixedHistoryDigest(item, historicalActorId, history, receipts, events);
}
