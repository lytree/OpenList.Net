using System.Net;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Backup;
using OpenList.Media.Domain;
using OpenList.Media.Endpoints;
using OpenList.Media.Services;

namespace OpenList.Tests;

public sealed partial class StandaloneProviderContinuationAtomicApplyTests
{
    private static StandaloneProviderTextReaderCapture AdminHeldCapture(ReaderWriterFixture f) =>
        new(TextReaderEnabled,f.AdminHttp,f.Db,f.Mount,f.Gate);

    [Test]
    public async Task Provider_reader_held_real_dual_acl_first_anchor_and_lexical_leases()
    {
        await using var f=await ReaderWriterFixture.Open();
        var access=f.Capture(); var called=false;
        async Task<bool> Unexpected(StandaloneProviderTextReaderCapture.ActualReaderHeld _,CancellationToken __)
        { called=true; await Task.CompletedTask; return true; }
        await Assert.That(await access.WithActualReaderProofHeldAsync(f.Ids.Library,f.Ids.Item,Unexpected)).IsFalse();
        await LibraryReaderGrant(f.Admin,f.Who.Id,f.Ids.Library);
        await Assert.That(await access.WithActualReaderProofHeldAsync(f.Ids.Library,f.Ids.Item,Unexpected)).IsFalse();
        await Assert.That(called).IsFalse();
        await Allow(f);
        var initial=await access.ReadIsolatedAsync(f.Ids.Library,f.Ids.Item);
        await Assert.That(initial).IsNotNull();
        StandaloneProviderTextReaderCapture.ActualReaderHeld? escaped=null;
        var live=f.Gate.RestoreGeneration;
        var done=await access.WithActualReaderProofHeldAsync(f.Ids.Library,f.Ids.Item,async (held,ct)=>{
            escaped=held;
            using(var duplicate=MediaLibraryLease.TryAcquire(f.Db,f.Ids.Library))
                await Assert.That(duplicate).IsNull();
            using(var root=MediaRootOwnershipLease.TryWrite(f.Db))
                await Assert.That(root).IsNull();
            var busy=false;
            try { using var restore=f.Gate.BeginRestore(); }
            catch(BackupException e) when(e.StatusCode==409){busy=true;}
            await Assert.That(busy).IsTrue();
            await Assert.That(f.Gate.RestoreGeneration).IsEqualTo(live);
            await Assert.That(await access.ReadIsolatedAsync(f.Ids.Library,f.Ids.Item,ct)).IsNull(); // cannot re-enter library
            var one=await held.RecheckAsync(ct);var two=await held.RecheckAsync(ct);
            await Assert.That(one).IsNotNull();
            await Assert.That(one).IsEqualTo(two);
            await Assert.That(one).IsEqualTo(initial!.Proof);
            await Assert.That(one!.History.FirstPosterAnchor).IsNotNull();
            await Assert.That(one.History.FirstPosterAnchor!.ChainDigest).IsNotEqualTo(one.History.TextHistoryDigest);
            using var writer=f.Writer();
            await Assert.That(await writer.PreviewAsync(f.Target,"revoke",1,ct)).IsNull();
            return true;
        });
        await Assert.That(done).IsTrue();
        await Assert.That(escaped).IsNotNull();
        await Assert.That(await escaped!.RecheckAsync()).IsNull();
        using(var library=MediaLibraryLease.TryAcquire(f.Db,f.Ids.Library))
            await Assert.That(library).IsNotNull();
        using(var root=MediaRootOwnershipLease.TryWrite(f.Db))
            await Assert.That(root).IsNotNull();
        await Assert.That(await access.ReadIsolatedAsync(f.Ids.Library,f.Ids.Item)).IsNotNull();
    }

