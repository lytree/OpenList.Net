using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Backup;
using OpenList.Media.Domain;
using OpenList.Media.Endpoints;

namespace OpenList.Tests;

public sealed partial class StandaloneProviderContinuationAtomicApplyTests
{
    private static string NamespaceHash(char c)=>new(c,64);

    // Schema-only synthetic B2 evidence, never a poster writer, actual asset,
    // body or permission. It has pure-valid canonical shape and exercises the
    // real mapped B2 table. References can deliberately be actual C evidence.
    private static StandalonePosterReaderScope B2Scope(ReaderWriterFixture f, StandaloneProviderTextReaderProof? proof=null)
    {
        if(proof!=null)
        {
            var s=proof.CurrentScope;var h=proof.History;var a=h.FirstPosterAnchor!;
            var anchor=new StandalonePosterReaderFirstAnchor(a.SourceAlias,a.ExternalId,a.OperationId,a.RequestId,
                a.ItemRevision,a.HistoryRevision,a.OwnerRevision,a.MembershipRevision,a.PolicyRevision,a.SnapshotDigest,a.ChainDigest);
            var text=new StandalonePosterReaderTextGrant(proof.GrantSequence,proof.GrantRequestId,proof.GrantEventDigest,
                proof.RecordedScopeDigest,StandaloneProviderTextReaderEvidenceRules.ScopeFingerprint(s),proof.DurableEpoch,
                proof.DurableEpochRevision,h.Shape,h.HistoryRevision,h.TextHistoryDigest,h.LastProviderOperationId,h.LastProviderRequestId,
                h.LastProviderResultItemRevision,h.LastProviderResultHistoryRevision,h.LastProviderSnapshotDigest,h.LastProviderSourceAlias);
            var obj=new StandalonePosterReaderObjectBinding(Guid.NewGuid(),Guid.NewGuid(),proof.HistoricalActorId,s.LibraryId,s.ItemId,
                a.ItemRevision,a.HistoryRevision,a.OwnerRevision,a.MembershipRevision,a.PolicyRevision,a.SourceAlias,a.ExternalId,
                a.OperationId,a.RequestId,a.ChainDigest,a.SnapshotDigest,1,"poster",NamespaceHash('1'),NamespaceHash('2'),200,8,8,3,
                "image/png",NamespaceHash('3'),NamespaceHash('4'));
            return new(s.ReaderId,s.ReaderAccountDigest,proof.HistoricalActorId,s.LibraryId,s.LibraryCreatedAt,s.LibraryUpdatedAt,
                s.ItemId,s.ItemCreatedAt,s.ItemRevision,s.OwnershipRevision,s.MembershipRevision,s.PolicyRevision,s.PolicyDigest,
                s.ProfileRevision,s.ProfileDigest,s.RootIdentityDigest,s.RootVersion,s.RootConfigurationDigest,s.RootRuntimeDigest,
                s.LibraryGrantRevision,s.LibraryGrantActorId,s.LibraryGrantChangedAt,text,anchor,obj);
        }
        // Malicious schema-valid but not authoritative provenance;
        // independent IDs are intentional so a own-row collision can be
        // tested without failing the B2 pure self-namespace validator.
        var at=ReaderTime(f.Clock).AddSeconds(-5);
        var fakeAnchor=new StandalonePosterReaderFirstAnchor("tmdb","42",Guid.NewGuid(),Guid.NewGuid(),2,1,3,4,5,NamespaceHash('A'),NamespaceHash('B'));
        var fakeText=new StandalonePosterReaderTextGrant(1,Guid.NewGuid(),NamespaceHash('C'),NamespaceHash('D'),NamespaceHash('E'),
            Guid.NewGuid(),1,"first",1,NamespaceHash('F'),fakeAnchor.OperationId,fakeAnchor.RequestId,2,1,fakeAnchor.SnapshotDigest,fakeAnchor.SourceAlias);
        var fakeObj=new StandalonePosterReaderObjectBinding(Guid.NewGuid(),Guid.NewGuid(),1,f.Ids.Library,f.Ids.Item,2,1,3,4,5,
            "tmdb","42",fakeAnchor.OperationId,fakeAnchor.RequestId,fakeAnchor.RawChainDigest,fakeAnchor.SnapshotDigest,1,"poster",
            NamespaceHash('1'),NamespaceHash('2'),200,8,8,3,"image/png",NamespaceHash('3'),NamespaceHash('4'));
        return new(f.Who.Id,NamespaceHash('5'),1,f.Ids.Library,at,at.AddSeconds(1),f.Ids.Item,at.AddSeconds(1),2,
            3,4,5,NamespaceHash('6'),1,NamespaceHash('7'),NamespaceHash('8'),1,NamespaceHash('9'),NamespaceHash('A'),
            1,1,at.AddSeconds(2),fakeText,fakeAnchor,fakeObj);
    }
    private static StandalonePosterReaderGrantEvent B2Event(ReaderWriterFixture f,StandalonePosterReaderScope scope,Guid epoch,
        Guid? request=null,long epochRevision=1,string action="allow",StandalonePosterReaderGrantEvent? prior=null)
    {
        var now=ReaderTime(f.Clock);
        if(prior!=null && now<prior.RecordedAt)now=prior.RecordedAt;
        var row=new StandalonePosterReaderGrantEvent {ReaderId=scope.ReaderId,LibraryId=scope.LibraryId,ItemId=scope.ItemId,
            AssetRevision=1,Kind="poster",Sequence=prior==null?1:prior.Sequence+1,PriorSequence=prior?.Sequence,
            PreviousDigest=prior?.EventDigest,RequestId=request??Guid.NewGuid(),Action=action,
            ActorId=action=="restore_revoke"?0:scope.HistoricalActorId,Epoch=epoch,EpochRevision=epochRevision,
            ScopeJson=JsonSerializer.Serialize(scope),ScopeDigest=StandalonePosterReaderEvidenceRules.ScopeFingerprint(scope),RecordedAt=now};
        row.EventDigest=StandalonePosterReaderEvidenceRules.EventFingerprint(row);return row;
    }
    private static async Task<StandalonePosterReaderGrantEvent> SeedB2(ReaderWriterFixture f,StandalonePosterReaderScope scope,
        Guid? request=null,Guid? epochId=null)
    {
        var epoch=new StandalonePosterReaderEpoch {Epoch=epochId??Guid.NewGuid(),Revision=1,UpdatedAt=ReaderTime(f.Clock)};
        var row=B2Event(f,scope,epoch.Epoch,request);
        await Assert.That(StandalonePosterReaderEvidenceRules.ValidScope(scope)).IsTrue();
        await Assert.That(StandalonePosterReaderEvidenceRules.ValidChain([row])).IsTrue();
        f.Db.Add(epoch);f.Db.Add(row);await f.Db.SaveChangesAsync();f.Db.ChangeTracker.Clear();
        await Assert.That(await f.Db.Set<StandalonePosterReaderGrantEvent>().CountAsync()).IsEqualTo(1);
        return row;
    }
    private static async Task<StandaloneProviderTextReaderProof> CGrant(ReaderWriterFixture f)
    {
        await LibraryReaderGrant(f.Admin,f.Who.Id,f.Ids.Library);await Allow(f);
        var read=await f.Capture().ReadIsolatedAsync(f.Ids.Library,f.Ids.Item);
        await Assert.That(read).IsNotNull();return read!.Proof;
    }
    private static async Task CReaderAndReviewDenied(ReaderWriterFixture f)
    {
        await Assert.That(await f.Capture().ReadIsolatedAsync(f.Ids.Library,f.Ids.Item)).IsNull();
        var called=false;
        await Assert.That(await f.Capture().WithActualReaderProofHeldAsync(f.Ids.Library,f.Ids.Item,(_,_)=>{
            called=true;return Task.FromResult(true);
        })).IsFalse();
        await Assert.That(await AdminHeldCapture(f).WithAdminTargetGrantReviewHeldAsync(f.Target,(_,_)=>{
            called=true;return Task.FromResult(true);
        })).IsFalse();
        await Assert.That(called).IsFalse();
    }
    private static async Task CRevokeReviewDenied(ReaderWriterFixture f,long sequence=1)
    {
        using var writer=f.Writer();
        await Assert.That(await writer.PreviewAsync(f.Target,"revoke",sequence)).IsNull();
    }

