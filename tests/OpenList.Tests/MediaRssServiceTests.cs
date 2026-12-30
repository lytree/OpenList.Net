using Microsoft.EntityFrameworkCore;
using OpenList.Core.Configuration;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Infrastructure.TaskRecovery;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Services;

namespace OpenList.Tests;

/// <summary>
/// 0.9.4 RSS 订阅入库服务层验收用例。
/// <para>
/// 覆盖固定样本重复拉取、并发检查、同片不同版本 / 跨源在途、源不可用脱敏、
/// 下载完成后重启对账、提交不明先查任务、整理冲突暂停与重试、扫描失败仅重试扫描、
/// 默认模式只读与权限 / 配置校验。
/// </para>
/// </summary>
public class MediaRssServiceTests
{
    private static readonly User Admin = new() { Id = 1, Username = "admin" };
    private static readonly User Guest = new() { Id = 0 };

    // ------------------------------------------------------------------
    // 1. 重复拉取 + 默认模式只读 + 定时调度 + apply=false 不落库
    // ------------------------------------------------------------------

    [Test]
    public async Task Check_Apply_Records_Candidates_Once_And_Default_Mode_Is_ReadOnly()
    {
        using var db = new TestDb();
        using var ctx = db.NewContext();
        var fed = new TestFeed();
        var svc = fed.NewService(ctx);

        var created = await svc.CreateAsync(SubRequest(url: "https://feed.example/rss?passkey=SECRET"), Admin);
        await Assert.That(created.Code).IsEqualTo(RespCodes.Ok);
        var subId = created.Data!.Id;
        // 列表中只暴露脱敏地址，不能把订阅密钥原样打出来。
        await Assert.That(created.Data.MaskedUrl).IsEqualTo("https://feed.example/rss?***");
        await Assert.That(created.Data.MaskedUrl.Contains("SECRET")).IsFalse();
        await Assert.That(created.Data.AutoDownload).IsFalse();

        fed.Fetcher.Feed = new RssFetchResult("Demo Feed",
        [
            It("Show.Name.S01E02.1080p.WEB-DL", "g-1", Enc("Show.Name.S01E02.1080p.WEB-DL")),
            It("Other.Movie.2024.1080p.WEB-DL", "g-2", Enc("Other.Movie.2024.1080p.WEB-DL")),
        ]);

        // 第一次应用检查：两条命中 → 落成待处理候选；默认不创建下载也不建目录。
        var first = await svc.CheckAsync(subId, apply: true, Admin);
        await Assert.That(first.Code).IsEqualTo(RespCodes.Ok);
        await Assert.That(first.Data!.Applied).IsTrue();
        await Assert.That(first.Data.Hits).IsEqualTo(2);
        await Assert.That(first.Data.DownloadsSubmitted).IsEqualTo(0);
        await Assert.That(await ctx.MediaRssCandidates.CountAsync()).IsEqualTo(2);
        foreach (var row in await ctx.MediaRssCandidates.AsNoTracking().ToListAsync())
        {
            await Assert.That(row.State).IsEqualTo(MediaRssCandidateStates.Pending);
            await Assert.That(row.TitleKey).IsNotNull();
            await Assert.That(row.MediaKey).IsNotNull();
        }
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(0);
        await Assert.That(fed.Fs.CreatedDirs.Count).IsEqualTo(0);
        await Assert.That(fed.Organize.Plans.Count).IsEqualTo(0);

        var subRow = await ctx.MediaRssSubscriptions.AsNoTracking().SingleAsync();
        await Assert.That(subRow.LastCheckedAt).IsEqualTo(fed.Time.UtcNow);
        await Assert.That(subRow.CursorKey).IsNotNull();
        await Assert.That(subRow.LastError).IsNull();
        var cursor = subRow.CursorKey;

        // 重复拉取同一份样本：全部记为重复，不新增候选、不重新下载。
        fed.Time.Advance(TimeSpan.FromMinutes(61));
        var second = await svc.CheckAsync(subId, apply: true, Admin);
        await Assert.That(second.Code).IsEqualTo(RespCodes.Ok);
        await Assert.That(second.Data!.Hits).IsEqualTo(0);
        await Assert.That(second.Data.Duplicates).IsEqualTo(2);
        await Assert.That(second.Data.DownloadsSubmitted).IsEqualTo(0);
        await Assert.That(await ctx.MediaRssCandidates.CountAsync()).IsEqualTo(2);
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(0);
        var afterSecond = await ctx.MediaRssSubscriptions.AsNoTracking().SingleAsync();
        await Assert.That(afterSecond.CursorKey).IsEqualTo(cursor);
        await Assert.That(afterSecond.LastCheckedAt).IsEqualTo(fed.Time.UtcNow);

        // 定时调度：未到间隔不检查；到间隔后检查一次（条目均已成重复）。
        await Assert.That(await svc.CheckDueAsync()).IsEqualTo(0);
        fed.Time.Advance(TimeSpan.FromMinutes(61));
        await Assert.That(await svc.CheckDueAsync()).IsEqualTo(1);
        var afterDue = await ctx.MediaRssSubscriptions.AsNoTracking().SingleAsync();
        await Assert.That(afterDue.LastCheckedAt).IsEqualTo(fed.Time.UtcNow);
        await Assert.That(await ctx.MediaRssCandidates.CountAsync()).IsEqualTo(2);

        // 只读试跑（apply=false）：新条目命中，但不写候选、不推进 LastCheckedAt。
        fed.Fetcher.Feed = new RssFetchResult("Demo Feed",
        [
            It("Show.Name.S01E02.1080p.WEB-DL", "g-1", Enc("Show.Name.S01E02.1080p.WEB-DL")),
            It("Other.Movie.2024.1080p.WEB-DL", "g-2", Enc("Other.Movie.2024.1080p.WEB-DL")),
            It("Third.Show.S02E03.720p.WEB-DL", "g-3", Enc("Third.Show.S02E03.720p.WEB-DL")),
        ]);
        var readOnly = await svc.CheckAsync(subId, apply: false, Admin);
        await Assert.That(readOnly.Code).IsEqualTo(RespCodes.Ok);
        await Assert.That(readOnly.Data!.Applied).IsFalse();
        await Assert.That(readOnly.Data.Hits).IsEqualTo(1);
        await Assert.That(readOnly.Data.Duplicates).IsEqualTo(2);
        await Assert.That(await ctx.MediaRssCandidates.CountAsync()).IsEqualTo(2);
        var afterReadOnly = await ctx.MediaRssSubscriptions.AsNoTracking().SingleAsync();
        await Assert.That(afterReadOnly.LastCheckedAt).IsEqualTo(afterDue.LastCheckedAt);
    }

    // ------------------------------------------------------------------
    // 2. 并发检查
    // ------------------------------------------------------------------

    [Test]
    public async Task Concurrent_Checks_Record_And_Submit_Once()
    {
        using var db = new TestDb();

        var fed = new TestFeed();
        long subId;
        using (var setup = db.NewContext())
        {
            var init = fed.NewService(setup);
            var created = await init.CreateAsync(SubRequest(
                autoDownload: true, tool: "aria2", staging: "/staging"), Admin);
            await Assert.That(created.Code).IsEqualTo(RespCodes.Ok);
            subId = created.Data!.Id;
        }

        fed.Fetcher.Feed = new RssFetchResult("Demo Feed",
        [
            It("Show.Name.S01E02.1080p.WEB-DL", "g-1", Enc("Show.Name.S01E02.1080p.WEB-DL")),
        ]);

        // 让两个请求都完成抓取后再同时进入写入，尽量制造竞争窗口。
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fed.Fetcher.Gate = gate.Task;

        using var c1 = db.NewContext();
        using var c2 = db.NewContext();
        var svc1 = fed.NewService(c1);
        var svc2 = fed.NewService(c2);
        var t1 = svc1.CheckAsync(subId, apply: true, Admin);
        var t2 = svc2.CheckAsync(subId, apply: true, Admin);
        gate.SetResult();
        var results = await Task.WhenAll(t1, t2);

        await Assert.That(results[0].Code).IsEqualTo(RespCodes.Ok);
        await Assert.That(results[1].Code).IsEqualTo(RespCodes.Ok);
        await Assert.That(results[0].Data!.Hits + results[1].Data!.Hits).IsEqualTo(1);
        await Assert.That(results[0].Data!.Duplicates + results[1].Data!.Duplicates).IsEqualTo(1);
        await Assert.That(results[0].Data!.DownloadsSubmitted + results[1].Data!.DownloadsSubmitted).IsEqualTo(1);

        using var check = db.NewContext();
        var candidates = await check.MediaRssCandidates.AsNoTracking().ToListAsync();
        await Assert.That(candidates.Count).IsEqualTo(1);
        var candidate = candidates[0];
        await Assert.That(candidate.State).IsEqualTo(MediaRssCandidateStates.Downloading);
        await Assert.That(candidate.DownloadTaskId).IsEqualTo("task-1");
        await Assert.That(candidate.DownloadTool).IsEqualTo("aria2");
        await Assert.That(candidate.StageDirectory).IsEqualTo($"/staging/rss-{candidate.Id}");
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(1);
        await Assert.That(fed.Offline.Requests[0].Path).IsEqualTo($"/staging/rss-{candidate.Id}");
        await Assert.That(fed.Fs.CreatedDirs.Contains("/staging")).IsTrue();
        await Assert.That(fed.Fs.CreatedDirs.Contains($"/staging/rss-{candidate.Id}")).IsTrue();

        // 任务完成后后台推进。
        fed.Tasks.Set("task-1", TaskState.Succeeded);
        await SeedTransferAsync(check, TaskState.Running);
        await svc1.ReconcileAsync();
        await Assert.That((await check.MediaRssCandidates.AsNoTracking().SingleAsync()).State)
            .IsEqualTo(MediaRssCandidateStates.Downloading);
        (await check.BackgroundTasks.SingleAsync()).State = TaskState.Errored;
        await check.SaveChangesAsync();
        await svc1.ReconcileAsync();
        await Assert.That((await check.MediaRssCandidates.AsNoTracking().SingleAsync()).State)
            .IsEqualTo(MediaRssCandidateStates.Failed);
        var retried = await svc1.RetryCandidateAsync(candidate.Id, Admin);
        await Assert.That(retried.Code).IsEqualTo(200);
        await Assert.That(fed.Tasks.Retries.Single()).IsEqualTo("transfer-1");
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(1);
        (await check.BackgroundTasks.SingleAsync()).State = TaskState.Succeeded;
        await check.SaveChangesAsync();
        await svc1.ReconcileAsync();
        var done = await check.MediaRssCandidates.AsNoTracking().SingleAsync();
        await Assert.That(done.State).IsEqualTo(MediaRssCandidateStates.Downloaded);
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(1);
    }

    // ------------------------------------------------------------------
    // 3. 库内库存 / 版本 / 批次与跨源在途匹配（只读试读）
    // ------------------------------------------------------------------

