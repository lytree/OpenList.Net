using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations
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
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReservationIdentity",
                table: "x_media_library_root_drafts",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReservationPrimaryIdentity",
                table: "x_media_library_root_drafts",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "ReservationPrimaryVersion",
                table: "x_media_library_root_drafts",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReservationRuntimeDigest",
                table: "x_media_library_root_drafts",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "ReservationVersion",
                table: "x_media_library_root_drafts",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ReservedAt",
                table: "x_media_library_root_drafts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "ReservedBy",
                table: "x_media_library_root_drafts",
                type: "bigint",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $reservation_guard$ BEGIN
                    IF EXISTS (SELECT 1 FROM "x_media_library_root_drafts"
                        WHERE "ReservationIdentity" IS NOT NULL OR "ReservedAt" IS NOT NULL OR "ReservedBy" IS NOT NULL
                           OR "ReservationConfigurationDigest" IS NOT NULL OR "ReservationRuntimeDigest" IS NOT NULL
                           OR "ReservationPrimaryIdentity" IS NOT NULL OR "ReservationPrimaryVersion" IS NOT NULL) THEN
                        RAISE EXCEPTION 'Release additional-root reservations before downgrade';
                    END IF;
                END; $reservation_guard$;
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
