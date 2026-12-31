using System.Net;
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
        var http = new StubHttp(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("user/getDriveInfo")) return Json("{\"user_id\":\"sdk-fixture-user\",\"resource_drive_id\":\"fixture-drive\",\"default_drive_id\":\"fixture-drive\"}");
            if (url.Contains("openFile/list")) return Json("{\"items\":[{\"file_id\":\"fixture-file\",\"name\":\"a.txt\",\"type\":\"file\",\"size\":6}],\"next_marker\":\"\"}");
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
        await Assert.That(list.Complete).IsFalse();
        await Assert.That(session is IStorageWriteSession).IsFalse();
        await using var read = await session.OpenReadAsync("/a.txt", 1, 3, default);
        using var output = new MemoryStream();
        await read.CopyToAsync(output);
        await Assert.That(Encoding.UTF8.GetString(output.ToArray())).IsEqualTo("bcd");
        await Assert.That(rangeCalls).IsEqualTo(1);
        await Assert.That(ReferenceEquals(actual, mount.FindMountedDriver("/ali"))).IsTrue();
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
