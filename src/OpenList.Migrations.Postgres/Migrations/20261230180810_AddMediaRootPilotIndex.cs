using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class AddMediaRootPilotIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "x_media_root_pilots",
                columns: table => new
                {
                    DraftId = table.Column<long>(type: "bigint", nullable: false),
                    LibraryId = table.Column<long>(type: "bigint", nullable: false),
                    OwnerId = table.Column<long>(type: "bigint", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    Generation = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ReservationIdentity = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ReservationVersion = table.Column<long>(type: "bigint", nullable: false),
                    PrimaryIdentity = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    PrimaryVersion = table.Column<long>(type: "bigint", nullable: false),
                    ConfigurationDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    RuntimeDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ContractDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    IndexedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    FileCount = table.Column<int>(type: "integer", nullable: false),
                    Bytes = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_root_pilots", x => x.DraftId);
                    table.ForeignKey(
                        name: "FK_x_media_root_pilots_x_media_library_root_drafts_DraftId",
                        column: x => x.DraftId,
                        principalTable: "x_media_library_root_drafts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "x_media_root_pilot_files",
                columns: table => new
                {
                    DraftId = table.Column<long>(type: "bigint", nullable: false),
                    Ordinal = table.Column<int>(type: "integer", nullable: false),
                    RelativePath = table.Column<string>(type: "character varying(8192)", maxLength: 8192, nullable: false),
                    Size = table.Column<long>(type: "bigint", nullable: false),
                    ModifiedUtcTicks = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_root_pilot_files", x => new { x.DraftId, x.Ordinal });
                    table.ForeignKey(
                        name: "FK_x_media_root_pilot_files_x_media_root_pilots_DraftId",
                        column: x => x.DraftId,
                        principalTable: "x_media_root_pilots",
                        principalColumn: "DraftId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_x_media_root_pilots_LibraryId",
                table: "x_media_root_pilots",
                column: "LibraryId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $pilot_guard$ BEGIN
                    IF EXISTS (SELECT 1 FROM "x_media_root_pilots" WHERE "Enabled") THEN
                        RAISE EXCEPTION 'Disable additional-root pilots before downgrade';
                    END IF;
                END; $pilot_guard$;
                """);
            migrationBuilder.DropTable(
                name: "x_media_root_pilot_files");

            migrationBuilder.DropTable(
                name: "x_media_root_pilots");
        }
    }
}
