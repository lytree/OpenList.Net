using Microsoft.EntityFrameworkCore;
using OpenList.Media.Domain;

namespace OpenList.Infrastructure.Data;

internal static class MediaGraphConsumerGrantConfiguration
{
    internal static void Apply(ModelBuilder b, string prefix)
    {
        b.Entity<MediaGraphConsumerGrant>(e =>
        {
            e.ToTable(prefix + "media_graph_consumer_grants", t=>t.HasCheckConstraint("CK_media_graph_consumer_grants_scope",
                """ "UserId" >= 0 AND "LibraryId" > 0 AND "ItemId" >= 0 AND "FileId" >= 0 AND "Revision" > 0 AND ("ItemId" > 0 OR ("UnitId" = '00000000-0000-0000-0000-000000000000' AND "FileId" = 0)) AND ("FileId" = 0 OR "UnitId" <> '00000000-0000-0000-0000-000000000000') """));
            e.HasKey(x => new { x.UserId, x.LibraryId, x.ItemId, x.UnitId, x.FileId });
            e.Property(x => x.Revision).IsConcurrencyToken();
            e.HasIndex(x => new { x.LibraryId, x.ItemId });
        });
    }
}
