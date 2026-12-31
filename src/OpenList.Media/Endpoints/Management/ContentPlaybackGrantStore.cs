using System.Security.Cryptography;

namespace OpenList.Media.Endpoints;

// These are capability *records*, not authorization decisions. Every use must
// re-evaluate the current publication, file and actor, and compare the captured
// scope/evidence. Never place a general user bearer token or path in a grant.
internal enum ContentPlaybackGrantKind { MpvHandoff, ManagedStream, DirectStream, TranscodeStream, HlsStream, DeviceHlsStream }
internal sealed record ContentPlaybackBinding(long ActorId,long LibraryId,long ItemId,long FileId,long ItemRevision,long FileRevision,
    string PublicationId,string PublicationEvidenceDigest,string SourceEvidenceDigest,string ScopeDigest,bool LargeSource=false);
internal sealed record ContentPlaybackAuthProof(string TokenDigest,string ActorDigest,DateTime ValidFromUtc,DateTime ValidToUtc);
internal sealed record ContentGeneratedTranscode(ReadOnlyMemory<byte> Bytes,string Digest);
internal sealed record ContentPlaybackGrant(ContentPlaybackGrantKind Kind,ContentPlaybackBinding Binding,ContentPlaybackAuthProof Session,
    ContentPlaybackAuthProof? Origin,DateTimeOffset ExpiresAt,long CreatedStamp,TimeSpan Lifetime,ContentGeneratedTranscode? Generated=null,ProtectedJellyfinApprovalSnapshot? DeviceApproval=null);

// Bounded process-local capability registry. Restart and a fresh server
// instance cannot recreate any old grant, and nothing is stored in a backup.
internal sealed class ContentPlaybackGrantStore(TimeProvider clock,ProtectedJellyfinDeviceGrantStore? deviceStore=null):IDisposable
{
    internal const int MaxGrants=128, MaxGrantsPerActor=4, MaxTranscodes=2;
    private readonly object _gate=new();
    private readonly Dictionary<string,ContentPlaybackGrant> _grants=new(StringComparer.Ordinal);
    private ITimer? _purgeTimer;
    private bool _disposed;

    public void Dispose()
    {
        lock(_gate){_disposed=true;_purgeTimer?.Dispose();_purgeTimer=null;_grants.Clear();}
    }

    internal static bool GeneratedKind(ContentPlaybackGrantKind kind)=>kind is ContentPlaybackGrantKind.TranscodeStream or ContentPlaybackGrantKind.HlsStream or ContentPlaybackGrantKind.DeviceHlsStream;
    private bool TranscodeSlot(long actor)=>
        _grants.Values.Count(g=>GeneratedKind(g.Kind))<MaxTranscodes&&
        !_grants.Values.Any(g=>GeneratedKind(g.Kind)&&g.Binding.ActorId==actor)&&
        _grants.Count<MaxGrants&&_grants.Values.Count(g=>g.Binding.ActorId==actor)<MaxGrantsPerActor;
    internal bool CanCreateTranscode(long actor)
    {
        if(actor<=0)return false;
        lock(_gate){Prune(clock.GetUtcNow());return !_disposed&&TranscodeSlot(actor);}
    }

    private static bool ValidDigest(string s)=>s is {Length:64}&&s.All(Uri.IsHexDigit);
    private static bool ValidBinding(ContentPlaybackBinding b)=>b.ActorId>0&&b.LibraryId>0&&b.ItemId>0&&b.FileId>0&&
        b.ItemRevision>=0&&b.FileRevision>=0&&Guid.TryParseExact(b.PublicationId,"N",out _)&&
        ValidDigest(b.PublicationEvidenceDigest)&&ValidDigest(b.SourceEvidenceDigest)&&ValidDigest(b.ScopeDigest);
    private static string? HashToken(string? token)
    {
        if(token is not {Length:64}||token.Any(c=>!(c is >= '0' and <= '9' or >= 'a' and <= 'f')))return null;
        return Convert.ToHexString(SHA256.HashData(Convert.FromHexString(token)));
    }
    private void Prune(DateTimeOffset now)
    {
        var stamp=clock.GetTimestamp();
        foreach(var pair in _grants.Where(g=>g.Value.ExpiresAt<=now||
            clock.GetElapsedTime(g.Value.CreatedStamp,stamp)>=g.Value.Lifetime||stamp<g.Value.CreatedStamp||g.Value.DeviceApproval!=null&&(deviceStore==null||!deviceStore.IsApprovalCurrent(g.Value.DeviceApproval))).ToArray())
            _grants.Remove(pair.Key);
    }

