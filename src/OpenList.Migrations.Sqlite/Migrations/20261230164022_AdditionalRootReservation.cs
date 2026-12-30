using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class AdditionalRootReservation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ReservationConfigurationDigest",
                table: "x_media_library_root_drafts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReservationIdentity",
                table: "x_media_library_root_drafts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReservationPrimaryIdentity",
                table: "x_media_library_root_drafts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "ReservationPrimaryVersion",
                table: "x_media_library_root_drafts",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReservationRuntimeDigest",
                table: "x_media_library_root_drafts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "ReservationVersion",
                table: "x_media_library_root_drafts",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ReservedAt",
                table: "x_media_library_root_drafts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "ReservedBy",
                table: "x_media_library_root_drafts",
                type: "INTEGER",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE TEMP TABLE IF NOT EXISTS "__ol_root_reservation_rollback_guard" (n INTEGER NOT NULL CHECK(n=0));
                INSERT INTO "__ol_root_reservation_rollback_guard" VALUES ((SELECT COUNT(*) FROM "x_media_library_root_drafts"
                    WHERE "ReservationIdentity" IS NOT NULL OR "ReservedAt" IS NOT NULL OR "ReservedBy" IS NOT NULL
                       OR "ReservationConfigurationDigest" IS NOT NULL OR "ReservationRuntimeDigest" IS NOT NULL
                       OR "ReservationPrimaryIdentity" IS NOT NULL OR "ReservationPrimaryVersion" IS NOT NULL));
                DROP TABLE "__ol_root_reservation_rollback_guard";
                """);

            migrationBuilder.DropColumn(
                name: "ReservationConfigurationDigest",
                table: "x_media_library_root_drafts");

            migrationBuilder.DropColumn(
                name: "ReservationIdentity",
                table: "x_media_library_root_drafts");

            migrationBuilder.DropColumn(
                name: "ReservationPrimaryIdentity",
                table: "x_media_library_root_drafts");

            migrationBuilder.DropColumn(
                name: "ReservationPrimaryVersion",
                table: "x_media_library_root_drafts");

            migrationBuilder.DropColumn(
                name: "ReservationRuntimeDigest",
                table: "x_media_library_root_drafts");

            migrationBuilder.DropColumn(
                name: "ReservationVersion",
                table: "x_media_library_root_drafts");

            migrationBuilder.DropColumn(
                name: "ReservedAt",
                table: "x_media_library_root_drafts");

            migrationBuilder.DropColumn(
                name: "ReservedBy",
                table: "x_media_library_root_drafts");
        }
    }
}
