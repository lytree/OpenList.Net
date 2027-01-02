using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace OpenList.Media.Domain;

// B2.0a: independent pure historical evidence model only. No EF mapping,
// provider, reader access, authorization, writer, restore or HTTP registration.
public sealed class StandalonePosterReaderEpoch
{
    public int Id {get;set;}=1;
    public Guid Epoch {get;set;}
    public long Revision {get;set;}=1;
    public DateTimeOffset UpdatedAt {get;set;}
}
public sealed class StandalonePosterReaderGrantEvent
{
    public long ReaderId {get;set;}
    public long LibraryId {get;set;}
    public long ItemId {get;set;}
    public long AssetRevision {get;set;}
    public string Kind {get;set;}="poster";
    public long Sequence {get;set;}
    public long? PriorSequence {get;set;}
    public string? PreviousDigest {get;set;}
    public string EventDigest {get;set;}="";
    public Guid RequestId {get;set;}
    public int Version {get;set;}=1;
    public string Action {get;set;}="";
    public long ActorId {get;set;}
    public Guid Epoch {get;set;}
    public long EpochRevision {get;set;}
    public string ScopeJson {get;set;}="";
    public string ScopeDigest {get;set;}="";
    public DateTimeOffset RecordedAt {get;set;}
}

// These immutable typed records duplicate exact binding facts deliberately.
// The actual reader must independently capture C's current text proof, and the
// poster-specific reader must independently capture the existing object/pair.
// No token, credential, text content, path, URL, source grant, or BLOB.
public sealed record StandalonePosterReaderTextGrant(long Sequence,Guid RequestId,string EventDigest,
    string RecordedScopeDigest,string CurrentScopeDigest,Guid DurableEpoch,long DurableEpochRevision,
    string HistoryShape,long HistoryRevision,string TextHistoryDigest,Guid LastProviderOperationId,
    Guid LastProviderRequestId,long LastProviderResultItemRevision,long LastProviderResultHistoryRevision,
    string LastProviderSnapshotDigest,string LastProviderSourceAlias);
public sealed record StandalonePosterReaderFirstAnchor(string SourceAlias,string ExternalId,Guid OperationId,
    Guid RequestId,long ItemRevision,long HistoryRevision,long OwnerRevision,long MembershipRevision,
    long PolicyRevision,string SnapshotDigest,string RawChainDigest);
public sealed record StandalonePosterReaderObjectBinding(Guid OperationId,Guid RequestId,long HistoricalActorId,
    long LibraryId,long ItemId,long TextRevision,long TextHistoryRevision,long OwnerRevision,long MembershipRevision,
    long PolicyRevision,string SourceAlias,string ExternalId,Guid TextOperationId,Guid TextRequestId,
    string RawChainDigest,string SnapshotDigest,long AssetRevision,string Kind,string SourceSha256,string CanonicalSha256,
    int ByteLength,int Width,int Height,int Channels,string ContentType,string PairDigest,string ObjectMetadataDigest);
public sealed record StandalonePosterReaderScope(long ReaderId,string ReaderAccountDigest,long HistoricalActorId,
    long LibraryId,DateTimeOffset LibraryCreatedAt,DateTimeOffset LibraryUpdatedAt,long ItemId,
    DateTimeOffset ItemCreatedAt,long ItemRevision,long OwnershipRevision,long MembershipRevision,long PolicyRevision,
    string PolicyDigest,int ProfileRevision,string ProfileDigest,string RootIdentityDigest,long RootVersion,
    string RootConfigurationDigest,string RootRuntimeDigest,long LibraryGrantRevision,long LibraryGrantActorId,
    DateTimeOffset LibraryGrantChangedAt,StandalonePosterReaderTextGrant TextGrant,
    StandalonePosterReaderFirstAnchor FirstPosterAnchor,StandalonePosterReaderObjectBinding Poster);

