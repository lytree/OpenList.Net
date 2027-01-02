using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations;

public partial class StandalonePosterReaderEvidence : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "x_standalone_poster_reader_epoch",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false),
                Epoch = table.Column<Guid>(type: "uuid", nullable: false),
                Revision = table.Column<long>(type: "bigint", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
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
                Action = table.Column<string>(type: "text", nullable: false),
                AssetRevision = table.Column<long>(type: "bigint", nullable: false),
                Kind = table.Column<string>(type: "text", nullable: false),
                ActorId = table.Column<long>(type: "bigint", nullable: false),
                Epoch = table.Column<Guid>(type: "uuid", nullable: false),
                EpochRevision = table.Column<long>(type: "bigint", nullable: false),
                EventDigest = table.Column<string>(type: "text", nullable: false),
                ItemId = table.Column<long>(type: "bigint", nullable: false),
                LibraryId = table.Column<long>(type: "bigint", nullable: false),
                PreviousDigest = table.Column<string>(type: "text", nullable: true),
                PriorSequence = table.Column<long>(type: "bigint", nullable: true),
                ReaderId = table.Column<long>(type: "bigint", nullable: false),
                RecordedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                ScopeDigest = table.Column<string>(type: "text", nullable: false),
                ScopeJson = table.Column<string>(type: "text", nullable: false),
                Sequence = table.Column<long>(type: "bigint", nullable: false),
                Version = table.Column<int>(type: "integer", nullable: false)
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
        migrationBuilder.Sql("""DO $guard$ BEGIN IF EXISTS (SELECT 1 FROM "x_standalone_poster_reader_events") OR EXISTS (SELECT 1 FROM "x_standalone_poster_reader_epoch") THEN RAISE EXCEPTION 'standalone poster reader evidence prevents downgrade'; END IF; END $guard$;""");
        migrationBuilder.DropTable("x_standalone_poster_reader_events");
        migrationBuilder.DropTable("x_standalone_poster_reader_epoch");
    }
}