    private static bool ValidProof(ContentPlaybackAuthProof p,DateTimeOffset now)=>
        p!=null&&ValidDigest(p.TokenDigest)&&ValidDigest(p.ActorDigest)&&
        p.ValidFromUtc.Kind==DateTimeKind.Utc&&p.ValidToUtc.Kind==DateTimeKind.Utc&&
        p.ValidFromUtc<=now.UtcDateTime&&p.ValidToUtc>now.UtcDateTime;

    internal string? Create(ContentPlaybackGrantKind kind,ContentPlaybackBinding binding,TimeSpan ttl,
        ContentPlaybackAuthProof session,ContentPlaybackAuthProof? origin=null,byte[]? generated=null)
        =>kind==ContentPlaybackGrantKind.DeviceHlsStream?null:CreateCore(kind,binding,ttl,session,origin,generated,null);

    internal string? CreateDeviceHls(ContentPlaybackBinding binding,ProtectedJellyfinApprovalSnapshot approval,byte[] generated)
    {
        if(deviceStore==null||!deviceStore.IsApprovalCurrent(approval)||binding.ActorId!=approval.Device.ActorId||
            binding.LibraryId!=approval.Library.LibraryId||binding.PublicationId!=approval.Library.PublicationId||
            binding.PublicationEvidenceDigest!=approval.Library.EvidenceDigest||binding.ScopeDigest!=approval.Library.ScopeDigest)return null;
        var proof=new ContentPlaybackAuthProof(approval.Device.SessionDigest,approval.Device.AccountStamp,
            approval.Device.SignedInAt.UtcDateTime,approval.ExpiresAt.UtcDateTime);
        return CreateCore(ContentPlaybackGrantKind.DeviceHlsStream,binding,TimeSpan.FromMinutes(5),proof,null,generated,approval);
    }
    private string? CreateCore(ContentPlaybackGrantKind kind,ContentPlaybackBinding binding,TimeSpan ttl,
        ContentPlaybackAuthProof session,ContentPlaybackAuthProof? origin,byte[]? generated,ProtectedJellyfinApprovalSnapshot? deviceApproval)
    {
        if(!Enum.IsDefined(kind)||!ValidBinding(binding)||binding.LargeSource&&kind is not (ContentPlaybackGrantKind.HlsStream or ContentPlaybackGrantKind.DeviceHlsStream)||ttl<=TimeSpan.Zero||
            ttl>(kind==ContentPlaybackGrantKind.MpvHandoff?TimeSpan.FromSeconds(60):
                GeneratedKind(kind)?TimeSpan.FromMinutes(5):TimeSpan.FromMinutes(15))||
            GeneratedKind(kind)!=(generated!=null)||
            generated!=null&&(generated.Length==0||generated.Length>LibraryRootDraftEndpoints.ProtectedTranscodeMaxOutput))return null;
        lock(_gate)
        {
            var now=clock.GetUtcNow();Prune(now);
            if(_disposed||!ValidProof(session,now)||(kind==ContentPlaybackGrantKind.DeviceHlsStream)!=(deviceApproval!=null)||deviceApproval!=null&&(deviceStore==null||!deviceStore.IsApprovalCurrent(deviceApproval))||(kind==ContentPlaybackGrantKind.ManagedStream)!=(origin!=null)||
                origin!=null&&(!ValidProof(origin,now)||origin.ActorDigest!=session.ActorDigest))return null;
            var expiry=now+ttl;
            if(session.ValidToUtc<expiry.UtcDateTime)expiry=new DateTimeOffset(session.ValidToUtc);
            if(origin!=null&&origin.ValidToUtc<expiry.UtcDateTime)expiry=new DateTimeOffset(origin.ValidToUtc);
            if(expiry<=now)return null;
            if(_grants.Count>=MaxGrants||_grants.Values.Count(g=>g.Binding.ActorId==binding.ActorId)>=MaxGrantsPerActor||
                generated!=null&&!TranscodeSlot(binding.ActorId))return null;
            ContentGeneratedTranscode? output=null;
            if(generated!=null)
            {
                // Make an owned immutable snapshot; never trust the producer's
                // mutable array. No shared cache, filesystem or backup.
                var bytes=generated.ToArray();
                output=new(bytes,Convert.ToHexString(SHA256.HashData(bytes)));
                _purgeTimer??=clock.CreateTimer(_=>{lock(_gate){if(!_disposed)Prune(clock.GetUtcNow());}},null,
                    TimeSpan.FromSeconds(30),TimeSpan.FromSeconds(30));
            }
            for(int i=0;i<3;i++)
            {
                var bytes=RandomNumberGenerator.GetBytes(32);
                var token=Convert.ToHexStringLower(bytes);
                var hash=Convert.ToHexString(SHA256.HashData(bytes));
                if(_grants.TryAdd(hash,new(kind,binding,session,origin,expiry,clock.GetTimestamp(),expiry-now,output,deviceApproval)))return token;
            }
            return null;
        }
    }

