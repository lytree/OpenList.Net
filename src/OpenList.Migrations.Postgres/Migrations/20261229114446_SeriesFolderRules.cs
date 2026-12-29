using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class SeriesFolderRules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SeriesFoldersJson",
                table: "x_media_libraries",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Folded",
                table: "x_media_items",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "TypeBeforeGrouping",
                table: "x_media_items",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SeriesFoldersJson",
                table: "x_media_libraries");

            migrationBuilder.DropColumn(
                name: "Folded",
                table: "x_media_items");

            migrationBuilder.DropColumn(
                name: "TypeBeforeGrouping",
                table: "x_media_items");
        }
    }
}
