using Microsoft.Data.Sqlite;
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
/// 刮削的三个粒度：单条目、单视频文件（按文件名检索）、手动选中的一批。
///
/// 这一层最容易出错的不是「搜不搜得到」，而是**检索线索取自哪里**：
/// 目录名不可靠时（「新建文件夹」）必须能只按某个文件名去搜；而整条刮削
/// 又要继续尊重文件级「参与刮削」开关。两者混在一起最容易写反。
/// </summary>
public class MediaScrapeTargetTests
{
    private static readonly User Admin = new() { Id = 1, Username = "admin" };
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Scrape_File_Uses_File_Name_As_Search_Hint()
    {
        using var h = new Harness();
        var lib = await h.SeedLibraryAsync();
        // 目录名是不可靠的「新建文件夹」，文件名才是真线索。
        var item = await h.SeedItemAsync(lib.Id, "新建文件夹");
        var file = await h.SeedFileAsync(item.Id, "/media/movies/新建文件夹/The.Matrix.1999.1080p.mkv");

        var resp = await h.Service.ScrapeItemAsync(item.Id, Admin, providerName: null, fileId: file.Id);

        await Assert.That(resp.Code).IsEqualTo(200);
        var search = h.Provider.Searches.Single();
        await Assert.That(search.Title).IsEqualTo("The Matrix");
        await Assert.That(search.Year).IsEqualTo(1999);
        // 写回的是条目的标题（元数据属于条目，不属于文件）。
        await Assert.That(resp.Data!.Title).IsEqualTo("The Matrix");
        await Assert.That(resp.Data!.Status).IsEqualTo(MediaItemStatus.Matched);
    }

    [Test]
    public async Task Scrape_Item_Without_File_Still_Uses_Item_Title()
    {
        using var h = new Harness();
        var lib = await h.SeedLibraryAsync();
        var item = await h.SeedItemAsync(lib.Id, "Blade Runner 2049", year: 2017);
        await h.SeedFileAsync(item.Id, "/media/movies/Blade Runner 2049/BR2049.mkv");

        var resp = await h.Service.ScrapeItemAsync(item.Id, Admin);

        await Assert.That(resp.Code).IsEqualTo(200);
        var search = h.Provider.Searches.Single();
        await Assert.That(search.Title).IsEqualTo("Blade Runner 2049");
        await Assert.That(search.Year).IsEqualTo(2017);
    }

