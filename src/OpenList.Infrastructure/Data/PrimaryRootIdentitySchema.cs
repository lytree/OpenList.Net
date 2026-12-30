using Microsoft.EntityFrameworkCore;

namespace OpenList.Infrastructure.Data;

/// <summary>Idempotent compatibility for untracked/EnsureCreated media schemas.
/// Do not infer identities for a corrupted versioned root at ordinary startup.
/// Legacy adoption and an actually missing identity column perform the same one-time
/// backfill as the revision migration. Historical scan logs stay unbound.</summary>
internal static class PrimaryRootIdentitySchema
{
    internal static async Task EnsureAsync(OpenListDbContext db, bool postgres, bool adoptingLegacy, CancellationToken ct)
    {
        const string libraries = "x_media_libraries", scans = "x_media_scan_logs";
        const string operations = "x_media_operations", batches = "x_media_organize_batches";
        var hasLibraries = await DbInitializer.TableExistsAsync(db, libraries, postgres, ct);
        var hasScans = await DbInitializer.TableExistsAsync(db, scans, postgres, ct);
        var addIdentity = hasLibraries && !await DbInitializer.ColumnExistsAsync(db, libraries, "RootIdentity", postgres, ct);
        var addVersion = hasLibraries && !await DbInitializer.ColumnExistsAsync(db, libraries, "RootVersion", postgres, ct);
        var addScanIdentity = hasScans && !await DbInitializer.ColumnExistsAsync(db, scans, "RootIdentity", postgres, ct);
        var addScanVersion = hasScans && !await DbInitializer.ColumnExistsAsync(db, scans, "RootVersion", postgres, ct);
        var addRootCoverage = hasScans && !await DbInitializer.ColumnExistsAsync(db, scans, "RootCoverageJson", postgres, ct);
        var addOperationBinding = await DbInitializer.TableExistsAsync(db, operations, postgres, ct) &&
            !await DbInitializer.ColumnExistsAsync(db, operations, "RootBindingJson", postgres, ct);
        var addBatchBinding = await DbInitializer.TableExistsAsync(db, batches, postgres, ct) &&
            !await DbInitializer.ColumnExistsAsync(db, batches, "RootBindingJson", postgres, ct);
        if (!hasLibraries && !hasScans && !addOperationBinding && !addBatchBinding) return;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (addIdentity)
            await db.Database.ExecuteSqlRawAsync(postgres
                ? """ALTER TABLE "x_media_libraries" ADD COLUMN "RootIdentity" character varying(32) NOT NULL DEFAULT '';"""
                : """ALTER TABLE "x_media_libraries" ADD COLUMN "RootIdentity" TEXT NOT NULL DEFAULT '';""", ct);
        if (addVersion)
            await db.Database.ExecuteSqlRawAsync(postgres
                ? """ALTER TABLE "x_media_libraries" ADD COLUMN "RootVersion" bigint NOT NULL DEFAULT 1;"""
                : """ALTER TABLE "x_media_libraries" ADD COLUMN "RootVersion" INTEGER NOT NULL DEFAULT 1;""", ct);
        if (hasLibraries && (addIdentity || adoptingLegacy))
            await db.Database.ExecuteSqlRawAsync(postgres
                ? """UPDATE "x_media_libraries" SET "RootIdentity" = md5(random()::text || clock_timestamp()::text || "Id"::text) WHERE "RootIdentity" = '';"""
                : """UPDATE "x_media_libraries" SET "RootIdentity" = lower(hex(randomblob(16))) WHERE "RootIdentity" = '';""", ct);
        if (hasLibraries)
            await db.Database.ExecuteSqlRawAsync(
                """CREATE UNIQUE INDEX IF NOT EXISTS "IX_x_media_libraries_RootIdentity" ON "x_media_libraries" ("RootIdentity");""", ct);
        if (addScanIdentity)
            await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "x_media_scan_logs" ADD COLUMN "RootIdentity" TEXT NULL;""", ct);
        if (addScanVersion)
            await db.Database.ExecuteSqlRawAsync(postgres
                ? """ALTER TABLE "x_media_scan_logs" ADD COLUMN "RootVersion" bigint NULL;"""
                : """ALTER TABLE "x_media_scan_logs" ADD COLUMN "RootVersion" INTEGER NULL;""", ct);
        if (addRootCoverage)
            await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "x_media_scan_logs" ADD COLUMN "RootCoverageJson" TEXT NULL;""", ct);
        if (addOperationBinding)
            await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "x_media_operations" ADD COLUMN "RootBindingJson" TEXT NULL;""", ct);
        if (addBatchBinding)
            await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "x_media_organize_batches" ADD COLUMN "RootBindingJson" TEXT NULL;""", ct);
        await tx.CommitAsync(ct);
    }
}
