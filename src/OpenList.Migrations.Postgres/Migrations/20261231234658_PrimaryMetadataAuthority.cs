using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class PrimaryMetadataAuthority : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "x_primary_metadata_policies",
                columns: table => new
                {
                    LibraryId = table.Column<long>(type: "bigint", nullable: false),
                    Mode = table.Column<string>(type: "text", nullable: false),
                    SourcesJson = table.Column<string>(type: "text", nullable: false),
                    Language = table.Column<string>(type: "text", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_primary_metadata_policies", x => x.LibraryId);
                });

            migrationBuilder.CreateTable(
                name: "x_work_metadata_operations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<long>(type: "bigint", nullable: false),
                    ItemId = table.Column<long>(type: "bigint", nullable: false),
                    LibraryId = table.Column<long>(type: "bigint", nullable: false),
                    OwnershipRevision = table.Column<long>(type: "bigint", nullable: false),
                    PolicyRevision = table.Column<long>(type: "bigint", nullable: false),
                    ItemRevision = table.Column<long>(type: "bigint", nullable: false),
                    Source = table.Column<string>(type: "text", nullable: false),
                    ExternalId = table.Column<string>(type: "text", nullable: false),
                    CandidateJson = table.Column<string>(type: "text", nullable: false),
                    State = table.Column<string>(type: "text", nullable: false),
                    SessionDigest = table.Column<string>(type: "text", nullable: true),
                    Error = table.Column<string>(type: "text", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    AppliedRevision = table.Column<long>(type: "bigint", nullable: true),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_work_metadata_operations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "x_work_metadata_revisions",
                columns: table => new
                {
                    ItemId = table.Column<long>(type: "bigint", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    AuthorityRevision = table.Column<long>(type: "bigint", nullable: false),
                    PolicyRevision = table.Column<long>(type: "bigint", nullable: false),
                    LibraryId = table.Column<long>(type: "bigint", nullable: false),
                    Provider = table.Column<string>(type: "text", nullable: false),
                    ExternalId = table.Column<string>(type: "text", nullable: false),
                    MetadataJson = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_work_metadata_revisions", x => new { x.ItemId, x.Revision });
                    table.ForeignKey(
                        name: "FK_x_work_metadata_revisions_x_media_work_ownership_ItemId",
                        column: x => x.ItemId,
                        principalTable: "x_media_work_ownership",
                        principalColumn: "ItemId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "x_work_metadata_assets",
                columns: table => new
                {
                    ItemId = table.Column<long>(type: "bigint", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    Kind = table.Column<string>(type: "text", nullable: false),
                    Source = table.Column<string>(type: "text", nullable: false),
                    ContentType = table.Column<string>(type: "text", nullable: false),
                    Digest = table.Column<string>(type: "text", nullable: false),
                    Bytes = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_work_metadata_assets", x => new { x.ItemId, x.Revision, x.Kind });
                    table.ForeignKey(
                        name: "FK_x_work_metadata_assets_x_work_metadata_revisions_ItemId_Rev~",
                        columns: x => new { x.ItemId, x.Revision },
                        principalTable: "x_work_metadata_revisions",
                        principalColumns: new[] { "ItemId", "Revision" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_x_work_metadata_operations_ItemId_State",
                table: "x_work_metadata_operations",
                columns: new[] { "ItemId", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_x_work_metadata_revisions_ItemId_Provider_ExternalId",
                table: "x_work_metadata_revisions",
                columns: new[] { "ItemId", "Provider", "ExternalId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "x_primary_metadata_policies");

            migrationBuilder.DropTable(
                name: "x_work_metadata_assets");

            migrationBuilder.DropTable(
                name: "x_work_metadata_operations");

            migrationBuilder.DropTable(
                name: "x_work_metadata_revisions");
        }
    }
}
