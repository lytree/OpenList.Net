using System.Data.Common;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using OpenList.Media.Domain;
using OpenList.Media.Endpoints;

namespace OpenList.Tests;

public sealed partial class StandaloneProviderContinuationAtomicApplyTests
{
    private sealed class B2MetadataProbe : DbCommandInterceptor
    {
        internal bool Armed;
        internal int LengthReaders,RawBytesReaders;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData,InterceptionResult<DbDataReader> result,CancellationToken cancellationToken=default)
        {
            var sql=command.CommandText;
            if(Armed&&sql.Contains("standalone_poster_objects",StringComparison.OrdinalIgnoreCase)&&sql.Contains("\"Bytes\""))
            {
                var remainder=Regex.Replace(sql,@"(?:octet_)?length\s*\([^)]*?""Bytes""\s*\)","",RegexOptions.IgnoreCase);
                if(remainder!=sql)LengthReaders++;
                if(remainder.Contains("\"Bytes\""))RawBytesReaders++;
            }
            return base.ReaderExecutingAsync(command,eventData,result,cancellationToken);
        }
    }
    private sealed class B2PosterFake : IStandalonePosterSyntheticTransport
    {
        internal int Fetches;
        private readonly Guid id=Guid.NewGuid();
        private readonly byte[] bytes=StandalonePosterPngVerifierTests.SyntheticRgbPoster();
        public Task<StandalonePosterDescriptor?> DescribeAsync(StandalonePosterDescriptorQuery q,CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<StandalonePosterDescriptor?>(new(id,q,new string('A',64)));
        }
        public Task<StandalonePosterSyntheticBuffer?> FetchSyntheticAsync(StandalonePosterDescriptor d,CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();Fetches++;
            return Task.FromResult<StandalonePosterSyntheticBuffer?>(new(d,"image/png",Convert.ToHexString(SHA256.HashData(bytes)),bytes));
        }
    }
    private static async Task B2SeedPoster(ReaderWriterFixture f)
    {
        var host=Host();var http=f.AdminHttp;var runtime=new StandalonePosterRuntime(true,1);
        var capture=new StandalonePosterAuthorityCapture(runtime,http,f.Db,f.Mount,f.Gate,()=>host);
        var journal=new StandalonePosterIntentJournal(new(true,1),runtime,http,f.Db,f.Mount,f.Gate,()=>host,f.Clock);
        var writer=new StandalonePosterAtomicApply(new(true,1),runtime,http,f.Db,f.Mount,f.Gate,()=>host,f.Clock);
        var fake=new B2PosterFake();var pipeline=new StandalonePosterPipeline(runtime,capture,fake,f.Clock);
        var item=await f.Db.MediaItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(i=>i.Id==f.Ids.Item);
        var preview=await pipeline.PrepareAsync(new(f.Ids.Library,f.Ids.Item,item.Revision,1,"tmdb","poster"));
        await Assert.That(preview).IsNotNull();
        await Assert.That(await pipeline.ConfirmAndApplyIsolatedAsync(preview!,new(preview!.Nonce,preview.Descriptor.Id,"poster",true),
            Guid.NewGuid(),journal,writer)).IsNotNull();
        await Assert.That(fake.Fetches).IsEqualTo(1);f.Db.ChangeTracker.Clear();
    }
    private static StandalonePosterReaderTarget B2Target(ReaderWriterFixture f)=>new(f.Who.Id,f.Ids.Library,f.Ids.Item,1,"poster");
    private static StandaloneWorkEndpoints.StandalonePosterReaderScopeCapture B2Capture(ReaderWriterFixture f,bool enabled=true)=>
        new(new(enabled,1),TextReaderEnabled,f.AdminHttp,f.Db,f.Mount,f.Gate);

    [Test]
    public async Task Poster_reader_scope_real_current_first_provider_and_separate_C_target_metadata_only()
    {
        var probe=new B2MetadataProbe();
        await using var f=await ReaderWriterFixture.Open(probe);
        var capture=B2Capture(f);var target=B2Target(f);
        // No target grants, then only library ACL, then independent text grant:
        // none authorize a poster without a real applied poster object.
        await Assert.That(await capture.CaptureAsync(target)).IsNull();
        await LibraryReaderGrant(f.Admin,f.Who.Id,f.Ids.Library);
        await Assert.That(await capture.CaptureAsync(target)).IsNull();
        await Allow(f);
        await Assert.That(await capture.CaptureAsync(target)).IsNull();
        await B2SeedPoster(f);
        probe.Armed=true;
        await Assert.That(await B2Capture(f,false).CaptureAsync(target)).IsNull();
        await Assert.That(await capture.CaptureAsync(target with {AssetRevision=2})).IsNull();
        await Assert.That(await capture.CaptureAsync(target with {Kind="backdrop"})).IsNull();
        await Assert.That(await capture.CaptureAsync(target with {ReaderId=1})).IsNull();
        var reader=new StandaloneWorkEndpoints.StandalonePosterReaderScopeCapture(new(true,1),TextReaderEnabled,
            f.ReaderContext,f.Db,f.Mount,f.Gate);
        await Assert.That(await reader.CaptureAsync(target)).IsNull();
        var proof=await capture.CaptureAsync(target);
        await Assert.That(proof).IsNotNull();
        await Assert.That(proof!.Scope.ReaderId).IsEqualTo(f.Who.Id);
        await Assert.That(proof.Scope.TextGrant.RequestId).IsEqualTo(proof.TextReview.Binding.GrantRequestId);
        await Assert.That(proof.Scope.FirstPosterAnchor.RawChainDigest).IsNotEqualTo(proof.Scope.TextGrant.TextHistoryDigest);
        await Assert.That(proof.Scope.Poster.RawChainDigest).IsEqualTo(proof.Scope.FirstPosterAnchor.RawChainDigest);
        await Assert.That(proof.Chain.LastSequence).IsEqualTo(0);
        await Assert.That(proof.Chain.Epoch).IsNull();
        await Assert.That(probe.LengthReaders>0&&probe.RawBytesReaders==0).IsTrue();
        await Assert.That(await f.Db.Set<StandalonePosterReaderGrantEvent>().AnyAsync()).IsFalse();
        await Assert.That(await f.Db.Set<StandalonePosterReaderEpoch>().AnyAsync()).IsFalse();
        await ReaderAction(f,f.Target,"revoke",1);
        await Assert.That(await capture.CaptureAsync(target)).IsNull();
    }

    [Test]
    public async Task Poster_reader_scope_real_mismatching_object_metadata_fails_closed()
    {
        var probe=new B2MetadataProbe();
        await using var f=await ReaderWriterFixture.Open(probe);
        await LibraryReaderGrant(f.Admin,f.Who.Id,f.Ids.Library);await Allow(f);await B2SeedPoster(f);
        var capture=B2Capture(f);var target=B2Target(f);
        probe.Armed=true;
        await Assert.That(await capture.CaptureAsync(target)).IsNotNull();
        // Same-length digest substitution changes only isolated fixture
        // metadata, and must fail expected terminal/object equality.
        var changed=new string('D',64);
        await f.Db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "x_standalone_poster_objects" SET "CanonicalSha256"={changed} WHERE "ItemId"={target.ItemId};""");
        await Assert.That(await capture.CaptureAsync(target)).IsNull();
        await Assert.That(probe.LengthReaders>0&&probe.RawBytesReaders==0).IsTrue();
        await Assert.That(await f.Db.Set<StandalonePosterReaderGrantEvent>().AnyAsync()).IsFalse();
        await Assert.That(await f.Db.Set<StandalonePosterReaderEpoch>().AnyAsync()).IsFalse();
    }

    [Test]
    public async Task Poster_reader_scope_real_independent_epoch_collision_not_scope_reference()
    {
        await using var f=await ReaderWriterFixture.Open();
        await LibraryReaderGrant(f.Admin,f.Who.Id,f.Ids.Library);await Allow(f);await B2SeedPoster(f);
        var capture=B2Capture(f);var target=B2Target(f);
        var review=await capture.CaptureAsync(target);await Assert.That(review).IsNotNull();
        var c=await f.Db.Set<StandaloneProviderTextReaderEpoch>().AsNoTracking().SingleAsync();
        // A deliberately forged synthetic new ledger singleton collides
        // with the actual independent C namespace, not its legal reference
        // in the B2 scope record. Capture must reject it without any grant.
        f.Db.Add(new StandalonePosterReaderEpoch{Epoch=c.Epoch,UpdatedAt=c.UpdatedAt});
        await f.Db.SaveChangesAsync();f.Db.ChangeTracker.Clear();
        await Assert.That(await capture.CaptureAsync(target)).IsNull();
        await Assert.That(await f.Db.Set<StandalonePosterReaderGrantEvent>().AnyAsync()).IsFalse();
        await Assert.That(await f.Db.Set<StandaloneProviderTextReaderGrantEvent>().CountAsync()).IsEqualTo(1);
    }
}

