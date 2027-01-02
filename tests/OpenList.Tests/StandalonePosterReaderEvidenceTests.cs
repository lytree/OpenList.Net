using System.Text.Json;
using OpenList.Media.Domain;

namespace OpenList.Tests;

public sealed class StandalonePosterReaderEvidenceTests
{
    private static readonly DateTimeOffset At=new(2027,1,2,0,0,0,TimeSpan.Zero);
    private static string H(char c)=>new(c,64);
    private static StandalonePosterReaderScope Scope()
    {
        var anchor=new StandalonePosterReaderFirstAnchor("tmdb","42",Guid.NewGuid(),Guid.NewGuid(),2,1,3,4,5,H('A'),H('B'));
        var text=new StandalonePosterReaderTextGrant(1,Guid.NewGuid(),H('C'),H('D'),H('E'),Guid.NewGuid(),1,"first",1,H('F'),
            anchor.OperationId,anchor.RequestId,2,1,anchor.SnapshotDigest,anchor.SourceAlias);
        var obj=new StandalonePosterReaderObjectBinding(Guid.NewGuid(),Guid.NewGuid(),1,7,9,2,1,3,4,5,"tmdb","42",anchor.OperationId,anchor.RequestId,
            anchor.RawChainDigest,anchor.SnapshotDigest,1,"poster",H('1'),H('2'),200,8,8,3,"image/png",H('3'),H('4'));
        return new(8,H('5'),1,7,At,At.AddSeconds(1),9,At.AddSeconds(1),2,3,4,5,H('6'),1,H('7'),H('8'),1,H('9'),H('A'),1,1,At.AddSeconds(2),text,anchor,obj);
    }
    private static StandalonePosterReaderGrantEvent Event(StandalonePosterReaderScope scope,Guid epoch,long epochRevision,
        string action="allow",StandalonePosterReaderGrantEvent? prior=null,long? actor=null)
    {
        var value=new StandalonePosterReaderGrantEvent{ReaderId=scope.ReaderId,LibraryId=scope.LibraryId,ItemId=scope.ItemId,
            AssetRevision=scope.Poster.AssetRevision,Kind=scope.Poster.Kind,Sequence=prior==null?1:prior.Sequence+1,
            PriorSequence=prior?.Sequence,PreviousDigest=prior?.EventDigest,RequestId=Guid.NewGuid(),Action=action,
            ActorId=actor??(action=="restore_revoke"?0:scope.HistoricalActorId),Epoch=epoch,EpochRevision=epochRevision,
            ScopeJson=JsonSerializer.Serialize(scope),ScopeDigest=StandalonePosterReaderEvidenceRules.ScopeFingerprint(scope),
            RecordedAt=At.AddSeconds(prior==null?3:3+prior.Sequence)};
        Rehash(value);return value;
    }
    private static void Rehash(StandalonePosterReaderGrantEvent e)=>e.EventDigest=StandalonePosterReaderEvidenceRules.EventFingerprint(e);
    private static StandalonePosterReaderGrantEvent Copy(StandalonePosterReaderGrantEvent e)=>JsonSerializer.Deserialize<StandalonePosterReaderGrantEvent>(JsonSerializer.Serialize(e))!;

    [Test]
    public async Task Scope_requires_current_first_only_exact_text_grant_and_independent_object_provenance()
    {
        var s=Scope();await Assert.That(StandalonePosterReaderEvidenceRules.ValidScope(s)).IsTrue();
        var invalid=new StandalonePosterReaderScope?[]{null,s with {ReaderId=s.HistoricalActorId},s with {ReaderAccountDigest="bad"},
            s with {LibraryGrantActorId=99},s with {RootConfigurationDigest="bad"},s with {ProfileRevision=0},s with {ItemRevision=3},
            s with {TextGrant=s.TextGrant with {HistoryShape="mixed_manual"}},s with {TextGrant=s.TextGrant with {HistoryShape="second"}},
            s with {TextGrant=s.TextGrant with {HistoryRevision=2}},s with {TextGrant=s.TextGrant with {LastProviderResultItemRevision=1}},
            s with {TextGrant=s.TextGrant with {TextHistoryDigest=s.FirstPosterAnchor.RawChainDigest}},s with {TextGrant=s.TextGrant with {DurableEpoch=Guid.Empty}},
            s with {TextGrant=s.TextGrant with {RequestId=s.Poster.RequestId}},s with {TextGrant=s.TextGrant with {Sequence=257}},
            s with {FirstPosterAnchor=s.FirstPosterAnchor with {ExternalId="https://invalid.example"}},s with {FirstPosterAnchor=s.FirstPosterAnchor with {SnapshotDigest=H('0')}},
            s with {FirstPosterAnchor=s.FirstPosterAnchor with {OwnerRevision=9}},s with {Poster=s.Poster with {RawChainDigest=s.TextGrant.TextHistoryDigest}},
            s with {Poster=s.Poster with {TextOperationId=Guid.NewGuid()}},s with {Poster=s.Poster with {TextHistoryRevision=3}},
            s with {Poster=s.Poster with {AssetRevision=2}},s with {Poster=s.Poster with {Kind="backdrop"}},s with {Poster=s.Poster with {ByteLength=2097153}},
            s with {Poster=s.Poster with {Width=1024,Height=1024,Channels=4}},s with {Poster=s.Poster with {ContentType="image/jpeg"}},
            s with {Poster=s.Poster with {PairDigest="not-digest"}},s with {Poster=s.Poster with {CanonicalSha256="not-digest"}}};
        foreach(var x in invalid)await Assert.That(StandalonePosterReaderEvidenceRules.ValidScope(x)).IsFalse();
        // Explicit digest evidence contains no authorization token, title, URL,
        // storage path, source permission or bytes.
        var serialized=JsonSerializer.Serialize(s);
        foreach(var forbidden in new[]{"Token","Password","Path","Url","Overview","Title","Bytes","SourceGrant"})
            await Assert.That(serialized.Contains(forbidden,StringComparison.OrdinalIgnoreCase)).IsFalse();
        await Assert.That(serialized.Length<StandalonePosterReaderEvidenceRules.MaximumScopeJson).IsTrue();
    }

