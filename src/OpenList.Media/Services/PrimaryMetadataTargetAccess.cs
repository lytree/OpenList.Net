using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;

namespace OpenList.Media.Services;

/// <summary>The host-side fence for the actual storage SDK, separate from the user-facing target DTO.</summary>
public sealed record PrimaryMetadataWriteScope(Storage Storage, long ConfigurationRevision,
    long LibraryId, long AuthorityRevision, long PolicyRevision, string RootIdentity, long RootVersion,
    string Parent, string RelativeParent, string RelativeTarget);

public static class PrimaryMetadataTargetAccess
{
    public static async Task<PrimaryMetadataWriteScope?> ResolveAsync(OpenListDbContext db,
        WorkMetadataSyncTarget expected, CancellationToken ct)
    {
        if (!expected.Enabled || expected.Revision <= 0 || !MediaScanRootPlan.IsCanonicalPath(expected.Path)) return null;
        var target = await db.Set<WorkMetadataSyncTarget>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == expected.Id, ct);
        if (target == null || !target.Enabled || target.Revision != expected.Revision || target.ItemId != expected.ItemId ||
            target.ResourceId != expected.ResourceId || target.ResourceRevision != expected.ResourceRevision ||
            target.StorageId != expected.StorageId || target.StorageIdentity != expected.StorageIdentity ||
            target.Path != expected.Path || target.PathDigest != expected.PathDigest || target.Kind != expected.Kind) return null;
        var resource = await db.Set<ResourceCatalogEntry>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == target.ResourceId, ct);
        if (resource == null || resource.Availability != "observed" || resource.Revision != target.ResourceRevision ||
            resource.StorageId != target.StorageId || resource.StorageIdentity != target.StorageIdentity ||
            !MediaScanRootPlan.IsCanonicalPath(resource.CurrentPath)) return null;
        var owner = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleOrDefaultAsync(x => x.ItemId == target.ItemId, ct);
        if (owner is not { Archived: false, PrimaryLibraryId: long library }) return null;
        var item = await db.MediaItems.AsNoTracking().SingleOrDefaultAsync(x => x.Id == target.ItemId, ct);
        if (item == null || item.AdditionalReadOnly) return null;
        var policy = await db.Set<PrimaryMetadataPolicy>().AsNoTracking().SingleOrDefaultAsync(x => x.LibraryId == library, ct);
        if (policy == null || !await db.Set<MediaLibraryItemLink>().AnyAsync(m => m.LibraryId == library && m.ItemId == item.Id && m.Status == "included", ct)) return null;
        if (!await HasCurrentSourceAsync(db, item.Id, library, resource.Id, ct)) return null;
        if (await db.Set<LibraryProfile>().AnyAsync(p => p.LibraryId == library && p.Offline, ct)) return null;
        foreach (var id in new[] {library, item.LibraryId}.Distinct())
            if (await db.MediaContentPublications.AnyAsync(x => x.LibraryId == id, ct) ||
                await db.MediaContentPublicationStates.AnyAsync(x => x.LibraryId == id, ct) ||
                await db.MediaContentPublicationHistories.AnyAsync(x => x.LibraryId == id, ct) ||
                await db.MediaContentDrafts.AnyAsync(x => x.LibraryId == id, ct)) return null;
        var slash = resource.CurrentPath.LastIndexOf('/');
        var dot = resource.CurrentPath.LastIndexOf('.');
        var extension = target.Kind switch { "nfo" => ".nfo", "poster" => "-poster.jpg", "backdrop" => "-fanart.jpg", _ => null };
        if (extension == null || dot <= slash + 1 || resource.CurrentPath[..dot] + extension != target.Path ||
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target.Path.ToUpperInvariant()))) != target.PathDigest) return null;
        var parent = MetaAccess.Parent(target.Path);
        var roots = await MediaActiveRootResolver.CaptureAsync(db, ct);
        if (!roots.OwnsForMutation(library, resource.CurrentPath) || !roots.OwnsForMutation(library, target.Path) ||
            !roots.OwnsForMutation(library, parent) || roots.Resolve(parent) is not { } root ||
            !MediaRootPath.HasValidIdentity(root.Identity, root.Version)) return null;
        // A background sidecar must not bypass hidden/password-scoped paths, even as an internal actor.
        var guarded = await db.Metas.AsNoTracking().Where(m => (m.Password != null && m.Password != "") || (m.Hide != null && m.Hide != "")).Take(1001).ToListAsync(ct);
        if (guarded.Count > 1000 || guarded.Any(m => MetaAccess.MetaCoversPath(m.Path, resource.CurrentPath, true) ||
            MetaAccess.MetaCoversPath(m.Path, target.Path, true) || MetaAccess.MetaCoversPath(m.Path, parent, true))) return null;
        var storage = await db.Storages.AsNoTracking().SingleOrDefaultAsync(x => x.Id == resource.StorageId, ct);
        if (storage == null || storage.Disabled || !string.Equals(storage.Driver, "S3", StringComparison.OrdinalIgnoreCase) ||
            MountService.ConfiguredIdentity(storage.Id, storage.MountPath, storage.Driver, storage.Addition) != resource.StorageIdentity ||
            !MediaRootPath.Contains(storage.MountPath, parent)) return null;
        var relativeParent = storage.MountPath == "/" ? parent : parent == storage.MountPath ? "/" : parent[storage.MountPath.Length..];
        var revision = storage.UpdatedAt.UtcTicks;
        if (revision <= 0) return null;
        return new(storage, revision, library, owner.Revision, policy.Revision, root.Identity!, root.Version,
            parent, relativeParent, "/" + MetaAccess.Name(target.Path));
    }

    internal static Task<bool> HasCurrentSourceAsync(OpenListDbContext db, long itemId, long libraryId,
        Guid resourceId, CancellationToken ct) =>
        (from link in db.Set<MediaFileResourceLink>().AsNoTracking()
         join member in db.Set<MediaLibrarySourceLink>().AsNoTracking()
            on new { link.ItemId, link.FileId } equals new { member.ItemId, member.FileId }
         join file in db.MediaFiles.AsNoTracking() on new { link.ItemId, link.FileId } equals new { file.ItemId, FileId = file.Id }
         join resource in db.Set<ResourceCatalogEntry>().AsNoTracking() on link.ResourceId equals resource.Id
         where link.ItemId == itemId && link.ResourceId == resourceId && member.LibraryId == libraryId &&
            member.Status == "included" && resource.Availability == "observed" &&
            file.Availability == MediaAvailability.Available && file.Path == resource.CurrentPath &&
            resource.Size != null && resource.Size == file.Size &&
            file.SourceRootDraftId == null && file.SourceRootIdentity == null && file.SourceRootVersion == null &&
            file.SourceRootGeneration == null
         select file.Id).AnyAsync(ct);

    public static bool Same(PrimaryMetadataWriteScope a, PrimaryMetadataWriteScope b) =>
        a.Storage.Id == b.Storage.Id && a.Storage.MountPath == b.Storage.MountPath && a.Storage.Driver == b.Storage.Driver &&
        a.Storage.Addition == b.Storage.Addition && a.ConfigurationRevision == b.ConfigurationRevision &&
        a.LibraryId == b.LibraryId && a.AuthorityRevision == b.AuthorityRevision && a.PolicyRevision == b.PolicyRevision &&
        a.RootIdentity == b.RootIdentity && a.RootVersion == b.RootVersion && a.Parent == b.Parent &&
        a.RelativeParent == b.RelativeParent && a.RelativeTarget == b.RelativeTarget;
}