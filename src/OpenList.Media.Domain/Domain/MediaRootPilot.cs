namespace OpenList.Media.Domain;

/// <summary>Private, administrator-owned read-only additional-root index. It is never canonical media ownership.</summary>
public sealed class MediaRootPilot
{
    public long DraftId { get; set; }
    public long LibraryId { get; set; }
    public long OwnerId { get; set; }
    public bool Enabled { get; set; }
    public string Generation { get; set; } = "";
    public string? CanonicalGeneration { get; set; }
    public string ReservationIdentity { get; set; } = "";
    public long ReservationVersion { get; set; }
    public string PrimaryIdentity { get; set; } = "";
    public long PrimaryVersion { get; set; }
    public string ConfigurationDigest { get; set; } = "";
    public string RuntimeDigest { get; set; } = "";
    public string ContractDigest { get; set; } = "";
    public DateTimeOffset IndexedAt { get; set; }
    public int FileCount { get; set; }
    public long Bytes { get; set; }
}

public sealed class MediaRootPilotFile
{
    public long DraftId { get; set; }
    public int Ordinal { get; set; }
    public string RelativePath { get; set; } = "";
    public long Size { get; set; }
    public long ModifiedUtcTicks { get; set; }
}
