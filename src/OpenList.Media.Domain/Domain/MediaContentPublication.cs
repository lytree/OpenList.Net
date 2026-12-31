namespace OpenList.Media.Domain;

/// <summary>Immutable initial publication evidence, independent of editable drafts and candidates.
/// Runtime activation is not exposed to production in this stage.</summary>
public sealed class MediaContentPublication
{
    public long LibraryId { get; set; }
    public string PublicationId { get; set; } = "";
    public long Revision { get; set; }
    public long DraftRevision { get; set; }
    public long OwnerId { get; set; }
    public string PrimaryIdentity { get; set; } = "";
    public long PrimaryVersion { get; set; }
    public string SourceProof { get; set; } = "";
    public string EvidenceDigest { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public int ItemCount { get; set; }
    public int FileCount { get; set; }
}

public sealed class MediaContentPublishedRow
{
    public long LibraryId { get; set; }
    public long ItemId { get; set; }
    public long FileId { get; set; } // zero: whole item
    public long ItemRevision { get; set; }
    public long? FileRevision { get; set; }
    public long? Size { get; set; }
    public long? SourceWriteTicksUtc { get; set; }
    public long? RootDraftId { get; set; }
    public string? RootIdentity { get; set; }
    public long? RootVersion { get; set; }
    public string? Generation { get; set; }
    public string? Path { get; set; }
    public string Audience { get; set; } = "blocked";
}
public sealed class MediaContentSidecarManifest
{
    public long LibraryId { get; set; }
    public string PublicationId { get; set; } = "";
    public string EvidenceJson { get; set; } = "";
    public string EvidenceDigest { get; set; } = "";
}

public sealed class MediaContentPersonArtworkManifest
{
    public long LibraryId { get; set; }
    public string PublicationId { get; set; } = "";
    public string EvidenceJson { get; set; } = "";
    public string EvidenceDigest { get; set; } = "";
}
public sealed class MediaContentTransportManifest
{
    public long LibraryId { get; set; }
    public string PublicationId { get; set; } = "";
    public string EvidenceJson { get; set; } = "";
    public string EvidenceDigest { get; set; } = "";
}

public sealed class MediaContentLargePlaybackManifest
{
    public long LibraryId { get; set; }
    public string PublicationId { get; set; } = "";
    public string EvidenceJson { get; set; } = "";
    public string EvidenceDigest { get; set; } = "";
}

public sealed class MediaContentSpriteManifest
{
    public long LibraryId { get; set; }
    public string PublicationId { get; set; } = "";
    public string EvidenceJson { get; set; } = "";
    public string EvidenceDigest { get; set; } = "";
}

public sealed class MediaContentArtworkManifest
{
    public long LibraryId { get; set; }
    public string PublicationId { get; set; } = "";
    public string EvidenceJson { get; set; } = "";
    public string EvidenceDigest { get; set; } = "";
}

/// <summary>Independent, durable experimental visibility pointer. Missing or inactive
/// never makes a stored publication ordinary. Epoch changes on every lifecycle transition.</summary>
public sealed class MediaContentPublicationState
{
    public long LibraryId { get; set; }
    public string PublicationId { get; set; } = "";
    public long Revision { get; set; }
    public long Epoch { get; set; }
    public bool Active { get; set; }
    // Revocation is irreversible for this publication revision. A subsequent
    // publication must have independent evidence and a new identity.
    public bool Revoked { get; set; }
    public string ArchiveDigest { get; set; } = "";
    public long UpdatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Append-only private publication evidence; no media bytes or user grants.
/// Separate from serving rows so a missing current header cannot imply ordinary access.</summary>
public sealed class MediaContentPublicationHistory
{
    public long LibraryId { get; set; }
    public long Revision { get; set; }
    public string PublicationId { get; set; } = "";
    public long OwnerId { get; set; }
    public string PublicationDigest { get; set; } = "";
    public string ArchiveDigest { get; set; } = "";
    public string ArchiveJson { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}
