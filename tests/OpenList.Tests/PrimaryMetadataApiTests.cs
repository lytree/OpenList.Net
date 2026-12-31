using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Services;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class PrimaryMetadataApiTests
{
    private sealed class FixtureProvider : IMetadataProvider
    {
        public string Name => "fixture";
        public int DetailCalls { get; private set; }
        public Task<bool> IsConfiguredAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<List<MetadataSearchResult>> SearchAsync(string title, int? year, MediaLibraryType type, string language, CancellationToken ct = default)
            => Task.FromResult(new List<MetadataSearchResult> {new() {Id = "synthetic-1", Title = title, Year = year}});
        public Task<MediaMetadata?> GetAsync(string providerId, MediaLibraryType type, string language, CancellationToken ct = default)
        {
            DetailCalls++;
            return Task.FromResult<MediaMetadata?>(new() { Id=providerId, Title="Provider title", Overview="Fixture details", Year=2024,
                PosterPath="fixture-poster", Rating=7 });
        }
        public Task<byte[]?> GetImageAsync(string imagePath, CancellationToken ct = default)
            => Task.FromResult<byte[]?>(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jP1sAAAAASUVORK5CYII="));
    }

    private static async Task<(long library,long item,long other)> Seed(TestWebAppFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var lib = new MediaLibrary { Name="Primary QA", Path="/qa", AutoScan=false };
        var other = new MediaLibrary { Name="Other QA", Path="/other", AutoScan=false };
        db.AddRange(lib, other); await db.SaveChangesAsync();
        var item = new MediaItem { LibraryId=lib.Id, DirectoryPath="/qa/work", Title="Manual title", Type=MediaLibraryType.Movie,
            FieldOwnersJson=MediaFieldOwners.Serialize(new Dictionary<string,string> {["title"]="manual"}), Revision=2 };
        db.Add(item); await db.SaveChangesAsync();
        db.Add(new MediaWorkOwnership { ItemId=item.Id, PrimaryLibraryId=lib.Id, Revision=1 });
        db.AddRange(new MediaLibraryItemLink {ItemId=item.Id,LibraryId=lib.Id}, new MediaLibraryItemLink {ItemId=item.Id,LibraryId=other.Id});
        await db.SaveChangesAsync();
        return (lib.Id,item.Id,other.Id);
    }

    private static async Task<JsonElement> Api(HttpClient client, string path, object? body=null, bool put=false)
    {
        using var response = body == null ? await client.GetAsync("/api/"+path)
            : put ? await client.PutAsJsonAsync("/api/"+path,body) : await client.PostAsJsonAsync("/api/"+path,body);
        await Assert.That((int)response.StatusCode).IsEqualTo(200);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).Clone();
    }

    private static async Task Login(HttpClient client)
    {
        var login = await Api(client,"auth/login",new { username="admin", password="admin" });
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",login.GetProperty("data").GetProperty("token").GetString());
    }

    [Test]
    public async Task Default_closed_in_real_host()
    {
        await using var factory = new TestWebAppFactory(false);
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback,0));
        using var admin = factory.CreateClient(); await Login(admin);
        var ids = await Seed(factory);
        var response = await Api(admin,$"media/manage/works/{ids.item}/scrape/preview",new {});
        await Assert.That(response.GetProperty("code").GetInt32()).IsEqualTo(403);
    }

    [Test]
    public async Task No_files_explicit_provider_original_image_manual_lock_and_authority_fencing()
    {
        var provider=new FixtureProvider();
        await using var factory = new TestWebAppFactory(false,s =>
        {
            s.Replace(ServiceDescriptor.Singleton(new PrimaryMetadataRuntime(true)));
            s.RemoveAll<IMetadataProvider>(); s.AddSingleton<IMetadataProvider>(provider);
        });
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback,0));
        using var admin=factory.CreateClient(); await Login(admin);
        var ids=await Seed(factory);
        var policyPath=$"media/manage/library/{ids.library}/primary-metadata-policy";
        var workPath=$"media/manage/works/{ids.item}";
        var policy=await Api(admin,policyPath,new { expectedRevision=0, mode="manual", sources=new[]{"fixture"}, language="zh-CN" },true);
        await Assert.That(policy.GetProperty("code").GetInt32()).IsEqualTo(200);
        var candidate=await Api(admin,workPath+"/scrape/preview",new { source="fixture" });
        await Assert.That(candidate.GetProperty("data").GetProperty("requiresSelection").GetBoolean()).IsTrue();
        var preview=await Api(admin,workPath+"/scrape/preview",new { source="fixture", externalId="synthetic-1" });
        await Assert.That(preview.GetProperty("code").GetInt32()).IsEqualTo(200);
        var operation=preview.GetProperty("data").GetProperty("operationId").GetGuid();
        var applied=await Api(admin,workPath+"/scrape/apply",new { operationId=operation });
        await Assert.That(applied.GetProperty("code").GetInt32()).IsEqualTo(200);
        var replay=await Api(admin,workPath+"/scrape/apply",new { operationId=operation });
        await Assert.That(replay.GetProperty("data").GetProperty("appliedRevision").GetInt32()).IsEqualTo(1);
        using (var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var item=await db.MediaItems.SingleAsync(x=>x.Id==ids.item);
            await Assert.That(item.Title).IsEqualTo("Manual title");
            await Assert.That(item.Overview).IsEqualTo("Fixture details");
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(0);
            await Assert.That(await db.Set<WorkMetadataAsset>().CountAsync()).IsEqualTo(1);
            await Assert.That(await db.Set<WorkMetadataRevision>().CountAsync()).IsEqualTo(1);
        }
        var stale=await Api(admin,workPath+"/scrape/preview",new { source="fixture", externalId="synthetic-1" });
        using (var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var owner=await db.Set<MediaWorkOwnership>().SingleAsync(x=>x.ItemId==ids.item);
            owner.PrimaryLibraryId=ids.other; owner.Revision++; await db.SaveChangesAsync();
        }
        var rejected=await Api(admin,workPath+"/scrape/apply",new {operationId=stale.GetProperty("data").GetProperty("operationId").GetGuid()});
        await Assert.That(rejected.GetProperty("code").GetInt32()).IsEqualTo(409);
        using var after=factory.Services.CreateScope();
        await Assert.That(await after.ServiceProvider.GetRequiredService<OpenListDbContext>().Set<WorkMetadataRevision>().CountAsync()).IsEqualTo(1);
    }

    private sealed class ConditionalFixture : IPrimaryMetadataConditionalWriter
    {
        public PrimaryTargetObservation Observation {get;set;}=new("missing");
        public int Writes {get;private set;}
        public bool Unknown {get;set;}
        public Task<PrimaryTargetObservation> ObserveAsync(WorkMetadataSyncTarget target,CancellationToken ct)
            =>Task.FromResult(Observation);
        public Task<PrimaryTargetObservation> WriteAsync(WorkMetadataSyncTarget target,byte[] bytes,string? expectedVersion,CancellationToken ct)
        {
            if((Observation.State=="missing" && expectedVersion!=null) || (Observation.State=="found" && (expectedVersion==null || Observation.Version!=expectedVersion)))
                return Task.FromResult(new PrimaryTargetObservation("conflict"));
            Writes++;
            Observation=new("found","version-"+Writes,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)));
            return Task.FromResult(Unknown?new PrimaryTargetObservation("unknown"):Observation);
        }
    }

    [Test]
    public async Task Conditional_sidecar_receipts_conflict_offline_and_unknown_attempt_reconciliation()
    {
        var metadata=new FixtureProvider(); var adapter=new ConditionalFixture();
        await using var factory=new TestWebAppFactory(false,s=>
        {
            s.Replace(ServiceDescriptor.Singleton(new PrimaryMetadataRuntime(true)));
            s.RemoveAll<IMetadataProvider>();s.AddSingleton<IMetadataProvider>(metadata);
            s.Replace(ServiceDescriptor.Singleton<IPrimaryMetadataConditionalWriter>(adapter));
        });
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var admin=factory.CreateClient();await Login(admin);
        var ids=await Seed(factory);var resourceId=Guid.NewGuid();
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var file=new MediaFile {ItemId=ids.item,Path="/qa/work/synthetic.mp4",Size=4,Revision=1};
            db.Add(file);await db.SaveChangesAsync();
            var unit=Guid.NewGuid();
            db.Add(new ResourceCatalogEntry {Id=resourceId,StorageId=1,StorageIdentity="fixture-storage",CurrentPath=file.Path,Availability="observed"});
            db.Add(new MediaPlaybackUnit {Id=unit,ItemId=ids.item});
            db.Add(new MediaFileResourceLink {FileId=file.Id,ItemId=ids.item,UnitId=unit,ResourceId=resourceId});
            db.Add(new MediaLibrarySourceLink {LibraryId=ids.library,ItemId=ids.item,FileId=file.Id});
            await db.SaveChangesAsync();
        }
        var policyPath=$"media/manage/library/{ids.library}/primary-metadata-policy";
        var path=$"media/manage/works/{ids.item}";
        await Assert.That((await Api(admin,policyPath,new {expectedRevision=0,mode="manual",sources=new[]{"fixture"},language="zh-CN"},true)).GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That((await Api(admin,path+"/sync/target",new {resourceId,kind="nfo"})).GetProperty("code").GetInt32()).IsEqualTo(200);
        async Task Refresh()
        {
            var p=await Api(admin,path+"/scrape/preview",new {source="fixture",externalId="synthetic-1"});
            var op=p.GetProperty("data").GetProperty("operationId").GetGuid();
            var a=await Api(admin,path+"/scrape/apply",new {operationId=op});
            await Assert.That(a.GetProperty("code").GetInt32()).IsEqualTo(200);
        }
        async Task<Guid> Newest()
        {
            var s=await Api(admin,path+"/sync");
            return s.GetProperty("data").GetProperty("receipts")[0].GetProperty("id").GetGuid();
        }
        async Task<JsonElement> Resolve(Guid receipt,string action="retry",string? v=null,string? digest=null)
        {
            var r=await Api(admin,$"media/manage/sync/{receipt}/resolve",new {action,observedVersion=v,observedDigest=digest});
            await Assert.That(r.GetProperty("code").GetInt32()).IsEqualTo(200);
            return r.GetProperty("data");
        }
        await Refresh();var first=await Newest();
        await Assert.That((await Resolve(first)).GetProperty("state").GetString()).IsEqualTo("success");
        await Assert.That(adapter.Writes).IsEqualTo(1);
        await Refresh();
        var second=await Newest();adapter.Observation=new("offline");
        await Assert.That((await Resolve(second)).GetProperty("state").GetString()).IsEqualTo("offline");
        adapter.Observation=new("found","user-change","foreign-digest");
        await Assert.That((await Resolve(second)).GetProperty("state").GetString()).IsEqualTo("conflict");
        await Assert.That(adapter.Writes).IsEqualTo(1);
        await Assert.That((await Resolve(second,"overwrite","stale","foreign-digest")).GetProperty("state").GetString()).IsEqualTo("conflict");
        adapter.Unknown=true;
        await Assert.That((await Resolve(second,"overwrite","user-change","foreign-digest")).GetProperty("state").GetString()).IsEqualTo("unknown");
        await Assert.That(adapter.Writes).IsEqualTo(2);
        await Assert.That((await Resolve(second)).GetProperty("state").GetString()).IsEqualTo("success");
        await Assert.That(adapter.Writes).IsEqualTo(2);
        await Refresh();var third=await Newest();await Refresh();
        await Assert.That((await Resolve(third)).GetProperty("state").GetString()).IsEqualTo("superseded");
        await Assert.That(adapter.Writes).IsEqualTo(2);
    }
}
