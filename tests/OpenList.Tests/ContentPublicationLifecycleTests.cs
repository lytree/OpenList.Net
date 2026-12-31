using OpenList.Media.Domain;
using OpenList.Media.Endpoints;

namespace OpenList.Tests;

public sealed class ContentPublicationLifecycleTests
{
    [Test]
    public async Task Exact_Transition_Requires_Owner_Current_Epoch_And_Activation_Proof()
    {
        const long owner=7;
        var now=DateTimeOffset.UtcNow;
        var state=new MediaContentPublicationState{LibraryId=3,PublicationId=Guid.NewGuid().ToString("N"),
            Revision=1,Epoch=1,Active=true,ArchiveDigest=new string('A',64),UpdatedBy=owner,UpdatedAt=now};
        PublicationLifecycleExpectation Expect()=>new(state.LibraryId,state.PublicationId,state.Revision,state.Epoch,
            state.Active,state.Revoked,state.ArchiveDigest,owner);
        var initial=Expect();
        await Assert.That(LibraryRootDraftEndpoints.ApplyPublicationTransition(state,initial,8,"disable",false,now)).IsFalse();
        await Assert.That(LibraryRootDraftEndpoints.ApplyPublicationTransition(state,initial,owner,"activate",true,now)).IsFalse();
        await Assert.That(state.Epoch).IsEqualTo(1);
        await Assert.That(LibraryRootDraftEndpoints.ApplyPublicationTransition(state,initial,owner,"disable",false,now)).IsTrue();
        await Assert.That(!state.Active&&!state.Revoked&&state.Epoch==2).IsTrue();
        await Assert.That(LibraryRootDraftEndpoints.ApplyPublicationTransition(state,initial,owner,"activate",true,now)).IsFalse();
        var inactive=Expect();
        await Assert.That(LibraryRootDraftEndpoints.ApplyPublicationTransition(state,inactive,owner,"activate",false,now)).IsFalse();
        await Assert.That(LibraryRootDraftEndpoints.ApplyPublicationTransition(state,inactive,owner,"activate",true,now)).IsTrue();
        await Assert.That(state.Active&&!state.Revoked&&state.Epoch==3).IsTrue();
        var active=Expect();
        await Assert.That(LibraryRootDraftEndpoints.ApplyPublicationTransition(state,active,owner,"revoke",false,now)).IsTrue();
        await Assert.That(!state.Active&&state.Revoked&&state.Epoch==4).IsTrue();
        await Assert.That(LibraryRootDraftEndpoints.ApplyPublicationTransition(state,Expect(),owner,"activate",true,now)).IsFalse();
        await Assert.That(LibraryRootDraftEndpoints.ApplyPublicationTransition(state,Expect(),owner,"revoke",false,now)).IsFalse();
        await Assert.That(state.Epoch).IsEqualTo(4);
        state.Revoked=false;state.Epoch=long.MaxValue;
        await Assert.That(LibraryRootDraftEndpoints.ApplyPublicationTransition(state,Expect(),owner,"activate",true,now)).IsFalse();
        await Assert.That(state.Epoch).IsEqualTo(long.MaxValue);
    }

    private sealed class LifecycleClock:TimeProvider
    {
        internal DateTimeOffset Now=new(2026,1,1,0,0,0,TimeSpan.Zero);
        internal long Stamp=1000;
        public override DateTimeOffset GetUtcNow()=>Now;
        public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
        public override long GetTimestamp()=>Stamp;
    }

    [Test]
    public async Task Preview_Ticket_Absolute_Monotonic_And_Backwards_Clock_Boundaries()
    {
        var clock=new LifecycleClock();var start=clock.Stamp;var expiry=clock.Now.AddMinutes(5);
        await Assert.That(LibraryRootDraftEndpoints.LifecycleTicketCurrent(start,expiry,clock)).IsTrue();
        clock.Stamp=start-1;
        await Assert.That(LibraryRootDraftEndpoints.LifecycleTicketCurrent(start,expiry,clock)).IsFalse();
        clock.Stamp=start+TimeSpan.FromMinutes(5).Ticks-1;
        clock.Now=expiry.AddTicks(-1);
        await Assert.That(LibraryRootDraftEndpoints.LifecycleTicketCurrent(start,expiry,clock)).IsTrue();
        clock.Now=expiry;
        await Assert.That(LibraryRootDraftEndpoints.LifecycleTicketCurrent(start,expiry,clock)).IsFalse();
        clock.Now=expiry.AddMinutes(-10);
        clock.Stamp=start+TimeSpan.FromMinutes(5).Ticks;
        await Assert.That(LibraryRootDraftEndpoints.LifecycleTicketCurrent(start,expiry,clock)).IsFalse();
    }

}
