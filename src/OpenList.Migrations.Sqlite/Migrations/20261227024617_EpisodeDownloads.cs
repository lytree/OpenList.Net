using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Sqlite.Migrations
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
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    LibraryId = table.Column<long>(type: "INTEGER", nullable: false),
                    ItemId = table.Column<long>(type: "INTEGER", nullable: false),
                    UserId = table.Column<long>(type: "INTEGER", nullable: false),
                    Season = table.Column<int>(type: "INTEGER", nullable: false),
                    Episode = table.Column<int>(type: "INTEGER", nullable: false),
                    RequestId = table.Column<string>(type: "TEXT", nullable: false),
                    ResourceRef = table.Column<string>(type: "TEXT", nullable: false),
                    Version = table.Column<string>(type: "TEXT", nullable: false),
                    Tool = table.Column<string>(type: "TEXT", nullable: false),
                    TargetPath = table.Column<string>(type: "TEXT", nullable: false),
                    Stage = table.Column<string>(type: "TEXT", nullable: false),
                    TaskId = table.Column<string>(type: "TEXT", nullable: true),
                    TransferId = table.Column<string>(type: "TEXT", nullable: true),
                    ExpectedRunId = table.Column<string>(type: "TEXT", nullable: true),
                    RetryRequestId = table.Column<string>(type: "TEXT", nullable: true),
                    ReadyAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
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
