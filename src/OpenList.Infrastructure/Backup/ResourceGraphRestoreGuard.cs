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
    private readonly Dictionary<(Guid Operation, Guid Resource), string> _locations;
    private readonly Dictionary<string, string> _authority;

    private ResourceGraphRestoreGuard(Dictionary<Guid, string> receipts,
        Dictionary<(Guid Operation, Guid Resource), string> locations, Dictionary<long, string> queue, Dictionary<string, string> authority)
    {
        _receipts = receipts;
        _locations = locations;
        _queue = queue;
        _authority = authority;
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
        if (receipts.Count > MaxRecords || locations.Count > MaxRecords || queue.Count > MaxRecords)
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
        // Immutable receipts alone are not sufficient: a manipulated archive could retain
        // a receipt while rolling back the corresponding ownership, path or source row.
        var authority = new Dictionary<string, string>(StringComparer.Ordinal);
        async Task AddAuthority<T>(string tag, Func<T, string> key) where T : class
        {
            var rows = await db.Set<T>().AsNoTracking().Take(MaxRecords + 1).ToListAsync(ct);
            if (rows.Count > MaxRecords) throw Refused("authority rows exceed recovery limits");
            foreach (var row in rows) authority.Add(tag + ":" + key(row), Digest(row));
        }
        await AddAuthority<ResourceCatalogEntry>("resource", x => x.Id.ToString("N"));
        await AddAuthority<ResourceNativeIdentity>("native", x => x.ResourceId.ToString("N"));
        await AddAuthority<ResourceDiscoveryCandidate>("candidate", x => $"{x.LibraryId}:{x.ResourceId:N}");
        await AddAuthority<MediaWorkOwnership>("owner", x => $"{x.ItemId}");
        await AddAuthority<MediaLibraryItemLink>("membership", x => $"{x.LibraryId}:{x.ItemId}");
        await AddAuthority<MediaPlaybackUnit>("unit", x => x.Id.ToString("N"));
        await AddAuthority<MediaFileResourceLink>("file", x => $"{x.FileId}");
        await AddAuthority<MediaLibrarySourceLink>("source", x => $"{x.LibraryId}:{x.ItemId}:{x.FileId}");
        return new ResourceGraphRestoreGuard(receiptHashes, locationHashes, queueHashes, authority);
    }

    internal async Task VerifyAsync(OpenListDbContext db, CancellationToken ct)
    {
        var restored = await CaptureAsync(db, ct);
        if (_receipts.Any(x => !restored._receipts.TryGetValue(x.Key, out var value) || value != x.Value) ||
            _locations.Any(x => !restored._locations.TryGetValue(x.Key, out var value) || value != x.Value) ||
            _queue.Any(x => !restored._queue.TryGetValue(x.Key, out var value) || value != x.Value) ||
            _authority.Any(x => !restored._authority.TryGetValue(x.Key, out var value) || value != x.Value) ||
            ((_receipts.Count != 0 || _authority.Count != 0) && restored._authority.Count != _authority.Count))
            throw Refused("backup omits or changes previously confirmed operation evidence");
    }
}
