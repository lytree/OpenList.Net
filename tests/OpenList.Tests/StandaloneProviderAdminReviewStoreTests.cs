using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using OpenList.Media.Endpoints;

namespace OpenList.Tests;

// P3-S2a-0 pure tests. No test host, DB, provider or actual route.
public sealed class StandaloneProviderAdminReviewStoreTests
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now=new(2027,1,2,0,0,0,TimeSpan.Zero);
        internal long Stamp=100;
        public override DateTimeOffset GetUtcNow()=>Now;
        public override long GetTimestamp()=>Stamp;
        public override long TimestampFrequency=>TimeSpan.TicksPerSecond;
        internal void Advance(TimeSpan t){Now+=t;Stamp+=t.Ticks;}
    }
    private static string Digest(char c)=>new(c,64);
    private static StandaloneProviderAdminReviewIdentity Identity()=>new(
        new(1,Digest('A'),Digest('B'),Digest('C'),Guid.NewGuid()),Digest('D'),Digest('E'));
    private static StandaloneProviderAdminReviewSeed Seed(Clock clock,StandaloneProviderAdminReviewIdentity identity)
    {
        var handle=Guid.NewGuid(); var detail=new StandaloneProviderTextRow("42","Synthetic candidate","Synthetic original",2027,"Synthetic overview");
        return new(new(7,11,2,1),"tmdb",Guid.NewGuid(),handle,identity,clock.Now.AddMinutes(5),clock.Stamp,
            new[]{new StandaloneProviderAdminSearchRow(handle,"42",detail)},detail,new("Manual title",null,null,null),
            new("Manual title","Synthetic original",2027,"Synthetic overview"),
            new[]{"original_title","year","overview"},new[]{"title"});
    }
    private static StandaloneProviderAdminConfirmCommand Cmd(StandaloneProviderAdminReviewSeed s,Guid operation,params string[] fields)
        =>new(s.Scope,s.Source,operation,Guid.NewGuid(),fields);
    private static StandaloneProviderAdminReviewStore Store(Clock clock)=>new(new(true,1),clock);
    private static DefaultHttpContext Http(string method,string? json=null,string? query=null)
    {
        var h=new DefaultHttpContext();h.Request.Method=method;
        if(query!=null)h.Request.QueryString=new(query);
        if(json!=null){var bytes=Encoding.UTF8.GetBytes(json);h.Request.ContentType="application/json";h.Request.ContentLength=bytes.Length;h.Request.Body=new MemoryStream(bytes);}
        return h;
    }
    private static string Body(StandaloneProviderAdminConfirmCommand c)=>JsonSerializer.Serialize(new { expectedItemRevision=c.Scope.ItemRevision,
        expectedPolicyRevision=c.Scope.PolicyRevision,source=c.Source,operationId=c.OperationId,requestId=c.RequestId,selectedFields=c.SelectedFields});
    private static string Query(StandaloneProviderAdminConfirmCommand c)=>$"?itemRevision={c.Scope.ItemRevision}&policyRevision={c.Scope.PolicyRevision}&source={c.Source}&operationId={c.OperationId:D}&requestId={c.RequestId:D}&selectedFields={string.Join(',',c.SelectedFields)}";

    [Test]
    public async Task S2a_private_review_is_default_off_and_requires_exact_scope_shape()
    {
        var clock=new Clock();var seed=Seed(clock,Identity());
        await Assert.That(new StandaloneProviderAdminReviewStore(new(),clock).Issue(seed)).IsNull();
        await Assert.That(new StandaloneProviderAdminReviewStore(new(true,2),clock).Issue(seed)).IsNull();
        var store=Store(clock);
        await Assert.That(store.Issue(seed with {Identity=seed.Identity with {AuthorityDigest="client"}})).IsNull();
        await Assert.That(store.Issue(seed with {CandidateId=Guid.NewGuid()})).IsNull();
        await Assert.That(store.Issue(seed with {Scope=seed.Scope with {ItemRevision=0}})).IsNull();
        await Assert.That(store.Issue(seed with {Available=new[]{"title"}})).IsNull();
        await Assert.That(store.Issue(seed with {Proposed=seed.Proposed with {Title="not allowed"}})).IsNull();
        await Assert.That(store.Issue(seed with {Proposed=seed.Proposed with {Overview="https://example.test"}})).IsNull();
    }

    [Test]
    public async Task S2a_private_review_owner_consumes_once_and_foreign_session_does_not_burn()
    {
        var clock=new Clock();var identity=Identity();var seed=Seed(clock,identity);var store=Store(clock);
        var id=store.Issue(seed)!.Value;
        var cmd=Cmd(seed,id,"year","overview");
        var other=identity with {Session=identity.Session with {TokenDigest=Digest('F')}};
        await Assert.That(store.Take(cmd,other)).IsNull();
        await Assert.That(store.FindExpectation(cmd,identity.Session)).IsNull();
        var claim=store.Take(cmd,identity);
        await Assert.That(claim).IsNotNull();
        await Assert.That(claim!.OperationId).IsEqualTo(id);
        await Assert.That(claim.RequestId).IsEqualTo(cmd.RequestId);
        await Assert.That(store.Take(cmd,identity)).IsNull();
        var forged=new StandaloneProviderAdminReviewStore.Claim(new object(),claim.Seed,claim.Command);
        await Assert.That(store.TakeForAdoption(forged)).IsFalse();
        await Assert.That(Store(clock).TakeForAdoption(claim)).IsFalse();
        await Assert.That(store.TakeForAdoption(claim)).IsTrue();
        await Assert.That(store.TakeForAdoption(claim)).IsFalse();
        var read=store.FindExpectation(cmd,identity.Session);
        await Assert.That(read).IsNotNull();
        await Assert.That(read!.Expected).IsEqualTo(new StandaloneProviderAdminValues("Manual title",null,2027,"Synthetic overview"));
        await Assert.That(store.FindExpectation(cmd,other.Session)).IsNull();
        await Assert.That(store.FindExpectation(cmd with {SelectedFields=new[]{"year"}},identity.Session)).IsNull();
        await Assert.That(store.FindExpectation(cmd with {RequestId=Guid.NewGuid()},identity.Session)).IsNull();
        await Assert.That(store.FindExpectation(cmd,identity.Session)).IsEqualTo(read);
    }

    [Test]
    public async Task S2a_owner_invalid_scope_host_store_and_restore_burn_review_without_revival()
    {
        var clock=new Clock();var identity=Identity();var store=Store(clock);
        foreach(var alter in new Func<StandaloneProviderAdminReviewIdentity,StandaloneProviderAdminReviewIdentity>[]{
            x=>x with {AuthorityDigest=Digest('F')}, x=>x with {HostConfigurationDigest=Digest('F')},
            x=>x with {Session=x.Session with {StoreDigest=Digest('F')}},x=>x with {Session=x.Session with {RestoreGeneration=Guid.NewGuid()}}})
        {
            var seed=Seed(clock,identity);var id=store.Issue(seed)!.Value;var cmd=Cmd(seed,id,"year");
            await Assert.That(store.Take(cmd,alter(identity))).IsNull();
            await Assert.That(store.Take(cmd,identity)).IsNull();
            await Assert.That(store.FindExpectation(cmd,identity.Session)).IsNull();
        }
        var wrong=Seed(clock,identity);var operation=store.Issue(wrong)!.Value;var original=Cmd(wrong,operation,"year");
        await Assert.That(store.Take(original with {Scope=wrong.Scope with {ItemId=999}},identity)).IsNull();
        await Assert.That(store.Take(original,identity)).IsNull();
        var invalid=Seed(clock,identity);var cmd2=Cmd(invalid,store.Issue(invalid)!.Value,"title");
        await Assert.That(store.Take(cmd2,identity)).IsNull();
        await Assert.That(store.Take(cmd2 with {SelectedFields=new[]{"year"}},identity)).IsNull();
    }

    [Test]
    public async Task S2a_expiry_utc_monotonic_original_bound_and_restarted_store_close_review()
    {
        var clock=new Clock();var identity=Identity();var store=Store(clock);var seed=Seed(clock,identity);
        await Assert.That(store.Issue(seed with {ExpiresAt=clock.Now.AddMinutes(6)})).IsNull();
        var cmd=Cmd(seed,store.Issue(seed)!.Value,"overview");var claim=store.Take(cmd,identity);
        await Assert.That(claim).IsNotNull();
        await Assert.That(Store(clock).FindExpectation(cmd,identity.Session)).IsNull();
        clock.Stamp+=TimeSpan.FromMinutes(5).Ticks;
        await Assert.That(store.TakeForAdoption(claim!)).IsFalse();
        await Assert.That(store.FindExpectation(cmd,identity.Session)).IsNull();
        clock.Stamp-=TimeSpan.FromMinutes(5).Ticks;
        await Assert.That(store.TakeForAdoption(claim!)).IsFalse();
        await Assert.That(store.FindExpectation(cmd,identity.Session)).IsNull();
        await Assert.That(store.TakeForAdoption(claim!)).IsFalse();
        await Assert.That(store.FindExpectation(cmd,identity.Session)).IsNull();
        var second=Seed(clock,identity);var cmd2=Cmd(second,store.Issue(second)!.Value,"overview");
        clock.Now+=TimeSpan.FromMinutes(5);
        await Assert.That(store.Take(cmd2,identity)).IsNull();
        clock.Now-=TimeSpan.FromMinutes(5);
        await Assert.That(store.Take(cmd2,identity)).IsNull();
        var third=Seed(clock,identity);var cmd3=Cmd(third,store.Issue(third)!.Value,"overview");
        clock.Stamp--;
        await Assert.That(store.Take(cmd3,identity)).IsNull();
    }

    [Test]
    public async Task S2a_immutable_copies_preserve_original_preview_selection_and_capacity()
    {
        var clock=new Clock();var seed=Seed(clock,Identity());var store=Store(clock);
        var id=store.Issue(seed)!.Value;
        ((string[])seed.Available)[0]="title";
        ((StandaloneProviderAdminSearchRow[])seed.Rows)[0]=new(Guid.NewGuid(),"bad",new("bad","changed",null,null,null));
        var fields=new[]{"original_title"};
        var cmd=Cmd(seed,id,fields);var claim=store.Take(cmd,seed.Identity);
        await Assert.That(claim).IsNotNull(); fields[0]="title";
        await Assert.That(claim!.Seed.Rows[0].SyntheticId).IsEqualTo("42");
        await Assert.That(claim.Command.SelectedFields.Single()).IsEqualTo("original_title");
        await Assert.That(store.TakeForAdoption(claim)).IsTrue();
        for(var i=1;i<64;i++)await Assert.That(store.Issue(Seed(clock,seed.Identity))).IsNotNull();
        await Assert.That(store.Issue(Seed(clock,seed.Identity))).IsNull();
        clock.Advance(TimeSpan.FromMinutes(5));
        await Assert.That(store.Issue(Seed(clock,seed.Identity))).IsNotNull();
    }

    [Test]
    public async Task S2a_confirm_strict_canonical_body_and_readback_get_have_same_selector()
    {
        var seed=Seed(new Clock(),Identity());var cmd=Cmd(seed,Guid.NewGuid(),"original_title","overview");
        var parsed=await StandaloneProviderAdminConfirmContracts.ConfirmBodyAsync(Http("POST",Body(cmd)),7,11);
        await Assert.That(parsed).IsNotNull();
        await Assert.That(StandaloneProviderAdminConfirmContracts.Same(cmd,parsed!)).IsTrue();
        var read=StandaloneProviderAdminConfirmContracts.ReadbackQuery(Http("GET",query:Query(cmd)),7,11);
        await Assert.That(read).IsNotNull();
        await Assert.That(StandaloneProviderAdminConfirmContracts.Same(cmd,read!)).IsTrue();
        await Assert.That(StandaloneProviderAdminConfirmContracts.ReadbackQuery(Http("POST",query:Query(cmd)),7,11)).IsNull();
        await Assert.That(await StandaloneProviderAdminConfirmContracts.ConfirmBodyAsync(Http("GET",Body(cmd)),7,11)).IsNull();
    }

    [Test]
    public async Task S2a_confirm_malformed_or_noncanonical_wire_is_not_a_command()
    {
        var seed=Seed(new Clock(),Identity());var cmd=Cmd(seed,Guid.NewGuid(),"year","overview") with {RequestId=Guid.Parse("aabbccdd-eeff-4567-8abc-def012345678")};
        var good=Body(cmd);
        foreach(var bad in new[]{good.Replace("\"expectedItemRevision\":2","\"expectedItemRevision\":2.0"),
            good.Replace("\"year\",\"overview\"","\"overview\",\"year\""),
            good.Replace("\"year\",\"overview\"","\"year\",\"year\""),
            good.Replace("\"year\",\"overview\"","\"title\""),
            good.Replace(cmd.RequestId.ToString("D"),cmd.OperationId.ToString("D")),
            good.Replace(cmd.RequestId.ToString("D"),cmd.RequestId.ToString("D").ToUpperInvariant()),
            good.Insert(1,"\"source\":\"tmdb\","),good.Insert(1,"\"candidate\":\"42\",")})
            await Assert.That(await StandaloneProviderAdminConfirmContracts.ConfirmBodyAsync(Http("POST",bad),7,11)).IsNull();
        var truncated=Http("POST",good); truncated.Request.ContentLength=good.Length+1;
        await Assert.That(await StandaloneProviderAdminConfirmContracts.ConfirmBodyAsync(truncated,7,11)).IsNull();
        var wrong=Http("POST",good);wrong.Request.ContentType="text/plain";
        await Assert.That(await StandaloneProviderAdminConfirmContracts.ConfirmBodyAsync(wrong,7,11)).IsNull();
        await Assert.That(await StandaloneProviderAdminConfirmContracts.ConfirmBodyAsync(Http("POST",good,"?extra=1"),7,11)).IsNull();
    }

    [Test]
    public async Task S2a_readback_rejects_duplicates_wrong_order_body_and_distinct_ids()
    {
        var seed=Seed(new Clock(),Identity());var cmd=Cmd(seed,Guid.NewGuid(),"year","overview");var q=Query(cmd);
        foreach(var invalid in new[]{q+"&source=tmdb",q+"&candidate=42",q.Replace("itemRevision=2","itemRevision=02"),
            q.Replace("year,overview","overview,year"),q.Replace("year,overview","title"),q.Replace("year,overview","year,year"),
            q.Replace(cmd.RequestId.ToString("D"),cmd.OperationId.ToString("D"))})
            await Assert.That(StandaloneProviderAdminConfirmContracts.ReadbackQuery(Http("GET",query:invalid),7,11)).IsNull();
        await Assert.That(StandaloneProviderAdminConfirmContracts.ReadbackQuery(Http("GET","{}",q),7,11)).IsNull();
        await Assert.That(StandaloneProviderAdminConfirmContracts.ReadbackQuery(Http("GET",query:q),0,11)).IsNull();
    }
}
