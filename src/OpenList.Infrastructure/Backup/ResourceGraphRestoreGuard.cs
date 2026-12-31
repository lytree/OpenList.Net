using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Backup;

/// <summary>
/// Shadow graph evidence is append-only even across full backup restores. This
/// doesn't activate a graph or grant file access; it prevents replay IDs and
/// stable-identity observations disappearing via a known older backup.
/// </summary>
internal sealed class ResourceGraphRestoreGuard
{
    private const int MaxRecords = 10_000;
    private const int MaxText = 8192;
    private readonly Dictionary<Guid, string> _receipts;
    private readonly Dictionary<long, string> _queue;
    private readonly Dictionary<Guid, string> _native;
    private readonly Dictionary<(Guid Operation, Guid Resource), string> _locations;

    private ResourceGraphRestoreGuard(Dictionary<Guid, string> receipts,
        Dictionary<(Guid Operation, Guid Resource), string> locations, Dictionary<long, string> queue, Dictionary<Guid,string> native)
    {
        _receipts = receipts;
        _locations = locations;
        _queue = queue;
        _native = native;
    }

    private static BackupException Refused(string detail) => new("Resource graph restore refused: " + detail, 409);
    private static string Digest<T>(T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        if (bytes.Length > MaxText * 6) throw Refused("evidence row exceeds recovery limits");
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    internal static async Task<ResourceGraphRestoreGuard> CaptureAsync(OpenListDbContext db, CancellationToken ct)
    {
        if (await db.Set<ResourceGraphReceipt>().AnyAsync(r => r.ResultJson.Length > MaxText || r.Fingerprint.Length > 64, ct) ||
            await db.Set<ResourceLocationHistory>().AnyAsync(l => l.CurrentPath.Length > 4096 ||
                (l.PreviousPath != null && l.PreviousPath.Length > 4096) || l.Result.Length > 32, ct))
            throw Refused("evidence text exceeds recovery limits");
        var receipts = await db.Set<ResourceGraphReceipt>().AsNoTracking()
            .Select(r => new { r.RequestId, r.ActorId, r.Fingerprint, r.ResultJson, r.RecordedAt })
            .Take(MaxRecords + 1).ToListAsync(ct);
        var locations = await db.Set<ResourceLocationHistory>().AsNoTracking()
            .Select(l => new { l.OperationId, l.ResourceId, l.PreviousPath, l.CurrentPath, l.Result, l.RecordedAt })
            .Take(MaxRecords + 1).ToListAsync(ct);
        var queue = await db.Set<ResourceIntakeQueueEntry>().AsNoTracking().Take(MaxRecords + 1).ToListAsync(ct);
        var native=await db.Set<ResourceNativeIdentity>().AsNoTracking().Take(MaxRecords+1).ToListAsync(ct);
        if (receipts.Count > MaxRecords || locations.Count > MaxRecords || queue.Count > MaxRecords || native.Count > MaxRecords)
            throw Refused("evidence history exceeds recovery limits");
        if (receipts.Any(r => r.ResultJson.Length > MaxText || r.Fingerprint.Length > 64) ||
            locations.Any(l => l.CurrentPath.Length > 4096 || (l.PreviousPath?.Length ?? 0) > 4096 || l.Result.Length > 32))
            throw Refused("evidence text exceeds recovery limits");
        // Offset representation may vary between SQLite and PostgreSQL; the UTC instant is canonical.
        var receiptHashes = receipts.ToDictionary(r => r.RequestId,
            r => Digest(new { r.RequestId, r.ActorId, r.Fingerprint, r.ResultJson, RecordedAt = r.RecordedAt.UtcDateTime }));
        var locationHashes = locations.ToDictionary(l => (l.OperationId, l.ResourceId),
            l => Digest(new { l.OperationId, l.ResourceId, l.PreviousPath, l.CurrentPath, l.Result, RecordedAt = l.RecordedAt.UtcDateTime }));
        var queueHashes = queue.ToDictionary(q => q.Id, q => Digest(new { q.Id, q.LibraryId, q.StorageId, q.StorageIdentity, q.PathDigest, q.VirtualPath, q.ObservationDigest, q.ContextDigest, q.Origin, q.DownloadId, q.Size, q.ObservationState, q.Status, q.Revision, ObservedAt = q.ObservedAt.UtcDateTime, q.LastRequestId }));
        return new ResourceGraphRestoreGuard(receiptHashes, locationHashes, queueHashes, native.ToDictionary(x=>x.ResourceId,x=>Digest(new {x.ResourceId,x.Driver,x.ScopeDigest,x.NativeObjectDigest})));
    }

    internal async Task VerifyAsync(OpenListDbContext db, CancellationToken ct)
    {
        var restored = await CaptureAsync(db, ct);
        if (_receipts.Any(x => !restored._receipts.TryGetValue(x.Key, out var value) || value != x.Value) ||
            _locations.Any(x => !restored._locations.TryGetValue(x.Key, out var value) || value != x.Value) ||
            _queue.Any(x => !restored._queue.TryGetValue(x.Key, out var value) || value != x.Value) ||
            _native.Any(x=>!restored._native.TryGetValue(x.Key,out var value)||value!=x.Value))
            throw Refused("backup omits or changes previously confirmed operation evidence");
    }
}