    [Test]
    public async Task Provider_reader_held_real_exception_cancel_no_unchecked_success_and_release()
    {
        await using var f=await ReaderWriterFixture.Open();
        await LibraryReaderGrant(f.Admin,f.Who.Id,f.Ids.Library);await Allow(f);
        var access=f.Capture();
        await Assert.That(await access.WithActualReaderProofHeldAsync(f.Ids.Library,f.Ids.Item,(_,_)=>Task.FromResult(true))).IsFalse();
        StandaloneProviderTextReaderCapture.ActualReaderHeld? expired=null;
        await Assert.ThrowsAsync<InvalidOperationException>(()=>access.WithActualReaderProofHeldAsync(f.Ids.Library,f.Ids.Item,async(held,ct)=>{
            expired=held;await Assert.That(await held.RecheckAsync(ct)).IsNotNull();
            throw new InvalidOperationException("Synthetic held proof callback failure.");
        }));
        await Assert.That(await expired!.RecheckAsync()).IsNull();
        using var cancellation=new CancellationTokenSource();
        await Assert.ThrowsAsync<OperationCanceledException>(()=>access.WithActualReaderProofHeldAsync(f.Ids.Library,f.Ids.Item,async(held,ct)=>{
            expired=held;await Assert.That(await held.RecheckAsync(ct)).IsNotNull();
            cancellation.Cancel();return true;
        },cancellation.Token));
        await Assert.That(await expired!.RecheckAsync()).IsNull();
        using(var library=MediaLibraryLease.TryAcquire(f.Db,f.Ids.Library))
            await Assert.That(library).IsNotNull();
        using(var root=MediaRootOwnershipLease.TryWrite(f.Db))
            await Assert.That(root).IsNotNull();
        // Cancellation does not rotate or mutate the durable state.
        await Assert.That(await access.ReadIsolatedAsync(f.Ids.Library,f.Ids.Item)).IsNotNull();
        await AssertNoNewReaderEvidence(f,1);
    }

    [Test]
    public async Task Provider_reader_held_real_changed_reader_session_sticky_denied_and_actual_revoke()
    {
        await using var f=await ReaderWriterFixture.Open();
        await LibraryReaderGrant(f.Admin,f.Who.Id,f.Ids.Library);await Allow(f);
        var request=f.ReaderContext;var access=new StandaloneProviderTextReaderCapture(TextReaderEnabled,request,f.Db,f.Mount,f.Gate);
        var result=await access.WithActualReaderProofHeldAsync(f.Ids.Library,f.Ids.Item,async(held,ct)=>{
            var first=await held.RecheckAsync(ct);await Assert.That(first).IsNotNull();
            request.Request.Headers.Authorization=f.Ids.Token; // unrelated real admin JWT no reader proof
            await Assert.That(await held.RecheckAsync(ct)).IsNull();
            request.Request.Headers.Authorization=f.Who.Token;
            await Assert.That(await held.RecheckAsync(ct)).IsNull(); // sticky invalidation
            return true;
        });
        await Assert.That(result).IsFalse();
        await Assert.That(await access.ReadIsolatedAsync(f.Ids.Library,f.Ids.Item)).IsNotNull();
        await ReaderAction(f,f.Target,"revoke",1);
        var called=false;
        await Assert.That(await access.WithActualReaderProofHeldAsync(f.Ids.Library,f.Ids.Item,(_,_)=>{
            called=true;return Task.FromResult(true);
        })).IsFalse();
        await Assert.That(called).IsFalse();
    }

