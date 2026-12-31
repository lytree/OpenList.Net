using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace OpenList.Infrastructure.Data;

/// <summary>EnsureCreated fallback for the two additive, management-only draft tables.
/// Missing rows are never inferred or promoted into active permissions.</summary>
internal static class ContentDraftSchema
{
    internal static async Task EnsureAsync(OpenListDbContext db, bool postgres, CancellationToken ct)
    {
        const string drafts = "x_media_content_drafts", rules = "x_media_content_draft_rules";
        if (!await DbInitializer.TableExistsAsync(db,"x_media_libraries",postgres,ct)) return;
        var missing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var table in new[]{drafts,rules,"x_media_content_projections","x_media_content_projection_rows","x_media_content_publications","x_media_content_published_rows","x_media_content_artwork_manifests","x_media_content_sidecar_manifests","x_media_content_person_artwork_manifests","x_media_content_sprite_manifests","x_media_content_transport_manifests","x_media_content_large_playback_manifests","x_media_content_publication_states","x_media_content_publication_histories"})
            if (!await DbInitializer.TableExistsAsync(db,table,postgres,ct)) missing.Add(table);
        if (missing.Count > 0)
        {
            var model = db.GetService<IDesignTimeModel>().Model;
            var operations = db.GetService<IMigrationsModelDiffer>().GetDifferences(null,model.GetRelationalModel())
                .Where(op => op is CreateTableOperation table && missing.Contains(table.Name) ||
                             op is CreateIndexOperation index && missing.Contains(index.Table)).ToArray();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            foreach (var command in db.GetService<IMigrationsSqlGenerator>().Generate(operations,model))
                await db.Database.ExecuteSqlRawAsync(command.CommandText,ct);
            await tx.CommitAsync(ct);
        }
        // Indexes are idempotent, including a legacy adoption that already had tables.
        await db.Database.ExecuteSqlRawAsync("""CREATE INDEX IF NOT EXISTS "IX_x_media_content_published_rows_LibraryId_FileId" ON "x_media_content_published_rows" ("LibraryId","FileId");""",ct);
        await db.Database.ExecuteSqlRawAsync("""CREATE INDEX IF NOT EXISTS "IX_x_media_content_projection_rows_LibraryId_FileId" ON "x_media_content_projection_rows" ("LibraryId","FileId");""",ct);
        await db.Database.ExecuteSqlRawAsync("""CREATE INDEX IF NOT EXISTS "IX_x_media_content_draft_rules_LibraryId_FileId" ON "x_media_content_draft_rules" ("LibraryId","FileId");""",ct);
        await db.Database.ExecuteSqlRawAsync("""CREATE INDEX IF NOT EXISTS "IX_x_media_content_draft_rules_LibraryId_RootDraftId_Scope" ON "x_media_content_draft_rules" ("LibraryId","RootDraftId","Scope");""",ct);
    }
}
