using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations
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
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SourceRootDraftId",
                table: "x_media_items",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceRootGeneration",
                table: "x_media_items",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceRootIdentity",
                table: "x_media_items",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SourceRootVersion",
                table: "x_media_items",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SourceRootDraftId",
                table: "x_media_files",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceRootGeneration",
                table: "x_media_files",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceRootIdentity",
                table: "x_media_files",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SourceRootVersion",
                table: "x_media_files",
                type: "bigint",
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
                DO $canonical_guard$ BEGIN
                    IF EXISTS (SELECT 1 FROM "x_media_items" WHERE "SourceRootDraftId" IS NOT NULL OR "SourceRootIdentity" IS NOT NULL OR "SourceRootVersion" IS NOT NULL OR "SourceRootGeneration" IS NOT NULL)
                    OR EXISTS (SELECT 1 FROM "x_media_files" WHERE "SourceRootDraftId" IS NOT NULL OR "SourceRootIdentity" IS NOT NULL OR "SourceRootVersion" IS NOT NULL OR "SourceRootGeneration" IS NOT NULL)
                    OR EXISTS (SELECT 1 FROM "x_media_root_pilots" WHERE "CanonicalGeneration" IS NOT NULL) THEN
                        RAISE EXCEPTION 'Clear additional-root canonical identities before downgrade';
                    END IF;
                END; $canonical_guard$;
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
