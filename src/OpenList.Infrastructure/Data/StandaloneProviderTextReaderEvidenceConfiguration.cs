using Microsoft.EntityFrameworkCore;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Data;

internal static class StandaloneProviderTextReaderEvidenceConfiguration
{
    internal static void Apply(ModelBuilder b, string prefix)
    {
        b.Entity<StandaloneProviderTextReaderEpoch>(e =>
        {
            e.ToTable(prefix + "standalone_text_reader_epoch", t => t.HasCheckConstraint(
                StandaloneProviderTextReaderEvidenceRules.EpochConstraint, StandaloneProviderTextReaderEvidenceRules.EpochShape));
            e.HasKey(x => x.Id); e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Revision).IsConcurrencyToken();
        });
        b.Entity<StandaloneProviderTextReaderGrantEvent>(e =>
        {
            e.ToTable(prefix + "standalone_text_reader_events", t => t.HasCheckConstraint(
                StandaloneProviderTextReaderEvidenceRules.EventConstraint, StandaloneProviderTextReaderEvidenceRules.EventShape));
            e.HasKey(x => new { x.ReaderId, x.LibraryId, x.ItemId, x.Sequence });
            e.HasAlternateKey(x => new { x.ReaderId, x.LibraryId, x.ItemId, x.Sequence, x.EventDigest })
                .HasName("AK_mixed_text_reader_digest");
            e.HasIndex(x => x.RequestId).IsUnique().HasDatabaseName("IX_mixed_text_reader_request");
            e.HasIndex(x => x.ItemId).HasDatabaseName("IX_mixed_text_reader_work");
            e.HasIndex(x => new { x.ReaderId, x.LibraryId, x.ItemId, x.PriorSequence, x.PreviousDigest })
                .HasDatabaseName("IX_mixed_text_reader_prior");
            e.HasOne<MediaWorkOwnership>().WithMany().HasForeignKey(x => x.ItemId)
                .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_mixed_text_reader_ownership");
            e.HasOne<StandaloneProviderTextReaderGrantEvent>().WithMany()
                .HasForeignKey(x => new { x.ReaderId, x.LibraryId, x.ItemId, x.PriorSequence, x.PreviousDigest })
                .HasPrincipalKey(x => new { x.ReaderId, x.LibraryId, x.ItemId, x.Sequence, x.EventDigest })
                .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_mixed_text_reader_prior");
        });
    }
}
