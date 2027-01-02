using System.Data.Common;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Configuration;
using OpenList.Infrastructure.Backup;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Endpoints;

namespace OpenList.Tests;

public sealed partial class StandaloneProviderContinuationAtomicApplyTests
{
    private static FullBackupService ReaderBackup(ReaderWriterFixture f) =>
        new(f.Db, f.Services.GetRequiredService<DatabaseConfig>(), f.Gate, f.Clock);
    private static async Task<StandaloneProviderTextReaderEpoch> ReaderEpoch(ReaderWriterFixture f) =>
        await f.Db.Set<StandaloneProviderTextReaderEpoch>().AsNoTracking().SingleAsync();
    private static async Task<List<StandaloneProviderTextReaderGrantEvent>> AllReaderEvents(ReaderWriterFixture f) =>
        await f.Db.Set<StandaloneProviderTextReaderGrantEvent>().AsNoTracking().OrderBy(r=>r.ReaderId)
            .ThenBy(r=>r.LibraryId).ThenBy(r=>r.ItemId).ThenBy(r=>r.Sequence).ToListAsync();
    private static string ReaderFrozen<T>(T value) => JsonSerializer.Serialize(value);
    private static async Task RestoreReader(FullBackupService backup, byte[] bytes)
    {
        using var input = new MemoryStream(bytes, false);
        var result = await backup.RestoreAsync(input, null, null);
        await Assert.That(result.RestoredRows).IsGreaterThan(0);
        await Assert.That(result.Warnings.Any(w => w.Contains("Standalone text reader grants are disabled"))).IsTrue();
    }
    private static async Task<StandaloneProviderTextReaderGrantResult> ReaderAction(ReaderWriterFixture f,
        StandaloneProviderTextReaderTarget target, string action, long expected)
    {
        using var writer = f.Writer();
        var review = await writer.PreviewAsync(target, action, expected);
        await Assert.That(review).IsNotNull();
        var result = await writer.ConfirmAsync(Command(review!));
        await Assert.That(result).IsNotNull();
        return result!;
    }
    private static async Task AssertReaderFrozen(ReaderWriterFixture f, string epoch, string rows)
    {
        await Assert.That(ReaderFrozen(await ReaderEpoch(f))).IsEqualTo(epoch);
        await Assert.That(ReaderFrozen(await AllReaderEvents(f))).IsEqualTo(rows);
    }
    private static void AssertArchiveReaderOrder(ReaderWriterFixture f, byte[] archive,
        IReadOnlyList<StandaloneProviderTextReaderGrantEvent> expected)
    {
        var table = RestoreTable(f.Db, "standalone_text_reader_events");
        var json = FullBackupTests.ReadZipEntry(archive, FullBackupTests.FindManifestEntry(archive, table));
        using var parsed = JsonDocument.Parse(json);
        var actual = parsed.RootElement.EnumerateArray().Select(r => (Reader:r.GetProperty("ReaderId").GetInt64(),
            Library:r.GetProperty("LibraryId").GetInt64(), Item:r.GetProperty("ItemId").GetInt64(),
            Sequence:r.GetProperty("Sequence").GetInt64(), Digest:r.GetProperty("EventDigest").GetString(),
            Scope:r.GetProperty("ScopeJson").GetString())).ToArray();
        if (!actual.SequenceEqual(expected.Select(r => (r.ReaderId,r.LibraryId,r.ItemId,r.Sequence,
                (string?)r.EventDigest,(string?)r.ScopeJson))))
            throw new InvalidOperationException("Exact exported composite key/row order is wrong.");
    }
    private static async Task FreshReaderLogins(ReaderWriterFixture f)
    {
        f.Admin.DefaultRequestHeaders.Remove("Authorization");
        var admin = await Api(f.Admin, "auth/login", new { username = "admin", password = "admin" });
        var token = admin.GetProperty("token").GetString()!;
        f.Admin.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", token);
        f.Ids = (token, f.Ids.Library, f.Ids.Item);
        f.Reader.DefaultRequestHeaders.Remove("Authorization");
        f.Who = await ReaderLogin(f.Factory, f.Reader, f.Db, "provider-reader-writer");
    }
    private static async Task RegrantCurrentLibrary(ReaderWriterFixture f)
    {
        var grant = await f.Db.Set<MediaGraphConsumerGrant>().AsNoTracking().SingleAsync(g =>
            g.UserId == f.Who.Id && g.LibraryId == f.Ids.Library && g.ItemId == 0 && g.UnitId == Guid.Empty && g.FileId == 0);
        await Assert.That(grant.Allowed).IsFalse();
        await LibraryReaderGrant(f.Admin, f.Who.Id, f.Ids.Library, true, grant.Revision);
    }

