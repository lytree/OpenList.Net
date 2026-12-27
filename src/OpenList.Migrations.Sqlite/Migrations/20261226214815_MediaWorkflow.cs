using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class MediaWorkflow : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ReadyAt",
                table: "x_media_rss_candidates",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "VerifiedRunId",
                table: "x_media_rss_candidates",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ScrapeIssue",
                table: "x_media_items",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "x_media_decisions",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    UserId = table.Column<long>(type: "INTEGER", nullable: false),
                    RequestId = table.Column<string>(type: "TEXT", nullable: false),
                    Input = table.Column<string>(type: "TEXT", nullable: false),
                    Result = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_decisions", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_x_media_decisions_UserId_RequestId",
                table: "x_media_decisions",
                columns: new[] { "UserId", "RequestId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "x_media_decisions");

            migrationBuilder.DropColumn(
                name: "ReadyAt",
                table: "x_media_rss_candidates");

            migrationBuilder.DropColumn(
                name: "VerifiedRunId",
                table: "x_media_rss_candidates");

            migrationBuilder.DropColumn(
                name: "ScrapeIssue",
                table: "x_media_items");
        }
    }
}
