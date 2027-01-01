using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class MediaGraphConsumerAcl : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "x_media_graph_consumer_grants",
                columns: table => new
                {
                    UserId = table.Column<long>(type: "bigint", nullable: false),
                    LibraryId = table.Column<long>(type: "bigint", nullable: false),
                    ItemId = table.Column<long>(type: "bigint", nullable: false),
                    UnitId = table.Column<Guid>(type: "uuid", nullable: false),
                    FileId = table.Column<long>(type: "bigint", nullable: false),
                    Allowed = table.Column<bool>(type: "boolean", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    ChangedBy = table.Column<long>(type: "bigint", nullable: false),
                    ChangedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_graph_consumer_grants", x => new { x.UserId, x.LibraryId, x.ItemId, x.UnitId, x.FileId });
                    table.CheckConstraint("CK_media_graph_consumer_grants_scope", " \"UserId\" >= 0 AND \"LibraryId\" > 0 AND \"ItemId\" >= 0 AND \"FileId\" >= 0 AND \"Revision\" > 0 AND (\"ItemId\" > 0 OR (\"UnitId\" = '00000000-0000-0000-0000-000000000000' AND \"FileId\" = 0)) AND (\"FileId\" = 0 OR \"UnitId\" <> '00000000-0000-0000-0000-000000000000') ");
                });

            migrationBuilder.CreateIndex(
                name: "IX_x_media_graph_consumer_grants_LibraryId_ItemId",
                table: "x_media_graph_consumer_grants",
                columns: new[] { "LibraryId", "ItemId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "x_media_graph_consumer_grants");
        }
    }
}