    [Test]
    public async Task C_b2_namespace_real_legal_historic_references_are_not_own_id_collision()
    {
        await using var f=await ReaderWriterFixture.Open();var c=await CGrant(f);
        var scope=B2Scope(f,c);var eventRow=await SeedB2(f,scope);
        // Exact C text grant/epoch/provider IDs included inside legitimate
        // B2 scope are not B2's own IDs, and may never block an ordinary C revoke.
        await Assert.That(scope.TextGrant.RequestId).IsEqualTo(c.GrantRequestId);
        await Assert.That(scope.TextGrant.DurableEpoch).IsEqualTo(c.DurableEpoch);
        await Assert.That(scope.FirstPosterAnchor.OperationId).IsEqualTo(c.History.LastProviderOperationId);
        var read=await f.Capture().ReadIsolatedAsync(f.Ids.Library,f.Ids.Item);
        await Assert.That(read).IsNotNull();await Assert.That(read!.Proof).IsEqualTo(c);
        await Assert.That(await f.Capture().WithActualReaderProofHeldAsync(f.Ids.Library,f.Ids.Item,async(held,ct)=>
            (await held.RecheckAsync(ct))==c)).IsTrue();
        await Assert.That(await AdminHeldCapture(f).WithAdminTargetGrantReviewHeldAsync(f.Target,async(held,ct)=>
            (await held.RecheckAsync(ct))?.Binding.GrantRequestId==c.GrantRequestId)).IsTrue();
        await ReaderAction(f,f.Target,"revoke",1);
        await Assert.That(await f.Capture().ReadIsolatedAsync(f.Ids.Library,f.Ids.Item)).IsNull();
        var still=await f.Db.Set<StandalonePosterReaderGrantEvent>().AsNoTracking().SingleAsync();
        await Assert.That(ReaderFrozen(still)).IsEqualTo(ReaderFrozen(eventRow));
        await Assert.That(await f.Db.Set<StandalonePosterObject>().CountAsync()).IsEqualTo(0);
    }

