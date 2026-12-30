using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations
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
                    LibraryId = table.Column<long>(type: "bigint", nullable: false),
                    PrimaryIdentity = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    PrimaryVersion = table.Column<long>(type: "bigint", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    UpdatedBy = table.Column<long>(type: "bigint", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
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
                    LibraryId = table.Column<long>(type: "bigint", nullable: false),
                    RuleKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Scope = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    RootDraftId = table.Column<long>(type: "bigint", nullable: false),
                    RootIdentity = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RootVersion = table.Column<long>(type: "bigint", nullable: false),
                    RelativePath = table.Column<string>(type: "character varying(8192)", maxLength: 8192, nullable: false),
                    FileId = table.Column<long>(type: "bigint", nullable: true),
                    FileRevision = table.Column<long>(type: "bigint", nullable: true),
                    FileSize = table.Column<long>(type: "bigint", nullable: true),
                    FileGeneration = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    Category = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Grade = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    Visibility = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    Review = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    UpdatedBy = table.Column<long>(type: "bigint", nullable: false)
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
                DO $content_guard$ BEGIN
                    IF EXISTS (SELECT 1 FROM "x_media_content_draft_rules") THEN
                        RAISE EXCEPTION 'Clear content policy draft rules before downgrade';
                    END IF;
                END; $content_guard$;
                """);
            migrationBuilder.DropTable(
                name: "x_media_content_draft_rules");

            migrationBuilder.DropTable(
                name: "x_media_content_drafts");
        }
    }
}
