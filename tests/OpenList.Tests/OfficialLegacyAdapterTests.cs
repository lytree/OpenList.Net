using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using FubarDev.FtpServer;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Drivers.Local;
using OpenList.Infrastructure.Services;
using OpenList.Media.Providers;
using OpenList.Media.Providers.Code;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Storage;
using OpenList.Plugin.Scraper;

namespace OpenList.Tests;

public class OfficialLegacyAdapterTests
{
    private static PluginInvocationContext Context(string id, long revision = 1) =>
        new() { InstanceId = id, ConfigurationRevision = revision };
    private static async Task<PluginErrorKind> Error(Func<Task> work)
    {
        try { await work(); }
        catch (PluginException e) { return e.Kind; }
        throw new InvalidOperationException("Expected plugin error.");
    }

    [Test]
    public async Task LocalMount_ExistingAddition_SameDriver_Pagination_Range_Acl_Revocation()
    {
        var root = Path.Combine(Path.GetTempPath(), "ol-sdk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "a.txt"), "abcdef");
            await File.WriteAllTextAsync(Path.Combine(root, "b.txt"), "123");
            Directory.CreateDirectory(Path.Combine(root, "hidden"));
            using var mount = new MountService(driverFactory: _ => new LocalDriver());
            var storage = new Storage { Id = 41, Driver = "Local", MountPath = "/fixture",
                Addition = JsonSerializer.Serialize(new { root_folder_path = root }) };
            await mount.LoadAsync(storage);
            var driver = mount.FindMountedDriver("/fixture");
            bool authorized = true;
            var adapter = new OfficialStorageSdkBridge(mount, storage, 1, _ => Task.FromResult<Storage?>(storage),
                (path, _) => Task.FromResult(authorized && !path.EndsWith("/hidden")));
            await using var session = await adapter.OpenMountAsync(new() { Context = Context(adapter.InstanceId) }, default);
            var page = await session.ListAsync(new() { ParentPath = "/", Limit = 1 }, default);
            await Assert.That(page.Entries.Single().Name).IsEqualTo("a.txt");
            await Assert.That(page.Complete).IsFalse();
            await Assert.That(page.NextCursor).IsNotNull();
            var next = await session.ListAsync(new() { ParentPath = "/", Cursor = page.NextCursor, Limit = 1 }, default);
            await Assert.That(next.Entries.Single().Name).IsEqualTo("b.txt");
            await Assert.That(next.Complete).IsFalse();
            await Assert.That(await Error(() => session.ListAsync(new() { ParentPath = "/", Cursor = page.NextCursor }, default))).IsEqualTo(PluginErrorKind.Conflict);
            await Assert.That(session is IStorageWriteSession).IsFalse();
            await Assert.That(session is IStorageMoveSession).IsFalse();
            await Assert.That(session.StableStorageId).IsNull();
            var info = await session.StatAsync("/a.txt", default);
            await Assert.That(info.Size).IsEqualTo(6L);
            await Assert.That(info.Version).IsNull();
            await using var stream = await session.OpenReadAsync("/a.txt", 1, 3, default);
            using var output = new MemoryStream();
            await stream.CopyToAsync(output);
            await Assert.That(Encoding.UTF8.GetString(output.ToArray())).IsEqualTo("bcd");
            await Assert.That(stream.CanWrite).IsFalse();
            await Assert.That(await Error(() => session.StatAsync("/../outside", default))).IsEqualTo(PluginErrorKind.InvalidRequest);
            await Assert.That(await Error(() => session.StatAsync("/hidden", default))).IsEqualTo(PluginErrorKind.InvalidRequest);
            authorized = false;
            await Assert.That(await Error(() => session.StatAsync("/a.txt", default))).IsEqualTo(PluginErrorKind.InvalidRequest);
            authorized = true;
            await using var pending = await session.OpenReadAsync("/a.txt", 0, 1, default);
            storage.Disabled = true;
            await Assert.That(await Error(async () => { await pending.ReadAsync(new byte[1]); })).IsEqualTo(PluginErrorKind.Conflict);
            await Assert.That(ReferenceEquals(driver, mount.FindMountedDriver("/fixture"))).IsTrue();
        }
        finally { Directory.Delete(root, true); }
    }

    [Test]
    public async Task OfficialDriverCatalog_CoversAllExistingNames()
    {
        var concrete = typeof(LocalDriver).Assembly.GetTypes().Where(t =>
            !t.IsAbstract && t.IsSubclassOf(typeof(OpenList.Core.Drivers.Base.DriverBase)))
            .Select(t => ((OpenList.Core.Drivers.Base.DriverBase)Activator.CreateInstance(t)!).DriverName).ToArray();
        await Assert.That(OfficialStorageSdkBridge.SupportedDrivers.ToArray()).IsEquivalentTo(concrete);
    }

