using Microsoft.EntityFrameworkCore.Migrations;
using OpenList.Infrastructure.Data;

#nullable disable

namespace OpenList.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class StandaloneWorkPathShape : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_media_items_work_origin_directory_only",
                table: "x_media_items");

            migrationBuilder.AlterColumn<string>(
                name: "DirectoryPath",
                table: "x_media_items",
                type: "TEXT",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "TEXT");

            migrationBuilder.AddCheckConstraint(
                name: "CK_x_media_items_work_origin_path",
                table: "x_media_items",
                sql: "(\"WorkOrigin\" = 0 AND \"DirectoryPath\" IS NOT NULL) OR (\"WorkOrigin\" = 1 AND \"DirectoryPath\" IS NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var statement in StandaloneWorkMigrationSql.SqliteRefuseDowngrade) migrationBuilder.Sql(statement);

            migrationBuilder.DropCheckConstraint(
                name: "CK_x_media_items_work_origin_path",
                table: "x_media_items");

            migrationBuilder.AlterColumn<string>(
                name: "DirectoryPath",
                table: "x_media_items",
                type: "TEXT",
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "TEXT",
                oldNullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_media_items_work_origin_directory_only",
                table: "x_media_items",
                sql: "\"WorkOrigin\" = 0");
        }
    }
}
