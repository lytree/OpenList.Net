using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class ResourceIntakeDurableQueue : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "x_resource_intake_queue",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    LibraryId = table.Column<long>(type: "INTEGER", nullable: false),
                    StorageId = table.Column<long>(type: "INTEGER", nullable: false),
                    StorageIdentity = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    PathDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    VirtualPath = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: false),
                    ObservationDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    ContextDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Origin = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    DownloadId = table.Column<long>(type: "INTEGER", nullable: true),
                    Size = table.Column<long>(type: "INTEGER", nullable: false),
                    ObservationState = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false),
                    ObservedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    LastRequestId = table.Column<Guid>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_resource_intake_queue", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_x_resource_intake_queue_LibraryId_Status_Id",
                table: "x_resource_intake_queue",
                columns: new[] { "LibraryId", "Status", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_x_resource_intake_queue_LibraryId_StorageIdentity_PathDigest",
                table: "x_resource_intake_queue",
                columns: new[] { "LibraryId", "StorageIdentity", "PathDigest" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "x_resource_intake_queue");
        }
    }
}