    [Test]
    public async Task Provider_reader_held_admin_target_real_existing_text_grant_not_reader_entitlement()
    {
        await using var f=await ReaderWriterFixture.Open();
        var admin=AdminHeldCapture(f);var called=false;
        async Task<bool> Unexpected(StandaloneProviderTextReaderCapture.AdminTargetHeld _,CancellationToken __)
        {called=true; await Task.CompletedTask; return true;}
        await Assert.That(await admin.WithAdminTargetGrantReviewHeldAsync(f.Target,Unexpected)).IsFalse();
        await LibraryReaderGrant(f.Admin,f.Who.Id,f.Ids.Library);
        await Assert.That(await admin.WithAdminTargetGrantReviewHeldAsync(f.Target,Unexpected)).IsFalse();
        await Assert.That(called).IsFalse();
        await Allow(f);
        using var other=f.Factory.CreateClient();
        var otherReader=await ReaderLogin(f.Factory,other,f.Db,"provider-held-other");
        await LibraryReaderGrant(f.Admin,otherReader.Id,f.Ids.Library);
        await Assert.That(await admin.WithAdminTargetGrantReviewHeldAsync(
            new(otherReader.Id,f.Ids.Library,f.Ids.Item),Unexpected)).IsFalse();
        await Assert.That(await f.Capture().WithAdminTargetGrantReviewHeldAsync(f.Target,Unexpected)).IsFalse();
        await Assert.That(await admin.WithActualReaderProofHeldAsync(f.Ids.Library,f.Ids.Item,(_,_)=>Task.FromResult(true))).IsFalse();
        await Assert.That(called).IsFalse();
        var reader=(await f.Capture().ReadIsolatedAsync(f.Ids.Library,f.Ids.Item))!.Proof;
        var actualAdmin=await ContentPlaybackGrantEndpoints.AuthenticatedAsync(f.AdminHttp,f.Db);
        await Assert.That(actualAdmin).IsNotNull();
        StandaloneProviderTextReaderCapture.AdminTargetHeld? expired=null;
        var ok=await admin.WithAdminTargetGrantReviewHeldAsync(f.Target,async(held,ct)=>{
            expired=held;
            var proof=await held.RecheckAsync(ct);
            await Assert.That(proof).IsNotNull();
            await Assert.That(proof!.AdminAuth).IsEqualTo(actualAdmin!.Value.Proof);
            await Assert.That(proof.AdminAuth).IsNotEqualTo(reader.ReaderAuth);
            await Assert.That(proof.Binding.CurrentScope).IsEqualTo(reader.CurrentScope);
            await Assert.That(proof.Binding.History).IsEqualTo(reader.History);
            await Assert.That(proof.Binding.GrantRequestId).IsEqualTo(reader.GrantRequestId);
            await Assert.That(proof.Binding.GrantEventDigest).IsEqualTo(reader.GrantEventDigest);
            await Assert.That(proof.Binding.DurableEpoch).IsEqualTo(reader.DurableEpoch);
            await Assert.That(proof.Binding.LiveRestoreGeneration).IsEqualTo(reader.LiveRestoreGeneration);
            await Assert.That(proof.Binding.HistoricalActorId).IsEqualTo(1);
            using(var lease=MediaLibraryLease.TryAcquire(f.Db,f.Ids.Library))
                await Assert.That(lease).IsNull();
            return true;
        });
        await Assert.That(ok).IsTrue();
        await Assert.That(await expired!.RecheckAsync()).IsNull();
        await AssertNoNewReaderEvidence(f,1);
    }

    [Test]
    public async Task Provider_reader_held_admin_target_changed_acl_account_sticky_denied()
    {
        await using var f=await ReaderWriterFixture.Open();
        await LibraryReaderGrant(f.Admin,f.Who.Id,f.Ids.Library);await Allow(f);
        var admin=AdminHeldCapture(f);
        // Deliberate QA-only noncooperating SQL change in this tiny synthetic
        // DB models authority changed by another store/process.
        var key=f.Who.Id;
        var done=await admin.WithAdminTargetGrantReviewHeldAsync(f.Target,async(held,ct)=>{
            await Assert.That(await held.RecheckAsync(ct)).IsNotNull();
            await f.Db.Set<MediaGraphConsumerGrant>().Where(g=>g.UserId==key&&g.LibraryId==f.Ids.Library&&g.ItemId==0)
                .ExecuteUpdateAsync(s=>s.SetProperty(g=>g.Allowed,false),ct);
            await Assert.That(await held.RecheckAsync(ct)).IsNull();
            await f.Db.Set<MediaGraphConsumerGrant>().Where(g=>g.UserId==key&&g.LibraryId==f.Ids.Library&&g.ItemId==0)
                .ExecuteUpdateAsync(s=>s.SetProperty(g=>g.Allowed,true),ct);
            await Assert.That(await held.RecheckAsync(ct)).IsNull();
            return true;
        });
        await Assert.That(done).IsFalse();
        done=await admin.WithAdminTargetGrantReviewHeldAsync(f.Target,async(held,ct)=>{
            await Assert.That(await held.RecheckAsync(ct)).IsNotNull();
            await f.Db.Users.Where(u=>u.Id==key).ExecuteUpdateAsync(s=>s.SetProperty(u=>u.Disabled,true),ct);
            await Assert.That(await held.RecheckAsync(ct)).IsNull();
            return true;
        });
        await Assert.That(done).IsFalse();
        await Assert.That(await f.Capture().ReadIsolatedAsync(f.Ids.Library,f.Ids.Item)).IsNull();
        await AssertNoNewReaderEvidence(f,1);
    }

