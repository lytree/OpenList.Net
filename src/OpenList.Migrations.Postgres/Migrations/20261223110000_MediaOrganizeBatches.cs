using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class MediaOrganizeBatches : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "x_media_organize_batches",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    LibraryId = table.Column<long>(type: "bigint", nullable: false),
                    Preset = table.Column<string>(type: "text", nullable: false),
                    Pattern = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    ScopeJson = table.Column<string>(type: "text", nullable: true),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    State = table.Column<string>(type: "text", nullable: false),
                    Error = table.Column<string>(type: "text", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_organize_batches", x => x.Id);
                    table.ForeignKey(
                        name: "FK_x_media_organize_batches_x_media_libraries_LibraryId",
                        column: x => x.LibraryId,
                        principalTable: "x_media_libraries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "x_media_organize_groups",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    BatchId = table.Column<long>(type: "bigint", nullable: false),
                    Ordinal = table.Column<int>(type: "integer", nullable: false),
                    Label = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    State = table.Column<string>(type: "text", nullable: false),
                    Reason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Detail = table.Column<string>(type: "text", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_organize_groups", x => x.Id);
                    table.ForeignKey(
                        name: "FK_x_media_organize_groups_x_media_organize_batches_BatchId",
                        column: x => x.BatchId,
                        principalTable: "x_media_organize_batches",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "x_media_organize_items",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    BatchId = table.Column<long>(type: "bigint", nullable: false),
                    GroupId = table.Column<long>(type: "bigint", nullable: false),
                    FileId = table.Column<long>(type: "bigint", nullable: true),
                    Role = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Source = table.Column<string>(type: "text", nullable: false),
                    Target = table.Column<string>(type: "text", nullable: false),
                    Size = table.Column<long>(type: "bigint", nullable: false),
                    Stamp = table.Column<long>(type: "bigint", nullable: false),
                    Storage = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    StorageVersion = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    State = table.Column<string>(type: "text", nullable: false),
                    Error = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_organize_items", x => x.Id);
                    table.ForeignKey(
                        name: "FK_x_media_organize_items_x_media_organize_groups_GroupId",
                        column: x => x.GroupId,
                        principalTable: "x_media_organize_groups",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_x_media_organize_batches_LibraryId_State_Id",
                table: "x_media_organize_batches",
                columns: new[] { "LibraryId", "State", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_x_media_organize_groups_BatchId_Ordinal",
                table: "x_media_organize_groups",
                columns: new[] { "BatchId", "Ordinal" });

            migrationBuilder.CreateIndex(
                name: "IX_x_media_organize_items_BatchId_GroupId",
                table: "x_media_organize_items",
                columns: new[] { "BatchId", "GroupId" });

            migrationBuilder.CreateIndex(
                name: "IX_x_media_organize_items_GroupId",
                table: "x_media_organize_items",
                column: "GroupId");

            migrationBuilder.CreateIndex(
                name: "IX_x_media_organize_items_Source",
                table: "x_media_organize_items",
                column: "Source");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "x_media_organize_items");

            migrationBuilder.DropTable(
                name: "x_media_organize_groups");

            migrationBuilder.DropTable(
                name: "x_media_organize_batches");
        }
    }
}
