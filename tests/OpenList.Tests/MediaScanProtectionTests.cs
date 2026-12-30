using Microsoft.Data.Sqlite;
using OpenList.Vfs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Configuration;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Services;

namespace OpenList.Tests;

/// <summary>
/// 扫描完整性（A1 / T01–T02）：目录读取失败、缺页、重复页、总数漂移、空盘保护，
/// 以及扫描收尾不再自动移除旧记录。故障通过可编排响应的 <see cref="IFileSystemService"/> 替身注入。
/// </summary>
public class MediaScanProtectionTests
{
    private static readonly User Admin = new() { Id = 1, Username = "admin" };
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 8, 0, 0, TimeSpan.Zero);

    // ------------------------------------------------------------------
    // WalkAsync 完整性校验
    // ------------------------------------------------------------------

    [Test]
    public async Task Walk_Completes_With_Coverage_And_Records_Excluded_Videos()
    {
        var fs = new ScriptedFs();
        fs.On("/media", r => Page(1,
            [Dir("Movies")]));
        fs.On("/media/Movies", r => Page(3,
            [Video("a.mkv"), Video("b.mkv"), Video("skip-sample.mkv")]));

        var sink = new List<MediaFileCandidate>();
        var progress = new MediaScanProgress();
        var filter = MediaLibraryFilter.Create(null, "sample", "/media");

        var coverage = await new MediaLibraryScanner(fs).WalkAsync(
            "/media", sink, progress, CancellationToken.None, filter: filter);

        await Assert.That(sink.Select(f => f.Path).OrderBy(p => p, StringComparer.Ordinal))
            .IsEquivalentTo(new[] { "/media/Movies/a.mkv", "/media/Movies/b.mkv" });
        await Assert.That(coverage.Directories).IsEqualTo(2);
        await Assert.That(coverage.Entries).IsEqualTo(4);
        await Assert.That(coverage.ExcludedVideos).IsEqualTo(1);
        await Assert.That(coverage.ExcludedPaths).Contains("/media/Movies/skip-sample.mkv");
        await Assert.That(coverage.IsEmpty).IsFalse();
        await Assert.That(progress.Found).IsEqualTo(2);
    }

    [Test]
    [Arguments(0)]
    [Arguments(500)]
    [Arguments(501)]
    [Arguments(10001)]
    public async Task Scan_Directory_One_Read(int count)
    {
        using var memory = new OpenList.Vfs.MemoryFileSystem();
        var mount = new OpenList.Infrastructure.Services.MountService();
        mount.Root.Mount(new OpenList.Vfs.UPath("/media"), memory);
        for (var i = 0; i < count; i++) memory.WriteAllBytes(new OpenList.Vfs.UPath($"/{i}.mkv"), [1]);
        var fs = new OpenList.Infrastructure.Services.FileSystemService(mount);
        var before = GC.GetTotalAllocatedBytes();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var sink = new List<MediaFileCandidate>();
        await new MediaLibraryScanner(fs).WalkAsync("/media", sink, new MediaScanProgress(), default);
        timer.Stop();
        var elapsed = timer.Elapsed.TotalMilliseconds;
        var allocated = GC.GetTotalAllocatedBytes() - before;
        var pages = Math.Max(1, (count + 499) / 500);
        before = GC.GetTotalAllocatedBytes();
        timer.Restart();
        for (var i = 1; i <= pages; i++)
            await fs.ListAsync(new FsListReq { Path = "/media", Page = i, PerPage = 500 }, Admin);
        Console.WriteLine($"scan count={count} elapsed={elapsed:F2}ms allocated={allocated} baseline_pages={pages} baseline_ms={timer.Elapsed.TotalMilliseconds:F2} baseline_allocated={GC.GetTotalAllocatedBytes()-before}");
        await Assert.That(sink.Count).IsEqualTo(count);
    }

    [Test]
    public async Task Walk_Reads_All_Pages_Until_Total_Is_Reached()
    {
        var fs = new ScriptedFs();
        fs.On("/media", r => r.Page switch
        {
            1 => Page(2, [Video("a.mkv")]),
            2 => Page(2, [Video("b.mkv")]),
            _ => Page(2, []),
        });

        var sink = new List<MediaFileCandidate>();
        var coverage = await new MediaLibraryScanner(fs).WalkAsync(
            "/media", sink, new MediaScanProgress(), CancellationToken.None);

        await Assert.That(sink.Count).IsEqualTo(2);
        await Assert.That(coverage.Entries).IsEqualTo(2);
    }

    [Test]
    public async Task Walk_Throws_ReadFailed_On_Root_Error()
    {
        var fs = new ScriptedFs();
        fs.On("/media", _ => Resp<FsListResp>.Fail("path not found", RespCodes.NotFound));

        var ex = await Assert.ThrowsAsync<MediaScanIncompleteException>(() =>
            new MediaLibraryScanner(fs).WalkAsync("/media", [], new MediaScanProgress(), CancellationToken.None));

        await Assert.That(ex!.Code).IsEqualTo(MediaScanFailureCodes.ReadFailed);
        await Assert.That(ex.Path).IsEqualTo("/media");
    }

    [Test]
    public async Task Walk_Throws_ReadFailed_On_Subdirectory_Error()
    {
        var fs = new ScriptedFs();
        fs.On("/media", r => Page(1, [Dir("Movies")]));
        fs.On("/media/Movies", _ => Resp<FsListResp>.Fail("offline", RespCodes.InternalError));

        var ex = await Assert.ThrowsAsync<MediaScanIncompleteException>(() =>
            new MediaLibraryScanner(fs).WalkAsync("/media", [], new MediaScanProgress(), CancellationToken.None));

        // 子目录失败必须向根传播：不能提前 return 后让上层把整个目录树当成已读完。
        await Assert.That(ex!.Code).IsEqualTo(MediaScanFailureCodes.ReadFailed);
        await Assert.That(ex.Path).IsEqualTo("/media/Movies");
    }

    [Test]
    public async Task Walk_Throws_ReadFailed_On_Null_Payload()
    {
        var fs = new ScriptedFs();
        fs.On("/media", _ => Resp<FsListResp>.Ok(null));

        var ex = await Assert.ThrowsAsync<MediaScanIncompleteException>(() =>
            new MediaLibraryScanner(fs).WalkAsync("/media", [], new MediaScanProgress(), CancellationToken.None));

        await Assert.That(ex!.Code).IsEqualTo(MediaScanFailureCodes.ReadFailed);
    }

    [Test]
    public async Task Walk_Throws_MissingPage_When_Pagination_Ends_Early()
    {
        var fs = new ScriptedFs();
        fs.On("/media", r => r.Page == 1
            ? Page(3, [Video("a.mkv"), Video("b.mkv")])
            : Page(3, []));

        var ex = await Assert.ThrowsAsync<MediaScanIncompleteException>(() =>
            new MediaLibraryScanner(fs).WalkAsync("/media", [], new MediaScanProgress(), CancellationToken.None));

        await Assert.That(ex!.Code).IsEqualTo(MediaScanFailureCodes.MissingPage);
    }

    [Test]
    public async Task Walk_Throws_DuplicatePage_When_Entries_Repeat()
    {
        var fs = new ScriptedFs();
        fs.On("/media", r => r.Page == 1
            ? Page(2, [Video("a.mkv")])
            : Page(2, [Video("a.mkv")]));

        var ex = await Assert.ThrowsAsync<MediaScanIncompleteException>(() =>
            new MediaLibraryScanner(fs).WalkAsync("/media", [], new MediaScanProgress(), CancellationToken.None));

        await Assert.That(ex!.Code).IsEqualTo(MediaScanFailureCodes.DuplicatePage);
    }

    [Test]
    public async Task Walk_Throws_CountDrift_When_Total_Changes_Between_Pages()
    {
        var fs = new ScriptedFs();
        fs.On("/media", r => r.Page == 1
            ? Page(2, [Video("a.mkv")])
            : Page(3, [Video("b.mkv")]));

        var ex = await Assert.ThrowsAsync<MediaScanIncompleteException>(() =>
            new MediaLibraryScanner(fs).WalkAsync("/media", [], new MediaScanProgress(), CancellationToken.None));

        await Assert.That(ex!.Code).IsEqualTo(MediaScanFailureCodes.CountDrift);
    }

    [Test]
    public async Task Walk_Throws_CountDrift_When_Payload_Exceeds_Total()
    {
        var fs = new ScriptedFs();
        fs.On("/media", r => Page(1, [Video("a.mkv"), Video("b.mkv")]));

        var ex = await Assert.ThrowsAsync<MediaScanIncompleteException>(() =>
            new MediaLibraryScanner(fs).WalkAsync("/media", [], new MediaScanProgress(), CancellationToken.None));

        await Assert.That(ex!.Code).IsEqualTo(MediaScanFailureCodes.CountDrift);
    }

    [Test]
    public async Task Walk_Complete_Empty_Directory_Returns_Empty_Coverage()
    {
        var fs = new ScriptedFs();
        fs.On("/media", r => Page(0, []));

        var coverage = await new MediaLibraryScanner(fs).WalkAsync(
            "/media", [], new MediaScanProgress(), CancellationToken.None);

        // 目录层面「成功且空」是完整结果；是否能据此清理由扫描服务结合库内已有记录判定。
        await Assert.That(coverage.Directories).IsEqualTo(1);
        await Assert.That(coverage.Entries).IsEqualTo(0);
        await Assert.That(coverage.IsEmpty).IsTrue();
    }

    // ------------------------------------------------------------------
    // 扫描服务：失败/空盘不推进成功时间、不移除旧记录
    // ------------------------------------------------------------------

    [Test]
    public async Task Incomplete_Scan_Keeps_Old_Records_Favorites_And_LastScanAt()
    {
        using var h = new Harness();
        var seeded = await h.SeedLibraryAsync();
        h.Fs.On("/media", r => Page(1, [Dir("Sub")]));
        h.Fs.On("/media/Sub", _ => Resp<FsListResp>.Fail("path not found", RespCodes.NotFound));

        await h.RunScanAsync(seeded.LibraryId);

        var progress = (await h.Service.GetProgressAsync(seeded.LibraryId)).Data!;
        await Assert.That(progress.State).IsEqualTo("failed");
        await Assert.That(progress.Removed).IsEqualTo(0);

        await h.WithDbAsync(async db =>
        {
            await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(1);
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(1);
            await Assert.That((await db.UserMediaStates.SingleAsync()).Favorite).IsTrue();
            var lib = await db.MediaLibraries.SingleAsync();
            await Assert.That(lib.LastScanAt).IsEqualTo(Now);
            var log = await db.MediaScanLogs.OrderByDescending(l => l.Id).FirstAsync();
            await Assert.That(log.Error).Contains(MediaScanFailureCodes.ReadFailed);
            await Assert.That(log.Error).Contains("/media/Sub");
            await Assert.That(log.Removed).IsEqualTo(0);
        });
    }

    [Test]
    public async Task Empty_Root_With_Existing_Records_Is_Unverified_Empty_And_Keeps_Data()
    {
        using var h = new Harness();
        var seeded = await h.SeedLibraryAsync();
        h.Fs.On("/media", r => Page(0, []));

        await h.RunScanAsync(seeded.LibraryId);

        var progress = (await h.Service.GetProgressAsync(seeded.LibraryId)).Data!;
        await Assert.That(progress.State).IsEqualTo("failed");

        await h.WithDbAsync(async db =>
        {
            await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(1);
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(1);
            await Assert.That((await db.MediaLibraries.SingleAsync()).LastScanAt).IsEqualTo(Now);
            var log = await db.MediaScanLogs.OrderByDescending(l => l.Id).FirstAsync();
            await Assert.That(log.Error).Contains(MediaScanFailureCodes.UnverifiedEmpty);
            await Assert.That(log.Error).Contains("/media");
        });
    }

    [Test]
    public async Task Empty_Root_On_Empty_Library_Completes()
    {
        using var h = new Harness();
        var seeded = await h.SeedLibraryAsync(withItem: false);
        h.Fs.On("/media", r => Page(0, []));

        await h.RunScanAsync(seeded.LibraryId);

        var progress = (await h.Service.GetProgressAsync(seeded.LibraryId)).Data!;
        await Assert.That(progress.State).IsEqualTo("completed");
        await h.WithDbAsync(async db =>
        {
            var lib = await db.MediaLibraries.SingleAsync();
            await Assert.That(lib.LastScanAt).IsNotNull();
        });
    }

    [Test]
    public async Task Missing_Episode_Keeps_Progress_And_Only_Other_Episode_Is_Playable()
    {
        using var h = new Harness();
        var seeded = await h.SeedLibraryAsync();
        h.Fs.On("/media", _ => Page(1, [Dir("Old")]));
        h.Fs.On("/media/Old", _ => Page(1, [Video("other.mkv")]));
        await h.RunScanAsync(seeded.LibraryId);
        await h.WithDbAsync(async db =>
        {
            var playable = await new MediaLibraryService(db).ListItemFilesAsync(seeded.ItemId, Admin);
            await Assert.That(playable.Data!.Single().Path).IsEqualTo("/media/Old/other.mkv");
            await Assert.That((await db.UserMediaStates.SingleAsync()).ProgressSeconds).IsEqualTo(120);
            await Assert.That((await db.MediaFiles.SingleAsync(f => f.Id == seeded.FileId)).Availability)
                .IsEqualTo(MediaAvailability.Missing);
        });
    }

    [Test]
    public async Task Complete_Scan_Adds_New_Files_And_Never_Removes_Missing_Records()
    {
        using var h = new Harness();
        var seeded = await h.SeedLibraryAsync();
        h.Fs.On("/media", r => Page(1, [Dir("New")]));
        h.Fs.On("/media/New", r => Page(1, [Video("new.mkv")]));

        await h.RunScanAsync(seeded.LibraryId);

        var progress = (await h.Service.GetProgressAsync(seeded.LibraryId)).Data!;
        await Assert.That(progress.State).IsEqualTo("completed");
        await Assert.That(progress.Added).IsEqualTo(1);
        await Assert.That(progress.Removed).IsEqualTo(0);

        await h.WithDbAsync(async db =>
        {
            // 新文件入库；未在本次遍历中出现的旧条目/文件/收藏原样保留（缺失判定走审查流程）。
            await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(2);
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(2);
            await Assert.That(await db.MediaFiles.AnyAsync(f => f.Path == "/media/Old/old.mkv")).IsTrue();
            await Assert.That(await db.MediaFiles.AnyAsync(f => f.Path == "/media/New/new.mkv")).IsTrue();
            await Assert.That((await db.UserMediaStates.SingleAsync()).Favorite).IsTrue();
            var lib = await db.MediaLibraries.SingleAsync();
            await Assert.That(lib.LastScanAt).IsNotEqualTo(Now);
            var log = await db.MediaScanLogs.OrderByDescending(l => l.Id).FirstAsync();
            await Assert.That(log.Error).IsNull();
            await Assert.That(log.MissingCount).IsEqualTo(1);
            await Assert.That(log.ProtectedCount).IsEqualTo(1);
            var missing = await db.MediaFiles.SingleAsync(f => f.Path == "/media/Old/old.mkv");
            await Assert.That(missing.Availability).IsEqualTo(MediaAvailability.Missing);
            await Assert.That(missing.LastVerifiedRunId).IsEqualTo(log.RunId);
            await Assert.That(missing.RetentionReasons).Contains(MediaRetentionReasons.Favorite);
            await Assert.That(log.Removed).IsEqualTo(0);
        });
    }

    [Test]
    public async Task Rule_Excluded_Existing_File_Is_Kept_And_Not_Rewritten()
    {
        using var h = new Harness();
        var seeded = await h.SeedLibraryAsync();
        await h.WithDbAsync(async db =>
        {
            var lib = await db.MediaLibraries.SingleAsync();
            lib.ExcludeRegexes = "old\\.mkv$";
            await db.SaveChangesAsync();
        });
        h.Fs.On("/media", r => Page(1, [Dir("Old")]));
        h.Fs.On("/media/Old", r => Page(1, [Video("old.mkv")]));

        await h.RunScanAsync(seeded.LibraryId);

        await h.WithDbAsync(async db =>
        {
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(1);
            await Assert.That((await db.MediaFiles.SingleAsync()).Path).IsEqualTo("/media/Old/old.mkv");
            var lib = await db.MediaLibraries.SingleAsync();
            await Assert.That(lib.LastScanAt).IsNotEqualTo(Now);
        });
    }

    [Test]
    public async Task Root_Plan_Rejects_Overlap_And_Directory_Escape()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Task.FromResult(MediaScanRootPlan.Create(
            [new("primary:1", "/media"), new("other", "/media/sub")])));
        await Assert.ThrowsAsync<ArgumentException>(() => Task.FromResult(MediaScanRootPlan.Create(
            [new("same", "/media"), new("same", "/other")])));
        var fs = new ScriptedFs().On("/media", _ => Page(1, [Dir("../outside")]));
        var failure = await Assert.ThrowsAsync<MediaScanIncompleteException>(() =>
            new MediaLibraryScanner(fs).WalkAsync("/media", [], new MediaScanProgress(), default));
        await Assert.That(failure!.Code).IsEqualTo(MediaScanFailureCodes.InvalidEntry);
        await Assert.That(failure.Path).IsEqualTo("/media");
    }

    [Test]
    public async Task Multi_Root_Core_Classifies_Only_Completed_Roots_And_Preserves_Identities()
    {
        using var h = new Harness();
        var seed = await h.SeedLibraryAsync();
        await h.WithDbAsync(async db =>
        {
            await AddFileAsync(db, seed.LibraryId, "/media2/Same", "/media2/Same/same.mkv");
            await AddFileAsync(db, seed.LibraryId, "/media23/Untouched", "/media23/Untouched/old.mkv");
        });
        h.Fs.On("/media", _ => Page(1, Dir("Same")))
            .On("/media/Same", _ => Page(1, Video("same.mkv")))
            .On("/media2", _ => Page(1, Dir("Same")))
            .On("/media2/Same", _ => Page(1, Video("same.mkv")));
        var plan = MediaScanRootPlan.Create([new("primary:1", "/media"), new("explicit:2", "/media2")]);
        var progress = new MediaScanProgress();
        await h.WithDbAsync(async db =>
        {
            var before = await db.MediaFiles.AsNoTracking().SingleAsync(f => f.Path == "/media2/Same/same.mkv");
            var outside = await db.MediaFiles.AsNoTracking().SingleAsync(f => f.Path.StartsWith("/media23/"));
            var batch = await MediaRootScanExecutor.ScanAsync(plan, db, h.Fs, new MediaLibraryScanner(h.Fs),
                seed.LibraryId, MediaLibraryType.Mixed, null, null, progress, TimeProvider.System, default);
            await Assert.That(batch.Changes.Added).IsEqualTo(1);
            await Assert.That(batch.Changes.Removed).IsEqualTo(0);
            await Assert.That(progress.Found).IsEqualTo(2);
            var log = new MediaScanLog { RunId = "multi-complete", LibraryId = seed.LibraryId, Scope = "full", Coverage = "complete" };
            await batch.ClassifyAsync(log, Now, default);
            await db.SaveChangesAsync();
            await Assert.That(log.MissingCount).IsEqualTo(1);
            await Assert.That(log.ProtectedCount).IsEqualTo(1);
            var missing = await db.MediaFiles.FindAsync(seed.FileId);
            await Assert.That(missing!.Availability).IsEqualTo(MediaAvailability.Missing);
            await Assert.That(missing.LastVerifiedRunId).IsEqualTo("multi-complete");
            var second = await db.MediaFiles.SingleAsync(f => f.Path == before.Path);
            await Assert.That(second.Id).IsEqualTo(before.Id);
            await Assert.That(second.ItemId).IsEqualTo(before.ItemId);
            await Assert.That(second.Availability).IsEqualTo(MediaAvailability.Available);
            await Assert.That(second.LastVerifiedRunId).IsEqualTo("multi-complete");
            var third = await db.MediaFiles.FindAsync(outside.Id);
            await Assert.That(third!.Availability).IsEqualTo(MediaAvailability.Available);
            await Assert.That(third.LastVerifiedRunId).IsEqualTo(outside.LastVerifiedRunId);
            await Assert.That(third.Revision).IsEqualTo(outside.Revision);
            await Assert.That(await db.MediaItems.CountAsync(i => i.DirectoryPath.EndsWith("/Same"))).IsEqualTo(2);
            await Assert.That((await db.UserMediaStates.SingleAsync()).Favorite).IsTrue();
        });
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Second_Root_Failure_Or_Unverified_Empty_Never_Classifies_First(bool empty)
    {
        using var h = new Harness();
        var seed = await h.SeedLibraryAsync();
        await h.WithDbAsync(async db => { await AddFileAsync(db, seed.LibraryId, "/second/Old", "/second/Old/old.mkv"); });
        h.Fs.On("/media", _ => Page(1, Video("new.mkv")));
        h.Fs.On("/second", _ => empty ? Page(0) : Resp<FsListResp>.Fail("offline", RespCodes.NotFound));
        var plan = MediaScanRootPlan.Create([new("primary:1", "/media"), new("explicit:2", "/second")]);
        await h.WithDbAsync(async db =>
        {
            var failure = await Assert.ThrowsAsync<MediaScanIncompleteException>(() =>
                MediaRootScanExecutor.ScanAsync(plan, db, h.Fs, new MediaLibraryScanner(h.Fs),
                    seed.LibraryId, MediaLibraryType.Mixed, null, null, new MediaScanProgress(), TimeProvider.System, default));
            await Assert.That(failure!.Code).IsEqualTo(empty ? MediaScanFailureCodes.UnverifiedEmpty : MediaScanFailureCodes.ReadFailed);
            await Assert.That(failure.Path).IsEqualTo("/second");
        });
        await h.WithDbAsync(async db =>
        {
            await Assert.That(await db.MediaFiles.AnyAsync(f => f.Path == "/media/new.mkv")).IsTrue();
            await Assert.That(await db.MediaFiles.CountAsync(f => f.Availability == MediaAvailability.Missing)).IsEqualTo(0);
            await Assert.That(await db.MediaFiles.CountAsync(f => f.LastVerifiedRunId != null)).IsEqualTo(0);
            await Assert.That((await db.MediaLibraries.SingleAsync()).LastScanAt).IsEqualTo(Now);
            await Assert.That((await db.UserMediaStates.SingleAsync()).Favorite).IsTrue();
        });
    }

    [Test]
    public async Task Production_Scan_Does_Not_Traverse_Drafts_Or_Classify_Outside_Root()
    {
        using var h = new Harness();
        var seed = await h.SeedLibraryAsync();
        await h.WithDbAsync(async db =>
        {
            await AddFileAsync(db, seed.LibraryId, "/media-other/Old", "/media-other/Old/old.mkv");
            db.MediaLibraryRootDrafts.Add(new() { LibraryId = seed.LibraryId, Path = "/media-other", CreatedAt = Now });
            await db.SaveChangesAsync();
        });
        var draftRead = false;
        h.Fs.On("/media", _ => Page(1, Dir("Old")))
            .On("/media/Old", _ => Page(1, Video("old.mkv")))
            .On("/media-other", _ => { draftRead = true; return Page(1, Video("unwanted.mkv")); });
        await h.RunScanAsync(seed.LibraryId);
        await Assert.That(draftRead).IsFalse();
        await h.WithDbAsync(async db =>
        {
            var files = await db.MediaFiles.OrderBy(f => f.Path).ToArrayAsync();
            await Assert.That(files.Length).IsEqualTo(2);
            var outside = files.Single(f => f.Path.StartsWith("/media-other/"));
            await Assert.That(outside.Availability).IsEqualTo(MediaAvailability.Available);
            await Assert.That(outside.LastVerifiedRunId).IsNull();
            await Assert.That((await db.MediaScanLogs.SingleAsync()).MissingCount).IsEqualTo(0);
            await Assert.That((await db.MediaLibraries.SingleAsync()).Path).IsEqualTo("/media");
        });
    }

    [Test]
    public async Task Cross_Root_Association_Is_Not_Reassigned_Or_Marked_Missing()
    {
        using var h = new Harness();
        var seed = await h.SeedLibraryAsync();
        await h.WithDbAsync(async db =>
        {
            (await db.MediaFiles.FindAsync(seed.FileId))!.Availability = MediaAvailability.Available;
            db.MediaFiles.Add(new MediaFile { ItemId = seed.ItemId, Path = "/other/Old/linked.mkv", Size = 10, CreatedAt = Now,
                Availability = MediaAvailability.Available });
            await db.SaveChangesAsync();
        });
        h.Fs.On("/media", _ => Page(1, Dir("Old"))).On("/media/Old", _ => Page(1, Video("old.mkv")));
        await h.RunScanAsync(seed.LibraryId);
        await h.WithDbAsync(async db =>
        {
            var log = await db.MediaScanLogs.SingleAsync();
            await Assert.That(log.FailureCode).IsEqualTo(MediaScanFailureCodes.RootConflict);
            await Assert.That(log.Coverage).IsEqualTo("incomplete");
            await Assert.That((await db.MediaLibraries.SingleAsync()).LastScanAt).IsEqualTo(Now);
            await Assert.That(await db.MediaItems.CountAsync()).IsEqualTo(1);
            await Assert.That(await db.MediaFiles.CountAsync(f => f.ItemId == seed.ItemId && f.Availability == MediaAvailability.Available)).IsEqualTo(2);
            await Assert.That((await db.UserMediaStates.SingleAsync()).Favorite).IsTrue();
        });
    }

    [Test]
    public async Task Cancellation_And_Generation_Change_Prevent_Complete_Proof()
    {
        using var h = new Harness();
        var seed = await h.SeedLibraryAsync();
        var plan = MediaScanRootPlan.Create([new("primary:1", "/media"), new("explicit:2", "/second")]);
        h.Fs.On("/media", _ => Page(1, Video("new.mkv"))).On("/second", _ => Page(1, Video("new.mkv")));
        await h.WithDbAsync(async db =>
        {
            using var cts = new CancellationTokenSource();
            var validationCount = 0;
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                MediaRootScanExecutor.ScanAsync(plan, db, h.Fs, new MediaLibraryScanner(h.Fs),
                    seed.LibraryId, MediaLibraryType.Mixed, null, null, new MediaScanProgress(), TimeProvider.System, cts.Token,
                    (_, token) =>
                    {
                        if (++validationCount == 2) cts.Cancel();
                        token.ThrowIfCancellationRequested();
                        return Task.CompletedTask;
                    }));
        });
        await h.WithDbAsync(async db =>
        {
            var checks = 0;
            var failure = await Assert.ThrowsAsync<MediaScanIncompleteException>(() =>
                MediaRootScanExecutor.ScanAsync(plan, db, h.Fs, new MediaLibraryScanner(h.Fs),
                    seed.LibraryId, MediaLibraryType.Mixed, null, null, new MediaScanProgress(), TimeProvider.System, default,
                    (root, _) =>
                    {
                        if (++checks == 3) throw new MediaScanIncompleteException(MediaScanFailureCodes.SourceChanged, root.Path);
                        return Task.CompletedTask;
                    }));
            await Assert.That(failure!.Code).IsEqualTo(MediaScanFailureCodes.SourceChanged);
        });
        await h.WithDbAsync(async db =>
        {
            await Assert.That(await db.MediaFiles.CountAsync(f => f.Availability == MediaAvailability.Missing)).IsEqualTo(0);
            await Assert.That(await db.MediaFiles.CountAsync(f => f.LastVerifiedRunId != null)).IsEqualTo(0);
            await Assert.That((await db.MediaLibraries.SingleAsync()).LastScanAt).IsEqualTo(Now);
        });
    }

    [Test]
    public async Task Nested_Library_Uses_Deepest_Active_Owner_Not_Parent_Or_Draft()
    {
        using var h = new Harness();
        var seed = await h.SeedLibraryAsync();
        long childId = 0;
        await h.WithDbAsync(async db =>
        {
            var child = new MediaLibrary { Name = "Child", Path = "/media/Nested", CreatedAt = Now, UpdatedAt = Now };
            db.MediaLibraries.Add(child);
            await db.SaveChangesAsync();
            childId = child.Id;
            await AddFileAsync(db, seed.LibraryId, "/media/Nested/History", "/media/Nested/History/old.mkv");
            // A draft never steals ownership from an active root.
            db.MediaLibraryRootDrafts.Add(new() { LibraryId = seed.LibraryId, Path = "/media/Old", CreatedAt = Now });
            await db.SaveChangesAsync();
            var owner = await MediaActiveRootResolver.CaptureAsync(db, default);
            await Assert.That(owner.Resolve("/media/Nested/mkv")!.LibraryId).IsEqualTo(childId);
            await Assert.That(owner.Resolve("/media/Nested2/mkv")!.LibraryId).IsEqualTo(seed.LibraryId);
            await Assert.That(owner.Resolve("/media/Old/mkv")!.LibraryId).IsEqualTo(seed.LibraryId);
        });
        var nestedReads = 0;
        h.Fs.On("/media", _ => Page(2, Dir("Old"), Dir("Nested")))
            .On("/media/Old", _ => Page(1, Video("old.mkv")))
            .On("/media/Nested", _ => { nestedReads++; return Page(1, Video("child.mkv")); });
        await h.RunScanAsync(seed.LibraryId);
        await Assert.That(nestedReads).IsEqualTo(0);
        await h.WithDbAsync(async db =>
        {
            var history = await db.MediaFiles.SingleAsync(f => f.Path == "/media/Nested/History/old.mkv");
            await Assert.That(history.Availability).IsEqualTo(MediaAvailability.Available);
            await Assert.That(history.LastVerifiedRunId).IsNull();
            await Assert.That(await db.MediaFiles.CountAsync(f => f.Path == "/media/Nested/child.mkv")).IsEqualTo(0);
            await Assert.That((await db.MediaScanLogs.SingleAsync(l => l.LibraryId == seed.LibraryId)).MissingCount).IsEqualTo(0);
        });
        await h.RunScanAsync(childId);
        await Assert.That(nestedReads).IsEqualTo(1);
        await h.WithDbAsync(async db =>
        {
            var childFile = await db.MediaFiles.SingleAsync(f => f.Path == "/media/Nested/child.mkv");
            await Assert.That((await db.MediaItems.FindAsync(childFile.ItemId))!.LibraryId).IsEqualTo(childId);
            await Assert.That((await db.MediaScanLogs.SingleAsync(l => l.LibraryId == childId)).Coverage).IsEqualTo("complete");
            await Assert.That((await db.MediaFiles.SingleAsync(f => f.Path == "/media/Nested/History/old.mkv")).LastVerifiedRunId).IsNull();
        });
    }

    [Test]
    public async Task Ownership_Lease_Shares_Readers_And_Prevents_Concurrent_Root_Changes()
    {
        using var h = new Harness();
        var seed = await h.SeedLibraryAsync();
        await h.WithDbAsync(async db =>
        {
            using (var first = MediaRootOwnershipLease.TryRead(db))
            using (var second = MediaRootOwnershipLease.TryRead(db))
            {
                await Assert.That(first).IsNotNull();
                await Assert.That(second).IsNotNull();
                await Assert.That(MediaRootOwnershipLease.TryWrite(db)).IsNull();
                var libraries = new MediaLibraryService(db);
                var rejected = await libraries.CreateAsync(new CreateMediaLibraryReq { Name = "Blocked", Path = "/media/nested" }, Admin);
                await Assert.That(rejected.Code).IsEqualTo(409);
                await Assert.That((await libraries.DeleteAsync(seed.LibraryId, Admin)).Code).IsEqualTo(409);
            }
            using (var writer = MediaRootOwnershipLease.TryWrite(db))
            {
                await Assert.That(writer).IsNotNull();
                await Assert.That(MediaRootOwnershipLease.TryRead(db)).IsNull();
            }
            var invalid = await new MediaLibraryService(db).CreateAsync(new CreateMediaLibraryReq { Name = "Invalid", Path = "/media/../outside" }, Admin);
            await Assert.That(invalid.Code).IsEqualTo(400);
            var created = await new MediaLibraryService(db).CreateAsync(new CreateMediaLibraryReq { Name = "Allowed", Path = "/media/nested", AutoScan = false }, Admin);
            await Assert.That(created.Code).IsEqualTo(200);
        });
    }

    private static async Task AddFileAsync(OpenListDbContext db, long libraryId, string dir, string path)
    {
        var item = new MediaItem { LibraryId = libraryId, Title = "Fixture", DirectoryPath = dir,
            Type = MediaLibraryType.Movie, CreatedAt = Now, UpdatedAt = Now };
        db.MediaItems.Add(item);
        await db.SaveChangesAsync();
        db.MediaFiles.Add(new MediaFile { ItemId = item.Id, Path = path, Size = 10, CreatedAt = Now,
            Availability = MediaAvailability.Available });
        await db.SaveChangesAsync();
    }

    // ------------------------------------------------------------------
    // 帮助方法与替身
    // ------------------------------------------------------------------

    private static Obj Dir(string name) => new() { Name = name, IsDir = true };

    private static Obj Video(string name) => new() { Name = name, Size = 10, Modified = Now };

    private static Resp<FsListResp> Page(int total, params Obj[] entries) =>
        Resp<FsListResp>.Ok(new FsListResp { Content = [.. entries], Total = total });

    /// <summary>可按路径编排列表响应的文件系统替身（只实现扫描用到的 ListAsync）。</summary>
    private sealed class ScriptedFs : IFileSystemService
    {
        private readonly Dictionary<string, Func<FsListReq, Resp<FsListResp>>> _handlers = new(StringComparer.Ordinal);

        public ScriptedFs On(string path, Func<FsListReq, Resp<FsListResp>> handler)
        {
            _handlers[path] = handler;
            return this;
        }

        public Task<Resp<FsListResp>> ListAsync(FsListReq req, User user, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(_handlers.TryGetValue(req.Path, out var handler)
                ? handler(req)
                : Resp<FsListResp>.Fail("path not found", RespCodes.NotFound));
        }

        public Task<Resp<FsGetResp>> GetAsync(FsGetReq req, User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp> MkdirAsync(string path, User user, CancellationToken ct = default) => throw new NotSupportedException();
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
    }

    /// <summary>SQLite 内存库 + 可编排文件系统 + 扫描编排服务。</summary>
    private sealed class Harness : IDisposable
    {
        private readonly SqliteConnection _conn;
        private readonly ServiceProvider _provider;

        public Harness()
        {
            _conn = new SqliteConnection("DataSource=:memory:");
            _conn.Open();
            var options = new DbContextOptionsBuilder<OpenListDbContext>().UseSqlite(_conn).Options;
            _options = options;

            var services = new ServiceCollection();
            services.AddScoped(_ => new OpenListDbContext(options, new DatabaseConfig()));
            services.AddSingleton<IFileSystemService>(Fs);
            _provider = services.BuildServiceProvider();

            using (var scope = _provider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                db.Database.EnsureCreated();
            }

            Service = new MediaScanService(
                _provider.GetRequiredService<IServiceScopeFactory>(),
                new MediaLibraryScanner(Fs));
        }

        private readonly DbContextOptions<OpenListDbContext> _options;

        public ScriptedFs Fs { get; } = new();
        public MediaScanService Service { get; }

        public async Task<(long LibraryId, long ItemId, long FileId)> SeedLibraryAsync(bool withItem = true)
        {
            using var scope = _provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var lib = new MediaLibrary
            {
                Name = "电影",
                Path = "/media",
                Type = MediaLibraryType.Mixed,
                LastScanAt = Now,
                CreatedAt = Now,
                UpdatedAt = Now,
            };
            db.MediaLibraries.Add(lib);
            await db.SaveChangesAsync();
            if (!withItem) return (lib.Id, 0, 0);

            var item = new MediaItem
            {
                LibraryId = lib.Id,
                Type = MediaLibraryType.Movie,
                Title = "旧条目",
                DirectoryPath = "/media/Old",
                Status = MediaItemStatus.Pending,
                CreatedAt = Now,
                UpdatedAt = Now,
            };
            db.MediaItems.Add(item);
            await db.SaveChangesAsync();
            var file = new MediaFile { ItemId = item.Id, Path = "/media/Old/old.mkv", Size = 10, CreatedAt = Now };
            db.MediaFiles.Add(file);
            db.UserMediaStates.Add(new UserMediaState { UserId = Admin.Id, ItemId = item.Id, Favorite = true, ProgressSeconds = 120 });
            await db.SaveChangesAsync();
            return (lib.Id, item.Id, file.Id);
        }

        /// <summary>启动扫描并等待状态离开 running（随后再等日志落库）。</summary>
        public async Task RunScanAsync(long libraryId)
        {
            var started = await Service.StartAsync(libraryId, Admin);
            if (started.Code != 200) throw new InvalidOperationException(started.Message);

            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(25);
                var state = (await Service.GetProgressAsync(libraryId)).Data!.State;
                if (state == "running") continue;
                // 状态已落定：等失败/成功日志写完（run 的收尾在状态赋值之后）。
                if (await HasLogAsync(libraryId)) return;
            }
            throw new TimeoutException("scan did not settle in time");
        }

        private async Task<bool> HasLogAsync(long libraryId)
        {
            using var scope = _provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            return await db.MediaScanLogs.AnyAsync(l => l.LibraryId == libraryId);
        }

        public async Task WithDbAsync(Func<OpenListDbContext, Task> action)
        {
            using var scope = _provider.CreateScope();
            await action(scope.ServiceProvider.GetRequiredService<OpenListDbContext>());
        }

        public void Dispose()
        {
            _provider.Dispose();
            _conn.Dispose();
        }
    }

    [Test]
    [Arguments("/media/Old")]
    [Arguments("/MEDIA")]
    [Arguments("media/Old/")]
    [Arguments("/")]
    public async Task Disabled_Historical_Mount_Blocks_Scan_Before_Any_Read(string disabledPath)
    {
        using var h = new Harness();
        var seed = await h.SeedLibraryAsync();
        await h.WithDbAsync(async db =>
        {
            db.Storages.Add(new Storage { MountPath = disabledPath, Driver = "Local", Disabled = true, Addition = "{}" });
            await db.SaveChangesAsync();
        });
        var reads = 0;
        h.Fs.On("/media", _ => { reads++; return Page(1, Video("fallback.mkv")); });
        await h.RunScanAsync(seed.LibraryId);
        await Assert.That(reads).IsEqualTo(0);
        await h.WithDbAsync(async db =>
        {
            var log = await db.MediaScanLogs.SingleAsync();
            await Assert.That(log.FailureCode).IsEqualTo(MediaScanFailureCodes.SubmountMissing);
            await Assert.That(log.Coverage).IsEqualTo("incomplete");
            await Assert.That(log.RootCoverageJson).IsNull();
            await Assert.That((await db.MediaLibraries.SingleAsync()).LastScanAt).IsEqualTo(Now);
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(1);
            await Assert.That((await db.MediaFiles.SingleAsync()).LastVerifiedRunId).IsNull();
            await Assert.That((await db.UserMediaStates.SingleAsync()).Favorite).IsTrue();
        });
    }

    [Test]
    public async Task Disabled_Same_Prefix_Sibling_Does_Not_Block_Scan()
    {
        using var h = new Harness();
        var seed = await h.SeedLibraryAsync();
        await h.WithDbAsync(async db =>
        {
            db.Storages.Add(new Storage { MountPath = "/media-other", Driver = "Local", Disabled = true, Addition = "{}" });
            await db.SaveChangesAsync();
        });
        h.Fs.On("/media", _ => Page(1, Dir("Old"))).On("/media/Old", _ => Page(1, Video("old.mkv")));
        await h.RunScanAsync(seed.LibraryId);
        await h.WithDbAsync(async db =>
        {
            var log = await db.MediaScanLogs.SingleAsync();
            await Assert.That(log.Coverage).IsEqualTo("complete");
            await Assert.That(log.MissingCount).IsEqualTo(0);
        });
    }

    [Test]
    public async Task Mount_Disabled_During_Page_Read_Rejects_Fallback_Before_Flush()
    {
        using var h = new Harness();
        var seed = await h.SeedLibraryAsync();
        h.Fs.On("/media", _ =>
        {
            h.WithDbAsync(async db =>
            {
                db.Storages.Add(new Storage { MountPath = "/media/Old", Driver = "Local", Disabled = true, Addition = "{}" });
                await db.SaveChangesAsync();
            }).GetAwaiter().GetResult();
            return Page(1, Video("fallback.mkv"));
        });
        await h.RunScanAsync(seed.LibraryId);
        await h.WithDbAsync(async db =>
        {
            var log = await db.MediaScanLogs.SingleAsync();
            await Assert.That(log.FailureCode).IsEqualTo(MediaScanFailureCodes.SubmountMissing);
            await Assert.That(log.Added).IsEqualTo(0);
            await Assert.That(log.Updated).IsEqualTo(0);
            await Assert.That(log.MissingCount).IsEqualTo(0);
            await Assert.That(await db.MediaFiles.CountAsync()).IsEqualTo(1);
            await Assert.That((await db.MediaFiles.SingleAsync()).Path).IsEqualTo("/media/Old/old.mkv");
            await Assert.That((await db.MediaFiles.SingleAsync()).LastVerifiedRunId).IsNull();
        });
    }

    [Test]
    public async Task CaseAliasNestedRoot_IsNotVisited_AndHistoricalFilesStayUnchanged()
    {
        using var h = new Harness();
        var seed = await h.SeedLibraryAsync();
        await h.WithDbAsync(async db =>
        {
            db.MediaLibraries.Add(new MediaLibrary { Name = "Child", Path = "/media/NESTED", CreatedAt = Now, UpdatedAt = Now });
            await db.SaveChangesAsync();
            await AddFileAsync(db, seed.LibraryId, "/media/Nested/History", "/media/Nested/History/old.mkv");
            var owner = await MediaActiveRootResolver.CaptureAsync(db, default);
            await Assert.That(owner.Owns(seed.LibraryId, $"primary:{seed.LibraryId}", "/media/Nested")).IsFalse();
            await Assert.That(owner.Owns(seed.LibraryId, $"primary:{seed.LibraryId}", "/media/Nested-other")).IsTrue();
        });
        var nestedReads = 0;
        h.Fs.On("/media", _ => Page(2, Dir("Nested"), Dir("Nested-other")))
            .On("/media/Nested", _ => { nestedReads++; return Page(1, Video("foreign.mkv")); })
            .On("/media/Nested-other", _ => Page(1, Video("allowed.mkv")));
        await h.RunScanAsync(seed.LibraryId);
        await Assert.That(nestedReads).IsEqualTo(0);
        await h.WithDbAsync(async db =>
        {
            var history = await db.MediaFiles.SingleAsync(f => f.Path == "/media/Nested/History/old.mkv");
            await Assert.That(history.Availability).IsEqualTo(MediaAvailability.Available);
            await Assert.That(history.LastVerifiedRunId).IsNull();
            await Assert.That(await db.MediaFiles.CountAsync(f => f.Path == "/media/Nested-other/allowed.mkv")).IsEqualTo(1);
            await Assert.That(await db.MediaFiles.CountAsync(f => f.Path == "/media/Nested/foreign.mkv")).IsEqualTo(0);
        });
    }
}
