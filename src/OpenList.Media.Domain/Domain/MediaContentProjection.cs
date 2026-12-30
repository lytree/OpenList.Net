namespace OpenList.Media.Domain;

/// <summary>Latest explicitly saved analysis of a draft. Not an active publication or access grant.</summary>
public sealed class MediaContentProjection
{
    public long LibraryId { get; set; }
    public string ProjectionId { get; set; } = "";
    public long DraftRevision { get; set; }
    public long OwnerId { get; set; }
    public string Fingerprint { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public int ItemCount { get; set; }
    public int FileCount { get; set; }
    public int PublicItems { get; set; }
    public int AuthenticatedItems { get; set; }
    public int BlockedItems { get; set; }
}

/// <summary>An exact indexed candidate. FileId 0 means the conservative whole-item candidate.</summary>
public sealed class MediaContentProjectionRow
{
    public long LibraryId { get; set; }
    public long ItemId { get; set; }
    public long FileId { get; set; }
    public long ItemRevision { get; set; }
    public long? FileRevision { get; set; }
    public long? Size { get; set; }
    public long? RootDraftId { get; set; }
    public string? RootIdentity { get; set; }
    public long? RootVersion { get; set; }
    public string? Generation { get; set; }
    public string? Path { get; set; }
    public string? Category { get; set; }
    public string? Grade { get; set; }
    public string? Visibility { get; set; }
    public string? Review { get; set; }
    public string Candidate { get; set; } = "blocked";
    public string Reason { get; set; } = "";
}