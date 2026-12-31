using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenList.Migrations.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class AddContentPublicationRevocation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Revoked",
                table: "x_media_content_publication_states",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "x_media_content_publication_states" WHERE "Revoked") THEN
                        RAISE EXCEPTION 'Clear content publication revocation evidence before downgrade';
                    END IF;
                END $$;
                """);
            migrationBuilder.DropColumn(
                name: "Revoked",
                table: "x_media_content_publication_states");
        }
    }
}
