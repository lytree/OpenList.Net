using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddContentPublicationLifecycle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "x_media_content_publication_histories",
                columns: table => new
                {
                    LibraryId = table.Column<long>(type: "INTEGER", nullable: false),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false),
                    PublicationId = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    OwnerId = table.Column<long>(type: "INTEGER", nullable: false),
                    PublicationDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    ArchiveDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    ArchiveJson = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_content_publication_histories", x => new { x.LibraryId, x.Revision });
                });

            migrationBuilder.CreateTable(
                name: "x_media_content_publication_states",
                columns: table => new
                {
                    LibraryId = table.Column<long>(type: "INTEGER", nullable: false),
                    PublicationId = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false),
                    Epoch = table.Column<long>(type: "INTEGER", nullable: false),
                    Active = table.Column<bool>(type: "INTEGER", nullable: false),
                    ArchiveDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    UpdatedBy = table.Column<long>(type: "INTEGER", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_content_publication_states", x => x.LibraryId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_x_media_content_publication_histories_PublicationId",
                table: "x_media_content_publication_histories",
                column: "PublicationId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE TEMP TABLE "__ol_content_lifecycle_rollback_guard" ("Count" INTEGER CHECK ("Count" = 0));
                INSERT INTO "__ol_content_lifecycle_rollback_guard" VALUES (
                    (SELECT COUNT(*) FROM "x_media_content_publication_histories") +
                    (SELECT COUNT(*) FROM "x_media_content_publication_states"));
                DROP TABLE "__ol_content_lifecycle_rollback_guard";
                """);
            migrationBuilder.DropTable(
                name: "x_media_content_publication_histories");

            migrationBuilder.DropTable(
                name: "x_media_content_publication_states");
        }
    }
}
