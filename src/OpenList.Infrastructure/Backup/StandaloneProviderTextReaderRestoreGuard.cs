using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Backup;

// P4d1d: exact current-store ledger only. A backup is never authority to
// create, remove or roll back reader grant evidence. Restore only revokes:
// it does not capture a reader, recompute a historic scope, or enable a route.
internal sealed class StandaloneProviderTextReaderRestoreGuard
{
    private const int MaxRows = 10_000;
    private const int MaxReceiptLength = 8192;
    private static readonly string[] KeyColumns = ["ReaderId", "LibraryId", "ItemId", "Sequence"];
    private readonly State before;
    private readonly OpenListDbContext origin;
    private readonly DbTransaction restoreTransaction;
    private readonly BackupMaintenanceGate maintenance;
    private StandaloneProviderTextReaderRestoreGuard(State before, OpenListDbContext origin,
        DbTransaction restoreTransaction, BackupMaintenanceGate maintenance)
    { this.before = before; this.origin = origin; this.restoreTransaction = restoreTransaction; this.maintenance = maintenance; }
    internal bool HasEvidence => before.Epoch != null;

    private sealed record Identity(long LibraryId, long ItemId, long ActorId,
        DateTimeOffset LibraryCreatedAt, DateTimeOffset ItemCreatedAt, long OwnershipRevision, bool Archived);
    private sealed record State(StandaloneProviderTextReaderEpoch? Epoch,
        List<StandaloneProviderTextReaderGrantEvent> Rows, List<Identity> Identities);
    private sealed record ReceiptHint(Guid RequestId, string ResultJson);

    private static BackupException Refused(bool importing, string detail) =>
        new("Standalone text reader evidence " + (importing ? "import" : "restore") + " is closed: " + detail, 409);

    internal static bool IsEventTable(BackupTable table) =>
        table.EntityClrType == typeof(StandaloneProviderTextReaderGrantEvent);
    internal static string ExportOrder(BackupTable table) => IsEventTable(table)
        ? " ORDER BY " + string.Join(", ", KeyColumns.Select(c => BackupTable.Quote(c) + " ASC")) : "";

    // Export order follows the actual composite EF key, not the existing
    // alphabetical manifest column/PK metadata. No other table is reordered.
    internal sealed class RowOrder
    {
        private (long Reader,long Library,long Item,long Sequence)? prior;
        private int count;
        internal void Check(BackupTable table, IReadOnlyDictionary<string, object?> row)
        {
            if (!IsEventTable(table)) return;
            if (++count > MaxRows) throw Refused(true, "event inventory exceeds safe restore limit");
            if (row.GetValueOrDefault("ReaderId") is not long reader || reader <= 0 ||
                row.GetValueOrDefault("LibraryId") is not long library || library <= 0 ||
                row.GetValueOrDefault("ItemId") is not long item || item <= 0 ||
                row.GetValueOrDefault("Sequence") is not long seq || seq <= 0)
                throw Refused(true, "invalid event key");
            var key = (reader, library, item, seq);
            if (prior is { } p && Comparer<(long,long,long,long)>.Default.Compare(key, p) <= 0)
                throw Refused(true, "event rows must be strictly ordered by actual composite key");
            var sameChain = prior is { } q && q.Reader == reader && q.Library == library && q.Item == item;
            if (sameChain ? prior!.Value.Sequence == long.MaxValue || seq != prior.Value.Sequence + 1 : seq != 1)
                throw Refused(true, "event sequence is not contiguous");
            prior = key;
        }
    }

    private static bool Equal<T>(T first, T second) =>
        JsonSerializer.Serialize(first) == JsonSerializer.Serialize(second);

