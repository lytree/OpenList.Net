using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Services;

internal static class MediaWorkflow
{
    internal static string Hash(string input) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));

    internal static string Identity(Storage s) =>
        MountService.ConfiguredIdentity(s.Id, s.MountPath, s.Driver, s.Addition);

    internal static Storage? Resolve(IEnumerable<Storage> stores, string path)
    {
        var store = stores.Where(s => MediaScanRootPlan.Contains(s.MountPath, path))
            .OrderByDescending(s => s.MountPath.Length).FirstOrDefault();
        return store is { Disabled: false } ? store : null;
    }

    internal static async Task ObserveAsync(OpenListDbContext db, long libraryId,
        IReadOnlyList<MediaFileCandidate> files, CancellationToken ct)
    {
        var stores = await db.Storages.AsNoTracking().ToListAsync(ct);
        var paths = files.Select(f => Hash(f.Path.ToUpperInvariant())).Distinct().ToArray();
        var known = await db.Set<ResourceCatalogEntry>()
            .Where(r => r.ActivePathDigest != null && paths.Contains(r.ActivePathDigest)).ToListAsync(ct);
        var ids = known.Select(r => r.Id).ToArray();
        var candidates = await db.Set<ResourceDiscoveryCandidate>().Where(c => c.LibraryId == libraryId &&
            ids.Contains(c.ResourceId)).ToDictionaryAsync(c => c.ResourceId, ct);
        foreach (var file in files.DistinctBy(f => f.Path))
        {
            if (!MediaScanRootPlan.IsCanonicalPath(file.Path) || Resolve(stores, file.Path) is not { } store)
                throw new MediaScanIncompleteException(MediaScanFailureCodes.RootConflict, file.Path);
            var identity = Identity(store);
            var digest = Hash(file.Path.ToUpperInvariant());
            var resource = known.FirstOrDefault(r => r.StorageIdentity == identity && r.ActivePathDigest == digest);
            if (resource == null)
            {
                resource = new ResourceCatalogEntry { Id = Guid.NewGuid(), CurrentPath = file.Path,
                    StorageId = store.Id, StorageIdentity = identity, ActivePathDigest = digest, Size = file.Size };
                db.Add(resource);
                known.Add(resource);
            }
            if (resource.CurrentPath != file.Path) throw new MediaScanIncompleteException(MediaScanFailureCodes.RootConflict, file.Path);
            var fingerprint = Hash($"{identity}:{digest}:{file.Size}:{file.Modified.UtcTicks}");
            if (!candidates.TryGetValue(resource.Id, out var candidate))
            {
                candidate = new ResourceDiscoveryCandidate { LibraryId = libraryId, ResourceId = resource.Id,
                    ObservedRevision = resource.Revision, ScopeDigest = fingerprint };
                db.Add(candidate);
                candidates.Add(resource.Id, candidate);
                db.Add(new MediaDispatch { Id = Guid.NewGuid(), Consumer = "events", Kind = "resource.discovered",
                    Payload = resource.Id.ToString("N") });
            }
            else if (candidate.ScopeDigest != fingerprint)
            {
                candidate.Status = "review";
                candidate.ScopeDigest = fingerprint;
                candidate.Revision++;
            }
        }
        await db.SaveChangesAsync(ct);
    }

    internal static async Task<MediaWorkflowPolicy?> PolicyAsync(OpenListDbContext db, MediaItem item, CancellationToken ct)
    {
        var owner = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleOrDefaultAsync(x => x.ItemId == item.Id, ct);
        var primary = owner?.PrimaryLibraryId ?? item.LibraryId;
        return await db.Set<MediaWorkflowPolicy>().AsNoTracking().SingleOrDefaultAsync(p => p.LibraryId == primary, ct);
    }

    internal static async Task ShareProgressAsync(OpenListDbContext db, UserMediaFileState state, CancellationToken ct)
    {
        var link = await db.Set<MediaFileResourceLink>().AsNoTracking().SingleOrDefaultAsync(l =>
            l.FileId == state.FileId && l.ItemId == state.ItemId && db.MediaItems.Any(i => i.Id == l.ItemId &&
                db.Set<MediaWorkflowPolicy>().Any(p => p.LibraryId == i.LibraryId)), ct);
        if (link == null) return;
        var progress = await db.Set<MediaUnitProgress>().FindAsync([state.UserId, link.UnitId], ct);
        if (progress == null)
        {
            progress = new MediaUnitProgress { UserId = state.UserId, UnitId = link.UnitId };
            db.Add(progress);
        }
        else progress.Revision++;
        progress.PositionSeconds = state.PositionSeconds;
        progress.DurationSeconds = state.DurationSeconds;
        progress.Watched = state.Watched;
        progress.LastPlayedAt = state.LastPlayedAt;
        progress.UpdatedAt = state.UpdatedAt;
        var siblings = await db.Set<MediaFileResourceLink>().Where(l => l.UnitId == link.UnitId &&
            l.FileId != link.FileId && db.MediaFiles.Any(f => f.Id == l.FileId && f.ItemId == state.ItemId))
            .Select(l => l.FileId).ToListAsync(ct);
        var existing = await db.UserMediaFileStates.Where(s => s.UserId == state.UserId && siblings.Contains(s.FileId))
            .ToDictionaryAsync(s => s.FileId, ct);
        foreach (var id in siblings)
        {
            if (!existing.TryGetValue(id, out var sibling))
            {
                sibling = new UserMediaFileState { UserId = state.UserId, ItemId = state.ItemId, FileId = id };
                db.Add(sibling);
            }
            sibling.PositionSeconds = state.PositionSeconds;
            sibling.DurationSeconds = state.DurationSeconds;
            sibling.Watched = state.Watched;
            sibling.LastPlayedAt = state.LastPlayedAt;
            sibling.UpdatedAt = state.UpdatedAt;
        }
    }

    internal static async Task StoreAsync(OpenListDbContext db, long itemId, string kind, byte[] data, CancellationToken ct)
    {
        var digest = Convert.ToHexString(SHA256.HashData(data));
        var asset = await db.Set<MediaWorkAsset>().FindAsync([itemId, kind], ct);
        if (asset == null)
        {
            asset = new MediaWorkAsset { ItemId = itemId, Kind = kind };
            db.Add(asset);
        }
        else if (asset.Digest == digest) return;
        else asset.Revision++;
        asset.Digest = digest;
        asset.Content = data;
        var records = await db.Set<MediaSyncRecord>().Where(x => x.ItemId == itemId && x.Kind == kind).ToListAsync(ct);
        var files = await db.MediaFiles.Where(x => x.ItemId == itemId && x.SourceRootDraftId == null).Select(x => x.Id).ToListAsync(ct);
        foreach (var id in files)
        {
            var record = records.SingleOrDefault(r => r.FileId == id);
            if (record == null) db.Add(new MediaSyncRecord { ItemId = itemId, FileId = id, Kind = kind });
            else { record.Status = "pending"; record.Revision++; }
        }
    }
}
