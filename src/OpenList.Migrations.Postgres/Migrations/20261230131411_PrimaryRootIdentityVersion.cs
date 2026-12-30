using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class PrimaryRootIdentityVersion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RootIdentity",
                table: "x_media_scan_logs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "RootVersion",
                table: "x_media_scan_logs",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RootIdentity",
                table: "x_media_libraries",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<long>(
                name: "RootVersion",
                table: "x_media_libraries",
                type: "bigint",
                nullable: false,
                defaultValue: 1L);

            // Backfill each existing primary once, before enforcing uniqueness. Never
            // invent identity/version evidence for historical scan logs or transfer tasks.
            migrationBuilder.Sql("""
                UPDATE "x_media_libraries" SET "RootIdentity" = md5(random()::text || clock_timestamp()::text || "Id"::text) WHERE "RootIdentity" = '';
                """);

            migrationBuilder.CreateIndex(
                name: "IX_x_media_libraries_RootIdentity",
                table: "x_media_libraries",
                column: "RootIdentity",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_x_media_libraries_RootIdentity",
                table: "x_media_libraries");

            migrationBuilder.DropColumn(
                name: "RootIdentity",
                table: "x_media_scan_logs");

            migrationBuilder.DropColumn(
                name: "RootVersion",
                table: "x_media_scan_logs");

            migrationBuilder.DropColumn(
                name: "RootIdentity",
                table: "x_media_libraries");

            migrationBuilder.DropColumn(
                name: "RootVersion",
                table: "x_media_libraries");
        }
    }
}
