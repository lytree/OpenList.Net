namespace OpenList.Media.Domain.Abstractions;

/// <summary>Current primary authority proof passed to a trusted host-scoped metadata resolver.
/// This is not a portable permission token; the host independently verifies authority and plugin instance.</summary>
public sealed record PrimaryMetadataProviderContext(long ItemId, long LibraryId, long OwnershipRevision,
    long PolicyRevision, long ItemRevision, string ItemFingerprint);

/// <summary>Local configuration status only; not a connection or work authorization check.</summary>
public sealed record PrimaryMetadataSourceStatus(string Source, string Status);

/// <summary>Resolve only a selected, known source. Null means unavailable; callers must never silently
/// fall back to a legacy provider when a trusted resolver is registered. Artwork identifiers returned
/// by IMetadataProvider are stable descriptions, while any SDK read ticket remains fresh and local
/// to the provider object on the current request.</summary>
public interface IPrimaryMetadataProviderResolver
{
    Task<IMetadataProvider?> ResolveAsync(PrimaryMetadataProviderContext context, string source, CancellationToken ct);
    Task<bool> IsKnownSourceAsync(long libraryId, string source, CancellationToken ct);
    // Optional display-only catalog; no dispatch, credentials, or external requests.
    Task<IReadOnlyList<PrimaryMetadataSourceStatus>?> ListSourcesAsync(long libraryId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PrimaryMetadataSourceStatus>?>(null);
}
