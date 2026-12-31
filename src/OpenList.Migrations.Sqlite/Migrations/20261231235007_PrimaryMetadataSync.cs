using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class PrimaryMetadataSync : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "x_work_metadata_sync_targets",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ItemId = table.Column<long>(type: "INTEGER", nullable: false),
                    ResourceId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ResourceRevision = table.Column<long>(type: "INTEGER", nullable: false),
                    StorageId = table.Column<long>(type: "INTEGER", nullable: false),
                    StorageIdentity = table.Column<string>(type: "TEXT", nullable: false),
                    Path = table.Column<string>(type: "TEXT", nullable: false),
                    PathDigest = table.Column<string>(type: "TEXT", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", nullable: false),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_work_metadata_sync_targets", x => x.Id);
                    table.ForeignKey(
                        name: "FK_x_work_metadata_sync_targets_x_media_work_ownership_ItemId",
                        column: x => x.ItemId,
                        principalTable: "x_media_work_ownership",
                        principalColumn: "ItemId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_x_work_metadata_sync_targets_x_resource_catalog_ResourceId",
                        column: x => x.ResourceId,
                        principalTable: "x_resource_catalog",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "x_work_metadata_sync_receipts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    TargetId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ItemId = table.Column<long>(type: "INTEGER", nullable: false),
                    MetadataRevision = table.Column<long>(type: "INTEGER", nullable: false),
                    AuthorityRevision = table.Column<long>(type: "INTEGER", nullable: false),
                    PolicyRevision = table.Column<long>(type: "INTEGER", nullable: false),
                    TargetRevision = table.Column<long>(type: "INTEGER", nullable: false),
                    State = table.Column<string>(type: "TEXT", nullable: false),
                    ExpectedVersion = table.Column<string>(type: "TEXT", nullable: true),
                    ExpectedDigest = table.Column<string>(type: "TEXT", nullable: true),
                    ActualVersion = table.Column<string>(type: "TEXT", nullable: true),
                    ActualDigest = table.Column<string>(type: "TEXT", nullable: true),
                    DesiredDigest = table.Column<string>(type: "TEXT", nullable: true),
                    Error = table.Column<string>(type: "TEXT", nullable: true),
                    Attempts = table.Column<int>(type: "INTEGER", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_work_metadata_sync_receipts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_x_work_metadata_sync_receipts_x_work_metadata_revisions_ItemId_MetadataRevision",
                        columns: x => new { x.ItemId, x.MetadataRevision },
                        principalTable: "x_work_metadata_revisions",
                        principalColumns: new[] { "ItemId", "Revision" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_x_work_metadata_sync_receipts_x_work_metadata_sync_targets_TargetId",
                        column: x => x.TargetId,
                        principalTable: "x_work_metadata_sync_targets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_x_work_metadata_sync_receipts_ItemId_MetadataRevision",
                table: "x_work_metadata_sync_receipts",
                columns: new[] { "ItemId", "MetadataRevision" });

            migrationBuilder.CreateIndex(
                name: "IX_x_work_metadata_sync_receipts_TargetId_MetadataRevision_TargetRevision",
                table: "x_work_metadata_sync_receipts",
                columns: new[] { "TargetId", "MetadataRevision", "TargetRevision" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_x_work_metadata_sync_targets_ItemId",
                table: "x_work_metadata_sync_targets",
                column: "ItemId");

            migrationBuilder.CreateIndex(
                name: "IX_x_work_metadata_sync_targets_ResourceId",
                table: "x_work_metadata_sync_targets",
                column: "ResourceId");

            migrationBuilder.CreateIndex(
                name: "IX_x_work_metadata_sync_targets_StorageIdentity_PathDigest",
                table: "x_work_metadata_sync_targets",
                columns: new[] { "StorageIdentity", "PathDigest" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "x_work_metadata_sync_receipts");

            migrationBuilder.DropTable(
                name: "x_work_metadata_sync_targets");
        }
    }
}