    // A handoff is redeemed exactly once, by the same authenticated actor.
    // Even somebody with the code cannot consume the wrong actor's grant.
    internal ContentPlaybackGrant? ConsumeHandoff(string? token,long actor)
    {
        var hash=HashToken(token);
        if(hash==null||actor<=0)return null;
        lock(_gate)
        {
            Prune(clock.GetUtcNow());
            if(!_grants.TryGetValue(hash,out var grant)||grant.Kind!=ContentPlaybackGrantKind.MpvHandoff||
                grant.Binding.ActorId!=actor)return null;
            _grants.Remove(hash);
            return grant;
        }
    }

    // Lookup never confers rights by itself. The streaming endpoint must
    // recheck current ACL/evidence, then ensure this exact grant still exists.
    internal ContentPlaybackGrant? FindStream(string? token,ContentPlaybackGrantKind expectedKind)
    {
        if(expectedKind is not (ContentPlaybackGrantKind.ManagedStream or ContentPlaybackGrantKind.DirectStream or ContentPlaybackGrantKind.TranscodeStream or ContentPlaybackGrantKind.HlsStream or ContentPlaybackGrantKind.DeviceHlsStream))return null;
        var hash=HashToken(token);if(hash==null)return null;
        lock(_gate)
        {
            Prune(clock.GetUtcNow());
            return _grants.TryGetValue(hash,out var grant)&&grant.Kind==expectedKind?grant:null;
        }
    }

    internal bool IsCurrentStream(string? token,ContentPlaybackGrant prior)=>
        FindStream(token,prior.Kind)==prior;

    // Only after a durable lifecycle commit under the exclusive root lease.
    // The epoch is the authority; this frees memory/decoder quotas immediately.
    internal void RevokeLibrary(long library)
    {
        if(library<=0)return;
        lock(_gate)
        {
            foreach(var pair in _grants.Where(g=>g.Value.Binding.LibraryId==library).ToArray())
                _grants.Remove(pair.Key);
        }
    }

    internal bool Revoke(string? token,long actor)
    {
        var hash=HashToken(token);if(hash==null||actor<=0)return false;
        lock(_gate)
        {
            Prune(clock.GetUtcNow());
            return _grants.TryGetValue(hash,out var grant)&&grant.Binding.ActorId==actor&&grant.Kind!=ContentPlaybackGrantKind.DeviceHlsStream&&_grants.Remove(hash);
        }
    }
    internal bool RevokeDeviceHls(string? token,ProtectedJellyfinDeviceProof device)
    {
        var hash=HashToken(token);if(hash==null)return false;
        lock(_gate)
        {
            Prune(clock.GetUtcNow());
            return _grants.TryGetValue(hash,out var grant)&&grant.Kind==ContentPlaybackGrantKind.DeviceHlsStream&&
                grant.DeviceApproval?.Device==device&&_grants.Remove(hash);
        }
    }
}
