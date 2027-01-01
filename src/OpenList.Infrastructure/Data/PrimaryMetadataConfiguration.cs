using Microsoft.EntityFrameworkCore;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Data;

internal static class PrimaryMetadataConfiguration
{
    internal static void Apply(ModelBuilder b, string prefix)
    {
        b.Entity<PrimaryMetadataPolicy>(e =>
        {
            e.ToTable(prefix + "primary_metadata_policies");
            e.HasKey(x => x.LibraryId); e.Property(x => x.LibraryId).ValueGeneratedNever();
            e.Property(x => x.Revision).IsConcurrencyToken();
        });
        b.Entity<WorkMetadataRevision>(e =>
        {
            e.ToTable(prefix + "work_metadata_revisions");
            e.HasKey(x => new { x.ItemId, x.Revision });
            e.HasIndex(x => new { x.ItemId, x.Provider, x.ExternalId });
            e.HasOne<MediaWorkOwnership>().WithMany().HasForeignKey(x => x.ItemId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<WorkMetadataAsset>(e =>
        {
            e.ToTable(prefix + "work_metadata_assets");
            e.HasKey(x => new { x.ItemId, x.Revision, x.Kind });
            e.HasOne<WorkMetadataRevision>().WithMany().HasForeignKey(x => new { x.ItemId, x.Revision }).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<WorkMetadataSyncTarget>(e =>
        {
            e.ToTable(prefix + "work_metadata_sync_targets");
            e.HasKey(x => x.Id); e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.HasIndex(x => new { x.StorageIdentity, x.PathDigest }).IsUnique();
            e.HasOne<MediaWorkOwnership>().WithMany().HasForeignKey(x => x.ItemId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ResourceCatalogEntry>().WithMany().HasForeignKey(x => x.ResourceId).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<WorkMetadataSyncReceipt>(e =>
        {
            e.ToTable(prefix + "work_metadata_sync_receipts");
            e.HasKey(x => x.Id); e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.HasIndex(x => new { x.TargetId, x.MetadataRevision, x.TargetRevision }).IsUnique();
            e.HasOne<WorkMetadataSyncTarget>().WithMany().HasForeignKey(x => x.TargetId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<WorkMetadataRevision>().WithMany().HasForeignKey(x => new { x.ItemId, Revision = x.MetadataRevision }).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<StandaloneProviderTextEvent>(e =>
        {
            e.ToTable(prefix + "standalone_provider_text_events", t =>
                t.HasCheckConstraint(StandaloneProviderTextEventRules.ShapeConstraint, StandaloneProviderTextEventRules.ShapeRule));
            e.HasKey(x => new { x.OperationId, x.Phase });
            e.HasIndex(x => new { x.RequestId, x.Phase }).IsUnique();
            e.HasIndex(x => new { x.ItemId, x.Phase });
            e.HasOne<MediaWorkOwnership>().WithMany().HasForeignKey(x => x.ItemId).OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("FK_standalone_provider_text_events_ownership");
        });
        b.Entity<WorkMetadataOperation>(e =>
        {
            e.ToTable(prefix + "work_metadata_operations");
            e.HasKey(x => x.Id); e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.HasIndex(x => new { x.ItemId, x.State });
        });
    }
}
