using System.Data;
using System.Data.Common;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OpenList.Core.Configuration;
using OpenList.Core.Models;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using static OpenList.Tests.StandaloneWorkOriginFoundationTests;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class StandaloneProviderTextReaderEvidenceSchemaTests
{
    private static readonly DateTimeOffset At = new(2027, 1, 2, 0, 0, 0, TimeSpan.Zero);
    private static string H(char value) => new(value, 64);

    private static StandaloneProviderTextReaderScope Scope(long library = 9, long item = 10, long reader = 2) =>
        new(reader, H('A'), library, At, At, item, At, 4, 3, H('B'), Guid.NewGuid(), Guid.NewGuid(), 3, 2,
            H('C'), 1, 1, 1, H('D'), 1, H('E'), H('F'), 1, H('A'), H('B'), 1, 1, At);

    private static StandaloneProviderTextReaderGrantEvent Event(StandaloneProviderTextReaderScope scope, Guid epoch,
        long epochRevision = 1, string action = "allow", StandaloneProviderTextReaderGrantEvent? previous = null)
    {
        var row = new StandaloneProviderTextReaderGrantEvent { ReaderId = scope.ReaderId, LibraryId = scope.LibraryId,
            ItemId = scope.ItemId, Sequence = previous == null ? 1 : previous.Sequence + 1,
            PriorSequence = previous?.Sequence, PreviousDigest = previous?.EventDigest,
            RequestId = Guid.NewGuid(), Action = action, ActorId = action == "restore_revoke" ? 0 : 1,
            Epoch = epoch, EpochRevision = epochRevision, ScopeJson = JsonSerializer.Serialize(scope),
            ScopeDigest = StandaloneProviderTextReaderEvidenceRules.ScopeFingerprint(scope), RecordedAt = At };
        Seal(row); return row;
    }
    private static void Seal(StandaloneProviderTextReaderGrantEvent row) =>
        row.EventDigest = StandaloneProviderTextReaderEvidenceRules.EventFingerprint(row);
    private static StandaloneProviderTextReaderGrantEvent Clone(StandaloneProviderTextReaderGrantEvent row) =>
        JsonSerializer.Deserialize<StandaloneProviderTextReaderGrantEvent>(JsonSerializer.Serialize(row))!;

    [Test]
    public async Task Reader_evidence_pure_canonical_chains_epoch_and_both_models()
    {
        var scope = Scope(); var epoch = Guid.NewGuid(); var fresh = Guid.NewGuid();
        var first = Event(scope, epoch); var revoke = Event(scope, epoch, action: "revoke", previous: first);
        var renewed = Event(scope with { LibraryGrantRevision = 2 }, epoch, previous: revoke);
        var restored = Event(StandaloneProviderTextReaderEvidenceRules.ReadScope(renewed)!, fresh, 2, "restore_revoke", renewed);
        var newGrant = Event(scope with { LibraryGrantRevision = 3 }, fresh, 2, previous: restored);
        var rules = new[] { first, revoke, renewed, restored, newGrant };
        await Assert.That(StandaloneProviderTextReaderEvidenceRules.ValidChain(rules.Reverse().ToArray())).IsTrue();
        await Assert.That(StandaloneProviderTextReaderEvidenceRules.ValidChain([first, renewed])).IsFalse();
        var invalid = Clone(revoke); invalid.ScopeJson += " "; Seal(invalid);
        await Assert.That(StandaloneProviderTextReaderEvidenceRules.Valid(invalid)).IsFalse();
        invalid = Clone(revoke); invalid.PreviousDigest = H('0'); Seal(invalid);
        await Assert.That(StandaloneProviderTextReaderEvidenceRules.ValidChain([first, invalid])).IsFalse();
        invalid = Clone(revoke); invalid.RequestId = first.RequestId; Seal(invalid);
        await Assert.That(StandaloneProviderTextReaderEvidenceRules.ValidChain([first, invalid])).IsFalse();
        invalid = Clone(revoke); invalid.ActorId = 0; Seal(invalid);
        await Assert.That(StandaloneProviderTextReaderEvidenceRules.Valid(invalid)).IsFalse();
        invalid = Clone(restored); invalid.Epoch = epoch; Seal(invalid);
        await Assert.That(StandaloneProviderTextReaderEvidenceRules.ValidChain([first, revoke, renewed, invalid])).IsFalse();
        invalid = Event(scope, epoch, previous: first);
        await Assert.That(StandaloneProviderTextReaderEvidenceRules.ValidChain([first, invalid])).IsFalse();
        invalid = Clone(first); invalid.RequestId = scope.LastProviderRequestId; Seal(invalid);
        await Assert.That(StandaloneProviderTextReaderEvidenceRules.Valid(invalid)).IsFalse();
        await Assert.That(StandaloneProviderTextReaderEvidenceRules.ValidEpoch(new() { Epoch = epoch, UpdatedAt = At })).IsTrue();
        await Assert.That(StandaloneProviderTextReaderEvidenceRules.ValidEpoch(new() { Epoch = Guid.Empty, UpdatedAt = At })).IsFalse();

        await using var sqlite = new OpenListDbContext(new DbContextOptionsBuilder<OpenListDbContext>()
            .UseSqlite("Data Source=:memory:", x => x.MigrationsAssembly("OpenList.Migrations.Sqlite")).Options, new DatabaseConfig { Type = "sqlite" });
        await using var postgres = new OpenListDbContext(new DbContextOptionsBuilder<OpenListDbContext>()
            .UseNpgsql("Host=127.0.0.1;Port=65535;Database=standalone_qa_model_only;Username=standalone_qa_model_only",
                x => x.MigrationsAssembly("OpenList.Migrations.Postgres")).Options, new DatabaseConfig { Type = "postgres" });
        foreach (var model in new[] { sqlite, postgres })
        {
            await Assert.That(model.Database.GetDbConnection().State).IsEqualTo(ConnectionState.Closed);
            await Assert.That(model.Database.HasPendingModelChanges()).IsFalse();
            await Assert.That(model.Database.GetDbConnection().State).IsEqualTo(ConnectionState.Closed);
        }
    }

    [Test]
    public async Task Reader_evidence_additive_empty_downgrade_old_rows_and_backup_order()
    {
        await WithFixture(async (open, pg) =>
        {
            await using var db = open("__EFMigrationsHistory");
            var old = db.Database.GetMigrations().Single(m => m.EndsWith("_StandalonePosterEvidence", StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(old);
            var ids = await StandaloneWorkSchemaRehearsalTests.Seed(db, explicitIds: !pg);
            var before = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().OrderBy(i => i.Id)
                .Select(i => new { i.Id, i.DirectoryPath, i.Title, i.Revision }).ToListAsync();
            await db.Database.MigrateAsync();
            await Assert.That(db.Database.HasPendingModelChanges()).IsFalse();
            await Assert.That(await db.Set<StandaloneProviderTextReaderEpoch>().CountAsync()).IsEqualTo(0);
            await Assert.That(await db.Set<StandaloneProviderTextReaderGrantEvent>().CountAsync()).IsEqualTo(0);
            var ordered = BackupSchema.OrderForRestore(BackupSchema.Included(db)).ToList();
            int Pos(string name) => ordered.FindIndex(t => BackupSchema.ShortName(t.Name) == name);
            await Assert.That(Pos("media_work_ownership") < Pos("standalone_text_reader_events") &&
                Pos("standalone_text_reader_epoch") < Pos("standalone_text_reader_events")).IsTrue();
            var table = ordered[Pos("standalone_text_reader_events")];
            await Assert.That(table.UniqueIndexes.Any(k => k.SequenceEqual(new[] { "RequestId" }))).IsTrue();
            var key = db.Model.FindEntityType(typeof(StandaloneProviderTextReaderGrantEvent))!.FindPrimaryKey()!;
            await Assert.That(key.Properties.Select(p => p.Name).SequenceEqual(new[] { "ReaderId", "LibraryId", "ItemId", "Sequence" })).IsTrue();
            // The existing backup manifest intentionally lists columns in ordinal
            // name order, independently of the actual relational PK ordering.
            await Assert.That(BackupSchema.GetPrimaryKeyNames(table).SequenceEqual(new[] { "ItemId", "LibraryId", "ReaderId", "Sequence" })).IsTrue();
            await db.GetService<IMigrator>().MigrateAsync(old);
            await db.Database.MigrateAsync();
            await Assert.That(await db.Set<StandaloneProviderTextReaderEpoch>().CountAsync()).IsEqualTo(0);
            await Assert.That(await db.Set<StandaloneProviderTextReaderGrantEvent>().CountAsync()).IsEqualTo(0);
            var after = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().OrderBy(i => i.Id)
                .Select(i => new { i.Id, i.DirectoryPath, i.Title, i.Revision }).ToListAsync();
            await Assert.That(after.SequenceEqual(before) && after.Any(i => i.Id == ids.Fileless)).IsTrue();
            await Assert.That(await db.Set<MediaGraphConsumerGrant>().CountAsync()).IsEqualTo(0);
        });
    }

    private static async Task MustRejectInsert(OpenListDbContext db, StandaloneProviderTextReaderGrantEvent row)
    {
        await Assert.That(StandaloneProviderTextReaderEvidenceRules.Valid(row)).IsTrue();
        db.Add(row);
        bool refused = false;
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException e) when (e.InnerException is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 } or
            Npgsql.PostgresException { SqlState: "23503" or "23505" }) { refused = true; }
        finally { db.ChangeTracker.Clear(); }
        await Assert.That(refused).IsTrue();
    }

    [Test]
    public async Task Reader_evidence_real_gap_digest_owner_namespace_and_append_only_nonempty_down()
    {
        await WithFixture(async (open, pg) =>
        {
            await using var db = open("__EFMigrationsHistory"); await db.Database.MigrateAsync();
            var ids = await StandaloneWorkSchemaRehearsalTests.Seed(db, explicitIds: !pg);
            var work = MediaItem.NewStandaloneMetadata(ids.Library, MediaLibraryType.Movie, "Synthetic evidence only", null, null, null, At);
            db.Add(work); await db.SaveChangesAsync();
            db.Add(new MediaWorkOwnership { ItemId = work.Id, PrimaryLibraryId = ids.Library });
            var epoch = new StandaloneProviderTextReaderEpoch { Epoch = Guid.NewGuid(), UpdatedAt = At };
            db.Add(epoch); await db.SaveChangesAsync();
            var scope = Scope(ids.Library, work.Id);
            var first = Event(scope, epoch.Epoch);
            db.Add(first); await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            var gap = Event(scope, epoch.Epoch, action: "revoke", previous: first);
            gap.Sequence = 3; gap.PriorSequence = 2; Seal(gap);
            await MustRejectInsert(db, gap);
            var wrongPrior = Event(scope, epoch.Epoch, action: "revoke", previous: first);
            wrongPrior.PreviousDigest = H('0'); Seal(wrongPrior);
            await MustRejectInsert(db, wrongPrior);
            var wrongOwner = Event(Scope(ids.Library, long.MaxValue - 1), epoch.Epoch);
            await MustRejectInsert(db, wrongOwner);
            var duplicateRequest = Event(scope with { ReaderId = 3 }, epoch.Epoch);
            duplicateRequest.RequestId = first.RequestId; Seal(duplicateRequest);
            await MustRejectInsert(db, duplicateRequest);
            var second = Event(scope, epoch.Epoch, action: "revoke", previous: first);
            db.Add(second); await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            var events = await db.Set<StandaloneProviderTextReaderGrantEvent>().AsNoTracking().ToListAsync();
            await Assert.That(StandaloneProviderTextReaderEvidenceRules.ValidChain(events)).IsTrue();
            var tracked = await db.Set<StandaloneProviderTextReaderGrantEvent>().SingleAsync(e => e.Sequence == 1);
            tracked.Action = "revoke";
            bool immutable = false;
            try { await db.SaveChangesAsync(); } catch (InvalidOperationException e) when (e.Message.Contains("append-only", StringComparison.Ordinal)) { immutable = true; }
            await Assert.That(immutable).IsTrue(); db.ChangeTracker.Clear();
            db.Remove(await db.Set<StandaloneProviderTextReaderGrantEvent>().SingleAsync(e => e.Sequence == 2)); immutable = false;
            try { await db.SaveChangesAsync(); } catch (InvalidOperationException e) when (e.Message.Contains("append-only", StringComparison.Ordinal)) { immutable = true; }
            await Assert.That(immutable).IsTrue(); db.ChangeTracker.Clear();
            var current = await db.Set<StandaloneProviderTextReaderEpoch>().SingleAsync();
            current.Epoch = Guid.NewGuid(); immutable = false;
            try { await db.SaveChangesAsync(); } catch (InvalidOperationException e) when (e.Message.Contains("epoch is closed", StringComparison.Ordinal)) { immutable = true; }
            await Assert.That(immutable).IsTrue(); db.ChangeTracker.Clear();
            bool badEpoch = false;
            try { await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "x_standalone_text_reader_epoch" SET "Id"=2 WHERE "Id"=1;"""); }
            catch (DbException e) when (e is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 } or Npgsql.PostgresException { SqlState: "23514" }) { badEpoch = true; }
            await Assert.That(badEpoch).IsTrue();
            var old = db.Database.GetMigrations().Single(m => m.EndsWith("_StandalonePosterEvidence", StringComparison.Ordinal));
            bool downgrade = false;
            try { await db.GetService<IMigrator>().MigrateAsync(old); }
            catch (DbException e) when (e is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 } or Npgsql.PostgresException { MessageText: "standalone text reader evidence prevents downgrade" }) { downgrade = true; }
            await Assert.That(downgrade).IsTrue();
            await Assert.That(await db.Set<StandaloneProviderTextReaderEpoch>().CountAsync()).IsEqualTo(1);
            await Assert.That(await db.Set<StandaloneProviderTextReaderGrantEvent>().CountAsync()).IsEqualTo(2);
            await Assert.That(await db.Set<MediaGraphConsumerGrant>().AnyAsync(g => g.ItemId == work.Id)).IsFalse();
        });
    }

    [Test]
    public async Task Reader_evidence_restore_schema_only_empty_roundtrip_and_nonempty_import_closed()
    {
        await WithFixture(async (open, pg) =>
        {
            await using var db = open("__EFMigrationsHistory"); await db.Database.MigrateAsync();
            await DbInitializer.MigrateSchemaAsync(db, pg, default); // same additive columns as normal server startup
            var ids = await StandaloneWorkSchemaRehearsalTests.Seed(db, explicitIds: !pg);
            var work = MediaItem.NewStandaloneMetadata(ids.Library, MediaLibraryType.Movie, "Synthetic evidence only", null, null, null, At);
            db.Add(work); await db.SaveChangesAsync();
            db.Add(new MediaWorkOwnership { ItemId = work.Id, PrimaryLibraryId = ids.Library });
            db.Add(new User { Username = "synthetic-reader-admin", PasswordHash = "synthetic", CreatedAt = At, UpdatedAt = At });
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            var backup = new FullBackupService(db, new DatabaseConfig { Type = pg ? "postgres" : "sqlite" }, new BackupMaintenanceGate());
            using var archive = new MemoryStream(); await backup.ExportAsync(archive, null);
            var bytes = archive.ToArray();
            using (var input = new MemoryStream(bytes, false))
                await Assert.That((await backup.RestoreAsync(input, null, null)).RestoredRows).IsGreaterThan(0);
            var epoch = new StandaloneProviderTextReaderEpoch { Epoch = Guid.NewGuid(), UpdatedAt = At };
            var row = Event(Scope(ids.Library, work.Id), epoch.Epoch);
            byte[] Append<T>(byte[] source, string name, T value)
            {
                var table = BackupSchema.Included(db).Single(t => BackupSchema.ShortName(t.Name) == name).Name;
                var rows = JsonNode.Parse(FullBackupTests.ReadZipEntry(source, FullBackupTests.FindManifestEntry(source, table)))!.AsArray();
                rows.Add(JsonSerializer.SerializeToNode(value));
                return FullBackupTests.RewriteTableRows(source, table, Encoding.UTF8.GetBytes(rows.ToJsonString()), rows.Count);
            }
            var imported = Append(Append(bytes, "standalone_text_reader_epoch", epoch), "standalone_text_reader_events", row);
            int inserted = 0;
            backup.BeforeRowInsertAsync = (_, _) => { inserted++; return Task.CompletedTask; };
            try
            {
                using var input = new MemoryStream(imported, false);
                var refused = await Assert.ThrowsAsync<BackupException>(() => backup.RestoreAsync(input, null, null));
                await Assert.That(refused).IsNotNull();
                await Assert.That(refused!.StatusCode).IsEqualTo(409);
                await Assert.That(refused.Message.Contains("standalone text reader evidence import is closed", StringComparison.OrdinalIgnoreCase)).IsTrue();
                await Assert.That(inserted).IsGreaterThan(0);
            }
            finally { backup.BeforeRowInsertAsync = null; }
            await Assert.That(await db.Set<StandaloneProviderTextReaderEpoch>().CountAsync()).IsEqualTo(0);
            await Assert.That(await db.Set<StandaloneProviderTextReaderGrantEvent>().CountAsync()).IsEqualTo(0);
            db.Add(epoch); await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            inserted = 0;
            backup.BeforeRowInsertAsync = (_, _) => { inserted++; return Task.CompletedTask; };
            try
            {
                using var input = new MemoryStream(bytes, false);
                var refused = await Assert.ThrowsAsync<BackupException>(() => backup.RestoreAsync(input, null, null));
                await Assert.That(refused).IsNotNull();
                await Assert.That(refused!.StatusCode).IsEqualTo(409);
                await Assert.That(refused.Message.Contains("standalone text reader evidence restore is closed", StringComparison.OrdinalIgnoreCase)).IsTrue();
                await Assert.That(inserted).IsEqualTo(0);
            }
            finally { backup.BeforeRowInsertAsync = null; }
            // An epoch alone is also irreversible evidence even before any grant.
            var old = db.Database.GetMigrations().Single(m => m.EndsWith("_StandalonePosterEvidence", StringComparison.Ordinal));
            bool downgrade = false;
            try { await db.GetService<IMigrator>().MigrateAsync(old); }
            catch (DbException e) when (e is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 } or Npgsql.PostgresException { MessageText: "standalone text reader evidence prevents downgrade" }) { downgrade = true; }
            await Assert.That(downgrade).IsTrue();
            await Assert.That(await db.Set<StandaloneProviderTextReaderEpoch>().CountAsync()).IsEqualTo(1);
            await Assert.That(await db.Set<StandaloneProviderTextReaderGrantEvent>().CountAsync()).IsEqualTo(0);
        });
    }
}