    [Test]
    public async Task Provider_reader_restore_real_two_chains_ordered_rotate_and_explicit_regrant()
    {
        await using var f = await ReaderWriterFixture.Open();
        using var other = f.Factory.CreateClient();
        var second = await ReaderLogin(f.Factory, other, f.Db, "provider-reader-restore-other");
        var otherTarget = new StandaloneProviderTextReaderTarget(second.Id, f.Ids.Library, f.Ids.Item);
        await LibraryReaderGrant(f.Admin, f.Who.Id, f.Ids.Library);
        await LibraryReaderGrant(f.Admin, second.Id, f.Ids.Library);
        // Intentionally write chain rows interleaved; export must group by
        // actual EF composite key and sort sequence ascending.
        await ReaderAction(f, otherTarget, "allow", 0);
        await Allow(f);
        await ReaderAction(f, f.Target, "revoke", 1);
        await ReaderAction(f, otherTarget, "revoke", 1);
        await Allow(f, 2);
        var before = await AllReaderEvents(f); var epoch = await ReaderEpoch(f);
        var live = f.Gate.RestoreGeneration;
        var reader = await f.Capture().ReadIsolatedAsync(f.Ids.Library, f.Ids.Item);
        await Assert.That(reader).IsNotNull();
        var otherReader = new StandaloneProviderTextReaderCapture(TextReaderEnabled,
            ReaderHttp(f.Services, other, second.Token, second.Id), f.Db, f.Mount, f.Gate);
        await Assert.That(await otherReader.ReadIsolatedAsync(f.Ids.Library, f.Ids.Item)).IsNull();
        var backup = ReaderBackup(f); var good = await RestoreArchive(backup);
        AssertArchiveReaderOrder(f, good, before);
        await RestoreReader(backup, good);
        var actual = await AllReaderEvents(f); var next = await ReaderEpoch(f);
        await Assert.That(next.Epoch).IsNotEqualTo(epoch.Epoch);
        await Assert.That(next.Revision).IsEqualTo(epoch.Revision+1);
        await Assert.That(f.Gate.RestoreGeneration).IsNotEqualTo(live);
        await Assert.That(actual.Count).IsEqualTo(6);
        var revoked = actual.Single(r=>r.Action=="restore_revoke");
        var last = before.Last(r=>r.ReaderId==f.Who.Id);
        await Assert.That(revoked.ReaderId).IsEqualTo(f.Who.Id);
        await Assert.That(revoked.ActorId).IsEqualTo(0);
        await Assert.That(revoked.PriorSequence).IsEqualTo(last.Sequence);
        await Assert.That(revoked.PreviousDigest).IsEqualTo(last.EventDigest);
        await Assert.That(revoked.ScopeJson).IsEqualTo(last.ScopeJson);
        await Assert.That(revoked.ScopeDigest).IsEqualTo(last.ScopeDigest);
        await Assert.That(revoked.Epoch).IsEqualTo(next.Epoch);
        await Assert.That(ReaderFrozen(actual.Where(r=>r.Action!="restore_revoke").ToList())).IsEqualTo(ReaderFrozen(before));
        foreach(var chain in actual.GroupBy(r=>r.ReaderId))
            await Assert.That(StandaloneProviderTextReaderEvidenceRules.ValidChain(chain.ToArray())).IsTrue();
        AssertArchiveReaderOrder(f, await RestoreArchive(backup), actual);
        await FreshReaderLogins(f);
        await Assert.That(await f.Capture().ReadIsolatedAsync(f.Ids.Library, f.Ids.Item)).IsNull();
        // Existing graph ACL restore also disables the parent library grant;
        // renewing that alone cannot revive the text grant.
        await RegrantCurrentLibrary(f);
        await Assert.That(await f.Capture().ReadIsolatedAsync(f.Ids.Library, f.Ids.Item)).IsNull();
        await Allow(f, 4);
        var renewed = await f.Capture().ReadIsolatedAsync(f.Ids.Library, f.Ids.Item);
        await Assert.That(renewed).IsNotNull();
        await Assert.That(renewed!.Proof.DurableEpoch).IsEqualTo(next.Epoch);
        await Assert.That(renewed.Proof.GrantSequence).IsEqualTo(5);
        await Assert.That(await f.Db.Set<StandaloneProviderTextReaderGrantEvent>().CountAsync()).IsEqualTo(7);
        await Assert.That(await f.Db.Set<StandalonePosterObject>().AnyAsync()).IsFalse();
        await Assert.That(await f.Db.Set<MediaGraphConsumerGrant>().AnyAsync(g=>g.ItemId==f.Ids.Item)).IsFalse();
    }