    private static async Task<State> Capture(OpenListDbContext db, bool importing, CancellationToken ct)
    {
        var epochs = await db.Set<StandaloneProviderTextReaderEpoch>().AsNoTracking().Take(2).ToListAsync(ct);
        var rows = await db.Set<StandaloneProviderTextReaderGrantEvent>().AsNoTracking()
            .OrderBy(r => r.ReaderId).ThenBy(r => r.LibraryId).ThenBy(r => r.ItemId).ThenBy(r => r.Sequence)
            .Take(MaxRows + 1).ToListAsync(ct);
        if (epochs.Count == 0 && rows.Count == 0) return new(null, rows, []);
        if (epochs.Count != 1 || rows.Count == 0 || rows.Count > MaxRows ||
            !StandaloneProviderTextReaderEvidenceRules.ValidEpoch(epochs[0]))
            throw Refused(importing, "epoch and ledger inventory must be complete");
        var epoch = epochs[0];
        // Check the complete history, including inactive grants. A revision is
        // never associated with multiple origins, nor may a GUID be rebased.
        var revisions = new Dictionary<long, Guid> { [epoch.Revision] = epoch.Epoch };
        var values = new Dictionary<Guid, long> { [epoch.Epoch] = epoch.Revision };
        var requests = new HashSet<Guid>();
        foreach (var row in rows)
        {
            if (!StandaloneProviderTextReaderEvidenceRules.Valid(row) || row.EpochRevision > epoch.Revision ||
                !requests.Add(row.RequestId) ||
                revisions.TryGetValue(row.EpochRevision, out var existing) && existing != row.Epoch ||
                values.TryGetValue(row.Epoch, out var revision) && revision != row.EpochRevision)
                throw Refused(importing, "epoch history or event identity is invalid");
            revisions[row.EpochRevision] = row.Epoch; values[row.Epoch] = row.EpochRevision;
        }
        if (requests.Overlaps(values.Keys)) throw Refused(importing, "request and epoch namespaces collide");
        if (!await NamespaceAvailable(db, requests.Concat(values.Keys).ToHashSet(), ct))
            throw Refused(importing, "ledger namespace collides with existing operation evidence");

        var identities = new List<Identity>();
        foreach (var group in rows.GroupBy(r => (r.ReaderId, r.LibraryId, r.ItemId)))
        {
            var chain = group.ToArray();
            if (!StandaloneProviderTextReaderEvidenceRules.ValidChain(chain) ||
                chain[^1].Action == "allow" && (chain[^1].Epoch != epoch.Epoch || chain[^1].EpochRevision != epoch.Revision))
                throw Refused(importing, "grant chain is not complete in the current durable epoch");
        }
        foreach (var group in rows.GroupBy(r => (r.LibraryId, r.ItemId)).OrderBy(g => g.Key.LibraryId).ThenBy(g => g.Key.ItemId))
        {
            ct.ThrowIfCancellationRequested();
            var lib = await db.MediaLibraries.AsNoTracking().Where(l => l.Id == group.Key.LibraryId)
                .Select(l => new { l.CreatedBy, l.CreatedAt }).SingleOrDefaultAsync(ct);
            var item = await db.MediaItems.IgnoreQueryFilters().AsNoTracking()
                .Where(i => i.Id == group.Key.ItemId && i.LibraryId == group.Key.LibraryId &&
                    i.WorkOrigin == MediaWorkOrigin.Standalone && i.DirectoryPath == null)
                .Select(i => new { i.CreatedAt }).SingleOrDefaultAsync(ct);
            var owner = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleOrDefaultAsync(o =>
                o.ItemId == group.Key.ItemId && o.PrimaryLibraryId == group.Key.LibraryId, ct);
            if (lib == null || lib.CreatedBy <= 0 || item == null || owner == null || owner.Revision <= 0)
                throw Refused(importing, "original standalone work ownership is missing");
            var identity = new Identity(group.Key.LibraryId, group.Key.ItemId, lib.CreatedBy,
                lib.CreatedAt.ToUniversalTime(), item.CreatedAt.ToUniversalTime(), owner.Revision, owner.Archived);
            foreach (var row in group)
            {
                var scope = StandaloneProviderTextReaderEvidenceRules.ReadScope(row);
                if (scope == null || row.Action != "restore_revoke" && row.ActorId != identity.ActorId ||
                    !scope.LibraryCreatedAt.EqualsExact(identity.LibraryCreatedAt) ||
                    !scope.ItemCreatedAt.EqualsExact(identity.ItemCreatedAt))
                    throw Refused(importing, "historic actor or work identity changed");
                // Historical proof is checked against its actual terminal.
                // It is not re-derived from current root/ACL or current text.
                if (!await db.Set<StandaloneProviderTextEvent>().AsNoTracking().AnyAsync(e =>
                    e.OperationId == scope.LastProviderOperationId && e.RequestId == scope.LastProviderRequestId &&
                    e.LibraryId == identity.LibraryId && e.ItemId == identity.ItemId && e.ActorId == identity.ActorId &&
                    e.Phase == 2 && e.Status == "applied" &&
                    e.ResultItemRevision == scope.LastProviderResultItemRevision &&
                    e.ResultHistoryRevision == scope.LastProviderResultHistoryRevision &&
                    e.SnapshotDigest == scope.LastProviderSnapshotDigest, ct))
                    throw Refused(importing, "historical provider terminal proof is missing");
            }
            identities.Add(identity);
        }
        return new(epoch, rows, identities);
    }

