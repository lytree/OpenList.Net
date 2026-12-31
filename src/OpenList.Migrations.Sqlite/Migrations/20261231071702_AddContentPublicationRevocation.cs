using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddContentPublicationRevocation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Revoked",
                table: "x_media_content_publication_states",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE TEMP TABLE "__ol_content_revocation_rollback_guard" ("Count" INTEGER CHECK ("Count" = 0));
                INSERT INTO "__ol_content_revocation_rollback_guard" VALUES (
                    (SELECT COUNT(*) FROM "x_media_content_publication_states" WHERE "Revoked" <> 0));
                DROP TABLE "__ol_content_revocation_rollback_guard";
                """);
            migrationBuilder.DropColumn(
                name: "Revoked",
                table: "x_media_content_publication_states");
        }
    }
}