    [Test]
    public async Task Library_Version_And_InFlight_Matching_Classification()
    {
        using var db = new TestDb();
        using var ctx = db.NewContext();
        var fed = new TestFeed();
        var svc = fed.NewService(ctx);

        var libraryId = await SeedLibraryAsync(ctx, "/lib");
        await SeedItemAsync(ctx, libraryId, "Show Name",
            "/lib/Show Name/Show.Name.S01E02.1080p.WEB-DL.mkv");

        fed.Fetcher.Feed = new RssFetchResult("Demo Feed",
        [
            // 已在库：同媒体、同季集、同版本。
            It("Show.Name.S01E02.1080p.WEB-DL", "g-ingested", Enc("Show.Name.S01E02.1080p.WEB-DL")),
            // 同片不同版本：允许作为新版本命中。
            It("Show.Name.S01E02.2160p.WEB-DL", "g-newver", Enc("Show.Name.S01E02.2160p.WEB-DL")),
            // 同批次内同媒体同版本的第二个不同 GUID：批次内去重为重复。
            It("Show.Name.S01E02.2160p.WEB-DL", "g-newver-dup", "https://cdn.example/Show.Name.S01E02.2160p.WEB-DL.copy.mkv"),
            // 版本未知、库内同季集有版本 → 等待确认。
            It("Show.Name.S01E02.German.DL", "g-nover", Enc("Show.Name.S01E02.German.DL")),
            // 关键词排除。
            It("Other.Movie.2024.Trailer.1080p.WEB-DL", "g-trailer", Enc("Other.Movie.2024.Trailer.1080p.WEB-DL")),
            // 没有可下载地址。
            It("No.Link.Movie.2024.1080p.WEB-DL", "g-nolink", null),
            // 库内没有这一集：命中。
            It("Show.Name.S01E03.1080p.WEB-DL", "g-ep3", Enc("Show.Name.S01E03.1080p.WEB-DL")),
        ]);

        var preview = await svc.PreviewAsync(new RssPreviewRequest
        {
            Url = "https://feed.example/rss",
            ExcludeKeywords = "Trailer",
            LibraryId = libraryId,
        }, Admin);

        await Assert.That(preview.Code).IsEqualTo(RespCodes.Ok);
        var data = preview.Data!;
        await Assert.That(data.Total).IsEqualTo(7);
        await Assert.That(data.Hits).IsEqualTo(2);
        await Assert.That(data.Ingested).IsEqualTo(1);
        await Assert.That(data.Duplicates).IsEqualTo(1);
        await Assert.That(data.Awaiting).IsEqualTo(1);
        await Assert.That(data.Excluded).IsEqualTo(2);

        var ingested = PreviewEntry(data, "g-ingested");
        await Assert.That(ingested.Status).IsEqualTo("ingested");
        await Assert.That(ingested.Reason).IsEqualTo(MediaRssReasons.LibraryDuplicate);
        await Assert.That(ingested.ItemId).IsNotNull();
        await Assert.That(ingested.Version).IsEqualTo("1080p");

        var newVer = PreviewEntry(data, "g-newver");
        await Assert.That(newVer.Status).IsEqualTo("hit");
        await Assert.That(newVer.Version).IsEqualTo("2160p");
        await Assert.That(newVer.Season).IsEqualTo(1);
        await Assert.That(newVer.Episode).IsEqualTo(2);

        var batchDup = PreviewEntry(data, "g-newver-dup");
        await Assert.That(batchDup.Status).IsEqualTo("duplicate");
        await Assert.That(batchDup.Reason).IsEqualTo(MediaRssReasons.InFlightDuplicate);

        var ambiguous = PreviewEntry(data, "g-nover");
        await Assert.That(ambiguous.Status).IsEqualTo("awaiting_confirmation");
        await Assert.That(ambiguous.Reason).IsEqualTo(MediaRssReasons.AmbiguousMatch);

        var filtered = PreviewEntry(data, "g-trailer");
        await Assert.That(filtered.Status).IsEqualTo("excluded");
        await Assert.That(filtered.Reason).IsEqualTo(MediaRssReasons.FilteredOut);

        var noLink = PreviewEntry(data, "g-nolink");
        await Assert.That(noLink.Status).IsEqualTo("excluded");
        await Assert.That(noLink.Reason).IsEqualTo(MediaRssReasons.NoLink);

        await Assert.That(PreviewEntry(data, "g-ep3").Status).IsEqualTo("hit");

        // 试读只读：不落候选、不下载、不建目录、不生成整理计划。
        await Assert.That(await ctx.MediaRssCandidates.CountAsync()).IsEqualTo(0);
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(0);
        await Assert.That(fed.Fs.CreatedDirs.Count).IsEqualTo(0);
        await Assert.That(fed.Organize.Plans.Count).IsEqualTo(0);
    }

    // ------------------------------------------------------------------
    // 4. 源不可用：失败信息脱敏
    // ------------------------------------------------------------------

    [Test]
    public async Task Source_Failure_Records_Masked_LastError()
    {
        using var db = new TestDb();
        using var ctx = db.NewContext();
        var fed = new TestFeed();
        var svc = fed.NewService(ctx);

        const string url = "https://feed.example/rss?passkey=SECRET";
        var created = await svc.CreateAsync(SubRequest(url: url), Admin);
        var subId = created.Data!.Id;

        fed.Fetcher.Throw = new InvalidOperationException($"upstream failed for {url}");
        var result = await svc.CheckAsync(subId, apply: true, Admin);

        await Assert.That(result.Code).IsEqualTo(RespCodes.BadRequest);
        await Assert.That(result.Message.Contains("SECRET")).IsFalse();
        await Assert.That(result.Message.Contains("?***")).IsTrue();

        var sub = await ctx.MediaRssSubscriptions.AsNoTracking().SingleAsync();
        await Assert.That(sub.LastError).IsNotNull();
        await Assert.That(sub.LastError!.Contains("SECRET")).IsFalse();
        await Assert.That(sub.LastError.Contains("?***")).IsTrue();
        await Assert.That(sub.LastCheckedAt).IsNull();
        await Assert.That(await ctx.MediaRssCandidates.CountAsync()).IsEqualTo(0);

        // 源恢复后检查成功会清空 LastError。
        fed.Fetcher.Throw = null;
        fed.Fetcher.Feed = new RssFetchResult("Demo Feed", []);
        await Assert.That(await svc.CheckDueAsync()).IsEqualTo(0);
        var ok = await svc.CheckAsync(subId, apply: true, Admin);
        await Assert.That(ok.Code).IsEqualTo(RespCodes.Ok);
        var recovered = await ctx.MediaRssSubscriptions.AsNoTracking().SingleAsync();
        await Assert.That(recovered.LastError).IsNull();
        await Assert.That(recovered.LastCheckedAt).IsNotNull();
    }

    // ------------------------------------------------------------------
    // 5. 下载完成后重启：按持久化状态对账，扫描进度丢失后重新触发
    // ------------------------------------------------------------------

    [Test]
    [Arguments("aria2", TaskType.Aria2Down, TaskType.Aria2Transfer)]
    [Arguments("Thunder", TaskType.ThunderDown, TaskType.ThunderTransfer)]
    public async Task Download_Completion_After_Restart_Reconciles_To_Ingested(string tool, TaskType down, TaskType transfer)
    {
        using var db = new TestDb();
        var fed = new TestFeed();
        long subId;
        long libraryId;
        long candidateId;

        using (var ctx1 = db.NewContext())
        {
            libraryId = await SeedLibraryAsync(ctx1, "/lib");
            var svc1 = fed.NewService(ctx1);
            var created = await svc1.CreateAsync(SubRequest(
                autoDownload: true, tool: tool, staging: "/lib/staging", libraryId: libraryId), Admin);
            await Assert.That(created.Code).IsEqualTo(RespCodes.Ok);
            subId = created.Data!.Id;

            fed.Fetcher.Feed = new RssFetchResult("Demo Feed",
            [
                It("Show.Name.S01E02.1080p.WEB-DL", "g-1", Enc("Show.Name.S01E02.1080p.WEB-DL")),
            ]);
            var check = await svc1.CheckAsync(subId, apply: true, Admin);
            await Assert.That(check.Code).IsEqualTo(RespCodes.Ok);
            await Assert.That(check.Data!.DownloadsSubmitted).IsEqualTo(1);
            candidateId = check.Data.Entries.Single().CandidateId!.Value;
            await Assert.That(fed.Offline.Requests.Count).IsEqualTo(1);
        }

        // 重启：全新 DbContext 与服务实例；任务中心与文件系统保留，扫描内存进度归零。
        fed.Tasks.Set("task-1", TaskState.Succeeded, type: down);
        fed.Scans.State = "idle";
        long itemId;
        using (var ctx2 = db.NewContext())
        {
            var svc2 = fed.NewService(ctx2);
            const string delayed = "Show.Name.S01E03.1080p.WEB-DL.mkv";
            await SeedTransferAsync(ctx2, type: transfer, extraVideo: delayed);
            await svc2.ReconcileAsync();
            var downloaded = await CandidateAsync(ctx2, candidateId);
            await Assert.That(downloaded.State).IsEqualTo(MediaRssCandidateStates.Downloaded);
            await Assert.That(downloaded.DownloadedAt).IsNotNull();

            // 暂存目录出现视频：需要连续两次相同快照才算稳定。
            fed.Fs.AddFile($"/lib/staging/rss-{candidateId}", "Show.Name.S01E02.1080p.WEB-DL.mkv", 1000, fed.Time.UtcNow);
            await svc2.ReconcileAsync();
            await svc2.ReconcileAsync();
            await Assert.That(fed.Scans.Started.Count).IsEqualTo(0);
            fed.Fs.AddFile($"/lib/staging/rss-{candidateId}", delayed, 1000, fed.Time.UtcNow);
            await svc2.ReconcileAsync();
            var once = await CandidateAsync(ctx2, candidateId);
            await Assert.That(once.State).IsEqualTo(MediaRssCandidateStates.Downloaded);
            await Assert.That(once.StableChecks).IsEqualTo(1);

            await svc2.ReconcileAsync();
            var scanning = await CandidateAsync(ctx2, candidateId);
            await Assert.That(scanning.State).IsEqualTo(MediaRssCandidateStates.Scanning);
            await Assert.That(scanning.ScanPurpose).IsEqualTo("verify");
            await Assert.That(fed.Scans.Started.Count).IsEqualTo(1);
            // 重启后不会重复投递下载。
            await Assert.That(fed.Offline.Requests.Count).IsEqualTo(1);
        }

        // 扫描进行中再次重启：扫描进度（内存态）丢失，服务应先发现 idle 并重新触发。
        fed.Scans.State = "idle";
        using (var ctx3 = db.NewContext())
        {
            var svc3 = fed.NewService(ctx3);
            await svc3.ReconcileAsync();
            await Assert.That(fed.Scans.Started.Count).IsEqualTo(1); // 宽限期内不立刻重复触发

            fed.Time.Advance(TimeSpan.FromSeconds(10));
            await svc3.ReconcileAsync();
            await Assert.That(fed.Scans.Started.Count).IsEqualTo(2);
            var stillScanning = await CandidateAsync(ctx3, candidateId);
            await Assert.That(stillScanning.State).IsEqualTo(MediaRssCandidateStates.Scanning);

            // 扫描完成并已把暂存文件索引进库。
            itemId = await SeedItemAsync(ctx3, libraryId, "Show Name",
                $"/lib/staging/rss-{candidateId}/Show.Name.S01E02.1080p.WEB-DL.mkv");
            await PersistScanAsync(ctx3, fed, libraryId);
            await svc3.ReconcileAsync();

            await Assert.That((await CandidateAsync(ctx3, candidateId)).Reason)
                .IsEqualTo(MediaRssReasons.IngestVerifyFailed);
            await Assert.That((await svc3.RetryCandidateAsync(candidateId, Admin)).Code).IsEqualTo(200);
            ctx3.MediaFiles.Add(new MediaFile
            {
                ItemId = itemId,
                Path = $"/lib/staging/rss-{candidateId}/Show.Name.S01E03.1080p.WEB-DL.mkv",
                Size = 1000, CreatedAt = fed.Time.UtcNow,
            });
            await ctx3.SaveChangesAsync();
            await PersistScanAsync(ctx3, fed, libraryId);
            await svc3.ReconcileAsync();
            var final = await CandidateAsync(ctx3, candidateId);
            await Assert.That(final.State).IsEqualTo(MediaRssCandidateStates.Ingested);
            await Assert.That(final.ItemId).IsEqualTo(itemId);
            await Assert.That(final.CompletedAt).IsNotNull();
            await Assert.That(final.Reason).IsNull();
            await Assert.That(await ctx3.MediaRssCandidates.CountAsync()).IsEqualTo(1);
            await Assert.That(fed.Offline.Requests.Count).IsEqualTo(1);
            await Assert.That(fed.Scans.Started.Count).IsEqualTo(3);
        }
    }

