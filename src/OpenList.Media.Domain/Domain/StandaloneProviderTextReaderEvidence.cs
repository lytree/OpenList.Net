using System.Security.Cryptography;
using System.Text.Json;

namespace OpenList.Media.Domain;

// P4d1a data contract only. No grant, reader, authentication, provider,
// restore writer or endpoint is enabled by this model.
public sealed class StandaloneProviderTextReaderEpoch
{
    public int Id { get; set; } = 1;
    public Guid Epoch { get; set; }
    public long Revision { get; set; } = 1;
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class StandaloneProviderTextReaderGrantEvent
{
    public long ReaderId { get; set; }
    public long LibraryId { get; set; }
    public long ItemId { get; set; }
    public long Sequence { get; set; }
    public long? PriorSequence { get; set; }
    public string? PreviousDigest { get; set; }
    public string EventDigest { get; set; } = "";
    public Guid RequestId { get; set; }
    public int Version { get; set; } = 1;
    public string Action { get; set; } = "";
    public long ActorId { get; set; }
    public Guid Epoch { get; set; }
    public long EpochRevision { get; set; }
    public string ScopeJson { get; set; } = "";
    public string ScopeDigest { get; set; } = "";
    public DateTimeOffset RecordedAt { get; set; }
}

// Deliberately no token, password hash, storage path, content fields,
// provider credentials or actual authorization. Account/root values are
// stable digest evidence of independently reviewed current state only.
public sealed record StandaloneProviderTextReaderScope(long ReaderId, string ReaderAccountDigest,
    long LibraryId, DateTimeOffset LibraryCreatedAt, DateTimeOffset LibraryUpdatedAt, long ItemId,
    DateTimeOffset ItemCreatedAt, long ItemRevision, long TextHistoryRevision, string TextHistoryDigest,
    Guid LastProviderOperationId, Guid LastProviderRequestId, long LastProviderResultItemRevision,
    long LastProviderResultHistoryRevision, string LastProviderSnapshotDigest,
    long OwnershipRevision, long MembershipRevision, long PolicyRevision, string PolicyDigest,
    int ProfileRevision, string ProfileDigest, string RootIdentityDigest, long RootVersion,
    string RootConfigurationDigest, string RootRuntimeDigest, long LibraryGrantRevision,
    long LibraryGrantActorId, DateTimeOffset LibraryGrantChangedAt);

public static class StandaloneProviderTextReaderEvidenceRules
{
    public const int MaximumChain = 256;
    public const string EpochConstraint = "CK_mixed_text_reader_epoch";
    public const string EventConstraint = "CK_mixed_text_reader_event";
    public const string EpochShape = """ "Id" = 1 AND "Epoch" <> '00000000-0000-0000-0000-000000000000' AND "Revision" > 0 """;
    public const string EventShape = """ "ReaderId" > 0 AND "LibraryId" > 0 AND "ItemId" > 0 AND "Sequence" > 0 AND "Version" = 1 AND "RequestId" <> '00000000-0000-0000-0000-000000000000' AND "Epoch" <> '00000000-0000-0000-0000-000000000000' AND "EpochRevision" > 0 AND length("EventDigest") = 64 AND length("ScopeDigest") = 64 AND length("ScopeJson") BETWEEN 2 AND 8192 AND (("Sequence" = 1 AND "PriorSequence" IS NULL AND "PreviousDigest" IS NULL AND "Action" = 'allow') OR ("Sequence" > 1 AND "PriorSequence" IS NOT NULL AND "PriorSequence" = "Sequence" - 1 AND "PreviousDigest" IS NOT NULL AND length("PreviousDigest") = 64)) AND (("Action" IN ('allow','revoke') AND "ActorId" > 0) OR ("Action" = 'restore_revoke' AND "ActorId" = 0)) """;

