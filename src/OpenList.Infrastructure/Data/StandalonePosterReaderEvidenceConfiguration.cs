using Microsoft.EntityFrameworkCore;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Data;

internal static class StandalonePosterReaderEvidenceConfiguration
{
    internal static void Apply(ModelBuilder b, string prefix)
    {
        b.Entity<StandalonePosterReaderEpoch>(e =>
        {
            e.ToTable(prefix + "standalone_poster_reader_epoch", t => t.HasCheckConstraint(
                StandalonePosterReaderEvidenceRules.EpochConstraint, StandalonePosterReaderEvidenceRules.EpochShape));
            e.HasKey(x => x.Id); e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Revision).IsConcurrencyToken();
        });
        b.Entity<StandalonePosterReaderGrantEvent>(e =>
        {
            e.ToTable(prefix + "standalone_poster_reader_events", t => t.HasCheckConstraint(
                StandalonePosterReaderEvidenceRules.EventConstraint, StandalonePosterReaderEvidenceRules.EventShape));
            e.HasKey(x => new { x.ReaderId, x.LibraryId, x.ItemId, x.AssetRevision, x.Kind, x.Sequence });
            e.HasAlternateKey(x => new { x.ReaderId, x.LibraryId, x.ItemId, x.AssetRevision, x.Kind, x.Sequence, x.EventDigest })
                .HasName("AK_poster_reader_digest");
            e.HasIndex(x => x.RequestId).IsUnique().HasDatabaseName("IX_poster_reader_request");
            e.HasIndex(x => x.ItemId).HasDatabaseName("IX_poster_reader_work");
            e.HasIndex(x => new { x.ReaderId, x.LibraryId, x.ItemId, x.AssetRevision, x.Kind, x.PriorSequence, x.PreviousDigest })
                .HasDatabaseName("IX_poster_reader_prior");
            e.HasOne<MediaWorkOwnership>().WithMany().HasForeignKey(x => x.ItemId)
                .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_poster_reader_ownership");
            e.HasOne<StandalonePosterReaderGrantEvent>().WithMany()
                .HasForeignKey(x => new { x.ReaderId, x.LibraryId, x.ItemId, x.AssetRevision, x.Kind, x.PriorSequence, x.PreviousDigest })
                .HasPrincipalKey(x => new { x.ReaderId, x.LibraryId, x.ItemId, x.AssetRevision, x.Kind, x.Sequence, x.EventDigest })
                .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_poster_reader_prior");
        });
    }
}