    // Full restore already has bounded graph/provider/poster guards. Check only
    // relevant namespaces here; don't obtain any user record or text payload.
    private static async Task<bool> NamespaceAvailable(OpenListDbContext db, HashSet<Guid> ids, CancellationToken ct)
    {
        if (ids.Contains(Guid.Empty)) return false;
        if (ids.Count == 0) return true;
        var keys = ids.ToArray();
        if (await db.Set<StandaloneProviderTextEvent>().AnyAsync(e => keys.Contains(e.OperationId) || keys.Contains(e.RequestId), ct) ||
            await db.Set<StandalonePosterEvent>().AnyAsync(e => keys.Contains(e.OperationId) || keys.Contains(e.RequestId), ct) ||
            // B2's own row/epoch IDs reserve a namespace; its ScopeJson
            // legitimately contains C grant and provider references.
            await db.Set<StandalonePosterReaderGrantEvent>().AnyAsync(e => keys.Contains(e.RequestId) || keys.Contains(e.Epoch), ct) ||
            await db.Set<StandalonePosterReaderEpoch>().AnyAsync(e => keys.Contains(e.Epoch), ct) ||
            await db.Set<ResourceGraphReceipt>().AnyAsync(e => keys.Contains(e.RequestId), ct)) return false;
        var receipts = await db.Set<ResourceGraphReceipt>().AsNoTracking().Take(MaxRows + 1)
            .Select(r => new ReceiptHint(r.RequestId, r.ResultJson)).ToListAsync(ct);
        if (receipts.Count > MaxRows) return false;
        var needles = keys.Select(k => k.ToString("D")).ToArray();
        foreach (var receipt in receipts)
        {
            ct.ThrowIfCancellationRequested();
            var candidate = receipt.ResultJson.Contains("\\u", StringComparison.Ordinal) ||
                needles.Any(needle => receipt.ResultJson.Contains(needle, StringComparison.OrdinalIgnoreCase));
            if (!candidate) continue;
            if (receipt.ResultJson.Length > MaxReceiptLength) return false;
            try
            {
                using var doc = JsonDocument.Parse(receipt.ResultJson);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                if (Duplicate(root)) return false;
                if (!root.TryGetProperty("Binding", out var binding)) continue;
                if (binding.ValueKind != JsonValueKind.Object || Duplicate(binding)) return false;
                if (binding.TryGetProperty("PreviewId", out var id) &&
                    (id.ValueKind != JsonValueKind.String || !id.TryGetGuid(out var value) || ids.Contains(value))) return false;
            }
            catch (JsonException) { return false; }
        }
        return true;
    }

    private static bool Duplicate(JsonElement node) =>
        node.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Any(g => g.Count() != 1);

