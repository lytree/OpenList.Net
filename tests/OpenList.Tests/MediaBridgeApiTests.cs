using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.TaskRecovery;
using OpenList.Media.Domain;

namespace OpenList.Tests;

[NotInParallel("WebIntegration")]
public class MediaBridgeApiTests
{
    [Test]
    public async Task Nested_Root_Change_Invalidates_Previous_Parent_Association_Selection()
    {
        await using var factory = new TestWebAppFactory();
        using var client = factory.CreateClient();
        await factory.SeedStorageAsync();
        var password = Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("rootLinkTester", password);
        async Task<JsonElement> Api(string route, object body)
        {
            using var response = await client.PostAsJsonAsync("/api/" + route, body);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            await Assert.That(json.GetProperty("code").GetInt32()).IsEqualTo(200);
            return json.GetProperty("data");
        }
        var login = await Api("auth/login", new { username = "rootLinkTester", password });
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", login.GetProperty("token").GetString());
        var parent = await Api("media/manage/library/libraries", new { name = "Parent", path = "/test", type = 2, auto_scan = false });
        var parentRoute = $"media/manage/association/libraries/{parent.GetProperty("id").GetInt64()}/selection";
        const string source = "/test/nested/movie.mp4";
        await factory.WriteFileAsync("nested/movie.mp4", [1, 2, 3]);
        var before = await Api(parentRoute + "/preview", new { paths = new[] { source } });
        await Assert.That(before.GetProperty("rows")[0].GetProperty("reason").ValueKind).IsEqualTo(JsonValueKind.Null);
        var child = await Api("media/manage/library/libraries", new { name = "Child", path = "/test/nested", type = 2, auto_scan = false });
        var stale = await Api(parentRoute + "/confirm", new { previewId = before.GetProperty("previewId").GetString(), requestId = "stale-parent", paths = new[] { source } });
        await Assert.That(stale.GetProperty("applied").GetArrayLength()).IsEqualTo(0);
        await Assert.That(stale.GetProperty("skipped")[0].GetString()).IsEqualTo(source);
        var denied = await Api(parentRoute + "/preview", new { paths = new[] { source } });
        await Assert.That(denied.GetProperty("rows")[0].GetProperty("reason").GetString()).IsEqualTo("outside_or_filtered");
        var childRoute = $"media/manage/association/libraries/{child.GetProperty("id").GetInt64()}/selection";
        var accepted = await Api(childRoute + "/preview", new { paths = new[] { source } });
        var result = await Api(childRoute + "/confirm", new { previewId = accepted.GetProperty("previewId").GetString(), requestId = "child-only", paths = new[] { source } });
        await Assert.That(result.GetProperty("applied")[0].GetString()).IsEqualTo(source);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var file = await db.MediaFiles.SingleAsync();
        await Assert.That((await db.MediaItems.FindAsync(file.ItemId))!.LibraryId).IsEqualTo(child.GetProperty("id").GetInt64());
    }