/// <summary>Pure structural integrity only. A valid ledger is not present
/// authority; every live account/ACL, text grant, object, history, epoch and
/// lease must later be independently re-read. SHA is not a signature against
/// privileged storage modification.</summary>
public static class StandalonePosterReaderEvidenceRules
{
    public const int MaximumChain=256;
    public const int MaximumScopeJson=8192;
    public const string EpochConstraint="CK_poster_reader_epoch";
    public const string EventConstraint="CK_poster_reader_event";
    public const string EpochShape=""" "Id"=1 AND "Epoch"<>'00000000-0000-0000-0000-000000000000' AND "Revision">0 """;
    public const string EventShape=""" "ReaderId">0 AND "LibraryId">0 AND "ItemId">0 AND "AssetRevision"=1 AND "Kind"='poster' AND "Sequence" BETWEEN 1 AND 256 AND "Version"=1 AND "RequestId"<>'00000000-0000-0000-0000-000000000000' AND "Epoch"<>'00000000-0000-0000-0000-000000000000' AND "EpochRevision">0 AND length("EventDigest")=64 AND length("ScopeDigest")=64 AND length("ScopeJson") BETWEEN 2 AND 8192 AND (("Sequence"=1 AND "PriorSequence" IS NULL AND "PreviousDigest" IS NULL AND "Action"='allow') OR ("Sequence">1 AND "PriorSequence" IS NOT NULL AND "PriorSequence"="Sequence"-1 AND "PreviousDigest" IS NOT NULL AND length("PreviousDigest")=64)) AND (("Action" IN ('allow','revoke') AND "ActorId">0) OR ("Action"='restore_revoke' AND "ActorId"=0)) """;

