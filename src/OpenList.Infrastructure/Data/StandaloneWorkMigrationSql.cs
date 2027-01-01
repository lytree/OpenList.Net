namespace OpenList.Infrastructure.Data;

// Provider migrations and legacy adoption share these exact DDL definitions.
// The PostgreSQL table is a concurrency mutex only, not a work/permission record.
// It is deliberately outside the EF/backup model; a restored database rebuilds
// mutex rows lazily. No legitimate historical orphan is materialized as a work.
public static class StandaloneWorkMigrationSql
{
    public const string Constraint = "CK_x_media_items_work_origin_path";
    public const string Rule = """("WorkOrigin" = 0 AND "DirectoryPath" IS NOT NULL) OR ("WorkOrigin" = 1 AND "DirectoryPath" IS NULL)""";
    public const string SqliteItemInsert = """
        CREATE TRIGGER "tr_standalone_item_insert" AFTER INSERT ON "x_media_items"
        WHEN NEW."WorkOrigin" = 1 AND EXISTS (SELECT 1 FROM "x_media_files" WHERE "ItemId" = NEW."Id")
        BEGIN SELECT RAISE(ABORT, 'standalone work cannot have files'); END;
        """;
    public const string SqliteItemUpdate = """
        CREATE TRIGGER "tr_standalone_item_update" AFTER UPDATE OF "Id", "WorkOrigin" ON "x_media_items"
        WHEN NEW."WorkOrigin" = 1 AND EXISTS (SELECT 1 FROM "x_media_files" WHERE "ItemId" = NEW."Id")
        BEGIN SELECT RAISE(ABORT, 'standalone work cannot have files'); END;
        """;
    public const string SqliteFileInsert = """
        CREATE TRIGGER "tr_standalone_file_insert" AFTER INSERT ON "x_media_files"
        WHEN EXISTS (SELECT 1 FROM "x_media_items" WHERE "Id" = NEW."ItemId" AND "WorkOrigin" = 1)
        BEGIN SELECT RAISE(ABORT, 'standalone work cannot have files'); END;
        """;
    public const string SqliteFileUpdate = """
        CREATE TRIGGER "tr_standalone_file_update" AFTER UPDATE OF "ItemId" ON "x_media_files"
        WHEN EXISTS (SELECT 1 FROM "x_media_items" WHERE "Id" = NEW."ItemId" AND "WorkOrigin" = 1)
        BEGIN SELECT RAISE(ABORT, 'standalone work cannot have files'); END;
        """;
    public static readonly string[] SqliteUp = [SqliteItemInsert,SqliteItemUpdate,SqliteFileInsert,SqliteFileUpdate];
    public static readonly string[] SqliteDown = [
        "DROP TRIGGER \"tr_standalone_item_insert\";", "DROP TRIGGER \"tr_standalone_item_update\";",
        "DROP TRIGGER \"tr_standalone_file_insert\";", "DROP TRIGGER \"tr_standalone_file_update\";"
    ];

    public const string PgGuardTable = """CREATE TABLE "x_media_work_file_mutex" ("ItemId" bigint PRIMARY KEY);""";
    // The same ItemId is written before each opposing check. Under read committed
    // the volatile trigger's subsequent query sees a newly committed competitor;
    // under repeatable read/serializable a changed mutex row aborts the stale
    // transaction. A passive/advisory lock alone cannot guarantee that case.
    public const string PgItemBody = """
        BEGIN
            IF NEW."WorkOrigin" = 1 THEN
                INSERT INTO "x_media_work_file_mutex" ("ItemId") VALUES (NEW."Id")
                    ON CONFLICT ("ItemId") DO UPDATE SET "ItemId" = EXCLUDED."ItemId";
                IF EXISTS (SELECT 1 FROM "x_media_files" WHERE "ItemId" = NEW."Id") THEN
                    RAISE EXCEPTION 'standalone work cannot have files' USING ERRCODE = '23514';
                END IF;
            END IF;
            RETURN NEW;
        END;
        """;
    public const string PgFileBody = """
        BEGIN
            INSERT INTO "x_media_work_file_mutex" ("ItemId") VALUES (NEW."ItemId")
                ON CONFLICT ("ItemId") DO UPDATE SET "ItemId" = EXCLUDED."ItemId";
            IF EXISTS (SELECT 1 FROM "x_media_items" WHERE "Id" = NEW."ItemId" AND "WorkOrigin" = 1) THEN
                RAISE EXCEPTION 'standalone work cannot have files' USING ERRCODE = '23514';
            END IF;
            RETURN NEW;
        END;
        """;
    public static readonly string[] PostgresUp = [PgGuardTable,
        "CREATE FUNCTION x_standalone_item_guard() RETURNS trigger LANGUAGE plpgsql VOLATILE AS $guard$"+PgItemBody+"$guard$;",
        "CREATE FUNCTION x_standalone_file_guard() RETURNS trigger LANGUAGE plpgsql VOLATILE AS $guard$"+PgFileBody+"$guard$;",
        """CREATE TRIGGER tr_standalone_item_guard AFTER INSERT OR UPDATE OF "Id", "WorkOrigin" ON "x_media_items" FOR EACH ROW EXECUTE FUNCTION x_standalone_item_guard();""",
        """CREATE TRIGGER tr_standalone_file_guard AFTER INSERT OR UPDATE OF "ItemId" ON "x_media_files" FOR EACH ROW EXECUTE FUNCTION x_standalone_file_guard();"""
    ];
    public static readonly string[] PostgresDown = [
        "DROP TRIGGER tr_standalone_item_guard ON x_media_items;", "DROP TRIGGER tr_standalone_file_guard ON x_media_files;",
        "DROP FUNCTION x_standalone_item_guard();", "DROP FUNCTION x_standalone_file_guard();", "DROP TABLE x_media_work_file_mutex;"
    ];
    public const string PgRefuseDowngrade = """
        DO $guard$ BEGIN IF EXISTS (SELECT 1 FROM "x_media_items" WHERE "WorkOrigin" <> 0 OR "DirectoryPath" IS NULL)
            THEN RAISE EXCEPTION 'standalone works prevent downgrade'; END IF; END $guard$;
        """;
    // There must be no conversion to an empty string path on downgrade.
    public static readonly string[] SqliteRefuseDowngrade = [
        "CREATE TEMP TABLE x_standalone_downgrade_check (n INTEGER NOT NULL CHECK(n=0));",
        """INSERT INTO x_standalone_downgrade_check SELECT COUNT(*) FROM "x_media_items" WHERE "WorkOrigin" <> 0 OR "DirectoryPath" IS NULL;""",
        "DROP TABLE x_standalone_downgrade_check;"
    ];
}
