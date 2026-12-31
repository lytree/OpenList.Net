namespace OpenList.Media.Domain;

/// <summary>Shadow resource identity. A path is an observation, never proof of object continuity.</summary>
public sealed class ResourceCatalogEntry
{
    public Guid Id { get; set; }
    public long StorageId { get; set; }
    public string StorageIdentity { get; set; } = "";
    public string CurrentPath { get; set; } = "";
    // Nullable only when a separately verified absence/replacement frees a path.
    public string? ActivePathDigest { get; set; }
    public long? Size { get; set; }
    public string Availability { get; set; } = "observed";
    public long Revision { get; set; } = 1;
}

/// <summary>Only a driver with proven stable object semantics can register this opaque identity.</summary>
public sealed class ResourceNativeIdentity
{
    public Guid ResourceId { get; set; }
    public string Driver { get; set; } = "";
    public string ScopeDigest { get; set; } = "";
    public string NativeObjectDigest { get; set; } = "";
}

public sealed class ResourceLocationHistory
{
    public Guid OperationId { get; set; }
    public Guid ResourceId { get; set; }
    public string? PreviousPath { get; set; }
    public string CurrentPath { get; set; } = "";
    public string Result { get; set; } = "";
    public DateTimeOffset RecordedAt { get; set; }
}

/// <summary>Discovery is not an association or access grant.</summary>
public sealed class ResourceDiscoveryCandidate
{
    public long LibraryId { get; set; }
    public Guid ResourceId { get; set; }
    public string ScopeDigest { get; set; } = "";
    public long ObservedRevision { get; set; }
    public string Status { get; set; } = "pending";
    public long Revision { get; set; } = 1;
}

/// <summary>Legacy ItemId is authoritative and is not replaced by a graph ID.</summary>
public sealed class MediaWorkOwnership
{
    public long ItemId { get; set; }
    public long? PrimaryLibraryId { get; set; }
    public bool Archived { get; set; }
    public long Revision { get; set; } = 1;
}

public sealed class MediaLibraryItemLink
{
    public long LibraryId { get; set; }
    public long ItemId { get; set; }
    public string Status { get; set; } = "included";
    public int SortOrder { get; set; }
    public long Revision { get; set; } = 1;
}

public sealed class MediaPlaybackUnit
{
    public Guid Id { get; set; }
    public long ItemId { get; set; }
    public string VersionLabel { get; set; } = "";
    public int? Season { get; set; }
    public int? Episode { get; set; }
    public int? Segment { get; set; }
    public long Revision { get; set; } = 1;
}

/// <summary>Legacy FileId remains the deep-link and file-specific preferences key.</summary>
public sealed class MediaFileResourceLink
{
    public long FileId { get; set; }
    public long ItemId { get; set; }
    public Guid UnitId { get; set; }
    public Guid ResourceId { get; set; }
    public long Revision { get; set; } = 1;
}

/// <summary>Explicitly planned library source. This row alone does not grant media access.</summary>
public sealed class MediaLibrarySourceLink
{
    public long LibraryId { get; set; }
    public long ItemId { get; set; }
    public long FileId { get; set; }
    public string Status { get; set; } = "included";
    public long Revision { get; set; } = 1;
}

/// <summary>Shared per-user state only for an explicitly confirmed playback unit.</summary>
public sealed class MediaUnitProgress
{
    public long UserId { get; set; }
    public Guid UnitId { get; set; }
    public long PositionSeconds { get; set; }
    public long? DurationSeconds { get; set; }
    public bool Watched { get; set; }
    public DateTimeOffset? LastPlayedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Revision { get; set; } = 1;
}

/// <summary>Atomic internal operation receipt. Never a playback authorization ticket.</summary>
public sealed class ResourceGraphReceipt
{
    public Guid RequestId { get; set; }
    public long ActorId { get; set; }
    public string Fingerprint { get; set; } = "";
    public string ResultJson { get; set; } = "";
    public DateTimeOffset RecordedAt { get; set; }
}

/// <summary>A durable discovery observation, never a resource, association or permission grant.
/// One row per library + mount configuration + normalized current path. Re-observation increments
/// the revision while the append-only request receipt records earlier explicit observations.</summary>
public sealed class ResourceIntakeQueueEntry
{
    public long Id { get; set; }
    public long LibraryId { get; set; }
    public long StorageId { get; set; }
    public string StorageIdentity { get; set; } = "";
    public string PathDigest { get; set; } = "";
    public string VirtualPath { get; set; } = "";
    public string ObservationDigest { get; set; } = "";
    public string ContextDigest { get; set; } = "";
    public string Origin { get; set; } = "";
    public long? DownloadId { get; set; }
    public long Size { get; set; }
    public string ObservationState { get; set; } = "";
    public string Status { get; set; } = "pending";
    public long Revision { get; set; } = 1;
    public DateTimeOffset ObservedAt { get; set; }
    public Guid LastRequestId { get; set; }
}
