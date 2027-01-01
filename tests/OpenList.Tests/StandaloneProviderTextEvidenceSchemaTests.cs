using System.Data.Common;
using System.Data;
using OpenList.Core.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using static OpenList.Tests.StandaloneWorkOriginFoundationTests;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class StandaloneProviderTextEvidenceSchemaTests
{
    private static readonly DateTimeOffset At = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static StandaloneProviderTextEvent Intent(long library = 9, long item = 10) => new()
    {
        OperationId = Guid.NewGuid(), RequestId = Guid.NewGuid(), Phase = 1, ActorId = 1,
        LibraryId = library, ItemId = item, ExpectedItemRevision = 1, ExpectedHistoryRevision = 0, SourceAlias = "tmdb",
        ScopeDigest = new string('A', 64), CandidateDigest = new string('B', 64), SelectionDigest = new string('C', 64),
        RecordedAt = At
    };
    private static StandaloneProviderTextEvent Terminal(StandaloneProviderTextEvent i, string status = "rejected") => new()
    {
        OperationId = i.OperationId, RequestId = i.RequestId, Phase = 2, ActorId = i.ActorId, LibraryId = i.LibraryId,
        ItemId = i.ItemId, ExpectedItemRevision = i.ExpectedItemRevision, ExpectedHistoryRevision = i.ExpectedHistoryRevision,
        SourceAlias = i.SourceAlias, ScopeDigest = i.ScopeDigest, CandidateDigest = i.CandidateDigest, SelectionDigest = i.SelectionDigest,
        Status = status, RecordedAt = i.RecordedAt.AddSeconds(1)
    };

    [Test]
    public async Task Pure_event_shape_pairing_and_no_result_on_nonapplied_terminal()
    {
        var intent = Intent();
        var rejected = Terminal(intent);
        await Assert.That(StandaloneProviderTextEventRules.Valid(intent)).IsTrue();
        await Assert.That(StandaloneProviderTextEventRules.MatchingTerminal(intent, rejected)).IsTrue();
        var applied = Terminal(intent, "applied");
        await Assert.That(StandaloneProviderTextEventRules.Valid(applied)).IsFalse();
        applied.ResultItemRevision = 2;
        applied.ResultHistoryRevision = 1;
        applied.SnapshotDigest = new string('D', 64);
        await Assert.That(StandaloneProviderTextEventRules.MatchingTerminal(intent, applied)).IsTrue();
        applied.ResultItemRevision = 3;
        await Assert.That(StandaloneProviderTextEventRules.Valid(applied)).IsFalse();
        rejected.ResultItemRevision = 2;
        await Assert.That(StandaloneProviderTextEventRules.Valid(rejected)).IsFalse();
        rejected.ResultItemRevision = null;
        rejected.SelectionDigest = new string('F', 64);
        await Assert.That(StandaloneProviderTextEventRules.Valid(rejected)).IsTrue();
        await Assert.That(StandaloneProviderTextEventRules.MatchingTerminal(intent, rejected)).IsFalse();
        rejected.SelectionDigest = intent.SelectionDigest;
        rejected.RequestId = Guid.NewGuid();
        await Assert.That(StandaloneProviderTextEventRules.MatchingTerminal(intent, rejected)).IsFalse();
        rejected.RequestId = intent.RequestId;
        rejected.RecordedAt = intent.RecordedAt.AddSeconds(-1);
        await Assert.That(StandaloneProviderTextEventRules.MatchingTerminal(intent, rejected)).IsFalse();
        // Compare both actual relational models to their registered migration
        // snapshots without opening any database/network connection.
        await using var sqlite = new OpenListDbContext(new DbContextOptionsBuilder<OpenListDbContext>()
            .UseSqlite("Data Source=:memory:", o => o.MigrationsAssembly("OpenList.Migrations.Sqlite")).Options,
            new DatabaseConfig { Type = "sqlite" });
        await using var postgres = new OpenListDbContext(new DbContextOptionsBuilder<OpenListDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=65535;Database=standalone_qa_model_only;Username=standalone_qa_model_only",
                o => o.MigrationsAssembly("OpenList.Migrations.Postgres")).Options, new DatabaseConfig { Type = "postgres" });
        foreach (var model in new[] { sqlite, postgres })
        {
            await Assert.That(model.Database.GetDbConnection().State).IsEqualTo(ConnectionState.Closed);
            await Assert.That(model.Database.HasPendingModelChanges()).IsFalse();
            await Assert.That(model.Database.GetDbConnection().State).IsEqualTo(ConnectionState.Closed);
        }
        intent.ScopeDigest = new string('Z', 64);
        await Assert.That(StandaloneProviderTextEventRules.Valid(intent)).IsFalse();
    }

    [Test]
    public async Task Additive_registered_schema_empty_downgrade_and_upgrade_preserve_ordinary_rows()
    {
        await WithFixture(async (open, pg) =>
        {
            await using var db = open("__EFMigrationsHistory");
            var old = db.Database.GetMigrations().Single(m => m.EndsWith("_StandaloneWorkNoFileGuard", StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(old);
            var ids = await StandaloneWorkSchemaRehearsalTests.Seed(db, explicitIds: !pg);
            var before = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().OrderBy(i => i.Id)
                .Select(i => new { i.Id, i.DirectoryPath, i.Title, i.Revision }).ToListAsync();
            await db.Database.MigrateAsync();
            await Assert.That(db.Database.HasPendingModelChanges()).IsFalse();
            await Assert.That(await db.Set<StandaloneProviderTextEvent>().CountAsync()).IsEqualTo(0);
            var tables = BackupSchema.Included(db);
            var table = tables.Single(t => BackupSchema.ShortName(t.Name) == "standalone_provider_text_events");
            await Assert.That(table.PrimaryKey.Select(c => c.Name).Order().SequenceEqual(new[] { "OperationId", "Phase" })).IsTrue();
            await Assert.That(table.UniqueIndexes.Any(k => k.SequenceEqual(new[] { "RequestId", "Phase" }))).IsTrue();
            var ordered = BackupSchema.OrderForRestore(tables).ToList();
            await Assert.That(ordered.IndexOf(table) > ordered.FindIndex(t => BackupSchema.ShortName(t.Name) == "media_work_ownership")).IsTrue();
            await db.GetService<IMigrator>().MigrateAsync(old);
            await db.Database.MigrateAsync();
            await Assert.That(await db.Set<StandaloneProviderTextEvent>().CountAsync()).IsEqualTo(0);
            var after = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().OrderBy(i => i.Id)
                .Select(i => new { i.Id, i.DirectoryPath, i.Title, i.Revision }).ToListAsync();
            await Assert.That(after.SequenceEqual(before)).IsTrue();
            await Assert.That(after.Any(i => i.Id == ids.Fileless)).IsTrue();
            await MediaWorkOriginSchema.EnsureStandaloneShapeAsync(db, pg, adoptingLegacy: false, default);
        });
    }

    [Test]
    public async Task Synthetic_event_schema_uniqueness_tracked_append_only_and_restore_evidence()
    {
        await WithFixture(async (open, pg) =>
        {
            await using var db = open("__EFMigrationsHistory");
            await db.Database.MigrateAsync();
            var ids = await StandaloneWorkSchemaRehearsalTests.Seed(db, explicitIds: !pg);
            var work = MediaItem.NewStandaloneMetadata(ids.Library, MediaLibraryType.Movie, "Synthetic independent text", null, null, null, At);
            db.Add(work); await db.SaveChangesAsync();
            db.Add(new MediaWorkOwnership { ItemId = work.Id, PrimaryLibraryId = ids.Library }); await db.SaveChangesAsync();
            var intent = Intent(ids.Library, work.Id);
            var terminal = Terminal(intent);
            db.Add(intent); db.Add(terminal); await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var duplicate = Intent(ids.Library, work.Id); duplicate.RequestId = intent.RequestId;
            db.Add(duplicate);
            bool uniqueRejected = false;
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateException e) when (e.InnerException is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 } or Npgsql.PostgresException { SqlState: "23505" })
            { uniqueRejected = true; }
            await Assert.That(uniqueRejected).IsTrue();
            db.ChangeTracker.Clear();
            var saved = await db.Set<StandaloneProviderTextEvent>().SingleAsync(e => e.OperationId == intent.OperationId && e.Phase == 1);
            saved.Status = "rejected";
            bool trackedRejected = false;
            try { await db.SaveChangesAsync(); }
            catch (InvalidOperationException e) when (e.Message.Contains("append-only", StringComparison.Ordinal)) { trackedRejected = true; }
            await Assert.That(trackedRejected).IsTrue();
            db.ChangeTracker.Clear();
            bool sqlShapeRejected = false;
            try
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "x_standalone_provider_text_events" SET "Status"='applied' WHERE "OperationId"={intent.OperationId} AND "Phase"=2;""");
            }
            catch (DbException e) when (e is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 } or Npgsql.PostgresException { SqlState: "23514" })
            { sqlShapeRejected = true; }
            await Assert.That(sqlShapeRejected).IsTrue();
            var guard = await PrimaryMetadataRestoreGuard.CaptureAsync(db, default);
            await guard.VerifyAndDeactivateAsync(db, At, default);
            var old = db.Database.GetMigrations().Single(m => m.EndsWith("_StandaloneWorkNoFileGuard", StringComparison.Ordinal));
            bool downgradeRefused = false;
            try { await db.GetService<IMigrator>().MigrateAsync(old); }
            catch (DbException e) when (e is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 } or Npgsql.PostgresException { MessageText: "standalone provider evidence prevents downgrade" })
            { downgradeRefused = true; }
            await Assert.That(downgradeRefused).IsTrue();
            await Assert.That(await db.Set<StandaloneProviderTextEvent>().CountAsync()).IsEqualTo(2);
            // Deliberate corruption ONLY in this disposable synthetic database.
            // Existing evidence must prevent restoration that omits its terminal.
            await db.Set<StandaloneProviderTextEvent>().Where(e => e.OperationId == intent.OperationId && e.Phase == 2).ExecuteDeleteAsync();
            bool missingRefused = false;
            try { await guard.VerifyAndDeactivateAsync(db, At, default); }
            catch (BackupException e) when (e.Message.Contains("archive omits or changes", StringComparison.Ordinal)) { missingRefused = true; }
            await Assert.That(missingRefused).IsTrue();
            // No business writer was invoked, no metadata history/provider fields
            // or grants were invented by storing isolated shape fixture events.
            var unchanged = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == work.Id);
            await Assert.That(unchanged.Revision).IsEqualTo(1L);
            await Assert.That(unchanged.DirectoryPath).IsNull();
            await Assert.That(await db.Set<WorkMetadataRevision>().AnyAsync(r => r.ItemId == work.Id)).IsFalse();
            await Assert.That(await db.Set<WorkMetadataAsset>().AnyAsync(r => r.ItemId == work.Id)).IsFalse();
            await Assert.That(await db.Set<MediaGraphConsumerGrant>().AnyAsync(r => r.ItemId == work.Id)).IsFalse();
        });
    }
}