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
        public string Name {get;init;} = "fixture";
        public int DetailCalls { get; private set; }
        public bool Configured {get;set;}=true;
        public bool MatchTitle {get;set;}
        public bool EmptySearch {get;set;}
        public bool AmbiguousSearch {get;set;}
        public string Overview {get;set;}="Fixture details";
        public string? OriginalTitle {get;set;}
        public int SearchCalls {get;private set;}
        public bool MissingImage {get;set;}
        public double? Confidence {get;set;}
        public Task<bool> IsConfiguredAsync(CancellationToken ct = default) => Task.FromResult(Configured);
        public Task<List<MetadataSearchResult>> SearchAsync(string title, int? year, MediaLibraryType type, string language, CancellationToken ct = default)
            {
            SearchCalls++;
            List<MetadataSearchResult> result=EmptySearch?[]:[new(){Id="synthetic-1",Title=title,Year=year}];
            if(AmbiguousSearch)result.Add(new(){Id="synthetic-2",Title=title,Year=year});
            return Task.FromResult(result);
        }
        public Task<MediaMetadata?> GetAsync(string providerId, MediaLibraryType type, string language, CancellationToken ct = default)
        {
            DetailCalls++;
            return Task.FromResult<MediaMetadata?>(new() { Id=providerId, Title=MatchTitle?"Manual title":"Provider title", Overview=Overview, OriginalTitle=OriginalTitle, Year=2024,Confidence=Confidence,
                PosterPath="fixture-poster", Rating=7,Studio="Synthetic studio",Series="Synthetic series",Genres=["Synthetic genre"], Persons=[new(){Name="Synthetic person",Role="actor",Character="Fixture role"}] });
        }
        public Task<byte[]?> GetImageAsync(string imagePath, CancellationToken ct = default)
            => Task.FromResult<byte[]?>(MissingImage?null:Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jP1sAAAAASUVORK5CYII="));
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
        var catalog=await Api(admin,$"media/manage/library/{ids.library}/primary-metadata-policy");
        await Assert.That(catalog.GetProperty("code").GetInt32()).IsEqualTo(403);
        await Assert.That(catalog.TryGetProperty("data",out var data)&&data.ValueKind==JsonValueKind.Object&&data.TryGetProperty("sourceCatalog",out _)).IsFalse();
    }

    [Test]
    public async Task No_files_explicit_provider_original_image_manual_lock_and_authority_fencing()
    {
        var provider=new FixtureProvider();
        await using var factory = new TestWebAppFactory(false,s =>
        {
            s.Replace(ServiceDescriptor.Singleton(new PrimaryMetadataRuntime(true)));
            s.RemoveAll<IPrimaryMetadataProviderResolver>(); s.RemoveAll<IMetadataProvider>(); s.AddSingleton<IMetadataProvider>(provider);s.AddSingleton<IPrimaryMetadataProviderResolver>(new FixtureResolver(provider));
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
            await Assert.That(item.StudioId.HasValue&&item.SeriesId.HasValue).IsTrue();
            await Assert.That(await db.MediaItemPersons.CountAsync(x=>x.ItemId==item.Id)).IsEqualTo(1);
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
        public byte[]? LastBytes {get;private set;}
        public Task<PrimaryTargetObservation> ObserveAsync(WorkMetadataSyncTarget target,CancellationToken ct)
            =>Task.FromResult(Observation);
        public Task<PrimaryTargetObservation> WriteAsync(WorkMetadataSyncTarget target,byte[] bytes,string? expectedVersion,CancellationToken ct)
        {
            if((Observation.State=="missing" && expectedVersion!=null) || (Observation.State=="found" && (expectedVersion==null || Observation.Version!=expectedVersion)))
                return Task.FromResult(new PrimaryTargetObservation("conflict"));
            Writes++;
            LastBytes=bytes;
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
            s.RemoveAll<IPrimaryMetadataProviderResolver>(); s.RemoveAll<IMetadataProvider>();s.AddSingleton<IMetadataProvider>(metadata);s.AddSingleton<IPrimaryMetadataProviderResolver>(new FixtureResolver(metadata));
            s.Replace(ServiceDescriptor.Singleton<IPrimaryMetadataConditionalWriter>(adapter));
        });
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var admin=factory.CreateClient();await Login(admin);
        var ids=await Seed(factory);var resourceId=Guid.NewGuid();
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var file=new MediaFile {ItemId=ids.item,Path="/qa/work/synthetic.mp4",Size=4,Availability=MediaAvailability.Available,Revision=1};
            db.Add(file);await db.SaveChangesAsync();
            var unit=Guid.NewGuid();
            db.Add(new ResourceCatalogEntry {Id=resourceId,StorageId=1,StorageIdentity="fixture-storage",CurrentPath=file.Path,Size=file.Size,Availability="observed"});
            db.Add(new MediaPlaybackUnit {Id=unit,ItemId=ids.item});
            db.Add(new MediaFileResourceLink {FileId=file.Id,ItemId=ids.item,UnitId=unit,ResourceId=resourceId});
            db.Add(new MediaLibrarySourceLink {LibraryId=ids.library,ItemId=ids.item,FileId=file.Id});
            await db.SaveChangesAsync();
        }
        var policyPath=$"media/manage/library/{ids.library}/primary-metadata-policy";
        var path=$"media/manage/works/{ids.item}";
        await Assert.That((await Api(admin,policyPath,new {expectedRevision=0,mode="manual",sources=new[]{"fixture"},language="zh-CN"},true)).GetProperty("code").GetInt32()).IsEqualTo(200);
        async Task ChangeSource(string currentPath, MediaAvailability availability, long size)
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var file = await db.MediaFiles.SingleAsync(f => f.ItemId == ids.item);
            file.Path = currentPath; file.Availability = availability; file.Size = size;
            await db.SaveChangesAsync();
        }
        await ChangeSource("/qa/work/old.mp4", MediaAvailability.Available, 4);
        await Assert.That((await Api(admin,path+"/sync/target",new {resourceId,kind="nfo"})).GetProperty("code").GetInt32()).IsEqualTo(409);
        await ChangeSource("/qa/work/synthetic.mp4", MediaAvailability.Missing, 4);
        await Assert.That((await Api(admin,path+"/sync/target",new {resourceId,kind="nfo"})).GetProperty("code").GetInt32()).IsEqualTo(409);
        await ChangeSource("/qa/work/synthetic.mp4", MediaAvailability.Available, 5);
        await Assert.That((await Api(admin,path+"/sync/target",new {resourceId,kind="nfo"})).GetProperty("code").GetInt32()).IsEqualTo(409);
        await ChangeSource("/qa/work/synthetic.mp4", MediaAvailability.Available, 4);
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
        var nfo=System.Xml.Linq.XElement.Parse(System.Text.Encoding.UTF8.GetString(adapter.LastBytes!));
        await Assert.That(nfo.Element("title")!.Value).IsEqualTo("Manual title");
        await Assert.That(nfo.Element("studio")!.Value).IsEqualTo("Synthetic studio");
        await Assert.That(nfo.Element("actor")!.Element("name")!.Value).IsEqualTo("Synthetic person");
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var item=await db.MediaItems.SingleAsync(x=>x.Id==ids.item);
            // A primary-controlled item must not read sidecars at all, including its own
            // generated NFO. Null filesystem intentionally proves the early guard.
            await MediaLibraryScanner.ApplySidecarsAsync(null!,db,item,"/qa",["/qa/work/synthetic.nfo"],[],DateTimeOffset.UtcNow,default);
            await Assert.That(item.Overview).IsEqualTo("Fixture details");
            await Assert.That(await db.Set<WorkMetadataRevision>().CountAsync()).IsEqualTo(1);
        }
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
        await Assert.That((await Resolve(second)).GetProperty("state").GetString()).IsEqualTo("verified_content");
        await Assert.That(adapter.Writes).IsEqualTo(2);
        await Refresh();var third=await Newest();await Refresh();
        await Assert.That((await Resolve(third)).GetProperty("state").GetString()).IsEqualTo("superseded");
        await Assert.That(adapter.Writes).IsEqualTo(2);
        metadata.Overview="new fixture revision";
        await Refresh();var fifth=await Newest();
        adapter.Observation=new("found","user-change-2","foreign-digest-2");
        await Assert.That((await Resolve(fifth)).GetProperty("state").GetString()).IsEqualTo("conflict");
        await Assert.That((await Resolve(fifth,"overwrite","user-change-2","foreign-digest-2")).GetProperty("state").GetString()).IsEqualTo("unknown");
        await Assert.That(adapter.Writes).IsEqualTo(3);
        metadata.Overview="next fixture revision";
        await Refresh();var sixth=await Newest();
        var blocked=await Resolve(sixth);
        await Assert.That(blocked.GetProperty("state").GetString()).IsEqualTo("conflict");
        await Assert.That(blocked.GetProperty("error").GetString()).IsEqualTo("sync_prior_attempt_unresolved");
        await Assert.That(adapter.Writes).IsEqualTo(3);
        await Assert.That((await Resolve(fifth)).GetProperty("state").GetString()).IsEqualTo("verified_content");
        await Assert.That(adapter.Writes).IsEqualTo(3);
        // Proof of content is not authorship. The newer receipt never treats it as an
        // automatic overwrite permission, even after the older ambiguity was reconciled.
        await Assert.That((await Resolve(sixth)).GetProperty("state").GetString()).IsEqualTo("conflict");
        await Assert.That(adapter.Writes).IsEqualTo(3);
    }

    [Test]
    public async Task Real_relational_provider_migrations_and_primary_revision_application()
    {
        var pg=Environment.GetEnvironmentVariable("OPENLIST_TEST_EMPTY_POSTGRES");
        var schema="pm_"+Guid.NewGuid().ToString("N");
        var path=Path.Combine(Path.GetTempPath(),schema+".db");
        Npgsql.NpgsqlConnection? connection=null;
        try
        {
            var options=new DbContextOptionsBuilder<OpenListDbContext>();
            if(string.IsNullOrEmpty(pg)) options.UseSqlite("Data Source="+path,o=>o.MigrationsAssembly("OpenList.Migrations.Sqlite"));
            else
            {
                connection=new Npgsql.NpgsqlConnection(pg);
                await connection.OpenAsync();
                await using var create=new Npgsql.NpgsqlCommand("CREATE SCHEMA "+schema,connection);
                await create.ExecuteNonQueryAsync();
                options.UseNpgsql(new Npgsql.NpgsqlConnectionStringBuilder(pg){SearchPath=schema}.ConnectionString,
                    o=>o.MigrationsAssembly("OpenList.Migrations.Postgres"));
            }
            await using var db=new OpenListDbContext(options.Options,new OpenList.Core.Configuration.DatabaseConfig {Type=string.IsNullOrEmpty(pg)?"sqlite":"postgres"});
            await db.Database.MigrateAsync();
            var lib=new MediaLibrary {Name="PG synthetic",Path="/fixture",AutoScan=false};
            db.Add(lib);await db.SaveChangesAsync();
            var work=new MediaItem {LibraryId=lib.Id,Title="PG synthetic work",DirectoryPath="/fixture/work",Type=MediaLibraryType.Movie,Revision=1};
            db.Add(work);await db.SaveChangesAsync();
            db.Add(new MediaWorkOwnership {ItemId=work.Id,PrimaryLibraryId=lib.Id});
            db.Add(new MediaLibraryItemLink {ItemId=work.Id,LibraryId=lib.Id});
            await db.SaveChangesAsync();db.ChangeTracker.Clear();
            var service=new PrimaryMetadataService(db,TimeProvider.System,new FixtureResolver(new FixtureProvider()));
            await service.SavePolicyAsync(lib.Id,new(0,"manual",["fixture"],"en-US"),default);
            db.ChangeTracker.Clear();
            var preview=await service.PreviewAsync(work.Id,7,"synthetic-session",new("fixture","synthetic-id"),default);
            db.ChangeTracker.Clear();
            var receipt=await service.ApplyAsync(work.Id,preview.OperationId!.Value,7,"synthetic-session",default);
            await Assert.That(receipt.State).IsEqualTo("applied");
            await Assert.That(await db.Set<WorkMetadataAsset>().CountAsync()).IsEqualTo(1);
            await Assert.That(await db.Set<WorkMetadataRevision>().CountAsync()).IsEqualTo(1);
        }
        finally
        {
            if(connection!=null)
            {
                await using var drop=new Npgsql.NpgsqlCommand("DROP SCHEMA "+schema+" CASCADE",connection);
                await drop.ExecuteNonQueryAsync();await connection.DisposeAsync();
            }
            else {Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();if(File.Exists(path))File.Delete(path);}
        }
    }

    [Test]
    public async Task Real_Edge_primary_metadata_when_explicitly_requested()
    {
        var script=Environment.GetEnvironmentVariable("OPENLIST_PRIMARY_METADATA_EDGE_SCRIPT");
        if(string.IsNullOrWhiteSpace(script))return;
        if(!OperatingSystem.IsWindows()||!File.Exists(script))throw new InvalidOperationException("invalid Edge script");
        await using var factory=new TestWebAppFactory(false,s=>
        {
            s.Replace(ServiceDescriptor.Singleton(new PrimaryMetadataRuntime(true)));
            s.RemoveAll<IPrimaryMetadataProviderResolver>(); s.RemoveAll<IMetadataProvider>();s.AddSingleton<IPrimaryMetadataProviderResolver>(new FixtureResolver(new FixtureProvider(),new FixtureProvider{Name="spare",Configured=false}));
        });
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var admin=factory.CreateClient();var ids=await Seed(factory);await Login(admin);
        var address=admin.BaseAddress!;
        await Assert.That(address.IsLoopback&&address.Port!=5244).IsTrue();
        var psi=new System.Diagnostics.ProcessStartInfo("node"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,
            RedirectStandardError=true,WorkingDirectory=Path.GetDirectoryName(script)!};
        foreach(var arg in new[]{script,address.GetLeftPart(UriPartial.Authority),ids.item.ToString(),ids.library.ToString()})psi.ArgumentList.Add(arg);
        var token=admin.DefaultRequestHeaders.GetValues("Authorization").Single();
        psi.Environment["OPENLIST_PRIMARY_METADATA_EDGE_TOKEN"]=token;
        using var process=System.Diagnostics.Process.Start(psi)??throw new InvalidOperationException("Edge unavailable");
        var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try{await process.WaitForExitAsync(timeout.Token);}catch(OperationCanceledException){process.Kill(entireProcessTree:true);throw;}
        var output=(await stdout).Replace(token,"[synthetic token redacted]");Console.WriteLine(output);
        if(process.ExitCode!=0)throw new InvalidOperationException((await stderr).Replace(token,"[synthetic token redacted]"));
        await Assert.That(output.Contains("PASS actual metadata apply preserved manual title")).IsTrue();
    }

    [Test]
    public async Task Worker_opt_in_durable_claim_and_policy_cooldown()
    {
        var provider=new FixtureProvider {MatchTitle=true};
        await using var factory=new TestWebAppFactory(false,s=>
        {
            s.Replace(ServiceDescriptor.Singleton(new PrimaryMetadataRuntime(true)));
            s.RemoveAll<IPrimaryMetadataProviderResolver>(); s.RemoveAll<IMetadataProvider>();s.AddSingleton<IMetadataProvider>(provider);s.AddSingleton<IPrimaryMetadataProviderResolver>(new FixtureResolver(provider));
        });
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var admin=factory.CreateClient();var ids=await Seed(factory);await Login(admin);
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var item=await db.MediaItems.SingleAsync(x=>x.Id==ids.item);item.Year=2024;await db.SaveChangesAsync();
        }
        var p=$"media/manage/library/{ids.library}/primary-metadata-policy";
        var result=await Api(admin,p,new {expectedRevision=0,mode="automatic",sources=new[]{"fixture"},language="zh-CN"},true);
        await Assert.That(result.GetProperty("code").GetInt32()).IsEqualTo(200);
        var scopes=factory.Services.GetRequiredService<IServiceScopeFactory>();
        var logger=Microsoft.Extensions.Logging.Abstractions.NullLogger<OpenList.Media.Hosting.PrimaryMetadataWorker>.Instance;
        using(var disabled=new OpenList.Media.Hosting.PrimaryMetadataWorker(scopes,new(true,false),TimeProvider.System,logger))
            await disabled.TickAsync(default);
        await Assert.That(provider.DetailCalls).IsEqualTo(0);
        using(var worker=new OpenList.Media.Hosting.PrimaryMetadataWorker(scopes,new(true,true),TimeProvider.System,logger))
        {
            await worker.TickAsync(default);await worker.TickAsync(default);
        }
        await Assert.That(provider.DetailCalls).IsEqualTo(2);
        using var final=factory.Services.CreateScope();var verify=final.ServiceProvider.GetRequiredService<OpenListDbContext>();
        await Assert.That(await verify.Set<WorkMetadataRevision>().CountAsync()).IsEqualTo(1);
        await Assert.That(await verify.Set<WorkMetadataOperation>().CountAsync(x=>x.State=="refresh_completed")).IsEqualTo(1);
        await Assert.That(await verify.Set<WorkMetadataOperation>().CountAsync(x=>x.State=="applied")).IsEqualTo(1);
    }

    [Test]
    public async Task Worker_excludes_standalone_before_refresh_slot_limit()
    {
        var provider = new FixtureProvider { MatchTitle = true };
        await using var factory = new TestWebAppFactory(false, services =>
        {
            services.Replace(ServiceDescriptor.Singleton(new PrimaryMetadataRuntime(true)));
            services.RemoveAll<IPrimaryMetadataProviderResolver>();
            services.RemoveAll<IMetadataProvider>();
            services.AddSingleton<IMetadataProvider>(provider);
            services.AddSingleton<IPrimaryMetadataProviderResolver>(new FixtureResolver(provider));
        });
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient();
        await Login(admin);
        long libraryId, ordinaryId;
        long[] standaloneIds;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var library = new MediaLibrary { Name = "Synthetic worker ordering", Path = "/worker-fixture", AutoScan = false, Private = true };
            db.Add(library);
            await db.SaveChangesAsync();
            libraryId = library.Id;
            // Older standalone rows outnumber the entire ten-slot refresh
            // budget. Their no-file shape is real in the isolated SQLite DB.
            var standalone = Enumerable.Range(1, 12).Select(n => MediaItem.NewStandaloneMetadata(
                libraryId, MediaLibraryType.Movie, "Synthetic standalone " + n, null, 2024, null, DateTimeOffset.UtcNow)).ToArray();
            db.AddRange(standalone);
            await db.SaveChangesAsync();
            standaloneIds = standalone.Select(x => x.Id).ToArray();
            var ordinary = new MediaItem { LibraryId = libraryId, DirectoryPath = "/worker-fixture/ordinary", Title = "Manual title",
                Type = MediaLibraryType.Movie, Revision = 2, Year = 2024,
                FieldOwnersJson = MediaFieldOwners.Serialize(new Dictionary<string, string> { ["title"] = "manual" }) };
            db.Add(ordinary);
            await db.SaveChangesAsync();
            ordinaryId = ordinary.Id;
            await Assert.That(standaloneIds.Max() < ordinaryId).IsTrue();
            foreach (var item in standalone.Append(ordinary))
            {
                db.Add(new MediaWorkOwnership { ItemId = item.Id, PrimaryLibraryId = libraryId, Revision = 1 });
                db.Add(new MediaLibraryItemLink { ItemId = item.Id, LibraryId = libraryId });
            }
            await db.SaveChangesAsync();
        }
        var policy = await Api(admin, $"media/manage/library/{libraryId}/primary-metadata-policy",
            new { expectedRevision = 0, mode = "automatic", sources = new[] { "fixture" }, language = "zh-CN" }, true);
        await Assert.That(policy.GetProperty("code").GetInt32()).IsEqualTo(200);
        var scopes = factory.Services.GetRequiredService<IServiceScopeFactory>();
        var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger<OpenList.Media.Hosting.PrimaryMetadataWorker>.Instance;
        using var worker = new OpenList.Media.Hosting.PrimaryMetadataWorker(scopes, new(true, true), TimeProvider.System, logger);
        await worker.TickAsync(default);
        // Before the change, all slots were consumed by standalone identities,
        // which were only refused after selection, delaying this ordinary work.
        await Assert.That(provider.SearchCalls).IsEqualTo(1);
        await Assert.That(provider.DetailCalls).IsEqualTo(2);
        await worker.TickAsync(default); // no duplicate ordinary refresh in cooldown
        await Assert.That(provider.SearchCalls).IsEqualTo(1);
        await Assert.That(provider.DetailCalls).IsEqualTo(2);
        using var final = factory.Services.CreateScope();
        var verify = final.ServiceProvider.GetRequiredService<OpenListDbContext>();
        await Assert.That(await verify.Set<WorkMetadataOperation>().CountAsync(x => x.ItemId == ordinaryId && x.State == "refresh_completed")).IsEqualTo(1);
        await Assert.That(await verify.Set<WorkMetadataRevision>().CountAsync(x => x.ItemId == ordinaryId)).IsEqualTo(1);
        await Assert.That(await verify.Set<WorkMetadataOperation>().CountAsync(x => standaloneIds.Contains(x.ItemId))).IsEqualTo(0);
        await Assert.That(await verify.Set<WorkMetadataRevision>().CountAsync(x => standaloneIds.Contains(x.ItemId))).IsEqualTo(0);
        await Assert.That(await verify.Set<WorkMetadataAsset>().CountAsync(x => standaloneIds.Contains(x.ItemId))).IsEqualTo(0);
        await Assert.That(await verify.MediaFiles.IgnoreQueryFilters().CountAsync(x => standaloneIds.Contains(x.ItemId) || x.ItemId == ordinaryId)).IsEqualTo(0);
        await Assert.That(await verify.MediaItems.IgnoreQueryFilters().CountAsync(x => standaloneIds.Contains(x.Id) &&
            x.WorkOrigin == MediaWorkOrigin.Standalone && x.DirectoryPath == null && x.Revision == 1 &&
            x.MetadataProvider == null && x.PosterPath == null && x.BackdropPath == null)).IsEqualTo(12);
    }

    private sealed class FixtureResolver(params FixtureProvider[] providers) : IPrimaryMetadataProviderResolver
    {
        public bool Enabled {get;set;}=true;
        public PrimaryMetadataProviderContext? LastContext {get;private set;}
        public Task<IMetadataProvider?> ResolveAsync(PrimaryMetadataProviderContext context,string source,CancellationToken ct)
        { LastContext=context;return Task.FromResult<IMetadataProvider?>(Enabled?providers.SingleOrDefault(p=>p.Name==source):null); }
        public Task<bool> IsKnownSourceAsync(long libraryId,string source,CancellationToken ct)
            => Task.FromResult(providers.Any(p=>p.Name==source));
        public async Task<IReadOnlyList<PrimaryMetadataSourceStatus>?> ListSourcesAsync(long libraryId,CancellationToken ct)
        {
            var result=new List<PrimaryMetadataSourceStatus>();
            foreach(var p in providers)result.Add(new(p.Name,!Enabled?"disabled":await p.IsConfiguredAsync(ct)?"configured":"unconfigured"));
            return result;
        }
    }

    [Test]
    public async Task Trusted_resolver_no_legacy_fallback_and_detail_rechecked_before_apply()
    {
        var legacy=new FixtureProvider();var trusted=new FixtureProvider();var resolver=new FixtureResolver(trusted);
        await using var factory=new TestWebAppFactory(false,s=>
        {
            s.Replace(ServiceDescriptor.Singleton(new PrimaryMetadataRuntime(true)));
            s.RemoveAll<IPrimaryMetadataProviderResolver>(); s.RemoveAll<IMetadataProvider>();s.AddSingleton<IMetadataProvider>(legacy);
            s.AddSingleton<IPrimaryMetadataProviderResolver>(resolver);
        });
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var admin=factory.CreateClient();var ids=await Seed(factory);await Login(admin);
        var p=$"media/manage/library/{ids.library}/primary-metadata-policy";
        var path=$"media/manage/works/{ids.item}";
        await Assert.That((await Api(admin,p,new{expectedRevision=0,mode="manual",sources=new[]{"fixture"},language="zh-CN"},true)).GetProperty("code").GetInt32()).IsEqualTo(200);
        resolver.Enabled=false;
        var closed=await Api(admin,path+"/scrape/preview",new {source="fixture",externalId="id1"});
        await Assert.That(closed.GetProperty("code").GetInt32()).IsEqualTo(409);
        await Assert.That(legacy.DetailCalls).IsEqualTo(0);
        resolver.Enabled=true;
        var preview=await Api(admin,path+"/scrape/preview",new {source="fixture",externalId="id1"});
        var op=preview.GetProperty("data").GetProperty("operationId").GetGuid();
        await Assert.That(resolver.LastContext!.LibraryId).IsEqualTo(ids.library);
        trusted.MatchTitle=true;
        var rejected=await Api(admin,path+"/scrape/apply",new{operationId=op});
        await Assert.That(rejected.GetProperty("code").GetInt32()).IsEqualTo(409);
        await Assert.That(legacy.DetailCalls).IsEqualTo(0);
        using var scope=factory.Services.CreateScope();
        await Assert.That(await scope.ServiceProvider.GetRequiredService<OpenListDbContext>().Set<WorkMetadataRevision>().CountAsync()).IsEqualTo(0);
    }
    [Test]
    public async Task Confirm_first_and_priority_fallback_only_fill_missing_with_prior_selected_identity()
    {
        var first=new FixtureProvider{Name="first", EmptySearch=true};
        var second=new FixtureProvider{Name="second",MatchTitle=true};
        await using var factory=new TestWebAppFactory(false,s=>
        {
            s.Replace(ServiceDescriptor.Singleton(new PrimaryMetadataRuntime(true)));
            s.RemoveAll<IPrimaryMetadataProviderResolver>();s.RemoveAll<IMetadataProvider>();
            s.AddSingleton<IMetadataProvider>(first);s.AddSingleton<IMetadataProvider>(second);s.AddSingleton<IPrimaryMetadataProviderResolver>(new FixtureResolver(first,second));
        });
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));
        using var admin=factory.CreateClient();var ids=await Seed(factory);await Login(admin);
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var item=await db.MediaItems.SingleAsync(x=>x.Id==ids.item); item.Year=2024;await db.SaveChangesAsync();
        }
        var policyPath=$"media/manage/library/{ids.library}/primary-metadata-policy";
        var path=$"media/manage/works/{ids.item}";
        var policy=await Api(admin,policyPath,new{expectedRevision=0,mode="confirm_first",sources=new[]{"first","second"},language="zh-CN"},true);
        await Assert.That(policy.GetProperty("code").GetInt32()).IsEqualTo(200);
        var preview=(await Api(admin,path+"/scrape/refresh",new{})).GetProperty("data");
        await Assert.That(preview.GetProperty("source").GetString()).IsEqualTo("second");
        await Assert.That(first.SearchCalls).IsEqualTo(1);
        await Assert.That(second.SearchCalls).IsEqualTo(1);
        var applied=await Api(admin,path+"/scrape/apply",new {operationId=preview.GetProperty("operationId").GetGuid()});
        await Assert.That(applied.GetProperty("code").GetInt32()).IsEqualTo(200);
        second.Overview="Provider changed overview";second.OriginalTitle="New missing title";second.MissingImage=true;
        var refresh=await Api(admin,path+"/scrape/refresh",new {});
        await Assert.That(refresh.GetProperty("data").GetProperty("state").GetString()).IsEqualTo("applied");
        await Assert.That(first.SearchCalls).IsEqualTo(1);
        await Assert.That(second.SearchCalls).IsEqualTo(1);
        using var scope2=factory.Services.CreateScope();var check=scope2.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var current=await check.MediaItems.SingleAsync(x=>x.Id==ids.item);
        await Assert.That(current.Overview).IsEqualTo("Fixture details");
        await Assert.That(current.OriginalTitle).IsEqualTo("New missing title");
        await Assert.That(await check.Set<WorkMetadataAsset>().CountAsync()).IsEqualTo(1);
        await Assert.That(await check.Set<WorkMetadataRevision>().CountAsync()).IsEqualTo(2);
        var changed=await Api(admin,policyPath,new{expectedRevision=1,mode="confirm_first",sources=new[]{"second","first"},language="zh-CN"},true);
        await Assert.That(changed.GetProperty("code").GetInt32()).IsEqualTo(200);
        var requires=await Api(admin,path+"/scrape/refresh",new{});
        await Assert.That(requires.GetProperty("code").GetInt32()).IsEqualTo(409);
    }

    [Test]
    public async Task Automatic_requires_unique_match_and_confidence_without_legacy_fallback()
    {
        var provider=new FixtureProvider{MatchTitle=true,AmbiguousSearch=true};
        await using var factory=new TestWebAppFactory(false,s=>
        {
            s.Replace(ServiceDescriptor.Singleton(new PrimaryMetadataRuntime(true)));
            s.RemoveAll<IPrimaryMetadataProviderResolver>(); s.RemoveAll<IMetadataProvider>();
            s.AddSingleton<IMetadataProvider>(provider);s.AddSingleton<IPrimaryMetadataProviderResolver>(new FixtureResolver(provider));
        });
        factory.UseKestrel(k=>k.Listen(IPAddress.Loopback,0));using var admin=factory.CreateClient();
        var ids=await Seed(factory);await Login(admin);
        using(var scope=factory.Services.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var item=await db.MediaItems.SingleAsync(x=>x.Id==ids.item);item.Year=2024;await db.SaveChangesAsync();
        }
        var p=$"media/manage/library/{ids.library}/primary-metadata-policy";var path=$"media/manage/works/{ids.item}";
        await Assert.That((await Api(admin,p,new{expectedRevision=0,mode="automatic",sources=new[]{"fixture"},language="zh-CN"},true)).GetProperty("code").GetInt32()).IsEqualTo(200);
        var ambiguous=await Api(admin,path+"/scrape/refresh",new {});
        await Assert.That(ambiguous.GetProperty("data").GetProperty("requiresSelection").GetBoolean()).IsTrue();
        await Assert.That(provider.DetailCalls).IsEqualTo(0);
        provider.AmbiguousSearch=false;provider.Confidence=0.5;
        var low=await Api(admin,path+"/scrape/refresh",new{});
        await Assert.That(low.GetProperty("data").GetProperty("operationId").GetGuid()).IsNotEqualTo(Guid.Empty);
        using var scope2=factory.Services.CreateScope();var check=scope2.ServiceProvider.GetRequiredService<OpenListDbContext>();
        await Assert.That(await check.Set<WorkMetadataRevision>().CountAsync()).IsEqualTo(0);
        provider.Confidence=0.95;
        var high=await Api(admin,path+"/scrape/refresh",new{});
        await Assert.That(high.GetProperty("data").GetProperty("state").GetString()).IsEqualTo("applied");
        await Assert.That(await check.Set<WorkMetadataRevision>().CountAsync()).IsEqualTo(1);
    }
}
