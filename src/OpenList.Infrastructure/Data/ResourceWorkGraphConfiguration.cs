using Microsoft.EntityFrameworkCore;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Data;

/// <summary>Experimental additive graph, isolated from the existing media consumers and delete paths.</summary>
internal static class ResourceWorkGraphConfiguration
{
    public static void Apply(ModelBuilder b, string prefix)
    {
        b.Entity<ResourceCatalogEntry>(e =>
        {
            e.ToTable(prefix + "resource_catalog");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.StorageIdentity).HasMaxLength(64);
            e.Property(x => x.ActivePathDigest).HasMaxLength(64);
            e.Property(x => x.Availability).HasMaxLength(24);
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.HasIndex(x => new { x.StorageIdentity, x.ActivePathDigest }).IsUnique();
        });
        b.Entity<ResourceNativeIdentity>(e =>
        {
            e.ToTable(prefix + "resource_native_identities");
            e.HasKey(x => x.ResourceId);
            e.Property(x => x.Driver).HasMaxLength(128);
            e.Property(x => x.ScopeDigest).HasMaxLength(64);
            e.Property(x => x.NativeObjectDigest).HasMaxLength(64);
            e.HasIndex(x => new { x.Driver, x.ScopeDigest, x.NativeObjectDigest }).IsUnique();
            e.HasOne<ResourceCatalogEntry>().WithMany().HasForeignKey(x => x.ResourceId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<ResourceLocationHistory>(e =>
        {
            e.ToTable(prefix + "resource_location_history");
            e.HasKey(x => new { x.OperationId, x.ResourceId });
            e.Property(x => x.Result).HasMaxLength(32);
            e.HasOne<ResourceCatalogEntry>().WithMany().HasForeignKey(x => x.ResourceId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<ResourceDiscoveryCandidate>(e =>
        {
            e.ToTable(prefix + "resource_discovery_candidates");
            e.HasKey(x => new { x.LibraryId, x.ResourceId });
            e.Property(x => x.ScopeDigest).HasMaxLength(64);
            e.Property(x => x.Status).HasMaxLength(24);
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.HasOne<ResourceCatalogEntry>().WithMany().HasForeignKey(x => x.ResourceId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<MediaWorkOwnership>(e =>
        {
            e.ToTable(prefix + "media_work_ownership");
            e.HasKey(x => x.ItemId);
            e.Property(x => x.ItemId).ValueGeneratedNever();
            e.Property(x => x.Revision).IsConcurrencyToken();
            // Deliberately no FK to legacy MediaItem until legacy delete flow is migrated.
        });
        b.Entity<MediaLibraryItemLink>(e =>
        {
            e.ToTable(prefix + "media_library_item_links");
            e.HasKey(x => new { x.LibraryId, x.ItemId });
            e.Property(x => x.Status).HasMaxLength(24);
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.HasOne<MediaWorkOwnership>().WithMany().HasForeignKey(x => x.ItemId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<MediaPlaybackUnit>(e =>
        {
            e.ToTable(prefix + "media_playback_units");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasAlternateKey(x => new { x.Id, x.ItemId });
            e.Property(x => x.VersionLabel).HasMaxLength(256);
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.HasOne<MediaWorkOwnership>().WithMany().HasForeignKey(x => x.ItemId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<MediaFileResourceLink>(e =>
        {
            e.ToTable(prefix + "media_file_resource_links");
            e.HasKey(x => x.FileId);
            e.Property(x => x.FileId).ValueGeneratedNever();
            e.HasAlternateKey(x => new { x.FileId, x.ItemId });
            e.HasIndex(x => new { x.UnitId, x.ResourceId }).IsUnique();
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.HasOne<MediaPlaybackUnit>().WithMany()
                .HasForeignKey(x => new { x.UnitId, x.ItemId }).HasPrincipalKey(x => new { x.Id, x.ItemId }).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ResourceCatalogEntry>().WithMany().HasForeignKey(x => x.ResourceId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<MediaLibrarySourceLink>(e =>
        {
            e.ToTable(prefix + "media_library_source_links");
            e.HasKey(x => new { x.LibraryId, x.ItemId, x.FileId });
            e.Property(x => x.Status).HasMaxLength(24);
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.HasOne<MediaLibraryItemLink>().WithMany()
                .HasForeignKey(x => new { x.LibraryId, x.ItemId }).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<MediaFileResourceLink>().WithMany()
                .HasForeignKey(x => new { x.FileId, x.ItemId }).HasPrincipalKey(x => new { x.FileId, x.ItemId }).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<MediaUnitProgress>(e =>
        {
            e.ToTable(prefix + "media_unit_progress");
            e.HasKey(x => new { x.UserId, x.UnitId });
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.HasOne<MediaPlaybackUnit>().WithMany().HasForeignKey(x => x.UnitId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<ResourceIntakeQueueEntry>(e =>
        {
            e.ToTable(prefix + "resource_intake_queue");
            e.HasKey(x => x.Id);
            e.Property(x => x.StorageIdentity).HasMaxLength(64);
            e.Property(x => x.PathDigest).HasMaxLength(64);
            e.Property(x => x.VirtualPath).HasMaxLength(4096);
            e.Property(x => x.ObservationDigest).HasMaxLength(64);
            e.Property(x => x.ContextDigest).HasMaxLength(64);
            e.Property(x => x.Origin).HasMaxLength(32);
            e.Property(x => x.ObservationState).HasMaxLength(32);
            e.Property(x => x.Status).HasMaxLength(24);
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.HasIndex(x => new { x.LibraryId, x.StorageIdentity, x.PathDigest }).IsUnique();
            e.HasIndex(x => new { x.LibraryId, x.Status, x.Id });
        });

        b.Entity<ResourceGraphReceipt>(e =>
        {
            e.ToTable(prefix + "resource_graph_receipts");
            e.HasKey(x => x.RequestId);
            e.Property(x => x.RequestId).ValueGeneratedNever();
            e.Property(x => x.Fingerprint).HasMaxLength(64);
        });
    }
}
