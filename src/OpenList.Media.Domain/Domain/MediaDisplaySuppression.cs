namespace OpenList.Media.Domain;

/// <summary>Presentation preference only. The scanner still sees the original file and its history.</summary>
public sealed class MediaDisplaySuppression
{
    public long FileId { get; set; }
    public long ItemId { get; set; }
    public long LibraryId { get; set; }
}
