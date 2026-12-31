using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class ResourceWorkGraphFoundation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "x_media_work_ownership",
                columns: table => new
                {
                    ItemId = table.Column<long>(type: "INTEGER", nullable: false),
                    PrimaryLibraryId = table.Column<long>(type: "INTEGER", nullable: true),
                    Archived = table.Column<bool>(type: "INTEGER", nullable: false),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_work_ownership", x => x.ItemId);
                });

            migrationBuilder.CreateTable(
                name: "x_resource_catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    StorageId = table.Column<long>(type: "INTEGER", nullable: false),
                    StorageIdentity = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    CurrentPath = table.Column<string>(type: "TEXT", nullable: false),
                    ActivePathDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    Size = table.Column<long>(type: "INTEGER", nullable: true),
                    Availability = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_resource_catalog", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "x_resource_graph_receipts",
                columns: table => new
                {
                    RequestId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ActorId = table.Column<long>(type: "INTEGER", nullable: false),
                    Fingerprint = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    ResultJson = table.Column<string>(type: "TEXT", nullable: false),
                    RecordedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_resource_graph_receipts", x => x.RequestId);
                });

            migrationBuilder.CreateTable(
                name: "x_media_library_item_links",
                columns: table => new
                {
                    LibraryId = table.Column<long>(type: "INTEGER", nullable: false),
                    ItemId = table.Column<long>(type: "INTEGER", nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false),
                    SortOrder = table.Column<int>(type: "INTEGER", nullable: false),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_library_item_links", x => new { x.LibraryId, x.ItemId });
                    table.ForeignKey(
                        name: "FK_x_media_library_item_links_x_media_work_ownership_ItemId",
                        column: x => x.ItemId,
                        principalTable: "x_media_work_ownership",
                        principalColumn: "ItemId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "x_media_playback_units",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ItemId = table.Column<long>(type: "INTEGER", nullable: false),
                    VersionLabel = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    Season = table.Column<int>(type: "INTEGER", nullable: true),
                    Episode = table.Column<int>(type: "INTEGER", nullable: true),
                    Segment = table.Column<int>(type: "INTEGER", nullable: true),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_playback_units", x => x.Id);
                    table.UniqueConstraint("AK_x_media_playback_units_Id_ItemId", x => new { x.Id, x.ItemId });
                    table.ForeignKey(
                        name: "FK_x_media_playback_units_x_media_work_ownership_ItemId",
                        column: x => x.ItemId,
                        principalTable: "x_media_work_ownership",
                        principalColumn: "ItemId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "x_resource_discovery_candidates",
                columns: table => new
                {
                    LibraryId = table.Column<long>(type: "INTEGER", nullable: false),
                    ResourceId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ScopeDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    ObservedRevision = table.Column<long>(type: "INTEGER", nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_resource_discovery_candidates", x => new { x.LibraryId, x.ResourceId });
                    table.ForeignKey(
                        name: "FK_x_resource_discovery_candidates_x_resource_catalog_ResourceId",
                        column: x => x.ResourceId,
                        principalTable: "x_resource_catalog",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "x_resource_location_history",
                columns: table => new
                {
                    OperationId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ResourceId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PreviousPath = table.Column<string>(type: "TEXT", nullable: true),
                    CurrentPath = table.Column<string>(type: "TEXT", nullable: false),
                    Result = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    RecordedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_resource_location_history", x => new { x.OperationId, x.ResourceId });
                    table.ForeignKey(
                        name: "FK_x_resource_location_history_x_resource_catalog_ResourceId",
                        column: x => x.ResourceId,
                        principalTable: "x_resource_catalog",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "x_resource_native_identities",
                columns: table => new
                {
                    ResourceId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Driver = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    ScopeDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    NativeObjectDigest = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_resource_native_identities", x => x.ResourceId);
                    table.ForeignKey(
                        name: "FK_x_resource_native_identities_x_resource_catalog_ResourceId",
                        column: x => x.ResourceId,
                        principalTable: "x_resource_catalog",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "x_media_file_resource_links",
                columns: table => new
                {
                    FileId = table.Column<long>(type: "INTEGER", nullable: false),
                    ItemId = table.Column<long>(type: "INTEGER", nullable: false),
                    UnitId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ResourceId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_file_resource_links", x => x.FileId);
                    table.UniqueConstraint("AK_x_media_file_resource_links_FileId_ItemId", x => new { x.FileId, x.ItemId });
                    table.ForeignKey(
                        name: "FK_x_media_file_resource_links_x_media_playback_units_UnitId_ItemId",
                        columns: x => new { x.UnitId, x.ItemId },
                        principalTable: "x_media_playback_units",
                        principalColumns: new[] { "Id", "ItemId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_x_media_file_resource_links_x_resource_catalog_ResourceId",
                        column: x => x.ResourceId,
                        principalTable: "x_resource_catalog",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "x_media_unit_progress",
                columns: table => new
                {
                    UserId = table.Column<long>(type: "INTEGER", nullable: false),
                    UnitId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PositionSeconds = table.Column<long>(type: "INTEGER", nullable: false),
                    DurationSeconds = table.Column<long>(type: "INTEGER", nullable: true),
                    Watched = table.Column<bool>(type: "INTEGER", nullable: false),
                    LastPlayedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_unit_progress", x => new { x.UserId, x.UnitId });
                    table.ForeignKey(
                        name: "FK_x_media_unit_progress_x_media_playback_units_UnitId",
                        column: x => x.UnitId,
                        principalTable: "x_media_playback_units",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "x_media_library_source_links",
                columns: table => new
                {
                    LibraryId = table.Column<long>(type: "INTEGER", nullable: false),
                    ItemId = table.Column<long>(type: "INTEGER", nullable: false),
                    FileId = table.Column<long>(type: "INTEGER", nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_library_source_links", x => new { x.LibraryId, x.ItemId, x.FileId });
                    table.ForeignKey(
                        name: "FK_x_media_library_source_links_x_media_file_resource_links_FileId_ItemId",
                        columns: x => new { x.FileId, x.ItemId },
                        principalTable: "x_media_file_resource_links",
                        principalColumns: new[] { "FileId", "ItemId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_x_media_library_source_links_x_media_library_item_links_LibraryId_ItemId",
                        columns: x => new { x.LibraryId, x.ItemId },
                        principalTable: "x_media_library_item_links",
                        principalColumns: new[] { "LibraryId", "ItemId" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_x_media_file_resource_links_ResourceId",
                table: "x_media_file_resource_links",
                column: "ResourceId");

            migrationBuilder.CreateIndex(
                name: "IX_x_media_file_resource_links_UnitId_ItemId",
                table: "x_media_file_resource_links",
                columns: new[] { "UnitId", "ItemId" });

            migrationBuilder.CreateIndex(
                name: "IX_x_media_file_resource_links_UnitId_ResourceId",
                table: "x_media_file_resource_links",
                columns: new[] { "UnitId", "ResourceId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_x_media_library_item_links_ItemId",
                table: "x_media_library_item_links",
                column: "ItemId");

            migrationBuilder.CreateIndex(
                name: "IX_x_media_library_source_links_FileId_ItemId",
                table: "x_media_library_source_links",
                columns: new[] { "FileId", "ItemId" });

            migrationBuilder.CreateIndex(
                name: "IX_x_media_playback_units_ItemId",
                table: "x_media_playback_units",
                column: "ItemId");

            migrationBuilder.CreateIndex(
                name: "IX_x_media_unit_progress_UnitId",
                table: "x_media_unit_progress",
                column: "UnitId");

            migrationBuilder.CreateIndex(
                name: "IX_x_resource_catalog_StorageIdentity_ActivePathDigest",
                table: "x_resource_catalog",
                columns: new[] { "StorageIdentity", "ActivePathDigest" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_x_resource_discovery_candidates_ResourceId",
                table: "x_resource_discovery_candidates",
                column: "ResourceId");

            migrationBuilder.CreateIndex(
                name: "IX_x_resource_location_history_ResourceId",
                table: "x_resource_location_history",
                column: "ResourceId");

            migrationBuilder.CreateIndex(
                name: "IX_x_resource_native_identities_Driver_ScopeDigest_NativeObjectDigest",
                table: "x_resource_native_identities",
                columns: new[] { "Driver", "ScopeDigest", "NativeObjectDigest" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "x_media_library_source_links");

            migrationBuilder.DropTable(
                name: "x_media_unit_progress");

            migrationBuilder.DropTable(
                name: "x_resource_discovery_candidates");

            migrationBuilder.DropTable(
                name: "x_resource_graph_receipts");

            migrationBuilder.DropTable(
                name: "x_resource_location_history");

            migrationBuilder.DropTable(
                name: "x_resource_native_identities");

            migrationBuilder.DropTable(
                name: "x_media_file_resource_links");

            migrationBuilder.DropTable(
                name: "x_media_library_item_links");

            migrationBuilder.DropTable(
                name: "x_media_playback_units");

            migrationBuilder.DropTable(
                name: "x_resource_catalog");

            migrationBuilder.DropTable(
                name: "x_media_work_ownership");
        }
    }
}
