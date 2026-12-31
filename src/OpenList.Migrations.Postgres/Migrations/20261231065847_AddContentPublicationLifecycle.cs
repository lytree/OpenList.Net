using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations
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
                    LibraryId = table.Column<long>(type: "bigint", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    PublicationId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    OwnerId = table.Column<long>(type: "bigint", nullable: false),
                    PublicationDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ArchiveDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ArchiveJson = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_content_publication_histories", x => new { x.LibraryId, x.Revision });
                });

            migrationBuilder.CreateTable(
                name: "x_media_content_publication_states",
                columns: table => new
                {
                    LibraryId = table.Column<long>(type: "bigint", nullable: false),
                    PublicationId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    Epoch = table.Column<long>(type: "bigint", nullable: false),
                    Active = table.Column<bool>(type: "boolean", nullable: false),
                    ArchiveDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    UpdatedBy = table.Column<long>(type: "bigint", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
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
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "x_media_content_publication_histories") OR
                       EXISTS (SELECT 1 FROM "x_media_content_publication_states") THEN
                        RAISE EXCEPTION 'Clear content publication lifecycle evidence before downgrade';
                    END IF;
                END $$;
                """);
            migrationBuilder.DropTable(
                name: "x_media_content_publication_histories");

            migrationBuilder.DropTable(
                name: "x_media_content_publication_states");
        }
    }
}
