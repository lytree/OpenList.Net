using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AddContentPolicyDrafts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "x_media_content_drafts",
                columns: table => new
                {
                    LibraryId = table.Column<long>(type: "INTEGER", nullable: false),
                    PrimaryIdentity = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    PrimaryVersion = table.Column<long>(type: "INTEGER", nullable: false),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false),
                    UpdatedBy = table.Column<long>(type: "INTEGER", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_content_drafts", x => x.LibraryId);
                    table.ForeignKey(
                        name: "FK_x_media_content_drafts_x_media_libraries_LibraryId",
                        column: x => x.LibraryId,
                        principalTable: "x_media_libraries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "x_media_content_draft_rules",
                columns: table => new
                {
                    LibraryId = table.Column<long>(type: "INTEGER", nullable: false),
                    RuleKey = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Scope = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    RootDraftId = table.Column<long>(type: "INTEGER", nullable: false),
                    RootIdentity = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    RootVersion = table.Column<long>(type: "INTEGER", nullable: false),
                    RelativePath = table.Column<string>(type: "TEXT", maxLength: 8192, nullable: false),
                    FileId = table.Column<long>(type: "INTEGER", nullable: true),
                    FileRevision = table.Column<long>(type: "INTEGER", nullable: true),
                    FileSize = table.Column<long>(type: "INTEGER", nullable: true),
                    FileGeneration = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    Category = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    Grade = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    Visibility = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    Review = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    UpdatedBy = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_content_draft_rules", x => new { x.LibraryId, x.RuleKey });
                    table.ForeignKey(
                        name: "FK_x_media_content_draft_rules_x_media_content_drafts_LibraryId",
                        column: x => x.LibraryId,
                        principalTable: "x_media_content_drafts",
                        principalColumn: "LibraryId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_x_media_content_draft_rules_LibraryId_FileId",
                table: "x_media_content_draft_rules",
                columns: new[] { "LibraryId", "FileId" });

            migrationBuilder.CreateIndex(
                name: "IX_x_media_content_draft_rules_LibraryId_RootDraftId_Scope",
                table: "x_media_content_draft_rules",
                columns: new[] { "LibraryId", "RootDraftId", "Scope" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE TEMP TABLE IF NOT EXISTS "__ol_content_draft_rollback_guard" (n INTEGER NOT NULL CHECK(n=0));
                INSERT INTO "__ol_content_draft_rollback_guard" VALUES ((SELECT COUNT(*) FROM "x_media_content_draft_rules"));
                DROP TABLE "__ol_content_draft_rollback_guard";
                """);
            migrationBuilder.DropTable(
                name: "x_media_content_draft_rules");

            migrationBuilder.DropTable(
                name: "x_media_content_drafts");
        }
    }
}