    // ------------------------------------------------------------------
    // 6. 提交不明：对账时先查任务中心挂回已有任务，不重复投递
    // ------------------------------------------------------------------

    [Test]
    public async Task Submit_Unknown_Attaches_To_Task_Center_On_Reconcile()
    {
        using var db = new TestDb();
        using var ctx = db.NewContext();
        var fed = new TestFeed();
        var svc = fed.NewService(ctx);

        var created = await svc.CreateAsync(SubRequest(
            autoDownload: true, tool: "aria2", staging: "/staging"), Admin);
        var subId = created.Data!.Id;
        var enclosure = Enc("Show.Name.S01E02.1080p.WEB-DL");
        fed.Fetcher.Feed = new RssFetchResult("Demo Feed",
        [
            It("Show.Name.S01E02.1080p.WEB-DL", "g-1", enclosure),
        ]);
        fed.Offline.ThrowOnSubmit = true;

        var check = await svc.CheckAsync(subId, apply: true, Admin);
        await Assert.That(check.Code).IsEqualTo(RespCodes.Ok);
        await Assert.That(check.Data!.DownloadsSubmitted).IsEqualTo(0);
        var candidateId = check.Data.Entries.Single().CandidateId!.Value;

        var pending = await CandidateAsync(ctx, candidateId);
        await Assert.That(pending.State).IsEqualTo(MediaRssCandidateStates.Submitting);
        await Assert.That(pending.Reason).IsEqualTo(MediaRssReasons.SubmitUnknown);
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(1);

        // Same URL in a different resource directory must never be attached by name.
        fed.Tasks.AddUndone(new TaskInfo { Id = "wrong-url-only", Type = TaskType.Aria2Down,
            Name = enclosure, State = TaskState.Running });
        await svc.ReconcileAsync();
        await Assert.That((await CandidateAsync(ctx, candidateId)).State).IsEqualTo(MediaRssCandidateStates.Submitting);

        // The exact guarded task is durable, independent of its UI display name.
        fed.Tasks.AddUndone(new TaskInfo
        {
            Id = "hidden-1",
            Type = TaskType.Aria2Down,
            Name = enclosure,
            State = TaskState.Running,
        });
        fed.Tasks.Set("hidden-1", TaskState.Running);
        ctx.BackgroundTasks.Add(new BackgroundTask
        {
            Id = "hidden-1", Type = TaskType.Aria2Down, State = TaskState.Running, OwnerId = User.SystemUserId,
            DedupeKey = OfflineDownloadService.DownloadKey(User.SystemUserId, "aria2", pending.StageDirectory!, enclosure, 0),
            Payload = TaskRecoveryJson.Serialize(new OfflineDownloadPayload
            {
                ToolKey = "aria2", Url = enclosure, DestPath = pending.StageDirectory!,
                MediaTarget = new OfflineMediaTarget(0, "", pending.StageDirectory!, "synthetic")
            })
        });
        await ctx.SaveChangesAsync();
        await svc.ReconcileAsync();

        var attached = await CandidateAsync(ctx, candidateId);
        await Assert.That(attached.State).IsEqualTo(MediaRssCandidateStates.Downloading);
        await Assert.That(attached.DownloadTaskId).IsEqualTo("hidden-1");
        await Assert.That(attached.Reason).IsNull();
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(1);
    }

    // ------------------------------------------------------------------
    // 7. 提交不明超时转失败；重试仍先查任务中心，禁止重复投递
    // ------------------------------------------------------------------

    [Test]
    public async Task Submit_Unknown_Fails_After_Grace_And_Retry_Checks_Task_Center_First()
    {
        using var db = new TestDb();
        using var ctx = db.NewContext();
        var fed = new TestFeed();
        var svc = fed.NewService(ctx);

        var created = await svc.CreateAsync(SubRequest(
            autoDownload: true, tool: "aria2", staging: "/staging"), Admin);
        var subId = created.Data!.Id;
        var enclosure = Enc("Show.Name.S01E02.1080p.WEB-DL");
        fed.Fetcher.Feed = new RssFetchResult("Demo Feed",
        [
            It("Show.Name.S01E02.1080p.WEB-DL", "g-1", enclosure),
        ]);
        fed.Offline.ThrowOnSubmit = true;
        var check = await svc.CheckAsync(subId, apply: true, Admin);
        var candidateId = check.Data!.Entries.Single().CandidateId!.Value;

        // 宽限期内对账保持 submitting。
        await svc.ReconcileAsync();
        await Assert.That((await CandidateAsync(ctx, candidateId)).State)
            .IsEqualTo(MediaRssCandidateStates.Submitting);

        // 超过宽限期：转为失败（submit_unknown），提示先查任务中心。
        fed.Time.Advance(TimeSpan.FromMinutes(3));
        await svc.ReconcileAsync();
        var failed = await CandidateAsync(ctx, candidateId);
        await Assert.That(failed.State).IsEqualTo(MediaRssCandidateStates.Failed);
        await Assert.That(failed.Reason).IsEqualTo(MediaRssReasons.SubmitUnknown);
        await Assert.That(failed.Error!.Contains("task center")).IsTrue();

        // 任务中心已有该 URL 的任务：重试只挂回任务，不再调下载器。
        fed.Tasks.AddDone(new TaskInfo
        {
            Id = "hidden-9",
            Type = TaskType.Aria2Down,
            Name = enclosure,
            State = TaskState.Running,
        });
        fed.Tasks.Set("hidden-9", TaskState.Running);
        ctx.BackgroundTasks.Add(new BackgroundTask
        {
            Id = "hidden-9", Type = TaskType.Aria2Down, State = TaskState.Running, OwnerId = User.SystemUserId,
            DedupeKey = OfflineDownloadService.DownloadKey(User.SystemUserId, "aria2", failed.StageDirectory!, enclosure, 0),
            Payload = TaskRecoveryJson.Serialize(new OfflineDownloadPayload
            {
                ToolKey = "aria2", Url = enclosure, DestPath = failed.StageDirectory!,
                MediaTarget = new OfflineMediaTarget(0, "", failed.StageDirectory!, "synthetic")
            })
        });
        await ctx.SaveChangesAsync();
        var retried = await svc.RetryCandidateAsync(candidateId, Admin);
        await Assert.That(retried.Code).IsEqualTo(RespCodes.Ok);
        await Assert.That(retried.Data!.State).IsEqualTo(MediaRssCandidateStates.Downloading);
        await Assert.That(retried.Data.DownloadTaskId).IsEqualTo("hidden-9");
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(1);
    }

    // ------------------------------------------------------------------
    // 8. 整理冲突暂停；重试重新生成计划并完成入库核对
    // ------------------------------------------------------------------

    [Test]
    public async Task Organize_Conflict_Pauses_And_Retry_Replans_Then_Verifies_Ingest()
    {
        using var db = new TestDb();
        using var ctx = db.NewContext();
        var fed = new TestFeed();
        var svc = fed.NewService(ctx);

        var libraryId = await SeedLibraryAsync(ctx, "/lib");
        var created = await svc.CreateAsync(SubRequest(
            autoDownload: true, tool: "aria2", staging: "/lib/staging",
            autoOrganize: true, libraryId: libraryId, preset: "movie"), Admin);
        await Assert.That(created.Code).IsEqualTo(RespCodes.Ok);
        var subId = created.Data!.Id;

        fed.Fetcher.Feed = new RssFetchResult("Demo Feed",
        [
            It("Show.Name.S01E02.1080p.WEB-DL", "g-1", Enc("Show.Name.S01E02.1080p.WEB-DL")),
        ]);
        var check = await svc.CheckAsync(subId, apply: true, Admin);
        await Assert.That(check.Code).IsEqualTo(RespCodes.Ok);
        var candidateId = check.Data!.Entries.Single().CandidateId!.Value;
        var stageDir = $"/lib/staging/rss-{candidateId}";
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(1);
        await Assert.That(fed.Offline.Requests[0].Path).IsEqualTo(stageDir);

        // 下载完成 → 文件稳定（两次一致快照）→ 进入索引扫描。
        fed.Tasks.Set("task-1", TaskState.Succeeded);
        await SeedTransferAsync(ctx);
        await svc.ReconcileAsync(); // downloading → downloaded
        fed.Fs.AddFile(stageDir, "Show.Name.S01E02.1080p.WEB-DL.mkv", 1000, fed.Time.UtcNow);
        await svc.ReconcileAsync(); // stable 1
        await svc.ReconcileAsync(); // stable 2 → indexing + 触发扫描
        var indexing = await CandidateAsync(ctx, candidateId);
        await Assert.That(indexing.State).IsEqualTo(MediaRssCandidateStates.Indexing);
        await Assert.That(indexing.ScanPurpose).IsEqualTo("index");
        await Assert.That(fed.Scans.Started.Count).IsEqualTo(1);

        // 扫描把暂存文件索引进库（替身：直接写入 MediaItem / MediaFile）。
        var itemId = await SeedItemAsync(ctx, libraryId, "Show Name",
            $"{stageDir}/Show.Name.S01E02.1080p.WEB-DL.mkv");

        // 整理计划存在冲突：暂停在 conflict，不确认、不触发核验扫描。
        fed.Organize.Planner = (_, _) => new OrganizeBatchView
        {
            Id = 77,
            Preset = "movie",
            Revision = 1,
            State = "preview",
            ConflictGroups = 1,
            ReadyGroups = 0,
            Groups =
            [
                new OrganizeGroupView
                {
                    Id = 101,
                    BatchId = 77,
                    State = "conflict",
                    Reason = "target_exists",
                    Detail = "target already exists",
                },
            ],
        };
        await PersistScanAsync(ctx, fed, libraryId);
        await svc.ReconcileAsync();

        var conflict = await CandidateAsync(ctx, candidateId);
        await Assert.That(conflict.State).IsEqualTo(MediaRssCandidateStates.Conflict);
        await Assert.That(conflict.OrganizeBatchId).IsEqualTo(77);
        await Assert.That(conflict.Reason).IsEqualTo("target_exists");
        await Assert.That(conflict.Error).IsEqualTo("target already exists");
        await Assert.That(fed.Organize.Plans.Count).IsEqualTo(1);
        await Assert.That(fed.Organize.ConfirmCalls).IsEqualTo(0);
        await Assert.That(fed.Scans.Started.Count).IsEqualTo(1);

        // 冲突态不再被后台推进（暂停等待管理员处理）。
        await svc.ReconcileAsync();
        await Assert.That((await CandidateAsync(ctx, candidateId)).State)
            .IsEqualTo(MediaRssCandidateStates.Conflict);
        await Assert.That(fed.Organize.ConfirmCalls).IsEqualTo(0);

        // 重试：重新扫描暂存并生成新计划（可执行）→ 确认 → 整理完成 → 核验扫描 → 入库。
        var chosenFile = await ctx.MediaFiles.AsNoTracking().SingleAsync();
        fed.Organize.Planner = (_, _) => new OrganizeBatchView
        {
            Id = 78, LibraryId = libraryId,
            Preset = "movie",
            Revision = 1,
            State = "preview",
            ReadyGroups = 1,
            Groups =
            [
                new OrganizeGroupView { Id = 201, BatchId = 78, State = "ready", Label = "Show Name", Items = [
                    new OrganizeItemView { FileId = chosenFile.Id, Role = "video", Source = chosenFile.Path,
                        Target = "/lib/Show Name/Show.Name.S01E02.1080p.WEB-DL.mkv", Size = 1000, State = "pending" }
                ] },
            ],
        };
        var retried = await svc.RetryCandidateAsync(candidateId, Admin);
        await Assert.That(retried.Code).IsEqualTo(RespCodes.Ok);
        await Assert.That(retried.Data!.State).IsEqualTo(MediaRssCandidateStates.Indexing);
        await Assert.That(fed.Scans.Started.Count).IsEqualTo(2);

        await PersistScanAsync(ctx, fed, libraryId);
        await svc.ReconcileAsync();
        var organized = await CandidateAsync(ctx, candidateId);
        await Assert.That(organized.State).IsEqualTo(MediaRssCandidateStates.Organized);
        await Assert.That(organized.OrganizeBatchId).IsEqualTo(78);
        await Assert.That(fed.Organize.Plans.Count).IsEqualTo(2);
        await Assert.That(fed.Organize.ConfirmCalls).IsEqualTo(1);

        await svc.ReconcileAsync(); // organized → scanning + 触发核验扫描
        var verifying = await CandidateAsync(ctx, candidateId);
        await Assert.That(verifying.State).IsEqualTo(MediaRssCandidateStates.Scanning);
        await Assert.That(verifying.ScanPurpose).IsEqualTo("verify");
        await Assert.That(fed.Scans.Started.Count).IsEqualTo(3);

        // 整理明细（替身：录一条 video 明细指向已索引的 MediaFile）。
        var fileId = await ctx.MediaFiles.AsNoTracking().Select(f => f.Id).FirstAsync();
        (await ctx.MediaFiles.SingleAsync(f => f.Id == fileId)).Path = "/lib/Show Name/Show.Name.S01E02.1080p.WEB-DL.mkv";
        await SeedOrganizeVideoItemAsync(ctx, libraryId, 78, 201, fileId);

        await PersistScanAsync(ctx, fed, libraryId);
        await svc.ReconcileAsync();
        var final = await CandidateAsync(ctx, candidateId);
        await Assert.That(final.State).IsEqualTo(MediaRssCandidateStates.Ingested);
        await Assert.That(final.ItemId).IsEqualTo(itemId);
        await Assert.That(final.CompletedAt).IsNotNull();
        await Assert.That(final.Reason).IsNull();
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(1);
        await Assert.That(fed.Organize.ConfirmCalls).IsEqualTo(1);
    }

