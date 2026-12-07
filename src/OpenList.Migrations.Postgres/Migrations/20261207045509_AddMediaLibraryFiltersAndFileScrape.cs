using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class AddMediaLibraryFiltersAndFileScrape : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ExcludeRegexes",
                table: "x_media_libraries",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "IncludeRegexes",
                table: "x_media_libraries",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ScrapeEnabled",
                table: "x_media_files",
                type: "boolean",
                nullable: false,
                defaultValue: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ExcludeRegexes",
                table: "x_media_libraries");

            migrationBuilder.DropColumn(
                name: "IncludeRegexes",
                table: "x_media_libraries");

            migrationBuilder.DropColumn(
                name: "ScrapeEnabled",
                table: "x_media_files");
        }
    }
}
