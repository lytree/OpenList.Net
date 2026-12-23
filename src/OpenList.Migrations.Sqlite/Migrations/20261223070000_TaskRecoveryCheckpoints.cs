using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class TaskRecoveryCheckpoints : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(name: "Payload", table: "x_tasks", type: "TEXT", nullable: true);
            migrationBuilder.AddColumn<string>(name: "ExternalId", table: "x_tasks", type: "TEXT", nullable: true);
            migrationBuilder.AddColumn<string>(name: "Checkpoint", table: "x_tasks", type: "TEXT", nullable: true);
            migrationBuilder.AddColumn<int>(name: "RecoveryState", table: "x_tasks", type: "INTEGER", nullable: false, defaultValue: 0);
            migrationBuilder.AddColumn<string>(name: "RecoveryMessage", table: "x_tasks", type: "TEXT", nullable: true);
            migrationBuilder.AddColumn<string>(name: "DedupeKey", table: "x_tasks", type: "TEXT", nullable: true);
            migrationBuilder.CreateTable(
                name: "x_task_items",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    TaskId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    RelativePath = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: false),
                    Stage = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    SourceSize = table.Column<long>(type: "INTEGER", nullable: false),
                    DestinationSize = table.Column<long>(type: "INTEGER", nullable: false),
                    Error = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table => { table.PrimaryKey("PK_x_task_items", x => x.Id); });
            migrationBuilder.CreateIndex(name: "IX_x_tasks_DedupeKey", table: "x_tasks", column: "DedupeKey", unique: true);
            migrationBuilder.CreateIndex(name: "IX_x_task_items_TaskId_RelativePath", table: "x_task_items", columns: new[] { "TaskId", "RelativePath" }, unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "x_task_items");
            migrationBuilder.DropIndex(name: "IX_x_tasks_DedupeKey", table: "x_tasks");
            migrationBuilder.DropColumn(name: "Payload", table: "x_tasks");
            migrationBuilder.DropColumn(name: "ExternalId", table: "x_tasks");
            migrationBuilder.DropColumn(name: "Checkpoint", table: "x_tasks");
            migrationBuilder.DropColumn(name: "RecoveryState", table: "x_tasks");
            migrationBuilder.DropColumn(name: "RecoveryMessage", table: "x_tasks");
            migrationBuilder.DropColumn(name: "DedupeKey", table: "x_tasks");
        }
    }
}