    // ------------------------------------------------------------------
    // 9. 扫描失败：自动 / 手动重试都只重试扫描，不重放下载或整理
    // ------------------------------------------------------------------

    [Test]
    public async Task Scan_Failure_Only_Retries_Scan()
    {
        using var db = new TestDb();
        using var ctx = db.NewContext();
        var fed = new TestFeed();
        var svc = fed.NewService(ctx);

        var libraryId = await SeedLibraryAsync(ctx, "/lib");
        var now = fed.Time.UtcNow;
        var sub = new MediaRssSubscription
        {
            Name = "S",
            Url = "https://feed.example/rss",
            Enabled = true,
            CheckIntervalMinutes = 60,
            AutoDownload = true,
            DownloadTool = "aria2",
            StagingDirectory = "/lib/staging",
            AutoOrganize = true,
            LibraryId = libraryId,
            Preset = "movie",
            CreatedAt = now,
            UpdatedAt = now,
        };
        ctx.MediaRssSubscriptions.Add(sub);
        await ctx.SaveChangesAsync();
        var candidate = new MediaRssCandidate
        {
            SubscriptionId = sub.Id,
            EntryGuid = "g-1",
            DedupeKey = "guid:g-1",
            Link = string.Empty,
            Title = "Show.Name.S01E02.1080p.WEB-DL",
            EnclosureUrl = Enc("Show.Name.S01E02.1080p.WEB-DL"),
            TitleKey = "showname",
            MediaTitle = "Show Name",
            Season = 1,
            Episode = 2,
            Version = "1080p",
            MediaKey = "showname|1|2|1080p",
            State = MediaRssCandidateStates.Scanning,
            ScanPurpose = "verify",
            OrganizeBatchId = 55,
            LibraryId = libraryId,
            DownloadTool = "aria2",
            DownloadTaskId = "task-1",
            StageDirectory = "/lib/staging/rss-1",
            DownloadedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };
        ctx.MediaRssCandidates.Add(candidate);
        await ctx.SaveChangesAsync();

        await SeedTransferAsync(ctx);
        // 核验扫描失败：只记 scan_failed，不重投下载、不重新整理。
        fed.Scans.State = "failed";
        await svc.ReconcileAsync();
        var failed = await CandidateAsync(ctx, candidate.Id);
        await Assert.That(failed.State).IsEqualTo(MediaRssCandidateStates.ScanFailed);
        await Assert.That(failed.Reason).IsEqualTo(MediaRssReasons.ScanFailed);
        await Assert.That(failed.Error!.Contains("failed")).IsTrue();
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(0);
        await Assert.That(fed.Organize.ConfirmCalls).IsEqualTo(0);
        await Assert.That(fed.Scans.Started.Count).IsEqualTo(0);

        // 超过重试间隔后自动只重试扫描。
        fed.Time.Advance(TimeSpan.FromMinutes(2));
        await svc.ReconcileAsync();
        var retrying = await CandidateAsync(ctx, candidate.Id);
        await Assert.That(retrying.State).IsEqualTo(MediaRssCandidateStates.Scanning);
        await Assert.That(retrying.ScanPurpose).IsEqualTo("verify");
        await Assert.That(fed.Scans.Started.Count).IsEqualTo(1);
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(0);
        await Assert.That(fed.Organize.ConfirmCalls).IsEqualTo(0);

        // 再次失败后手动重试：仍只触发扫描。
        fed.Scans.State = "failed";
        await svc.ReconcileAsync();
        await Assert.That((await CandidateAsync(ctx, candidate.Id)).State)
            .IsEqualTo(MediaRssCandidateStates.ScanFailed);
        var retried = await svc.RetryCandidateAsync(candidate.Id, Admin);
        await Assert.That(retried.Code).IsEqualTo(RespCodes.Ok);
        await Assert.That(retried.Data!.State).IsEqualTo(MediaRssCandidateStates.Scanning);
        await Assert.That(fed.Scans.Started.Count).IsEqualTo(2);
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(0);
        await Assert.That(fed.Organize.ConfirmCalls).IsEqualTo(0);

        // 扫描成功后按整理明细核对入库条目。
        var itemId = await SeedItemAsync(ctx, libraryId, "Show Name",
            "/lib/Show Name/Show.Name.S01E02.1080p.WEB-DL.mkv");
        var fileId = await ctx.MediaFiles.AsNoTracking().Select(f => f.Id).SingleAsync();
        await SeedOrganizeVideoItemAsync(ctx, libraryId, 55, 501, fileId);
        await PersistScanAsync(ctx, fed, libraryId);
        await svc.ReconcileAsync();

        var final = await CandidateAsync(ctx, candidate.Id);
        await Assert.That(final.State).IsEqualTo(MediaRssCandidateStates.Ingested);
        await Assert.That(final.ItemId).IsEqualTo(itemId);
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(0);
        await Assert.That(fed.Organize.ConfirmCalls).IsEqualTo(0);
    }

    // ------------------------------------------------------------------
    // 10. 手动下载 + 跨源在途核对（同版本重复、不同版本放行）
    // ------------------------------------------------------------------

    [Test]
    public async Task Manual_Download_And_Cross_Source_In_Flight_Dedupe()
    {
        using var db = new TestDb();
        using var ctx = db.NewContext();
        var fed = new TestFeed();
        var svc = fed.NewService(ctx);

        var sub1 = await svc.CreateAsync(SubRequest(
            url: "https://feed1.example/rss", tool: "aria2", staging: "/staging1"), Admin);
        await Assert.That(sub1.Code).IsEqualTo(RespCodes.Ok);
        var sub2 = await svc.CreateAsync(SubRequest(
            url: "https://feed2.example/rss", tool: "aria2", staging: "/staging2"), Admin);
        await Assert.That(sub2.Code).IsEqualTo(RespCodes.Ok);

        fed.Fetcher.Feed = new RssFetchResult("Feed 1",
        [
            It("Show.Name.S01E02.1080p.WEB-DL", "g-a", Enc("Show.Name.S01E02.1080p.WEB-DL")),
        ]);
        var check1 = await svc.CheckAsync(sub1.Data!.Id, apply: true, Admin);
        await Assert.That(check1.Code).IsEqualTo(RespCodes.Ok);
        await Assert.That(check1.Data!.Hits).IsEqualTo(1);
        await Assert.That(check1.Data.DownloadsSubmitted).IsEqualTo(0);
        var cand1 = check1.Data.Entries.Single().CandidateId!.Value;
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(0);

        // 未开启自动下载：命中只提示；手动下载才提交。
        var manual = await svc.DownloadCandidateAsync(cand1, Admin);
        await Assert.That(manual.Code).IsEqualTo(RespCodes.Ok);
        await Assert.That(manual.Data!.State).IsEqualTo(MediaRssCandidateStates.Downloading);
        await Assert.That(manual.Data.StageDirectory).IsEqualTo($"/staging1/rss-{cand1}");
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(1);
        await Assert.That(fed.Offline.Requests[0].Path).IsEqualTo($"/staging1/rss-{cand1}");
        await Assert.That(fed.Offline.Requests[0].MediaLibraryId).IsEqualTo(0L);
        // 已在途的候选不能重复手动下载。
        var again = await svc.DownloadCandidateAsync(cand1, Admin);
        await Assert.That(again.Code).IsEqualTo(RespCodes.Conflict);

        // 另一个来源同时出现同版本（重复）与不同版本（放行）。
        fed.Fetcher.Feed = new RssFetchResult("Feed 2",
        [
            It("Show.Name.S01E02.1080p.WEB-DL", "g-b", "https://cdn2.example/Show.Name.S01E02.1080p.WEB-DL.mkv"),
            It("Show.Name.S01E02.2160p.WEB-DL", "g-c", "https://cdn2.example/Show.Name.S01E02.2160p.WEB-DL.mkv"),
        ]);
        var check2 = await svc.CheckAsync(sub2.Data!.Id, apply: true, Admin);
        await Assert.That(check2.Code).IsEqualTo(RespCodes.Ok);
        await Assert.That(check2.Data!.Hits).IsEqualTo(1);
        await Assert.That(check2.Data.Duplicates).IsEqualTo(1);
        var dup = CheckEntry(check2.Data, "g-b");
        await Assert.That(dup.Status).IsEqualTo("duplicate");
        await Assert.That(dup.Reason).IsEqualTo(MediaRssReasons.InFlightDuplicate);
        var hit = CheckEntry(check2.Data, "g-c");
        await Assert.That(hit.Status).IsEqualTo("hit");
        await Assert.That(hit.Version).IsEqualTo("2160p");

        var cand3 = hit.CandidateId!.Value;
        var manual2 = await svc.DownloadCandidateAsync(cand3, Admin);
        await Assert.That(manual2.Code).IsEqualTo(RespCodes.Ok);
        await Assert.That(manual2.Data!.State).IsEqualTo(MediaRssCandidateStates.Downloading);
        await Assert.That(manual2.Data.StageDirectory).IsEqualTo($"/staging2/rss-{cand3}");
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(2);
        await Assert.That(fed.Offline.Requests[1].Path).IsEqualTo($"/staging2/rss-{cand3}");
    }

