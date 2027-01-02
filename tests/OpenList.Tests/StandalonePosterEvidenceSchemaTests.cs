using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OpenList.Core.Configuration;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using static OpenList.Tests.StandaloneWorkOriginFoundationTests;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class StandalonePosterEvidenceSchemaTests
{
    private static readonly DateTimeOffset At = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static string H(char c) => new(c, 64);
    private static StandalonePosterEvent Intent(long library = 9, long item = 10, Guid? textOperation = null, Guid? textRequest = null) => new()
    {
        ActorId = 1, LibraryId = library, ItemId = item, OperationId = Guid.NewGuid(), RequestId = Guid.NewGuid(),
        Phase = 1, TextRevision = 2, TextHistoryRevision = 1, OwnershipRevision = 1, MembershipRevision = 1, PolicyRevision = 1,
        TextOperationId = textOperation ?? Guid.NewGuid(), TextRequestId = textRequest ?? Guid.NewGuid(),
        SourceAlias = "tmdb", ExternalId = "42", ChainDigest = H('A'), SnapshotDigest = H('B'), ScopeDigest = H('C'),
        HostDigest = H('D'), DescriptorDigest = H('E'), ApprovalDigest = H('F'), RecordedAt = At
    };
    private static StandalonePosterEvent Terminal(StandalonePosterEvent i, string status = "superseded")
    {
        var row = JsonSerializer.Deserialize<StandalonePosterEvent>(JsonSerializer.Serialize(i))!;
        row.Phase = 2; row.Status = status; row.RecordedAt = i.RecordedAt.AddSeconds(1);
        return row;
    }
    private static StandalonePosterObject Applied(StandalonePosterEvent terminal)
    {
        // Only an isolated schema fixture, not an authority or writer.
        var clean = StandalonePosterPngVerifier.Verify(StandalonePosterPngVerifierTests.SyntheticRgbPoster(), "image/png", TimeProvider.System)!;
        terminal.Status = "applied"; terminal.AssetRevision = 1; terminal.Width = clean.Width;
        terminal.Height = clean.Height; terminal.Channels = clean.Channels; terminal.ByteLength = clean.CanonicalBytes.Length;
        terminal.SourceSha256 = clean.SourceSha256; terminal.CanonicalSha256 = clean.CanonicalSha256;
        var value = JsonSerializer.Deserialize<StandalonePosterObject>(JsonSerializer.Serialize(terminal))!;
        value.Bytes = clean.CanonicalBytes;
        return value;
    }

    [Test]
    public async Task Pure_shape_binding_digests_budget_and_both_models()
    {
        var i = Intent(); var s = Terminal(i);
        await Assert.That(StandalonePosterEvidenceRules.MatchingTerminal(i, s)).IsTrue();
        s.AssetRevision = 1; await Assert.That(StandalonePosterEvidenceRules.Valid(s)).IsFalse();
        s.AssetRevision = null; s.DescriptorDigest = H('0');
        await Assert.That(StandalonePosterEvidenceRules.MatchingTerminal(i, s)).IsFalse();
        var t = Terminal(i); var o = Applied(t);
        await Assert.That(StandalonePosterEvidenceRules.MatchingTerminal(i, t)).IsTrue();
        await Assert.That(StandalonePosterEvidenceRules.MatchingObject(t, o)).IsTrue();
        o.Bytes[0] ^= 1; await Assert.That(StandalonePosterEvidenceRules.Valid(o)).IsFalse(); o.Bytes[0] ^= 1;
        o.ScopeDigest = H('0'); await Assert.That(StandalonePosterEvidenceRules.MatchingObject(t, o)).IsFalse();
        t.Width = 1024; t.Height = 1024; t.Channels = 4;
        await Assert.That(StandalonePosterEvidenceRules.Valid(t)).IsFalse();
        t.Width = 1; t.Height = 1; t.Channels = 3; t.ByteLength = StandalonePosterEvidenceRules.MaxObjectBytes + 1;
        await Assert.That(StandalonePosterEvidenceRules.Valid(t)).IsFalse();
        i.ExternalId = "https://example.invalid/not-a-descriptor";
        await Assert.That(StandalonePosterEvidenceRules.Valid(i)).IsFalse();
        await Assert.That(StandalonePosterEvidenceRules.MaxLibraryBytes).IsEqualTo(16 * 1024 * 1024);
        await Assert.That(StandalonePosterEvidenceRules.MaxGlobalBytes).IsEqualTo(64 * 1024 * 1024);
        // Compare model snapshots without opening a database connection.
        await using var sqlite = new OpenListDbContext(new DbContextOptionsBuilder<OpenListDbContext>()
            .UseSqlite("Data Source=:memory:", x => x.MigrationsAssembly("OpenList.Migrations.Sqlite")).Options,
            new DatabaseConfig { Type = "sqlite" });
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
    public async Task Additive_empty_downgrade_roundtrip_and_backup_dependency_order()
    {
        await WithFixture(async (open, pg) =>
        {
            await using var db = open("__EFMigrationsHistory");
            var old = db.Database.GetMigrations().Single(m => m.EndsWith("_StandaloneProviderTextEvidence", StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(old);
            var ids = await StandaloneWorkSchemaRehearsalTests.Seed(db, explicitIds: !pg);
            var before = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().OrderBy(i => i.Id)
                .Select(i => new { i.Id, i.DirectoryPath, i.Title, i.Revision }).ToListAsync();
            await db.Database.MigrateAsync();
            await Assert.That(db.Database.HasPendingModelChanges()).IsFalse();
            await Assert.That(await db.Set<StandalonePosterEvent>().CountAsync()).IsEqualTo(0);
            await Assert.That(await db.Set<StandalonePosterObject>().CountAsync()).IsEqualTo(0);
            var ordered = BackupSchema.OrderForRestore(BackupSchema.Included(db)).ToList();
            int Pos(string name) => ordered.FindIndex(t => BackupSchema.ShortName(t.Name) == name);
            var ev = ordered[Pos("standalone_poster_events")]; var obj = ordered[Pos("standalone_poster_objects")];
            await Assert.That(Pos("standalone_provider_text_events") < Pos("standalone_poster_events") &&
                Pos("work_metadata_revisions") < Pos("standalone_poster_events") &&
                Pos("standalone_poster_events") < Pos("standalone_poster_objects")).IsTrue();
            await Assert.That(ev.UniqueIndexes.Any(k => k.SequenceEqual(new[] { "RequestId", "Phase" }))).IsTrue();
            await Assert.That(ev.UniqueIndexes.Any(k => k.SequenceEqual(new[] { "ItemId", "TextRevision", "Kind", "Phase" }))).IsTrue();
            await Assert.That(obj.UniqueIndexes.Any(k => k.SequenceEqual(new[] { "OperationId", "Phase" }))).IsTrue();
            await Assert.That(obj.Columns.Single(c => c.Name == "Bytes").ClrType).IsEqualTo(typeof(byte[]));
            await db.GetService<IMigrator>().MigrateAsync(old);
            await db.Database.MigrateAsync();
            await Assert.That(await db.Set<StandalonePosterEvent>().CountAsync()).IsEqualTo(0);
            await Assert.That(await db.Set<StandalonePosterObject>().CountAsync()).IsEqualTo(0);
            var after = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().OrderBy(i => i.Id)
                .Select(i => new { i.Id, i.DirectoryPath, i.Title, i.Revision }).ToListAsync();
            await Assert.That(after.SequenceEqual(before) && after.Any(i => i.Id == ids.Fileless)).IsTrue();
            await MediaWorkOriginSchema.EnsureStandaloneShapeAsync(db, pg, adoptingLegacy: false, default);
        });
    }

    [Test]
    public async Task Synthetic_event_object_foreign_keys_shape_append_only_and_nonempty_downgrade()
    {
        await WithFixture(async (open, pg) =>
        {
            await using var db = open("__EFMigrationsHistory");
            await db.Database.MigrateAsync();
            var ids = await StandaloneWorkSchemaRehearsalTests.Seed(db, explicitIds: !pg);
            var work = MediaItem.NewStandaloneMetadata(ids.Library, MediaLibraryType.Movie, "Synthetic poster schema only", null, null, null, At);
            db.Add(work); await db.SaveChangesAsync();
            db.Add(new MediaWorkOwnership { ItemId = work.Id, PrimaryLibraryId = ids.Library }); await db.SaveChangesAsync();
            // Minimal parent shapes only, not fake claim of historical authority.
            var textIntent = new StandaloneProviderTextEvent { OperationId = Guid.NewGuid(), RequestId = Guid.NewGuid(), Phase = 1,
                ActorId = 1, ItemId = work.Id, LibraryId = ids.Library, ExpectedItemRevision = 1, ExpectedHistoryRevision = 0,
                SourceAlias = "tmdb", ScopeDigest = H('A'), CandidateDigest = H('B'), SelectionDigest = H('C'), RecordedAt = At };
            var textTerminal = JsonSerializer.Deserialize<StandaloneProviderTextEvent>(JsonSerializer.Serialize(textIntent))!;
            textTerminal.Phase = 2; textTerminal.Status = "applied"; textTerminal.ResultItemRevision = 2;
            textTerminal.ResultHistoryRevision = 1; textTerminal.SnapshotDigest = H('D');
            db.AddRange(textIntent, textTerminal);
            db.Add(new WorkMetadataRevision { ItemId = work.Id, LibraryId = ids.Library, Revision = 1, AuthorityRevision = 1,
                PolicyRevision = 1, Provider = "standalone_provider_text_v1", ExternalId = "synthetic-schema", MetadataJson = "{}", CreatedAt = At });
            await db.SaveChangesAsync();
            var intent = Intent(ids.Library, work.Id, textIntent.OperationId, textIntent.RequestId);
            var terminal = Terminal(intent); var value = Applied(terminal);
            db.AddRange(intent, terminal, value); await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            await Assert.That(await db.Set<StandalonePosterEvent>().CountAsync()).IsEqualTo(2);
            await Assert.That(await db.Set<StandalonePosterObject>().CountAsync()).IsEqualTo(1);
            var saved = await db.Set<StandalonePosterObject>().AsNoTracking().SingleAsync();
            await Assert.That(StandalonePosterEvidenceRules.MatchingObject(terminal, saved)).IsTrue();
            var cloned = Intent(ids.Library, work.Id, textIntent.OperationId, textIntent.RequestId);
            db.Add(cloned);
            bool duplicateRefused = false;
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateException e) when (e.InnerException is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 } or Npgsql.PostgresException { SqlState: "23505" }) { duplicateRefused = true; }
            await Assert.That(duplicateRefused).IsTrue(); db.ChangeTracker.Clear();
            var tracked = await db.Set<StandalonePosterEvent>().SingleAsync(r => r.Phase == 1);
            tracked.Status = "rejected";
            bool immutable = false;
            try { await db.SaveChangesAsync(); } catch (InvalidOperationException e) when (e.Message.Contains("append-only", StringComparison.Ordinal)) { immutable = true; }
            await Assert.That(immutable).IsTrue(); db.ChangeTracker.Clear();
            db.Remove(await db.Set<StandalonePosterObject>().SingleAsync()); immutable = false;
            try { await db.SaveChangesAsync(); } catch (InvalidOperationException e) when (e.Message.Contains("append-only", StringComparison.Ordinal)) { immutable = true; }
            await Assert.That(immutable).IsTrue(); db.ChangeTracker.Clear();
            bool badShape = false;
            try { await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "x_standalone_poster_events" SET "Status"='applied' WHERE "OperationId"={intent.OperationId} AND "Phase"=1;"""); }
            catch (DbException e) when (e is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 } or Npgsql.PostgresException { SqlState: "23514" }) { badShape = true; }
            await Assert.That(badShape).IsTrue();
            badShape = false;
            try { await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "x_standalone_poster_objects" SET "ByteLength"=2097153 WHERE "ItemId"={work.Id};"""); }
            catch (DbException e) when (e is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 } or Npgsql.PostgresException { SqlState: "23514" }) { badShape = true; }
            await Assert.That(badShape).IsTrue();
            bool orphan = false;
            try { await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "x_standalone_poster_objects" SET "OperationId"={Guid.NewGuid()} WHERE "ItemId"={work.Id};"""); }
            catch (DbException e) when (e is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 } or Npgsql.PostgresException { SqlState: "23503" }) { orphan = true; }
            await Assert.That(orphan).IsTrue();
            var old = db.Database.GetMigrations().Single(m => m.EndsWith("_StandaloneProviderTextEvidence", StringComparison.Ordinal));
            bool downgrade = false;
            try { await db.GetService<IMigrator>().MigrateAsync(old); }
            catch (DbException e) when (e is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 } or Npgsql.PostgresException { MessageText: "standalone poster evidence prevents downgrade" }) { downgrade = true; }
            await Assert.That(downgrade).IsTrue();
            await Assert.That(await db.Set<StandalonePosterEvent>().CountAsync()).IsEqualTo(2);
            await Assert.That(await db.Set<StandalonePosterObject>().CountAsync()).IsEqualTo(1);
            var unchanged = await db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == work.Id);
            await Assert.That(unchanged.Revision == 1 && unchanged.DirectoryPath == null && unchanged.PosterPath == null).IsTrue();
            await Assert.That(await db.Set<WorkMetadataAsset>().AnyAsync(a => a.ItemId == work.Id)).IsFalse();
            await Assert.That(await db.Set<MediaGraphConsumerGrant>().AnyAsync(g => g.ItemId == work.Id)).IsFalse();
        });
    }
}