    [Test]
    public async Task HistoricalSourceCannotRelinkOrChangeDisplayAfterChildRootTakeover()
    {
        await using var factory = new TestWebAppFactory();
        using var client = factory.CreateClient();
        await factory.SeedStorageAsync();
        var password = Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("rootRelinkTester", password);
        async Task<JsonElement> Api(string path, object? body = null, int expected = 200)
        {
            using var response = body == null ? await client.GetAsync("/api/" + path) : await client.PostAsJsonAsync("/api/" + path, body);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            await Assert.That(json.GetProperty("code").GetInt32()).IsEqualTo(expected);
            return json.TryGetProperty("data", out var data) ? data : default;
        }
        var login = await Api("auth/login", new { username = "rootRelinkTester", password });
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", login.GetProperty("token").GetString());
        var parent = await Api("media/manage/library/libraries", new { name = "Parent", path = "/test", type = 2, auto_scan = false });
        var id = parent.GetProperty("id").GetInt64();
        var route = $"media/manage/association/libraries/{id}/selection";
        const string oldPath = "/test/nested/old.mp4", newPath = "/test/nested-other/replacement.mp4";
        await factory.WriteFileAsync("nested/old.mp4", [4, 5, 6]);
        await factory.WriteFileAsync("nested-other/replacement.mp4", [4, 5, 6]);
        var initial = await Api(route + "/preview", new { paths = new[] { oldPath } });
        await Api(route + "/confirm", new { previewId = initial.GetProperty("previewId").GetString(), requestId = "seed", paths = new[] { oldPath } });
        var links = await Api("media/manage/association/files/links", new { paths = new[] { oldPath } });
        var fileId = links[0].GetProperty("fileId").GetInt64();
        var itemId = links[0].GetProperty("itemId").GetInt64();
        var revision = links[0].GetProperty("revision").GetInt64();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var file = await db.MediaFiles.SingleAsync(f => f.Id == fileId);
            file.Availability = MediaAvailability.Missing;
            db.UserMediaFileStates.Add(new() { UserId = 1, FileId = fileId, ItemId = itemId, PositionSeconds = 88 });
            await db.SaveChangesAsync();
        }
        var preview = await Api(route + "/preview", new { paths = new[] { newPath }, fileId });
        await Assert.That(preview.GetProperty("rows")[0].GetProperty("reason").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Api("media/manage/library/libraries", new { name = "Child Alias", path = "/test/NESTED", type = 2, auto_scan = false });
        await Api(route + "/confirm", new { previewId = preview.GetProperty("previewId").GetString(), requestId = "deny-relink", paths = new[] { newPath } }, 409);
        await Api(route + "/preview", new { paths = new[] { newPath }, fileId }, 409);
        await Api($"media/manage/association/files/{fileId}/relink/candidates", expected: 409);
        await Api($"media/manage/association/files/{fileId}/display", new { libraryId = id, itemId, path = oldPath, revision, hidden = true, requestId = "deny-display" }, 409);
        await using var check = factory.Services.CreateAsyncScope();
        var current = check.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var original = await current.MediaFiles.SingleAsync(f => f.Id == fileId);
        await Assert.That(original.Path).IsEqualTo(oldPath);
        await Assert.That(original.ItemId).IsEqualTo(itemId);
        await Assert.That(original.Availability).IsEqualTo(MediaAvailability.Missing);
        await Assert.That(await current.MediaSuppressions.CountAsync()).IsEqualTo(0);
        await Assert.That((await current.UserMediaFileStates.SingleAsync(f => f.FileId == fileId)).PositionSeconds).IsEqualTo(88L);
    }