    // ------------------------------------------------------------------
    // 11. 下载完成但没有视频文件：超时判空
    // ------------------------------------------------------------------

    [Test]
    public async Task RootFreeRssCannotSubmitAfterNestedLibraryTakesStaging()
    {
        using var db = new TestDb();
        using var ctx = db.NewContext();
        var fed = new TestFeed();
        var svc = fed.NewService(ctx);
        var created = await svc.CreateAsync(SubRequest(tool: "aria2", staging: "/staging"), Admin);
        await Assert.That(created.Code).IsEqualTo(200);
        fed.Fetcher.Feed = new RssFetchResult("Demo", [It("Show.Name.S01E02.1080p.WEB-DL", "g-root", Enc("Show.Name.S01E02.1080p.WEB-DL"))]);
        var check = await svc.CheckAsync(created.Data!.Id, apply: true, Admin);
        var candidateId = check.Data!.Entries.Single().CandidateId!.Value;
        var library = await new MediaLibraryService(ctx).CreateAsync(new() { Name = "New owner", Path = $"/staging/rss-{candidateId}/child" }, Admin);
        await Assert.That(library.Code).IsEqualTo(200);
        var rejected = await svc.DownloadCandidateAsync(candidateId, Admin);
        await Assert.That(rejected.Code).IsNotEqualTo(200);
        await Assert.That((await CandidateAsync(ctx, candidateId)).Reason).IsEqualTo(MediaRssReasons.RootConflict);
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(0);
        await Assert.That((await svc.RetryCandidateAsync(candidateId, Admin)).Code).IsEqualTo(409);
    }

