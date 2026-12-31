using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenList.Infrastructure.Services;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Endpoints;
using OpenList.Media.Services;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public sealed class ResourceGraphManagementApiTests
{
    private sealed record FixtureIds(long LibraryId, long ItemId, long One, long Two, long Hidden);

    private static async Task<FixtureIds> SeedAsync(TestWebAppFactory factory)
    {
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("qa/one.mp4", [1, 2, 3, 4]);
        await factory.WriteFileAsync("qa/two.mp4", [5, 6, 7, 8]);
        await factory.WriteFileAsync("qa/hidden.mp4", [9, 10, 11, 12]);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var now = DateTimeOffset.UtcNow;
        var library = new MediaLibrary { Name = "Graph QA only", Path = "/test/qa", AutoScan = false, CreatedAt = now, UpdatedAt = now };
        db.Add(library);
        await db.SaveChangesAsync();
        var item = new MediaItem { LibraryId = library.Id, DirectoryPath = library.Path, Title = "Synthetic work",
            Revision = 2, CreatedAt = now, UpdatedAt = now };
        db.Add(item); await db.SaveChangesAsync();
        MediaFile File(string name) => new() { ItemId = item.Id, Path = "/test/qa/" + name, Size = 4,
            Availability = MediaAvailability.Available, Revision = 3, CreatedAt = now };
        var one = File("one.mp4"); var two = File("two.mp4"); var hidden = File("hidden.mp4");
        db.AddRange(one, two, hidden); await db.SaveChangesAsync();
        db.Add(new MediaDisplaySuppression { FileId = hidden.Id, ItemId = item.Id, LibraryId = library.Id });
        db.Add(new UserMediaFileState { UserId = 33, ItemId = item.Id, FileId = one.Id, PositionSeconds = 8, UpdatedAt = now });
        await db.SaveChangesAsync();
        return new FixtureIds(library.Id, item.Id, one.Id, two.Id, hidden.Id);
    }

    private static async Task<JsonElement> Api(HttpClient client, string path, object? body = null)
    {
        using var response = body == null ? await client.GetAsync("/api/" + path)
            : await client.PostAsJsonAsync("/api/" + path, body);
        await Assert.That((int)response.StatusCode).IsEqualTo(200);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).Clone();
    }

    private static async Task Login(HttpClient client)
    {
        var login = await Api(client, "auth/login", new { username = "admin", password = "admin" });
        await Assert.That(login.GetProperty("code").GetInt32()).IsEqualTo(200);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", login.GetProperty("data").GetProperty("token").GetString());
    }

    [Test]
    public async Task Default_Runtime_Closed_And_Anonymous_Management_Is_Denied()
    {
        await using var factory = new TestWebAppFactory(false);
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient();
        using var guest = factory.CreateClient();
        await Assert.That(admin.BaseAddress!.IsLoopback && admin.BaseAddress.Port != 5244).IsTrue();
        var ids = await SeedAsync(factory);
        var path = $"media/manage/works/{ids.ItemId}/resource-graph";
        using var anonymous = await guest.GetAsync("/api/" + path);
        await Assert.That((int)anonymous.StatusCode).IsEqualTo(401);
        await Login(admin);
        var status = (await Api(admin, path)).GetProperty("data");
        await Assert.That(status.GetProperty("enabled").GetBoolean()).IsFalse();
        await Assert.That(status.GetProperty("visibility").GetString()).IsEqualTo("shadow_only");
        await Assert.That(status.GetProperty("files").GetArrayLength()).IsEqualTo(2);
        await Assert.That((await Api(admin, path + "/association/preview", new { fileId = ids.One })).GetProperty("code").GetInt32()).IsEqualTo(403);
        await Assert.That((await Api(admin, path + "/association/confirm", new { previewId = Guid.NewGuid(), requestId = Guid.NewGuid() })).GetProperty("code").GetInt32()).IsEqualTo(403);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(0);
        await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(3);
    }

    [Test]
    public async Task Isolated_Ntfs_Manual_Preview_Confirm_Requires_Same_Session_Current_Native_Source_And_Exact_Receipt()
    {
        await using var factory = new TestWebAppFactory(false, s => { s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true))); s.AddSingleton(new GlobalTokenEpoch(null)); });
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient();
        using var other = factory.CreateClient();
        var ids = await SeedAsync(factory);
        await Login(admin); await Login(other);
        var path = $"media/manage/works/{ids.ItemId}/resource-graph";
        if (!OperatingSystem.IsWindows())
        {
            await Assert.That((await Api(admin, path)).GetProperty("data").GetProperty("enabled").GetBoolean()).IsFalse();
            await Assert.That((await Api(admin, path + "/association/preview", new { fileId = ids.One })).GetProperty("code").GetInt32()).IsEqualTo(403);
            return;
        }
        var status = (await Api(admin, path)).GetProperty("data");
        await Assert.That(status.GetProperty("enabled").GetBoolean()).IsTrue();
        await Assert.That(status.GetProperty("primaryLibraryId").GetInt64()).IsEqualTo(ids.LibraryId);
        await Assert.That((await Api(admin, path + "/association/preview", new { fileId = ids.Hidden })).GetProperty("code").GetInt32()).IsEqualTo(409);
        var crossOrigin = new HttpRequestMessage(HttpMethod.Post, "/api/" + path + "/association/preview")
        { Content = JsonContent.Create(new { fileId = ids.One }) };
        crossOrigin.Headers.TryAddWithoutValidation("Origin", "https://outside.invalid");
        using (var rejected = await admin.SendAsync(crossOrigin))
            await Assert.That((await rejected.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetInt32()).IsEqualTo(403);
        var previewResponse = await Api(admin, path + "/association/preview", new { fileId = ids.One });
        await Assert.That(previewResponse.GetProperty("code").GetInt32()).IsEqualTo(200);
        var preview = previewResponse.GetProperty("data");
        await Assert.That(preview.GetProperty("visibility").GetString()).IsEqualTo("shadow_only");
        await Assert.That(preview.GetProperty("primaryLibraryId").GetInt64()).IsEqualTo(ids.LibraryId);
        var previewId = preview.GetProperty("previewId").GetGuid();
        var requestId = Guid.NewGuid();
        var confirm = new { previewId, requestId };
        await Assert.That((await Api(other, path + "/association/confirm", confirm)).GetProperty("code").GetInt32()).IsEqualTo(409);
        using (var before = factory.Services.CreateScope())
            await Assert.That(await before.ServiceProvider.GetRequiredService<OpenListDbContext>().Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(0);
        var result = await Api(admin, path + "/association/confirm", confirm);
        await Assert.That(result.GetProperty("code").GetInt32()).IsEqualTo(200);
        var associated = result.GetProperty("data");
        var resource = associated.GetProperty("resourceId").GetGuid();
        var unit = associated.GetProperty("unitId").GetGuid();
        await Assert.That((await Api(admin, path + "/association/confirm", confirm)).GetProperty("data").GetProperty("resourceId").GetGuid()).IsEqualTo(resource);
        await Assert.That((await Api(other, path + "/association/confirm", confirm)).GetProperty("code").GetInt32()).IsEqualTo(409);
        await Assert.That((await Api(admin, path + "/association/confirm", new { previewId = Guid.NewGuid(), requestId })).GetProperty("code").GetInt32()).IsEqualTo(409);
        await Assert.That((await Api(admin, path + "/association/confirm", new { previewId, requestId = Guid.NewGuid() })).GetProperty("code").GetInt32()).IsEqualTo(409);

        var second = await Api(admin, path + "/association/preview", new { fileId = ids.Two, existingUnitId = unit });
        await Assert.That(second.GetProperty("code").GetInt32()).IsEqualTo(200);
        var secondPreview = second.GetProperty("data").GetProperty("previewId").GetGuid();
        var physical = factory.ResolvePath("qa/two.mp4");
        var stamp = System.IO.File.GetLastWriteTimeUtc(physical);
        System.IO.File.Move(physical, factory.ResolvePath("qa/two-replaced-original.tmp"));
        await System.IO.File.WriteAllBytesAsync(physical, [21, 22, 23, 24]);
        System.IO.File.SetLastWriteTimeUtc(physical, stamp);
        await Assert.That((await Api(admin, path + "/association/confirm", new { previewId = secondPreview, requestId = Guid.NewGuid() })).GetProperty("code").GetInt32()).IsEqualTo(409);
        using (var verify = factory.Services.CreateScope())
        {
            var db = verify.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(1);
            await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(1);
            var proof = await new ResourceGraphFoundation(db).ReadConfirmedSourceEvidenceAsync(ids.ItemId, ids.One, resource, default);
            await Assert.That(proof is { Length: 64 } && proof.All(Uri.IsHexDigit)).IsTrue();
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(3);
            await Assert.That((await db.UserMediaFileStates.SingleAsync()).PositionSeconds).IsEqualTo(8L);
            await Assert.That((await db.Set<MediaUnitProgress>().SingleAsync()).PositionSeconds).IsEqualTo(8L);
            var lib = await db.MediaLibraries.SingleAsync(x => x.Id == ids.LibraryId);
            db.Add(new MediaContentDraft { LibraryId = lib.Id, PrimaryIdentity = lib.RootIdentity, PrimaryVersion = lib.RootVersion,
                Revision = 1, UpdatedBy = 1, UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        var blocked = (await Api(admin, path)).GetProperty("data");
        await Assert.That(blocked.GetProperty("reason").GetString()).IsEqualTo("resource_graph_protected");
        await Assert.That(blocked.TryGetProperty("files", out _)).IsFalse();
        await Assert.That((await Api(admin, path + "/association/confirm", confirm)).GetProperty("code").GetInt32()).IsEqualTo(409);
        await Assert.That((await Api(admin, path + "/association/preview", new { fileId = ids.Two })).GetProperty("code").GetInt32()).IsEqualTo(409);
    }

    [Test]
    public async Task Isolated_Real_Edge_Management_When_Explicitly_Requested()
    {
        var script = Environment.GetEnvironmentVariable("OPENLIST_RESOURCE_GRAPH_EDGE_SCRIPT");
        if (string.IsNullOrWhiteSpace(script)) return; // explicit opt-in browser fixture
        if (!OperatingSystem.IsWindows() || !System.IO.File.Exists(script)) throw new InvalidOperationException("invalid isolated Edge script");
        await using var factory = new TestWebAppFactory(false, s => s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true))));
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient();
        var ids = await SeedAsync(factory);
        await Login(admin);
        var address = admin.BaseAddress!;
        await Assert.That(address.IsLoopback && address.Port != 5244 && address.Port != 8787).IsTrue();
        var psi = new System.Diagnostics.ProcessStartInfo("node")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(script)!
        };
        foreach (var arg in new[] { script, address.GetLeftPart(UriPartial.Authority), ids.ItemId.ToString(), ids.One.ToString() })
            psi.ArgumentList.Add(arg);
        var browserToken = admin.DefaultRequestHeaders.GetValues("Authorization").Single();
        psi.Environment["OPENLIST_RESOURCE_GRAPH_EDGE_TOKEN"] = browserToken;
        using var process = System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("Edge runner unavailable");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
        var output = (await stdout).Replace(browserToken, "[synthetic token redacted]");
        var error = (await stderr).Replace(browserToken, "[synthetic token redacted]");
        Console.WriteLine(output);
        if (process.ExitCode != 0) throw new InvalidOperationException("isolated Edge resource graph failed: " + error);
        await Assert.That(output.Contains("PASS real retry reuses exact ticket and request")).IsTrue();
    }
}
