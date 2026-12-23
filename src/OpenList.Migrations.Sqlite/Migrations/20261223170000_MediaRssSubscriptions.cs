using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class MediaRssSubscriptions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "x_media_rss_subscriptions",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Url = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: false),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    CheckIntervalMinutes = table.Column<int>(type: "INTEGER", nullable: false),
                    IncludeKeywords = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    ExcludeKeywords = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    AutoDownload = table.Column<bool>(type: "INTEGER", nullable: false),
                    DownloadTool = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    StagingDirectory = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: true),
                    AutoOrganize = table.Column<bool>(type: "INTEGER", nullable: false),
                    LibraryId = table.Column<long>(type: "INTEGER", nullable: true),
                    Preset = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Pattern = table.Column<string>(type: "TEXT", maxLength: 400, nullable: true),
                    CursorKey = table.Column<string>(type: "TEXT", maxLength: 512, nullable: true),
                    CursorPublishedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    LastCheckedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    LastError = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_rss_subscriptions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "x_media_rss_candidates",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SubscriptionId = table.Column<long>(type: "INTEGER", nullable: false),
                    EntryGuid = table.Column<string>(type: "TEXT", maxLength: 512, nullable: true),
                    DedupeKey = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false),
                    Link = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: false),
                    Title = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    EnclosureUrl = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: true),
                    PublishedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    Size = table.Column<long>(type: "INTEGER", nullable: true),
                    TitleKey = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                    MediaTitle = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                    Season = table.Column<int>(type: "INTEGER", nullable: true),
                    Episode = table.Column<int>(type: "INTEGER", nullable: true),
                    Version = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    MediaKey = table.Column<string>(type: "TEXT", maxLength: 400, nullable: true),
                    State = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Reason = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    Error = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    DownloadTool = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    StagingDirectory = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: true),
                    StageDirectory = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: true),
                    DownloadTaskId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    OrganizeBatchId = table.Column<long>(type: "INTEGER", nullable: true),
                    LibraryId = table.Column<long>(type: "INTEGER", nullable: true),
                    ItemId = table.Column<long>(type: "INTEGER", nullable: true),
                    StageSignature = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    StableChecks = table.Column<int>(type: "INTEGER", nullable: false),
                    ScanPurpose = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    ScanStartedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    DownloadedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_rss_candidates", x => x.Id);
                    table.ForeignKey(
                        name: "FK_x_media_rss_candidates_x_media_rss_subscriptions_SubscriptionId",
                        column: x => x.SubscriptionId,
                        principalTable: "x_media_rss_subscriptions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_x_media_rss_candidates_MediaKey",
                table: "x_media_rss_candidates",
                column: "MediaKey");

            migrationBuilder.CreateIndex(
                name: "IX_x_media_rss_candidates_SubscriptionId_DedupeKey",
                table: "x_media_rss_candidates",
                columns: new[] { "SubscriptionId", "DedupeKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_x_media_rss_candidates_SubscriptionId_State",
                table: "x_media_rss_candidates",
                columns: new[] { "SubscriptionId", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_x_media_rss_subscriptions_Enabled",
                table: "x_media_rss_subscriptions",
                column: "Enabled");

            migrationBuilder.CreateIndex(
                name: "IX_x_media_rss_subscriptions_Url",
                table: "x_media_rss_subscriptions",
                column: "Url",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "x_media_rss_candidates");

            migrationBuilder.DropTable(
                name: "x_media_rss_subscriptions");
        }
    }
}
