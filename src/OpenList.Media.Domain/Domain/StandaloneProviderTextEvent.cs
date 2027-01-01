namespace OpenList.Media.Domain;

/// <summary>Independent append-only text operation evidence. This is not a
/// provider credential, source or media authorization. No application writer
/// or production route is registered in A2.0.</summary>
public sealed class StandaloneProviderTextEvent
{
    public Guid OperationId { get; set; }
    public int Phase { get; set; }
    public Guid RequestId { get; set; }
    public int Version { get; set; } = 1;
    public long ActorId { get; set; }
    public long LibraryId { get; set; }
    public long ItemId { get; set; }
    public long ExpectedItemRevision { get; set; }
    public long ExpectedHistoryRevision { get; set; }
    public string SourceAlias { get; set; } = "";
    public string ScopeDigest { get; set; } = "";
    public string CandidateDigest { get; set; } = "";
    public string SelectionDigest { get; set; } = "";
    public string Status { get; set; } = "pending";
    public long? ResultItemRevision { get; set; }
    public long? ResultHistoryRevision { get; set; }
    public string? SnapshotDigest { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
}

public static class StandaloneProviderTextEventRules
{
    public const string ShapeConstraint = "CK_standalone_provider_text_events_shape";
    public const string ShapeRule = "\"OperationId\" <> '00000000-0000-0000-0000-000000000000' AND \"RequestId\" <> '00000000-0000-0000-0000-000000000000' AND \"Version\" = 1 AND \"ActorId\" > 0 AND \"LibraryId\" > 0 AND \"ItemId\" > 0 AND \"ExpectedItemRevision\" > 0 AND \"ExpectedItemRevision\" < 9223372036854775807 AND \"ExpectedHistoryRevision\" = \"ExpectedItemRevision\" - 1 AND \"SourceAlias\" IN ('tmdb','code') AND length(\"ScopeDigest\") = 64 AND length(\"CandidateDigest\") = 64 AND length(\"SelectionDigest\") = 64 AND ((\"Phase\" = 1 AND \"Status\" = 'pending' AND \"ResultItemRevision\" IS NULL AND \"ResultHistoryRevision\" IS NULL AND \"SnapshotDigest\" IS NULL) OR (\"Phase\" = 2 AND ((\"Status\" = 'applied' AND \"ResultItemRevision\" IS NOT NULL AND \"ResultHistoryRevision\" IS NOT NULL AND \"ResultItemRevision\" = \"ExpectedItemRevision\" + 1 AND \"ResultHistoryRevision\" = \"ExpectedHistoryRevision\" + 1 AND \"SnapshotDigest\" IS NOT NULL AND length(\"SnapshotDigest\") = 64) OR (\"Status\" IN ('rejected','superseded','unknown') AND \"ResultItemRevision\" IS NULL AND \"ResultHistoryRevision\" IS NULL AND \"SnapshotDigest\" IS NULL))))";

    private static bool Digest(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    public static bool Valid(StandaloneProviderTextEvent value)
    {
        if (value.OperationId == Guid.Empty || value.RequestId == Guid.Empty || value.Version != 1 ||
            value.ActorId <= 0 || value.LibraryId <= 0 || value.ItemId <= 0 ||
            value.ExpectedItemRevision is <= 0 or long.MaxValue || value.ExpectedHistoryRevision != value.ExpectedItemRevision - 1 ||
            value.SourceAlias is not ("tmdb" or "code") || !Digest(value.ScopeDigest) || !Digest(value.CandidateDigest) ||
            !Digest(value.SelectionDigest) || value.RecordedAt == default || value.RecordedAt.Offset != TimeSpan.Zero) return false;
        bool NoResult() => value.ResultItemRevision == null && value.ResultHistoryRevision == null && value.SnapshotDigest == null;
        return value.Phase switch
        {
            1 => value.Status == "pending" && NoResult(),
            2 when value.Status == "applied" => value.ResultItemRevision == value.ExpectedItemRevision + 1 &&
                value.ResultHistoryRevision == value.ExpectedHistoryRevision + 1 && Digest(value.SnapshotDigest),
            2 when value.Status is "rejected" or "superseded" or "unknown" => NoResult(),
            _ => false
        };
    }

    // A terminal row alone is not evidence of a valid operation; strict pair
    // matching is required by future A2.1 application/replay and A2.2 restore.
    public static bool MatchingTerminal(StandaloneProviderTextEvent intent, StandaloneProviderTextEvent terminal) =>
        Valid(intent) && Valid(terminal) && intent.Phase == 1 && terminal.Phase == 2 &&
        intent.OperationId == terminal.OperationId && intent.RequestId == terminal.RequestId && intent.Version == terminal.Version &&
        intent.ActorId == terminal.ActorId && intent.LibraryId == terminal.LibraryId && intent.ItemId == terminal.ItemId &&
        intent.ExpectedItemRevision == terminal.ExpectedItemRevision && intent.ExpectedHistoryRevision == terminal.ExpectedHistoryRevision &&
        intent.SourceAlias == terminal.SourceAlias && intent.ScopeDigest == terminal.ScopeDigest &&
        intent.CandidateDigest == terminal.CandidateDigest && intent.SelectionDigest == terminal.SelectionDigest &&
        terminal.RecordedAt >= intent.RecordedAt;
}