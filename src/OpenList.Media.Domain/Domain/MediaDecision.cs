namespace OpenList.Media.Domain;

public sealed class MediaDecision
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public string RequestId { get; set; } = "";
    public string Input { get; set; } = "";
    public string Result { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
