using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Endpoints;
using OpenList.Media.Services;

namespace OpenList.Tests;

public sealed partial class StandaloneProviderContinuationAtomicApplyTests
{
    private static async Task<byte[]> RestoreArchive(FullBackupService backup)
    {
        using var stream = new MemoryStream();
        await backup.ExportAsync(stream, null); return stream.ToArray();
    }

    private static string RestoreTable(OpenListDbContext db, string name) =>
        BackupSchema.Included(db).Single(t => BackupSchema.ShortName(t.Name) == name).Name;

    private static byte[] ModifyArchive(byte[] archive, string table, Action<JsonArray> change)
    {
        var rows = JsonNode.Parse(FullBackupTests.ReadZipEntry(archive, FullBackupTests.FindManifestEntry(archive, table)))!.AsArray();
        change(rows);
        return FullBackupTests.RewriteTableRows(archive, table, Encoding.UTF8.GetBytes(rows.ToJsonString(
            new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })), rows.Count);
    }

    private static async Task RejectRestore(FullBackupService backup, BackupMaintenanceGate gate, byte[] bytes)
    {
        var inserts = 0;
        var before = gate.RestoreGeneration;
        backup.BeforeRowInsertAsync = (_, _) => { inserts++; return Task.CompletedTask; };
        try
        {
            using var input = new MemoryStream(bytes, false);
            var refusal = await Assert.ThrowsAsync<BackupException>(() => backup.RestoreAsync(input, null, null));
            await Assert.That(refusal).IsNotNull();
            await Assert.That(refusal!.StatusCode).IsEqualTo(409);
            await Assert.That(inserts).IsGreaterThan(0); // real post-insert rollback, not only archive parsing
        }
        finally { backup.BeforeRowInsertAsync = null; }
        await Assert.That(gate.RestoreGeneration).IsNotEqualTo(before);
    }

    [Test]
    public async Task Continuation_restore_completed_good_old_bad_receipt_and_bad_event_rollback()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory();
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var db = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token); var mount = services.GetRequiredService<MountService>();
        var gate = services.GetRequiredService<BackupMaintenanceGate>(); var clock = services.GetRequiredService<TimeProvider>();
        var host = Host(); await ApplyFirst(db, http, mount, gate, host, clock, ids.Library, ids.Item);
        await Manual(db, http, mount, gate, clock, ids.Library, ids.Item,
            new(3, "Human corrected", null, null, "Human override", ["overview"]));
        var backup = new FullBackupService(db, services.GetRequiredService<OpenList.Core.Configuration.DatabaseConfig>(), gate, clock);
        var before = await RestoreArchive(backup);
        var request = new StandaloneProviderTextRequest(ids.Library, ids.Item, 4, 1, "tmdb");
        using var confirmation = new StandaloneProviderContinuationConfirmation(ConfirmEnabled, http, db, mount, gate, () => host, clock);
        var fake = new SecondDetail(); var proof = await Issue(confirmation, request, ["year"], fake);
        var frozen = await FrozenPrefix(db, ids.Item, 3, proof.Binding.RequestId);
        var writer = new StandaloneProviderContinuationAtomicApply(ApplyEnabled, ConfirmEnabled, http, db, mount, gate, () => host, clock);
        await Assert.That(await writer.ApplyAsync(proof)).IsNotNull();
        await AssertApplied(db, proof, frozen);
        var good = await RestoreArchive(backup);
        var generation = gate.RestoreGeneration;
        using (var input = new MemoryStream(good, false))
            await Assert.That((await backup.RestoreAsync(input, null, null)).RestoredRows).IsGreaterThan(0);
        await Assert.That(gate.RestoreGeneration).IsNotEqualTo(generation);
        await AssertApplied(db, proof, frozen);
        var receiptTable = RestoreTable(db, "resource_graph_receipts");
        var eventTable = RestoreTable(db, "standalone_provider_text_events");
        var badReceipt = ModifyArchive(good, receiptTable, rows =>
        {
            var row = rows.Select(n => n!.AsObject()).Single(r => Guid.Parse(r["RequestId"]!.GetValue<string>()) == proof.Binding.RequestId);
            row["Fingerprint"] = new string('C', 64);
        });
        var badEvent = ModifyArchive(good, eventTable, rows =>
        {
            foreach (var row in rows.Select(n => n!.AsObject()).Where(r => Guid.Parse(r["RequestId"]!.GetValue<string>()) == proof.Binding.RequestId))
                row["ScopeDigest"] = new string('D', 64);
        });
        var badGrant = ModifyArchive(good, RestoreTable(db, "media_graph_consumer_grants"), rows =>
        {
            // No real grant is granted: archive-only disabled relation shape.
            var row = new MediaGraphConsumerGrant { UserId = 1, LibraryId = ids.Library, ItemId = ids.Item,
                UnitId = Guid.Empty, FileId = 0, Allowed = false, Revision = 1, ChangedBy = 1,
                ChangedAt = DateTimeOffset.UtcNow };
            rows.Add(JsonSerializer.SerializeToNode(row));
        });
        var terminal = await db.Set<StandaloneProviderTextEvent>().AsNoTracking().SingleAsync(e =>
            e.ItemId == ids.Item && e.RequestId == proof.Binding.RequestId && e.Phase == 2);
        var owner = await db.Set<MediaWorkOwnership>().AsNoTracking().SingleAsync(e => e.ItemId == ids.Item);
        var member = await db.Set<MediaLibraryItemLink>().AsNoTracking().SingleAsync(e => e.ItemId == ids.Item);
        var digest = new string('A', 64);
        var badPoster = ModifyArchive(good, RestoreTable(db, "standalone_poster_events"), rows =>
        {
            var eventRow = new StandalonePosterEvent { OperationId = Guid.NewGuid(), RequestId = Guid.NewGuid(), ActorId = 1,
                LibraryId = ids.Library, ItemId = ids.Item, TextRevision = 5, TextHistoryRevision = 4,
                OwnershipRevision = owner.Revision, MembershipRevision = member.Revision, PolicyRevision = 1,
                SourceAlias = "tmdb", ExternalId = "43", TextOperationId = terminal.OperationId, TextRequestId = terminal.RequestId,
                ChainDigest = digest, SnapshotDigest = terminal.SnapshotDigest!, ScopeDigest = digest, HostDigest = digest,
                DescriptorDigest = digest, ApprovalDigest = digest, Phase = 1, RecordedAt = terminal.RecordedAt };
            rows.Add(JsonSerializer.SerializeToNode(eventRow));
        });
        foreach (var invalid in new[] { before, badReceipt, badEvent, badGrant, badPoster })
        {
            await RejectRestore(backup, gate, invalid);
            await AssertApplied(db, proof, frozen);
        }
        await Assert.That(await writer.ApplyAsync(proof)).IsNull();
        await Assert.That(fake.Calls).IsEqualTo(1);
    }

    [Test]
    public async Task Continuation_restore_known_pending_exact_foreign_old_and_changed_rejected()
    {
        using var database = await StandaloneApiTestDatabase.BeforeHostAsync();
        await using var factory = Factory();
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); await database.VerifyHostAsync(factory, admin);
        var ids = await Seed(factory, admin);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider; var db = services.GetRequiredService<OpenListDbContext>();
        var http = Context(services, admin, ids.Token); var mount = services.GetRequiredService<MountService>();
        var gate = services.GetRequiredService<BackupMaintenanceGate>(); var clock = services.GetRequiredService<TimeProvider>();
        var host = Host(); await ApplyFirst(db, http, mount, gate, host, clock, ids.Library, ids.Item);
        await Manual(db, http, mount, gate, clock, ids.Library, ids.Item,
            new(3, "Human corrected", null, null, "Human override", ["overview"]));
        var backup = new FullBackupService(db, services.GetRequiredService<OpenList.Core.Configuration.DatabaseConfig>(), gate, clock);
        var before = await RestoreArchive(backup);
        var eventTable = RestoreTable(db, "standalone_provider_text_events");
        // A shape-valid foreign pending is constructed ONLY within an archive,
        // not by mutating or deleting any actual append-only event.
        var foreign = ModifyArchive(before, eventTable, rows =>
        {
            var prior = rows.Select(n => n!.AsObject()).Single(r => r["Phase"]!.GetValue<int>() == 1);
            var row = prior.DeepClone().AsObject();
            row["OperationId"] = Guid.NewGuid().ToString();
            row["RequestId"] = Guid.NewGuid().ToString();
            row["ExpectedItemRevision"] = 4;
            row["ExpectedHistoryRevision"] = 3;
            var item = db.MediaItems.IgnoreQueryFilters().AsNoTracking().Single(i => i.Id == ids.Item);
            row["RecordedAt"] = item.UpdatedAt.ToString("O");
            rows.Add(row);
        });
        await RejectRestore(backup, gate, foreign);
        await Assert.That(await db.Set<StandaloneProviderTextEvent>().CountAsync(e => e.ItemId == ids.Item)).IsEqualTo(2);
        // Restore advances the global epoch; obtain a real current token in
        // the same isolated host before authorizing the actual pending row.
        admin.DefaultRequestHeaders.Remove("Authorization");
        var login = await Api(admin, "auth/login", new { username = "admin", password = "admin" });
        var token = login.GetProperty("token").GetString()!;
        admin.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", token);
        http = Context(services, admin, token);
        var request = new StandaloneProviderTextRequest(ids.Library, ids.Item, 4, 1, "tmdb");
        using var confirmation = new StandaloneProviderContinuationConfirmation(ConfirmEnabled, http, db, mount, gate, () => host, clock);
        var fake = new SecondDetail(); var proof = await Issue(confirmation, request, ["year"], fake);
        var frozen = await FrozenPrefix(db, ids.Item, 3, proof.Binding.RequestId);
        var good = await RestoreArchive(backup);
        var generation = gate.RestoreGeneration;
        using (var input = new MemoryStream(good, false))
            await Assert.That((await backup.RestoreAsync(input, null, null)).RestoredRows).IsGreaterThan(0);
        await Assert.That(gate.RestoreGeneration).IsNotEqualTo(generation);
        await AssertPending(db, proof, frozen); // exactly three events; no superseded terminal
        var changed = ModifyArchive(good, eventTable, rows =>
        {
            var row = rows.Select(n => n!.AsObject()).Single(r => Guid.Parse(r["RequestId"]!.GetValue<string>()) == proof.Binding.RequestId);
            row["ScopeDigest"] = new string('B', 64);
        });
        var inventedTerminal = ModifyArchive(good, eventTable, rows =>
        {
            var row = rows.Select(n => n!.AsObject()).Single(r => Guid.Parse(r["RequestId"]!.GetValue<string>()) == proof.Binding.RequestId);
            var terminal = row.DeepClone().AsObject();
            terminal["Phase"] = 2;
            terminal["Status"] = "superseded";
            rows.Add(terminal);
        });
        foreach (var invalid in new[] { before, foreign, changed, inventedTerminal })
        {
            await RejectRestore(backup, gate, invalid);
            await AssertPending(db, proof, frozen);
        }
        var writer = new StandaloneProviderContinuationAtomicApply(ApplyEnabled, ConfirmEnabled, http, db, mount, gate, () => host, clock);
        await Assert.That(await writer.ApplyAsync(proof)).IsNull();
        await AssertPending(db, proof, frozen);
        admin.DefaultRequestHeaders.Remove("Authorization");
        var freshLogin = await Api(admin, "auth/login", new { username = "admin", password = "admin" });
        var freshHttp = Context(services, admin, freshLogin.GetProperty("token").GetString()!);
        using var planner = new StandaloneProviderContinuationPlanner(new(true, 1), freshHttp, db, mount, gate, () => host, clock);
        await Assert.That(await planner.PlanFromSyntheticRowsAsync(request, [Candidate])).IsNull();
        await Assert.That(fake.Calls).IsEqualTo(1);
    }
}