    [Test]
    public async Task Provider_reader_held_real_stale_epoch_and_cross_namespace_invalid_proof()
    {
        await using var f=await ReaderWriterFixture.Open();
        await LibraryReaderGrant(f.Admin,f.Who.Id,f.Ids.Library);await Allow(f);
        var access=f.Capture();var original=await ReaderEpoch(f);
        var result=await access.WithActualReaderProofHeldAsync(f.Ids.Library,f.Ids.Item,async(held,ct)=>{
            await Assert.That(await held.RecheckAsync(ct)).IsNotNull();
            // Negative synthetic fixture: not a genuine restore or new grant.
            var newEpoch=Guid.NewGuid();
            await f.Db.Set<StandaloneProviderTextReaderEpoch>().Where(e=>e.Id==1)
                .ExecuteUpdateAsync(s=>s.SetProperty(e=>e.Epoch,newEpoch).SetProperty(e=>e.Revision,original.Revision+1),ct);
            await Assert.That(await held.RecheckAsync(ct)).IsNull();
            await f.Db.Set<StandaloneProviderTextReaderEpoch>().Where(e=>e.Id==1)
                .ExecuteUpdateAsync(s=>s.SetProperty(e=>e.Epoch,original.Epoch).SetProperty(e=>e.Revision,original.Revision),ct);
            await Assert.That(await held.RecheckAsync(ct)).IsNull();
            return true;
        });
        await Assert.That(result).IsFalse();
        await Assert.That(await access.ReadIsolatedAsync(f.Ids.Library,f.Ids.Item)).IsNotNull();
        var row=(await ReaderEvents(f)).Single();
        var collision=new ResourceGraphReceipt {RequestId=row.RequestId,ActorId=1,Fingerprint=new string('A',64),
            ResultJson="{}",RecordedAt=ReaderTime(f.Clock)};
        f.Db.Add(collision);await f.Db.SaveChangesAsync();f.Db.ChangeTracker.Clear();
        var called=false;
        await Assert.That(await access.WithActualReaderProofHeldAsync(f.Ids.Library,f.Ids.Item,(_,_)=>{
            called=true;return Task.FromResult(true);
        })).IsFalse();
        await Assert.That(await AdminHeldCapture(f).WithAdminTargetGrantReviewHeldAsync(f.Target,(_,_)=>{
            called=true;return Task.FromResult(true);
        })).IsFalse();
        await Assert.That(called).IsFalse();
    }

    [Test]
    public Task Provider_reader_held_real_mixed_manual_has_no_first_poster_anchor()=>HeldMixed(false);
    [Test]
    public Task Provider_reader_held_real_second_provider_has_no_first_poster_anchor()=>HeldMixed(true);
    private async Task HeldMixed(bool second)
    {
        await using var f=await ReaderWriterFixture.Open();
        await Manual(f.Db,f.AdminHttp,f.Mount,f.Gate,f.Clock,f.Ids.Library,f.Ids.Item,
            new(3,"Human corrected",null,null,"Human override",["overview"]));
        if(second)
        {
            var host=Host();var request=new StandaloneProviderTextRequest(f.Ids.Library,f.Ids.Item,4,1,"tmdb");
            using var confirmation=new StandaloneProviderContinuationConfirmation(ConfirmEnabled,f.AdminHttp,f.Db,f.Mount,f.Gate,()=>host,f.Clock);
            var fake=new SecondDetail();var proof=await Issue(confirmation,request,["year"],fake);
            var writer=new StandaloneProviderContinuationAtomicApply(ApplyEnabled,ConfirmEnabled,f.AdminHttp,f.Db,f.Mount,f.Gate,()=>host,f.Clock);
            await Assert.That(await writer.ApplyAsync(proof)).IsNotNull(); // actual local synthetic detail only
        }
        await LibraryReaderGrant(f.Admin,f.Who.Id,f.Ids.Library);await Allow(f);
        var read=await f.Capture().WithActualReaderProofHeldAsync(f.Ids.Library,f.Ids.Item,async(held,ct)=>{
            var proof=await held.RecheckAsync(ct);await Assert.That(proof).IsNotNull();
            await Assert.That(proof!.History.Shape).IsEqualTo(second?"second":"mixed_manual");
            await Assert.That(proof.History.FirstPosterAnchor).IsNull();return true;
        });
        var review=await AdminHeldCapture(f).WithAdminTargetGrantReviewHeldAsync(f.Target,async(held,ct)=>{
            var proof=await held.RecheckAsync(ct);await Assert.That(proof).IsNotNull();
            await Assert.That(proof!.Binding.History.Shape).IsEqualTo(second?"second":"mixed_manual");
            await Assert.That(proof.Binding.History.FirstPosterAnchor).IsNull();return true;
        });
        await Assert.That(read&&review).IsTrue();
        await Assert.That(await f.Db.Set<StandalonePosterObject>().AnyAsync()).IsFalse();
        await AssertNoNewReaderEvidence(f,1);
    }
}
