using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class RootOperationBinding : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RootBindingJson",
                table: "x_media_organize_batches",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RootBindingJson",
                table: "x_media_operations",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RootBindingJson",
                table: "x_media_organize_batches");

            migrationBuilder.DropColumn(
                name: "RootBindingJson",
                table: "x_media_operations");
        }
    }
}
