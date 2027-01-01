using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations
{
    public partial class DirectoryOnlyWorkOrigin : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Keep the existing table and dependent rows intact, including on SQLite.
            migrationBuilder.Sql("""ALTER TABLE "x_media_items" ADD COLUMN "WorkOrigin" INTEGER NOT NULL DEFAULT 0 CONSTRAINT "CK_media_items_work_origin_directory_only" CHECK ("WorkOrigin" = 0);""");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
            // Only the new, always-zero marker is removed. No table rebuild.
            // A legacy table-level constraint may reject SQLite DROP safely.
            => migrationBuilder.Sql("""ALTER TABLE "x_media_items" DROP COLUMN "WorkOrigin";""");
    }
}