    [Test]
    public async Task Provider_reader_restore_real_fully_revoked_chain_rotates_without_extra_event()
    {
        await using var f = await ReaderWriterFixture.Open();
        await LibraryReaderGrant(f.Admin, f.Who.Id, f.Ids.Library);
        await Allow(f); await ReaderAction(f, f.Target, "revoke", 1);
        var backup = ReaderBackup(f); var before = await AllReaderEvents(f); var epoch = await ReaderEpoch(f);
        var good = await RestoreArchive(backup);
        await RestoreReader(backup, good);
        var second = await ReaderEpoch(f);
        await Assert.That(second.Epoch).IsNotEqualTo(epoch.Epoch);
        await Assert.That(second.Revision).IsEqualTo(epoch.Revision+1);
        await Assert.That(ReaderFrozen(await AllReaderEvents(f))).IsEqualTo(ReaderFrozen(before));
        var newer = await RestoreArchive(backup); await RestoreReader(backup, newer);
        var third = await ReaderEpoch(f);
        await Assert.That(third.Epoch).IsNotEqualTo(second.Epoch);
        await Assert.That(third.Revision).IsEqualTo(second.Revision+1);
        await Assert.That(ReaderFrozen(await AllReaderEvents(f))).IsEqualTo(ReaderFrozen(before));
        await FreshReaderLogins(f);
        await Assert.That(await f.Capture().ReadIsolatedAsync(f.Ids.Library, f.Ids.Item)).IsNull();
    }

