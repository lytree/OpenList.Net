using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations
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
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "VerifiedRunId",
                table: "x_media_rss_candidates",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ScrapeIssue",
                table: "x_media_items",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "x_media_decisions",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    UserId = table.Column<long>(type: "bigint", nullable: false),
                    RequestId = table.Column<string>(type: "text", nullable: false),
                    Input = table.Column<string>(type: "text", nullable: false),
                    Result = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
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
