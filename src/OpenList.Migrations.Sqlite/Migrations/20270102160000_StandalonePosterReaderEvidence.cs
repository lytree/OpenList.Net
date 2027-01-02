using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Sqlite.Migrations;

public partial class StandalonePosterReaderEvidence : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "x_standalone_poster_reader_epoch",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false),
                Epoch = table.Column<Guid>(type: "TEXT", nullable: false),
                Revision = table.Column<long>(type: "INTEGER", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_x_standalone_poster_reader_epoch", x => x.Id);
                table.CheckConstraint("CK_poster_reader_epoch", """ "Id"=1 AND "Epoch"<>'00000000-0000-0000-0000-000000000000' AND "Revision">0 """);
            });
        migrationBuilder.CreateTable(
            name: "x_standalone_poster_reader_events",
            columns: table => new
            {
                Action = table.Column<string>(type: "TEXT", nullable: false),
                AssetRevision = table.Column<long>(type: "INTEGER", nullable: false),
                Kind = table.Column<string>(type: "TEXT", nullable: false),
                ActorId = table.Column<long>(type: "INTEGER", nullable: false),
                Epoch = table.Column<Guid>(type: "TEXT", nullable: false),
                EpochRevision = table.Column<long>(type: "INTEGER", nullable: false),
                EventDigest = table.Column<string>(type: "TEXT", nullable: false),
                ItemId = table.Column<long>(type: "INTEGER", nullable: false),
                LibraryId = table.Column<long>(type: "INTEGER", nullable: false),
                PreviousDigest = table.Column<string>(type: "TEXT", nullable: true),
                PriorSequence = table.Column<long>(type: "INTEGER", nullable: true),
                ReaderId = table.Column<long>(type: "INTEGER", nullable: false),
                RecordedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                RequestId = table.Column<Guid>(type: "TEXT", nullable: false),
                ScopeDigest = table.Column<string>(type: "TEXT", nullable: false),
                ScopeJson = table.Column<string>(type: "TEXT", nullable: false),
                Sequence = table.Column<long>(type: "INTEGER", nullable: false),
                Version = table.Column<int>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_x_standalone_poster_reader_events", x => new { x.ReaderId, x.LibraryId, x.ItemId, x.AssetRevision, x.Kind, x.Sequence });
                table.UniqueConstraint("AK_poster_reader_digest", x => new { x.ReaderId, x.LibraryId, x.ItemId, x.AssetRevision, x.Kind, x.Sequence, x.EventDigest });
                table.CheckConstraint("CK_poster_reader_event", """ "ReaderId">0 AND "LibraryId">0 AND "ItemId">0 AND "AssetRevision"=1 AND "Kind"='poster' AND "Sequence" BETWEEN 1 AND 256 AND "Version"=1 AND "RequestId"<>'00000000-0000-0000-0000-000000000000' AND "Epoch"<>'00000000-0000-0000-0000-000000000000' AND "EpochRevision">0 AND length("EventDigest")=64 AND length("ScopeDigest")=64 AND length("ScopeJson") BETWEEN 2 AND 8192 AND (("Sequence"=1 AND "PriorSequence" IS NULL AND "PreviousDigest" IS NULL AND "Action"='allow') OR ("Sequence">1 AND "PriorSequence" IS NOT NULL AND "PriorSequence"="Sequence"-1 AND "PreviousDigest" IS NOT NULL AND length("PreviousDigest")=64)) AND (("Action" IN ('allow','revoke') AND "ActorId">0) OR ("Action"='restore_revoke' AND "ActorId"=0)) """);
                table.ForeignKey("FK_poster_reader_ownership", x => x.ItemId,
                    "x_media_work_ownership", "ItemId", onDelete: ReferentialAction.Restrict);
                table.ForeignKey("FK_poster_reader_prior",
                    x => new { x.ReaderId, x.LibraryId, x.ItemId, x.AssetRevision, x.Kind, x.PriorSequence, x.PreviousDigest },
                    "x_standalone_poster_reader_events", new[] { "ReaderId", "LibraryId", "ItemId", "AssetRevision", "Kind", "Sequence", "EventDigest" },
                    onDelete: ReferentialAction.Restrict);
            });
        migrationBuilder.CreateIndex("IX_poster_reader_request", "x_standalone_poster_reader_events", "RequestId", unique: true);
        migrationBuilder.CreateIndex("IX_poster_reader_work", "x_standalone_poster_reader_events", "ItemId");
        migrationBuilder.CreateIndex("IX_poster_reader_prior", "x_standalone_poster_reader_events",
            new[] { "ReaderId", "LibraryId", "ItemId", "AssetRevision", "Kind", "PriorSequence", "PreviousDigest" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("CREATE TEMP TABLE x_poster_reader_downgrade_check (n INTEGER NOT NULL CHECK(n=0));");
        migrationBuilder.Sql("""INSERT INTO x_poster_reader_downgrade_check SELECT (SELECT COUNT(*) FROM "x_standalone_poster_reader_events") + (SELECT COUNT(*) FROM "x_standalone_poster_reader_epoch");""");
        migrationBuilder.Sql("DROP TABLE x_poster_reader_downgrade_check;");
        migrationBuilder.DropTable("x_standalone_poster_reader_events");
        migrationBuilder.DropTable("x_standalone_poster_reader_epoch");
    }
}
