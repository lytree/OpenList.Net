using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class EpisodeDownloads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "x_episode_downloads",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    LibraryId = table.Column<long>(type: "bigint", nullable: false),
                    ItemId = table.Column<long>(type: "bigint", nullable: false),
                    UserId = table.Column<long>(type: "bigint", nullable: false),
                    Season = table.Column<int>(type: "integer", nullable: false),
                    Episode = table.Column<int>(type: "integer", nullable: false),
                    RequestId = table.Column<string>(type: "text", nullable: false),
                    ResourceRef = table.Column<string>(type: "text", nullable: false),
                    Version = table.Column<string>(type: "text", nullable: false),
                    Tool = table.Column<string>(type: "text", nullable: false),
                    TargetPath = table.Column<string>(type: "text", nullable: false),
                    Stage = table.Column<string>(type: "text", nullable: false),
                    TaskId = table.Column<string>(type: "text", nullable: true),
                    TransferId = table.Column<string>(type: "text", nullable: true),
                    ExpectedRunId = table.Column<string>(type: "text", nullable: true),
                    RetryRequestId = table.Column<string>(type: "text", nullable: true),
                    ReadyAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_episode_downloads", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_x_episode_downloads_ItemId_Season_Episode",
                table: "x_episode_downloads",
                columns: new[] { "ItemId", "Season", "Episode" },
                unique: true,
                filter: "\"Stage\" <> 'completed'");

            migrationBuilder.CreateIndex(
                name: "IX_x_episode_downloads_LibraryId_ItemId_Season_Episode_Stage",
                table: "x_episode_downloads",
                columns: new[] { "LibraryId", "ItemId", "Season", "Episode", "Stage" });

            migrationBuilder.CreateIndex(
                name: "IX_x_episode_downloads_UserId_RequestId",
                table: "x_episode_downloads",
                columns: new[] { "UserId", "RequestId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "x_episode_downloads");
        }
    }
}