    [Test]
    public async Task Download_Empty_Fails_After_Timeout()
    {
        using var db = new TestDb();
        using var ctx = db.NewContext();
        var fed = new TestFeed();
        var svc = fed.NewService(ctx);

        var created = await svc.CreateAsync(SubRequest(
            autoDownload: true, tool: "aria2", staging: "/staging"), Admin);
        var subId = created.Data!.Id;
        fed.Fetcher.Feed = new RssFetchResult("Demo Feed",
        [
            It("Show.Name.S01E02.1080p.WEB-DL", "g-1", Enc("Show.Name.S01E02.1080p.WEB-DL")),
        ]);
        var check = await svc.CheckAsync(subId, apply: true, Admin);
        var candidateId = check.Data!.Entries.Single().CandidateId!.Value;
        var stageDir = $"/staging/rss-{candidateId}";

        fed.Tasks.Set("task-1", TaskState.Succeeded);
        await SeedTransferAsync(ctx);
        await svc.ReconcileAsync();
        await Assert.That((await CandidateAsync(ctx, candidateId)).State)
            .IsEqualTo(MediaRssCandidateStates.Downloaded);

        // 清单内的视频尚未出现：等待超时后判为 download_empty。
        await svc.ReconcileAsync();
        await Assert.That((await CandidateAsync(ctx, candidateId)).State)
            .IsEqualTo(MediaRssCandidateStates.Downloaded);

        fed.Time.Advance(TimeSpan.FromMinutes(11));
        await svc.ReconcileAsync();
        var failed = await CandidateAsync(ctx, candidateId);
        await Assert.That(failed.State).IsEqualTo(MediaRssCandidateStates.Failed);
        await Assert.That(failed.Reason).IsEqualTo(MediaRssReasons.DownloadEmpty);
        await Assert.That(failed.Error!.Contains("expected video")).IsTrue();
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Scan_Progress_Alone_And_Unreceipted_Organize_Source_Are_Refused()
    {
        using var db = new TestDb();
        using var ctx = db.NewContext();
        var fed = new TestFeed();
        var svc = fed.NewService(ctx);
        var libraryId = await SeedLibraryAsync(ctx, "/lib");
        var created = await svc.CreateAsync(SubRequest(autoDownload: true, tool: "aria2", staging: "/lib/staging",
            autoOrganize: true, libraryId: libraryId), Admin);
        fed.Fetcher.Feed = new RssFetchResult("Demo", [It("Show.Name.S01E02.1080p", "g", Enc("Show.Name.S01E02.1080p"))]);
        var check = await svc.CheckAsync(created.Data!.Id, apply: true, Admin);
        var id = check.Data!.Entries.Single().CandidateId!.Value;
        var dir = $"/lib/staging/rss-{id}";
        await SeedTransferAsync(ctx);
        fed.Tasks.Set("task-1", TaskState.Succeeded);
        await svc.ReconcileAsync();
        fed.Fs.AddFile(dir, "Show.Name.S01E02.1080p.WEB-DL.mkv", 1000, fed.Time.UtcNow);
        await svc.ReconcileAsync();
        await svc.ReconcileAsync();
        await Assert.That((await CandidateAsync(ctx, id)).State).IsEqualTo(MediaRssCandidateStates.Indexing);
        await SeedItemAsync(ctx, libraryId, "Show Name", dir + "/Show.Name.S01E02.1080p.WEB-DL.mkv");
        fed.Scans.State = "completed"; // no persisted full scan/coverage
        await svc.ReconcileAsync();
        await Assert.That((await CandidateAsync(ctx, id)).State).IsEqualTo(MediaRssCandidateStates.ScanFailed);
        await Assert.That(fed.Organize.Plans.Count).IsEqualTo(0);
        await Assert.That((await svc.RetryCandidateAsync(id, Admin)).Code).IsEqualTo(200);
        await PersistScanAsync(ctx, fed, libraryId);
        var actual = await ctx.MediaFiles.AsNoTracking().SingleAsync();
        fed.Organize.Planner = (_, _) => new OrganizeBatchView { Id = 301, LibraryId = libraryId, Revision = 1,
            State = "preview", ReadyGroups = 1, Groups = [new() { Id = 302, State = "ready", Items = [
                new() { FileId = actual.Id, Role = "video", Source = dir + "/not-transferred.mp4",
                    Target = "/lib/Show Name/output.mp4", Size = 1000, State = "pending" }
            ] }] };
        await svc.ReconcileAsync();
        await Assert.That((await CandidateAsync(ctx, id)).Reason).IsEqualTo(MediaRssReasons.TransferEvidenceMissing);
        await Assert.That(fed.Organize.ConfirmCalls).IsEqualTo(0);
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Cleared_Parent_Continues_Only_The_Original_Durable_Transfer()
    {
        using var db = new TestDb();
        using var ctx = db.NewContext();
        var fed = new TestFeed();
        var svc = fed.NewService(ctx);
        var libraryId = await SeedLibraryAsync(ctx, "/lib");
        var created = await svc.CreateAsync(SubRequest(autoDownload: true, tool: "aria2",
            staging: "/lib/staging", libraryId: libraryId), Admin);
        fed.Fetcher.Feed = new RssFetchResult("Demo", [It("Show.Name.S01E02.1080p", "g", Enc("Show.Name.S01E02.1080p"))]);
        var check = await svc.CheckAsync(created.Data!.Id, apply: true, Admin);
        var id = check.Data!.Entries.Single().CandidateId!.Value;
        await SeedTransferAsync(ctx, TaskState.Running);
        // No parent row and no in-memory Info: the user cleared the parent task.
        await svc.ReconcileAsync();
        await Assert.That((await CandidateAsync(ctx, id)).State).IsEqualTo(MediaRssCandidateStates.Downloading);
        var child = await ctx.BackgroundTasks.SingleAsync();
        child.State = TaskState.Succeeded;
        await ctx.SaveChangesAsync();
        await svc.ReconcileAsync();
        await Assert.That((await CandidateAsync(ctx, id)).State).IsEqualTo(MediaRssCandidateStates.Downloaded);
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(1);
        await Assert.That(fed.Tasks.Retries.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Cleared_Parent_Previous_Missing_State_Rechecks_Receipt_Without_Resubmission()
    {
        using var db = new TestDb();
        using var ctx = db.NewContext();
        var fed = new TestFeed();
        var svc = fed.NewService(ctx);
        var libraryId = await SeedLibraryAsync(ctx, "/lib");
        var created = await svc.CreateAsync(SubRequest(autoDownload: true, tool: "aria2",
            staging: "/lib/staging", libraryId: libraryId), Admin);
        fed.Fetcher.Feed = new RssFetchResult("Demo", [It("Show.Name.S01E02.1080p", "g", Enc("Show.Name.S01E02.1080p"))]);
        var check = await svc.CheckAsync(created.Data!.Id, apply: true, Admin);
        var id = check.Data!.Entries.Single().CandidateId!.Value;
        await svc.ReconcileAsync(); // missing both
        await Assert.That((await CandidateAsync(ctx, id)).Reason).IsEqualTo(MediaRssReasons.TaskMissing);
        await SeedTransferAsync(ctx);
        var item = await ctx.TaskItems.SingleAsync();
        item.DestinationSize--;
        await ctx.SaveChangesAsync();
        await Assert.That((await svc.RetryCandidateAsync(id, Admin)).Code).IsEqualTo(409);
        await Assert.That((await CandidateAsync(ctx, id)).Reason).IsEqualTo(MediaRssReasons.TransferEvidenceMissing);
        item.DestinationSize = item.SourceSize;
        await ctx.SaveChangesAsync();
        await Assert.That((await svc.RetryCandidateAsync(id, Admin)).Code).IsEqualTo(200);
        var final = await CandidateAsync(ctx, id);
        await Assert.That(final.State).IsEqualTo(MediaRssCandidateStates.Downloaded);
        await Assert.That(final.DownloadedAt).IsNotNull();
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Durable_Parent_Terminal_State_Race_Is_Bounded(bool timeout)
    {
        using var db = new TestDb();
        using var ctx = db.NewContext();
        var fed = new TestFeed();
        var svc = fed.NewService(ctx);
        var libraryId = await SeedLibraryAsync(ctx, "/lib");
        var created = await svc.CreateAsync(SubRequest(autoDownload: true, tool: "aria2",
            staging: "/lib/staging", libraryId: libraryId), Admin);
        fed.Fetcher.Feed = new RssFetchResult("Demo", [It("Show.Name.S01E02.1080p", "g", Enc("Show.Name.S01E02.1080p"))]);
        var check = await svc.CheckAsync(created.Data!.Id, apply: true, Admin);
        var id = check.Data!.Entries.Single().CandidateId!.Value;
        await SeedTransferAsync(ctx);
        var child = await ctx.BackgroundTasks.SingleAsync();
        var grant = TaskRecoveryJson.Deserialize<OfflineTransferPayload>(child.Payload)!.MediaTarget!;
        var parent = new BackgroundTask { Id = "task-1", Type = TaskType.Aria2Down,
            OwnerId = User.SystemUserId, State = TaskState.Running,
            Payload = TaskRecoveryJson.Serialize(new OfflineDownloadPayload {
                OwnerId = User.SystemUserId, DestPath = grant.TargetPath, MediaTarget = grant }) };
        ctx.BackgroundTasks.Add(parent);
        await ctx.SaveChangesAsync();
        fed.Tasks.Set("task-1", TaskState.Succeeded);
        await svc.ReconcileAsync();
        await Assert.That((await CandidateAsync(ctx, id)).State).IsEqualTo(MediaRssCandidateStates.Downloading);
        if (timeout)
        {
            fed.Time.Advance(TimeSpan.FromMinutes(5));
            await svc.ReconcileAsync();
            await Assert.That((await CandidateAsync(ctx, id)).Reason).IsEqualTo(MediaRssReasons.TransferEvidenceMissing);
        }
        parent.State = TaskState.Succeeded;
        parent.EndTime = fed.Time.UtcNow;
        await ctx.SaveChangesAsync();
        if (timeout) await Assert.That((await svc.RetryCandidateAsync(id, Admin)).Code).IsEqualTo(200);
        else await svc.ReconcileAsync();
        await Assert.That((await CandidateAsync(ctx, id)).State).IsEqualTo(MediaRssCandidateStates.Downloaded);
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Missing_Transfer_Receipt_Requires_Original_Recheck_Not_New_Download()
    {
        using var db = new TestDb();
        using var ctx = db.NewContext();
        var fed = new TestFeed();
        var svc = fed.NewService(ctx);
        var libraryId = await SeedLibraryAsync(ctx, "/lib");
        var created = await svc.CreateAsync(SubRequest(autoDownload: true, tool: "aria2",
            staging: "/lib/staging", libraryId: libraryId), Admin);
        fed.Fetcher.Feed = new RssFetchResult("Demo", [It("Show.Name.S01E02.1080p", "g", Enc("Show.Name.S01E02.1080p"))]);
        var check = await svc.CheckAsync(created.Data!.Id, apply: true, Admin);
        var id = check.Data!.Entries.Single().CandidateId!.Value;
        await SeedTransferAsync(ctx);
        var checkpoint = await ctx.TaskItems.SingleAsync();
        checkpoint.DestinationSize = 1;
        await ctx.SaveChangesAsync();
        fed.Tasks.Set("task-1", TaskState.Succeeded);
        await svc.ReconcileAsync();
        await Assert.That((await CandidateAsync(ctx, id)).Reason).IsEqualTo(MediaRssReasons.TransferEvidenceMissing);
        await Assert.That((await svc.RetryCandidateAsync(id, Admin)).Code).IsEqualTo(409);
        await Assert.That(fed.Scans.Started.Count).IsEqualTo(0);
        checkpoint.DestinationSize = checkpoint.SourceSize;
        await ctx.SaveChangesAsync();
        await Assert.That((await svc.RetryCandidateAsync(id, Admin)).Code).IsEqualTo(200);
        await Assert.That((await CandidateAsync(ctx, id)).State).IsEqualTo(MediaRssCandidateStates.Downloaded);
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(1);
    }

    // ------------------------------------------------------------------
    // 12. 配置校验与权限
    // ------------------------------------------------------------------

    [Test]
    public async Task Validation_And_Permissions_Enforced()
    {
        using var db = new TestDb();
        using var ctx = db.NewContext();
        var fed = new TestFeed();
        var svc = fed.NewService(ctx);
        var libraryId = await SeedLibraryAsync(ctx, "/lib");

        // 游客（未登录）一律 403。
        await Assert.That((await svc.ListAsync(Guest)).Code).IsEqualTo(RespCodes.Forbidden);
        await Assert.That((await svc.GetAsync(1, Guest)).Code).IsEqualTo(RespCodes.Forbidden);
        await Assert.That((await svc.PreviewAsync(new RssPreviewRequest { Url = "https://feed.example/rss" }, Guest)).Code)
            .IsEqualTo(RespCodes.Forbidden);
        await Assert.That((await svc.CreateAsync(SubRequest(), Guest)).Code).IsEqualTo(RespCodes.Forbidden);
        await Assert.That((await svc.UpdateAsync(1, SubRequest(), Guest)).Code).IsEqualTo(RespCodes.Forbidden);
        await Assert.That((await svc.DeleteAsync(1, Guest)).Code).IsEqualTo(RespCodes.Forbidden);
        await Assert.That((await svc.CheckAsync(1, false, Guest)).Code).IsEqualTo(RespCodes.Forbidden);
        await Assert.That((await svc.ListCandidatesAsync(1, 1, 10, null, Guest)).Code).IsEqualTo(RespCodes.Forbidden);
        await Assert.That((await svc.ConfirmCandidateAsync(1, Guest)).Code).IsEqualTo(RespCodes.Forbidden);
        await Assert.That((await svc.DownloadCandidateAsync(1, Guest)).Code).IsEqualTo(RespCodes.Forbidden);
        await Assert.That((await svc.RetryCandidateAsync(1, Guest)).Code).IsEqualTo(RespCodes.Forbidden);

        // 不存在的资源 404。
        await Assert.That((await svc.GetAsync(999, Admin)).Code).IsEqualTo(RespCodes.NotFound);
        await Assert.That((await svc.UpdateAsync(999, SubRequest(), Admin)).Code).IsEqualTo(RespCodes.NotFound);
        await Assert.That((await svc.DeleteAsync(999, Admin)).Code).IsEqualTo(RespCodes.NotFound);
        await Assert.That((await svc.CheckAsync(999, true, Admin)).Code).IsEqualTo(RespCodes.NotFound);
        await Assert.That((await svc.ListCandidatesAsync(999, 1, 10, null, Admin)).Code).IsEqualTo(RespCodes.NotFound);
        await Assert.That((await svc.ConfirmCandidateAsync(999, Admin)).Code).IsEqualTo(RespCodes.NotFound);
        await Assert.That((await svc.DownloadCandidateAsync(999, Admin)).Code).IsEqualTo(RespCodes.NotFound);
        await Assert.That((await svc.RetryCandidateAsync(999, Admin)).Code).IsEqualTo(RespCodes.NotFound);

        // 地址校验：只允许 http/https 且非内网 / 本机。
        await Assert.That((await svc.PreviewAsync(new RssPreviewRequest { Url = "ftp://example.org/rss" }, Admin)).Code)
            .IsEqualTo(RespCodes.BadRequest);
        await Assert.That((await svc.PreviewAsync(new RssPreviewRequest { Url = "http://127.0.0.1/rss" }, Admin)).Code)
            .IsEqualTo(RespCodes.BadRequest);
        await Assert.That((await svc.CreateAsync(SubRequest(url: "file:///etc/passwd"), Admin)).Code)
            .IsEqualTo(RespCodes.BadRequest);

        // 间隔范围、未知下载工具、相对暂存目录、未知库、自动下载缺配置。
        await Assert.That((await svc.CreateAsync(SubRequest(interval: 2), Admin)).Code).IsEqualTo(RespCodes.BadRequest);
        await Assert.That((await svc.CreateAsync(SubRequest(tool: "nope"), Admin)).Code).IsEqualTo(RespCodes.BadRequest);
        await Assert.That((await svc.CreateAsync(SubRequest(staging: "relative/path"), Admin)).Code)
            .IsEqualTo(RespCodes.BadRequest);
        await Assert.That((await svc.CreateAsync(SubRequest(libraryId: 999), Admin)).Code)
            .IsEqualTo(RespCodes.BadRequest);
        await Assert.That((await svc.CreateAsync(SubRequest(autoDownload: true), Admin)).Code)
            .IsEqualTo(RespCodes.BadRequest);
        await Assert.That((await svc.CreateAsync(SubRequest(autoDownload: true, tool: "aria2"), Admin)).Code)
            .IsEqualTo(RespCodes.BadRequest);
        // 自动整理必须指定目标库，且暂存目录必须在库路径内；只指定库时暂存目录同样受约束。
        await Assert.That((await svc.CreateAsync(SubRequest(
                autoDownload: true, tool: "aria2", staging: "/lib/staging", autoOrganize: true, libraryId: null), Admin)).Code)
            .IsEqualTo(RespCodes.BadRequest);
        await Assert.That((await svc.CreateAsync(SubRequest(
                autoDownload: true, tool: "aria2", staging: "/other", autoOrganize: true, libraryId: libraryId), Admin)).Code)
            .IsEqualTo(RespCodes.BadRequest);
        await Assert.That((await svc.CreateAsync(SubRequest(
                autoDownload: true, tool: "aria2", staging: "/other", libraryId: libraryId), Admin)).Code)
            .IsEqualTo(RespCodes.BadRequest);

        // 合法配置：工具键归一化；重复地址拒绝。
        var ok = await svc.CreateAsync(SubRequest(
            url: "https://feed.example/rss", tool: "qBittorrent", staging: "/staging",
            autoDownload: true), Admin);
        await Assert.That(ok.Code).IsEqualTo(RespCodes.Ok);
        await Assert.That(ok.Data!.DownloadTool).IsEqualTo("qbit");
        await Assert.That(ok.Data.AutoDownload).IsTrue();
        var dup = await svc.CreateAsync(SubRequest(
            url: "https://feed.example/rss", tool: "aria2", staging: "/staging"), Admin);
        await Assert.That(dup.Code).IsEqualTo(RespCodes.BadRequest);

        // 更新为暂停：启用标记落库；删除订阅同时移除候选。
        var updated = await svc.UpdateAsync(ok.Data.Id, SubRequest(
            url: "https://feed.example/rss", enabled: false, tool: "qBittorrent",
            staging: "/staging", autoDownload: true), Admin);
        await Assert.That(updated.Code).IsEqualTo(RespCodes.Ok);
        await Assert.That(updated.Data!.Enabled).IsFalse();
        fed.Fetcher.Feed = new RssFetchResult("Paused", [It("Show.S01E03", "paused", Enc("Show.S01E03"))]);
        await svc.CheckAsync(ok.Data.Id, apply: true, Admin);
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(0);
        await Assert.That((await svc.DeleteAsync(ok.Data.Id, Admin)).Code).IsEqualTo(RespCodes.Ok);
        await Assert.That(await ctx.MediaRssSubscriptions.CountAsync()).IsEqualTo(0);
    }

    // ------------------------------------------------------------------
    // 装置
    // ------------------------------------------------------------------

    private static RssSubscriptionRequest SubRequest(
        string url = "https://feed.example/rss",
        string? name = null,
        bool enabled = true,
        int interval = 60,
        string? include = null,
        string? exclude = null,
        bool autoDownload = false,
        string? tool = null,
        string? staging = null,
        bool autoOrganize = false,
        long? libraryId = null,
        string? preset = null,
        string? pattern = null)
        => new()
        {
            Name = name,
            Url = url,
            Enabled = enabled,
            CheckIntervalMinutes = interval,
            IncludeKeywords = include,
            ExcludeKeywords = exclude,
            AutoDownload = autoDownload,
            DownloadTool = tool,
            StagingDirectory = staging,
            AutoOrganize = autoOrganize,
            LibraryId = libraryId,
            Preset = preset,
            Pattern = pattern,
        };

    private static RssFeedItem It(
        string title,
        string? guid,
        string? enclosure = null,
        string? link = null,
        DateTimeOffset? published = null,
        long? length = null)
        => new(guid, link, title, enclosure, published, length);

    private static string Enc(string title) => $"https://cdn.example/{title}.mkv";

    private static RssPreviewEntry PreviewEntry(RssPreviewResult result, string guid)
        => result.Entries.Single(e => e.Guid == guid);

    private static RssPreviewEntry CheckEntry(RssCheckResult result, string guid)
        => result.Entries.Single(e => e.Guid == guid);

    private static async Task<MediaRssCandidate> CandidateAsync(OpenListDbContext ctx, long id)
        => await ctx.MediaRssCandidates.AsNoTracking().SingleAsync(c => c.Id == id);

    private static async Task<long> SeedLibraryAsync(OpenListDbContext ctx, string path, string name = "Lib")
    {
        var now = DateTimeOffset.UtcNow;
        var library = new MediaLibrary
        {
            Name = name,
            Path = path,
            Type = MediaLibraryType.Mixed,
            CreatedAt = now,
            UpdatedAt = now,
        };
        ctx.MediaLibraries.Add(library);
        await ctx.SaveChangesAsync();
        return library.Id;
    }

    private static async Task<long> SeedItemAsync(
        OpenListDbContext ctx, long libraryId, string title, params string[] filePaths)
    {
        var now = DateTimeOffset.UtcNow;
        var first = filePaths.FirstOrDefault() ?? $"/lib/{title}/video.mkv";
        var slash = first.LastIndexOf('/');
        var item = new MediaItem
        {
            LibraryId = libraryId,
            Type = MediaLibraryType.Mixed,
            Title = title,
            DirectoryPath = slash > 0 ? first[..slash] : $"/lib/{title}",
            CreatedAt = now,
            UpdatedAt = now,
        };
        ctx.MediaItems.Add(item);
        await ctx.SaveChangesAsync();
        foreach (var path in filePaths)
        {
            ctx.MediaFiles.Add(new MediaFile
            {
                ItemId = item.Id,
                Path = path,
                Size = 1000,
                CreatedAt = now,
            });
        }
        if (filePaths.Length > 0) await ctx.SaveChangesAsync();
        return item.Id;
    }

    /// <summary>替身整理批次/分组/明细：核验扫描按明细里的 video 文件找到入库条目。</summary>
    [Test]
    public async Task Changed_Source_Discards_Previous_Fetch()
    {
        using var db = new TestDb();
        using var ctx = db.NewContext();
        var fed = new TestFeed();
        var svc = fed.NewService(ctx);
        var created = await svc.CreateAsync(SubRequest(autoDownload: true, tool: "aria2", staging: "/staging"), Admin);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fed.Fetcher.Gate = gate.Task;
        fed.Fetcher.Feed = new RssFetchResult("Old", [It("Show.S01E02.1080p", "g", Enc("Show.S01E02.1080p"))]);
        var pending = svc.CheckAsync(created.Data!.Id, true, Admin);
        using var edit = db.NewContext();
        (await edit.MediaRssSubscriptions.SingleAsync()).Url = "https://new.example/rss";
        await edit.SaveChangesAsync();
        gate.SetResult();
        await Assert.That((await pending).Code).IsEqualTo(RespCodes.Conflict);
        await Assert.That(await ctx.MediaRssCandidates.CountAsync()).IsEqualTo(0);
        await Assert.That(fed.Offline.Requests.Count).IsEqualTo(0);
    }

    private static async Task SeedTransferAsync(OpenListDbContext ctx, TaskState state = TaskState.Succeeded,
        TaskType type = TaskType.Aria2Transfer, string? extraVideo = null)
    {
        var candidate = await ctx.MediaRssCandidates.AsNoTracking().SingleAsync(c => c.DownloadTaskId == "task-1");
        var lib = candidate.LibraryId ?? 0;
        var root = lib == 0 ? null : await ctx.MediaLibraries.AsNoTracking().SingleAsync(l => l.Id == lib);
        var videos = new List<TransferFileEntry> { new() { Relative = "Show.Name.S01E02.1080p.WEB-DL.mkv", Size = 1000 } };
        if (extraVideo != null) videos.Add(new() { Relative = extraVideo, Size = 1000 });
        ctx.BackgroundTasks.Add(new BackgroundTask { Id = "transfer-1", DedupeKey = "transfer:task-1",
            Type = type, State = state, OwnerId = User.SystemUserId, EndTime = candidate.CreatedAt.AddSeconds(-1),
            Payload = TaskRecoveryJson.Serialize(new OfflineTransferPayload {
                OwnerId = User.SystemUserId, DestPath = candidate.StageDirectory!,
                MediaTarget = new OfflineMediaTarget(lib, root?.Path ?? "", candidate.StageDirectory!, "synthetic-mount", root?.RootIdentity, root?.RootVersion ?? 0, root == null ? null : new string('A', 64)),
                Files = videos }) });
        foreach (var v in videos)
            ctx.TaskItems.Add(new TaskItem { TaskId = "transfer-1", RelativePath = v.Relative, Stage = "Completed",
                SourceSize = v.Size, DestinationSize = v.Size });
        await ctx.SaveChangesAsync();
    }

    private static async Task PersistScanAsync(OpenListDbContext ctx, TestFeed fed, long libraryId)
    {
        fed.Time.Advance(TimeSpan.FromSeconds(2));
        var run = Guid.NewGuid().ToString("N");
        var root = await ctx.MediaLibraries.AsNoTracking().SingleAsync(l => l.Id == libraryId);
        ctx.MediaScanLogs.Add(new MediaScanLog { LibraryId = libraryId, RunId = run, Scope = "full",
            RootIdentity = root.RootIdentity, RootVersion = root.RootVersion,
            RootCoverageJson = MediaRootCoverageProof.Encode([new($"primary:{libraryId}", root.Path, root.RootIdentity,
                root.RootVersion, new string('A', 64), new string('B', 64))]),
            Coverage = "complete", StartedAt = fed.Time.UtcNow.AddSeconds(-1), FinishedAt = fed.Time.UtcNow });
        var files = await ctx.MediaFiles.Where(f => ctx.MediaItems.Any(i => i.Id == f.ItemId && i.LibraryId == libraryId)).ToListAsync();
        foreach (var f in files) { f.Availability = MediaAvailability.Available; f.LastVerifiedRunId = run; }
        await ctx.SaveChangesAsync();
        fed.Scans.State = "completed";
    }

    private static async Task SeedOrganizeVideoItemAsync(
        OpenListDbContext ctx, long libraryId, long batchId, long groupId, long fileId)
    {
        if (!await ctx.Set<MediaOrganizeBatch>().AnyAsync(b => b.Id == batchId))
        {
            ctx.Set<MediaOrganizeBatch>().Add(new MediaOrganizeBatch
            {
                Id = batchId,
                LibraryId = libraryId,
                Preset = "movie",
                Pattern = "{{title}}/{{title}}",
                State = "completed",
                UpdatedAt = new DateTimeOffset(2026, 3, 1, 8, 0, 0, TimeSpan.Zero),
            });
        }
        if (!await ctx.Set<MediaOrganizeGroup>().AnyAsync(g => g.Id == groupId))
        {
            ctx.Set<MediaOrganizeGroup>().Add(new MediaOrganizeGroup
            {
                Id = groupId,
                BatchId = batchId,
                Ordinal = 0,
                Label = "Show Name",
                State = "completed",
            });
        }
        ctx.Set<MediaOrganizeItem>().Add(new MediaOrganizeItem
        {
            BatchId = batchId,
            GroupId = groupId,
            FileId = fileId,
            Role = "video",
            Source = "/lib/staging/rss-1/Show.Name.S01E02.1080p.WEB-DL.mkv",
            Target = "/lib/Show Name/Show.Name.S01E02.1080p.WEB-DL.mkv",
            Size = 1000,
            State = "completed",
        });
        await ctx.SaveChangesAsync();
    }

    /// <summary>每个用例一个独立的临时 SQLite 文件库，便于模拟重启（新 DbContext）与并发请求。</summary>
    private sealed class TestDb : IDisposable
    {
        private readonly string _path = Path.Combine(
            Path.GetTempPath(), $"openlist-rss-test-{Guid.NewGuid():N}.db");

        public TestDb()
        {
            using var ctx = NewContext();
            ctx.Database.EnsureCreated();
        }

        public OpenListDbContext NewContext()
        {
            var options = new DbContextOptionsBuilder<OpenListDbContext>()
                .UseSqlite($"Data Source={_path};Pooling=False")
                .Options;
            return new OpenListDbContext(options, new DatabaseConfig());
        }

        public void Dispose()
        {
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            {
                try
                {
                    if (File.Exists(_path + suffix)) File.Delete(_path + suffix);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    /// <summary>一套替身依赖（源、下载器、任务中心、整理、扫描、文件系统、时钟）。</summary>
    private sealed class TestFeed
    {
        public FakeRssFetcher Fetcher { get; } = new();
        public FakeOfflineDownload Offline { get; } = new();
        public FakeTaskService Tasks { get; } = new();
        public FakeOrganizeService Organize { get; } = new();
        public FakeScanService Scans { get; } = new();
        public FakeFileSystem Fs { get; } = new();
        public FakeTime Time { get; } = new();

        public MediaRssService NewService(OpenListDbContext ctx)
            => new(ctx, Fetcher, Offline, Tasks, Organize, Scans, Fs, Time);
    }

    private sealed class FakeTime : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 3, 1, 8, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => UtcNow;

        public void Advance(TimeSpan delta) => UtcNow += delta;
    }

    private sealed class FakeRssFetcher : IRssFeedFetcher
    {
        public RssFetchResult Feed { get; set; } = new("Demo Feed", []);
        public Exception? Throw { get; set; }
        public Task? Gate { get; set; }
        public int Calls;

        public async Task<RssFetchResult> FetchAsync(string url, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            if (Gate is not null) await Gate.WaitAsync(ct);
            if (Throw is not null) throw Throw;
            return Feed;
        }
    }

    private sealed class FakeOfflineDownload : IOfflineDownloadService
    {
        private int _seq;

        public List<OfflineDownloadReq> Requests { get; } = [];
        public bool ThrowOnSubmit { get; set; }

        public Task<Resp<OfflineDownloadResp>> AddAsync(
            OfflineDownloadReq req, User user, CancellationToken ct = default)
        {
            lock (Requests) Requests.Add(req);
            if (ThrowOnSubmit) throw new InvalidOperationException("response lost after task creation");
            var id = $"task-{Interlocked.Increment(ref _seq)}";
            return Task.FromResult(Resp<OfflineDownloadResp>.Ok(
                new OfflineDownloadResp { Tasks = [id] }));
        }
    }

    private sealed class FakeTaskService : ITaskService
    {
        private readonly Dictionary<string, TaskInfo> _tasks = [];

        public List<TaskInfo> UndoneList { get; } = [];
        public List<TaskInfo> DoneList { get; } = [];

        public void Set(string tid, TaskState state, string? error = null, TaskType type = TaskType.Aria2Down)
            => _tasks[tid] = new TaskInfo
            {
                Id = tid,
                Type = type,
                Name = tid,
                State = state,
                Progress = state == TaskState.Succeeded ? 100 : 0,
                Total = 100,
                Error = error,
            };

        public void AddUndone(TaskInfo info) => UndoneList.Add(info);

        public void AddDone(TaskInfo info) => DoneList.Add(info);

        public Task<Resp<TaskInfo>> InfoAsync(TaskType type, string tid, CancellationToken ct = default)
            => Task.FromResult(_tasks.TryGetValue(tid, out var info) && info.Type == type
                ? Resp<TaskInfo>.Ok(info)
                : Resp<TaskInfo>.Fail("task not found", RespCodes.NotFound));

        public Task<Resp<List<TaskInfo>>> DoneAsync(TaskType type, CancellationToken ct = default)
            => Task.FromResult(Resp<List<TaskInfo>>.Ok(DoneList.Where(t => t.Type == type).ToList()));

        public Task<Resp<List<TaskInfo>>> UndoneAsync(TaskType type, CancellationToken ct = default)
            => Task.FromResult(Resp<List<TaskInfo>>.Ok(UndoneList.Where(t => t.Type == type).ToList()));

        public Task<Resp> DeleteAsync(TaskType type, string tid, CancellationToken ct = default)
            => Task.FromResult(Resp.Ok());

        public Task<Resp> CancelAsync(TaskType type, string tid, CancellationToken ct = default)
        {
            if (_tasks.TryGetValue(tid, out var info)) info.State = TaskState.Canceled;
            return Task.FromResult(Resp.Ok());
        }

        public Task<Resp> ClearAsync(TaskType type, CancellationToken ct = default) => Task.FromResult(Resp.Ok());
        public Task<Resp> ClearSucceededAsync(TaskType type, CancellationToken ct = default) => Task.FromResult(Resp.Ok());
        public List<string> Retries { get; } = [];
        public Task<Resp> RetryAsync(TaskType type, string tid, CancellationToken ct = default)
        {
            Retries.Add(tid);
            return Task.FromResult(Resp.Ok());
        }
        public Task<Resp> RetryFailedAsync(TaskType type, CancellationToken ct = default) => Task.FromResult(Resp.Ok());

        public Task<Resp<Dictionary<string, string>>> CancelSomeAsync(
            TaskType type, IReadOnlyList<string> tids, CancellationToken ct = default)
            => Task.FromResult(Resp<Dictionary<string, string>>.Ok([]));

        public Task<Resp<Dictionary<string, string>>> DeleteSomeAsync(
            TaskType type, IReadOnlyList<string> tids, CancellationToken ct = default)
            => Task.FromResult(Resp<Dictionary<string, string>>.Ok([]));

        public Task<Resp<Dictionary<string, string>>> RetrySomeAsync(
            TaskType type, IReadOnlyList<string> tids, CancellationToken ct = default)
            => Task.FromResult(Resp<Dictionary<string, string>>.Ok([]));

        public long? OwnerOf(string tid) => 1;

        public Task<string> CreateAsync(
            TaskType type, Func<IProgress<TaskProgress>, CancellationToken, Task> work,
            CancellationToken ct = default, long ownerId = 0)
            => Task.FromResult(Guid.NewGuid().ToString("N"));

        public Task<string> CreateAsync(
            TaskType type, TaskCreateOptions options,
            Func<ITaskContext, CancellationToken, Task> work, CancellationToken ct = default)
            => Task.FromResult(Guid.NewGuid().ToString("N"));

        public Task<Resp<TaskInfo>> ConfirmAsync(
            TaskType type, string tid, TaskConfirmDecision decision, CancellationToken ct = default)
            => Task.FromResult(_tasks.TryGetValue(tid, out var info)
                ? Resp<TaskInfo>.Ok(info)
                : Resp<TaskInfo>.Fail("task not found", RespCodes.NotFound));

        public Task<Resp<TaskInfo>> RecheckAsync(TaskType type, string tid, CancellationToken ct = default)
            => Task.FromResult(_tasks.TryGetValue(tid, out var info)
                ? Resp<TaskInfo>.Ok(info)
                : Resp<TaskInfo>.Fail("task not found", RespCodes.NotFound));

        public Task<Resp<List<TaskInfo>>> PendingAsync(CancellationToken ct = default)
            => Task.FromResult(Resp<List<TaskInfo>>.Ok([]));

        public Task RestoreAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeOrganizeService : IMediaOrganizeService
    {
        private readonly Dictionary<long, OrganizeBatchView> _batches = [];

        public Func<long, OrganizePlanRequest, OrganizeBatchView>? Planner { get; set; }
        public List<OrganizePlanRequest> Plans { get; } = [];
        public int ConfirmCalls { get; private set; }
        public string ConfirmState { get; set; } = "completed";

        public Task<Resp<OrganizeBatchView>> PlanAsync(
            long libraryId, OrganizePlanRequest request, User user, CancellationToken ct = default)
        {
            Plans.Add(request);
            if (Planner is null) throw new InvalidOperationException("organize planner is not configured");
            var batch = Planner(libraryId, request);
            _batches[batch.Id] = batch;
            return Task.FromResult(Resp<OrganizeBatchView>.Ok(batch));
        }

        public Task<Resp<OrganizeBatchView>> GetAsync(long batchId, User user, CancellationToken ct = default)
            => Task.FromResult(_batches.TryGetValue(batchId, out var batch)
                ? Resp<OrganizeBatchView>.Ok(batch)
                : Resp<OrganizeBatchView>.Fail("batch not found", RespCodes.NotFound));

        public Task<Resp<OrganizeBatchView>> ConfirmAsync(
            long batchId, OrganizeConfirmRequest request, User user, CancellationToken ct = default)
        {
            ConfirmCalls++;
            if (!_batches.TryGetValue(batchId, out var batch))
                return Task.FromResult(Resp<OrganizeBatchView>.Fail("batch not found", RespCodes.NotFound));
            batch.State = ConfirmState;
            foreach (var group in batch.Groups.Where(g => request.GroupIds.Contains(g.Id)))
                group.State = ConfirmState == "completed" ? "completed" : group.State;
            return Task.FromResult(Resp<OrganizeBatchView>.Ok(batch));
        }

        public Task<Resp<List<OrganizeBatchSummary>>> ListAsync(
            long libraryId, User user, CancellationToken ct = default)
            => Task.FromResult(Resp<List<OrganizeBatchSummary>>.Ok([]));

        public Task<Resp<OrganizeBatchView>> CancelAsync(
            long batchId, OrganizeRevisionRequest request, User user, CancellationToken ct = default)
            => Task.FromResult(Resp<OrganizeBatchView>.Fail("not supported", RespCodes.NotImplemented));

        public Task<Resp<OrganizeBatchView>> UndoAsync(
            long batchId, OrganizeRevisionRequest request, User user, CancellationToken ct = default)
            => Task.FromResult(Resp<OrganizeBatchView>.Fail("not supported", RespCodes.NotImplemented));

        public Task RecoverAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeScanService : IMediaScanService
    {
        public string State { get; set; } = "idle";
        public List<long> Started { get; } = [];

        public Task<Resp> StartAsync(long libraryId, User user, CancellationToken ct = default)
        {
            Started.Add(libraryId);
            State = "running";
            return Task.FromResult(Resp.Ok());
        }

        public Task<Resp> StopAsync(long libraryId, User user, CancellationToken ct = default)
            => Task.FromResult(Resp.Ok());

        public Task<Resp<MediaScanProgress>> GetProgressAsync(long libraryId, CancellationToken ct = default)
            => Task.FromResult(Resp<MediaScanProgress>.Ok(new MediaScanProgress { State = State }));

        public Task<Resp<List<MediaScanLog>>> ListLogsAsync(
            long libraryId, int limit, User user, CancellationToken ct = default)
            => Task.FromResult(Resp<List<MediaScanLog>>.Ok([]));

        public Task<Resp<List<MediaScanTask>>> ListTasksAsync(User user, CancellationToken ct = default)
            => Task.FromResult(Resp<List<MediaScanTask>>.Ok([]));
    }

    private sealed class FakeFileSystem : IFileSystemService
    {
        private readonly Dictionary<string, List<Obj>> _dirs = new(StringComparer.OrdinalIgnoreCase);

        public List<string> CreatedDirs { get; } = [];

        public void AddFile(string dir, string name, long size = 1000, DateTimeOffset? modified = null)
        {
            var parent = Norm(dir);
            if (!_dirs.TryGetValue(parent, out var list)) _dirs[parent] = list = [];
            var stamp = modified ?? new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
            list.Add(new Obj
            {
                Name = name,
                Size = size,
                IsDir = false,
                Modified = stamp,
                Created = stamp,
            });
        }

        public Task<Resp> MkdirAsync(string path, User user, CancellationToken ct = default)
        {
            CreatedDirs.Add(path);
            var normalized = Norm(path);
            if (!_dirs.ContainsKey(normalized)) _dirs[normalized] = [];
            return Task.FromResult(Resp.Ok());
        }

        public Task<Resp<FsListResp>> ListAsync(FsListReq req, User user, CancellationToken ct = default)
        {
            var path = Norm(req.Path);
            if (!_dirs.TryGetValue(path, out var entries))
                return Task.FromResult(Resp<FsListResp>.Fail("directory not found", RespCodes.NotFound));
            return Task.FromResult(Resp<FsListResp>.Ok(new FsListResp
            {
                Content = entries.ToList(),
                Total = entries.Count,
            }));
        }

        public Task<Resp<FsGetResp>> GetAsync(FsGetReq req, User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp> RenameAsync(string oldPath, string newPath, User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp> BatchRenameAsync(IReadOnlyList<BatchRenameItem> items, User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp> RegexRenameAsync(string srcDir, string srcReg, string newReg, User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp> MoveAsync(IReadOnlyList<string> srcPaths, string destDir, User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp> RecursiveMoveAsync(string srcPath, string destDir, User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp> CopyAsync(IReadOnlyList<string> srcPaths, string destDir, User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp<FsManageResp>> MoveBatchAsync(MoveCopyReq req, User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp<FsManageResp>> CopyBatchAsync(MoveCopyReq req, User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp> RemoveAsync(IReadOnlyList<string> paths, User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp> CopyToAsync(string srcPath, string destPath, User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp> RemoveEmptyDirectoryAsync(string path, User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp> PutStreamAsync(string path, Stream stream, User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp> PutFormAsync(string path, Stream stream, string fileName, User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp<byte[]>> ReadFileAsync(string path, long maxBytes, User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp<DirectUploadInfo>> GetDirectUploadInfoAsync(string path, long size, User user, CancellationToken ct = default, string? sha256 = null) => throw new NotSupportedException();
        public Task<Resp<LinkResp>> LinkAsync(string path, User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp> AddOfflineDownloadAsync(OfflineDownloadReq req, User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp<ArchiveMetaResp>> ArchiveMetaAsync(string path, User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp<ArchiveListResp>> ArchiveListAsync(string path, string? password, User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp<Stream>> OpenArchiveEntryAsync(string archivePath, string entryPath, string? password, User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp> ArchiveDecompressAsync(string archivePath, string destPath, string? password, User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp<DirsResp>> DirsAsync(string path, User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp> OtherAsync(string path, string action, User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp<SearchResp>> SearchAsync(SearchReq req, User user, CancellationToken ct = default) => throw new NotSupportedException();

        private static string Norm(string? path)
        {
            var p = (path ?? string.Empty).Trim().Replace('\\', '/');
            if (p.Length == 0) return "/";
            if (!p.StartsWith('/')) p = "/" + p;
            if (p.Length > 1) p = p.TrimEnd('/');
            return p.Length == 0 ? "/" : p;
        }
    }
}