    private static byte[] MissingReaderTable(byte[] original, string table)
    {
        using var input = new ZipArchive(new MemoryStream(original, false), ZipArchiveMode.Read);
        var manifest = JsonSerializer.Deserialize<BackupManifest>(input.GetEntry(FullBackupFormat.ManifestEntry)!.Open(), BackupJson.Options)!;
        var item = manifest.Tables.Single(t=>t.Name==table); manifest.Tables.Remove(item);
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
        {
            foreach (var entry in input.Entries)
            {
                if (entry.FullName == item.Entry) continue;
                using var stream = zip.CreateEntry(entry.FullName).Open();
                if (entry.FullName == FullBackupFormat.ManifestEntry)
                    stream.Write(JsonSerializer.SerializeToUtf8Bytes(manifest, BackupJson.Options));
                else { using var source=entry.Open(); source.CopyTo(stream); }
            }
        }
        return output.ToArray();
    }
    private static async Task ReaderRejectArchive(ReaderWriterFixture f, FullBackupService backup, byte[] archive,
        string epoch, string rows, bool expectPreviewFailure=false)
    {
        var live = f.Gate.RestoreGeneration;
        using (var proof = new MemoryStream(archive, false))
        {
            var preview = await backup.PreviewAsync(proof, null);
            await Assert.That(preview.CanRestore).IsEqualTo(!expectPreviewFailure);
        }
        using var input = new MemoryStream(archive, false);
        var error = await Assert.ThrowsAsync<BackupException>(()=>backup.RestoreAsync(input,null,null));
        await Assert.That(error).IsNotNull();
        if (!expectPreviewFailure) await Assert.That(error!.StatusCode).IsEqualTo(409);
        await Assert.That(f.Gate.RestoreGeneration).IsNotEqualTo(live);
        await Assert.That(f.Gate.IsRestoring).IsFalse();
        await AssertReaderFrozen(f, epoch, rows);
    }
    [Test]
    public async Task Provider_reader_restore_real_old_removed_added_rehashed_and_unsorted_archive_denied()
    {
        await using var f = await ReaderWriterFixture.Open();
        await LibraryReaderGrant(f.Admin, f.Who.Id, f.Ids.Library);
        await Allow(f);
        var backup=ReaderBackup(f); var preRevoke=await RestoreArchive(backup);
        await ReaderAction(f,f.Target,"revoke",1);
        var exact=await RestoreArchive(backup);
        var rows=await AllReaderEvents(f); var original=ReaderFrozen(rows);
        var epoch=ReaderFrozen(await ReaderEpoch(f));
        var table=RestoreTable(f.Db,"standalone_text_reader_events");
        await ReaderRejectArchive(f,backup,preRevoke,epoch,original);
        await ReaderRejectArchive(f,backup,ModifyArchive(exact,table,a=>a.RemoveAt(a.Count-1)),epoch,original);
        var changed=JsonSerializer.Deserialize<StandaloneProviderTextReaderGrantEvent>(ReaderFrozen(rows[^1]))!;
        changed.RequestId=Guid.NewGuid(); changed.EventDigest=StandaloneProviderTextReaderEvidenceRules.EventFingerprint(changed);
        await Assert.That(StandaloneProviderTextReaderEvidenceRules.Valid(changed)).IsTrue();
        await ReaderRejectArchive(f,backup,ModifyArchive(exact,table,a=>a[a.Count-1]=JsonSerializer.SerializeToNode(changed)),epoch,original);
        var appended=JsonSerializer.Deserialize<StandaloneProviderTextReaderGrantEvent>(ReaderFrozen(rows[0]))!;
        appended.Sequence=3; appended.PriorSequence=2; appended.PreviousDigest=rows[^1].EventDigest;
        appended.RequestId=Guid.NewGuid(); appended.RecordedAt=rows[^1].RecordedAt;
        appended.EventDigest=StandaloneProviderTextReaderEvidenceRules.EventFingerprint(appended);
        await Assert.That(StandaloneProviderTextReaderEvidenceRules.ValidChain(rows.Append(appended).ToArray())).IsTrue();
        await ReaderRejectArchive(f,backup,ModifyArchive(exact,table,a=>a.Add(JsonSerializer.SerializeToNode(appended))),epoch,original);
        var unsorted=ModifyArchive(exact,table,a=>{ var first=a[0]!.DeepClone(); a.RemoveAt(0); a.Add(first); });
        await ReaderRejectArchive(f,backup,unsorted,epoch,original,true);
        var missing=MissingReaderTable(exact,table);
        using(var input=new MemoryStream(missing,false))
            await Assert.That((await backup.PreviewAsync(input,null)).Checks.Any(x=>x.Code=="missing_table")).IsTrue();
        await ReaderRejectArchive(f,backup,missing,epoch,original,true);
        await RestoreReader(backup,exact);
        var rotated=ReaderFrozen(await ReaderEpoch(f));
        await ReaderRejectArchive(f,backup,exact,rotated,original);
    }

