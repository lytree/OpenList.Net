using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Sqlite.Migrations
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
                    DraftId = table.Column<long>(type: "INTEGER", nullable: false),
                    LibraryId = table.Column<long>(type: "INTEGER", nullable: false),
                    OwnerId = table.Column<long>(type: "INTEGER", nullable: false),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    Generation = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    ReservationIdentity = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    ReservationVersion = table.Column<long>(type: "INTEGER", nullable: false),
                    PrimaryIdentity = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    PrimaryVersion = table.Column<long>(type: "INTEGER", nullable: false),
                    ConfigurationDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    RuntimeDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    ContractDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    IndexedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    FileCount = table.Column<int>(type: "INTEGER", nullable: false),
                    Bytes = table.Column<long>(type: "INTEGER", nullable: false)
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
                    DraftId = table.Column<long>(type: "INTEGER", nullable: false),
                    Ordinal = table.Column<int>(type: "INTEGER", nullable: false),
                    RelativePath = table.Column<string>(type: "TEXT", maxLength: 8192, nullable: false),
                    Size = table.Column<long>(type: "INTEGER", nullable: false),
                    ModifiedUtcTicks = table.Column<long>(type: "INTEGER", nullable: false)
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
                CREATE TEMP TABLE IF NOT EXISTS "__ol_root_pilot_rollback_guard" (n INTEGER NOT NULL CHECK(n=0));
                INSERT INTO "__ol_root_pilot_rollback_guard" VALUES ((SELECT COUNT(*) FROM "x_media_root_pilots" WHERE "Enabled" = 1));
                DROP TABLE "__ol_root_pilot_rollback_guard";
                """);
            migrationBuilder.DropTable(
                name: "x_media_root_pilot_files");

            migrationBuilder.DropTable(
                name: "x_media_root_pilots");
        }
    }
}
