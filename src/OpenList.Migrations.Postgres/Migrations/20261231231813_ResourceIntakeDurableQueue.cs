using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations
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
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    LibraryId = table.Column<long>(type: "bigint", nullable: false),
                    StorageId = table.Column<long>(type: "bigint", nullable: false),
                    StorageIdentity = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    PathDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    VirtualPath = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: false),
                    ObservationDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ContextDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Origin = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    DownloadId = table.Column<long>(type: "bigint", nullable: true),
                    Size = table.Column<long>(type: "bigint", nullable: false),
                    ObservationState = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    ObservedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LastRequestId = table.Column<Guid>(type: "uuid", nullable: false)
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
