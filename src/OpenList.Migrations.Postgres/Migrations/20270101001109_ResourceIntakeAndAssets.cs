using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class ResourceIntakeAndAssets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "x_media_dispatch",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Consumer = table.Column<string>(type: "text", nullable: false),
                    Kind = table.Column<string>(type: "text", nullable: false),
                    Payload = table.Column<string>(type: "text", nullable: false),
                    DueUnix = table.Column<long>(type: "bigint", nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    State = table.Column<string>(type: "text", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_dispatch", x => new { x.Id, x.Consumer });
                });

            migrationBuilder.CreateTable(
                name: "x_media_sync_records",
                columns: table => new
                {
                    ItemId = table.Column<long>(type: "bigint", nullable: false),
                    FileId = table.Column<long>(type: "bigint", nullable: false),
                    Kind = table.Column<string>(type: "text", nullable: false),
                    WrittenDigest = table.Column<string>(type: "text", nullable: true),
                    TargetDigest = table.Column<string>(type: "text", nullable: true),
                    Status = table.Column<string>(type: "text", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_sync_records", x => new { x.ItemId, x.FileId, x.Kind });
                    table.ForeignKey(
                        name: "FK_x_media_sync_records_x_media_files_FileId",
                        column: x => x.FileId,
                        principalTable: "x_media_files",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "x_media_work_assets",
                columns: table => new
                {
                    ItemId = table.Column<long>(type: "bigint", nullable: false),
                    Kind = table.Column<string>(type: "text", nullable: false),
                    Digest = table.Column<string>(type: "text", nullable: false),
                    Content = table.Column<byte[]>(type: "bytea", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_work_assets", x => new { x.ItemId, x.Kind });
                    table.ForeignKey(
                        name: "FK_x_media_work_assets_x_media_items_ItemId",
                        column: x => x.ItemId,
                        principalTable: "x_media_items",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "x_media_workflow_policies",
                columns: table => new
                {
                    LibraryId = table.Column<long>(type: "bigint", nullable: false),
                    Mode = table.Column<string>(type: "text", nullable: false),
                    Provider = table.Column<string>(type: "text", nullable: true),
                    AutoSync = table.Column<bool>(type: "boolean", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_workflow_policies", x => x.LibraryId);
                    table.ForeignKey(
                        name: "FK_x_media_workflow_policies_x_media_libraries_LibraryId",
                        column: x => x.LibraryId,
                        principalTable: "x_media_libraries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_x_media_dispatch_State_DueUnix",
                table: "x_media_dispatch",
                columns: new[] { "State", "DueUnix" });

            migrationBuilder.CreateIndex(
                name: "IX_x_media_sync_records_FileId",
                table: "x_media_sync_records",
                column: "FileId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "x_media_dispatch");

            migrationBuilder.DropTable(
                name: "x_media_sync_records");

            migrationBuilder.DropTable(
                name: "x_media_work_assets");

            migrationBuilder.DropTable(
                name: "x_media_workflow_policies");
        }
    }
}
