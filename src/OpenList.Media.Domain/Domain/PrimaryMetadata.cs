namespace OpenList.Media.Domain;

// Explicit opt-in. Missing row means legacy rules, not automatic permission.
public sealed class PrimaryMetadataPolicy
{
    public long LibraryId { get; set; }
    public string Mode { get; set; } = "manual";
    public string SourcesJson { get; set; } = "[]";
    public string Language { get; set; } = "zh-CN";
    public long Revision { get; set; } = 1;
}
public sealed class WorkMetadataRevision
{
    public long ItemId { get; set; }
    public long Revision { get; set; }
    public long AuthorityRevision { get; set; }
    public long PolicyRevision { get; set; }
    public long LibraryId { get; set; }
    public string Provider { get; set; } = "";
    public string ExternalId { get; set; } = "";
    public string MetadataJson { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}
public sealed class WorkMetadataAsset
{
    public long ItemId { get; set; }
    public long Revision { get; set; }
    public string Kind { get; set; } = "";
    public string Source { get; set; } = "";
    public string ContentType { get; set; } = "";
    public string Digest { get; set; } = "";
    public byte[] Bytes { get; set; } = [];
}
public sealed class WorkMetadataOperation
{
    public Guid Id { get; set; }
    public long ActorId { get; set; }
    public long ItemId { get; set; }
    public long LibraryId { get; set; }
    public long OwnershipRevision { get; set; }
    public long PolicyRevision { get; set; }
    public long ItemRevision { get; set; }
    public string Source { get; set; } = "";
    public string ExternalId { get; set; } = "";
    public string CandidateJson { get; set; } = "";
    public string State { get; set; } = "awaiting_confirmation";
    public string? SessionDigest { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public long? AppliedRevision { get; set; }
    public long Revision { get; set; } = 1;
}

public sealed class WorkMetadataSyncTarget
{
    public Guid Id { get; set; }
    public long ItemId { get; set; }
    public Guid ResourceId { get; set; }
    public long ResourceRevision { get; set; }
    public long StorageId { get; set; }
    public string StorageIdentity { get; set; } = "";
    public string Path { get; set; } = "";
    public string PathDigest { get; set; } = "";
    public string Kind { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public long Revision { get; set; } = 1;
}

public sealed class WorkMetadataSyncReceipt
{
    public Guid Id { get; set; }
    public Guid TargetId { get; set; }
    public long ItemId { get; set; }
    public long MetadataRevision { get; set; }
    public long AuthorityRevision { get; set; }
    public long PolicyRevision { get; set; }
    public long TargetRevision { get; set; }
    public string State { get; set; } = "pending";
    public string? ExpectedVersion { get; set; }
    public string? ExpectedDigest { get; set; }
    public string? ActualVersion { get; set; }
    public string? ActualDigest { get; set; }
    public string? DesiredDigest { get; set; }
    public string? Error { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public long Revision { get; set; } = 1;
}
