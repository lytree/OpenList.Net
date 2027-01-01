using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Backup;

/// <summary>Keep authoritative revisions and physical write intent across restore. No restored
/// target or nonterminal operation can acquire a new write merely by replaying an archive.</summary>
internal sealed class PrimaryMetadataRestoreGuard(Dictionary<string, string> evidence)
{
    private readonly Dictionary<string, string> _evidence = evidence;
    private const int MaxRows = 10_000;
    private const int MaxRowBytes = 2 * 1024 * 1024;
    private const long MaxEvidenceBytes = 2L * 1024 * 1024 * 1024;
    private static BackupException Refused(string message) => new("Primary metadata restore refused: " + message, 409);

    internal static async Task<PrimaryMetadataRestoreGuard> CaptureAsync(OpenListDbContext db, CancellationToken ct)
    {
        var rows = new Dictionary<string, string>(StringComparer.Ordinal);
        long budget = 0;
        void Add<T>(string key, T value)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
            budget = checked(budget + bytes.LongLength);
            if (bytes.Length > MaxRowBytes || budget > MaxEvidenceBytes) throw Refused("recovery evidence exceeds limits");
            rows.Add(key, Convert.ToHexString(SHA256.HashData(bytes)));
        }
        async Task Read<T>(IQueryable<T> query, Action<T> add) where T : class
        {
            int count = 0;
            await foreach (var value in query.AsNoTracking().Take(MaxRows + 1).AsAsyncEnumerable().WithCancellation(ct))
            {
                if (++count > MaxRows) throw Refused("recovery evidence count exceeds limits");
                add(value);
            }
        }
        await Read(db.Set<PrimaryMetadataPolicy>(), x => Add($"policy:{x.LibraryId}", x));
        await Read(db.Set<WorkMetadataRevision>(), x => Add($"revision:{x.ItemId}:{x.Revision}", new
        { x.ItemId, x.Revision, x.AuthorityRevision, x.PolicyRevision, x.LibraryId, x.Provider, x.ExternalId,
            x.MetadataJson, CreatedAt = x.CreatedAt.UtcDateTime }));
        await Read(db.Set<WorkMetadataAsset>(), x =>
        {
            budget = checked(budget + x.Bytes.LongLength);
            if (x.Bytes.Length > 16 * 1024 * 1024 || budget > MaxEvidenceBytes) throw Refused("asset exceeds recovery limit");
            var digest = Convert.ToHexString(SHA256.HashData(x.Bytes));
            if (!digest.Equals(x.Digest, StringComparison.OrdinalIgnoreCase)) throw Refused("asset digest does not match original bytes");
            Add($"asset:{x.ItemId}:{x.Revision}:{x.Kind}", new { x.ItemId, x.Revision, x.Kind, x.Source, x.ContentType, x.Digest, ActualDigest = digest });
        });
        await Read(db.Set<WorkMetadataOperation>(), x => Add($"operation:{x.Id:N}", new
        { x.Id, x.ActorId, x.ItemId, x.LibraryId, x.OwnershipRevision, x.PolicyRevision, x.ItemRevision,
            x.Source, x.ExternalId, x.CandidateJson, x.State, x.SessionDigest, x.Error, CreatedAt = x.CreatedAt.UtcDateTime, x.AppliedRevision, x.Revision }));
        // A2.0: new ledger has no writer or dispatcher. Preserve exact event
        // evidence before restore, including pending intent. Full mixed-chain,
        // current item and supersede validation remain an A2.2 prerequisite.
        var independentEvents = new List<StandaloneProviderTextEvent>();
        await Read(db.Set<StandaloneProviderTextEvent>(), x =>
        {
            if (!StandaloneProviderTextEventRules.Valid(x)) throw Refused("standalone text event shape is invalid");
            independentEvents.Add(x);
            Add($"standalone-text:{x.OperationId:N}:{x.Phase}", new
            {
                x.OperationId, x.Phase, x.RequestId, x.Version, x.ActorId, x.LibraryId, x.ItemId,
                x.ExpectedItemRevision, x.ExpectedHistoryRevision, x.SourceAlias, x.ScopeDigest,
                x.CandidateDigest, x.SelectionDigest, x.Status, x.ResultItemRevision, x.ResultHistoryRevision,
                x.SnapshotDigest, RecordedAt = x.RecordedAt.UtcDateTime
            });
        });
        foreach (var group in independentEvents.GroupBy(e => e.OperationId))
        {
            var intent = group.SingleOrDefault(e => e.Phase == 1);
            var terminal = group.SingleOrDefault(e => e.Phase == 2);
            if (intent == null || terminal != null && !StandaloneProviderTextEventRules.MatchingTerminal(intent, terminal))
                throw Refused("standalone text terminal does not match its intent");
        }
        await Read(db.Set<WorkMetadataSyncTarget>(), x => Add($"target:{x.Id:N}", x));
        await Read(db.Set<WorkMetadataSyncReceipt>(), x => Add($"receipt:{x.Id:N}", new
        { x.Id, x.TargetId, x.ItemId, x.MetadataRevision, x.AuthorityRevision, x.PolicyRevision, x.TargetRevision,
            x.State, x.ExpectedVersion, x.ExpectedDigest, x.ActualVersion, x.ActualDigest, x.DesiredDigest, x.Error, x.Attempts,
            UpdatedAt = x.UpdatedAt.UtcDateTime, x.Revision }));
        return new(rows);
    }

    internal async Task<bool> VerifyAndDeactivateAsync(OpenListDbContext db, DateTimeOffset time, CancellationToken ct)
    {
        var restored = await CaptureAsync(db, ct);
        if (_evidence.Any(x => !restored._evidence.TryGetValue(x.Key, out var digest) || digest != x.Value))
            throw Refused("archive omits or changes current authority, revisions, assets or operation evidence");
        // Never replay stale or ambiguous physical work. Unknown and completed attempts retain exact
        // evidence and can only be handled under a new explicit review; fresh targets are required.
        var targets = await db.Set<WorkMetadataSyncTarget>().Where(x => x.Enabled).ExecuteUpdateAsync(x =>
            x.SetProperty(y => y.Enabled, false).SetProperty(y => y.Revision, y => y.Revision + 1), ct);
        var operations = await db.Set<WorkMetadataOperation>().Where(x => x.State == "awaiting_confirmation" || x.State == "refresh_claimed")
            .ExecuteUpdateAsync(x => x.SetProperty(y => y.State, "superseded").SetProperty(y => y.Error, "restored_requires_review")
                .SetProperty(y => y.Revision, y => y.Revision + 1), ct);
        var receipts = await db.Set<WorkMetadataSyncReceipt>().Where(x => x.State == "pending" || x.State == "offline" ||
            x.State == "read_only" || x.State == "conflict" || x.State == "rate_limited")
            .ExecuteUpdateAsync(x => x.SetProperty(y => y.State, "superseded").SetProperty(y => y.Error, "restored_requires_review")
                .SetProperty(y => y.UpdatedAt, time).SetProperty(y => y.Revision, y => y.Revision + 1), ct);
        return targets + operations + receipts > 0;
    }
}