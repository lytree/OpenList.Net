using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations;

public partial class StandaloneProviderTextEvidence : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "x_standalone_provider_text_events",
            columns: table => new
            {
                    ActorId = table.Column<long>(type: "bigint", nullable: false),
                    CandidateDigest = table.Column<string>(type: "text", nullable: false),
                    ExpectedHistoryRevision = table.Column<long>(type: "bigint", nullable: false),
                    ExpectedItemRevision = table.Column<long>(type: "bigint", nullable: false),
                    ItemId = table.Column<long>(type: "bigint", nullable: false),
                    LibraryId = table.Column<long>(type: "bigint", nullable: false),
                    OperationId = table.Column<Guid>(type: "uuid", nullable: false),
                    Phase = table.Column<int>(type: "integer", nullable: false),
                    RecordedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                    ResultHistoryRevision = table.Column<long>(type: "bigint", nullable: true),
                    ResultItemRevision = table.Column<long>(type: "bigint", nullable: true),
                    ScopeDigest = table.Column<string>(type: "text", nullable: false),
                    SelectionDigest = table.Column<string>(type: "text", nullable: false),
                    SnapshotDigest = table.Column<string>(type: "text", nullable: true),
                    SourceAlias = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "text", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false)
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
            migrationBuilder.Sql("""DO $guard$ BEGIN IF EXISTS (SELECT 1 FROM "x_standalone_provider_text_events") THEN RAISE EXCEPTION 'standalone provider evidence prevents downgrade'; END IF; END $guard$;""");
        migrationBuilder.DropTable(name: "x_standalone_provider_text_events");
    }
}
