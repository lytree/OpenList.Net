using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Services;
using OpenList.Plugin.Hosting;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class OfficialPrimaryMetadataResolverTests
{
    private sealed class SyntheticHttp : HttpMessageHandler
    {
        internal int Requests;
        internal string Poster = "/poster-fixture.jpg";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            if (request.RequestUri!.Host == "image.tmdb.org")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content =
                    new ByteArrayContent(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jP1sAAAAASUVORK5CYII=")) });
            if (request.RequestUri.Host != "api.themoviedb.org" || !request.RequestUri.Query.Contains("api_key=synthetic-token"))
                throw new InvalidOperationException("Unexpected synthetic provider request");
            var json = request.RequestUri.AbsolutePath.Contains("/search/")
                ? """{"results":[{"id":42,"title":"Fixture","release_date":"2020-01-01"}]}"""
                : $$$"""{"id":42,"title":"Fixture","overview":"Provider overview","release_date":"2020-01-01","poster_path":"{{{Poster}}}","genres":[{"name":"Drama"}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                 { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    private static async Task<JsonElement> Api(HttpClient client, string path, object? body = null, bool put = false)
    {
        using var response = body is null ? await client.GetAsync("/api/" + path)
            : put ? await client.PutAsJsonAsync("/api/" + path, body) : await client.PostAsJsonAsync("/api/" + path, body);
        await Assert.That((int)response.StatusCode).IsEqualTo(200);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).Clone();
    }

    [Test]
    public async Task Actual_Primary_Endpoint_Uses_Trusted_Scraper_And_Denies_Changed_Source_And_Quiesced_Host()
    {
        var root = Path.Combine(Path.GetTempPath(), "ol-primary-sdk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var previousData = Environment.GetEnvironmentVariable("OpenList__Plugins__DataDirectory");
        var previousPre = Environment.GetEnvironmentVariable("OpenList__Plugins__PreinstalledDirectory");
        Environment.SetEnvironmentVariable("OpenList__Plugins__DataDirectory", Path.Combine(root, "data"));
        Environment.SetEnvironmentVariable("OpenList__Plugins__PreinstalledDirectory", Path.Combine(root, "preinstalled"));
        try
        {
            var http = new SyntheticHttp();
            await using var factory = new TestWebAppFactory(false, services =>
            {
                services.Replace(ServiceDescriptor.Singleton(new PrimaryMetadataRuntime(true)));
                services.AddHttpClient("tmdb").ConfigurePrimaryHttpMessageHandler(() => http);
            });
            factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
            using var client = factory.CreateClient();
            var login = await Api(client, "auth/login", new { username = "admin", password = "admin" });
            client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", login.GetProperty("data").GetProperty("token").GetString());
            await factory.SetSettingAsync("media_tmdb_api_key", "synthetic-token");
            long libId, workId;
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var library = new MediaLibrary { Name = "Synthetic SDK", Path = "/synthetic", AutoScan = false };
                db.Add(library); await db.SaveChangesAsync();
                var item = new MediaItem { LibraryId = library.Id, DirectoryPath = "/synthetic/work", Title = "Manual title",
                    Type = MediaLibraryType.Movie, Revision = 2, FieldOwnersJson = MediaFieldOwners.Serialize(new Dictionary<string,string> { ["title"] = "manual" }) };
                db.Add(item); await db.SaveChangesAsync();
                db.Add(new MediaWorkOwnership { ItemId = item.Id, PrimaryLibraryId = library.Id, Revision = 1 });
                db.Add(new MediaLibraryItemLink { ItemId = item.Id, LibraryId = library.Id });
                await db.SaveChangesAsync();
                (libId, workId) = (library.Id, item.Id);
            }
            string policy = $"media/manage/library/{libId}/primary-metadata-policy";
            string work = $"media/manage/works/{workId}";
            var unknown = await Api(client, policy, new { expectedRevision = 0, mode = "manual", sources = new[] { "manual" }, language = "zh-CN" }, true);
            await Assert.That(unknown.GetProperty("code").GetInt32()).IsEqualTo(409);
            var saved = await Api(client, policy, new { expectedRevision = 0, mode = "manual", sources = new[] { "tmdb" }, language = "zh-CN" }, true);
            await Assert.That(saved.GetProperty("code").GetInt32()).IsEqualTo(200);
            var first = await Api(client, work + "/scrape/preview", new { source = "tmdb", externalId = "42" });
            await Assert.That(first.GetProperty("code").GetInt32()).IsEqualTo(200);
            var firstData = first.GetProperty("data");
            var poster = firstData.GetProperty("candidate").GetProperty("posterPath").GetString()!;
            await Assert.That(poster.StartsWith("official-artwork:v1:")).IsTrue();
            await Assert.That(firstData.GetRawText().Contains("poster-fixture")).IsFalse();
            var operation = firstData.GetProperty("operationId").GetGuid();
            http.Poster = "/changed-fixture.jpg";
            var stale = await Api(client, work + "/scrape/apply", new { operationId = operation });
            await Assert.That(stale.GetProperty("code").GetInt32()).IsEqualTo(409);
            var second = await Api(client, work + "/scrape/preview", new { source = "tmdb", externalId = "42" });
            await Assert.That(second.GetProperty("code").GetInt32()).IsEqualTo(200);
            var apply = await Api(client, work + "/scrape/apply", new { operationId = second.GetProperty("data").GetProperty("operationId").GetGuid() });
            await Assert.That(apply.GetProperty("code").GetInt32()).IsEqualTo(200);
            using (var scope = factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                var item = await db.MediaItems.SingleAsync(x => x.Id == workId);
                await Assert.That(item.Title).IsEqualTo("Manual title");
                await Assert.That(item.Overview).IsEqualTo("Provider overview");
                await Assert.That(await db.Set<WorkMetadataRevision>().CountAsync()).IsEqualTo(1);
                await Assert.That(await db.Set<WorkMetadataAsset>().CountAsync()).IsEqualTo(1);
                await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(0);
                var context = (await PrimaryMetadataService.CaptureAsync(db, workId, default))!.Stamp;
                var resolver = scope.ServiceProvider.GetRequiredService<IPrimaryMetadataProviderResolver>();
                var binding = new PrimaryMetadataProviderContext(context.ItemId, context.LibraryId, context.OwnershipRevision,
                    context.PolicyRevision, context.ItemRevision, context.ItemFingerprint);
                await Assert.That(await resolver.ResolveAsync(binding with { ItemFingerprint = "wrong" }, "tmdb", default)).IsNull();
                await Assert.That(await resolver.ResolveAsync(binding, "code", default)).IsNull();
            }
            int requests = http.Requests;
            var host = factory.Services.GetRequiredService<PluginHost>();
            var installer = factory.Services.GetRequiredService<PluginInstaller>();
            var disable = installer.PreviewAction("official.legacy-scraper-tmdb", "disable");
            installer.ConfirmAction(disable.PreviewId, "primary-sdk-disable");
            await Assert.That(host.Find("official.legacy-scraper-tmdb")!.DispatchAvailable).IsFalse();
            var unavailable = await Api(client, work + "/scrape/preview", new { source = "tmdb", externalId = "42" });
            await Assert.That(unavailable.GetProperty("code").GetInt32()).IsEqualTo(409);
            await Assert.That(http.Requests).IsEqualTo(requests);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OpenList__Plugins__DataDirectory", previousData);
            Environment.SetEnvironmentVariable("OpenList__Plugins__PreinstalledDirectory", previousPre);
            Directory.Delete(root, true);
        }
    }
}