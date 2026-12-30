using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddCanonicalRootBinding : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CanonicalGeneration",
                table: "x_media_root_pilots",
                type: "TEXT",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SourceRootDraftId",
                table: "x_media_items",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceRootGeneration",
                table: "x_media_items",
                type: "TEXT",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceRootIdentity",
                table: "x_media_items",
                type: "TEXT",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SourceRootVersion",
                table: "x_media_items",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SourceRootDraftId",
                table: "x_media_files",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceRootGeneration",
                table: "x_media_files",
                type: "TEXT",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceRootIdentity",
                table: "x_media_files",
                type: "TEXT",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SourceRootVersion",
                table: "x_media_files",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_x_media_items_SourceRootDraftId",
                table: "x_media_items",
                column: "SourceRootDraftId");

            migrationBuilder.CreateIndex(
                name: "IX_x_media_files_SourceRootDraftId",
                table: "x_media_files",
                column: "SourceRootDraftId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE TEMP TABLE IF NOT EXISTS "__ol_root_canonical_rollback_guard" (n INTEGER NOT NULL CHECK(n=0));
                INSERT INTO "__ol_root_canonical_rollback_guard" VALUES (
                    (SELECT COUNT(*) FROM "x_media_items" WHERE "SourceRootDraftId" IS NOT NULL OR "SourceRootIdentity" IS NOT NULL OR "SourceRootVersion" IS NOT NULL OR "SourceRootGeneration" IS NOT NULL)
                    + (SELECT COUNT(*) FROM "x_media_files" WHERE "SourceRootDraftId" IS NOT NULL OR "SourceRootIdentity" IS NOT NULL OR "SourceRootVersion" IS NOT NULL OR "SourceRootGeneration" IS NOT NULL)
                    + (SELECT COUNT(*) FROM "x_media_root_pilots" WHERE "CanonicalGeneration" IS NOT NULL));
                DROP TABLE "__ol_root_canonical_rollback_guard";
                """);
            migrationBuilder.DropIndex(
                name: "IX_x_media_items_SourceRootDraftId",
                table: "x_media_items");

            migrationBuilder.DropIndex(
                name: "IX_x_media_files_SourceRootDraftId",
                table: "x_media_files");

            migrationBuilder.DropColumn(
                name: "CanonicalGeneration",
                table: "x_media_root_pilots");

            migrationBuilder.DropColumn(
                name: "SourceRootDraftId",
                table: "x_media_items");

            migrationBuilder.DropColumn(
                name: "SourceRootGeneration",
                table: "x_media_items");

            migrationBuilder.DropColumn(
                name: "SourceRootIdentity",
                table: "x_media_items");

            migrationBuilder.DropColumn(
                name: "SourceRootVersion",
                table: "x_media_items");

            migrationBuilder.DropColumn(
                name: "SourceRootDraftId",
                table: "x_media_files");

            migrationBuilder.DropColumn(
                name: "SourceRootGeneration",
                table: "x_media_files");

            migrationBuilder.DropColumn(
                name: "SourceRootIdentity",
                table: "x_media_files");

            migrationBuilder.DropColumn(
                name: "SourceRootVersion",
                table: "x_media_files");
        }
    }
}