    [Test]
    public async Task Append_only_chain_allows_explicit_revocation_of_old_scope_and_later_independent_reapproval()
    {
        var scope=Scope();var epoch=Guid.NewGuid();var allow=Event(scope,epoch,1);
        var revoke=Event(scope,epoch,1,"revoke",allow,actor:2); // historic grant remains revocable after a later rightful admin change
        var sameScope=StandalonePosterReaderEvidenceRules.ReadScope(revoke);await Assert.That(sameScope).IsEqualTo(scope);
        var fresh=scope with {ReaderAccountDigest=H('0'),LibraryGrantRevision=2,TextGrant=scope.TextGrant with
            {Sequence=3,RequestId=Guid.NewGuid(),EventDigest=H('0'),RecordedScopeDigest=H('1'),CurrentScopeDigest=H('2')}};
        var allow2=Event(fresh,epoch,1,"allow",revoke);
        var rotated=Guid.NewGuid();var restoreRevoke=Event(fresh,rotated,2,"restore_revoke",allow2);
        var freshText=fresh with {TextGrant=fresh.TextGrant with {DurableEpoch=Guid.NewGuid(),DurableEpochRevision=2,Sequence=5,RequestId=Guid.NewGuid()}};
        var allow3=Event(freshText,rotated,2,"allow",restoreRevoke);
        foreach(var e in new[]{allow,revoke,allow2,restoreRevoke,allow3})await Assert.That(StandalonePosterReaderEvidenceRules.Valid(e)).IsTrue();
        await Assert.That(StandalonePosterReaderEvidenceRules.ValidChain(new[]{allow3,revoke,allow,restoreRevoke,allow2})).IsTrue();
        await Assert.That(StandalonePosterReaderEvidenceRules.ValidEpoch(new(){Epoch=epoch,Revision=1,UpdatedAt=At})).IsTrue();
        await Assert.That(StandalonePosterReaderEvidenceRules.ValidEpoch(new(){Epoch=Guid.Empty,Revision=1,UpdatedAt=At})).IsFalse();
        await Assert.That(StandalonePosterReaderEvidenceRules.ValidEpoch(new(){Epoch=epoch,Revision=0,UpdatedAt=At})).IsFalse();
        await Assert.That(StandalonePosterReaderEvidenceRules.ValidEpoch(new(){Epoch=epoch,Revision=1,UpdatedAt=At.AddTicks(1)})).IsFalse();
        var noRevoke=Event(fresh,epoch,1,"allow",allow);
        var changedRevoke=Event(fresh,epoch,1,"revoke",allow);
        var wrongObject=Event(fresh with {Poster=fresh.Poster with {CanonicalSha256=H('0')}},rotated,2,"allow",restoreRevoke);
        var badRestore=Event(scope,epoch,1,"restore_revoke",allow);
        var ordinaryEpochChange=Event(scope,rotated,2,"revoke",allow);
        foreach(var chain in new IReadOnlyList<StandalonePosterReaderGrantEvent>[] {new[]{allow,noRevoke},new[]{allow,changedRevoke},new[]{allow,badRestore},new[]{allow,ordinaryEpochChange},
            new[]{allow,revoke,allow2,restoreRevoke,wrongObject}})await Assert.That(StandalonePosterReaderEvidenceRules.ValidChain(chain)).IsFalse();
        var restoreAgain=Event(freshText,epoch,3,"restore_revoke",allow3); // old epoch GUID never returns under larger counter
        await Assert.That(StandalonePosterReaderEvidenceRules.ValidChain(new[]{allow,revoke,allow2,restoreRevoke,allow3,restoreAgain})).IsFalse();
    }

