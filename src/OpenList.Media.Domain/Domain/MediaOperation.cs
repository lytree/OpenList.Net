using System.Text.Json.Serialization;

namespace OpenList.Media.Domain;

public sealed class MediaOperation
{
    public long Id { get; set; }
    public long LibraryId { get; set; }
    public string? Owner { get; set; }
    public string Kind { get; set; } = "";
    public string State { get; set; } = "running";
    public long? FileId { get; set; }
    public string? Source { get; set; }
    public string? Target { get; set; }
    /// <summary>Original preview root binding for file operations. Never backfill from current paths.</summary>
    [JsonIgnore] public string? RootBindingJson { get; set; }
    public long Size { get; set; }
    public long Stamp { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset Updated { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class PlaybackMarks
{
    public long UserId { get; set; }
    public long FileId { get; set; }
    public string Marks { get; set; } = "[]";
    public double Intro { get; set; }
    public double Outro { get; set; }
    public int Version { get; set; }
}

public sealed class ExtractionIssue
{
    public long Id { get; set; }
    public long RunId { get; set; }
    public long ItemId { get; set; }
    public string Key { get; set; } = "";
    public string Source { get; set; } = "";
    public string? Original { get; set; }
    public string? Candidate { get; set; }
    public string Message { get; set; } = "";
    public bool Reviewed { get; set; }
}