    internal static async Task<StandaloneProviderTextReaderRestoreGuard> CaptureAsync(OpenListDbContext db,
        DbTransaction transaction, BackupMaintenanceGate maintenance, CancellationToken ct)
    {
        if (!maintenance.IsRestoring || db.Database.CurrentTransaction is not { } active ||
            !ReferenceEquals(active.GetDbTransaction(), transaction) || transaction.IsolationLevel != IsolationLevel.Serializable)
            throw Refused(false, "requires the actual serializable restore transaction and maintenance gate");
        return new(await Capture(db, false, ct), db, transaction, maintenance);
    }

    private void RequireTransaction(OpenListDbContext db, DbTransaction transaction)
    {
        if (!maintenance.IsRestoring || !ReferenceEquals(db, origin) || !ReferenceEquals(transaction, restoreTransaction) ||
            db.Database.CurrentTransaction is not { } active || !ReferenceEquals(active.GetDbTransaction(), transaction) ||
            transaction.IsolationLevel != IsolationLevel.Serializable)
            throw Refused(false, "requires the actual captured serializable restore transaction and maintenance gate");
    }

    // RESTRICT self-FK is intentionally kept enabled. Delete child first,
    // exact proven row only. Other tables keep the existing delete behavior.
    internal async Task DeleteEventRowsAsync(OpenListDbContext db, BackupTable table, DbTransaction transaction, CancellationToken ct)
    {
        RequireTransaction(db, transaction);
        if (!IsEventTable(table)) throw Refused(false, "invalid grant table");
        var names = KeyColumns.Append("EventDigest").ToArray();
        var columns = names.Select(n => table.Columns.Single(c => c.Name == n)).ToArray();
        if (columns.Any(c => c.TypeMapping == null)) throw Refused(false, "invalid event column mapping");
        foreach (var row in before.Rows.AsEnumerable().Reverse())
        {
            await using var command = transaction.Connection!.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"DELETE FROM {table.QualifiedName} WHERE {string.Join(" AND ", names.Select((name, i) => BackupTable.Quote(name) + " = @p" + i))}";
            object[] values = [row.ReaderId, row.LibraryId, row.ItemId, row.Sequence, row.EventDigest];
            for (var i = 0; i < names.Length; ++i)
                BackupSchema.AddParameter(command, $"@p{i}", values[i], columns[i]);
            if (await command.ExecuteNonQueryAsync(ct) != 1)
                throw Refused(false, "exact historic grant row could not be removed within restore");
        }
    }

    internal async Task VerifyImportedAsync(OpenListDbContext db, DbTransaction transaction, CancellationToken ct)
    {
        RequireTransaction(db, transaction);
        var actual = await Capture(db, true, ct);
        if (!Equal(before.Epoch, actual.Epoch) || !Equal(before.Rows, actual.Rows) ||
            !Equal(before.Identities, actual.Identities))
            throw Refused(true, "archive must match exact current ledger and epoch; no migration from another store or older archive");
    }

    private static DateTimeOffset Micros(DateTimeOffset time) =>
        new(time.UtcTicks - time.UtcTicks % 10, TimeSpan.Zero);

