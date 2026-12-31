using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddContentLargePlaybackManifest : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "x_media_content_large_playback_manifests",
                columns: table => new
                {
                    LibraryId = table.Column<long>(type: "INTEGER", nullable: false),
                    PublicationId = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    EvidenceJson = table.Column<string>(type: "TEXT", maxLength: 1048576, nullable: false),
                    EvidenceDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_content_large_playback_manifests", x => x.LibraryId);
                    table.ForeignKey(
                        name: "FK_x_media_content_large_playback_manifests_x_media_content_publications_LibraryId",
                        column: x => x.LibraryId,
                        principalTable: "x_media_content_publications",
                        principalColumn: "LibraryId",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE TEMP TABLE "__ol_content_large_playback_rollback_guard" ("Count" INTEGER CHECK ("Count" = 0));
                INSERT INTO "__ol_content_large_playback_rollback_guard" VALUES ((SELECT COUNT(*) FROM "x_media_content_large_playback_manifests"));
                DROP TABLE "__ol_content_large_playback_rollback_guard";
                """);
            migrationBuilder.DropTable(
                name: "x_media_content_large_playback_manifests");
        }
    }
}
