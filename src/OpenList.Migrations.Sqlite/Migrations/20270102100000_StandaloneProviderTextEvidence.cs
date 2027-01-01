using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Sqlite.Migrations;

public partial class StandaloneProviderTextEvidence : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "x_standalone_provider_text_events",
            columns: table => new
            {
                    ActorId = table.Column<long>(type: "INTEGER", nullable: false),
                    CandidateDigest = table.Column<string>(type: "TEXT", nullable: false),
                    ExpectedHistoryRevision = table.Column<long>(type: "INTEGER", nullable: false),
                    ExpectedItemRevision = table.Column<long>(type: "INTEGER", nullable: false),
                    ItemId = table.Column<long>(type: "INTEGER", nullable: false),
                    LibraryId = table.Column<long>(type: "INTEGER", nullable: false),
                    OperationId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Phase = table.Column<int>(type: "INTEGER", nullable: false),
                    RecordedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    RequestId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ResultHistoryRevision = table.Column<long>(type: "INTEGER", nullable: true),
                    ResultItemRevision = table.Column<long>(type: "INTEGER", nullable: true),
                    ScopeDigest = table.Column<string>(type: "TEXT", nullable: false),
                    SelectionDigest = table.Column<string>(type: "TEXT", nullable: false),
                    SnapshotDigest = table.Column<string>(type: "TEXT", nullable: true),
                    SourceAlias = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    Version = table.Column<int>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_x_standalone_provider_text_events", x => new { x.OperationId, x.Phase });
                table.CheckConstraint("CK_standalone_provider_text_events_shape", "\"OperationId\" <> '00000000-0000-0000-0000-000000000000' AND \"RequestId\" <> '00000000-0000-0000-0000-000000000000' AND \"Version\" = 1 AND \"ActorId\" > 0 AND \"LibraryId\" > 0 AND \"ItemId\" > 0 AND \"ExpectedItemRevision\" > 0 AND \"ExpectedItemRevision\" < 9223372036854775807 AND \"ExpectedHistoryRevision\" = \"ExpectedItemRevision\" - 1 AND \"SourceAlias\" IN ('tmdb','code') AND length(\"ScopeDigest\") = 64 AND length(\"CandidateDigest\") = 64 AND length(\"SelectionDigest\") = 64 AND ((\"Phase\" = 1 AND \"Status\" = 'pending' AND \"ResultItemRevision\" IS NULL AND \"ResultHistoryRevision\" IS NULL AND \"SnapshotDigest\" IS NULL) OR (\"Phase\" = 2 AND ((\"Status\" = 'applied' AND \"ResultItemRevision\" IS NOT NULL AND \"ResultHistoryRevision\" IS NOT NULL AND \"ResultItemRevision\" = \"ExpectedItemRevision\" + 1 AND \"ResultHistoryRevision\" = \"ExpectedHistoryRevision\" + 1 AND \"SnapshotDigest\" IS NOT NULL AND length(\"SnapshotDigest\") = 64) OR (\"Status\" IN ('rejected','superseded','unknown') AND \"ResultItemRevision\" IS NULL AND \"ResultHistoryRevision\" IS NULL AND \"SnapshotDigest\" IS NULL))))");
                table.ForeignKey(name: "FK_standalone_provider_text_events_ownership", column: x => x.ItemId,
                    principalTable: "x_media_work_ownership", principalColumn: "ItemId", onDelete: ReferentialAction.Restrict);
            });
        migrationBuilder.CreateIndex(name: "IX_x_standalone_provider_text_events_ItemId_Phase", table: "x_standalone_provider_text_events", columns: new[] { "ItemId", "Phase" });
        migrationBuilder.CreateIndex(name: "IX_x_standalone_provider_text_events_RequestId_Phase", table: "x_standalone_provider_text_events", columns: new[] { "RequestId", "Phase" }, unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
            migrationBuilder.Sql("CREATE TEMP TABLE x_standalone_provider_downgrade_check (n INTEGER NOT NULL CHECK(n=0));");
            migrationBuilder.Sql("""INSERT INTO x_standalone_provider_downgrade_check SELECT COUNT(*) FROM "x_standalone_provider_text_events";""");
            migrationBuilder.Sql("DROP TABLE x_standalone_provider_downgrade_check;");
        migrationBuilder.DropTable(name: "x_standalone_provider_text_events");
    }
}
