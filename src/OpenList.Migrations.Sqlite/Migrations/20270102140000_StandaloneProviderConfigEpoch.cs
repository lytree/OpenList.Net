using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable
namespace OpenList.Migrations.Sqlite.Migrations;

/// <summary>Local, non-business epoch store; deliberately not mapped/exported.
/// No setting values are read by these triggers. Existing setting writes and
/// restore DELETE/INSERT advance the epoch inside the same transaction.</summary>
public partial class StandaloneProviderConfigEpoch : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE "x_standalone_provider_config_epoch" (
                "Id" INTEGER PRIMARY KEY CHECK ("Id"=1),
                "StoreGeneration" TEXT NOT NULL CHECK (length("StoreGeneration")=32 AND "StoreGeneration" NOT GLOB '*[^0-9a-f]*' AND "StoreGeneration"<>'00000000000000000000000000000000'),
                "Revision" INTEGER NOT NULL CHECK (typeof("Revision")='integer' AND "Revision">0 AND "Revision"<=9223372036854775806)
            );
            INSERT INTO "x_standalone_provider_config_epoch" ("Id","StoreGeneration","Revision") VALUES (1,lower(hex(randomblob(16))),1);
            """);
        foreach (var operation in new[]{"INSERT","UPDATE","DELETE"})
        {
            // The three operation names are compile-time constants, not user input.
            migrationBuilder.Sql($"""
                CREATE TRIGGER "trg_standalone_provider_epoch_{operation.ToLowerInvariant()}" AFTER {operation} ON "x_settings"
                BEGIN
                    UPDATE "x_standalone_provider_config_epoch" SET "Revision"="Revision"+1
                    WHERE "Id"=1 AND "Revision"<9223372036854775806;
                    SELECT CASE WHEN changes()<>1 THEN RAISE(ABORT,'standalone configuration epoch unavailable') END;
                END;
                """);
        }
    }
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        foreach (var operation in new[]{"insert","update","delete"})
            migrationBuilder.Sql($"DROP TRIGGER \"trg_standalone_provider_epoch_{operation}\";");
        migrationBuilder.Sql("DROP TABLE \"x_standalone_provider_config_epoch\";");
    }
}
