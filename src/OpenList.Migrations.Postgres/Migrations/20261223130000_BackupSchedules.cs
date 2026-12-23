using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class BackupSchedules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "x_backup_plans",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    TimeZone = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    TimeOfDay = table.Column<string>(type: "character varying(5)", maxLength: 5, nullable: false),
                    Retention = table.Column<int>(type: "integer", nullable: false),
                    Directory = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    Encrypt = table.Column<bool>(type: "boolean", nullable: false),
                    Secret = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    OffsiteDirectory = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    OffsiteRetention = table.Column<int>(type: "integer", nullable: false),
                    LastSuccessAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LastRunAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_backup_plans", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "x_backup_runs",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    PlanId = table.Column<long>(type: "bigint", nullable: false),
                    Trigger = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    WindowStart = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ErrorCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Error = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    LocalFile = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    LocalBytes = table.Column<long>(type: "bigint", nullable: false),
                    LocalVerified = table.Column<bool>(type: "boolean", nullable: false),
                    LocalPruned = table.Column<bool>(type: "boolean", nullable: false),
                    TotalRows = table.Column<long>(type: "bigint", nullable: false),
                    OffsiteState = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    OffsiteFile = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    OffsiteError = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    OffsitePruned = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_backup_runs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_x_backup_runs_x_backup_plans_PlanId",
                        column: x => x.PlanId,
                        principalTable: "x_backup_plans",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_x_backup_runs_PlanId_StartedAt",
                table: "x_backup_runs",
                columns: new[] { "PlanId", "StartedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_x_backup_runs_PlanId_WindowStart",
                table: "x_backup_runs",
                columns: new[] { "PlanId", "WindowStart" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "x_backup_runs");

            migrationBuilder.DropTable(
                name: "x_backup_plans");
        }
    }
}