    [Test]
    public async Task Scrape_File_Rejects_File_From_Another_Item()
    {
        using var h = new Harness();
        var lib = await h.SeedLibraryAsync();
        var item = await h.SeedItemAsync(lib.Id, "条目甲");
        var other = await h.SeedItemAsync(lib.Id, "条目乙");
        var foreign = await h.SeedFileAsync(other.Id, "/media/movies/other/Something.2001.mkv");

        var resp = await h.Service.ScrapeItemAsync(item.Id, Admin, providerName: null, fileId: foreign.Id);

        await Assert.That(resp.Code).IsEqualTo(404);
        await Assert.That(h.Provider.Searches.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Item_Scrape_Respects_Disabled_Flag_But_File_Scrape_Bypasses_It()
    {
        using var h = new Harness();
        var lib = await h.SeedLibraryAsync();
        var item = await h.SeedItemAsync(lib.Id, "Disable.Me.2011");
        var file = await h.SeedFileAsync(item.Id, "/media/movies/Disable.Me.2011/Disable.Me.2011.mkv",
            scrapeEnabled: false);

        // 整条刮削：全部文件都关了开关 → 拒绝（这是自动刮削的闸门）。
        var blocked = await h.Service.ScrapeItemAsync(item.Id, Admin);
        await Assert.That(blocked.Code).IsEqualTo(400);
        await Assert.That(h.Provider.Searches.Count).IsEqualTo(0);

        // 点名刮这个文件是显式意图，不该被自动刮削的开关拦住。
        var allowed = await h.Service.ScrapeItemAsync(item.Id, Admin, providerName: null, fileId: file.Id);
        await Assert.That(allowed.Code).IsEqualTo(200);
        await Assert.That(h.Provider.Searches.Count).IsEqualTo(1);
    }

    [Test]
    public async Task Unconfigured_Provider_Is_Reported_Before_Any_Search()
    {
        using var h = new Harness();
        var lib = await h.SeedLibraryAsync();
        var item = await h.SeedItemAsync(lib.Id, "Any.Title.2020");
        await h.SeedFileAsync(item.Id, "/media/movies/Any.Title.2020/a.mkv");
        h.Provider.Configured = false;

        var resp = await h.Service.ScrapeItemAsync(item.Id, Admin);

        await Assert.That(resp.Code).IsEqualTo(400);
        await Assert.That(resp.Message).Contains("media_tmdb_api_key");
        await Assert.That(h.Provider.Searches.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Scrape_Sources_Explain_Why_A_Source_Cannot_Be_Used()
    {
        using var h = new Harness();
        h.Provider.Configured = false;

        var resp = await h.Service.ListScrapeSourcesAsync(Admin);

        await Assert.That(resp.Code).IsEqualTo(200);
        var tmdb = resp.Data!.Single();
        await Assert.That(tmdb.Name).IsEqualTo("tmdb");
        await Assert.That(tmdb.Configured).IsFalse();
        await Assert.That(tmdb.Default).IsTrue();
        await Assert.That(tmdb.Detail).Contains("media_tmdb_api_key");
    }

    [Test]
    public async Task Selection_Scrape_Runs_In_Background_And_Reports_Progress()
    {
        using var h = new Harness();
        var lib = await h.SeedLibraryAsync();
        var first = await h.SeedItemAsync(lib.Id, "First.Title.1999");
        var second = await h.SeedItemAsync(lib.Id, "Second.Title.2001");
        await h.SeedFileAsync(first.Id, "/media/movies/first/a.mkv");
        await h.SeedFileAsync(second.Id, "/media/movies/second/b.mkv");

        var launch = await h.Service.ScrapeItemsAsync([first.Id, second.Id], Admin);
        await Assert.That(launch.Code).IsEqualTo(200);
        await Assert.That(launch.Data!.Total).IsEqualTo(2);
        await Assert.That(launch.Data!.RunKey.Length).IsGreaterThan(0);

        var status = await h.WaitForRunAsync(launch.Data!.RunKey);
        await Assert.That(status.Running).IsFalse();
        await Assert.That(status.Total).IsEqualTo(2);
        await Assert.That(status.Done).IsEqualTo(2);
        await Assert.That(status.Failed).IsEqualTo(0);

        // 两条都被写成了 Matched（选中批次不看原状态：Pending 也刮）。
        h.Db.ChangeTracker.Clear();
        var statuses = h.Db.MediaItems.OrderBy(i => i.Id).Select(i => i.Status).ToList();
        await Assert.That(statuses).IsEquivalentTo([MediaItemStatus.Matched, MediaItemStatus.Matched]);
    }

    [Test]
    public async Task Selection_Scrape_Rejects_Unknown_Provider_And_Empty_Selection()
    {
        using var h = new Harness();
        var lib = await h.SeedLibraryAsync();
        var item = await h.SeedItemAsync(lib.Id, "Some.Title.2020");

        var unknown = await h.Service.ScrapeItemsAsync([item.Id], Admin, "bogus");
        await Assert.That(unknown.Code).IsEqualTo(400);
        await Assert.That(unknown.Message).Contains("bogus");

        var empty = await h.Service.ScrapeItemsAsync([], Admin);
        await Assert.That(empty.Code).IsEqualTo(400);
    }

    [Test]
    public async Task Selection_Run_Status_For_Unknown_Key_Is_NotFound()
    {
        using var h = new Harness();
        var resp = await h.Service.GetScrapeRunAsync("does-not-exist");
        await Assert.That(resp.Code).IsEqualTo(404);
    }

    [Test]
    public async Task Low_Confidence_Code_Result_Becomes_Candidate_Not_Applied()
    {
        using var h = new Harness(includeCode: true);
        var lib = await h.SeedLibraryAsync();
        var item = await h.SeedItemAsync(lib.Id, "SSIS-001");
        item.Code = "SSIS-001";
        await h.Db.SaveChangesAsync();
        await h.SeedFileAsync(item.Id, "/media/movies/SSIS-001/SSIS-001.mkv");
        h.Code.Confidence = 0.65;

        var resp = await h.Service.ScrapeItemAsync(item.Id, Admin);

        await Assert.That(resp.Code).IsEqualTo(200);
        h.Db.ChangeTracker.Clear();
        var saved = await h.Db.MediaItems.FirstAsync(i => i.Id == item.Id);
        // 单源社区结果不落库、不写盘：条目保持原样，只留下候选快照。
        await Assert.That(saved.Status).IsEqualTo(MediaItemStatus.Candidate);
        await Assert.That(saved.Title).IsEqualTo("SSIS-001");
        await Assert.That(saved.MetadataProvider).IsNull();
        await Assert.That(saved.CandidateJson).Contains("Candidate Title");
        await Assert.That(saved.Candidate!.Metadata.Title).IsEqualTo("Candidate Title");

        // 通过候选 → 正式写入 + 置信度 1 + Matched，候选清空。
        var approved = await h.Service.ApproveCandidateAsync(item.Id, Admin);
        await Assert.That(approved.Code).IsEqualTo(200);
        h.Db.ChangeTracker.Clear();
        var applied = await h.Db.MediaItems.FirstAsync(i => i.Id == item.Id);
        await Assert.That(applied.Status).IsEqualTo(MediaItemStatus.Matched);
        await Assert.That(applied.Title).IsEqualTo("Candidate Title");
        await Assert.That(applied.MetadataProvider).IsEqualTo("code");
        await Assert.That(applied.MatchConfidence).IsEqualTo(1d);
        await Assert.That(applied.CandidateJson).IsNull();
    }

    [Test]
    public async Task Reject_Candidate_Clears_Snapshot_And_Unmatches()
    {
        using var h = new Harness(includeCode: true);
        var lib = await h.SeedLibraryAsync();
        var item = await h.SeedItemAsync(lib.Id, "SSIS-002");
        item.Code = "SSIS-002";
        await h.Db.SaveChangesAsync();
        await h.SeedFileAsync(item.Id, "/media/movies/SSIS-002/SSIS-002.mkv");
        h.Code.Confidence = 0.5;
        await h.Service.ScrapeItemAsync(item.Id, Admin);

        var review = new MediaReviewService(h.Db, new MediaLibraryService(h.Db));
        var list = await review.ListAsync(0.75, 1, 20, Admin);
        await Assert.That(list.Data!.Content.Any(i => i.Id == item.Id && i.Status == MediaItemStatus.Candidate)).IsTrue();

        var rejected = await review.RejectCandidateAsync(item.Id, Admin);
        await Assert.That(rejected.Code).IsEqualTo(200);
        h.Db.ChangeTracker.Clear();
        var saved = await h.Db.MediaItems.FirstAsync(i => i.Id == item.Id);
        await Assert.That(saved.Status).IsEqualTo(MediaItemStatus.Unmatched);
        await Assert.That(saved.CandidateJson).IsNull();
        await Assert.That(saved.MatchConfidence).IsNull();
    }

    [Test]
    public async Task Korean_Mib_Is_Skipped_By_Kind_Without_Calling_Provider()
    {
        using var h = new Harness(includeCode: true);
        var lib = await h.SeedLibraryAsync();
        var item = await h.SeedItemAsync(lib.Id, "MIB-1234");
        item.Code = "MIB-1234";
        await h.Db.SaveChangesAsync();
        await h.SeedFileAsync(item.Id, "/media/movies/MIB-1234/MIB-1234.mkv");

        var resp = await h.Service.ScrapeItemAsync(item.Id, Admin);

        // 韩国 MIB 没有内置来源：按类型跳过，不调用 provider。
        await Assert.That(resp.Code).IsEqualTo(400);
        await Assert.That(h.Code.Calls).IsEqualTo(0);
        h.Db.ChangeTracker.Clear();
        var saved = await h.Db.MediaItems.FirstAsync(i => i.Id == item.Id);
        await Assert.That(saved.Status).IsEqualTo(MediaItemStatus.Unmatched);
        await Assert.That(saved.ScrapeIssue).IsEqualTo("korean_mib_unsupported");
    }

    [Test]
    public async Task Code_Library_Routes_To_Code_Provider_Without_Tmdb_Search()
    {
        using var h = new Harness(includeCode: true);
        var lib = await h.SeedLibraryAsync();
        var item = await h.SeedItemAsync(lib.Id, "My Custom Clip");
        item.Type = MediaLibraryType.Code;
        await h.Db.SaveChangesAsync();
        await h.SeedFileAsync(item.Id, "/media/movies/clip/clip.mkv");

        var resp = await h.Service.ScrapeItemAsync(item.Id, Admin);

        // 番号库不退回 TMDB：解析不出番号时直接按 NoCode 记原因。
        await Assert.That(resp.Code).IsEqualTo(404);
        await Assert.That(h.Provider.Searches).Count().IsEqualTo(0);
        await Assert.That(h.Code.Calls).IsEqualTo(0);
        h.Db.ChangeTracker.Clear();
        var saved = await h.Db.MediaItems.FirstAsync(i => i.Id == item.Id);
        await Assert.That(saved.Status).IsEqualTo(MediaItemStatus.Unmatched);
    }

    private sealed class Harness : IDisposable
    {
        private readonly SqliteConnection _conn;
        private readonly ServiceProvider _root;

        public Harness(bool includeCode = false)
        {
            _conn = new SqliteConnection("DataSource=:memory:");
            _conn.Open();
            var options = new DbContextOptionsBuilder<OpenListDbContext>().UseSqlite(_conn).Options;
            Db = new OpenListDbContext(options, new DatabaseConfig());
            Db.Database.EnsureCreated();

            Provider = new FakeProvider();
            Code = new FakeCodeProvider();
            Fs = new FakeFileSystem();
            Settings = new FakeSettings([]);
            IMetadataProvider[] providers = includeCode ? [Provider, Code] : [Provider];

            // 后台批次按作用域取 DbContext / provider / 设置：把同一个实例注册进去，
            // 测试里就能在批次结束后断言同一份数据（生产环境是每批一个真作用域）。
            // DbContext 必须按**实例**注册：作用域释放时 DI 会连带释放工厂产出的 IDisposable，
            // 后台任务一结束 h.Db 就成「已释放」了。
            var services = new ServiceCollection();
            services.AddSingleton(Db);
            services.AddSingleton<IFileSystemService>(Fs);
            services.AddSingleton<ISettingService>(Settings);
            services.AddSingleton<IMetadataProvider>(Provider);
            if (includeCode) services.AddSingleton<IMetadataProvider>(Code);
            _root = services.BuildServiceProvider();

            Service = new MediaMetadataService(
                Db,
                new MediaLibraryService(Db),
                Fs,
                providers,
                Settings,
                _root.GetRequiredService<IServiceScopeFactory>(),
                new MediaScrapeCoordinator(),
                TimeProvider.System);
        }

        public OpenListDbContext Db { get; }
        public MediaMetadataService Service { get; }
        public FakeProvider Provider { get; }
        public FakeCodeProvider Code { get; }
        public FakeFileSystem Fs { get; }
        public FakeSettings Settings { get; }

        public async Task<MediaLibrary> SeedLibraryAsync()
        {
            var library = new MediaLibrary
            {
                Name = "Movies",
                Path = "/media/movies",
                Type = MediaLibraryType.Movie,
                CreatedAt = Now,
                UpdatedAt = Now,
            };
            Db.MediaLibraries.Add(library);
            await Db.SaveChangesAsync();
            return library;
        }

        public async Task<MediaItem> SeedItemAsync(long libraryId, string title, int? year = null)
        {
            var item = new MediaItem
            {
                LibraryId = libraryId,
                Type = MediaLibraryType.Movie,
                Title = title,
                Year = year,
                Status = MediaItemStatus.Pending,
                DirectoryPath = "/media/movies/" + Guid.NewGuid().ToString("N"),
                CreatedAt = Now,
                UpdatedAt = Now,
            };
            Db.MediaItems.Add(item);
            await Db.SaveChangesAsync();
            return item;
        }

        public async Task<MediaFile> SeedFileAsync(long itemId, string path, bool scrapeEnabled = true)
        {
            var file = new MediaFile
            {
                ItemId = itemId,
                Path = path,
                Size = 1024,
                ScrapeEnabled = scrapeEnabled,
                CreatedAt = Now,
            };
            Db.MediaFiles.Add(file);
            await Db.SaveChangesAsync();
            return file;
        }

        /// <summary>轮询批次到结束（每条之间有 250ms 间隔，给足 10 秒）。</summary>
        public async Task<MediaScrapeRunStatus> WaitForRunAsync(string runKey)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                var resp = await Service.GetScrapeRunAsync(runKey);
                if (resp.Code != 200 || resp.Data is null) throw new InvalidOperationException(resp.Message);
                if (!resp.Data.Running) return resp.Data;
                await Task.Delay(50);
            }
            throw new TimeoutException("scrape run did not finish in 10s");
        }

        public void Dispose()
        {
            _root.Dispose();
            Db.Dispose();
            _conn.Dispose();
        }
    }

    /// <summary>假 provider：只记录「用什么标题/年份来搜」，详情恒定。</summary>
    private sealed class FakeProvider : IMetadataProvider
    {
        public bool Configured { get; set; } = true;

        public List<(string Title, int? Year)> Searches { get; } = [];

        public string Name => "tmdb";

        public Task<bool> IsConfiguredAsync(CancellationToken ct = default) => Task.FromResult(Configured);

        public Task<List<MetadataSearchResult>> SearchAsync(
            string title, int? year, MediaLibraryType type, string language, CancellationToken ct = default)
        {
            Searches.Add((title, year));
            return Task.FromResult(new List<MetadataSearchResult>
            {
                new() { Id = "42", Title = title, Year = year },
            });
        }

        public Task<MediaMetadata?> GetAsync(
            string providerId, MediaLibraryType type, string language, CancellationToken ct = default)
            => Task.FromResult<MediaMetadata?>(new MediaMetadata
            {
                Id = providerId,
                Title = "The Matrix",
                Year = 1999,
            });

        public Task<byte[]?> GetImageAsync(string imagePath, CancellationToken ct = default)
            => Task.FromResult<byte[]?>(null);
    }

    /// <summary>假番号 provider：按给定置信度返回一份候选元数据。</summary>
    private sealed class FakeCodeProvider : IMetadataProvider
    {
        public double? Confidence { get; set; } = 0.65;

        /// <summary>GetAsync 被调用次数（用来断言「按类型跳过」时根本没发请求）。</summary>
        public int Calls { get; private set; }

        public string Name => "code";

        public Task<bool> IsConfiguredAsync(CancellationToken ct = default) => Task.FromResult(true);

        public Task<List<MetadataSearchResult>> SearchAsync(
            string title, int? year, MediaLibraryType type, string language, CancellationToken ct = default)
            => Task.FromResult(new List<MetadataSearchResult>
            {
                new() { Id = MediaNaming.ExtractCode(title) ?? title, Title = title },
            });

        public Task<MediaMetadata?> GetAsync(
            string providerId, MediaLibraryType type, string language, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult<MediaMetadata?>(new MediaMetadata
            {
                Id = providerId,
                Title = "Candidate Title",
                Year = 2021,
                Overview = "Candidate overview",
                Studio = "S1 NO.1 STYLE",
                Confidence = Confidence,
            });
        }

        public Task<byte[]?> GetImageAsync(string imagePath, CancellationToken ct = default)
            => Task.FromResult<byte[]?>(null);
    }

    /// <summary>文件系统替身：只实现落盘相关两个方法（NFO 写入与存在性探测）。</summary>
    private sealed class FakeFileSystem : IFileSystemService
    {
        public Task<Resp> PutStreamAsync(string path, Stream stream, User user, CancellationToken ct = default)
            => Task.FromResult(Resp.Ok());

        // 探测「NFO 是否已存在」：一直答 404，让写回路径真的走一遍。
        public Task<Resp<byte[]>> ReadFileAsync(string path, long maxBytes, User user, CancellationToken ct = default)
            => Task.FromResult(Resp<byte[]>.Fail("not found", RespCodes.NotFound));

        public Task<Resp> MkdirAsync(string path, User user, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Resp<FsListResp>> ListAsync(FsListReq req, User user, CancellationToken ct = default) => throw new NotSupportedException();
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
        public Task<Resp> PutFormAsync(string path, Stream stream, string fileName, User user, CancellationToken ct = default) => throw new NotSupportedException();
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
}
