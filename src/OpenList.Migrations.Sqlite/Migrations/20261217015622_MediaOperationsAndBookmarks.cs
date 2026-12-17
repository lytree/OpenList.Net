using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class MediaOperationsAndBookmarks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PreferencesJson",
                table: "x_media_library_profiles",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Fingerprint",
                table: "x_media_field_values",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "PersonId",
                table: "x_media_field_values",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Incremental",
                table: "x_media_extraction_runs",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "x_media_extraction_issues",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    RunId = table.Column<long>(type: "INTEGER", nullable: false),
                    ItemId = table.Column<long>(type: "INTEGER", nullable: false),
                    Key = table.Column<string>(type: "TEXT", nullable: false),
                    Source = table.Column<string>(type: "TEXT", nullable: false),
                    Original = table.Column<string>(type: "TEXT", nullable: true),
                    Candidate = table.Column<string>(type: "TEXT", nullable: true),
                    Message = table.Column<string>(type: "TEXT", nullable: false),
                    Reviewed = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_extraction_issues", x => x.Id);
                    table.ForeignKey(
                        name: "FK_x_media_extraction_issues_x_media_extraction_runs_RunId",
                        column: x => x.RunId,
                        principalTable: "x_media_extraction_runs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "x_media_operations",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    LibraryId = table.Column<long>(type: "INTEGER", nullable: false),
                    Owner = table.Column<string>(type: "TEXT", nullable: true),
                    Kind = table.Column<string>(type: "TEXT", nullable: false),
                    State = table.Column<string>(type: "TEXT", nullable: false),
                    FileId = table.Column<long>(type: "INTEGER", nullable: true),
                    Source = table.Column<string>(type: "TEXT", nullable: true),
                    Target = table.Column<string>(type: "TEXT", nullable: true),
                    Size = table.Column<long>(type: "INTEGER", nullable: false),
                    Stamp = table.Column<long>(type: "INTEGER", nullable: false),
                    Error = table.Column<string>(type: "TEXT", nullable: true),
                    Updated = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_operations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_x_media_operations_x_media_libraries_LibraryId",
                        column: x => x.LibraryId,
                        principalTable: "x_media_libraries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "x_media_playback_marks",
                columns: table => new
                {
                    UserId = table.Column<long>(type: "INTEGER", nullable: false),
                    FileId = table.Column<long>(type: "INTEGER", nullable: false),
                    Marks = table.Column<string>(type: "TEXT", nullable: false),
                    Intro = table.Column<double>(type: "REAL", nullable: false),
                    Outro = table.Column<double>(type: "REAL", nullable: false),
                    Version = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_playback_marks", x => new { x.UserId, x.FileId });
                    table.ForeignKey(
                        name: "FK_x_media_playback_marks_x_media_files_FileId",
                        column: x => x.FileId,
                        principalTable: "x_media_files",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_x_media_field_values_PersonId",
                table: "x_media_field_values",
                column: "PersonId");

            migrationBuilder.CreateIndex(
                name: "IX_x_media_extraction_issues_RunId_Reviewed",
                table: "x_media_extraction_issues",
                columns: new[] { "RunId", "Reviewed" });

            migrationBuilder.CreateIndex(
                name: "IX_x_media_operations_LibraryId_State_Kind",
                table: "x_media_operations",
                columns: new[] { "LibraryId", "State", "Kind" });

            migrationBuilder.CreateIndex(
                name: "IX_x_media_playback_marks_FileId",
                table: "x_media_playback_marks",
                column: "FileId");

            migrationBuilder.AddForeignKey(
                name: "FK_x_media_field_values_x_media_persons_PersonId",
                table: "x_media_field_values",
                column: "PersonId",
                principalTable: "x_media_persons",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_x_media_field_values_x_media_persons_PersonId",
                table: "x_media_field_values");

            migrationBuilder.DropTable(
                name: "x_media_extraction_issues");

            migrationBuilder.DropTable(
                name: "x_media_operations");

            migrationBuilder.DropTable(
                name: "x_media_playback_marks");

            migrationBuilder.DropIndex(
                name: "IX_x_media_field_values_PersonId",
                table: "x_media_field_values");

            migrationBuilder.DropColumn(
                name: "PreferencesJson",
                table: "x_media_library_profiles");

            migrationBuilder.DropColumn(
                name: "Fingerprint",
                table: "x_media_field_values");

            migrationBuilder.DropColumn(
                name: "PersonId",
                table: "x_media_field_values");

            migrationBuilder.DropColumn(
                name: "Incremental",
                table: "x_media_extraction_runs");
        }
    }
}