    [Test]
    public async Task C_b2_namespace_real_b2_own_request_collides_c_grant_reader_and_writer()
    {
        await using var f=await ReaderWriterFixture.Open();var c=await CGrant(f);
        var expected=ReaderFrozen(await AllReaderEvents(f));
        await SeedB2(f,B2Scope(f),request:c.GrantRequestId);
        await CReaderAndReviewDenied(f);await CRevokeReviewDenied(f);
        await Assert.That(ReaderFrozen(await AllReaderEvents(f))).IsEqualTo(expected);
    }

    [Test]
    public async Task C_b2_namespace_real_b2_own_request_collides_provider_key()
    {
        await using var f=await ReaderWriterFixture.Open();var c=await CGrant(f);
        await SeedB2(f,B2Scope(f),request:c.History.LastProviderOperationId);
        await CReaderAndReviewDenied(f);
        // Explicit C grant revocation is intentionally still possible when
        // only underlying provider provenance is bad; no text is read or
        // capability inherited. Allow review of another account is not.
        using var other=f.Factory.CreateClient();
        var another=await ReaderLogin(f.Factory,other,f.Db,"c-b2-provider-collision-other");
        await LibraryReaderGrant(f.Admin,another.Id,f.Ids.Library);
        using(var writer=f.Writer())
            await Assert.That(await writer.PreviewAsync(new(another.Id,f.Ids.Library,f.Ids.Item),"allow",0)).IsNull();
        await ReaderAction(f,f.Target,"revoke",1);
    }

