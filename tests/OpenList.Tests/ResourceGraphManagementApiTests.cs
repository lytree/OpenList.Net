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
    private sealed record FixtureIds(long LibraryId, long ItemId, long One, long Two, long Hidden, long TargetA, long TargetB, long TargetC);

    private static async Task<FixtureIds> SeedAsync(TestWebAppFactory factory)
    {
        await factory.SeedStorageAsync();
        await factory.WriteFileAsync("qa/one.mp4", [1, 2, 3, 4]);
        await factory.WriteFileAsync("qa/two.mp4", [5, 6, 7, 8]);
        await factory.WriteFileAsync("qa/hidden.mp4", [9, 10, 11, 12]);
        foreach (var target in new[] { "target-a", "target-b", "target-c" }) await factory.WriteFileAsync(target + "/fixture.txt", [1]);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var now = DateTimeOffset.UtcNow;
        var library = new MediaLibrary { Name = "Graph QA only", Path = "/test/qa", AutoScan = false, CreatedAt = now, UpdatedAt = now };
        var targetA = new MediaLibrary { Name = "QA target A", Path = "/test/target-a", AutoScan = false, CreatedAt = now, UpdatedAt = now };
        var targetB = new MediaLibrary { Name = "QA target B", Path = "/test/target-b", AutoScan = false, CreatedAt = now, UpdatedAt = now };
        var targetC = new MediaLibrary { Name = "QA public target", Path = "/test/target-c", AutoScan = false, Private = false, CreatedAt = now, UpdatedAt = now };
        db.AddRange(library, targetA, targetB, targetC);
        await db.SaveChangesAsync();
        var item = new MediaItem { LibraryId = library.Id, DirectoryPath = library.Path, Title = "Synthetic work",
            Revision = 2, CreatedAt = now, UpdatedAt = now };
        db.Add(item); await db.SaveChangesAsync();
        MediaFile File(string name) => new() { ItemId = item.Id, Path = "/test/qa/" + name, Size = 4,
            Availability = MediaAvailability.Available, Revision = 3, CreatedAt = now };
        var one = File("one.mp4"); var two = File("two.mp4"); var hidden = File("hidden.mp4");
        db.AddRange(one, two, hidden); await db.SaveChangesAsync();
        db.Add(new MediaDisplaySuppression { FileId = hidden.Id, ItemId = item.Id, LibraryId = library.Id });
        db.AddRange(
            new UserMediaFileState { UserId = 33, ItemId = item.Id, FileId = one.Id, PositionSeconds = 8, AudioTrack = "a0", SubtitleTrack = "s0", UpdatedAt = now },
            new UserMediaFileState { UserId = 34, ItemId = item.Id, FileId = one.Id, PositionSeconds = 3, Watched = false, UpdatedAt = now },
            new UserMediaState { UserId = 33, ItemId = item.Id, Favorite = true, UserRating = 8, ProgressSeconds = 8, UpdatedAt = now },
            new UserMediaState { UserId = 34, ItemId = item.Id, Favorite = false, ProgressSeconds = 3, UpdatedAt = now },
            new MediaWatchSession { UserId = 33, ItemId = item.Id, FileId = one.Id, Token = "synthetic-session-a",
                StartedAt = now.AddMinutes(-1), LastAt = now, LastPositionSeconds = 8, WatchedSeconds = 5 },
            new MediaWatchSession { UserId = 34, ItemId = item.Id, FileId = one.Id, Token = "synthetic-session-b",
                StartedAt = now.AddMinutes(-1), LastAt = now, LastPositionSeconds = 3, WatchedSeconds = 2 });
        await db.SaveChangesAsync();
        return new FixtureIds(library.Id, item.Id, one.Id, two.Id, hidden.Id, targetA.Id, targetB.Id, targetC.Id);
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
        await Assert.That(status.GetProperty("transferEnabled").GetBoolean()).IsFalse();
        await Assert.That((await Api(admin, path + "/ownership/transfer/preview", new { targetLibraryId = ids.TargetA, expectedOwnershipRevision = 1 })).GetProperty("code").GetInt32()).IsEqualTo(403);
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
        var targets = await Api(admin, path + "/membership-targets");
        await Assert.That(targets.GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That(targets.GetProperty("data").GetProperty("targets").GetArrayLength()).IsEqualTo(3);
        await Assert.That((await Api(admin, path + "/memberships/preview", new { libraryId = ids.TargetA, fileIds = new[] { ids.One, ids.One } })).GetProperty("code").GetInt32()).IsEqualTo(400);
        await Assert.That((await Api(admin, path + "/memberships/preview", new { libraryId = ids.TargetA, fileIds = new[] { ids.Two } })).GetProperty("code").GetInt32()).IsEqualTo(409);

        var membershipPreviewResponse = await Api(admin, path + "/memberships/preview", new { libraryId = ids.TargetA, fileIds = new[] { ids.One } });
        await Assert.That(membershipPreviewResponse.GetProperty("code").GetInt32()).IsEqualTo(200);
        var membershipPreview = membershipPreviewResponse.GetProperty("data");
        await Assert.That(membershipPreview.GetProperty("sources").GetArrayLength()).IsEqualTo(1);
        await Assert.That(membershipPreview.GetProperty("primaryLibraryId").GetInt64()).IsEqualTo(ids.LibraryId);
        var membershipRequest = new { previewId = membershipPreview.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() };
        await Assert.That((await Api(other, path + "/memberships/confirm", membershipRequest)).GetProperty("code").GetInt32()).IsEqualTo(409);
        var membershipConfirmed = await Api(admin, path + "/memberships/confirm", membershipRequest);
        await Assert.That(membershipConfirmed.GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That(membershipConfirmed.GetProperty("data").GetProperty("libraryId").GetInt64()).IsEqualTo(ids.TargetA);
        await Assert.That((await Api(admin, path + "/memberships/confirm", membershipRequest)).GetProperty("data").GetProperty("ownershipRevision").GetInt64()).IsEqualTo(2L);
        await Assert.That((await Api(admin, path + "/association/confirm", membershipRequest)).GetProperty("code").GetInt32()).IsEqualTo(409);

        // Scope changes only update this library's planned matrix. No legacy source,
        // resource identity, playback unit, or other membership is removed.
        var scopePreview = (await Api(admin, path + "/memberships/preview", new
            { libraryId = ids.TargetA, fileIds = Array.Empty<long>(), action = "replace_sources" })).GetProperty("data");
        await Assert.That(scopePreview.GetProperty("operation").GetString()).IsEqualTo("replace_sources");
        var scopeRequest = new { previewId = scopePreview.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid(), action = "replace_sources" };
        await Assert.That((await Api(admin, path + "/memberships/confirm", scopeRequest)).GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That((await Api(admin, path + "/memberships/confirm", scopeRequest)).GetProperty("data").GetProperty("ownershipRevision").GetInt64()).IsEqualTo(3L);
        await Assert.That((await Api(admin, path + "/memberships/preview", new
            { libraryId = ids.TargetA, fileIds = Array.Empty<long>(), action = "replace_sources" })).GetProperty("code").GetInt32()).IsEqualTo(409);
        using (var state = factory.Services.CreateScope())
        {
            var db = state.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That((await db.Set<MediaLibrarySourceLink>().SingleAsync(x => x.LibraryId == ids.TargetA)).Status).IsEqualTo("excluded");
            await Assert.That((await db.Set<MediaLibrarySourceLink>().SingleAsync(x => x.LibraryId == ids.LibraryId)).Status).IsEqualTo("included");
        }
        var restoreScope = (await Api(admin, path + "/memberships/preview", new
            { libraryId = ids.TargetA, fileIds = new[] { ids.One }, action = "replace_sources" })).GetProperty("data");
        await Assert.That((await Api(admin, path + "/memberships/confirm", new
            { previewId = restoreScope.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid(), action = "replace_sources" })).GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That((await Api(admin, path + "/memberships/preview", new
            { libraryId = ids.LibraryId, fileIds = Array.Empty<long>(), action = "remove" })).GetProperty("code").GetInt32()).IsEqualTo(409);

        // An unavailable secondary root can be removed without any physical-path
        // operation by the application. We temporarily move only the test fixture.
        var targetPhysical = factory.ResolvePath("target-a");
        var unavailableTarget = factory.ResolvePath("target-a-unavailable");
        Directory.Move(targetPhysical, unavailableTarget);
        var removal = (await Api(admin, path + "/memberships/preview", new
            { libraryId = ids.TargetA, fileIds = Array.Empty<long>(), action = "remove" })).GetProperty("data");
        await Assert.That(removal.GetProperty("plannedSourceCount").GetInt32()).IsEqualTo(1);
        var removalRequest = new { previewId = removal.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid(), action = "remove" };
        await Assert.That((await Api(other, path + "/memberships/confirm", removalRequest)).GetProperty("code").GetInt32()).IsEqualTo(409);
        var removed = await Api(admin, path + "/memberships/confirm", removalRequest);
        await Assert.That(removed.GetProperty("code").GetInt32()).IsEqualTo(200);
        await Assert.That(removed.GetProperty("data").GetProperty("status").GetString()).IsEqualTo("excluded");
        await Assert.That((await Api(admin, path + "/memberships/confirm", removalRequest)).GetProperty("data").GetProperty("ownershipRevision").GetInt64()).IsEqualTo(5L);
        using (var state = factory.Services.CreateScope())
        {
            var db = state.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That((await db.Set<MediaLibraryItemLink>().SingleAsync(x => x.LibraryId == ids.TargetA)).Status).IsEqualTo("excluded");
            await Assert.That((await db.Set<MediaLibrarySourceLink>().SingleAsync(x => x.LibraryId == ids.TargetA)).Status).IsEqualTo("excluded");
            await Assert.That(await db.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(1);
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(3);
            await Assert.That((await db.UserMediaFileStates.SingleAsync(x => x.UserId == 33)).PositionSeconds).IsEqualTo(8L);
            await Assert.That(System.IO.File.Exists(factory.ResolvePath("qa/one.mp4"))).IsTrue();
        }
        Directory.Move(unavailableTarget, targetPhysical);
        var reincludeTargets = (await Api(admin, path + "/membership-targets")).GetProperty("data").GetProperty("targets").EnumerateArray();
        await Assert.That(reincludeTargets.Single(x => x.GetProperty("libraryId").GetInt64() == ids.TargetA).GetProperty("reinclude").GetBoolean()).IsTrue();
        var reinclude = (await Api(admin, path + "/memberships/preview", new { libraryId = ids.TargetA,
            fileIds = new[] { ids.One } })).GetProperty("data");
        await Assert.That(reinclude.GetProperty("operation").GetString()).IsEqualTo("reinclude");
        await Assert.That((await Api(admin, path + "/memberships/confirm", new
            { previewId = reinclude.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() })).GetProperty("code").GetInt32()).IsEqualTo(200);
        // Source changed outside the application after membership preview,
        // while logical file ID, path, byte count and last-write time remain the same.
        var staleMembership = await Api(admin, path + "/memberships/preview", new { libraryId = ids.TargetB, fileIds = new[] { ids.One } });
        await Assert.That(staleMembership.GetProperty("code").GetInt32()).IsEqualTo(200);
        var onePhysical = factory.ResolvePath("qa/one.mp4");
        var oneStamp = System.IO.File.GetLastWriteTimeUtc(onePhysical);
        System.IO.File.Move(onePhysical, factory.ResolvePath("qa/one-replaced-original.tmp"));
        await System.IO.File.WriteAllBytesAsync(onePhysical, [31, 32, 33, 34]);
        System.IO.File.SetLastWriteTimeUtc(onePhysical, oneStamp);
        await Assert.That((await Api(admin, path + "/memberships/confirm", new { previewId = staleMembership.GetProperty("data").GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() })).GetProperty("code").GetInt32()).IsEqualTo(409);
        await Assert.That((await Api(admin, path + "/memberships/preview", new { libraryId = ids.TargetB, fileIds = new[] { ids.One } })).GetProperty("code").GetInt32()).IsEqualTo(409);
        var metadata = (await Api(admin, path + "/memberships/preview", new { libraryId = ids.TargetB, fileIds = Array.Empty<long>() })).GetProperty("data");
        await Assert.That(metadata.GetProperty("mode").GetString()).IsEqualTo("metadata_only");
        await Assert.That(metadata.GetProperty("sources").GetArrayLength()).IsEqualTo(0);
        var metadataConfirm = await Api(admin, path + "/memberships/confirm", new { previewId = metadata.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() });
        await Assert.That(metadataConfirm.GetProperty("code").GetInt32()).IsEqualTo(200);
        var graphStatus = (await Api(admin, path)).GetProperty("data");
        var membershipRows = graphStatus.GetProperty("memberships").EnumerateArray().ToArray();
        await Assert.That(membershipRows.Length).IsEqualTo(3);
        await Assert.That(membershipRows.Single(x => x.GetProperty("libraryId").GetInt64() == ids.TargetA).GetProperty("plannedFileIds").GetArrayLength()).IsEqualTo(1);
        await Assert.That(membershipRows.Single(x => x.GetProperty("libraryId").GetInt64() == ids.TargetB).GetProperty("plannedFileIds").GetArrayLength()).IsEqualTo(0);
        await Assert.That(graphStatus.GetProperty("primaryLibraryId").GetInt64()).IsEqualTo(ids.LibraryId);
        using (var changeVisibility = factory.Services.CreateScope())
        {
            var db = changeVisibility.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var primary = await db.MediaLibraries.SingleAsync(x => x.Id == ids.LibraryId);
            primary.Private = true;
            await db.SaveChangesAsync();
        }
        await Assert.That((await Api(admin, path + "/memberships/preview", new { libraryId = ids.TargetC, fileIds = Array.Empty<long>() })).GetProperty("code").GetInt32()).IsEqualTo(409);
        var visibilityStatus = (await Api(admin, path)).GetProperty("data").GetProperty("memberships").EnumerateArray()
            .Single(x => x.GetProperty("libraryId").GetInt64() == ids.TargetA);
        await Assert.That(visibilityStatus.GetProperty("reason").GetString()).IsEqualTo("resource_graph_target_visibility_conflict");
        await Assert.That(visibilityStatus.GetProperty("plannedFileIds").GetArrayLength()).IsEqualTo(0);
        await Assert.That((await Api(admin, path + "/memberships/confirm", membershipRequest)).GetProperty("code").GetInt32()).IsEqualTo(409);
        using (var verify = factory.Services.CreateScope())
        {
            var db = verify.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That(await db.Set<ResourceCatalogEntry>().CountAsync()).IsEqualTo(1);
            await Assert.That(await db.Set<ResourceGraphReceipt>().CountAsync()).IsEqualTo(7);
            await Assert.That(await db.Set<MediaLibraryItemLink>().CountAsync()).IsEqualTo(3);
            await Assert.That(await db.Set<MediaLibrarySourceLink>().CountAsync(x => x.LibraryId == ids.TargetA)).IsEqualTo(1);
            await Assert.That(await db.Set<MediaLibrarySourceLink>().CountAsync(x => x.LibraryId == ids.TargetB)).IsEqualTo(0);
            var proof = await new ResourceGraphFoundation(db).ReadConfirmedSourceEvidenceAsync(ids.ItemId, ids.One, resource, default);
            await Assert.That(proof is { Length: 64 } && proof.All(Uri.IsHexDigit)).IsTrue();
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(3);
            await Assert.That((await db.UserMediaFileStates.SingleAsync(x => x.UserId == 33)).PositionSeconds).IsEqualTo(8L);
            await Assert.That((await db.Set<MediaUnitProgress>().SingleAsync(x => x.UserId == 33)).PositionSeconds).IsEqualTo(8L);
            await Assert.That(await db.UserMediaFileStates.CountAsync()).IsEqualTo(2);
            await Assert.That((await db.UserMediaFileStates.SingleAsync(x => x.UserId == 34)).PositionSeconds).IsEqualTo(3L);
            await Assert.That((await db.UserMediaFileStates.SingleAsync(x => x.UserId == 33)).AudioTrack).IsEqualTo("a0");
            await Assert.That((await db.UserMediaFileStates.SingleAsync(x => x.UserId == 33)).SubtitleTrack).IsEqualTo("s0");
            await Assert.That((await db.Set<MediaUnitProgress>().SingleAsync(x => x.UserId == 34)).PositionSeconds).IsEqualTo(3L);
            await Assert.That(await db.UserMediaStates.CountAsync()).IsEqualTo(2);
            await Assert.That((await db.UserMediaStates.SingleAsync(x => x.UserId == 33)).Favorite).IsTrue();
            await Assert.That((await db.UserMediaStates.SingleAsync(x => x.UserId == 33)).UserRating).IsEqualTo(8);
            await Assert.That((await db.UserMediaStates.SingleAsync(x => x.UserId == 34)).Favorite).IsFalse();
            await Assert.That(await db.MediaWatchSessions.CountAsync()).IsEqualTo(2);
            await Assert.That((await db.MediaWatchSessions.SingleAsync(x => x.UserId == 33)).WatchedSeconds).IsEqualTo(5L);
            await Assert.That((await db.MediaWatchSessions.SingleAsync(x => x.UserId == 34)).WatchedSeconds).IsEqualTo(2L);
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
        await Assert.That(output.Contains("PASS real retry reuses exact ticket and request") && output.Contains("PASS actual inclusion exact receipt replay") && output.Contains("PASS actual removal exact action and request replay") && output.Contains("PASS actual explicit reinclusion keeps original resource identity")).IsTrue();
    }

    [Test]
    public async Task Shadow_Ownership_Transfer_Requires_Explicit_Confirmation_And_Leaves_Legacy_Consumers_Unchanged()
    {
        await using var factory = new TestWebAppFactory(false, s => { s.Replace(ServiceDescriptor.Singleton(new ResourceGraphRuntime(true))); s.AddSingleton(new GlobalTokenEpoch(null)); });
        factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        using var admin = factory.CreateClient();
        using var other = factory.CreateClient();
        var ids = await SeedAsync(factory);
        await Login(admin); await Login(other);
        var path = $"media/manage/works/{ids.ItemId}/resource-graph";
        var transfer = path + "/ownership/transfer";
        if (!OperatingSystem.IsWindows())
        {
            await Assert.That((await Api(admin, transfer + "/preview", new { targetLibraryId = ids.TargetA, expectedOwnershipRevision = 1 })).GetProperty("code").GetInt32()).IsEqualTo(403);
            return;
        }
        var assoc = (await Api(admin, path + "/association/preview", new { fileId = ids.One })).GetProperty("data");
        var resource = (await Api(admin, path + "/association/confirm", new { previewId = assoc.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() })).GetProperty("data").GetProperty("resourceId").GetGuid();
        async Task Include(long target)
        {
            var p = (await Api(admin, path + "/memberships/preview", new { libraryId = target, fileIds = Array.Empty<long>() })).GetProperty("data");
            await Assert.That((await Api(admin, path + "/memberships/confirm", new { previewId = p.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() })).GetProperty("code").GetInt32()).IsEqualTo(200);
        }
        async Task<long> Revision() => (await Api(admin, path)).GetProperty("data").GetProperty("ownershipRevision").GetInt64();
        async Task<JsonElement> Preview(long target, long revision) => await Api(admin, transfer + "/preview", new { targetLibraryId = target, expectedOwnershipRevision = revision });
        await Include(ids.TargetA);
        var stale = (await Preview(ids.TargetA, await Revision())).GetProperty("data").GetProperty("previewId").GetGuid();
        await Include(ids.TargetB);
        await Assert.That((await Api(admin, transfer + "/confirm", new { previewId = stale, requestId = Guid.NewGuid() })).GetProperty("code").GetInt32()).IsEqualTo(409);
        await Assert.That((await Preview(ids.TargetC, await Revision())).GetProperty("code").GetInt32()).IsEqualTo(409);
        var preview = (await Preview(ids.TargetA, await Revision())).GetProperty("data");
        await Assert.That(preview.GetProperty("productionAuthorityUnchanged").GetBoolean()).IsTrue();
        var cmd = new { previewId = preview.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() };
        await Assert.That((await Api(other, transfer + "/confirm", cmd)).GetProperty("code").GetInt32()).IsEqualTo(409);
        var transferResponse = await Api(admin, transfer + "/confirm", cmd); if (transferResponse.GetProperty("code").GetInt32() != 200) throw new InvalidOperationException(transferResponse.GetRawText()); var result = transferResponse.GetProperty("data");
        await Assert.That(result.GetProperty("primaryLibraryId").GetInt64()).IsEqualTo(ids.TargetA);
        await Assert.That((await Api(admin, transfer + "/confirm", cmd)).GetProperty("data").GetProperty("consumerStatus").GetString()).IsEqualTo("shadow_only_not_migrated");
        var state = (await Api(admin, path)).GetProperty("data");
        await Assert.That(state.GetProperty("enabled").GetBoolean()).IsFalse();
        await Assert.That(state.GetProperty("transferEnabled").GetBoolean()).IsTrue();
        await Assert.That(state.GetProperty("legacyLibraryId").GetInt64()).IsEqualTo(ids.LibraryId);
        await Assert.That(state.GetProperty("primaryLibraryId").GetInt64()).IsEqualTo(ids.TargetA);
        await Assert.That(state.GetProperty("reason").GetString()).IsEqualTo("resource_graph_consumer_migration_pending");
        await Assert.That((await Preview(ids.TargetB, await Revision())).GetProperty("message").GetString()).IsEqualTo("resource_graph_transfer_frozen");
        await Assert.That((await Api(admin, path + "/association/preview", new { fileId = ids.Two })).GetProperty("code").GetInt32()).IsEqualTo(409);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That((await db.MediaItems.IgnoreQueryFilters().SingleAsync(x => x.Id == ids.ItemId)).LibraryId).IsEqualTo(ids.LibraryId);
            await Assert.That((await db.Set<MediaFileResourceLink>().SingleAsync(x=>x.FileId==ids.One)).ResourceId).IsEqualTo(resource);
            await Assert.That(await db.Set<MediaLibraryItemLink>().CountAsync(x=>x.ItemId==ids.ItemId && x.Status=="included")).IsEqualTo(3);
            await Assert.That(await db.Set<MediaLibrarySourceLink>().CountAsync(x=>x.ItemId==ids.ItemId)).IsEqualTo(1);
            await Assert.That((await db.Set<UserMediaState>().SingleAsync(x=>x.ItemId==ids.ItemId && x.UserId==33)).Favorite).IsTrue();
            await Assert.That((await db.Set<UserMediaFileState>().SingleAsync(x=>x.ItemId==ids.ItemId && x.UserId==33)).PositionSeconds).IsEqualTo(8);
            await Assert.That((await db.Set<UserMediaFileState>().SingleAsync(x=>x.ItemId==ids.ItemId && x.UserId==34)).PositionSeconds).IsEqualTo(3);
            await Assert.That(await db.Set<MediaWatchSession>().CountAsync(x=>x.ItemId==ids.ItemId)).IsEqualTo(2);
        }
        var revert = (await Preview(ids.LibraryId, await Revision())).GetProperty("data");
        await Assert.That((await Api(admin, transfer + "/confirm", new { previewId = revert.GetProperty("previewId").GetGuid(), requestId = Guid.NewGuid() })).GetProperty("data").GetProperty("consumerStatus").GetString()).IsEqualTo("legacy_authority");
        var restored = (await Api(admin, path)).GetProperty("data");
        await Assert.That(restored.GetProperty("enabled").GetBoolean()).IsTrue();
        await Assert.That(restored.GetProperty("primaryLibraryId").GetInt64()).IsEqualTo(ids.LibraryId);
        await Assert.That((await Api(admin, transfer + "/confirm", cmd)).GetProperty("code").GetInt32()).IsEqualTo(409);
    }
}