    internal async Task<bool> RotateAndRevokeAsync(OpenListDbContext db, IReadOnlyList<BackupTable> schemas,
        DbTransaction transaction, DateTimeOffset time, CancellationToken ct)
    {
        RequireTransaction(db, transaction);
        await VerifyImportedAsync(db, transaction, ct);
        if (before.Epoch == null) return false;
        var prior = before.Epoch;
        var now = Micros(time);
        var tails = before.Rows.GroupBy(r => (r.ReaderId, r.LibraryId, r.ItemId))
            .Select(g => g.Last()).Where(r => r.Action == "allow").ToArray();
        if (prior.Revision == long.MaxValue || now < prior.UpdatedAt ||
            before.Rows.Any(r => r.RecordedAt > now) || before.Rows.Count + tails.Length > MaxRows ||
            tails.Any(r => r.Sequence >= StandaloneProviderTextReaderEvidenceRules.MaximumChain))
            throw Refused(false, "new revocation cannot be appended safely");
        var next = new StandaloneProviderTextReaderEpoch
            { Id = 1, Epoch = Guid.NewGuid(), Revision = prior.Revision + 1, UpdatedAt = now };
        var appended = new List<StandaloneProviderTextReaderGrantEvent>();
        var generated = new HashSet<Guid> { next.Epoch };
        var historic = before.Rows.SelectMany(r => new[] { r.RequestId, r.Epoch }).Append(prior.Epoch).ToHashSet();
        foreach (var tail in tails)
        {
            var row = new StandaloneProviderTextReaderGrantEvent
            {
                ReaderId = tail.ReaderId, LibraryId = tail.LibraryId, ItemId = tail.ItemId,
                Sequence = tail.Sequence + 1, PriorSequence = tail.Sequence, PreviousDigest = tail.EventDigest,
                RequestId = Guid.NewGuid(), Version = 1, Action = "restore_revoke", ActorId = 0,
                Epoch = next.Epoch, EpochRevision = next.Revision, ScopeJson = tail.ScopeJson,
                ScopeDigest = tail.ScopeDigest, RecordedAt = now
            };
            row.EventDigest = StandaloneProviderTextReaderEvidenceRules.EventFingerprint(row);
            if (!generated.Add(row.RequestId) || !StandaloneProviderTextReaderEvidenceRules.Valid(row))
                throw Refused(false, "invalid new revocation identity");
            appended.Add(row);
        }
        if (generated.Overlaps(historic) || !StandaloneProviderTextReaderEvidenceRules.ValidEpoch(next) ||
            !await NamespaceAvailable(db, generated, ct))
            throw Refused(false, "new epoch or revocation namespace collision");

        // This is the only restore-time epoch mutation, fenced by exact prior
        // epoch. Event rows are appended, not updated. No tracked SaveChanges.
        if (await db.Set<StandaloneProviderTextReaderEpoch>().Where(e => e.Id == 1 && e.Epoch == prior.Epoch &&
                e.Revision == prior.Revision && e.UpdatedAt == prior.UpdatedAt)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.Epoch, next.Epoch).SetProperty(e => e.Revision, next.Revision)
                .SetProperty(e => e.UpdatedAt, next.UpdatedAt), ct) != 1)
            throw Refused(false, "exact prior epoch changed");
        var table = schemas.Single(IsEventTable);
        foreach (var row in appended)
        {
            await using var command = transaction.Connection!.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"INSERT INTO {table.QualifiedName} ({string.Join(", ", table.Columns.Select(c => BackupTable.Quote(c.Name)))}) VALUES ({string.Join(", ", table.Columns.Select((_, i) => $"@p{i}"))})";
            for (var i = 0; i < table.Columns.Count; ++i)
            {
                var column = table.Columns[i];
                var property = typeof(StandaloneProviderTextReaderGrantEvent).GetProperty(column.Name);
                if (property == null || column.TypeMapping == null)
                    throw Refused(false, "invalid restore revocation mapping");
                BackupSchema.AddParameter(command, $"@p{i}", property.GetValue(row), column);
            }
            if (await command.ExecuteNonQueryAsync(ct) != 1)
                throw Refused(false, "restore revocation row was not appended exactly once");
        }
        var expected = before.Rows.Concat(appended).OrderBy(r => r.ReaderId).ThenBy(r => r.LibraryId)
            .ThenBy(r => r.ItemId).ThenBy(r => r.Sequence).ToArray();
        var after = await Capture(db, true, ct);
        if (!Equal(next, after.Epoch) || !Equal(expected, after.Rows.ToArray()) ||
            !Equal(before.Identities, after.Identities) ||
            after.Rows.GroupBy(r => (r.ReaderId, r.LibraryId, r.ItemId)).Any(g => g.Last().Action == "allow"))
            throw Refused(false, "actual epoch and complete appended history readback is inconsistent");
        return true;
    }
}
