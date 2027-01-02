namespace OpenList.Media.Domain;

/// <summary>Absence of a policy preserves the legacy scanner until a library is explicitly enrolled.</summary>
public sealed class MediaWorkflowPolicy
{
    public long LibraryId { get; set; }
    public string Mode { get; set; } = "manual";
    public string? Provider { get; set; }
    public bool AutoSync { get; set; }
    public long Revision { get; set; } = 1;
}

public sealed class MediaWorkAsset
{
    public long ItemId { get; set; }
    public string Kind { get; set; } = "";
    public string Digest { get; set; } = "";
    public byte[] Content { get; set; } = [];
    public long Revision { get; set; } = 1;
}

public sealed class MediaSyncRecord
{
    public long ItemId { get; set; }
    public long FileId { get; set; }
    public string Kind { get; set; } = "";
    public string? WrittenDigest { get; set; }
    public string? TargetDigest { get; set; }
    public string Status { get; set; } = "pending";
    public long Revision { get; set; } = 1;
}

/// <summary>Persistent delivery, one row per consumer. Retries retain the original message ID.</summary>
public sealed class MediaDispatch
{
    public Guid Id { get; set; }
    public string Consumer { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Payload { get; set; } = "";
    public long DueUnix { get; set; }
    public int Attempts { get; set; }
    public string State { get; set; } = "pending";
    public long Revision { get; set; } = 1;
}
