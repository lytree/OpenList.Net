using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations;

public partial class StandalonePosterEvidence : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "x_standalone_poster_events",
            columns: table => new
            {
                ActorId = table.Column<long>(type: "bigint", nullable: false),
                ApprovalDigest = table.Column<string>(type: "text", nullable: false),
                AssetRevision = table.Column<long>(type: "bigint", nullable: true),
                ByteLength = table.Column<int>(type: "integer", nullable: true),
                CanonicalSha256 = table.Column<string>(type: "text", nullable: true),
                ChainDigest = table.Column<string>(type: "text", nullable: false),
                Channels = table.Column<int>(type: "integer", nullable: true),
                DescriptorDigest = table.Column<string>(type: "text", nullable: false),
                ExternalId = table.Column<string>(type: "text", nullable: false),
                Height = table.Column<int>(type: "integer", nullable: true),
                HostDigest = table.Column<string>(type: "text", nullable: false),
                ItemId = table.Column<long>(type: "bigint", nullable: false),
                Kind = table.Column<string>(type: "text", nullable: false),
                LibraryId = table.Column<long>(type: "bigint", nullable: false),
                MembershipRevision = table.Column<long>(type: "bigint", nullable: false),
                OperationId = table.Column<Guid>(type: "uuid", nullable: false),
                OwnershipRevision = table.Column<long>(type: "bigint", nullable: false),
                Phase = table.Column<int>(type: "integer", nullable: false),
                PolicyRevision = table.Column<long>(type: "bigint", nullable: false),
                RecordedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                ScopeDigest = table.Column<string>(type: "text", nullable: false),
                SnapshotDigest = table.Column<string>(type: "text", nullable: false),
                SourceAlias = table.Column<string>(type: "text", nullable: false),
                SourceSha256 = table.Column<string>(type: "text", nullable: true),
                Status = table.Column<string>(type: "text", nullable: false),
                TextHistoryRevision = table.Column<long>(type: "bigint", nullable: false),
                TextOperationId = table.Column<Guid>(type: "uuid", nullable: false),
                TextPhase = table.Column<int>(type: "integer", nullable: false),
                TextRequestId = table.Column<Guid>(type: "uuid", nullable: false),
                TextRevision = table.Column<long>(type: "bigint", nullable: false),
                Version = table.Column<int>(type: "integer", nullable: false),
                Width = table.Column<int>(type: "integer", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_x_standalone_poster_events", x => new { x.OperationId, x.Phase });
                table.CheckConstraint("CK_standalone_poster_event_shape", "\"OperationId\" <> '00000000-0000-0000-0000-000000000000' AND \"RequestId\" <> '00000000-0000-0000-0000-000000000000' AND \"TextOperationId\" <> '00000000-0000-0000-0000-000000000000' AND \"TextRequestId\" <> '00000000-0000-0000-0000-000000000000' AND \"OperationId\" <> \"TextOperationId\" AND \"RequestId\" <> \"TextRequestId\" AND \"Version\" = 1 AND \"ActorId\" > 0 AND \"LibraryId\" > 0 AND \"ItemId\" > 0 AND \"OwnershipRevision\" > 0 AND \"MembershipRevision\" > 0 AND \"PolicyRevision\" > 0 AND \"TextRevision\" BETWEEN 2 AND 130 AND \"TextHistoryRevision\" = \"TextRevision\" - 1 AND \"Kind\" = 'poster' AND \"SourceAlias\" IN ('tmdb','code') AND length(\"ExternalId\") BETWEEN 1 AND 128 AND length(\"ChainDigest\") = 64 AND length(\"SnapshotDigest\") = 64 AND length(\"ScopeDigest\") = 64 AND length(\"HostDigest\") = 64 AND length(\"DescriptorDigest\") = 64 AND length(\"ApprovalDigest\") = 64 AND \"TextPhase\" = 2 AND ((\"Phase\" = 1 AND \"Status\" = 'pending' AND \"AssetRevision\" IS NULL AND \"SourceSha256\" IS NULL AND \"CanonicalSha256\" IS NULL AND \"ByteLength\" IS NULL AND \"Width\" IS NULL AND \"Height\" IS NULL AND \"Channels\" IS NULL) OR (\"Phase\" = 2 AND ((\"Status\" = 'applied' AND \"AssetRevision\" IS NOT NULL AND \"SourceSha256\" IS NOT NULL AND \"CanonicalSha256\" IS NOT NULL AND \"ByteLength\" IS NOT NULL AND \"Width\" IS NOT NULL AND \"Height\" IS NOT NULL AND \"Channels\" IS NOT NULL AND \"AssetRevision\" = 1 AND length(\"SourceSha256\") = 64 AND length(\"CanonicalSha256\") = 64 AND \"ByteLength\" BETWEEN 57 AND 2097152 AND \"Width\" BETWEEN 1 AND 1024 AND \"Height\" BETWEEN 1 AND 1024 AND \"Channels\" IN (3,4) AND \"Width\" * \"Height\" <= 1048576 AND (\"Width\" * \"Channels\" + 1) * \"Height\" <= 4194304) OR (\"Status\" IN ('rejected','superseded','unknown') AND \"AssetRevision\" IS NULL AND \"SourceSha256\" IS NULL AND \"CanonicalSha256\" IS NULL AND \"ByteLength\" IS NULL AND \"Width\" IS NULL AND \"Height\" IS NULL AND \"Channels\" IS NULL))))");
                table.ForeignKey(name: "FK_poster_events_history", columns: x => new { x.ItemId, x.TextHistoryRevision },
                    principalTable: "x_work_metadata_revisions", principalColumns: new[] { "ItemId", "Revision" }, onDelete: ReferentialAction.Restrict);
                table.ForeignKey(name: "FK_poster_events_text_terminal", columns: x => new { x.TextOperationId, x.TextPhase },
                    principalTable: "x_standalone_provider_text_events", principalColumns: new[] { "OperationId", "Phase" }, onDelete: ReferentialAction.Restrict);
            });
        migrationBuilder.CreateIndex(name: "IX_poster_events_request_phase", table: "x_standalone_poster_events", columns: new[] { "RequestId", "Phase" }, unique: true);
        migrationBuilder.CreateIndex(name: "IX_poster_events_item_text_kind_phase", table: "x_standalone_poster_events", columns: new[] { "ItemId", "TextRevision", "Kind", "Phase" }, unique: true);
        migrationBuilder.CreateIndex(name: "IX_poster_events_work_history", table: "x_standalone_poster_events", columns: new[] { "ItemId", "TextHistoryRevision" });
        migrationBuilder.CreateIndex(name: "IX_poster_events_text_terminal", table: "x_standalone_poster_events", columns: new[] { "TextOperationId", "TextPhase" });

        migrationBuilder.CreateTable(
            name: "x_standalone_poster_objects",
            columns: table => new
            {
                ActorId = table.Column<long>(type: "bigint", nullable: false),
                ApprovalDigest = table.Column<string>(type: "text", nullable: false),
                AssetRevision = table.Column<long>(type: "bigint", nullable: false),
                ByteLength = table.Column<int>(type: "integer", nullable: false),
                Bytes = table.Column<byte[]>(type: "bytea", nullable: false),
                CanonicalSha256 = table.Column<string>(type: "text", nullable: false),
                ChainDigest = table.Column<string>(type: "text", nullable: false),
                Channels = table.Column<int>(type: "integer", nullable: false),
                ContentType = table.Column<string>(type: "text", nullable: false),
                DescriptorDigest = table.Column<string>(type: "text", nullable: false),
                ExternalId = table.Column<string>(type: "text", nullable: false),
                Height = table.Column<int>(type: "integer", nullable: false),
                HostDigest = table.Column<string>(type: "text", nullable: false),
                ItemId = table.Column<long>(type: "bigint", nullable: false),
                Kind = table.Column<string>(type: "text", nullable: false),
                LibraryId = table.Column<long>(type: "bigint", nullable: false),
                MembershipRevision = table.Column<long>(type: "bigint", nullable: false),
                OperationId = table.Column<Guid>(type: "uuid", nullable: false),
                OwnershipRevision = table.Column<long>(type: "bigint", nullable: false),
                Phase = table.Column<int>(type: "integer", nullable: false),
                PolicyRevision = table.Column<long>(type: "bigint", nullable: false),
                RecordedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                RequestId = table.Column<Guid>(type: "uuid", nullable: false),
                ScopeDigest = table.Column<string>(type: "text", nullable: false),
                SnapshotDigest = table.Column<string>(type: "text", nullable: false),
                SourceAlias = table.Column<string>(type: "text", nullable: false),
                SourceSha256 = table.Column<string>(type: "text", nullable: false),
                TextHistoryRevision = table.Column<long>(type: "bigint", nullable: false),
                TextOperationId = table.Column<Guid>(type: "uuid", nullable: false),
                TextRequestId = table.Column<Guid>(type: "uuid", nullable: false),
                TextRevision = table.Column<long>(type: "bigint", nullable: false),
                Version = table.Column<int>(type: "integer", nullable: false),
                Width = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_x_standalone_poster_objects", x => new { x.ItemId, x.AssetRevision, x.Kind });
                table.CheckConstraint("CK_standalone_poster_object_shape", "\"OperationId\" <> '00000000-0000-0000-0000-000000000000' AND \"RequestId\" <> '00000000-0000-0000-0000-000000000000' AND \"TextOperationId\" <> '00000000-0000-0000-0000-000000000000' AND \"TextRequestId\" <> '00000000-0000-0000-0000-000000000000' AND \"OperationId\" <> \"TextOperationId\" AND \"RequestId\" <> \"TextRequestId\" AND \"Version\" = 1 AND \"ActorId\" > 0 AND \"LibraryId\" > 0 AND \"ItemId\" > 0 AND \"OwnershipRevision\" > 0 AND \"MembershipRevision\" > 0 AND \"PolicyRevision\" > 0 AND \"TextRevision\" BETWEEN 2 AND 130 AND \"TextHistoryRevision\" = \"TextRevision\" - 1 AND \"Kind\" = 'poster' AND \"SourceAlias\" IN ('tmdb','code') AND length(\"ExternalId\") BETWEEN 1 AND 128 AND length(\"ChainDigest\") = 64 AND length(\"SnapshotDigest\") = 64 AND length(\"ScopeDigest\") = 64 AND length(\"HostDigest\") = 64 AND length(\"DescriptorDigest\") = 64 AND length(\"ApprovalDigest\") = 64 AND \"Phase\" = 2 AND \"AssetRevision\" IS NOT NULL AND \"SourceSha256\" IS NOT NULL AND \"CanonicalSha256\" IS NOT NULL AND \"ByteLength\" IS NOT NULL AND \"Width\" IS NOT NULL AND \"Height\" IS NOT NULL AND \"Channels\" IS NOT NULL AND \"AssetRevision\" = 1 AND length(\"SourceSha256\") = 64 AND length(\"CanonicalSha256\") = 64 AND \"ByteLength\" BETWEEN 57 AND 2097152 AND \"Width\" BETWEEN 1 AND 1024 AND \"Height\" BETWEEN 1 AND 1024 AND \"Channels\" IN (3,4) AND \"Width\" * \"Height\" <= 1048576 AND (\"Width\" * \"Channels\" + 1) * \"Height\" <= 4194304 AND \"ContentType\" = 'image/png' AND length(\"Bytes\") = \"ByteLength\"");
                table.ForeignKey(name: "FK_poster_objects_terminal", columns: x => new { x.OperationId, x.Phase },
                    principalTable: "x_standalone_poster_events", principalColumns: new[] { "OperationId", "Phase" }, onDelete: ReferentialAction.Restrict);
                table.ForeignKey(name: "FK_poster_objects_history", columns: x => new { x.ItemId, x.TextHistoryRevision },
                    principalTable: "x_work_metadata_revisions", principalColumns: new[] { "ItemId", "Revision" }, onDelete: ReferentialAction.Restrict);
            });
        migrationBuilder.CreateIndex(name: "IX_poster_objects_terminal", table: "x_standalone_poster_objects", columns: new[] { "OperationId", "Phase" }, unique: true);
        migrationBuilder.CreateIndex(name: "IX_poster_objects_item_text_kind", table: "x_standalone_poster_objects", columns: new[] { "ItemId", "TextRevision", "Kind" }, unique: true);
        migrationBuilder.CreateIndex(name: "IX_poster_objects_work_history", table: "x_standalone_poster_objects", columns: new[] { "ItemId", "TextHistoryRevision" });
        migrationBuilder.CreateIndex(name: "IX_poster_objects_library", table: "x_standalone_poster_objects", column: "LibraryId");

    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""DO $guard$ BEGIN IF EXISTS (SELECT 1 FROM "x_standalone_poster_events") OR EXISTS (SELECT 1 FROM "x_standalone_poster_objects") THEN RAISE EXCEPTION 'standalone poster evidence prevents downgrade'; END IF; END $guard$;""");
        migrationBuilder.DropTable(name: "x_standalone_poster_objects");
        migrationBuilder.DropTable(name: "x_standalone_poster_events");
    }
}