    [Test]
    public async Task TmdbLegacyCredentialAndActualProvider_ArtworkGrant_SourceAndRevision()
    {
        var settings = new Settings("synthetic-key");
        var http = new StubHttp(req =>
        {
            if (req.RequestUri!.Host == "image.tmdb.org")
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([0xff, 0xd8, 0xff, 0x01]) };
            if (!req.RequestUri.Query.Contains("api_key=synthetic-key")) return new(HttpStatusCode.Unauthorized);
            if (req.RequestUri.AbsolutePath.Contains("/search/"))
                return Json("{\"results\":[{\"id\":42,\"title\":\"Fixture\",\"release_date\":\"2020-01-01\"}]}");
            return Json("{\"id\":42,\"title\":\"Fixture\",\"release_date\":\"2020-01-01\",\"poster_path\":\"/fixture.jpg\",\"genres\":[{\"name\":\"Drama\"}]}");
        });
        var actual = new TmdbMetadataProvider(http, settings);
        bool valid = true;
        var adapter = new OfficialScraperSdkAdapter(actual, "source:tmdb", 1, _ => Task.FromResult(valid));
        var context = Context("source:tmdb");
        var hits = await adapter.SearchAsync(new() { Context = context, Title = "Fixture", Year = 2020 }, default);
        await Assert.That(hits.Candidates.Single().SourceId).IsEqualTo("42");
        var details = await adapter.GetDetailsAsync(new() { Context = context, Source = "tmdb", SourceId = "42" }, default);
        await Assert.That(details.Fields["title"].Text).IsEqualTo("Fixture");
        await Assert.That(details.Fields.ContainsKey("rating")).IsFalse();
        var token = details.Artworks!.Single().Id;
        await Assert.That(token.Contains("fixture")).IsFalse();
        await using var image = await adapter.OpenArtworkAsync(new() { Context = context, Source = "tmdb", SourceId = "42", ArtworkId = token }, default);
        await Assert.That(image.ContentType).IsEqualTo("image/jpeg");
        int requests = http.Count;
        await Assert.That(await Error(() => adapter.OpenArtworkAsync(new() { Context = context, Source = "tmdb", SourceId = "43", ArtworkId = token }, default))).IsEqualTo(PluginErrorKind.InvalidRequest);
        await Assert.That(await Error(() => adapter.OpenArtworkAsync(new() { Context = context, Source = "tmdb", SourceId = "42", ArtworkId = "https://other.invalid" }, default))).IsEqualTo(PluginErrorKind.InvalidRequest);
        await Assert.That(await Error(() => adapter.SearchAsync(new() { Context = Context("source:tmdb", 2), Title = "Fixture" }, default))).IsEqualTo(PluginErrorKind.Conflict);
        await Assert.That(await Error(() => adapter.SearchAsync(new() { Context = context, Title = "Fixture", Season = 1 }, default))).IsEqualTo(PluginErrorKind.NotSupported);
        valid = false;
        await Assert.That(await Error(() => adapter.OpenArtworkAsync(new() { Context = context, Source = "tmdb", SourceId = "42", ArtworkId = token }, default))).IsEqualTo(PluginErrorKind.Conflict);
        await Assert.That(http.Count).IsEqualTo(requests);
    }

    [Test]
    public async Task PrimarySdkFreshDetails_StableOpaqueArtwork_RejectsForeignOrStaleTickets()
    {
        string artwork = "/fixture.jpg";
        bool authorized = true;
        var http = new StubHttp(req =>
        {
            if (req.RequestUri!.Host == "image.tmdb.org")
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent([0xff, 0xd8, 0xff, 0x01]) };
            if (req.RequestUri.AbsolutePath.Contains("/search/"))
                return Json("""{"results":[{"id":42,"title":"Fixture","release_date":"2020-01-01"}]}""");
            return Json($$$"""{"id":42,"title":"Fixture","release_date":"2020-01-01","poster_path":"{{{artwork}}}","genres":[{"name":"Drama"}],"credits":{"cast":[{"id":77,"name":"Person","character":"Role","order":0,"profile_path":"/person.jpg"}]}}""");
        });
        var actual = new TmdbMetadataProvider(http, new Settings("synthetic-key"));
        Task<bool> Validate(CancellationToken ct) => Task.FromResult(authorized);
        OfficialPrimaryMetadataProvider Bind(string scope) => new("tmdb",
            new OfficialScraperSdkAdapter(actual, scope, 1, Validate), Context(scope), Validate);
        var preview = Bind("preview");
        var apply = Bind("apply");
        var type = OpenList.Media.Domain.MediaLibraryType.Movie;
        await Assert.That((await preview.SearchAsync("Fixture", 2020, type, "zh-CN")).Single().Id).IsEqualTo("42");
        var first = (await preview.GetAsync("42", type, "zh-CN"))!;
        await Assert.That(first.PosterPath!.StartsWith("official-artwork:v1:")).IsTrue();
        await Assert.That(first.PosterPath.Contains("fixture")).IsFalse();
        await Assert.That(first.Persons.Single().ProviderId).IsEqualTo("77");
        int attempts = http.Count;
        await Assert.That(await Error(() => apply.GetImageAsync(first.PosterPath))).IsEqualTo(PluginErrorKind.InvalidRequest);
        await Assert.That(await Error(() => apply.GetImageAsync("https://image.tmdb.org/fixture.jpg"))).IsEqualTo(PluginErrorKind.InvalidRequest);
        await Assert.That(http.Count).IsEqualTo(attempts);
        var second = (await apply.GetAsync("42", type, "zh-CN"))!;
        await Assert.That(JsonSerializer.Serialize(second)).IsEqualTo(JsonSerializer.Serialize(first));
        await Assert.That((await apply.GetImageAsync(second.PosterPath!))!.Length).IsEqualTo(4);
        artwork = "/changed.jpg";
        var changed = (await apply.GetAsync("42", type, "zh-CN"))!;
        await Assert.That(changed.PosterPath).IsNotEqualTo(first.PosterPath);
        await Assert.That(await Error(() => apply.GetImageAsync(first.PosterPath))).IsEqualTo(PluginErrorKind.InvalidRequest);
        authorized = false;
        attempts = http.Count;
        await Assert.That(await Error(() => apply.GetImageAsync(changed.PosterPath!))).IsEqualTo(PluginErrorKind.Conflict);
        await Assert.That(await Error(() => apply.GetAsync("42", type, "zh-CN"))).IsEqualTo(PluginErrorKind.Conflict);
        await Assert.That(http.Count).IsEqualTo(attempts);
    }

    [Test]
    public async Task LegacyTmdbEmptyFailureIsNeverAuthoritativeAbsence()
    {
        var http = new StubHttp(_ => new(HttpStatusCode.ServiceUnavailable));
        var adapter = new OfficialScraperSdkAdapter(new TmdbMetadataProvider(http, new Settings("synthetic-key")), "s", 1, _ => Task.FromResult(true));
        await Assert.That(await Error(() => adapter.SearchAsync(new() { Context = Context("s"), Title = "Fixture" }, default))).IsEqualTo(PluginErrorKind.TemporarilyUnavailable);
        await Assert.That(await Error(() => adapter.GetDetailsAsync(new() { Context = Context("s"), Source = "tmdb", SourceId = "42" }, default))).IsEqualTo(PluginErrorKind.TemporarilyUnavailable);
        var missing = new OfficialScraperSdkAdapter(new TmdbMetadataProvider(http, new Settings(null)), "s", 1, _ => Task.FromResult(true));
        await Assert.That(await Error(() => missing.SearchAsync(new() { Context = Context("s"), Title = "Fixture" }, default))).IsEqualTo(PluginErrorKind.NotConfigured);
    }

    [Test]
    public async Task CodeLegacyCustomApi_SourceChainAndHints_ArePreserved()
    {
        string? lastPath = null;
        var http = new StubHttp(req =>
        {
            lastPath = req.RequestUri!.AbsolutePath;
            return Json("{\"title\":\"Synthetic catalogue item\",\"studio\":\"Fixture studio\",\"series\":\"Fixture series\",\"year\":2022,\"genres\":[\"Sample\"]}");
        });
        var options = new CodeOptions();
        var chain = new CodeSourceChain([new CustomApiCodeSource(http, options)], options, NullLogger<CodeSourceChain>.Instance, new CodeMissMemory());
        var actual = new CodeMetadataProvider(chain, http);
        var adapter = new OfficialScraperSdkAdapter(actual, "code:fixture", 1, _ => Task.FromResult(true), ["fixture ABP-123.mp4"]);
        var context = Context("code:fixture");
        var search = await adapter.SearchAsync(new() { Context = context, Title = "fixture ABP-123.mp4" }, default);
        await Assert.That(search.Candidates.Single().SourceId).IsEqualTo("ABP-123");
        var details = await adapter.GetDetailsAsync(new() { Context = context, Source = "code", SourceId = "ABP-123" }, default);
        await Assert.That(lastPath).IsEqualTo("/lookup/ABP-123");
        await Assert.That(details.Fields["title"].Text).IsEqualTo("Synthetic catalogue item");
        await Assert.That(details.Fields["studio"].Text).IsEqualTo("Fixture studio");
        await Assert.That(details.Fields["series"].Text).IsEqualTo("Fixture series");
        await Assert.That(details.Genres!.Single()).IsEqualTo("Sample");
        await Assert.That(details.Fields.ContainsKey("overview")).IsFalse();
    }

    private sealed class CodeOptions : ICodeSourceOptions
    {
        public Task<string?> GetAsync(string key, CancellationToken ct = default)
            => Task.FromResult<string?>(key == CodeSourceKeys.CustomApiUrl ? "https://fixture.invalid/lookup/{code}" : null);
    }

    [Test]
    public async Task TrustedManifestAliasesAreUnique_ExternalPackagesCannotClaimThem()
    {
        var catalog = OfficialStorageSdkCatalog.Manifests().Concat(OfficialScraperSdkCatalog.Manifests()).ToArray();
        await Assert.That(catalog.Length).IsEqualTo(11);
        await Assert.That(catalog.Select(x => x.Id).Distinct().Count()).IsEqualTo(11);
        await Assert.That(catalog.Select(x => x.Capabilities.Single().ProviderId).Distinct().Count()).IsEqualTo(11);
        var options = new OpenList.Plugin.Hosting.PluginHostOptions
        {
            ReservedProviderIds = catalog.SelectMany(x => x.LegacyAliases!).ToHashSet(StringComparer.OrdinalIgnoreCase),
            OfficialPluginIds = catalog.Select(x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase)
        };
        foreach (var manifest in catalog)
        {
            await Assert.That(OpenList.Plugin.Hosting.PluginManifestValidator.ValidateStructure(manifest).Count).IsEqualTo(0);
            await Assert.That(OpenList.Plugin.Hosting.PluginManifestValidator.ValidateCompatibility(manifest, options, preinstalled: true).Count).IsEqualTo(0);
            await Assert.That(OpenList.Plugin.Hosting.PluginManifestValidator.ValidateCompatibility(manifest, options, preinstalled: false).Any(x => x.IsError)).IsTrue();
            await Assert.That(manifest.Settings!.Count).IsEqualTo(0);
        }
        var actual = new TmdbMetadataProvider(new StubHttp(_ => new(HttpStatusCode.ServiceUnavailable)), new Settings("fixture"));
        var bound = OfficialScraperSdkCatalog.Bind("legacy-scraper-tmdb", [actual], "fixture", 1, _ => Task.FromResult(true));
        await Assert.That(bound is OfficialScraperSdkAdapter).IsTrue();
        await Assert.That(await Error(() => Task.FromResult(OfficialScraperSdkCatalog.Bind("legacy-scraper-tmdb", [actual, actual], "fixture", 1, _ => Task.FromResult(true))))).IsEqualTo(PluginErrorKind.Conflict);
    }

    [Test]
    public async Task TmdbSdk_ActualHttpStatus_NoMatch_IdentityMismatch_AndLegacyBehavior()
    {
        var response = HttpStatusCode.Unauthorized;
        string json = "{\"results\":[]}";
        var http = new StubHttp(_ => response == HttpStatusCode.OK ? Json(json) : new(response));
        var actual = new TmdbMetadataProvider(http, new Settings("synthetic-key"));
        var adapter = new OfficialScraperSdkAdapter(actual, "s", 1, _ => Task.FromResult(true));
        var context = Context("s");
        ScraperSearchRequest search = new() { Context = context, Title = "Fixture" };
        ScraperDetailsRequest details = new() { Context = context, Source = "tmdb", SourceId = "42" };
        await Assert.That(await Error(() => adapter.SearchAsync(search, default))).IsEqualTo(PluginErrorKind.AuthExpired);
        await Assert.That((await actual.SearchAsync("Fixture", null, OpenList.Media.Domain.MediaLibraryType.Movie, "zh-CN")).Count).IsEqualTo(0);
        response = HttpStatusCode.TooManyRequests;
        await Assert.That(await Error(() => adapter.SearchAsync(search, default))).IsEqualTo(PluginErrorKind.RateLimited);
        response = HttpStatusCode.NotFound;
        await Assert.That(await Error(() => adapter.SearchAsync(search, default))).IsEqualTo(PluginErrorKind.TemporarilyUnavailable);
        await Assert.That(await Error(() => adapter.GetDetailsAsync(details, default))).IsEqualTo(PluginErrorKind.NotFound);
        response = HttpStatusCode.OK;
        await Assert.That((await adapter.SearchAsync(search, default)).Candidates.Count).IsEqualTo(0);
        json = "{\"id\":43,\"title\":\"Wrong identity\"}";
        await Assert.That(await Error(() => adapter.GetDetailsAsync(details, default))).IsEqualTo(PluginErrorKind.Conflict);
        json = "{\"id\":42,\"title\":\"Fixture\",\"poster_path\":\"https://untrusted.invalid/path\"}";
        await Assert.That((await adapter.GetDetailsAsync(details, default)).Artworks).IsNull();
    }

    [Test]
    public async Task ActualAliyundriveMount_ExistingConfig_ProxyRange_AndNoWriteInterface()
    {
        int rangeCalls = 0;
        string fileName = "a.txt", fileId = "fixture-file";
        var http = new StubHttp(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("user/getDriveInfo")) return Json("{\"user_id\":\"sdk-fixture-user\",\"resource_drive_id\":\"fixture-drive\",\"default_drive_id\":\"fixture-drive\"}");
            if (url.Contains("openFile/list")) return Json(JsonSerializer.Serialize(new { items = new[] { new { file_id = fileId, name = fileName, type = "file", size = 6 } }, next_marker = "" }));
            if (url.Contains("getDownloadUrl")) return Json("{\"url\":\"https://fixture.invalid/a.txt\"}");
            if (req.RequestUri.Host == "fixture.invalid")
            {
                rangeCalls++;
                if (req.Headers.Range?.ToString() != "bytes=1-3") return new(HttpStatusCode.BadRequest);
                var result = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("bcd")) };
                result.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(1, 3, 6);
                return result;
            }
            return new(HttpStatusCode.BadRequest);
        });
        var actual = new OpenList.Drivers.Cloud.AliyundriveOpen.AliyundriveOpenDriver();
        actual.UseHttpClient(http.CreateClient("fixture"));
        using var mount = new MountService(driverFactory: _ => actual);
        var storage = new Storage { Id = 42, Driver = "AliyundriveOpen", MountPath = "/ali",
            Addition = "{\"refresh_token\":\"fixture-ref\",\"use_online_api\":false,\"client_id\":\"fixture-cid\",\"client_secret\":\"fixture-sec\"}" };
        await mount.LoadAsync(storage);
        var bridge = OfficialStorageSdkCatalog.Bind("legacy-storage-aliyundriveopen", mount, storage, 1,
            _ => Task.FromResult<Storage?>(storage), (_, _) => Task.FromResult(true));
        await using var session = await bridge.OpenMountAsync(new() { Context = Context("storage:42") }, default);
        var list = await session.ListAsync(new() { ParentPath = "/" }, default);
        await Assert.That(list.Entries.Single().Name).IsEqualTo("a.txt");
        var originalId = list.Entries.Single().StableId;
        await Assert.That(originalId).IsNotNull();
        await Assert.That(session.StableStorageId).IsNotNull();
        await Assert.That(list.Complete).IsFalse();
        await Assert.That(session is IStorageWriteSession).IsFalse();
        await using var read = await session.OpenReadAsync("/a.txt", 1, 3, default);
        using var output = new MemoryStream();
        await read.CopyToAsync(output);
        await Assert.That(Encoding.UTF8.GetString(output.ToArray())).IsEqualTo("bcd");
        await Assert.That(rangeCalls).IsEqualTo(1);
        await Assert.That(ReferenceEquals(actual, mount.FindMountedDriver("/ali"))).IsTrue();
        fileName = "renamed.txt";
        var renamed = (await session.ListAsync(new() { ParentPath = "/" }, default)).Entries.Single();
        await Assert.That(renamed.Name).IsEqualTo("renamed.txt");
        await Assert.That(renamed.StableId).IsEqualTo(originalId);
        fileId = "replacement-file";
        var replaced = (await session.ListAsync(new() { ParentPath = "/" }, default)).Entries.Single();
        await Assert.That(replaced.StableId).IsNotEqualTo(originalId);
    }

    [Test]
    public async Task ActualS3NativeLargeExtent_IsStreamingAndVerifiesContentRange()
    {
        const long size = 20000000;
        bool incorrectRange = false;
        int reads = 0;
        var http = new StubHttp(req =>
        {
            if (req.Method == HttpMethod.Head)
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req, Content = new ByteArrayContent([]) };
                response.Headers.TryAddWithoutValidation("x-amz-bucket-region", "us-east-1");
                response.Content.Headers.ContentLength = size;
                response.Content.Headers.LastModified = DateTimeOffset.UtcNow;
                response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"ABCDEF0123456789\"");
                return response;
            }
            if (req.RequestUri!.Query.Contains("list-type=2"))
            {
                var prefix = System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query)["prefix"];
                var file = prefix == "photos/" ? "<Contents><Key>photos/a.txt</Key><LastModified>2024-01-01T00:00:00Z</LastModified><ETag>\"fixture\"</ETag><Size>20000000</Size><StorageClass>STANDARD</StorageClass></Contents>" : "";
                return new(HttpStatusCode.OK) { RequestMessage = req, Content = new StringContent(
                    "<ListBucketResult xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\"><Name>fixture-bucket</Name><Prefix>" + prefix + "</Prefix><KeyCount>1</KeyCount><MaxKeys>1000</MaxKeys><IsTruncated>false</IsTruncated>" + file + "</ListBucketResult>", Encoding.UTF8, "application/xml") };
            }
            if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath.EndsWith("/photos/a.txt"))
            {
                reads++;
                if (req.Headers.Range?.ToString() != "bytes=17000000-17000002" ||
                    !req.RequestUri.Query.Contains("X-Amz-Signature=")) return new(HttpStatusCode.BadRequest);
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { RequestMessage = req, Content = new ByteArrayContent(Encoding.UTF8.GetBytes("abc")) };
                response.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(
                    incorrectRange ? 0 : 17000000, incorrectRange ? 2 : 17000002, size);
                return response;
            }
            return new(HttpStatusCode.BadRequest) { RequestMessage = req };
        });
        using var transport = http.CreateClient("s3");
        var actual = new OpenList.Drivers.S3.S3Driver { Transport = transport };
        using var mount = new MountService(driverFactory: _ => actual);
        var storage = new Storage { Id = 43, Driver = "S3", MountPath = "/s3", Addition =
            "{\"endpoint\":\"https://fixture.invalid\",\"access_key_id\":\"fixture-key\",\"secret_access_key\":\"fixture-secret\",\"bucket\":\"fixture-bucket\",\"root_folder_path\":\"/photos\"}" };
        await mount.LoadAsync(storage);
        var bridge = OfficialStorageSdkCatalog.Bind("legacy-storage-s3", mount, storage, 1,
            _ => Task.FromResult<Storage?>(storage), (_, _) => Task.FromResult(true));
        await using var session = await bridge.OpenMountAsync(new() { Context = Context("storage:43") }, default);
        var list = await session.ListAsync(new() { ParentPath = "/" }, default);
        await Assert.That(list.Entries.Single().Size).IsEqualTo(size);
        var identity = await session.StatAsync("/a.txt", default);
        await Assert.That(identity.StableId).IsNull();
        await Assert.That(session.StableStorageId).IsNull();
        await Assert.That(identity.Version).IsEqualTo("\"ABCDEF0123456789\"");
        await using var stream = await session.OpenReadAsync("/a.txt", 17000000, 3, default);
        using var output = new MemoryStream();
        await stream.CopyToAsync(output);
        await Assert.That(Encoding.UTF8.GetString(output.ToArray())).IsEqualTo("abc");
        incorrectRange = true;
        await Assert.That(await Error(() => session.OpenReadAsync("/a.txt", 17000000, 3, default))).IsEqualTo(PluginErrorKind.TemporarilyUnavailable);
        await Assert.That(reads).IsEqualTo(2);
    }

    [Test]
    public async Task Actual115AndPikPak_ReuseLegacyCredentials_ReadRangeAndRejectUnsafeCdn()
    {
        foreach (var alias in new[] { "115", "PikPak" })
        {
            bool invalidCdn = false;
            int cdnCalls = 0, metadataCalls = 0;
            var http = new StubHttp(req =>
            {
                var uri = req.RequestUri!;
                if (uri.Host == "fixture.invalid")
                {
                    cdnCalls++;
                    if (req.Headers.Contains("Cookie") || req.Headers.Authorization is not null ||
                        req.Headers.Range?.ToString() != "bytes=1-3") return new(HttpStatusCode.BadRequest);
                    var range = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("bcd")) };
                    range.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(1, 3, 6);
                    return range;
                }
                metadataCalls++;
                if (alias == "115")
                {
                    if (!req.Headers.TryGetValues("Cookie", out var cookies) || !cookies.Single().Contains("UID=fixture")) return new(HttpStatusCode.Unauthorized);
                    if (uri.AbsolutePath == "/files/download")
                        return Json(invalidCdn ? "{\"file_url\":\"https://127.0.0.1/a\"}" : "{\"file_url\":\"https://fixture.invalid/a\"}");
                    return Json("{\"data\":[{\"fid\":\"f1\",\"cid\":\"0\",\"n\":\"a.txt\",\"pc\":\"fixture-pick\",\"fc\":\"1\",\"s\":6}]}");
                }
                if (uri.AbsolutePath == "/v1/auth/token")
                    return Json("{\"access_token\":\"fixture-token\",\"refresh_token\":\"fixture-ref\",\"expires_in\":3600}");
                if (req.Headers.Authorization?.Parameter != "fixture-token") return new(HttpStatusCode.Unauthorized);
                if (uri.AbsolutePath == "/drive/v1/files/f1")
                    return Json("{\"id\":\"f1\",\"parent_id\":\"root-folder\",\"name\":\"a.txt\",\"kind\":\"drive#file\",\"size\":6,\"web_content_link\":\"" + (invalidCdn ? "https://127.0.0.1/a" : "https://fixture.invalid/a") + "\"}");
                return Json("{\"files\":[{\"id\":\"f1\",\"parent_id\":\"root-folder\",\"name\":\"a.txt\",\"kind\":\"drive#file\",\"size\":6}],\"next_page_token\":\"\"}");
            });
            OpenList.Drivers.Cloud.DiskApi.CloudDiskDriverBase driver = alias == "115"
                ? new OpenList.Drivers.Cloud.Pan115.Pan115Driver()
                : new OpenList.Drivers.Cloud.PikPak.PikPakDriver();
            driver.SdkTestHttp = http.CreateClient("fixture");
            using var mount = new MountService(driverFactory: _ => driver);
            var storage = new Storage { Id = 44, Driver = alias, MountPath = "/cloud", Addition = alias == "115"
                ? "{\"cookie\":\"UID=fixture; CID=fixture; SEID=fixture\",\"root_folder_id\":\"0\"}"
                : "{\"refresh_token\":\"fixture-ref\",\"root_folder_id\":\"root-folder\",\"client_id\":\"fixture-client\",\"client_secret\":\"fixture-secret\"}" };
            await mount.LoadAsync(storage);
            var bridge = OfficialStorageSdkCatalog.Bind(OfficialStorageSdkCatalog.ProviderIdFor(alias), mount, storage, 1,
                _ => Task.FromResult<Storage?>(storage), (_, _) => Task.FromResult(true));
            await using var session = await bridge.OpenMountAsync(new() { Context = Context("storage:44") }, default);
            await Assert.That((await session.ListAsync(new() { ParentPath = "/" }, default)).Entries.Single().Name).IsEqualTo("a.txt");
            await using var read = await session.OpenReadAsync("/a.txt", 1, 3, default);
            using var output = new MemoryStream();
            await read.CopyToAsync(output);
            await Assert.That(Encoding.UTF8.GetString(output.ToArray())).IsEqualTo("bcd");
            await Assert.That(cdnCalls).IsEqualTo(1);
            await Assert.That(metadataCalls > 1).IsTrue();
            invalidCdn = true;
            await Assert.That(await Error(() => session.OpenReadAsync("/a.txt", 1, 3, default))).IsEqualTo(PluginErrorKind.TemporarilyUnavailable);
            await Assert.That(cdnCalls).IsEqualTo(1);
            await Assert.That(session is IStorageWriteSession).IsFalse();
        }
    }

    [Test]
    public async Task ActualWebDavLegacyMount_UsesConfiguredRootAndAuthenticatedNativeRange()
    {
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder(new Microsoft.AspNetCore.Builder.WebApplicationOptions { Args = [] });
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        int rangeCalls = 0;
        bool ignoredRange = false;
        app.Run(async ctx =>
        {
            var authorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("fixture-user:fixture-password"));
            if (ctx.Request.Headers.Authorization != authorization)
            {
                ctx.Response.StatusCode = 401;
                ctx.Response.Headers.WWWAuthenticate = "Basic realm=\"fixture\"";
                return;
            }
            string path = ctx.Request.Path.Value!;
            if (ctx.Request.Method == "PROPFIND")
            {
                bool file = path.EndsWith("/a.txt");
                var rootHref = ctx.Request.Scheme + "://" + ctx.Request.Host + "/dav/root/";
                var entries = file
                    ? DavEntry(rootHref + "a.txt", false)
                    : DavEntry(rootHref, true) + DavEntry(rootHref + "a.txt", false);
                ctx.Response.StatusCode = 207;
                ctx.Response.ContentType = "application/xml";
                await ctx.Response.WriteAsync("<d:multistatus xmlns:d=\"DAV:\">" + entries + "</d:multistatus>");
                return;
            }
            if (ctx.Request.Method == "GET" && path == "/dav/root/a.txt")
            {
                rangeCalls++;
                if (ignoredRange)
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentLength = 6;
                    await ctx.Response.WriteAsync("abcdef");
                    return;
                }
                if (ctx.Request.Headers.Range != "bytes=1-3") { ctx.Response.StatusCode = 400; return; }
                ctx.Response.StatusCode = 206;
                ctx.Response.ContentLength = 3;
                ctx.Response.Headers.ContentRange = "bytes 1-3/6";
                await ctx.Response.WriteAsync("bcd");
                return;
            }
            ctx.Response.StatusCode = 405;
        });
        await app.StartAsync();
        try
        {
            var endpoint = app.Urls.Single() + "/dav";
            var actual = new OpenList.Drivers.WebDAV.WebDavDriver();
            using var mount = new MountService(driverFactory: _ => actual);
            var storage = new Storage { Id = 45, Driver = "WebDAV", MountPath = "/dav", Addition = JsonSerializer.Serialize(new
            {
                endpoint, root_folder_path = "root", username = "fixture-user", password = "fixture-password", use_basic_auth = true
            }) };
            await mount.LoadAsync(storage);
            var bridge = OfficialStorageSdkCatalog.Bind("legacy-storage-webdav", mount, storage, 1,
                _ => Task.FromResult<Storage?>(storage), (_, _) => Task.FromResult(true));
            await using var session = await bridge.OpenMountAsync(new() { Context = Context("storage:45") }, default);
            var list = await session.ListAsync(new() { ParentPath = "/" }, default);
            await Assert.That(list.Entries.Single(x => x.Name == "a.txt").Size).IsEqualTo(6L);
            await using var range = await session.OpenReadAsync("/a.txt", 1, 3, default);
            using var output = new MemoryStream();
            await range.CopyToAsync(output);
            await Assert.That(Encoding.UTF8.GetString(output.ToArray())).IsEqualTo("bcd");
            ignoredRange = true;
            await Assert.That(await Error(() => session.OpenReadAsync("/a.txt", 1, 3, default))).IsEqualTo(PluginErrorKind.TemporarilyUnavailable);
            await Assert.That(rangeCalls).IsEqualTo(2);
        }
        finally { await app.StopAsync(); }
    }

    private static string DavEntry(string href, bool directory) => "<d:response><d:href>" + href + "</d:href><d:propstat><d:prop><d:resourcetype>" +
        (directory ? "<d:collection/>" : "") + "</d:resourcetype><d:getcontentlength>" + (directory ? "0" : "6") +
        "</d:getcontentlength><d:getlastmodified>Mon, 01 Jan 2024 00:00:00 GMT</d:getlastmodified><d:creationdate>2024-01-01T00:00:00Z</d:creationdate></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response>";

    [Test]
    public async Task CodeArtworkPublicHttpsReader_EnforcesEgressSizeAndNoCredentials()
    {
        var allowed = new Uri("https://fixture.invalid/image.jpg");
        foreach (var blocked in new[] { "http://fixture.invalid/a", "https://127.0.0.1/a", "https://[::1]/a",
            "https://fixture.invalid:444/a", "https://user:password@fixture.invalid/a", "https://host.local/a" })
            await Assert.That(OpenList.Core.Security.SdkPublicHttpsTransport.IsPermitted(new Uri(blocked))).IsFalse();
        await Assert.That(OpenList.Core.Security.SdkPublicHttpsTransport.IsPermitted(allowed)).IsTrue();
        foreach (var blocked in new[] { "127.0.0.1", "10.0.0.1", "169.254.169.254", "192.168.1.1", "100.64.1.1",
            "198.51.100.2", "::1", "fc00::1", "::ffff:127.0.0.1", "2001:db8::1" })
            await Assert.That(OpenList.Core.Security.SdkPublicHttpsTransport.IsPublicAddress(IPAddress.Parse(blocked))).IsFalse();
        await Assert.That(OpenList.Core.Security.SdkPublicHttpsTransport.IsPublicAddress(IPAddress.Parse("8.8.8.8"))).IsTrue();
        bool oversize = false;
        bool redirect = false;
        int hits = 0;
        var http = new StubHttp(req =>
        {
            hits++;
            if (req.Headers.Authorization is not null || req.Headers.Contains("Cookie") || req.Headers.Referrer?.Host != "fixture.invalid")
                return new(HttpStatusCode.BadRequest);
            if (redirect) return new(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://127.0.0.1") } };
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0xff, 0xd8, 0xff, 0x01]) };
            if (oversize) response.Content.Headers.ContentLength = 17000000;
            return response;
        });
        using var transport = http.CreateClient("code-art");
        var actualProviderHttp = new StubHttp(_ => Json("{\"title\":\"Fixture\",\"poster\":\"https://fixture.invalid/image.jpg\"}"));
        var options = new CodeOptions();
        var provider = new CodeMetadataProvider(new CodeSourceChain([new CustomApiCodeSource(actualProviderHttp, options)],
            options, NullLogger<CodeSourceChain>.Instance, new CodeMissMemory()), actualProviderHttp);
        var adapter = OfficialScraperSdkCatalog.Bind("legacy-scraper-code", [provider], "s", 1, _ => Task.FromResult(true),
            trustedCodeArtwork: (path, ct) => OfficialCodeArtworkSdkReader.ReadCoreAsync(path, transport, ct));
        var context = Context("s");
        var details = await adapter.GetDetailsAsync(new() { Context = context, Source = "code", SourceId = "ABP-123" }, default);
        var request = new ScraperArtworkRequest { Context = context, Source = "code", SourceId = "ABP-123", ArtworkId = details.Artworks!.Single().Id };
        await using var result = await adapter.OpenArtworkAsync(request, default);
        await Assert.That(result.ContentType).IsEqualTo("image/jpeg");
        oversize = true;
        await Assert.That(await Error(() => adapter.OpenArtworkAsync(request, default))).IsEqualTo(PluginErrorKind.TemporarilyUnavailable);
        redirect = true;
        await Assert.That(await Error(() => adapter.OpenArtworkAsync(request, default))).IsEqualTo(PluginErrorKind.TemporarilyUnavailable);
        await Assert.That(hits).IsEqualTo(3);
        await Assert.That(await Error(() => OfficialCodeArtworkSdkReader.ReadCoreAsync("https://127.0.0.1/a", transport, default))).IsEqualTo(PluginErrorKind.InvalidRequest);
        await Assert.That(hits).IsEqualTo(3);
    }

    [Test]
    public async Task ActualFtpAndSftpLoopbackHosts_ExistingPasswordMount_ReadOnlyThroughSdk()
    {
        string temp = Path.Combine(Path.GetTempPath(), "ol-sdk-protocol-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            using var source = new MountService();
            var mem = new OpenList.Vfs.MemoryFileSystem();
            using (var file = mem.OpenFile("/a.txt", FileMode.Create, FileAccess.Write))
                file.Write(Encoding.UTF8.GetBytes("abcdef"));
            source.Root.Mount("/fixture", mem);
            int port1 = FreeLoopbackPort(), port2 = FreeLoopbackPort();
            var config = new OpenList.Core.Configuration.AppConfiguration();
            config.Database.DBFile = Path.Combine(temp, "test.db");
            config.SFTP.Enable = true;
            config.SFTP.Listen = "127.0.0.1:" + port2;
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            services.AddLogging();
            services.AddSingleton(config.Database);
            services.AddSingleton(source);
            services.AddDbContext<OpenList.Infrastructure.Data.OpenListDbContext>(o => o.UseSqlite("Data Source=" + config.Database.DBFile + ";Pooling=False"));
            services.AddScoped<IUserService, UserService>();
            services.AddScoped<IMetaService, MetaService>();
            services.AddScoped<FileAccessService>();
            services.AddSingleton<OpenList.Server.Hosting.FtpServerSettingsSource>();
            services.AddFtpServer(s => s.Services
                .AddScoped<FubarDev.FtpServer.AccountManagement.IMembershipProvider, OpenList.Server.Hosting.OpenListFtpMembershipProvider>()
                .AddSingleton<FubarDev.FtpServer.FileSystem.IFileSystemClassFactory, OpenList.Server.Hosting.MountFtpFileSystemFactory>());
            services.Configure<FubarDev.FtpServer.FtpServerOptions>(opts => { opts.ServerAddress = "127.0.0.1"; opts.Port = port1; });
            await using var provider = services.BuildServiceProvider();
            using (var scope = provider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<OpenList.Infrastructure.Data.OpenListDbContext>();
                await db.Database.EnsureCreatedAsync();
                db.Set<User>().Add(new User { Id = 1, Username = "fixture-admin", PasswordHash = UserService.HashPassword("fixture-password") });
                await db.SaveChangesAsync();
            }
            var ftp = provider.GetRequiredService<FubarDev.FtpServer.IFtpServerHost>();
            var sftp = new OpenList.Server.Hosting.SftpHostedService(provider.GetRequiredService<IServiceScopeFactory>(), source,
                Microsoft.Extensions.Options.Options.Create(config), NullLogger<OpenList.Server.Hosting.SftpHostedService>.Instance);
            await ftp.StartAsync(default);
            await sftp.StartAsync(default);
            try
            {
                foreach (var alias in new[] { "FTP", "SFTP" })
                {
                    OpenList.Core.Drivers.Base.DriverBase actual = alias == "FTP"
                        ? new OpenList.Drivers.FtpSftpSmb.FtpDriver() : new OpenList.Drivers.FtpSftpSmb.SftpDriver();
                    using var mount = new MountService(driverFactory: _ => actual);
                    var storage = new Storage { Id = 46, Driver = alias, MountPath = "/remote", Addition = JsonSerializer.Serialize(new
                    {
                        host = "127.0.0.1", port = alias == "FTP" ? port1 : port2, username = "fixture-admin", password = "fixture-password",
                        root_folder_path = "/fixture", use_tls = false
                    }) };
                    await mount.LoadAsync(storage);
                    var bridge = OfficialStorageSdkCatalog.Bind(OfficialStorageSdkCatalog.ProviderIdFor(alias), mount, storage, 1,
                        _ => Task.FromResult<Storage?>(storage), (_, _) => Task.FromResult(true));
                    await using var session = await bridge.OpenMountAsync(new() { Context = Context("storage:46") }, default);
                    var list = await session.ListAsync(new() { ParentPath = "/" }, default);
                    await Assert.That(list.Entries.Single(x => x.Name == "a.txt").Size).IsEqualTo(6L);
                    await Assert.That(session is IStorageWriteSession).IsFalse();
                    await using var read = await session.OpenReadAsync("/a.txt", 1, 3, default);
                    using var output = new MemoryStream();
                    await read.CopyToAsync(output);
                    await Assert.That(Encoding.UTF8.GetString(output.ToArray())).IsEqualTo("bcd");
                }
            }
            finally { await sftp.StopAsync(default); await ftp.StopAsync(default); }
        }
        finally { Directory.Delete(temp, true); }
    }

    private static int FreeLoopbackPort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Test]
    public async Task ActualSmbDriverAndFileStream_ExistingShareConfig_UsesNativeByteOffsetsWithoutSystemShare()
    {
        var proxy = System.Reflection.DispatchProxy.Create<SMBLibrary.Client.ISMBFileStore, SmbStoreFixture>();
        var fixture = (SmbStoreFixture)(object)proxy;
        var actual = new OpenList.Drivers.FtpSftpSmb.SmbDriver
        {
            TestShareFactory = addition =>
            {
                if (addition.Host != "fixture.local" || addition.Share != "fixture-share" ||
                    addition.Username != "fixture-user" || addition.Password != "fixture-password" ||
                    addition.RootFolderPath != "folder") throw new InvalidOperationException("SMB legacy config mismatch.");
                return proxy;
            }
        };
        using var mount = new MountService(driverFactory: _ => actual);
        var storage = new Storage { Id = 47, Driver = "SMB", MountPath = "/smb", Addition =
            "{\"host\":\"fixture.local\",\"share\":\"fixture-share\",\"username\":\"fixture-user\",\"password\":\"fixture-password\",\"root_folder_path\":\"folder\"}" };
        await mount.LoadAsync(storage);
        var bridge = OfficialStorageSdkCatalog.Bind("legacy-storage-smb", mount, storage, 1,
            _ => Task.FromResult<Storage?>(storage), (_, _) => Task.FromResult(true));
        await using var session = await bridge.OpenMountAsync(new() { Context = Context("storage:47") }, default);
        var list = await session.ListAsync(new() { ParentPath = "/" }, default);
        await Assert.That(list.Entries.Single().Size).IsEqualTo(6L);
        await using var read = await session.OpenReadAsync("/a.txt", 1, 3, default);
        using var output = new MemoryStream();
        await read.CopyToAsync(output);
        await Assert.That(Encoding.UTF8.GetString(output.ToArray())).IsEqualTo("bcd");
        await Assert.That(fixture.LastReadOffset).IsEqualTo(1L);
        await Assert.That(fixture.OpenWrites).IsEqualTo(0);
    }

    public class SmbStoreFixture : System.Reflection.DispatchProxy
    {
        public long LastReadOffset { get; private set; } = -1;
        public int OpenWrites { get; private set; }
        private sealed class Handle(string name) { public string Name { get; } = name; public bool Listed; }
        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null || args is null) throw new InvalidOperationException();
            var ok = SMBLibrary.NTStatus.STATUS_SUCCESS;
            switch (targetMethod.Name)
            {
                case "get_MaxReadSize": case "get_MaxWriteSize": return (uint)65536;
                case "CreateFile":
                    var path = (string)args[2]!;
                    var mask = (SMBLibrary.AccessMask)args[3]!;
                    var mode = (SMBLibrary.CreateDisposition)args[6]!;
                    var options = (SMBLibrary.CreateOptions)args[7]!;
                    if (mask.HasFlag(SMBLibrary.AccessMask.GENERIC_WRITE) || mode != SMBLibrary.CreateDisposition.FILE_OPEN) OpenWrites++;
                    args[0] = new Handle(path);
                    args[1] = SMBLibrary.FileStatus.FILE_OPENED;
                    if (path == "folder" && options.HasFlag(SMBLibrary.CreateOptions.FILE_DIRECTORY_FILE) ||
                        path == "folder\\a.txt" && options.HasFlag(SMBLibrary.CreateOptions.FILE_NON_DIRECTORY_FILE)) return ok;
                    return SMBLibrary.NTStatus.STATUS_OBJECT_NAME_NOT_FOUND;
                case "QueryDirectory":
                    var handle = (Handle)args[1]!;
                    if (handle.Listed)
                    {
                        args[0] = new List<SMBLibrary.QueryDirectoryFileInformation>();
                        return SMBLibrary.NTStatus.STATUS_NO_MORE_FILES;
                    }
                    handle.Listed = true;
                    args[0] = new List<SMBLibrary.QueryDirectoryFileInformation> { new SMBLibrary.FileDirectoryInformation
                    { FileName = "a.txt", FileAttributes = SMBLibrary.FileAttributes.Normal } };
                    return ok;
                case "GetFileInformation":
                    args[0] = (SMBLibrary.FileInformationClass)args[2]! == SMBLibrary.FileInformationClass.FileStandardInformation
                        ? new SMBLibrary.FileStandardInformation { EndOfFile = 6 }
                        : new SMBLibrary.FileNetworkOpenInformation { LastWriteTime = DateTime.UtcNow, EndOfFile = 6 };
                    return ok;
                case "ReadFile":
                    LastReadOffset = (long)args[2]!;
                    var count = (int)args[3]!;
                    byte[] data = Encoding.UTF8.GetBytes("abcdef");
                    args[0] = data.Skip((int)LastReadOffset).Take(count).ToArray();
                    return ok;
                case "CloseFile": case "Disconnect": return ok;
                default: throw new InvalidOperationException("Unexpected SMB fixture operation: " + targetMethod.Name);
            }
        }
    }

    [Test]
    public async Task S3ConditionalSdkWrite_RequiresVerifiedBucketAndExactGrant_AtomicFixtureRaces_NoReplay()
    {
        object gate = new();
        byte[]? current = null;
        string? version = null, marker = null;
        bool corruptReceipt = false;
        int physicalWrites = 0, putRequests = 0;
        var http = new StubHttp(req =>
        {
            lock (gate)
            {
                if (req.Method == HttpMethod.Head && req.RequestUri!.AbsolutePath.EndsWith("/fixture-bucket/"))
                {
                    var bucket = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req };
                    bucket.Headers.TryAddWithoutValidation("x-amz-bucket-region", "us-east-1");
                    return bucket;
                }
                if (req.Method == HttpMethod.Head)
                {
                    if (current is null) return new(HttpStatusCode.NotFound) { RequestMessage = req };
                    var head = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req, Content = new ByteArrayContent([]) };
                    head.Content.Headers.ContentLength = current.Length;
                    head.Content.Headers.LastModified = DateTimeOffset.UtcNow;
                    head.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue(version!);
                    head.Headers.TryAddWithoutValidation("x-amz-meta-openlist-id", corruptReceipt ? "wrong-receipt" : marker);
                    return head;
                }
                if (req.Method != HttpMethod.Put) return new(HttpStatusCode.BadRequest) { RequestMessage = req };
                putRequests++;
                var bytes = req.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                string? Read(string header) => req.Headers.TryGetValues(header, out var values) ? values.Single() : null;
                var none = Read("If-None-Match");
                var match = Read("If-Match");
                var signed = System.Web.HttpUtility.ParseQueryString(req.RequestUri!.Query)["X-Amz-SignedHeaders"] ?? "";
                if ((none is null) == (match is null) || !signed.Contains(none is not null ? "if-none-match" : "if-match") ||
                    !signed.Contains("x-amz-checksum-sha256") || !signed.Contains("x-amz-meta-openlist-id") ||
                    Read("x-amz-checksum-sha256") != Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(bytes)) ||
                    !req.RequestUri.AbsolutePath.EndsWith("/folder/file.nfo")) return new(HttpStatusCode.BadRequest);
                if (none == "*" && current is not null || match is not null && match != version)
                    return new(HttpStatusCode.PreconditionFailed) { RequestMessage = req };
                current = bytes;
                marker = Read("x-amz-meta-openlist-id");
                version = "\"" + Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(bytes)) + "\"";
                physicalWrites++;
                var success = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req };
                success.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue(version);
                return success;
            }
        });
        using var transport = http.CreateClient("s3-write-fixture");
        var actual = new OpenList.Drivers.S3.S3Driver { Transport = transport };
        using var mount = new MountService(driverFactory: _ => actual);
        var storage = new Storage { Id = 48, Driver = "S3", MountPath = "/s3", Addition =
            "{\"endpoint\":\"https://fixture.invalid\",\"access_key_id\":\"fixture-key\",\"secret_access_key\":\"fixture-secret\",\"bucket\":\"fixture-bucket\",\"root_folder_path\":\"/folder\",\"direct_upload\":true,\"sdk_match_version\":true}" };
        await mount.LoadAsync(storage);
        var noGrant = OfficialStorageSdkCatalog.Bind("legacy-storage-s3", mount, storage, 1,
            _ => Task.FromResult<Storage?>(storage), (_, _) => Task.FromResult(true));
        var context = Context("storage:48");
        await using (var closed = await noGrant.OpenMountAsync(new() { Context = context }, default))
            await Assert.That(closed is IStorageWriteSession).IsFalse();
        bool authorized = true;
        var permissions = new System.Collections.Concurrent.ConcurrentBag<OfficialStorageWriteAuthorization>();
        var bridge = OfficialStorageSdkCatalog.Bind("legacy-storage-s3", mount, storage, 1,
            _ => Task.FromResult<Storage?>(storage), (_, _) => Task.FromResult(true),
            (grant, _) => { permissions.Add(grant); return Task.FromResult(authorized && grant.VirtualPath == "/s3/file.nfo"); });
        await using var session = await bridge.OpenMountAsync(new() { Context = context }, default);
        var writer = (IStorageWriteSession)session;
        await Assert.That(session is IStorageMoveSession).IsFalse();
        StorageWriteRequest Req(string body, StorageWriteMode mode, string? expected = null) => new()
        {
            Context = context, Path = "/file.nfo", Content = new MemoryStream(Encoding.UTF8.GetBytes(body)),
            Length = Encoding.UTF8.GetByteCount(body), Mode = mode, ExpectedVersion = expected
        };
        var created = await Task.WhenAll(writer.WriteAsync(Req("one", StorageWriteMode.CreateOnly), default),
            writer.WriteAsync(Req("two", StorageWriteMode.CreateOnly), default));
        await Assert.That(created.Count(x => x.Outcome == StorageWriteOutcome.Created)).IsEqualTo(1);
        await Assert.That(created.Count(x => x.Outcome == StorageWriteOutcome.Conflict)).IsEqualTo(1);
        await Assert.That(physicalWrites).IsEqualTo(1);
        var etag = created.Single(x => x.Outcome == StorageWriteOutcome.Created).Object!.Version;
        var updated = await Task.WhenAll(writer.WriteAsync(Req("three", StorageWriteMode.MatchVersion, etag), default),
            writer.WriteAsync(Req("four", StorageWriteMode.MatchVersion, etag), default));
        await Assert.That(updated.Count(x => x.Outcome == StorageWriteOutcome.Updated)).IsEqualTo(1);
        await Assert.That(updated.Count(x => x.Outcome == StorageWriteOutcome.Conflict)).IsEqualTo(1);
        await Assert.That(physicalWrites).IsEqualTo(2);
        await Assert.That(permissions.All(x => x.VirtualPath == "/s3/file.nfo" && x.Sha256.Length == 64)).IsTrue();
        int before = putRequests;
        await Assert.That((await writer.WriteAsync(Req("unsafe", StorageWriteMode.Overwrite), default)).Outcome).IsEqualTo(StorageWriteOutcome.NotSupported);
        authorized = false;
        await Assert.That(await Error(() => writer.WriteAsync(Req("unsafe", StorageWriteMode.MatchVersion, version), default))).IsEqualTo(PluginErrorKind.InvalidRequest);
        await Assert.That(putRequests).IsEqualTo(before);
        authorized = true;
        corruptReceipt = true;
        PluginException? unknown = null;
        try { await writer.WriteAsync(Req("reconcile", StorageWriteMode.MatchVersion, version), default); }
        catch (PluginException e) { unknown = e; }
        await Assert.That(unknown).IsNotNull();
        await Assert.That(unknown!.Kind).IsEqualTo(PluginErrorKind.Unknown);
        await Assert.That(unknown.Retryable).IsFalse();
        await Assert.That(putRequests).IsEqualTo(before + 1);
        await Assert.That(physicalWrites).IsEqualTo(3);
        using var otherTransport = http.CreateClient("s3-write-unverified");
        var unverifiedMatch = new OpenList.Drivers.S3.S3Driver { Transport = otherTransport };
        using var otherMount = new MountService(driverFactory: _ => unverifiedMatch);
        var otherStorage = new Storage { Id = 49, Driver = "S3", MountPath = "/other",
            Addition = storage.Addition.Replace("\"sdk_match_version\":true", "\"sdk_match_version\":false") };
        await otherMount.LoadAsync(otherStorage);
        var other = OfficialStorageSdkCatalog.Bind("legacy-storage-s3", otherMount, otherStorage, 1,
            _ => Task.FromResult<Storage?>(otherStorage), (_, _) => Task.FromResult(true), (_, _) => Task.FromResult(true));
        await using var otherSession = await other.OpenMountAsync(new() { Context = Context("storage:49") }, default);
        var unsupported = await ((IStorageWriteSession)otherSession).WriteAsync(new()
        { Context = Context("storage:49"), Path = "/file.nfo", Mode = StorageWriteMode.MatchVersion,
          ExpectedVersion = version, Content = new MemoryStream([1]), Length = 1 }, default);
        await Assert.That(unsupported.Outcome).IsEqualTo(StorageWriteOutcome.NotSupported);
        await Assert.That(physicalWrites).IsEqualTo(3);
    }

    [Test]
    public async Task S3ExactObjectStat_OnlyAuthorizedSignedHead404IsNotFound()
    {
        const string filename = "no +#.nfo";
        const string expectedPath = "/fixture-bucket/folder/no%20%2B%23.nfo";
        var mode = "missing";
        bool listFails = false, allowed = true;
        int exactHeads = 0, listCalls = 0;
        var http = new StubHttp(req =>
        {
            var uri = req.RequestUri!;
            if (req.Method == HttpMethod.Head && uri.AbsolutePath.TrimEnd('/') == "/fixture-bucket")
            {
                var bucket = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req };
                bucket.Headers.TryAddWithoutValidation("x-amz-bucket-region", "us-east-1");
                return bucket;
            }
            if (req.Method == HttpMethod.Get && uri.Query.Contains("list-type=2"))
            {
                listCalls++;
                if (listFails) return new(HttpStatusCode.ServiceUnavailable) { RequestMessage = req };
                return new(HttpStatusCode.OK) { RequestMessage = req, Content = new StringContent(
                    "<ListBucketResult xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\"><Name>fixture-bucket</Name><Prefix>folder/</Prefix><KeyCount>0</KeyCount><MaxKeys>1000</MaxKeys><IsTruncated>false</IsTruncated></ListBucketResult>",
                    Encoding.UTF8, "application/xml") };
            }
            if (req.Method != HttpMethod.Head || uri.AbsolutePath != expectedPath)
                return new(HttpStatusCode.BadRequest) { RequestMessage = req };
            exactHeads++;
            if (!VerifyExactHeadSignature(uri, "fixture-token", "fixture-secret"))
                return new(HttpStatusCode.Forbidden) { RequestMessage = req };
            if (mode == "timeout") throw new TaskCanceledException("synthetic HEAD timeout");
            if (mode == "network") throw new HttpRequestException("synthetic HEAD socket failure");
            if (mode == "forbidden") return new(HttpStatusCode.Forbidden) { RequestMessage = req };
            if (mode == "redirect") return new(HttpStatusCode.TemporaryRedirect)
            {
                RequestMessage = req, Headers = { Location = new Uri("https://different.invalid/file") }
            };
            if (mode == "server") return new(HttpStatusCode.ServiceUnavailable) { RequestMessage = req };
            if (mode == "missingLength") return new(HttpStatusCode.OK) { RequestMessage = req };
            if (mode == "present")
            {
                var present = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = req, Content = new ByteArrayContent([]) };
                present.Content.Headers.ContentLength = 7;
                present.Content.Headers.LastModified = DateTimeOffset.Parse("2026-12-30T00:00:00Z");
                present.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"ABC123\"");
                return present;
            }
            var missing = new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = req };
            if (mode == "missing") missing.Headers.TryAddWithoutValidation("x-amz-error-code", "NoSuchKey");
            if (mode == "bucket") missing.Headers.TryAddWithoutValidation("x-amz-error-code", "NoSuchBucket");
            if (mode == "unknown404") missing.Headers.TryAddWithoutValidation("x-amz-error-code", "UnrelatedProviderError");
            if (mode == "wrongObject") missing.RequestMessage = new(HttpMethod.Head, "https://fixture.invalid/other/key");
            return missing;
        });
        using var transport = http.CreateClient("s3-exact-head");
        var actual = new OpenList.Drivers.S3.S3Driver { Transport = transport };
        using var mount = new MountService(driverFactory: _ => actual);
        var storage = new Storage { Id = 50, Driver = "S3", MountPath = "/s3", Addition =
            "{\"endpoint\":\"https://fixture.invalid\",\"access_key_id\":\"fixture-key\",\"secret_access_key\":\"fixture-secret\",\"session_token\":\"fixture-token\",\"bucket\":\"fixture-bucket\",\"root_folder_path\":\"/folder\"}" };
        await mount.LoadAsync(storage);
        var bridge = OfficialStorageSdkCatalog.Bind("legacy-storage-s3", mount, storage, 1,
            _ => Task.FromResult<Storage?>(storage), (path, _) => Task.FromResult(path == "/s3" || allowed));
        await using var session = await bridge.OpenMountAsync(new() { Context = Context("storage:50") }, default);
        var list = await session.ListAsync(new() { ParentPath = "/" }, default);
        await Assert.That(list.Entries.Count).IsEqualTo(0);
        await Assert.That(list.Complete).IsFalse();
        await Assert.That(exactHeads).IsEqualTo(0);
        await Assert.That(await Error(() => session.StatAsync("/" + filename, default))).IsEqualTo(PluginErrorKind.NotFound);
        mode = "bare404";
        await Assert.That(await Error(() => session.StatAsync("/" + filename, default))).IsEqualTo(PluginErrorKind.NotFound);
        foreach (var bad in new[] { "forbidden", "timeout", "network", "bucket", "unknown404", "wrongObject", "redirect", "server", "missingLength" })
        {
            mode = bad;
            await Assert.That(await Error(() => session.StatAsync("/" + filename, default))).IsEqualTo(PluginErrorKind.TemporarilyUnavailable);
        }
        mode = "present";
        var stat = await session.StatAsync("/" + filename, default);
        await Assert.That(stat.Size).IsEqualTo(7L);
        await Assert.That(stat.Version).IsEqualTo("\"ABC123\"");
        await Assert.That(stat.StableId).IsNull();
        await Assert.That(stat.ModifiedAt).IsEqualTo(DateTimeOffset.Parse("2026-12-30T00:00:00Z"));
        var before = exactHeads;
        allowed = false;
        await Assert.That(await Error(() => session.StatAsync("/" + filename, default))).IsEqualTo(PluginErrorKind.InvalidRequest);
        await Assert.That(exactHeads).IsEqualTo(before);
        allowed = true;
        listFails = true;
        mode = "missing";
        await Assert.That(await Error(() => session.StatAsync("/" + filename, default))).IsEqualTo(PluginErrorKind.TemporarilyUnavailable);
        await Assert.That(exactHeads).IsEqualTo(before);
        await Assert.That(listCalls > 0).IsTrue();
    }

    private static bool VerifyExactHeadSignature(Uri uri, string token, string secret)
    {
        var q = System.Web.HttpUtility.ParseQueryString(uri.Query);
        if (q["X-Amz-Algorithm"] != "AWS4-HMAC-SHA256" || q["X-Amz-Security-Token"] != token ||
            q["X-Amz-SignedHeaders"] != "host" || q["X-Amz-Expires"] != "60" ||
            q["X-Amz-Credential"] is not string credential || !credential.StartsWith("fixture-key/", StringComparison.Ordinal) ||
            q["X-Amz-Date"] is not string date || date.Length < 8) return false;
        string scope = credential["fixture-key/".Length..];
        string[] parts = scope.Split('/');
        if (parts.Length != 4 || parts[0] != date[..8] || parts[1] != "us-east-1" || parts[2] != "s3" || parts[3] != "aws4_request") return false;
        string canonicalQuery = string.Join("&", q.AllKeys.Where(k => k != "X-Amz-Signature").OrderBy(k => k, StringComparer.Ordinal)
            .Select(k => Uri.EscapeDataString(k!) + "=" + Uri.EscapeDataString(q[k!]!)));
        string canonical = "HEAD\n" + uri.AbsolutePath + "\n" + canonicalQuery + "\nhost:" + uri.Authority + "\n\nhost\nUNSIGNED-PAYLOAD";
        static byte[] Mac(byte[] key, string value) => System.Security.Cryptography.HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(value));
        byte[] signingKey = Mac(Mac(Mac(Mac(Encoding.UTF8.GetBytes("AWS4" + secret), parts[0]), parts[1]), "s3"), "aws4_request");
        string hashed = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        return q["X-Amz-Signature"] == Convert.ToHexStringLower(Mac(signingKey, "AWS4-HMAC-SHA256\n" + date + "\n" + scope + "\n" + hashed));
    }

    private static HttpResponseMessage Json(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
    private sealed class StubHttp(Func<HttpRequestMessage, HttpResponseMessage> responder) : IHttpClientFactory
    {
        public int Count { get; private set; }
        public HttpClient CreateClient(string name) => new(new Handler(this, responder));
        private sealed class Handler(StubHttp parent, Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            { parent.Count++; return Task.FromResult(responder(request)); }
        }
    }
    private sealed class Settings(string? key) : ISettingService
    {
        public Task<Resp<SettingItem>> GetAsync(string name, CancellationToken ct = default) => Task.FromResult(
            name == "media_tmdb_api_key" && key is not null ? Resp<SettingItem>.Ok(new SettingItem { Key = name, Value = key }) : Resp<SettingItem>.Fail("missing", 404));
        public Task<Resp<List<SettingItem>>> ListAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp> SaveAsync(List<SettingItem> items, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp> DeleteAsync(string key, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp<List<SettingItem>>> DefaultAsync(string? group = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp> ResetTokenAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp<Dictionary<string, string>>> GetPublicAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp<string[]>> GetOfflineDownloadToolsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp<string[]>> GetArchiveExtensionsAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }
}
