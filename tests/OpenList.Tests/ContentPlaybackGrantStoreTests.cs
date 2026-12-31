using OpenList.Media.Endpoints;

namespace OpenList.Tests;

public sealed class ContentPlaybackGrantStoreTests
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now {get;set;}=new(2026,1,1,0,0,0,TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow()=>Now;
        internal long Stamp {get;set;}
        public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
        public override long GetTimestamp()=>Stamp;
    }
    private static ContentPlaybackBinding Binding(long actor=7,long item=11,long file=13)=>
        new(actor,3,item,file,1,2,Guid.NewGuid().ToString("N"),new('A',64),new('B',64),new('C',64));

    private static ContentPlaybackAuthProof Proof()=>new(new('D',64),new('E',64),
        new DateTime(2025,12,30,0,0,0,DateTimeKind.Utc),new DateTime(2027,1,1,0,0,0,DateTimeKind.Utc));
    private static string? Create(ContentPlaybackGrantStore store,ContentPlaybackGrantKind kind,ContentPlaybackBinding binding,TimeSpan ttl)=>
        store.Create(kind,binding,ttl,Proof(),kind==ContentPlaybackGrantKind.ManagedStream?Proof():null);

    [Test]
    public async Task Handoff_One_Use_Same_Actor_No_Stream_Reuse()
    {
        var clock=new Clock();var store=new ContentPlaybackGrantStore(clock);var binding=Binding();
        var token=Create(store,ContentPlaybackGrantKind.MpvHandoff,binding,TimeSpan.FromSeconds(60));
        await Assert.That(token).IsNotNull();
        await Assert.That(store.FindStream(token,ContentPlaybackGrantKind.ManagedStream)).IsNull();
        await Assert.That(store.ConsumeHandoff(token,8)).IsNull();
        var redeemed=store.ConsumeHandoff(token,7);
        await Assert.That(redeemed?.Binding).IsEqualTo(binding);
        await Assert.That(store.ConsumeHandoff(token,7)).IsNull();
    }

    [Test]
    public async Task Stream_Exact_Purpose_Actor_Revocation_And_Expiry()
    {
        var clock=new Clock();var store=new ContentPlaybackGrantStore(clock);
        var binding=Binding();var token=Create(store,ContentPlaybackGrantKind.ManagedStream,binding,TimeSpan.FromMinutes(5));
        await Assert.That(token).IsNotNull();
        var grant=store.FindStream(token,ContentPlaybackGrantKind.ManagedStream)!;
        await Assert.That(grant.Binding).IsEqualTo(binding);
        await Assert.That(store.FindStream(token,ContentPlaybackGrantKind.DirectStream)).IsNull();
        await Assert.That(store.FindStream(token?.ToUpperInvariant(),ContentPlaybackGrantKind.ManagedStream)).IsNull();
        await Assert.That(store.Revoke(token,8)).IsFalse();
        await Assert.That(store.IsCurrentStream(token,grant)).IsTrue();
        await Assert.That(store.Revoke(token,7)).IsTrue();
        await Assert.That(store.IsCurrentStream(token,grant)).IsFalse();
        var next=Create(store,ContentPlaybackGrantKind.ManagedStream,binding,TimeSpan.FromMinutes(5));
        clock.Now=clock.Now.AddMinutes(5);
        await Assert.That(store.FindStream(next,ContentPlaybackGrantKind.ManagedStream)).IsNull();
        await Assert.That(new ContentPlaybackGrantStore(clock).FindStream(next,ContentPlaybackGrantKind.ManagedStream)).IsNull();
    }

    [Test]
    public async Task Monotonic_Deadline_And_Global_Capacity()
    {
        var clock=new Clock();var store=new ContentPlaybackGrantStore(clock);
        var b=Binding();var token=Create(store,ContentPlaybackGrantKind.ManagedStream,b,TimeSpan.FromMinutes(1));
        clock.Now=clock.Now.AddHours(-1);clock.Stamp+=TimeSpan.FromMinutes(1).Ticks;
        await Assert.That(store.FindStream(token,ContentPlaybackGrantKind.ManagedStream)).IsNull();
        for(int i=1;i<=ContentPlaybackGrantStore.MaxGrants;i++)
            await Assert.That(Create(store,ContentPlaybackGrantKind.DirectStream,Binding(actor:i),TimeSpan.FromMinutes(1))).IsNotNull();
        await Assert.That(Create(store,ContentPlaybackGrantKind.DirectStream,Binding(actor:999),TimeSpan.FromMinutes(1))).IsNull();
        clock.Stamp+=TimeSpan.FromMinutes(1).Ticks;
        await Assert.That(Create(store,ContentPlaybackGrantKind.DirectStream,Binding(actor:999),TimeSpan.FromMinutes(1))).IsNotNull();
    }

    [Test]
    public async Task Generated_Transcode_Is_Purpose_Bound_Immutable_And_Bounded()
    {
        var clock=new Clock();using var store=new ContentPlaybackGrantStore(clock);var b=Binding();
        byte[] bytes=[1,2,3,4];
        var ttl=TimeSpan.FromMinutes(5);
        await Assert.That(store.Create(ContentPlaybackGrantKind.TranscodeStream,b,ttl,Proof())).IsNull();
        await Assert.That(store.Create(ContentPlaybackGrantKind.HlsStream,b,ttl,Proof())).IsNull();
        await Assert.That(store.Create(ContentPlaybackGrantKind.DirectStream,b,ttl,Proof(),generated:bytes)).IsNull();
        await Assert.That(store.Create(ContentPlaybackGrantKind.TranscodeStream,b,ttl.Add(TimeSpan.FromSeconds(1)),Proof(),generated:bytes)).IsNull();
        var token=store.Create(ContentPlaybackGrantKind.TranscodeStream,b,ttl,Proof(),generated:bytes);
        await Assert.That(token).IsNotNull();
        var grant=store.FindStream(token,ContentPlaybackGrantKind.TranscodeStream)!;
        bytes[0]=99;
        await Assert.That(grant.Generated!.Bytes.Span[0]).IsEqualTo((byte)1);
        await Assert.That(store.FindStream(token,ContentPlaybackGrantKind.DirectStream)).IsNull();
        await Assert.That(store.FindStream(token,ContentPlaybackGrantKind.ManagedStream)).IsNull();
        await Assert.That(store.FindStream(token,ContentPlaybackGrantKind.HlsStream)).IsNull();
        await Assert.That(store.ConsumeHandoff(token,b.ActorId)).IsNull();
        await Assert.That(store.CanCreateTranscode(b.ActorId)).IsFalse();
        await Assert.That(store.Create(ContentPlaybackGrantKind.TranscodeStream,b,ttl,Proof(),generated:bytes)).IsNull();
        await Assert.That(store.Create(ContentPlaybackGrantKind.HlsStream,b,ttl,Proof(),generated:bytes)).IsNull();
        var second=store.Create(ContentPlaybackGrantKind.HlsStream,Binding(actor:8),ttl,Proof(),generated:bytes);
        await Assert.That(second).IsNotNull();
        await Assert.That(store.FindStream(second,ContentPlaybackGrantKind.HlsStream)).IsNotNull();
        await Assert.That(store.FindStream(second,ContentPlaybackGrantKind.TranscodeStream)).IsNull();
        await Assert.That(store.CanCreateTranscode(9)).IsFalse();
        await Assert.That(store.Revoke(token,8)).IsFalse();
        await Assert.That(store.Revoke(token,7)).IsTrue();
        await Assert.That(store.IsCurrentStream(token,grant)).IsFalse();
        await Assert.That(store.CanCreateTranscode(9)).IsTrue();
        clock.Stamp+=ttl.Ticks;
        await Assert.That(store.FindStream(second,ContentPlaybackGrantKind.HlsStream)).IsNull();
        await Assert.That(store.CanCreateTranscode(8)).IsTrue();
    }

    [Test]
    public async Task Capacity_Invalid_Proof_And_Deadlines_Fail_Closed()
    {
        var clock=new Clock();var store=new ContentPlaybackGrantStore(clock);
        var b=Binding();
        await Assert.That(Create(store,ContentPlaybackGrantKind.ManagedStream,b with{SourceEvidenceDigest="bad"},TimeSpan.FromMinutes(1))).IsNull();
        await Assert.That(Create(store,ContentPlaybackGrantKind.ManagedStream,b with{ActorId=0},TimeSpan.FromMinutes(1))).IsNull();
        await Assert.That(Create(store,ContentPlaybackGrantKind.MpvHandoff,b,TimeSpan.FromSeconds(61))).IsNull();
        await Assert.That(Create(store,ContentPlaybackGrantKind.DirectStream,b,TimeSpan.FromMinutes(16))).IsNull();
        for(int i=0;i<ContentPlaybackGrantStore.MaxGrantsPerActor;i++)
            await Assert.That(Create(store,ContentPlaybackGrantKind.DirectStream,b,TimeSpan.FromMinutes(1))).IsNotNull();
        await Assert.That(Create(store,ContentPlaybackGrantKind.DirectStream,b,TimeSpan.FromMinutes(1))).IsNull();
        clock.Now=clock.Now.AddMinutes(1);
        await Assert.That(Create(store,ContentPlaybackGrantKind.DirectStream,b,TimeSpan.FromMinutes(1))).IsNotNull();
    }

    [Test]
    public async Task DeviceHls_Separate_Kind_Shared_Quota_And_Approval_Generation()
    {
        var c=new Clock();
        var devices=new ProtectedJellyfinDeviceGrantStore(c);
        using var store=new ContentPlaybackGrantStore(c,devices);
        var device=ProtectedJellyfinDeviceGrantStore.Proof(new('a',64),7,new('F',64),c.Now-TimeSpan.FromMinutes(1))!;
        var lib=new ProtectedJellyfinLibraryProof(3,Guid.NewGuid().ToString("N"),new('A',64),new('B',64));
        var receipt=devices.ApproveWithReceipt(devices.Begin(device),7,device,lib)!;
        var approval=devices.CaptureApproval(device)!;
        var binding=new ContentPlaybackBinding(7,lib.LibraryId,11,13,1,2,lib.PublicationId,lib.EvidenceDigest,new('C',64),lib.ScopeDigest);
        byte[] data=[1,2,3,4];
        await Assert.That(store.Create(ContentPlaybackGrantKind.DeviceHlsStream,binding,TimeSpan.FromMinutes(1),Proof(),generated:data)).IsNull();
        await Assert.That(store.CreateDeviceHls(binding with {ActorId=8},approval,data)).IsNull();
        var token=store.CreateDeviceHls(binding,approval,data);
        await Assert.That(token).IsNotNull();
        var grant=store.FindStream(token,ContentPlaybackGrantKind.DeviceHlsStream)!;
        await Assert.That(grant.DeviceApproval).IsEqualTo(approval);
        await Assert.That(store.FindStream(token,ContentPlaybackGrantKind.HlsStream)).IsNull();
        await Assert.That(store.Revoke(token,7)).IsFalse();
        await Assert.That(store.CanCreateTranscode(7)).IsFalse();
        var web=store.Create(ContentPlaybackGrantKind.HlsStream,Binding(actor:8),TimeSpan.FromMinutes(5),Proof(),generated:data);
        await Assert.That(web).IsNotNull();
        await Assert.That(store.CanCreateTranscode(9)).IsFalse();
        await Assert.That(store.RevokeDeviceHls(token,device with{ActorId=8})).IsFalse();
        await Assert.That(devices.RevokeByReceipt(receipt,7)).IsTrue();
        await Assert.That(store.IsCurrentStream(token,grant)).IsFalse();
        await Assert.That(store.CanCreateTranscode(7)).IsTrue();
        receipt=devices.ApproveWithReceipt(devices.Begin(device),7,device,lib)!;
        var fresh=devices.CaptureApproval(device)!;
        await Assert.That(store.CreateDeviceHls(binding,approval,data)).IsNull();
        var large=store.CreateDeviceHls(binding with {LargeSource=true},fresh,data);
        await Assert.That(large).IsNotNull();
        await Assert.That(store.FindStream(token,ContentPlaybackGrantKind.DeviceHlsStream)).IsNull();
        await Assert.That(store.RevokeDeviceHls(large,device)).IsTrue();
        await Assert.That(store.CanCreateTranscode(7)).IsTrue();
    }
}
