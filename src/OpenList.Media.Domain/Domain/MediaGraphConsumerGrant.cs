namespace OpenList.Media.Domain;

/// <summary>Explicit layered reader grant. Retained disabled rows are revisioned revocation evidence.</summary>
public sealed class MediaGraphConsumerGrant
{
    public long UserId { get; set; }
    public long LibraryId { get; set; }
    public long ItemId { get; set; }
    public Guid UnitId { get; set; }
    public long FileId { get; set; }
    public bool Allowed { get; set; }
    public long Revision { get; set; } = 1;
    public long ChangedBy { get; set; }
    public DateTimeOffset ChangedAt { get; set; }
}
