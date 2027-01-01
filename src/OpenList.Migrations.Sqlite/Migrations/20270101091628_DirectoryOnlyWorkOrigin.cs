using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Sqlite.Migrations
{
    public partial class DirectoryOnlyWorkOrigin : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Keep the existing table and dependent rows intact, including on SQLite.
            migrationBuilder.Sql("""ALTER TABLE "x_media_items" ADD COLUMN "WorkOrigin" INTEGER NOT NULL DEFAULT 0 CONSTRAINT "CK_media_items_work_origin_directory_only" CHECK ("WorkOrigin" = 0);""");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // A later nullable shape downgrade can reconstruct the original
            // strict check as a table constraint, not the original inline form.
            // Remove both through the provider rebuild; raw DROP COLUMN would
            // leave the table-level CHECK referencing a removed column.
            migrationBuilder.DropCheckConstraint("CK_media_items_work_origin_directory_only","x_media_items");
            migrationBuilder.DropColumn("WorkOrigin","x_media_items");
        }
    }
}
