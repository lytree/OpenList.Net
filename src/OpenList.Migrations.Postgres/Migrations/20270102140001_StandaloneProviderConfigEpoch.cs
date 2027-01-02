using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable
namespace OpenList.Migrations.Postgres.Migrations;

/// <summary>Local, non-business epoch store; deliberately not mapped/exported.
/// The trigger function uses the actual settings table schema, never caller
/// settings or a credential, and commits/rolls back with the setting changes.</summary>
public partial class StandaloneProviderConfigEpoch : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE "x_standalone_provider_config_epoch" (
                "Id" bigint PRIMARY KEY CHECK ("Id"=1),
                "StoreGeneration" text NOT NULL CHECK ("StoreGeneration" ~ '^[0-9a-f]{32}$' AND "StoreGeneration"<>'00000000000000000000000000000000'),
                "Revision" bigint NOT NULL CHECK ("Revision">0 AND "Revision"<=9223372036854775806)
            );
            INSERT INTO "x_standalone_provider_config_epoch" ("Id","StoreGeneration","Revision") VALUES (1,replace(gen_random_uuid()::text,'-',''),1);
            CREATE FUNCTION standalone_provider_epoch_advance() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS $$
            DECLARE affected integer;
            BEGIN
                EXECUTE format('UPDATE %I.%I SET "Revision"="Revision"+1 WHERE "Id"=1 AND "Revision"<9223372036854775806',TG_TABLE_SCHEMA,'x_standalone_provider_config_epoch');
                GET DIAGNOSTICS affected=ROW_COUNT;
                IF affected<>1 THEN RAISE EXCEPTION 'standalone configuration epoch unavailable' USING ERRCODE='23514'; END IF;
                RETURN NULL;
            END;
            $$;
            CREATE TRIGGER trg_standalone_provider_epoch_rows AFTER INSERT OR UPDATE OR DELETE ON "x_settings"
            FOR EACH ROW EXECUTE FUNCTION standalone_provider_epoch_advance();
            CREATE TRIGGER trg_standalone_provider_epoch_truncate AFTER TRUNCATE ON "x_settings"
            FOR EACH STATEMENT EXECUTE FUNCTION standalone_provider_epoch_advance();
            """);
    }
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER trg_standalone_provider_epoch_truncate ON "x_settings";
            DROP TRIGGER trg_standalone_provider_epoch_rows ON "x_settings";
            DROP FUNCTION standalone_provider_epoch_advance();
            DROP TABLE "x_standalone_provider_config_epoch";
            """);
    }
}