    [Test]
    public async Task C_b2_namespace_real_b2_current_epoch_collision()
    {
        await using var f=await ReaderWriterFixture.Open();var c=await CGrant(f);
        // An epoch-only schema fixture is not a grant, but its own
        // durable UUID still cannot be reused as C's epoch.
        f.Db.Add(new StandalonePosterReaderEpoch {Epoch=c.DurableEpoch,Revision=1,UpdatedAt=ReaderTime(f.Clock)});
        await f.Db.SaveChangesAsync();f.Db.ChangeTracker.Clear();
        await CReaderAndReviewDenied(f);await CRevokeReviewDenied(f);
        await AssertNoNewReaderEvidence(f,1);
    }

    [Test]
    public async Task C_b2_namespace_real_b2_historical_epoch_collision()
    {
        await using var f=await ReaderWriterFixture.Open();var c=await CGrant(f);
        var scope=B2Scope(f);var prior=await SeedB2(f,scope,epochId:c.DurableEpoch);
        var newId=Guid.NewGuid();
        // Deliberate schema-only QA fixture, not a product B2 restore.
        await f.Db.Set<StandalonePosterReaderEpoch>().Where(e=>e.Id==1).ExecuteUpdateAsync(s=>
            s.SetProperty(e=>e.Epoch,newId).SetProperty(e=>e.Revision,2L));
        var terminal=B2Event(f,scope,newId,epochRevision:2,action:"restore_revoke",prior:prior);
        await Assert.That(StandalonePosterReaderEvidenceRules.ValidChain([prior,terminal])).IsTrue();
        f.Db.Add(terminal);await f.Db.SaveChangesAsync();f.Db.ChangeTracker.Clear();
        await Assert.That((await f.Db.Set<StandalonePosterReaderEpoch>().AsNoTracking().SingleAsync()).Epoch).IsNotEqualTo(c.DurableEpoch);
        await CReaderAndReviewDenied(f);await CRevokeReviewDenied(f);
        await AssertNoNewReaderEvidence(f,1);
    }

    [Test]
    public async Task C_b2_namespace_real_c_historical_epoch_collision_after_exact_restore()
    {
        await using var f=await ReaderWriterFixture.Open();var c=await CGrant(f);
        var backup=ReaderBackup(f);await RestoreReader(backup,await RestoreArchive(backup));
        await FreshReaderLogins(f);await RegrantCurrentLibrary(f);await Allow(f,2);
        var read=await f.Capture().ReadIsolatedAsync(f.Ids.Library,f.Ids.Item);
        await Assert.That(read).IsNotNull();
        await Assert.That(read!.Proof.DurableEpoch).IsNotEqualTo(c.DurableEpoch);
        await SeedB2(f,B2Scope(f),request:c.DurableEpoch);
        await CReaderAndReviewDenied(f);await CRevokeReviewDenied(f,3);
        await AssertNoNewReaderEvidence(f,3);
    }

    [Test]
    public async Task C_b2_namespace_real_writer_new_request_epoch_and_nonce_are_distinct()
    {
        await using var f=await ReaderWriterFixture.Open();
        await LibraryReaderGrant(f.Admin,f.Who.Id,f.Ids.Library);
        var scope=B2Scope(f);var prior=await SeedB2(f,scope);
        using var writer=f.Writer();
        var review=await writer.PreviewAsync(f.Target,"allow",0);await Assert.That(review).IsNotNull();
        await Assert.That(await writer.ConfirmAsync(Command(review!,prior.RequestId))).IsNull();
        await Assert.That(await writer.ConfirmAsync(Command(review!))).IsNull();
        await AssertNoNewReaderEvidence(f);
        review=await writer.PreviewAsync(f.Target,"allow",0);await Assert.That(review).IsNotNull();
        await Assert.That(await writer.ConfirmAsync(Command(review!,prior.Epoch))).IsNull();
        await AssertNoNewReaderEvidence(f);
        review=await writer.PreviewAsync(f.Target,"allow",0);await Assert.That(review).IsNotNull();
        // Actual B2 schema row reserves the independently issued C nonce
        // after preview; confirm must recapture rather than reuse the plan.
        var revoke=B2Event(f,scope,prior.Epoch,review!.Nonce,action:"revoke",prior:prior);
        await Assert.That(StandalonePosterReaderEvidenceRules.ValidChain([prior,revoke])).IsTrue();
        f.Db.Add(revoke);await f.Db.SaveChangesAsync();f.Db.ChangeTracker.Clear();
        await Assert.That(await writer.ConfirmAsync(Command(review))).IsNull();
        await AssertNoNewReaderEvidence(f);
        review=await writer.PreviewAsync(f.Target,"allow",0);await Assert.That(review).IsNotNull();
        await Assert.That(await writer.ConfirmAsync(Command(review!))).IsNotNull();
        var c=await ReaderEpoch(f);
        var own=(await ReaderEvents(f)).Single();
        await Assert.That(new[]{prior.RequestId,prior.Epoch,revoke.RequestId}.Contains(c.Epoch)).IsFalse();
        await Assert.That(new[]{prior.RequestId,prior.Epoch,revoke.RequestId}.Contains(own.RequestId)).IsFalse();
        await Assert.That(await f.Capture().ReadIsolatedAsync(f.Ids.Library,f.Ids.Item)).IsNotNull();
    }

