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
        b.Entity<StandalonePosterEvent>(e =>
        {
            e.ToTable(prefix + "standalone_poster_events", t => t.HasCheckConstraint(
                StandalonePosterEvidenceRules.EventConstraint, StandalonePosterEvidenceRules.EventShape));
            e.HasKey(x => new { x.OperationId, x.Phase });
            e.HasIndex(x => new { x.RequestId, x.Phase }).IsUnique().HasDatabaseName("IX_poster_events_request_phase");
            e.HasIndex(x => new { x.ItemId, x.TextRevision, x.Kind, x.Phase }).IsUnique().HasDatabaseName("IX_poster_events_item_text_kind_phase");
            e.HasIndex(x => new { x.ItemId, x.TextHistoryRevision }).HasDatabaseName("IX_poster_events_work_history");
            e.HasIndex(x => new { x.TextOperationId, x.TextPhase }).HasDatabaseName("IX_poster_events_text_terminal");
            e.HasOne<WorkMetadataRevision>().WithMany().HasForeignKey(x => new { x.ItemId, x.TextHistoryRevision })
                .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_poster_events_history");
            e.HasOne<StandaloneProviderTextEvent>().WithMany().HasForeignKey(x => new { x.TextOperationId, x.TextPhase })
                .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_poster_events_text_terminal");
        });
        b.Entity<StandalonePosterObject>(e =>
        {
            e.ToTable(prefix + "standalone_poster_objects", t => t.HasCheckConstraint(
                StandalonePosterEvidenceRules.ObjectConstraint, StandalonePosterEvidenceRules.ObjectShape));
            e.HasKey(x => new { x.ItemId, x.AssetRevision, x.Kind });
            e.HasIndex(x => new { x.OperationId, x.Phase }).IsUnique().HasDatabaseName("IX_poster_objects_terminal");
            e.HasIndex(x => new { x.ItemId, x.TextRevision, x.Kind }).IsUnique().HasDatabaseName("IX_poster_objects_item_text_kind");
            e.HasIndex(x => new { x.ItemId, x.TextHistoryRevision }).HasDatabaseName("IX_poster_objects_work_history");
            e.HasIndex(x => x.LibraryId).HasDatabaseName("IX_poster_objects_library");
            e.HasOne<StandalonePosterEvent>().WithMany().HasForeignKey(x => new { x.OperationId, x.Phase })
                .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_poster_objects_terminal");
            e.HasOne<WorkMetadataRevision>().WithMany().HasForeignKey(x => new { x.ItemId, x.TextHistoryRevision })
                .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_poster_objects_history");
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