    private static bool Digest(string? s)=>s is {Length:64}&&s.All(c=>c is >= '0' and <= '9' or >= 'A' and <= 'F');
    private static bool Time(DateTimeOffset t)=>t!=default&&t.Offset==TimeSpan.Zero;
    private static bool EventTime(DateTimeOffset t)=>Time(t)&&t.UtcTicks%10==0;
    private static string Hash<T>(T value)=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    private static bool Source(string source,string id)=>id is {Length:>0 and <=128}&&
        (source=="tmdb"&&id.All(char.IsAsciiDigit)&&long.TryParse(id,NumberStyles.None,CultureInfo.InvariantCulture,out var n)&&n>0||
        source=="code"&&id.Any(char.IsAsciiLetterOrDigit)&&id.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.'));
    private static bool DistinctIds(params Guid[] ids)=>ids.All(x=>x!=Guid.Empty)&&ids.Distinct().Count()==ids.Length;
    private static Guid[] BoundIds(StandalonePosterReaderScope s)=>
        [s.TextGrant.RequestId,s.TextGrant.DurableEpoch,s.FirstPosterAnchor.OperationId,s.FirstPosterAnchor.RequestId,s.Poster.OperationId,s.Poster.RequestId];

    public static bool ValidEpoch(StandalonePosterReaderEpoch? e)=>e!=null&&e.Id==1&&e.Epoch!=Guid.Empty&&e.Revision>0&&EventTime(e.UpdatedAt);
    public static bool ValidScope(StandalonePosterReaderScope? s)
    {
        if(s==null||s.TextGrant==null||s.FirstPosterAnchor==null||s.Poster==null||s.ReaderId<=0||s.HistoricalActorId<=0||s.ReaderId==s.HistoricalActorId||
            !Digest(s.ReaderAccountDigest)||s.LibraryId<=0||s.ItemId<=0||!Time(s.LibraryCreatedAt)||!Time(s.LibraryUpdatedAt)||s.LibraryUpdatedAt<s.LibraryCreatedAt||
            !Time(s.ItemCreatedAt)||s.ItemRevision is <2 or >130||s.OwnershipRevision<=0||s.MembershipRevision<=0||s.PolicyRevision<=0||!Digest(s.PolicyDigest)||
            s.ProfileRevision<=0||!Digest(s.ProfileDigest)||!Digest(s.RootIdentityDigest)||s.RootVersion<=0||!Digest(s.RootConfigurationDigest)||!Digest(s.RootRuntimeDigest)||
            s.LibraryGrantRevision<=0||s.LibraryGrantActorId!=s.HistoricalActorId||!Time(s.LibraryGrantChangedAt))return false;
        var t=s.TextGrant;var a=s.FirstPosterAnchor;var p=s.Poster;
        // C canonical mixed history digest and B1 first raw anchor have
        // different definitions; they are never substituted for one another.
        if(t.HistoryShape!="first"||t.Sequence is <1 or >MaximumChain||t.DurableEpochRevision<=0||!Digest(t.EventDigest)||
            !Digest(t.RecordedScopeDigest)||!Digest(t.CurrentScopeDigest)||!Digest(t.TextHistoryDigest)||!Digest(t.LastProviderSnapshotDigest)||
            t.HistoryRevision!=s.ItemRevision-1||t.LastProviderResultItemRevision!=s.ItemRevision||t.LastProviderResultHistoryRevision!=t.HistoryRevision||
            a.ItemRevision!=s.ItemRevision||a.HistoryRevision!=t.HistoryRevision||a.OperationId!=t.LastProviderOperationId||a.RequestId!=t.LastProviderRequestId||
            a.SnapshotDigest!=t.LastProviderSnapshotDigest||a.SourceAlias!=t.LastProviderSourceAlias||!Source(a.SourceAlias,a.ExternalId)||
            !Digest(a.RawChainDigest)||a.RawChainDigest==t.TextHistoryDigest||a.OwnerRevision!=s.OwnershipRevision||a.MembershipRevision!=s.MembershipRevision||a.PolicyRevision!=s.PolicyRevision||
            !DistinctIds(BoundIds(s)))return false;
        return p.HistoricalActorId==s.HistoricalActorId&&p.LibraryId==s.LibraryId&&p.ItemId==s.ItemId&&p.TextRevision==a.ItemRevision&&p.TextHistoryRevision==a.HistoryRevision&&
            p.OwnerRevision==a.OwnerRevision&&p.MembershipRevision==a.MembershipRevision&&p.PolicyRevision==a.PolicyRevision&&p.SourceAlias==a.SourceAlias&&
            p.ExternalId==a.ExternalId&&p.TextOperationId==a.OperationId&&p.TextRequestId==a.RequestId&&p.RawChainDigest==a.RawChainDigest&&p.SnapshotDigest==a.SnapshotDigest&&
            p.AssetRevision==1&&p.Kind=="poster"&&p.ContentType=="image/png"&&Digest(p.SourceSha256)&&Digest(p.CanonicalSha256)&&Digest(p.PairDigest)&&Digest(p.ObjectMetadataDigest)&&
            p.ByteLength is >=57 and <=StandalonePosterEvidenceRules.MaxObjectBytes&&p.Width is >=1 and <=1024&&p.Height is >=1 and <=1024&&p.Channels is 3 or 4&&
            (long)p.Width*p.Height<=1048576&&((long)p.Width*p.Channels+1)*p.Height<=StandalonePosterEvidenceRules.MaxDecodedBytes;
    }

    public static string ScopeFingerprint(StandalonePosterReaderScope scope)=>Hash(scope);
    public static string EventFingerprint(StandalonePosterReaderGrantEvent row)=>Hash(new
    {
        row.ReaderId,row.LibraryId,row.ItemId,row.AssetRevision,row.Kind,row.Sequence,row.PriorSequence,row.PreviousDigest,
        row.RequestId,row.Version,row.Action,row.ActorId,row.Epoch,row.EpochRevision,row.ScopeJson,row.ScopeDigest,row.RecordedAt
    });
    public static StandalonePosterReaderScope? ReadScope(StandalonePosterReaderGrantEvent? row)
    {
        if(row==null||row.ScopeJson is not {Length:>=2 and <=MaximumScopeJson})return null;
        try
        {
            var value=JsonSerializer.Deserialize<StandalonePosterReaderScope>(row.ScopeJson);
            return ValidScope(value)&&value!.ReaderId==row.ReaderId&&value.LibraryId==row.LibraryId&&value.ItemId==row.ItemId&&
                value.Poster.AssetRevision==row.AssetRevision&&value.Poster.Kind==row.Kind&&JsonSerializer.Serialize(value)==row.ScopeJson&&
                ScopeFingerprint(value)==row.ScopeDigest?value:null;
        }
        catch(JsonException){return null;}
    }
    public static bool Valid(StandalonePosterReaderGrantEvent? e)
    {
        if(e==null||e.Version!=1||e.ReaderId<=0||e.LibraryId<=0||e.ItemId<=0||e.AssetRevision!=1||e.Kind!="poster"||
            e.Sequence is <1 or >MaximumChain||e.EpochRevision<=0||!EventTime(e.RecordedAt)||!Digest(e.ScopeDigest)||!Digest(e.EventDigest)||
            e.Sequence==1&&(e.PriorSequence!=null||e.PreviousDigest!=null||e.Action!="allow")||
            e.Sequence>1&&(e.PriorSequence!=e.Sequence-1||!Digest(e.PreviousDigest)))return false;
        var s=ReadScope(e);if(s==null||!DistinctIds([..BoundIds(s),e.RequestId,e.Epoch]))return false;
        return (e.Action switch {"allow"=>e.ActorId==s.HistoricalActorId,"revoke"=>e.ActorId>0,"restore_revoke"=>e.ActorId==0,_=>false})&&
            EventFingerprint(e)==e.EventDigest;
    }
    private static bool SameObjectLifetime(StandalonePosterReaderScope a,StandalonePosterReaderScope b)=>
        a.ReaderId==b.ReaderId&&a.LibraryId==b.LibraryId&&a.LibraryCreatedAt.EqualsExact(b.LibraryCreatedAt)&&a.ItemId==b.ItemId&&
        a.ItemCreatedAt.EqualsExact(b.ItemCreatedAt)&&a.FirstPosterAnchor==b.FirstPosterAnchor&&a.Poster==b.Poster;

    public static bool ValidChain(IReadOnlyList<StandalonePosterReaderGrantEvent>? rows)
    {
        if(rows==null||rows.Count is <1 or >MaximumChain||rows.Any(r=>!Valid(r)))return false;
        var ordered=rows.OrderBy(r=>r.Sequence).ToArray();var first=ordered[0];var firstScope=ReadScope(first)!;
        if(first.Sequence!=1||rows.Select(x=>x.RequestId).Distinct().Count()!=rows.Count)return false;
        var protectedIds=ordered.SelectMany(r=>BoundIds(ReadScope(r)!)).Concat(ordered.Select(r=>r.Epoch)).ToHashSet();
        if(ordered.Any(r=>protectedIds.Contains(r.RequestId)))return false;
        var seenEpochs=new HashSet<Guid>{first.Epoch};
        for(int i=1;i<ordered.Length;i++)
        {
            var p=ordered[i-1];var r=ordered[i];var s=ReadScope(r)!;
            if(!SameObjectLifetime(firstScope,s)||r.Sequence!=p.Sequence+1||r.PriorSequence!=p.Sequence||r.PreviousDigest!=p.EventDigest||
                r.RecordedAt<p.RecordedAt||r.EpochRevision<p.EpochRevision||(r.EpochRevision==p.EpochRevision)!=(r.Epoch==p.Epoch))return false;
            if(r.EpochRevision>p.EpochRevision&&!seenEpochs.Add(r.Epoch))return false; // no old epoch revival even under a larger revision
            if(r.Action=="allow")
            {if(p.Action=="allow")return false;}
            else
            {
                // Revoke copies the prior immutable authorization scope, even
                // when that previous scope is no longer current/readable.
                if(p.Action!="allow"||r.ScopeJson!=p.ScopeJson||r.ScopeDigest!=p.ScopeDigest)return false;
                if(r.Action=="restore_revoke"?r.EpochRevision<=p.EpochRevision:r.EpochRevision!=p.EpochRevision)return false;
            }
        }
        return true;
    }
}
