using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class AddContentPolicyPublication : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "x_media_content_publications",
                columns: table => new
                {
                    LibraryId = table.Column<long>(type: "bigint", nullable: false),
                    PublicationId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    DraftRevision = table.Column<long>(type: "bigint", nullable: false),
                    OwnerId = table.Column<long>(type: "bigint", nullable: false),
                    PrimaryIdentity = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    PrimaryVersion = table.Column<long>(type: "bigint", nullable: false),
                    SourceProof = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    EvidenceDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ItemCount = table.Column<int>(type: "integer", nullable: false),
                    FileCount = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_content_publications", x => x.LibraryId);
                    table.ForeignKey(
                        name: "FK_x_media_content_publications_x_media_libraries_LibraryId",
                        column: x => x.LibraryId,
                        principalTable: "x_media_libraries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "x_media_content_published_rows",
                columns: table => new
                {
                    LibraryId = table.Column<long>(type: "bigint", nullable: false),
                    ItemId = table.Column<long>(type: "bigint", nullable: false),
                    FileId = table.Column<long>(type: "bigint", nullable: false),
                    ItemRevision = table.Column<long>(type: "bigint", nullable: false),
                    FileRevision = table.Column<long>(type: "bigint", nullable: true),
                    Size = table.Column<long>(type: "bigint", nullable: true),
                    SourceWriteTicksUtc = table.Column<long>(type: "bigint", nullable: true),
                    RootDraftId = table.Column<long>(type: "bigint", nullable: true),
                    RootIdentity = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    RootVersion = table.Column<long>(type: "bigint", nullable: true),
                    Generation = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    Path = table.Column<string>(type: "character varying(8192)", maxLength: 8192, nullable: true),
                    Audience = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_content_published_rows", x => new { x.LibraryId, x.ItemId, x.FileId });
                    table.ForeignKey(
                        name: "FK_x_media_content_published_rows_x_media_content_publications~",
                        column: x => x.LibraryId,
                        principalTable: "x_media_content_publications",
                        principalColumn: "LibraryId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_x_media_content_published_rows_LibraryId_FileId",
                table: "x_media_content_published_rows",
                columns: new[] { "LibraryId", "FileId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $guard$ BEGIN
                    IF EXISTS (SELECT 1 FROM "x_media_content_publications") OR EXISTS (SELECT 1 FROM "x_media_content_published_rows") THEN
                        RAISE EXCEPTION 'Clear content publication evidence before downgrading';
                    END IF;
                END $guard$;
                """);
            migrationBuilder.DropTable(
                name: "x_media_content_published_rows");

            migrationBuilder.DropTable(
                name: "x_media_content_publications");
        }
    }
}
