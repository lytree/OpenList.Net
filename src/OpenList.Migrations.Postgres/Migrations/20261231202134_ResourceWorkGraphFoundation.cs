using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations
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
                    ItemId = table.Column<long>(type: "bigint", nullable: false),
                    PrimaryLibraryId = table.Column<long>(type: "bigint", nullable: true),
                    Archived = table.Column<bool>(type: "boolean", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_work_ownership", x => x.ItemId);
                });

            migrationBuilder.CreateTable(
                name: "x_resource_catalog",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    StorageId = table.Column<long>(type: "bigint", nullable: false),
                    StorageIdentity = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CurrentPath = table.Column<string>(type: "text", nullable: false),
                    ActivePathDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Size = table.Column<long>(type: "bigint", nullable: true),
                    Availability = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_resource_catalog", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "x_resource_graph_receipts",
                columns: table => new
                {
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<long>(type: "bigint", nullable: false),
                    Fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ResultJson = table.Column<string>(type: "text", nullable: false),
                    RecordedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_resource_graph_receipts", x => x.RequestId);
                });

            migrationBuilder.CreateTable(
                name: "x_media_library_item_links",
                columns: table => new
                {
                    LibraryId = table.Column<long>(type: "bigint", nullable: false),
                    ItemId = table.Column<long>(type: "bigint", nullable: false),
                    Status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    SortOrder = table.Column<int>(type: "integer", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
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
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ItemId = table.Column<long>(type: "bigint", nullable: false),
                    VersionLabel = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Season = table.Column<int>(type: "integer", nullable: true),
                    Episode = table.Column<int>(type: "integer", nullable: true),
                    Segment = table.Column<int>(type: "integer", nullable: true),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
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
                    LibraryId = table.Column<long>(type: "bigint", nullable: false),
                    ResourceId = table.Column<Guid>(type: "uuid", nullable: false),
                    ScopeDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ObservedRevision = table.Column<long>(type: "bigint", nullable: false),
                    Status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_resource_discovery_candidates", x => new { x.LibraryId, x.ResourceId });
                    table.ForeignKey(
                        name: "FK_x_resource_discovery_candidates_x_resource_catalog_Resource~",
                        column: x => x.ResourceId,
                        principalTable: "x_resource_catalog",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "x_resource_location_history",
                columns: table => new
                {
                    OperationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ResourceId = table.Column<Guid>(type: "uuid", nullable: false),
                    PreviousPath = table.Column<string>(type: "text", nullable: true),
                    CurrentPath = table.Column<string>(type: "text", nullable: false),
                    Result = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RecordedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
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
                    ResourceId = table.Column<Guid>(type: "uuid", nullable: false),
                    Driver = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ScopeDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    NativeObjectDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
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
                    FileId = table.Column<long>(type: "bigint", nullable: false),
                    ItemId = table.Column<long>(type: "bigint", nullable: false),
                    UnitId = table.Column<Guid>(type: "uuid", nullable: false),
                    ResourceId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_file_resource_links", x => x.FileId);
                    table.UniqueConstraint("AK_x_media_file_resource_links_FileId_ItemId", x => new { x.FileId, x.ItemId });
                    table.ForeignKey(
                        name: "FK_x_media_file_resource_links_x_media_playback_units_UnitId_I~",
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
                    UserId = table.Column<long>(type: "bigint", nullable: false),
                    UnitId = table.Column<Guid>(type: "uuid", nullable: false),
                    PositionSeconds = table.Column<long>(type: "bigint", nullable: false),
                    DurationSeconds = table.Column<long>(type: "bigint", nullable: true),
                    Watched = table.Column<bool>(type: "boolean", nullable: false),
                    LastPlayedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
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
                    LibraryId = table.Column<long>(type: "bigint", nullable: false),
                    ItemId = table.Column<long>(type: "bigint", nullable: false),
                    FileId = table.Column<long>(type: "bigint", nullable: false),
                    Status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_library_source_links", x => new { x.LibraryId, x.ItemId, x.FileId });
                    table.ForeignKey(
                        name: "FK_x_media_library_source_links_x_media_file_resource_links_Fi~",
                        columns: x => new { x.FileId, x.ItemId },
                        principalTable: "x_media_file_resource_links",
                        principalColumns: new[] { "FileId", "ItemId" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_x_media_library_source_links_x_media_library_item_links_Lib~",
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
                name: "IX_x_resource_native_identities_Driver_ScopeDigest_NativeObjec~",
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
