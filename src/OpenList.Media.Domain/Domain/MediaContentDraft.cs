namespace OpenList.Media.Domain;

/// <summary>Management-only proposed content policy, deliberately not an authorization grant.</summary>
public sealed class MediaContentDraft
{
    public long LibraryId { get; set; }
    public string PrimaryIdentity { get; set; } = "";
    public long PrimaryVersion { get; set; }
    public long Revision { get; set; }
    public long UpdatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>One independent library, directory, or file directive in an unapplied draft.</summary>
public sealed class MediaContentDraftRule
{
    public long LibraryId { get; set; }
    public string RuleKey { get; set; } = "";
    public string Scope { get; set; } = "";
    public long RootDraftId { get; set; }
    public string RootIdentity { get; set; } = "";
    public long RootVersion { get; set; }
    public string RelativePath { get; set; } = "";
    public long? FileId { get; set; }
    public long? FileRevision { get; set; }
    public long? FileSize { get; set; }
    public string? FileGeneration { get; set; }
    public string? Category { get; set; }
    public string? Grade { get; set; }
    public string? Visibility { get; set; }
    public string? Review { get; set; }
    public long UpdatedBy { get; set; }
}
