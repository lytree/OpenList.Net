using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class AddContentPublicationPersonArtwork : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "x_media_content_person_artwork_manifests",
                columns: table => new
                {
                    LibraryId = table.Column<long>(type: "bigint", nullable: false),
                    PublicationId = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    EvidenceJson = table.Column<string>(type: "character varying(1048576)", maxLength: 1048576, nullable: false),
                    EvidenceDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_x_media_content_person_artwork_manifests", x => x.LibraryId);
                    table.ForeignKey(
                        name: "FK_x_media_content_person_artwork_manifests_x_media_content_pu~",
                        column: x => x.LibraryId,
                        principalTable: "x_media_content_publications",
                        principalColumn: "LibraryId",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $guard$ BEGIN
                    IF EXISTS (SELECT 1 FROM "x_media_content_person_artwork_manifests") THEN
                        RAISE EXCEPTION 'Clear content person artwork evidence before downgrading';
                    END IF;
                END $guard$;
                """);
            migrationBuilder.DropTable(
                name: "x_media_content_person_artwork_manifests");
        }
    }
}
