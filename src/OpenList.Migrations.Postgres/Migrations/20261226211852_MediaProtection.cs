using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class MediaProtection : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Coverage",
                table: "x_media_scan_logs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FailureCode",
                table: "x_media_scan_logs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FailurePath",
                table: "x_media_scan_logs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MissingCount",
                table: "x_media_scan_logs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "ProtectedCount",
                table: "x_media_scan_logs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "ReviewCount",
                table: "x_media_scan_logs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "RunId",
                table: "x_media_scan_logs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Scope",
                table: "x_media_scan_logs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Provenance",
                table: "x_media_items",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<long>(
                name: "Revision",
                table: "x_media_items",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<int>(
                name: "Availability",
                table: "x_media_files",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "Disposition",
                table: "x_media_files",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastVerifiedRunId",
                table: "x_media_files",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "MissingSince",
                table: "x_media_files",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RetentionReasons",
                table: "x_media_files",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "Revision",
                table: "x_media_files",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.CreateTable(
                name: "x_media_maintenance_evidence",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ItemId = table.Column<long>(type: "bigint", nullable: false),
                    Kind = table.Column<string>(type: "text", nullable: false),
                    FieldKey = table.Column<string>(type: "text", nullable: true),
                    RecordedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_maintenance_evidence", x => x.Id);
                    table.ForeignKey(
                        name: "FK_x_media_maintenance_evidence_x_media_items_ItemId",
                        column: x => x.ItemId,
                        principalTable: "x_media_items",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_x_media_scan_logs_LibraryId_RunId",
                table: "x_media_scan_logs",
                columns: new[] { "LibraryId", "RunId" });

            migrationBuilder.CreateIndex(
                name: "IX_x_media_files_ItemId_Availability",
                table: "x_media_files",
                columns: new[] { "ItemId", "Availability" });

            migrationBuilder.CreateIndex(
                name: "IX_x_media_maintenance_evidence_ItemId",
                table: "x_media_maintenance_evidence",
                column: "ItemId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "x_media_maintenance_evidence");

            migrationBuilder.DropIndex(
                name: "IX_x_media_scan_logs_LibraryId_RunId",
                table: "x_media_scan_logs");

            migrationBuilder.DropIndex(
                name: "IX_x_media_files_ItemId_Availability",
                table: "x_media_files");

            migrationBuilder.DropColumn(
                name: "Coverage",
                table: "x_media_scan_logs");

            migrationBuilder.DropColumn(
                name: "FailureCode",
                table: "x_media_scan_logs");

            migrationBuilder.DropColumn(
                name: "FailurePath",
                table: "x_media_scan_logs");

            migrationBuilder.DropColumn(
                name: "MissingCount",
                table: "x_media_scan_logs");

            migrationBuilder.DropColumn(
                name: "ProtectedCount",
                table: "x_media_scan_logs");

            migrationBuilder.DropColumn(
                name: "ReviewCount",
                table: "x_media_scan_logs");

            migrationBuilder.DropColumn(
                name: "RunId",
                table: "x_media_scan_logs");

            migrationBuilder.DropColumn(
                name: "Scope",
                table: "x_media_scan_logs");

            migrationBuilder.DropColumn(
                name: "Provenance",
                table: "x_media_items");

            migrationBuilder.DropColumn(
                name: "Revision",
                table: "x_media_items");

            migrationBuilder.DropColumn(
                name: "Availability",
                table: "x_media_files");

            migrationBuilder.DropColumn(
                name: "Disposition",
                table: "x_media_files");

            migrationBuilder.DropColumn(
                name: "LastVerifiedRunId",
                table: "x_media_files");

            migrationBuilder.DropColumn(
                name: "MissingSince",
                table: "x_media_files");

            migrationBuilder.DropColumn(
                name: "RetentionReasons",
                table: "x_media_files");

            migrationBuilder.DropColumn(
                name: "Revision",
                table: "x_media_files");
        }
    }
}
