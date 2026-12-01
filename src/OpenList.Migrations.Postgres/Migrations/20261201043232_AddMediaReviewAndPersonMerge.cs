using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class AddMediaReviewAndPersonMerge : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AliasesJson",
                table: "x_media_persons",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "MergedIntoId",
                table: "x_media_persons",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FieldOwnersJson",
                table: "x_media_items",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "MatchConfidence",
                table: "x_media_items",
                type: "double precision",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AliasesJson",
                table: "x_media_persons");

            migrationBuilder.DropColumn(
                name: "MergedIntoId",
                table: "x_media_persons");

            migrationBuilder.DropColumn(
                name: "FieldOwnersJson",
                table: "x_media_items");

            migrationBuilder.DropColumn(
                name: "MatchConfidence",
                table: "x_media_items");
        }
    }
}