    [Test]
    public async Task Selection_Relink_And_Tag_Undo_Keep_Identity()
    {
        await using var factory = new TestWebAppFactory();
        using var client = factory.CreateClient();
        await factory.SeedStorageAsync();
        var password = Guid.NewGuid().ToString("N");
        await factory.SeedUserAsync("profileTester", password);

        async Task<JsonElement> Api(string path, object? body = null)
        {
            using var response = body is null ? await client.GetAsync("/api/" + path)
                : await client.PostAsJsonAsync("/api/" + path, body);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (result.GetProperty("code").GetInt32() != 200)
                throw new InvalidOperationException(path + " " + result.GetProperty("message"));
            return result.TryGetProperty("data", out var data) ? data : default;
        }

        using (var anonymous = await client.PostAsJsonAsync("/api/media/manage/association/files/links", new { paths = new[] { "/test/file.mp4" } }))
            await Assert.That((int)anonymous.StatusCode).IsEqualTo(401);
        var login = await Api("auth/login", new { username = "profileTester", password });
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", login.GetProperty("token").GetString());
        var library = await Api("media/manage/library/libraries", new { name = "Test", path = "/test", type = 2, auto_scan = false });
        var id = library.GetProperty("id").GetInt64();
        var path = $"media/manage/governance/libraries/{id}";
        var managedPath = $"media/manage/association/libraries/{id}";
        const string source = "/test/Show/Show.S01E01.mp4";
        await factory.WriteFileAsync("Show/Show.S01E01.mp4", [1,2,3]);
        var plan = await Api(managedPath + "/selection/preview", new { paths = new[] { source, "/test/Show", "/elsewhere/x.mp4" } });
        await Assert.That(plan.GetProperty("rows")[1].GetProperty("reason").GetString()).IsEqualTo("outside_or_filtered");
        var request = new { previewId = plan.GetProperty("previewId").GetString(), requestId = "add-1", paths = new[] { source } };
        await Api(managedPath + "/selection/confirm", request);
        await Api(managedPath + "/selection/confirm", request);
        var links = await Api("media/manage/association/files/links", new { paths = new[] { source } });
        var item = links[0].GetProperty("itemId").GetInt64();
        var file = links[0].GetProperty("fileId").GetInt64();
        var itemPath = $"media/items/{item}";
        var episodePath = $"media/manage/episode/items/{item}";
        var governancePath = $"media/manage/governance/items/{item}";
        var folder = await Api(managedPath + "/selection/preview", new { paths = new[] { "/test/Show" }, filesOnly = true });
        await Assert.That(folder.GetProperty("rows")[0].GetProperty("reason").GetString()).IsEqualTo("outside_or_filtered");
        var display = $"media/manage/association/files/{file}/display";
        var hide = new { libraryId = id, itemId = item, path = source, revision = links[0].GetProperty("revision").GetInt64(),
            hidden = true, requestId = "display-hide" };
        await Api(display, hide);
        await Api(display, hide);
        var hidden = await Api("media/manage/association/files/links", new { paths = new[] { source } });
        await Assert.That(hidden[0].GetProperty("hidden").GetBoolean()).IsTrue();
        await Assert.That((await Api("media/items")).GetProperty("total").GetInt32()).IsEqualTo(0);
        await Api(display, new { libraryId = id, itemId = item, path = source,
            revision = hidden[0].GetProperty("revision").GetInt64(), hidden = false, requestId = "display-show" });
        await Assert.That((await Api(itemPath + "/files"))[0].GetProperty("id").GetInt64()).IsEqualTo(file);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            await Assert.That((await db.MediaLibraries.SingleAsync()).LastScanAt).IsNull();
            var entry = await db.MediaFiles.SingleAsync();
            entry.Availability = MediaAvailability.Missing;
            (await db.MediaItems.SingleAsync()).SetGenres(["Drama"]);
            await db.SaveChangesAsync();
        }
        var tag = await Api(governancePath + "/suggested-tag", new { name = "Drama" });
        var undo = await Api(governancePath + "/suggested-tag", new { name = "Drama", undoEvidenceId = tag.GetProperty("evidenceId").GetInt64() });
        await Assert.That(undo.GetProperty("tags").GetArrayLength()).IsEqualTo(0);
        var candidates = await Api($"media/manage/association/files/{file}/relink/candidates");
        await Assert.That(candidates.GetProperty("choices")[0].GetProperty("path").GetString()).IsEqualTo(source);
        var relink = await Api(managedPath + "/selection/preview", new { paths = new[] { source }, fileId = file });
        await Api(managedPath + "/selection/confirm", new { previewId = relink.GetProperty("previewId").GetString(), requestId = "link-1", paths = new[] { source } });
        await Assert.That((await Api(itemPath + "/files"))[0].GetProperty("id").GetInt64()).IsEqualTo(file);
        await using var isolated = factory.Services.CreateAsyncScope();
        var context = isolated.ServiceProvider.GetRequiredService<OpenListDbContext>();
        context.MediaFiles.Add(new MediaFile { ItemId = item, Path = "/test/Show/Show.S01E03.mp4", Size = 3 });
        await context.SaveChangesAsync();
        context.MediaFiles.Add(new MediaFile { ItemId = item, Path = "/test/Show/Show.S02E35.mp4", Size = 3 });
        await context.SaveChangesAsync();
        var second = await Api(episodePath + "/gaps?season=2&page=2&perPage=25");
        await Assert.That(second.GetArrayLength()).IsEqualTo(9);
        await Assert.That(second[0].GetProperty("episode").GetInt32()).IsEqualTo(26);
        var gap = (await Api(episodePath + "/gaps"))[0];
        await Assert.That(gap.GetProperty("episode").GetInt32()).IsEqualTo(2);
        await Assert.That(gap.GetProperty("state").GetString()).IsEqualTo("no_source");
        var job = new EpisodeDownload { LibraryId = id, ItemId = item, Season = 1, Episode = 2,
            RequestId = Guid.NewGuid().ToString("N"), UserId = (await context.Users.SingleAsync(u => u.Username == "profileTester")).Id,
            Stage = "scan_failed", TaskId = "existing", TransferId = "uploaded", TargetPath = "/test/Show" };
        context.Set<EpisodeDownload>().Add(job);
        await context.SaveChangesAsync();
        await Assert.That((await Api(episodePath + "/gaps"))[0].GetProperty("state").GetString()).IsEqualTo("in_flight");
        var issue = (await Api(path + "/issues?page=1"))[0];
        await Assert.That(issue.GetProperty("kind").GetString()).IsEqualTo("episode");
        var single = await Api($"media/manage/episode/episode-downloads/{job.Id}");
        await Assert.That(single.GetProperty("reason").GetString()).IsEqualTo("scan_failed");
        var guard = isolated.ServiceProvider.GetRequiredService<IOfflineMediaTargetGuard>();
        OfflineMediaTarget authorization;
        string? runtimeDigest;
        using (var current = await guard.CaptureAsync(id, job.TargetPath, default))
        {
            authorization = current.Authorization;
            runtimeDigest = current.RootRuntimeDigest;
        }
        var payload = new OfflineTransferPayload
        {
            DestPath = job.TargetPath, OwnerId = job.UserId, MediaTarget = authorization,
            Files = [new() { Relative = "Show.S01E02.mp4", Size = 3 }]
        };
        context.BackgroundTasks.Add(new OpenList.Core.Models.BackgroundTask
        {
            OwnerId = job.UserId, Id = "uploaded", DedupeKey = "transfer:existing", Type = TaskType.Aria2Transfer,
            State = TaskState.Succeeded, EndTime = DateTimeOffset.UtcNow.AddMinutes(-3),
            Payload = TaskRecoveryJson.Serialize(payload)
        });
        var checkpoint = new OpenList.Core.Models.TaskItem { TaskId = "uploaded", RelativePath = "Show.S01E02.mp4",
            Stage = "Completed", SourceSize = 3, DestinationSize = 3 };
        context.TaskItems.Add(checkpoint);
        await context.SaveChangesAsync();
        var retry = new { stage = job.Stage, requestId = Guid.NewGuid().ToString("N") };
        await Api($"media/manage/episode/episode-downloads/{job.Id}/retry", retry);
        await Api($"media/manage/episode/episode-downloads/{job.Id}/retry", retry);
        using var changed = await client.PostAsJsonAsync($"/api/media/manage/episode/episode-downloads/{job.Id}/retry",
            new { stage = "transfer_failed", retry.requestId });
        await Assert.That((await changed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetInt32()).IsEqualTo(409);
        var status = (await Api(episodePath + "/episode-downloads"))[0];
        await Assert.That(status.GetProperty("stage").GetString()).IsEqualTo("verifying");
        await Assert.That(status.GetProperty("taskId").GetString()).IsEqualTo("existing");

        await context.Entry(job).ReloadAsync();
        job.TargetPath = "/test/Show";
        job.ReadyAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        var scanProof = new MediaScanLog { LibraryId = id, RunId = "verified", Scope = "full",
            RootIdentity = authorization.RootIdentity, RootVersion = authorization.RootVersion,
            Coverage = "complete", StartedAt = DateTimeOffset.UtcNow.AddMinutes(-1), FinishedAt = DateTimeOffset.UtcNow };
        context.MediaScanLogs.Add(scanProof);
        var target = new MediaFile { ItemId = item, Path = "/test/Show/Show.S01E02.mp4", Size = 3,
            Availability = MediaAvailability.Available, LastVerifiedRunId = "older" };
        context.MediaFiles.Add(target);
        await context.SaveChangesAsync();
        var watcher = isolated.ServiceProvider.GetRequiredService<OpenList.Media.Services.EpisodeDownloadService>();
        await watcher.RefreshAsync(default);
        await Assert.That(job.Stage).IsEqualTo("scan_failed");
        target.LastVerifiedRunId = "verified";
        job.Stage = "verifying";
        checkpoint.DestinationSize = 1;
        await context.SaveChangesAsync();
        await watcher.RefreshAsync(default);
        await Assert.That(job.Stage).IsEqualTo("review_task");
        checkpoint.DestinationSize = 3;
        job.Stage = "verifying";
        await context.SaveChangesAsync();
        await watcher.RefreshAsync(default);
        await Assert.That(job.Stage).IsEqualTo("scan_failed"); // legacy scan has no root scope proof
        scanProof.RootCoverageJson = OpenList.Media.Services.MediaRootCoverageProof.Encode([new($"primary:{id}",
            authorization.RootPath, authorization.RootIdentity!, authorization.RootVersion,
            authorization.RootConfigurationDigest!, runtimeDigest!)]);
        job.Stage = "verifying";
        await context.SaveChangesAsync();
        await watcher.RefreshAsync(default);
        await Assert.That(job.Stage).IsEqualTo("completed");

        // Simulate exit after the downloader accepted the task, before TaskId was written.
        var lost = new EpisodeDownload { UserId = job.UserId, LibraryId = id, ItemId = item, Season = 2, Episode = 1,
            ResourceRef = "fixture-reservation", TargetPath = "/test/Show", RequestId = Guid.NewGuid().ToString("N") };
        context.Set<EpisodeDownload>().Add(lost);
        await context.SaveChangesAsync();
        await watcher.RefreshAsync(default);
        await Assert.That(lost.Stage).IsEqualTo("review_task");
        context.BackgroundTasks.Add(new OpenList.Core.Models.BackgroundTask
        {
            OwnerId = job.UserId, Id = "recovered", DedupeKey = lost.ResourceRef,
            State = TaskState.Running, Type = TaskType.Aria2Down,
            Payload = TaskRecoveryJson.Serialize(new OfflineDownloadPayload { OwnerId = job.UserId,
                DestPath = lost.TargetPath, MediaTarget = authorization })
        });
        await context.SaveChangesAsync();
        await using var restarted = factory.Services.CreateAsyncScope();
        await restarted.ServiceProvider.GetRequiredService<OpenList.Media.Services.EpisodeDownloadService>().RefreshAsync(default);
        await context.Entry(lost).ReloadAsync();
        await Assert.That(lost.Stage).IsEqualTo("downloading");
        await Assert.That(lost.TaskId).IsEqualTo("recovered");
        await Assert.That(await context.BackgroundTasks.CountAsync(t => t.DedupeKey == lost.ResourceRef)).IsEqualTo(1);
        (await context.BackgroundTasks.SingleAsync(t => t.Id == "recovered")).State = TaskState.Errored;
        await context.SaveChangesAsync();
        await Api("media/manage/library/libraries", new { name = "Nested takeover", path = "/test/Show/subdir", type = 2, auto_scan = false });
        await restarted.ServiceProvider.GetRequiredService<OpenList.Media.Services.EpisodeDownloadService>().RefreshAsync(default);
        await context.Entry(lost).ReloadAsync();
        await Assert.That(lost.Stage).IsEqualTo("root_conflict");
    }
}
