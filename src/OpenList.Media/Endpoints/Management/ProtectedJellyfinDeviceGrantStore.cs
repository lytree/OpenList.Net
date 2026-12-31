using System.Security.Cryptography;

namespace OpenList.Media.Endpoints;

// Not a general login or a playback grant. The only future caller of Approve
// must authenticate a separate same-account Web session, re-resolve the device
// session from the server registry, and capture the current publication proof.
internal sealed record ProtectedJellyfinClientRuntime(bool IsolatedEnabled);
internal sealed record ProtectedJellyfinDeviceProof(long ActorId,string SessionDigest,string AccountStamp,DateTimeOffset SignedInAt);
internal sealed record ProtectedJellyfinLibraryProof(long LibraryId,string PublicationId,string EvidenceDigest,string ScopeDigest);

internal sealed partial class ProtectedJellyfinDeviceGrantStore(TimeProvider clock)
{
    internal const int MaxPending=64,MaxApproved=64,MaxPerActor=2;
    internal static readonly TimeSpan PairLifetime=TimeSpan.FromMinutes(2),GrantLifetime=TimeSpan.FromMinutes(5);
    private sealed record Pending(ProtectedJellyfinDeviceProof Device,DateTimeOffset Expiry,long Start);
    private sealed record Approved(ProtectedJellyfinDeviceProof Device,ProtectedJellyfinLibraryProof Library,string ReceiptDigest,DateTimeOffset Expiry,long Start);
    private readonly object gate=new();
    private readonly Dictionary<string,Pending> pending=new(StringComparer.Ordinal);
    private readonly Dictionary<string,Approved> approved=new(StringComparer.Ordinal);
    private static bool Digest(string? s)=>s is {Length:64}&&s.All(char.IsAsciiHexDigit);
    private static string? Hash(string? token)=>token is {Length:64}&&token.All(c=>c is >= 'a' and <= 'f' or >= '0' and <= '9')
        ?Convert.ToHexString(SHA256.HashData(Convert.FromHexString(token))):null;
    internal static ProtectedJellyfinDeviceProof? Proof(string? rawDeviceToken,long actor,string stamp,DateTimeOffset signedInAt)
    {
        var hash=Hash(rawDeviceToken);
        return actor>0&&hash!=null&&Digest(stamp)&&signedInAt.Offset==TimeSpan.Zero?
            new(actor,hash,stamp,signedInAt):null;
    }
    private bool Valid(ProtectedJellyfinDeviceProof? p,DateTimeOffset now)=>
        p!=null&&p.ActorId>0&&Digest(p.SessionDigest)&&Digest(p.AccountStamp)&&
        p.SignedInAt.Offset==TimeSpan.Zero&&p.SignedInAt<=now&&now-p.SignedInAt<TimeSpan.FromDays(7);
    private static bool Valid(ProtectedJellyfinLibraryProof? p)=>p!=null&&p.LibraryId>0&&
        Guid.TryParseExact(p.PublicationId,"N",out _)&&Digest(p.EvidenceDigest)&&Digest(p.ScopeDigest);
    private bool Expired(DateTimeOffset expiry,long start,TimeSpan lifetime,DateTimeOffset now)
    {
        var stamp=clock.GetTimestamp();
        return now>=expiry||stamp<start||clock.GetElapsedTime(start,stamp)>=lifetime;
    }
    private void Prune(DateTimeOffset now)
    {
        foreach(var p in pending.Where(p=>Expired(p.Value.Expiry,p.Value.Start,PairLifetime,now)||!Valid(p.Value.Device,now)).ToArray())
            pending.Remove(p.Key);
        foreach(var p in approved.Where(p=>Expired(p.Value.Expiry,p.Value.Start,GrantLifetime,now)||!Valid(p.Value.Device,now)).ToArray())
            approved.Remove(p.Key);
        PruneDirect(now);
    }
    internal string? Begin(ProtectedJellyfinDeviceProof device)
    {
        lock(gate)
        {
            var now=clock.GetUtcNow();Prune(now);
            if(!Valid(device,now)||pending.Count>=MaxPending||
                pending.Values.Count(p=>p.Device.ActorId==device.ActorId)>=MaxPerActor||
                pending.Values.Any(p=>p.Device.SessionDigest==device.SessionDigest))return null;
            var token=Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            if(!pending.TryAdd(Hash(token)!,new(device,now+PairLifetime,clock.GetTimestamp())))return null;
            return token;
        }
    }
    // For the separately authenticated owner only. Never serialize this proof
    // to the browser or disclose a session digest. The caller must re-resolve
    // the current session from its bounded server store before approval.
    internal ProtectedJellyfinDeviceProof? InspectPending(string? challenge,long owner)
    {
        var key=Hash(challenge);if(key==null||owner<=0)return null;
        lock(gate)
        {
            Prune(clock.GetUtcNow());
            return pending.TryGetValue(key,out var p)&&p.Device.ActorId==owner?p.Device:null;
        }
    }
    // The Web caller has already authenticated the owner independently.
    // Device/Library proofs are constructed on the server, never parsed from
    // a request body. Approval cannot refresh or widen an existing grant.
    internal bool Approve(string? challenge,long owner,ProtectedJellyfinDeviceProof current,ProtectedJellyfinLibraryProof library)
        =>ApproveWithReceipt(challenge,owner,current,library)!=null;
    internal string? ApproveWithReceipt(string? challenge,long owner,ProtectedJellyfinDeviceProof current,ProtectedJellyfinLibraryProof library)
    {
        var key=Hash(challenge);if(key==null)return null;
        lock(gate)
        {
            var now=clock.GetUtcNow();Prune(now);
            if(!pending.TryGetValue(key,out var p)||p.Device.ActorId!=owner||!Valid(current,now)||
                p.Device!=current||!Valid(library))return null;
            pending.Remove(key);
            if(approved.Count>=MaxApproved||approved.Values.Count(x=>x.Device.ActorId==owner)>=MaxPerActor||
                approved.ContainsKey(current.SessionDigest))return null;
            var receipt=Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var digest=Hash(receipt)!;
            if(approved.Values.Any(a=>a.ReceiptDigest==digest))return null;
            return approved.TryAdd(current.SessionDigest,new(current,library,digest,now+GrantLifetime,clock.GetTimestamp()))?receipt:null;
        }
    }
    // A receipt allows only its separately authenticated approving account to
    // revoke this authorization; it is not a pairing or catalog credential.
    internal bool RevokeByReceipt(string? receipt,long owner)
    {
        var digest=Hash(receipt);if(digest==null||owner<=0)return false;
        lock(gate)
        {
            Prune(clock.GetUtcNow());
            var match=approved.Where(p=>p.Value.Device.ActorId==owner&&p.Value.ReceiptDigest==digest).Take(2).ToArray();
            return match.Length==1&&approved.Remove(match[0].Key);
        }
    }
    internal ProtectedJellyfinLibraryProof? InspectApproved(ProtectedJellyfinDeviceProof device)
    {
        lock(gate)
        {
            var now=clock.GetUtcNow();Prune(now);
            if(!Valid(device,now)||!approved.TryGetValue(device.SessionDigest,out var a))return null;
            if(a.Device==device)return a.Library;
            if(a.Device.ActorId==device.ActorId)approved.Remove(device.SessionDigest);
            return null;
        }
    }
    // Compare only a fresh server-side capture. An observed proof mismatch
    // irrevocably removes this exact grant, even if the old state reappears.
    internal bool IsApproved(ProtectedJellyfinDeviceProof device,ProtectedJellyfinLibraryProof current)
    {
        lock(gate)
        {
            var now=clock.GetUtcNow();Prune(now);
            if(!Valid(device,now)||!approved.TryGetValue(device.SessionDigest,out var a))return false;
            if(a.Device==device&&a.Library==current&&Valid(current))return true;
            if(a.Device.ActorId==device.ActorId)approved.Remove(device.SessionDigest);
            return false;
        }
    }
    // Only the committed lifecycle transition caller may remove all device
    // generation approvals scoped to the precise affected library.
    internal void RevokeLibrary(long library)
    {
        if(library<=0)return;
        lock(gate)
        {
            foreach(var pair in approved.Where(p=>p.Value.Library.LibraryId==library).ToArray())
                approved.Remove(pair.Key);
            PruneDirect(clock.GetUtcNow());
        }
    }

    internal bool Revoke(ProtectedJellyfinDeviceProof device)
    {
        lock(gate)
        {
            var now=clock.GetUtcNow();Prune(now);
            var removed=false;
            foreach(var p in pending.Where(p=>p.Value.Device==device).ToArray())
                removed|=pending.Remove(p.Key);
            if(approved.TryGetValue(device.SessionDigest,out var a)&&a.Device==device)
                removed|=approved.Remove(device.SessionDigest);
            return removed;
        }
    }
}