    [Test]
    public async Task Canonical_serialization_digests_namespace_and_previous_chain_reject_tampering()
    {
        var s=Scope();var epoch=Guid.NewGuid();var allow=Event(s,epoch,1);await Assert.That(StandalonePosterReaderEvidenceRules.ReadScope(allow)).IsEqualTo(s);
        var extra=Copy(allow);extra.ScopeJson=extra.ScopeJson.Insert(1,"\"Unexpected\":true,");Rehash(extra);
        var duplicate=Copy(allow);duplicate.ScopeJson=duplicate.ScopeJson.Insert(1,"\"ReaderId\":8,");Rehash(duplicate);
        var noncanonical=Copy(allow);noncanonical.ScopeJson=" "+noncanonical.ScopeJson;Rehash(noncanonical);
        var scopeHash=Copy(allow);scopeHash.ScopeDigest=H('0');Rehash(scopeHash);
        var eventHash=Copy(allow);eventHash.EventDigest=H('0');
        var time=Copy(allow);time.RecordedAt=time.RecordedAt.AddTicks(1);Rehash(time);
        var foreign=Copy(allow);foreign.ReaderId=98;Rehash(foreign);
        var cross=Copy(allow);cross.RequestId=s.Poster.OperationId;Rehash(cross);
        var crossEpoch=Copy(allow);crossEpoch.Epoch=s.TextGrant.DurableEpoch;Rehash(crossEpoch);
        var wrongActor=Copy(allow);wrongActor.ActorId=s.ReaderId;Rehash(wrongActor);
        foreach(var invalid in new[]{extra,duplicate,noncanonical,scopeHash,eventHash,time,foreign,cross,crossEpoch,wrongActor})await Assert.That(StandalonePosterReaderEvidenceRules.Valid(invalid)).IsFalse();
        var revoke=Event(s,epoch,1,"revoke",allow);var broken=Copy(revoke);broken.PreviousDigest=H('0');Rehash(broken);
        var leap=Copy(revoke);leap.Sequence=3;leap.PriorSequence=2;Rehash(leap);
        var duplicateRequest=Copy(revoke);duplicateRequest.RequestId=allow.RequestId;Rehash(duplicateRequest);
        foreach(var invalid in new[]{broken,leap,duplicateRequest})await Assert.That(StandalonePosterReaderEvidenceRules.ValidChain(new[]{allow,invalid})).IsFalse();
        // Cross-chain namespace collision: an earlier reader request cannot be
        // repurposed as a later independent text grant request.
        var crossScope=s with {TextGrant=s.TextGrant with {Sequence=3,RequestId=allow.RequestId}};
        var crossAllow=Event(crossScope,epoch,1,"allow",revoke);await Assert.That(StandalonePosterReaderEvidenceRules.Valid(crossAllow)).IsTrue();
        await Assert.That(StandalonePosterReaderEvidenceRules.ValidChain(new[]{allow,revoke,crossAllow})).IsFalse();
    }

    [Test]
    public async Task Bounded_historical_chain_and_immutable_object_identity_are_not_live_permission()
    {
        var s=Scope();var epoch=Guid.NewGuid();var rows=new List<StandalonePosterReaderGrantEvent>();
        for(int i=0;i<StandalonePosterReaderEvidenceRules.MaximumChain;i++)rows.Add(Event(s,epoch,1,i%2==0?"allow":"revoke",rows.LastOrDefault()));
        await Assert.That(StandalonePosterReaderEvidenceRules.ValidChain(rows)).IsTrue();
        var limit=Event(s,epoch,1,"allow",rows[^1]);await Assert.That(limit.Sequence).IsEqualTo(257L);
        await Assert.That(StandalonePosterReaderEvidenceRules.Valid(limit)).IsFalse();rows.Add(limit);
        await Assert.That(StandalonePosterReaderEvidenceRules.ValidChain(rows)).IsFalse();await Assert.That(StandalonePosterReaderEvidenceRules.ValidChain([])).IsFalse();
        var allow=Event(s,epoch,1);var revoke=Event(s,epoch,1,"revoke",allow);
        var swapped=s with {ItemCreatedAt=s.ItemCreatedAt.AddSeconds(1)};var allowAgain=Event(swapped,epoch,1,"allow",revoke);
        await Assert.That(StandalonePosterReaderEvidenceRules.Valid(allowAgain)).IsTrue();await Assert.That(StandalonePosterReaderEvidenceRules.ValidChain(new[]{allow,revoke,allowAgain})).IsFalse();
        // A well-formed chain only establishes integrity. These rules have no
        // method receiving a reader JWT, live grant, database or image bytes.
        await Assert.That(typeof(StandalonePosterReaderScope).GetProperties().All(p=>p.PropertyType!=typeof(byte[]))).IsTrue();
    }
}
