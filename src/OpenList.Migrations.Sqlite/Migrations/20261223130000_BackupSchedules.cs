using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Sqlite.Migrations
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
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    TimeZone = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    TimeOfDay = table.Column<string>(type: "TEXT", maxLength: 5, nullable: false),
                    Retention = table.Column<int>(type: "INTEGER", nullable: false),
                    Directory = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: false),
                    Encrypt = table.Column<bool>(type: "INTEGER", nullable: false),
                    Secret = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: true),
                    OffsiteDirectory = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: true),
                    OffsiteRetention = table.Column<int>(type: "INTEGER", nullable: false),
                    LastSuccessAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    LastRunAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_backup_plans", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "x_backup_runs",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    PlanId = table.Column<long>(type: "INTEGER", nullable: false),
                    Trigger = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    WindowStart = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    State = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    ErrorCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    Error = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    StartedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    LocalFile = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: true),
                    LocalBytes = table.Column<long>(type: "INTEGER", nullable: false),
                    LocalVerified = table.Column<bool>(type: "INTEGER", nullable: false),
                    LocalPruned = table.Column<bool>(type: "INTEGER", nullable: false),
                    TotalRows = table.Column<long>(type: "INTEGER", nullable: false),
                    OffsiteState = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    OffsiteFile = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: true),
                    OffsiteError = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    OffsitePruned = table.Column<bool>(type: "INTEGER", nullable: false)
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
