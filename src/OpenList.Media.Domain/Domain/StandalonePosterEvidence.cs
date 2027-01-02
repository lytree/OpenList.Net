using System.Globalization;
using System.Security.Cryptography;

namespace OpenList.Media.Domain;

// B1.2a schema only. No writer, provider, read route or authorization.
public sealed class StandalonePosterEvent
{
    public Guid OperationId { get; set; }
    public Guid RequestId { get; set; }
    public int Version { get; set; } = 1;
    public long ActorId { get; set; }
    public long LibraryId { get; set; }
    public long ItemId { get; set; }
    public long TextRevision { get; set; }
    public long TextHistoryRevision { get; set; }
    public long OwnershipRevision { get; set; }
    public long MembershipRevision { get; set; }
    public long PolicyRevision { get; set; }
    public string Kind { get; set; } = "poster";
    public string SourceAlias { get; set; } = "";
    public string ExternalId { get; set; } = "";
    public Guid TextOperationId { get; set; }
    public Guid TextRequestId { get; set; }
    public string ChainDigest { get; set; } = "";
    public string SnapshotDigest { get; set; } = "";
    public string ScopeDigest { get; set; } = "";
    public string HostDigest { get; set; } = "";
    public string DescriptorDigest { get; set; } = "";
    public string ApprovalDigest { get; set; } = "";
    public int Phase { get; set; }
    public int TextPhase { get; set; } = 2;
    public string Status { get; set; } = "pending";
    public long? AssetRevision { get; set; }
    public string? SourceSha256 { get; set; }
    public string? CanonicalSha256 { get; set; }
    public int? ByteLength { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public int? Channels { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
}

public sealed class StandalonePosterObject
{
    public Guid OperationId { get; set; }
    public Guid RequestId { get; set; }
    public int Version { get; set; } = 1;
    public long ActorId { get; set; }
    public long LibraryId { get; set; }
    public long ItemId { get; set; }
    public long TextRevision { get; set; }
    public long TextHistoryRevision { get; set; }
    public long OwnershipRevision { get; set; }
    public long MembershipRevision { get; set; }
    public long PolicyRevision { get; set; }
    public string Kind { get; set; } = "poster";
    public string SourceAlias { get; set; } = "";
    public string ExternalId { get; set; } = "";
    public Guid TextOperationId { get; set; }
    public Guid TextRequestId { get; set; }
    public string ChainDigest { get; set; } = "";
    public string SnapshotDigest { get; set; } = "";
    public string ScopeDigest { get; set; } = "";
    public string HostDigest { get; set; } = "";
    public string DescriptorDigest { get; set; } = "";
    public string ApprovalDigest { get; set; } = "";
    public int Phase { get; set; }
    public long AssetRevision { get; set; }
    public string SourceSha256 { get; set; } = "";
    public string CanonicalSha256 { get; set; } = "";
    public int ByteLength { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int Channels { get; set; }
    public string ContentType { get; set; } = "image/png";
    public byte[] Bytes { get; set; } = [];
    public DateTimeOffset RecordedAt { get; set; }
}

public static class StandalonePosterEvidenceRules
{
    public const int MaxObjectBytes = 2 * 1024 * 1024;
    public const int MaxLibraryBytes = 16 * 1024 * 1024;
    public const int MaxGlobalBytes = 64 * 1024 * 1024;
    public const int MaxDecodedBytes = 4 * 1024 * 1024;
    public const string EventConstraint = "CK_standalone_poster_event_shape";
    public const string ObjectConstraint = "CK_standalone_poster_object_shape";
    public const string EventShape = "\"OperationId\" <> '00000000-0000-0000-0000-000000000000' AND \"RequestId\" <> '00000000-0000-0000-0000-000000000000' AND \"TextOperationId\" <> '00000000-0000-0000-0000-000000000000' AND \"TextRequestId\" <> '00000000-0000-0000-0000-000000000000' AND \"OperationId\" <> \"TextOperationId\" AND \"RequestId\" <> \"TextRequestId\" AND \"Version\" = 1 AND \"ActorId\" > 0 AND \"LibraryId\" > 0 AND \"ItemId\" > 0 AND \"OwnershipRevision\" > 0 AND \"MembershipRevision\" > 0 AND \"PolicyRevision\" > 0 AND \"TextRevision\" BETWEEN 2 AND 130 AND \"TextHistoryRevision\" = \"TextRevision\" - 1 AND \"Kind\" = 'poster' AND \"SourceAlias\" IN ('tmdb','code') AND length(\"ExternalId\") BETWEEN 1 AND 128 AND length(\"ChainDigest\") = 64 AND length(\"SnapshotDigest\") = 64 AND length(\"ScopeDigest\") = 64 AND length(\"HostDigest\") = 64 AND length(\"DescriptorDigest\") = 64 AND length(\"ApprovalDigest\") = 64 AND \"TextPhase\" = 2 AND ((\"Phase\" = 1 AND \"Status\" = 'pending' AND \"AssetRevision\" IS NULL AND \"SourceSha256\" IS NULL AND \"CanonicalSha256\" IS NULL AND \"ByteLength\" IS NULL AND \"Width\" IS NULL AND \"Height\" IS NULL AND \"Channels\" IS NULL) OR (\"Phase\" = 2 AND ((\"Status\" = 'applied' AND \"AssetRevision\" IS NOT NULL AND \"SourceSha256\" IS NOT NULL AND \"CanonicalSha256\" IS NOT NULL AND \"ByteLength\" IS NOT NULL AND \"Width\" IS NOT NULL AND \"Height\" IS NOT NULL AND \"Channels\" IS NOT NULL AND \"AssetRevision\" = 1 AND length(\"SourceSha256\") = 64 AND length(\"CanonicalSha256\") = 64 AND \"ByteLength\" BETWEEN 57 AND 2097152 AND \"Width\" BETWEEN 1 AND 1024 AND \"Height\" BETWEEN 1 AND 1024 AND \"Channels\" IN (3,4) AND \"Width\" * \"Height\" <= 1048576 AND (\"Width\" * \"Channels\" + 1) * \"Height\" <= 4194304) OR (\"Status\" IN ('rejected','superseded','unknown') AND \"AssetRevision\" IS NULL AND \"SourceSha256\" IS NULL AND \"CanonicalSha256\" IS NULL AND \"ByteLength\" IS NULL AND \"Width\" IS NULL AND \"Height\" IS NULL AND \"Channels\" IS NULL))))";
    public const string ObjectShape = "\"OperationId\" <> '00000000-0000-0000-0000-000000000000' AND \"RequestId\" <> '00000000-0000-0000-0000-000000000000' AND \"TextOperationId\" <> '00000000-0000-0000-0000-000000000000' AND \"TextRequestId\" <> '00000000-0000-0000-0000-000000000000' AND \"OperationId\" <> \"TextOperationId\" AND \"RequestId\" <> \"TextRequestId\" AND \"Version\" = 1 AND \"ActorId\" > 0 AND \"LibraryId\" > 0 AND \"ItemId\" > 0 AND \"OwnershipRevision\" > 0 AND \"MembershipRevision\" > 0 AND \"PolicyRevision\" > 0 AND \"TextRevision\" BETWEEN 2 AND 130 AND \"TextHistoryRevision\" = \"TextRevision\" - 1 AND \"Kind\" = 'poster' AND \"SourceAlias\" IN ('tmdb','code') AND length(\"ExternalId\") BETWEEN 1 AND 128 AND length(\"ChainDigest\") = 64 AND length(\"SnapshotDigest\") = 64 AND length(\"ScopeDigest\") = 64 AND length(\"HostDigest\") = 64 AND length(\"DescriptorDigest\") = 64 AND length(\"ApprovalDigest\") = 64 AND \"Phase\" = 2 AND \"AssetRevision\" IS NOT NULL AND \"SourceSha256\" IS NOT NULL AND \"CanonicalSha256\" IS NOT NULL AND \"ByteLength\" IS NOT NULL AND \"Width\" IS NOT NULL AND \"Height\" IS NOT NULL AND \"Channels\" IS NOT NULL AND \"AssetRevision\" = 1 AND length(\"SourceSha256\") = 64 AND length(\"CanonicalSha256\") = 64 AND \"ByteLength\" BETWEEN 57 AND 2097152 AND \"Width\" BETWEEN 1 AND 1024 AND \"Height\" BETWEEN 1 AND 1024 AND \"Channels\" IN (3,4) AND \"Width\" * \"Height\" <= 1048576 AND (\"Width\" * \"Channels\" + 1) * \"Height\" <= 4194304 AND \"ContentType\" = 'image/png' AND length(\"Bytes\") = \"ByteLength\"";

    private static bool Digest(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
    private static bool Utc(DateTimeOffset value) => value != default && value.Offset == TimeSpan.Zero;
    private static bool External(string source, string id) => id is { Length: > 0 and <= 128 } &&
        (source == "tmdb" && id.All(char.IsAsciiDigit) && long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0 ||
         source == "code" && id.Any(char.IsAsciiLetterOrDigit) && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'));

    private static bool Binding(Guid operationId, Guid requestId, int version, long actorId, long libraryId, long itemId, long textRevision, long textHistoryRevision, long ownershipRevision, long membershipRevision, long policyRevision, string kind, string sourceAlias, string externalId, Guid textOperationId, Guid textRequestId, string chainDigest, string snapshotDigest, string scopeDigest, string hostDigest, string descriptorDigest, string approvalDigest)
        => operationId != Guid.Empty && requestId != Guid.Empty && textOperationId != Guid.Empty && textRequestId != Guid.Empty &&
           operationId != textOperationId && requestId != textRequestId && version == 1 && actorId > 0 && libraryId > 0 && itemId > 0 &&
           textRevision is >= 2 and <= 130 && textHistoryRevision == textRevision - 1 &&
           ownershipRevision > 0 && membershipRevision > 0 && policyRevision > 0 && kind == "poster" && External(sourceAlias, externalId) &&
           Digest(chainDigest) && Digest(snapshotDigest) && Digest(scopeDigest) && Digest(hostDigest) && Digest(descriptorDigest) && Digest(approvalDigest);

    private static bool Result(long? assetRevision, string? source, string? canonical, int? bytes, int? width, int? height, int? channels)
        => assetRevision == 1 && Digest(source) && Digest(canonical) &&
           bytes is >= 57 and <= MaxObjectBytes && width is >= 1 and <= 1024 && height is >= 1 and <= 1024 && channels is 3 or 4 &&
           (long)width.Value * height.Value <= 1048576 && ((long)width.Value * channels.Value + 1) * height.Value <= MaxDecodedBytes;

    public static bool Valid(StandalonePosterEvent value)
    {
        if (!Binding(value.OperationId, value.RequestId, value.Version, value.ActorId, value.LibraryId, value.ItemId, value.TextRevision, value.TextHistoryRevision, value.OwnershipRevision, value.MembershipRevision, value.PolicyRevision, value.Kind, value.SourceAlias, value.ExternalId, value.TextOperationId, value.TextRequestId, value.ChainDigest, value.SnapshotDigest, value.ScopeDigest, value.HostDigest, value.DescriptorDigest, value.ApprovalDigest) || value.TextPhase != 2 || !Utc(value.RecordedAt)) return false;
        bool NoResult() => value.AssetRevision == null && value.SourceSha256 == null && value.CanonicalSha256 == null && value.ByteLength == null && value.Width == null && value.Height == null && value.Channels == null;
        return value.Phase switch
        {
            1 => value.Status == "pending" && NoResult(),
            2 when value.Status == "applied" => Result(value.AssetRevision, value.SourceSha256, value.CanonicalSha256, value.ByteLength, value.Width, value.Height, value.Channels),
            2 when value.Status is "rejected" or "superseded" or "unknown" => NoResult(),
            _ => false
        };
    }

    public static bool Valid(StandalonePosterObject value)
        => Binding(value.OperationId, value.RequestId, value.Version, value.ActorId, value.LibraryId, value.ItemId, value.TextRevision, value.TextHistoryRevision, value.OwnershipRevision, value.MembershipRevision, value.PolicyRevision, value.Kind, value.SourceAlias, value.ExternalId, value.TextOperationId, value.TextRequestId, value.ChainDigest, value.SnapshotDigest, value.ScopeDigest, value.HostDigest, value.DescriptorDigest, value.ApprovalDigest) && value.Phase == 2 && Utc(value.RecordedAt) &&
           Result(value.AssetRevision, value.SourceSha256, value.CanonicalSha256, value.ByteLength, value.Width, value.Height, value.Channels) &&
           value.ContentType == "image/png" && value.Bytes != null && value.Bytes.Length == value.ByteLength &&
           Convert.ToHexString(SHA256.HashData(value.Bytes)) == value.CanonicalSha256;

    public static bool MatchingTerminal(StandalonePosterEvent a, StandalonePosterEvent b)
        => Valid(a) && Valid(b) && a.Phase == 1 && b.Phase == 2 && a.TextPhase == b.TextPhase &&
            a.OperationId == b.OperationId &&
            a.RequestId == b.RequestId &&
            a.Version == b.Version &&
            a.ActorId == b.ActorId &&
            a.LibraryId == b.LibraryId &&
            a.ItemId == b.ItemId &&
            a.TextRevision == b.TextRevision &&
            a.TextHistoryRevision == b.TextHistoryRevision &&
            a.OwnershipRevision == b.OwnershipRevision &&
            a.MembershipRevision == b.MembershipRevision &&
            a.PolicyRevision == b.PolicyRevision &&
            a.Kind == b.Kind &&
            a.SourceAlias == b.SourceAlias &&
            a.ExternalId == b.ExternalId &&
            a.TextOperationId == b.TextOperationId &&
            a.TextRequestId == b.TextRequestId &&
            a.ChainDigest == b.ChainDigest &&
            a.SnapshotDigest == b.SnapshotDigest &&
            a.ScopeDigest == b.ScopeDigest &&
            a.HostDigest == b.HostDigest &&
            a.DescriptorDigest == b.DescriptorDigest &&
            a.ApprovalDigest == b.ApprovalDigest && b.RecordedAt >= a.RecordedAt;

    public static bool MatchingObject(StandalonePosterEvent terminal, StandalonePosterObject value)
        => Valid(terminal) && Valid(value) && terminal.Phase == 2 && terminal.Status == "applied" &&
            terminal.OperationId == value.OperationId &&
            terminal.RequestId == value.RequestId &&
            terminal.Version == value.Version &&
            terminal.ActorId == value.ActorId &&
            terminal.LibraryId == value.LibraryId &&
            terminal.ItemId == value.ItemId &&
            terminal.TextRevision == value.TextRevision &&
            terminal.TextHistoryRevision == value.TextHistoryRevision &&
            terminal.OwnershipRevision == value.OwnershipRevision &&
            terminal.MembershipRevision == value.MembershipRevision &&
            terminal.PolicyRevision == value.PolicyRevision &&
            terminal.Kind == value.Kind &&
            terminal.SourceAlias == value.SourceAlias &&
            terminal.ExternalId == value.ExternalId &&
            terminal.TextOperationId == value.TextOperationId &&
            terminal.TextRequestId == value.TextRequestId &&
            terminal.ChainDigest == value.ChainDigest &&
            terminal.SnapshotDigest == value.SnapshotDigest &&
            terminal.ScopeDigest == value.ScopeDigest &&
            terminal.HostDigest == value.HostDigest &&
            terminal.DescriptorDigest == value.DescriptorDigest &&
            terminal.ApprovalDigest == value.ApprovalDigest &&
            terminal.AssetRevision == value.AssetRevision &&
            terminal.SourceSha256 == value.SourceSha256 &&
            terminal.CanonicalSha256 == value.CanonicalSha256 &&
            terminal.ByteLength == value.ByteLength &&
            terminal.Width == value.Width &&
            terminal.Height == value.Height &&
            terminal.Channels == value.Channels && terminal.RecordedAt.EqualsExact(value.RecordedAt);
}