    private static bool Digest(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');
    private static bool Time(DateTimeOffset value) => value != default && value.Offset == TimeSpan.Zero;
    private static bool EventTime(DateTimeOffset value) => Time(value) && value.UtcTicks % 10 == 0;
    private static string Hash<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    public static bool ValidEpoch(StandaloneProviderTextReaderEpoch row) =>
        row.Id == 1 && row.Epoch != Guid.Empty && row.Revision > 0 && EventTime(row.UpdatedAt);

    public static bool ValidScope(StandaloneProviderTextReaderScope scope) =>
        scope.ReaderId > 0 && Digest(scope.ReaderAccountDigest) && scope.LibraryId > 0 &&
        Time(scope.LibraryCreatedAt) && Time(scope.LibraryUpdatedAt) && scope.LibraryUpdatedAt >= scope.LibraryCreatedAt &&
        scope.ItemId > 0 && Time(scope.ItemCreatedAt) && scope.ItemRevision >= 2 &&
        scope.TextHistoryRevision == scope.ItemRevision - 1 && Digest(scope.TextHistoryDigest) &&
        scope.LastProviderOperationId != Guid.Empty && scope.LastProviderRequestId != Guid.Empty &&
        scope.LastProviderOperationId != scope.LastProviderRequestId &&
        scope.LastProviderResultItemRevision >= 2 && scope.LastProviderResultItemRevision <= scope.ItemRevision &&
        scope.LastProviderResultHistoryRevision == scope.LastProviderResultItemRevision - 1 &&
        Digest(scope.LastProviderSnapshotDigest) && scope.OwnershipRevision > 0 && scope.MembershipRevision > 0 &&
        scope.PolicyRevision > 0 && Digest(scope.PolicyDigest) && scope.ProfileRevision > 0 &&
        Digest(scope.ProfileDigest) && Digest(scope.RootIdentityDigest) && scope.RootVersion > 0 &&
        Digest(scope.RootConfigurationDigest) && Digest(scope.RootRuntimeDigest) && scope.LibraryGrantRevision > 0 &&
        scope.LibraryGrantActorId > 0 && Time(scope.LibraryGrantChangedAt);

    public static string ScopeFingerprint(StandaloneProviderTextReaderScope scope) => Hash(scope);
    public static string EventFingerprint(StandaloneProviderTextReaderGrantEvent row) => Hash(new
    {
        row.ReaderId, row.LibraryId, row.ItemId, row.Sequence, row.PriorSequence, row.PreviousDigest,
        row.RequestId, row.Version, row.Action, row.ActorId, row.Epoch, row.EpochRevision,
        row.ScopeJson, row.ScopeDigest, row.RecordedAt
    });

    public static StandaloneProviderTextReaderScope? ReadScope(StandaloneProviderTextReaderGrantEvent row)
    {
        if (row.ScopeJson is not { Length: >= 2 and <= 8192 }) return null;
        try
        {
            var value = JsonSerializer.Deserialize<StandaloneProviderTextReaderScope>(row.ScopeJson);
            return value != null && ValidScope(value) && JsonSerializer.Serialize(value) == row.ScopeJson &&
                value.ReaderId == row.ReaderId && value.LibraryId == row.LibraryId && value.ItemId == row.ItemId &&
                ScopeFingerprint(value) == row.ScopeDigest ? value : null;
        }
        catch (JsonException) { return null; }
    }

    public static bool Valid(StandaloneProviderTextReaderGrantEvent row) =>
        row.ReaderId > 0 && row.LibraryId > 0 && row.ItemId > 0 && row.Sequence > 0 &&
        row.Version == 1 && row.RequestId != Guid.Empty && row.Epoch != Guid.Empty && row.EpochRevision > 0 &&
        EventTime(row.RecordedAt) && Digest(row.ScopeDigest) && Digest(row.EventDigest) &&
        (row.Sequence == 1
            ? row.PriorSequence == null && row.PreviousDigest == null && row.Action == "allow"
            : row.PriorSequence == row.Sequence - 1 && Digest(row.PreviousDigest)) &&
        (row.Action is "allow" or "revoke" ? row.ActorId > 0 : row.Action == "restore_revoke" && row.ActorId == 0) &&
        ReadScope(row) is { } scope && row.RequestId != scope.LastProviderOperationId &&
        row.RequestId != scope.LastProviderRequestId && row.RequestId != row.Epoch && EventFingerprint(row) == row.EventDigest;

    // Pure integrity only. A valid chain is never current permission:
    // caller must independently prove real account, ACL, item, live scope.
    public static bool ValidChain(IReadOnlyList<StandaloneProviderTextReaderGrantEvent> rows)
    {
        if (rows.Count is < 1 or > MaximumChain) return false;
        var ordered = rows.OrderBy(r => r.Sequence).ToArray();
        var first = ordered[0];
        if (first.Sequence != 1 || !Valid(first) || rows.Select(r => r.RequestId).Distinct().Count() != rows.Count) return false;
        for (var i = 1; i < ordered.Length; ++i)
        {
            var prior = ordered[i - 1]; var row = ordered[i];
            if (!Valid(row) || row.ReaderId != first.ReaderId || row.LibraryId != first.LibraryId || row.ItemId != first.ItemId ||
                prior.Sequence == long.MaxValue || row.Sequence != prior.Sequence + 1 || row.PriorSequence != prior.Sequence ||
                row.PreviousDigest != prior.EventDigest || row.RecordedAt < prior.RecordedAt ||
                row.EpochRevision < prior.EpochRevision ||
                (row.EpochRevision == prior.EpochRevision) != (row.Epoch == prior.Epoch)) return false;
            if (row.Action == "allow")
            {
                if (prior.Action == "allow") return false; // explicit revoke before a new allow
            }
            else
            {
                if (prior.Action != "allow" || row.ScopeJson != prior.ScopeJson || row.ScopeDigest != prior.ScopeDigest) return false;
                if (row.Action == "restore_revoke" ? row.EpochRevision <= prior.EpochRevision : row.EpochRevision != prior.EpochRevision)
                    return false;
            }
        }
        return true;
    }
}
