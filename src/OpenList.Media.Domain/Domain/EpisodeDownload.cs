namespace OpenList.Media.Domain;

public sealed class EpisodeDownload
{
    public long Id { get; set; }
    public long LibraryId { get; set; }
    public long ItemId { get; set; }
    public long UserId { get; set; }
    public int Season { get; set; }
    public int Episode { get; set; }
    public string RequestId { get; set; } = "";
    public string ResourceRef { get; set; } = "";
    public string Version { get; set; } = "";
    public string Tool { get; set; } = "";
    public string TargetPath { get; set; } = "";
    public string Stage { get; set; } = "submitting";
    public string? TaskId { get; set; }
    public string? TransferId { get; set; }
    public string? ExpectedRunId { get; set; }
    public string? RetryRequestId { get; set; }
    public DateTimeOffset? ReadyAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
