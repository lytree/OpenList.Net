using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Endpoints;
using OpenList.Media.Services;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class StandaloneFullEdgeRegressionTests
{
    private static async Task<JsonElement> Api(HttpClient client, string path, object? body = null, int code = 200)
    {
        using var response = body == null ? await client.GetAsync("/api/" + path) : await client.PostAsJsonAsync("/api/" + path, body);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That((int)response.StatusCode).IsEqualTo(200);
        await Assert.That(json.GetProperty("code").GetInt32()).IsEqualTo(code);
        return json.TryGetProperty("data", out var data) ? data : default;
    }

    private static async Task Login(HttpClient client, string username, string password)
    {
        var login = await Api(client, "auth/login", new { username, password });
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", login.GetProperty("token").GetString());
    }

    [Test]
    public async Task Manual_history_and_metadata_panel_visible_current_scope_in_real_isolated_edge()
    {
        var script = Environment.GetEnvironmentVariable("OPENLIST_STANDALONE_FULL_EDGE_SCRIPT");
        if (string.IsNullOrWhiteSpace(script)) return;
        if (!OperatingSystem.IsWindows() || !File.Exists(script)) throw new InvalidOperationException("isolated Edge script missing");
        await using var factory = new TestWebAppFactory(false, s =>
        {
            s.Replace(ServiceDescriptor.Singleton(new StandaloneWorkRuntime(true, 1)));
            s.Replace(ServiceDescriptor.Singleton(new PrimaryMetadataRuntime(true)));
            s.Replace(ServiceDescriptor.Singleton(new StandaloneMetadataRuntime(true)));
            s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true)));
            s.Replace(ServiceDescriptor.Singleton(new MediaGraphConsumerRuntime(true, 1)));
            s.AddSingleton(new GlobalTokenEpoch(null));
        });
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient(); using var reader = factory.CreateClient(); using var other = factory.CreateClient();
        if (!admin.BaseAddress!.IsLoopback || admin.BaseAddress.Port is 5244 or 8787)
            throw new InvalidOperationException("not an independent loopback fixture");
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("edge-standalone-full/ordinary.txt", [1, 2]);
        await factory.SeedUserAsync("qa-edge-reader", "synthetic-edge-reader");
        await factory.SeedUserAsync("qa-edge-other", "synthetic-edge-other");
        await Login(admin, "admin", "admin"); await Login(reader, "qa-edge-reader", "synthetic-edge-reader"); await Login(other, "qa-edge-other", "synthetic-edge-other");
        var lib = await Api(admin, "media/manage/library/libraries", new { name = "Synthetic full Edge private", path = "/test/edge-standalone-full", type = 2, auto_scan = false, @private = true });
        var libraryId = lib.GetProperty("id").GetInt64();
        var create = "media/manage/standalone-works/libraries/" + libraryId;
        var preview = await Api(admin, create + "/preview", new { title = "Synthetic original work", type = 0, year = 2025, overview = "Initial synthetic overview" });
        var created = await Api(admin, create + "/confirm", new { previewId = preview.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() });
        var itemId = created.GetProperty("result").GetProperty("itemId").GetInt64();
        long readerId, otherId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            readerId = await db.Users.Where(u => u.Username == "qa-edge-reader").Select(u => u.Id).SingleAsync();
            otherId = await db.Users.Where(u => u.Username == "qa-edge-other").Select(u => u.Id).SingleAsync();
        }
        foreach (var userId in new[] { readerId, otherId })
            await Api(admin, "media/manage/resource-graph/reader-grants", new { requestId = Guid.NewGuid(), userId, libraryId, itemId = 0L, unitId = Guid.Empty, fileId = 0L, allowed = true, expectedRevision = (long?)null });
        var manage = $"media/manage/standalone-metadata/libraries/{libraryId}/works/{itemId}";
        var readers = await Api(admin, manage + "/readers");
        var row = readers.GetProperty("readers").EnumerateArray().Single(r => r.GetProperty("userId").GetInt64() == readerId);
        await Api(admin, manage + "/grant", new { requestId = Guid.NewGuid(), userId = readerId, allowed = true,
            libraryRevision = row.GetProperty("libraryRevision").GetInt64(), expectedRevision = (long?)null, scopeDigest = row.GetProperty("scopeDigest").GetString() });
        var read = $"media/standalone-metadata/libraries/{libraryId}/works/{itemId}";
        await Api(reader, read); await Api(other, read, code:404);
        var info = new System.Diagnostics.ProcessStartInfo("node") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(script)! };
        foreach(var arg in new[]{ script, admin.BaseAddress.GetLeftPart(UriPartial.Authority), libraryId.ToString(), itemId.ToString(), readerId.ToString() }) info.ArgumentList.Add(arg);
        string Token(HttpClient client) => client.DefaultRequestHeaders.GetValues("Authorization").Single();
        var tokens = new[] { Token(admin), Token(reader), Token(other) };
        info.Environment["OPENLIST_EDGE_ADMIN_TOKEN"] = tokens[0]; info.Environment["OPENLIST_EDGE_READER_TOKEN"] = tokens[1]; info.Environment["OPENLIST_EDGE_OTHER_TOKEN"] = tokens[2];
        using var process = System.Diagnostics.Process.Start(info) ?? throw new InvalidOperationException("Edge unavailable");
        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try { await process.WaitForExitAsync(timeout.Token); } catch (OperationCanceledException) { process.Kill(entireProcessTree:true); throw; }
        string Redact(string output) { foreach (var token in tokens) output = output.Replace(token, "[synthetic token redacted]", StringComparison.Ordinal); return output; }
        var output = Redact(await stdout); Console.WriteLine(output);
        if(process.ExitCode != 0) throw new InvalidOperationException(output + "\n" + Redact(await stderr));
        await Assert.That(output.Contains("PASS actual manual history and exact metadata-only panel", StringComparison.Ordinal)).IsTrue();
        await Api(reader, read, code:404); await Api(other, read, code:404);
        await using var final = factory.Services.CreateAsyncScope();
        var verify = final.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var work = await verify.MediaItems.IgnoreQueryFilters().SingleAsync(i => i.Id == itemId);
        await Assert.That(work.Title).IsEqualTo("Synthetic corrected work");
        await Assert.That(work.Year).IsNull(); await Assert.That(work.Revision).IsEqualTo(2L);
        await Assert.That(work.WorkOrigin == MediaWorkOrigin.Standalone && work.DirectoryPath == null && work.MetadataProvider == null).IsTrue();
        await Assert.That(await verify.Set<WorkMetadataRevision>().CountAsync(r => r.ItemId == itemId)).IsEqualTo(1);
        await Assert.That(await verify.Set<ResourceGraphReceipt>().CountAsync(r => r.ResultJson.Contains("standalone_manual_metadata_v1"))).IsEqualTo(1);
        await Assert.That(await verify.Set<WorkMetadataOperation>().AnyAsync(r => r.ItemId == itemId)).IsFalse();
        await Assert.That(await verify.Set<WorkMetadataAsset>().AnyAsync(r => r.ItemId == itemId)).IsFalse();
        await Assert.That(await verify.MediaFiles.IgnoreQueryFilters().AnyAsync(f => f.ItemId == itemId)).IsFalse();
        await Assert.That(await verify.Set<MediaPlaybackUnit>().AnyAsync(u => u.ItemId == itemId)).IsFalse();
        await Assert.That(await verify.Set<MediaFileResourceLink>().AnyAsync(f => f.ItemId == itemId)).IsFalse();
        await Assert.That(await verify.Set<MediaLibrarySourceLink>().AnyAsync(f => f.ItemId == itemId)).IsFalse();
        await Assert.That(await verify.Set<MediaGraphConsumerGrant>().AnyAsync(g => g.ItemId == itemId && (g.Allowed || g.UnitId != Guid.Empty || g.FileId != 0))).IsFalse();
    }
}