    [Test]
    public async Task Provider_reader_restore_real_foreign_sqlite_store_and_nonempty_import_denied()
    {
        await using var source=await ReaderWriterFixture.Open();
        await LibraryReaderGrant(source.Admin,source.Who.Id,source.Ids.Library);
        await Allow(source);
        var archive=await RestoreArchive(ReaderBackup(source));
        if (source.Db.Database.IsSqlite())
        {
            await using var target=await ReaderWriterFixture.Open();
            await Assert.That(StandaloneProviderContinuationIntentJournal.SameStore(source.Db,target.Db)).IsFalse();
            await AssertNoNewReaderEvidence(target);
            using var input=new MemoryStream(archive,false);
            var rejected=await Assert.ThrowsAsync<BackupException>(()=>ReaderBackup(target).RestoreAsync(input,null,null));
            await Assert.That(rejected).IsNotNull();
            await Assert.That(rejected!.StatusCode).IsEqualTo(409);
            await AssertNoNewReaderEvidence(target);
        }
        else
        {
            // Portable PG harness deliberately grants only the one existing
            // database, not CREATE DATABASE. Exercise the real nonidentical
            // epoch rejection on that actual PG store; do NOT claim a second store.
            var old=await ReaderEpoch(source);
            var backup=ReaderBackup(source);
            await RestoreReader(backup,archive);
            var current=ReaderFrozen(await ReaderEpoch(source)); var rows=ReaderFrozen(await AllReaderEvents(source));
            await Assert.That((await ReaderEpoch(source)).Epoch).IsNotEqualTo(old.Epoch);
            await ReaderRejectArchive(source,backup,archive,current,rows);
        }
    }

    [Test]
    public async Task Provider_reader_restore_real_cross_namespace_collision_rolls_back()
    {
        await using var f=await ReaderWriterFixture.Open();
        await LibraryReaderGrant(f.Admin,f.Who.Id,f.Ids.Library);
        await Allow(f);
        var backup=ReaderBackup(f); var archive=await RestoreArchive(backup);
        var actual=await AllReaderEvents(f); var epoch=ReaderFrozen(await ReaderEpoch(f)); var rows=ReaderFrozen(actual);
        var colliding=new ResourceGraphReceipt { RequestId=actual[0].RequestId, ActorId=1,
            Fingerprint=new string('A',64), ResultJson="{}", RecordedAt=ReaderTime(f.Clock) };
        var forged=ModifyArchive(archive,RestoreTable(f.Db,"resource_graph_receipts"),a=>a.Add(JsonSerializer.SerializeToNode(colliding)));
        await ReaderRejectArchive(f,backup,forged,epoch,rows);
        await Assert.That(await f.Db.Set<ResourceGraphReceipt>().AnyAsync(r=>r.RequestId==colliding.RequestId)).IsFalse();
        // Keep a different receipt request ID but collide through Binding.PreviewId; exact
        // parser must identify the foreign namespace rather than raw substring equality.
        colliding.RequestId=Guid.NewGuid();
        colliding.ResultJson=JsonSerializer.Serialize(new { Binding=new { PreviewId=actual[0].RequestId } });
        var hidden=ModifyArchive(archive,RestoreTable(f.Db,"resource_graph_receipts"),a=>a.Add(JsonSerializer.SerializeToNode(colliding)));
        await ReaderRejectArchive(f,backup,hidden,epoch,rows);
        await Assert.That(await f.Db.Set<ResourceGraphReceipt>().AnyAsync(r=>r.RequestId==colliding.RequestId)).IsFalse();
    }

    [Test]
    public async Task Provider_reader_restore_real_busy_and_cancel_before_commit_do_not_rotate()
    {
        await using var f=await ReaderWriterFixture.Open();
        await LibraryReaderGrant(f.Admin,f.Who.Id,f.Ids.Library); await Allow(f);
        var backup=ReaderBackup(f); var archive=await RestoreArchive(backup);
        var epoch=ReaderFrozen(await ReaderEpoch(f)); var rows=ReaderFrozen(await AllReaderEvents(f));
        var initial=f.Gate.RestoreGeneration;
        using(f.Gate.EnterBackgroundOperation())
        using(var busy=new MemoryStream(archive,false))
        {
            var refusal=await Assert.ThrowsAsync<BackupException>(()=>backup.RestoreAsync(busy,null,null));
            await Assert.That(refusal!.StatusCode).IsEqualTo(409);
            await Assert.That(f.Gate.RestoreGeneration).IsEqualTo(initial);
        }
        await AssertReaderFrozen(f,epoch,rows);
        using var writer=f.Writer();
        var review=await writer.PreviewAsync(f.Target,"revoke",1);
        await Assert.That(review).IsNotNull();
        using var cancellation=new CancellationTokenSource();
        var seen=false;
        backup.BeforeRowInsertAsync=(table,_)=>{
            if(BackupSchema.ShortName(table)=="standalone_text_reader_events"){seen=true; cancellation.Cancel();}
            return Task.CompletedTask;
        };
        try
        {
            using var input=new MemoryStream(archive,false);
            await Assert.ThrowsAsync<OperationCanceledException>(()=>backup.RestoreAsync(input,null,null,cancellation.Token));
        }
        finally{backup.BeforeRowInsertAsync=null;}
        await Assert.That(seen).IsTrue();
        await Assert.That(f.Gate.RestoreGeneration).IsNotEqualTo(initial);
        await Assert.That(f.Gate.IsRestoring).IsFalse();
        await AssertReaderFrozen(f,epoch,rows);
        await Assert.That(await writer.ConfirmAsync(Command(review!))).IsNull();
        await Assert.That(await f.Capture().ReadIsolatedAsync(f.Ids.Library,f.Ids.Item)).IsNotNull();
    }

