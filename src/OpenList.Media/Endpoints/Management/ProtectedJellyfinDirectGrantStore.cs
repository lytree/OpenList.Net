using System.Security.Cryptography;

namespace OpenList.Media.Endpoints;

// Exact generation is part of every direct capability: re-pairing the same
// account/device/library does not resurrect any earlier playback grant.
internal sealed record ProtectedJellyfinApprovalSnapshot(ProtectedJellyfinDeviceProof Device,ProtectedJellyfinLibraryProof Library,
    string Generation,DateTimeOffset ExpiresAt);
internal sealed record ProtectedJellyfinDirectGrant(ProtectedJellyfinApprovalSnapshot Approval,ContentPlaybackBinding Binding,
    DateTimeOffset ExpiresAt,long Start);

internal sealed partial class ProtectedJellyfinDeviceGrantStore
{
    internal const int MaxDirect=64,MaxDirectPerActor=2;
    internal static readonly TimeSpan DirectLifetime=TimeSpan.FromSeconds(90);
    private readonly Dictionary<string,ProtectedJellyfinDirectGrant> direct=new(StringComparer.Ordinal);

    private ProtectedJellyfinApprovalSnapshot? ApprovalFor(ProtectedJellyfinDeviceProof device)
    {
        if(!approved.TryGetValue(device.SessionDigest,out var a)||a.Device!=device)return null;
        return new(device,a.Library,a.ReceiptDigest,a.Expiry);
    }
    internal ProtectedJellyfinApprovalSnapshot? CaptureApproval(ProtectedJellyfinDeviceProof device)
    {
        lock(gate)
        {
            var now=clock.GetUtcNow();Prune(now);
            if(!Valid(device,now))return null;
            return ApprovalFor(device);
        }
    }
    private bool ApprovalCurrent(ProtectedJellyfinApprovalSnapshot approval)=>ApprovalFor(approval.Device)==approval;
    internal bool IsApprovalCurrent(ProtectedJellyfinApprovalSnapshot approval)
    {
        lock(gate){Prune(clock.GetUtcNow());return ApprovalCurrent(approval);}
    }
    // Stale in-flight requests may neither use nor revoke a replacement
    // approval, even when its device and publication happen to be identical.
    internal bool VerifyApproval(ProtectedJellyfinApprovalSnapshot approval,ProtectedJellyfinLibraryProof current)
    {
        lock(gate)
        {
            var now=clock.GetUtcNow();Prune(now);
            if(!ApprovalCurrent(approval))return false;
            if(current==approval.Library&&Valid(current))return true;
            approved.Remove(approval.Device.SessionDigest);PruneDirect(now);
            return false;
        }
    }
    internal bool RevokeApproval(ProtectedJellyfinApprovalSnapshot approval)
    {
        lock(gate)
        {
            var now=clock.GetUtcNow();Prune(now);
            if(!ApprovalCurrent(approval))return false;
            var removed=approved.Remove(approval.Device.SessionDigest);PruneDirect(now);
            return removed;
        }
    }
    private void PruneDirect(DateTimeOffset now)
    {
        foreach(var grant in direct.Where(p=>Expired(p.Value.ExpiresAt,p.Value.Start,DirectLifetime,now)||
            !ApprovalCurrent(p.Value.Approval)).ToArray())direct.Remove(grant.Key);
    }
    private static bool DirectBindingMatches(ProtectedJellyfinApprovalSnapshot approval,ContentPlaybackBinding binding)=>
        binding.ActorId==approval.Device.ActorId&&binding.LibraryId==approval.Library.LibraryId&&
        binding.PublicationId==approval.Library.PublicationId&&binding.PublicationEvidenceDigest==approval.Library.EvidenceDigest&&
        binding.ScopeDigest==approval.Library.ScopeDigest&&binding.ItemId>0&&binding.FileId>0&&
        binding.ItemRevision>=0&&binding.FileRevision>=0&&Digest(binding.SourceEvidenceDigest)&&!binding.LargeSource;

    internal bool CanIssueDirect(ProtectedJellyfinApprovalSnapshot approval)
    {
        lock(gate)
        {
            Prune(clock.GetUtcNow());
            return ApprovalCurrent(approval)&&direct.Count<MaxDirect&&
                direct.Values.Count(g=>g.Approval.Device.ActorId==approval.Device.ActorId)<MaxDirectPerActor;
        }
    }
    internal (string Token,DateTimeOffset ExpiresAt)? IssueDirect(ProtectedJellyfinApprovalSnapshot approval,ContentPlaybackBinding binding)
    {
        lock(gate)
        {
            var now=clock.GetUtcNow();Prune(now);
            if(!ApprovalCurrent(approval)||!DirectBindingMatches(approval,binding)||direct.Count>=MaxDirect||
                direct.Values.Count(g=>g.Approval.Device.ActorId==approval.Device.ActorId)>=MaxDirectPerActor)return null;
            var token=Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            var expiry=now+DirectLifetime<approval.ExpiresAt?now+DirectLifetime:approval.ExpiresAt;
            if(expiry<=now||!direct.TryAdd(Hash(token)!,new(approval,binding,expiry,clock.GetTimestamp())))return null;
            return (token,expiry);
        }
    }
    internal ProtectedJellyfinDirectGrant? FindDirect(string? token,ProtectedJellyfinDeviceProof device,long item,long file)
    {
        var hash=Hash(token);if(hash==null)return null;
        lock(gate)
        {
            Prune(clock.GetUtcNow());
            if(!direct.TryGetValue(hash,out var grant)||grant.Approval.Device!=device||
                grant.Binding.ItemId!=item||grant.Binding.FileId!=file||!ApprovalCurrent(grant.Approval))return null;
            return grant;
        }
    }
    internal bool IsDirectCurrent(string? token,ProtectedJellyfinDirectGrant grant)=>
        FindDirect(token,grant.Approval.Device,grant.Binding.ItemId,grant.Binding.FileId)==grant;
    internal bool RevokeDirect(string? token,ProtectedJellyfinDeviceProof device)
    {
        var hash=Hash(token);if(hash==null)return false;
        lock(gate)
        {
            Prune(clock.GetUtcNow());
            return direct.TryGetValue(hash,out var grant)&&grant.Approval.Device==device&&direct.Remove(hash);
        }
    }
}