    [Test]
    public async Task C_b2_namespace_real_restore_import_conflict_and_legal_reference_independent_gate_rollback()
    {
        await using var f=await ReaderWriterFixture.Open();var c=await CGrant(f);
        var before=ReaderFrozen(await AllReaderEvents(f));var epoch=ReaderFrozen(await ReaderEpoch(f));
        var backup=ReaderBackup(f);var good=await RestoreArchive(backup);
        var b2epoch=new StandalonePosterReaderEpoch {Epoch=Guid.NewGuid(),Revision=1,UpdatedAt=ReaderTime(f.Clock)};
        var epochTable=RestoreTable(f.Db,"standalone_poster_reader_epoch");
        var eventsTable=RestoreTable(f.Db,"standalone_poster_reader_events");
        var withEpoch=ModifyArchive(good,epochTable,a=>a.Add(JsonSerializer.SerializeToNode(b2epoch)));
        var collision=B2Event(f,B2Scope(f),b2epoch.Epoch,c.GrantRequestId);
        var legitimate=B2Event(f,B2Scope(f,c),b2epoch.Epoch);
        await Assert.That(StandalonePosterReaderEvidenceRules.Valid(collision)).IsTrue();
        await Assert.That(StandalonePosterReaderEvidenceRules.Valid(legitimate)).IsTrue();
        foreach(var (value,expected) in new[]{
            (collision,"ledger namespace collides with existing operation evidence"),
            (legitimate,"standalone poster reader evidence import is closed")})
        {
            var incoming=ModifyArchive(withEpoch,eventsTable,a=>a.Add(JsonSerializer.SerializeToNode(value)));
            var inserted=0;var live=f.Gate.RestoreGeneration;
            backup.BeforeRowInsertAsync=(table,_)=>{
                if(table==eventsTable)inserted++;return Task.CompletedTask;
            };
            try
            {
                using var input=new MemoryStream(incoming,false);
                var error=await Assert.ThrowsAsync<BackupException>(()=>backup.RestoreAsync(input,null,null));
                await Assert.That(error!.StatusCode).IsEqualTo(409);
                await Assert.That(error.Message.Contains(expected,StringComparison.OrdinalIgnoreCase)).IsTrue();
                await Assert.That(inserted).IsEqualTo(1);
            }
            finally{backup.BeforeRowInsertAsync=null;}
            await Assert.That(f.Gate.RestoreGeneration).IsNotEqualTo(live);
            await AssertReaderFrozen(f,epoch,before);
            await Assert.That(await f.Db.Set<StandalonePosterReaderGrantEvent>().CountAsync()).IsEqualTo(0);
            await Assert.That(await f.Db.Set<StandalonePosterReaderEpoch>().CountAsync()).IsEqualTo(0);
            await Assert.That(await f.Capture().ReadIsolatedAsync(f.Ids.Library,f.Ids.Item)).IsNotNull();
        }
    }
}
