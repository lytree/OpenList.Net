using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddContentPolicyProjection : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "x_media_content_projections",
                columns: table => new
                {
                    LibraryId = table.Column<long>(type: "INTEGER", nullable: false),
                    ProjectionId = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    DraftRevision = table.Column<long>(type: "INTEGER", nullable: false),
                    OwnerId = table.Column<long>(type: "INTEGER", nullable: false),
                    Fingerprint = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    ItemCount = table.Column<int>(type: "INTEGER", nullable: false),
                    FileCount = table.Column<int>(type: "INTEGER", nullable: false),
                    PublicItems = table.Column<int>(type: "INTEGER", nullable: false),
                    AuthenticatedItems = table.Column<int>(type: "INTEGER", nullable: false),
                    BlockedItems = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_content_projections", x => x.LibraryId);
                    table.ForeignKey(
                        name: "FK_x_media_content_projections_x_media_libraries_LibraryId",
                        column: x => x.LibraryId,
                        principalTable: "x_media_libraries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "x_media_content_projection_rows",
                columns: table => new
                {
                    LibraryId = table.Column<long>(type: "INTEGER", nullable: false),
                    ItemId = table.Column<long>(type: "INTEGER", nullable: false),
                    FileId = table.Column<long>(type: "INTEGER", nullable: false),
                    ItemRevision = table.Column<long>(type: "INTEGER", nullable: false),
                    FileRevision = table.Column<long>(type: "INTEGER", nullable: true),
                    Size = table.Column<long>(type: "INTEGER", nullable: true),
                    RootDraftId = table.Column<long>(type: "INTEGER", nullable: true),
                    RootIdentity = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    RootVersion = table.Column<long>(type: "INTEGER", nullable: true),
                    Generation = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    Path = table.Column<string>(type: "TEXT", maxLength: 8192, nullable: true),
                    Category = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    Grade = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    Visibility = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    Review = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    Candidate = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Reason = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_content_projection_rows", x => new { x.LibraryId, x.ItemId, x.FileId });
                    table.ForeignKey(
                        name: "FK_x_media_content_projection_rows_x_media_content_projections_LibraryId",
                        column: x => x.LibraryId,
                        principalTable: "x_media_content_projections",
                        principalColumn: "LibraryId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_x_media_content_projection_rows_LibraryId_FileId",
                table: "x_media_content_projection_rows",
                columns: new[] { "LibraryId", "FileId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE TEMP TABLE "__ol_content_projection_rollback_guard" ("Count" INTEGER CHECK ("Count" = 0));
                INSERT INTO "__ol_content_projection_rollback_guard" VALUES ((SELECT COUNT(*) FROM "x_media_content_projections"));
                DROP TABLE "__ol_content_projection_rollback_guard";
                """);
            migrationBuilder.DropTable(
                name: "x_media_content_projection_rows");

            migrationBuilder.DropTable(
                name: "x_media_content_projections");
        }
    }
}