    private sealed class RestoreReaderFault(bool unknown) : DbTransactionInterceptor
    {
        internal bool Armed, ObservedPre, ObservedCommit;
        internal Guid OldEpoch; internal long OldRevision;
        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken=default)
        {
            if(Armed)
            {
                var db=(OpenListDbContext)eventData.Context!;
                var table=BackupSchema.Included(db).Single(t=>BackupSchema.ShortName(t.Name)=="standalone_text_reader_epoch");
                var events=BackupSchema.Included(db).Single(t=>BackupSchema.ShortName(t.Name)=="standalone_text_reader_events");
                await using var cmd=transaction.Connection!.CreateCommand();
                cmd.Transaction=transaction;
                cmd.CommandText=$"SELECT COUNT(*) FROM {events.QualifiedName} e JOIN {table.QualifiedName} a ON a.{BackupTable.Quote("Epoch")} = e.{BackupTable.Quote("Epoch")} AND a.{BackupTable.Quote("Revision")} = e.{BackupTable.Quote("EpochRevision")} WHERE e.{BackupTable.Quote("Action")} = @action AND a.{BackupTable.Quote("Revision")} = @revision AND a.{BackupTable.Quote("Epoch")} <> @old";
                BackupSchema.AddParameter(cmd,"@action","restore_revoke",events.Columns.Single(c=>c.Name=="Action"));
                BackupSchema.AddParameter(cmd,"@revision",OldRevision+1,table.Columns.Single(c=>c.Name=="Revision"));
                BackupSchema.AddParameter(cmd,"@old",OldEpoch,table.Columns.Single(c=>c.Name=="Epoch"));
                ObservedPre=Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken))==1;
                if(!unknown) throw new InvalidOperationException("Synthetic reader restore fault before actual commit.");
            }
            return await base.TransactionCommittingAsync(transaction,eventData,result,cancellationToken);
        }
        public override async Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken=default)
        {
            if(Armed && unknown && ObservedPre)
            {
                ObservedCommit=true; Armed=false;
                throw new InvalidOperationException("Synthetic reader restore unknown after actual commit.");
            }
            await base.TransactionCommittedAsync(transaction,eventData,cancellationToken);
        }
    }

    [Test]
    public async Task Provider_reader_restore_real_precommit_fault_preserves_original_epoch_and_rows()
    {
        var fault=new RestoreReaderFault(false);
        await using var f=await ReaderWriterFixture.Open(fault);
        await LibraryReaderGrant(f.Admin,f.Who.Id,f.Ids.Library); await Allow(f);
        var backup=ReaderBackup(f); var archive=await RestoreArchive(backup);
        var original=await ReaderEpoch(f); var oldRows=ReaderFrozen(await AllReaderEvents(f)); var live=f.Gate.RestoreGeneration;
        fault.OldEpoch=original.Epoch; fault.OldRevision=original.Revision;
        fault.Armed=true;
        try
        {
            using var input=new MemoryStream(archive,false);
            // Once CommitAsync has been entered, even a QA-induced precommit
            // exception is externally ambiguous; production must close the gate.
            var error=await Assert.ThrowsAsync<BackupException>(()=>backup.RestoreAsync(input,null,null));
            await Assert.That(error!.StatusCode).IsEqualTo(500);
        }
        finally{fault.Armed=false;}
        await Assert.That(fault.ObservedPre).IsTrue();
        await Assert.That(fault.ObservedCommit).IsFalse();
        await Assert.That(f.Gate.IsRestoring).IsTrue();
        await Assert.That(f.Gate.RestoreGeneration).IsNotEqualTo(live);
        await AssertReaderFrozen(f,ReaderFrozen(original),oldRows);
        await Assert.That(await f.Capture().ReadIsolatedAsync(f.Ids.Library,f.Ids.Item)).IsNull();
        // After the explicit recovery/restart of this synthetic host, the
        // database's genuinely rolled back original grant can be read again.
        await f.Restart();
        await AssertReaderFrozen(f,ReaderFrozen(original),oldRows);
        await Assert.That(await f.Capture().ReadIsolatedAsync(f.Ids.Library,f.Ids.Item)).IsNotNull();
    }

    [Test]
    public async Task Provider_reader_restore_real_unknown_actual_commit_is_closed_and_never_revives_grant()
    {
        var fault=new RestoreReaderFault(true);
        await using var f=await ReaderWriterFixture.Open(fault);
        await LibraryReaderGrant(f.Admin,f.Who.Id,f.Ids.Library); await Allow(f);
        var backup=ReaderBackup(f); var archive=await RestoreArchive(backup);
        var original=await ReaderEpoch(f); var old=(await AllReaderEvents(f)).Single();
        fault.OldEpoch=original.Epoch; fault.OldRevision=original.Revision;
        fault.Armed=true;
        try
        {
            using var input=new MemoryStream(archive,false);
            var error=await Assert.ThrowsAsync<BackupException>(()=>backup.RestoreAsync(input,null,null));
            await Assert.That(error!.StatusCode).IsEqualTo(500);
            await Assert.That(error.Message.Contains("commit outcome is unknown")).IsTrue();
        }
        finally{fault.Armed=false;}
        await Assert.That(fault.ObservedPre).IsTrue();
        await Assert.That(fault.ObservedCommit).IsTrue();
        await Assert.That(f.Gate.IsRestoring).IsTrue();
        await Assert.That(await f.Capture().ReadIsolatedAsync(f.Ids.Library,f.Ids.Item)).IsNull();
        string current, rows;
        await using(var independent=f.Factory.Services.CreateAsyncScope())
        {
            var sibling=independent.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(StandaloneProviderContinuationIntentJournal.SameStore(f.Db,sibling)).IsTrue();
            var actual=await sibling.Set<StandaloneProviderTextReaderEpoch>().AsNoTracking().SingleAsync();
            var events=await sibling.Set<StandaloneProviderTextReaderGrantEvent>().AsNoTracking().OrderBy(e=>e.Sequence).ToListAsync();
            await Assert.That(actual.Epoch).IsNotEqualTo(original.Epoch);
            await Assert.That(actual.Revision).IsEqualTo(original.Revision+1);
            await Assert.That(events.Count).IsEqualTo(2);
            await Assert.That(ReaderFrozen(events[0])).IsEqualTo(ReaderFrozen(old));
            await Assert.That(events[1].Action).IsEqualTo("restore_revoke");
            await Assert.That(events[1].Epoch).IsEqualTo(actual.Epoch);
            current=ReaderFrozen(actual); rows=ReaderFrozen(events);
        }
        using(var again=new MemoryStream(archive,false))
        {
            var denied=await Assert.ThrowsAsync<BackupException>(()=>backup.RestoreAsync(again,null,null));
            await Assert.That(denied!.StatusCode).IsEqualTo(409);
        }
        await f.Restart();
        await AssertReaderFrozen(f,current,rows);
        await Assert.That(await f.Capture().ReadIsolatedAsync(f.Ids.Library,f.Ids.Item)).IsNull();
        await RegrantCurrentLibrary(f);
        await Assert.That(await f.Capture().ReadIsolatedAsync(f.Ids.Library,f.Ids.Item)).IsNull();
    }
}
