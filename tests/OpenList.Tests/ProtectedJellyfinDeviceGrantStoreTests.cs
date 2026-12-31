using OpenList.Media.Endpoints;
using Microsoft.Extensions.DependencyInjection;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class ProtectedJellyfinDeviceGrantStoreTests
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now {get;set;}=new(2026,12,31,0,0,0,TimeSpan.Zero);
        internal long Stamp {get;set;}
        public override DateTimeOffset GetUtcNow()=>Now;
        public override long GetTimestamp()=>Stamp;
        public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
    }
    private static ProtectedJellyfinDeviceProof Device(Clock c,long actor=7,char token='a')=>
        ProtectedJellyfinDeviceGrantStore.Proof(new(token,64),actor,new('F',64),c.Now-TimeSpan.FromMinutes(1))!;
    private static ProtectedJellyfinLibraryProof Library(long id=4)=>new(id,Guid.NewGuid().ToString("N"),new('A',64),new('B',64));

    [Test]
    public async Task Pairing_Exact_Actor_And_Device_And_Publication_One_Use()
    {
        var c=new Clock();var store=new ProtectedJellyfinDeviceGrantStore(c);var d=Device(c);var lib=Library();
        var pair=store.Begin(d);
        await Assert.That(pair).IsNotNull();
        await Assert.That(store.Begin(d)).IsNull();
        await Assert.That(store.InspectPending(pair,8)).IsNull();
        await Assert.That(store.InspectPending(pair,7)).IsEqualTo(d);
        await Assert.That(store.IsApproved(d,lib)).IsFalse();
        await Assert.That(store.Approve(pair,8,d,lib)).IsFalse();
        await Assert.That(store.Approve(pair,7,Device(c,7,'b'),lib)).IsFalse();
        await Assert.That(store.Approve(pair?.ToUpperInvariant(),7,d,lib)).IsFalse();
        await Assert.That(store.Approve(pair,7,d,lib)).IsTrue();
        await Assert.That(store.InspectPending(pair,7)).IsNull();
        await Assert.That(store.Approve(pair,7,d,lib)).IsFalse();
        await Assert.That(store.IsApproved(d,lib)).IsTrue();
        await Assert.That(store.IsApproved(Device(c,7,'b'),lib)).IsFalse();
        await Assert.That(store.IsApproved(d,lib with {ScopeDigest=new('C',64)})).IsFalse();
        await Assert.That(store.IsApproved(d,lib)).IsFalse();
    }

    [Test]
    public async Task Pair_And_Grant_Monotonic_Expiry_And_Revoke()
    {
        var c=new Clock();var store=new ProtectedJellyfinDeviceGrantStore(c);var d=Device(c);var lib=Library();
        var pair=store.Begin(d);c.Stamp+=ProtectedJellyfinDeviceGrantStore.PairLifetime.Ticks;
        await Assert.That(store.Approve(pair,7,d,lib)).IsFalse();
        pair=store.Begin(d);
        await Assert.That(store.Approve(pair,7,d,lib)).IsTrue();
        c.Stamp+=ProtectedJellyfinDeviceGrantStore.GrantLifetime.Ticks;
        await Assert.That(store.IsApproved(d,lib)).IsFalse();
        pair=store.Begin(d);
        await Assert.That(store.Approve(pair,7,d,lib)).IsTrue();
        await Assert.That(store.Revoke(Device(c,7,'b'))).IsFalse();
        await Assert.That(store.Revoke(d)).IsTrue();
        await Assert.That(store.IsApproved(d,lib)).IsFalse();
        pair=store.Begin(d);
        await Assert.That(store.Revoke(d)).IsTrue();
        await Assert.That(store.Approve(pair,7,d,lib)).IsFalse();
    }

    [Test]
    public async Task Invalid_Proof_And_Bounded_Pairing_Do_Not_Evict_Valid_Grant()
    {
        var c=new Clock();var store=new ProtectedJellyfinDeviceGrantStore(c);var d=Device(c);var lib=Library();
        await Assert.That(ProtectedJellyfinDeviceGrantStore.Proof("unsafe",7,new('F',64),c.Now)).IsNull();
        await Assert.That(store.Begin(d with {SignedInAt=c.Now+TimeSpan.FromSeconds(1)})).IsNull();
        var pair=store.Begin(d);var two=store.Begin(Device(c,7,'b'));
        await Assert.That(two).IsNotNull();
        await Assert.That(store.Begin(Device(c,7,'c'))).IsNull();
        await Assert.That(store.Approve(pair,7,d,lib with {EvidenceDigest="invalid"})).IsFalse();
        await Assert.That(store.Approve(pair,7,d,lib)).IsTrue();
        await Assert.That(store.Approve(two,7,Device(c,7,'b'),Library())).IsTrue();
        var three=store.Begin(Device(c,7,'c'));
        await Assert.That(store.Approve(three,7,Device(c,7,'c'),Library())).IsFalse();
        await Assert.That(store.IsApproved(d,lib)).IsTrue();
        await Assert.That(store.IsApproved(d with {AccountStamp=new('E',64)},lib)).IsFalse();
        await Assert.That(store.IsApproved(d,lib)).IsFalse();
    }

    [Test]
    public async Task Global_Capacity_Fails_Closed_Without_Expired_Or_Valid_Grant_Eviction()
    {
        var c=new Clock();var store=new ProtectedJellyfinDeviceGrantStore(c);
        string Raw(int i)=>i.ToString("x64");
        ProtectedJellyfinDeviceProof DeviceAt(int i)=>ProtectedJellyfinDeviceGrantStore.Proof(Raw(i),i,new('F',64),c.Now-TimeSpan.FromMinutes(1))!;
        var proof=Library();
        var pairs=Enumerable.Range(1,ProtectedJellyfinDeviceGrantStore.MaxPending).Select(i=>store.Begin(DeviceAt(i))).ToArray();
        await Assert.That(pairs.All(p=>p!=null)).IsTrue();
        await Assert.That(store.Begin(DeviceAt(100))).IsNull();
        for(var i=0;i<pairs.Length;i++)
            await Assert.That(store.Approve(pairs[i],i+1,DeviceAt(i+1),proof)).IsTrue();
        var extra=store.Begin(DeviceAt(100));
        await Assert.That(extra).IsNotNull();
        await Assert.That(store.Approve(extra,100,DeviceAt(100),proof)).IsFalse();
        await Assert.That(store.IsApproved(DeviceAt(1),proof)).IsTrue();
        c.Stamp+=ProtectedJellyfinDeviceGrantStore.GrantLifetime.Ticks;
        await Assert.That(store.IsApproved(DeviceAt(1),proof)).IsFalse();
        var next=store.Begin(DeviceAt(100));
        await Assert.That(store.Approve(next,100,DeviceAt(100),proof)).IsTrue();
    }

    [Test]
    public async Task Default_Runtime_Registration_Disabled_And_Grant_Store_Empty()
    {
        await using var factory=new TestWebAppFactory();
        using var client=factory.CreateClient();
        var runtime=factory.Services.GetRequiredService<ProtectedJellyfinClientRuntime>();
        await Assert.That(runtime.IsolatedEnabled).IsFalse();
        var store=factory.Services.GetRequiredService<ProtectedJellyfinDeviceGrantStore>();
        var clock=new Clock{Now=DateTimeOffset.UtcNow};
        await Assert.That(store.IsApproved(Device(clock),Library())).IsFalse();
    }

    [Test]
    public async Task Registry_Resolves_Only_Exact_Current_Session_Digest_Not_Raw_Token()
    {
        var clock=new Clock{Now=DateTimeOffset.UtcNow};
        var registry=new OpenList.Media.Services.JellyfinSessionStore();
        var d=Device(clock);
        var session=new OpenList.Media.Services.JellyfinSession(d.ActorId,d.AccountStamp,"qa","qa","untrusted","1",d.SignedInAt);
        registry.Add(new('a',64),session);
        await Assert.That(registry.TryFindByDigest(d.SessionDigest,out var current)).IsTrue();
        await Assert.That(current).IsEqualTo(session);
        await Assert.That(registry.TryFindByDigest(new string('a',64),out _)).IsFalse();
        await Assert.That(registry.TryFindByDigest(new string('B',64),out _)).IsFalse();
        await Assert.That(registry.Remove(new string('a',64))).IsTrue();
        await Assert.That(registry.TryFindByDigest(d.SessionDigest,out _)).IsFalse();
        registry.Add(new('a',64),session with {CreatedAt=DateTimeOffset.UtcNow-TimeSpan.FromDays(8)});
        await Assert.That(registry.TryFindByDigest(d.SessionDigest,out _)).IsFalse();
    }
    [Test]
    public async Task Receipt_Is_Revocation_Only_And_Concurrent_Approval_Is_One_Use()
    {
        var c=new Clock();var store=new ProtectedJellyfinDeviceGrantStore(c);var d=Device(c);var lib=Library();
        var pair=store.Begin(d);
        var approvals=await Task.WhenAll(Enumerable.Range(0,8).Select(_=>Task.Run(()=>store.ApproveWithReceipt(pair,7,d,lib))));
        await Assert.That(approvals.Count(x=>x!=null)).IsEqualTo(1);
        var receipt=approvals.Single(x=>x!=null);
        await Assert.That(receipt!=pair).IsTrue();
        await Assert.That(store.InspectPending(receipt,7)).IsNull();
        await Assert.That(store.InspectApproved(d)).IsEqualTo(lib);
        await Assert.That(store.RevokeByReceipt(receipt,8)).IsFalse();
        await Assert.That(store.IsApproved(d,lib)).IsTrue();
        await Assert.That(store.RevokeByReceipt(receipt,7)).IsTrue();
        await Assert.That(store.RevokeByReceipt(receipt,7)).IsFalse();
        await Assert.That(store.InspectApproved(d)).IsNull();
    }

    [Test]
    public async Task Direct_Exact_Device_And_Approval_Generation_No_Revival()
    {
        var c=new Clock();var store=new ProtectedJellyfinDeviceGrantStore(c);var d=Device(c);var lib=Library();
        var receipt=store.ApproveWithReceipt(store.Begin(d),7,d,lib)!;
        var approval=store.CaptureApproval(d)!;
        var binding=new ContentPlaybackBinding(d.ActorId,lib.LibraryId,19,21,1,2,lib.PublicationId,lib.EvidenceDigest,new('C',64),lib.ScopeDigest);
        await Assert.That(store.IssueDirect(approval,binding with{LargeSource=true})).IsNull();
        await Assert.That(store.IssueDirect(approval,binding with{ActorId=8})).IsNull();
        await Assert.That(store.IssueDirect(approval,binding with{ScopeDigest=new('E',64)})).IsNull();
        var issued=store.IssueDirect(approval,binding);
        await Assert.That(issued).IsNotNull();
        var token=issued!.Value.Token;
        var grant=store.FindDirect(token,d,19,21)!;
        await Assert.That(grant.Binding).IsEqualTo(binding);
        await Assert.That(store.FindDirect(token,d,19,22)).IsNull();
        await Assert.That(store.FindDirect(token,Device(c,7,'b'),19,21)).IsNull();
        await Assert.That(store.FindDirect(receipt,d,19,21)).IsNull();
        await Assert.That(store.IsDirectCurrent(token,grant)).IsTrue();
        await Assert.That(store.RevokeByReceipt(receipt,7)).IsTrue();
        await Assert.That(store.IsDirectCurrent(token,grant)).IsFalse();
        receipt=store.ApproveWithReceipt(store.Begin(d),7,d,lib)!;
        var next=store.CaptureApproval(d)!;
        await Assert.That(next.Generation==approval.Generation).IsFalse();
        await Assert.That(store.VerifyApproval(approval,lib with{ScopeDigest=new('D',64)})).IsFalse();
        await Assert.That(store.RevokeApproval(approval)).IsFalse();
        await Assert.That(store.IsApprovalCurrent(next)).IsTrue();
        await Assert.That(store.IssueDirect(approval,binding)).IsNull();
        await Assert.That(store.FindDirect(token,d,19,21)).IsNull();
        await Assert.That(store.IssueDirect(next,binding)).IsNotNull();
    }

    [Test]
    public async Task Direct_Bounded_Short_Monotonic_Lifetime_And_Revoke()
    {
        var c=new Clock();var store=new ProtectedJellyfinDeviceGrantStore(c);var d=Device(c);var lib=Library();
        await Assert.That(store.Approve(store.Begin(d),7,d,lib)).IsTrue();
        var approval=store.CaptureApproval(d)!;
        var binding=new ContentPlaybackBinding(d.ActorId,lib.LibraryId,19,21,1,2,lib.PublicationId,lib.EvidenceDigest,new('C',64),lib.ScopeDigest);
        var first=store.IssueDirect(approval,binding)!.Value;
        var second=store.IssueDirect(approval,binding with{FileId=22})!.Value;
        await Assert.That(store.IssueDirect(approval,binding with{FileId=23})).IsNull();
        await Assert.That(store.RevokeDirect(first.Token,Device(c,7,'b'))).IsFalse();
        await Assert.That(store.FindDirect(first.Token,d,19,21)).IsNotNull();
        await Assert.That(store.RevokeDirect(first.Token,d)).IsTrue();
        await Assert.That(store.FindDirect(first.Token,d,19,21)).IsNull();
        c.Stamp+=ProtectedJellyfinDeviceGrantStore.DirectLifetime.Ticks;
        await Assert.That(store.FindDirect(second.Token,d,19,22)).IsNull();
        await Assert.That(store.IsApprovalCurrent(approval)).IsTrue();
        var next=store.IssueDirect(approval,binding)!.Value;
        await Assert.That(store.IsApproved(d,lib with{ScopeDigest=new('D',64)})).IsFalse();
        await Assert.That(store.FindDirect(next.Token,d,19,21)).IsNull();
    }
}
