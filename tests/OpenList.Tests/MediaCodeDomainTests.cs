using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Configuration;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using OpenList.Media.Providers;
using OpenList.Media.Providers.Code;
using OpenList.Media.Services;

namespace OpenList.Tests;

/// <summary>
/// 番号域回归：番号解析、NFO 片商/系列解析、code provider 的宽松 JSON 映射、
/// 扫描器对 Code 的落库与回填、片商/系列取或建与聚合查询。
/// </summary>
public class MediaCodeDomainTests
{
    // ------------------------------------------------------------------
    // MediaNaming.ExtractCode
    // ------------------------------------------------------------------

    [Test]
    public async Task ExtractCode_Hyphenated_Form()
    {
        await Assert.That(MediaNaming.ExtractCode("MIDE-883")).IsEqualTo("MIDE-883");
        await Assert.That(MediaNaming.ExtractCode("ssis-007")).IsEqualTo("SSIS-007");
        await Assert.That(MediaNaming.ExtractCode("IPX-001-4K.mp4")).IsEqualTo("IPX-001");
        await Assert.That(MediaNaming.ExtractCode("abp-123-cd2")).IsEqualTo("ABP-123");
    }

    [Test]
    public async Task ExtractCode_Bracketed_Form_Takes_Priority()
    {
        await Assert.That(MediaNaming.ExtractCode("[MIDE-883] Some Title")).IsEqualTo("MIDE-883");
        await Assert.That(MediaNaming.ExtractCode("(t28-621) ok")).IsEqualTo("T28-621");
        await Assert.That(MediaNaming.ExtractCode("【ID550-123】x")).IsEqualTo("ID550-123");
    }

    [Test]
    public async Task ExtractCode_Joined_Form()
    {
        await Assert.That(MediaNaming.ExtractCode("MIDE883")).IsEqualTo("MIDE-883");
        await Assert.That(MediaNaming.ExtractCode("abp123 movie.mp4")).IsEqualTo("ABP-123");
    }

    [Test]
    public async Task ExtractCode_Fc2_Form()
    {
        await Assert.That(MediaNaming.ExtractCode("FC2-PPV-1234567")).IsEqualTo("FC2-PPV-1234567");
        await Assert.That(MediaNaming.ExtractCode("fc2ppv_1234567")).IsEqualTo("FC2-PPV-1234567");
        await Assert.That(MediaNaming.ExtractCode("FC2-1234567.mp4")).IsEqualTo("FC2-1234567");
    }

    [Test]
    public async Task ExtractCode_MultiPart_Suffix_Still_Yields_Code()
    {
        // 多段文件（_1 / -2）在番号后面还挂着分段数字：旧的 \b 收尾会整条匹配失败，
        // 条目的 Code 变成 null，连 code provider 都选不上（FC2 库整库刮不到的直接原因之一）。
        await Assert.That(MediaNaming.ExtractCode("FC2-PPV-4999223_1.mp4")).IsEqualTo("FC2-PPV-4999223");
        await Assert.That(MediaNaming.ExtractCode("FC2-PPV-4999223-2.mp4")).IsEqualTo("FC2-PPV-4999223");
        await Assert.That(MediaNaming.ExtractCode("SSIS-001_1.mp4")).IsEqualTo("SSIS-001");
        await Assert.That(MediaNaming.ExtractCode("SSIS-001-cd2")).IsEqualTo("SSIS-001");
    }

    [Test]
    public async Task ExtractCode_Dated_Uncensored_Form()
    {
        await Assert.That(MediaNaming.ExtractCode("112312_478")).IsEqualTo("112312-478");
        await Assert.That(MediaNaming.ExtractCode("040221-001.mp4")).IsEqualTo("040221-001");
        await Assert.That(MediaNaming.ExtractCode("Some.Movie.2024.1080p")).IsNull();
    }

    [Test]
    public async Task ExtractCode_Rejects_Years_And_NonCodes()
    {
        await Assert.That(MediaNaming.ExtractCode("Blade2049")).IsNull();
        await Assert.That(MediaNaming.ExtractCode("Star-Trek-2009")).IsNull();
        await Assert.That(MediaNaming.ExtractCode("Some Movie 1080p")).IsNull();
        await Assert.That(MediaNaming.ExtractCode("Season 1")).IsNull();
        await Assert.That(MediaNaming.ExtractCode("Just A Title")).IsNull();
    }

    // ------------------------------------------------------------------
    // MediaNfoReader 的 studio / series
    // ------------------------------------------------------------------

    [Test]
    public async Task Nfo_Studio_And_Set_With_Name_Child()
    {
        var nfo = MediaNfoReader.Parse("""
            <movie>
              <title>Sample</title>
              <studio>Prestige</studio>
              <set><name>Collectors</name><overview>box</overview></set>
            </movie>
            """);
        await Assert.That(nfo).IsNotNull();
        await Assert.That(nfo!.Studio).IsEqualTo("Prestige");
        await Assert.That(nfo.Series).IsEqualTo("Collectors");
    }

    [Test]
    public async Task Nfo_Series_Takes_Priority_Over_Plain_Set()
    {
        var nfo = MediaNfoReader.Parse("""
            <movie>
              <title>Sample</title>
              <series>S1</series>
              <set>Ignored</set>
            </movie>
            """);
        await Assert.That(nfo!.Series).IsEqualTo("S1");
    }

    [Test]
    public async Task Nfo_Plain_Set_Text_Fallback()
    {
        var nfo = MediaNfoReader.Parse("""
            <movie>
              <title>Sample</title>
              <set>PlainSet</set>
            </movie>
            """);
        await Assert.That(nfo!.Series).IsEqualTo("PlainSet");
    }

    [Test]
    public async Task Nfo_Only_Studio_Is_Not_Empty_Metadata()
    {
        // 只有 studio 也应产出结果（不被"内容为空"判定吞掉）。
        var nfo = MediaNfoReader.Parse("<movie><studio>Prestige</studio></movie>");
        await Assert.That(nfo).IsNotNull();
    }

    // ------------------------------------------------------------------
    // CodeMetadataProvider
    // ------------------------------------------------------------------

    [Test]
    public async Task CodeProvider_Search_Parses_Code_From_Title()
    {
        var provider = BuildProvider(FakeHttp.Fail(), new());
        var results = await provider.SearchAsync("[MIDE-883] whatever", null, MediaLibraryType.Movie, "zh-CN");
        await Assert.That(results).HasCount().EqualTo(1);
        await Assert.That(results[0].Id).IsEqualTo("MIDE-883");

        var none = await provider.SearchAsync("Random Movie", null, MediaLibraryType.Movie, "zh-CN");
        await Assert.That(none).HasCount().EqualTo(0);
    }

    [Test]
    public async Task CodeProvider_Configured_By_Default_Sources_Unless_Disabled()
    {
        // 内置来源（默认 r18 + 两家索引站）开箱可用：不再依赖手工填 API 模板。
        var provider = BuildProvider(FakeHttp.Fail(), new());
        await Assert.That(await provider.IsConfiguredAsync()).IsTrue();

        // 显式写 none 才能把内置来源全关掉（此时没配自定义 API 就真的不可用）。
        var disabled = BuildProvider(FakeHttp.Fail(), new Dictionary<string, string>
        {
            [CodeSourceKeys.Enabled] = "none",
        });
        await Assert.That(await disabled.IsConfiguredAsync()).IsFalse();

        // 自定义 API 一旦配置就参与，且不受启用列表约束。
        var custom = BuildProvider(FakeHttp.Fail(), new Dictionary<string, string>
        {
            [CodeSourceKeys.Enabled] = "none",
            [CodeMetadataProvider.ApiUrlSetting] = "https://example.com/api/{code}",
        });
        await Assert.That(await custom.IsConfiguredAsync()).IsTrue();
    }

    [Test]
    public async Task CodeProvider_Get_Maps_Loose_Json()
    {
        var json = """
            {
              "title": "Sample Title",
              "original_title": "サンプル",
              "year": "2023-05-01",
              "overview": "plot text",
              "rating": 4.5,
              "studio": "Prestige",
              "series": "Collectors",
              "genres": ["Drama", " Action "],
              "poster": "https://img.example.com/p.jpg",
              "actors": [
                { "name": "Alice", "character": "Hero" },
                "Bob"
              ]
            }
            """;
        var provider = BuildProvider(
            FakeHttp.RespondingWith(json, "application/json"),
            new Dictionary<string, string>
            {
                [CodeMetadataProvider.ApiUrlSetting] = "https://example.com/api/{code}",
            });

        var meta = await provider.GetAsync("MIDE-883", MediaLibraryType.Movie, "zh-CN");
        await Assert.That(meta).IsNotNull();
        await Assert.That(meta!.Id).IsEqualTo("MIDE-883");
        await Assert.That(meta.Title).IsEqualTo("Sample Title");
        await Assert.That(meta.OriginalTitle).IsEqualTo("サンプル");
        await Assert.That(meta.Year).IsEqualTo(2023);
        await Assert.That(meta.Rating).IsEqualTo(4.5);
        await Assert.That(meta.Studio).IsEqualTo("Prestige");
        await Assert.That(meta.Series).IsEqualTo("Collectors");
        await Assert.That(meta.PosterPath).IsEqualTo("https://img.example.com/p.jpg");
        await Assert.That(meta.Genres).IsEquivalentTo(["Drama", "Action"]);
        await Assert.That(meta.Persons).HasCount().EqualTo(2);
        await Assert.That(meta.Persons[0].Name).IsEqualTo("Alice");
        await Assert.That(meta.Persons[0].Character).IsEqualTo("Hero");
        await Assert.That(meta.Persons[1].Name).IsEqualTo("Bob");
        await Assert.That(meta.Persons[1].Character).IsNull();
    }

    [Test]
    public async Task CodeProvider_Get_Returns_Null_When_No_Source_Answers()
    {
        // 全部来源都取不到（网络失败 / 站上没有）：返回 null，而不是造一份空元数据。
        var provider = BuildProvider(FakeHttp.Fail(), new());
        await Assert.That(await provider.GetAsync("MIDE-883", MediaLibraryType.Movie, "zh-CN")).IsNull();
    }

    /// <summary>按生产接线方式拼一个 code provider：来源链 + 自定义 API + 三家内置站。</summary>
    private static CodeMetadataProvider BuildProvider(IHttpClientFactory http, Dictionary<string, string> settings)
    {
        var options = new DictOptions(settings);
        ICodeSource[] sources =
        [
            new CustomApiCodeSource(http, options),
            new R18DevSource(http, options),
            new JavBusSource(http, options),
            new JavDbSource(http, options),
            new AvsoxSource(http, options),
        ];
        var chain = new CodeSourceChain(sources, options, NullLogger<CodeSourceChain>.Instance);
        return new CodeMetadataProvider(chain, http);
    }

    /// <summary>字典形态的来源配置（生产环境是设置表）。</summary>
    private sealed class DictOptions(Dictionary<string, string> values) : ICodeSourceOptions
    {
        public Task<string?> GetAsync(string key, CancellationToken ct = default)
            => Task.FromResult(values.TryGetValue(key, out var value) ? value : null);
    }

    // ------------------------------------------------------------------
    // 扫描器：Code 落库与存量回填；片商/系列取或建
    // ------------------------------------------------------------------

    [Test]
    public async Task Scanner_Fills_Code_On_Create_And_Backfills_Existing()
    {
        await using var ctx = BuildContext();
        var scanner = new MediaLibraryScanner(fs: null!);
        var now = DateTimeOffset.UtcNow;

        var discovered = new List<MediaFileCandidate>
        {
            new("/f/media/MIDE-883/movie.mp4", 1, now),
            new("/f/media/Random Movie/movie.mp4", 1, now),
        };
        await scanner.PersistAsync(ctx, 1, "/f/media", MediaLibraryType.Mixed, discovered, now, ct: default);

        var withCode = await ctx.MediaItems.SingleAsync(i => i.DirectoryPath == "/f/media/MIDE-883");
        await Assert.That(withCode.Code).IsEqualTo("MIDE-883");
        var withoutCode = await ctx.MediaItems.SingleAsync(i => i.DirectoryPath == "/f/media/Random Movie");
        await Assert.That(withoutCode.Code).IsNull();

        // 存量回填：模拟番号功能上线前的旧条目（Code 为空），重扫时幂等补上。
        ctx.MediaItems.Add(new MediaItem
        {
            LibraryId = 1,
            Type = MediaLibraryType.Movie,
            Title = "Legacy",
            DirectoryPath = "/f/media/SSIS-007",
            Status = MediaItemStatus.Pending,
            CreatedAt = now,
            UpdatedAt = now,
        });
        await ctx.SaveChangesAsync();

        var legacyScan = new List<MediaFileCandidate> { new("/f/media/SSIS-007/movie.mp4", 1, now) };
        await scanner.PersistAsync(ctx, 1, "/f/media", MediaLibraryType.Mixed, legacyScan, now, ct: default);
        var backfilled = await ctx.MediaItems.SingleAsync(i => i.DirectoryPath == "/f/media/SSIS-007");
        await Assert.That(backfilled.Code).IsEqualTo("SSIS-007");
    }

    [Test]
    public async Task ScanSession_Interrupted_Before_Finalize_Never_Deletes_Untraversed_Files()
    {
        // 断点续跑的核心安全性质：增量落库只"补写已遍历到的"，删除清理必须留到完整
        // 遍历结束。若每批都清理，中断后的重跑会把还没遍历到的文件全部误删。
        await using var ctx = BuildContext();
        var scanner = new MediaLibraryScanner(fs: null!);
        var now = DateTimeOffset.UtcNow;
        const string root = "/f/media";

        // 第一轮：完整扫描，三个条目各一个文件。
        var all = new List<MediaFileCandidate>
        {
            new("/f/media/A-001/movie.mp4", 1, now),
            new("/f/media/B-002/movie.mp4", 2, now),
            new("/f/media/C-003/movie.mp4", 3, now),
        };
        await scanner.PersistAsync(ctx, 1, root, MediaLibraryType.Mixed, all, now, ct: default);
        await Assert.That(await ctx.MediaFiles.CountAsync()).IsEqualTo(3);

        // 第二轮模拟中断：只遍历到 A-001 就先落库，随后进程退出（**不调用** FinalizeAsync）。
        var interrupted = await MediaScanSession.CreateAsync(ctx, fs: null!, 1, root, MediaLibraryType.Mixed);
        await interrupted.FlushAsync([new("/f/media/A-001/movie.mp4", 1, now)], now);

        // B-002 / C-003 的文件记录必须原样保留。
        await Assert.That(await ctx.MediaFiles.CountAsync()).IsEqualTo(3);
        await Assert.That(await ctx.MediaItems.CountAsync()).IsEqualTo(3);

        // 续跑：新一轮把 A/B 遍历完（C 已不在源目录）。
        var resumed = await MediaScanSession.CreateAsync(ctx, fs: null!, 1, root, MediaLibraryType.Mixed);
        await resumed.FlushAsync(
        [
            new("/f/media/A-001/movie.mp4", 1, now),
            new("/f/media/B-002/movie.mp4", 2, now),
        ], now);
        var changes = await resumed.FinalizeAsync(sidecars: null, now);

        // 扫描收尾不再自动移除任何文件或条目（失联判定与确认清理走审查流程）：
        // C 的记录连同未来可能的个人数据原样保留，Removed 恒为 0。
        await Assert.That(changes.Removed).IsEqualTo(0);
        await Assert.That(await ctx.MediaFiles.CountAsync()).IsEqualTo(3);
        await Assert.That(await ctx.MediaItems.CountAsync()).IsEqualTo(3);
    }

    [Test]
    public async Task ScanSession_Flush_Is_Idempotent_Across_Batches()
    {
        // 重跑时同一批文件会被再写一遍：必须按路径判重，不能产生重复的条目/文件记录。
        await using var ctx = BuildContext();
        var scanner = new MediaLibraryScanner(fs: null!);
        var now = DateTimeOffset.UtcNow;
        const string root = "/f/media";

        var batch = new List<MediaFileCandidate>
        {
            new("/f/media/A-001/movie.mp4", 1, now),
            new("/f/media/A-001/extra.mp4", 1, now),
        };
        await scanner.PersistAsync(ctx, 1, root, MediaLibraryType.Mixed, batch, now, ct: default);

        var rerun = await MediaScanSession.CreateAsync(ctx, fs: null!, 1, root, MediaLibraryType.Mixed);
        var (addedAgain, updatedAgain) = await rerun.FlushAsync(batch, now);
        await rerun.FinalizeAsync(sidecars: null, now);

        await Assert.That(addedAgain).IsEqualTo(0);
        await Assert.That(updatedAgain).IsEqualTo(0);
        await Assert.That(await ctx.MediaItems.CountAsync()).IsEqualTo(1);
        await Assert.That(await ctx.MediaFiles.CountAsync()).IsEqualTo(2);
    }

    [Test]
    public async Task TaxonomySync_Resolve_Is_Idempotent_Per_Name()
    {
        await using var ctx = BuildContext();
        var now = DateTimeOffset.UtcNow;

        var studio1 = await MediaTaxonomySync.ResolveStudioAsync(ctx, now, "Prestige", default);
        var studio2 = await MediaTaxonomySync.ResolveStudioAsync(ctx, now, "Prestige", default);
        var other = await MediaTaxonomySync.ResolveStudioAsync(ctx, now, "Other", default);
        await Assert.That(studio1).IsEqualTo(studio2);
        await Assert.That(studio1).IsNotEqualTo(other);
        await Assert.That(await ctx.MediaStudios.CountAsync()).IsEqualTo(2);

        var series1 = await MediaTaxonomySync.ResolveSeriesAsync(ctx, now, "Collectors", default);
        var series2 = await MediaTaxonomySync.ResolveSeriesAsync(ctx, now, "Collectors", default);
        await Assert.That(series1).IsEqualTo(series2);
        await Assert.That(await ctx.MediaSeries.CountAsync()).IsEqualTo(1);
    }

    [Test]
    public async Task Catalog_ListStudios_Counts_Only_Visible_Items()
    {
        await using var ctx = BuildContext();
        var now = DateTimeOffset.UtcNow;
        var studioId = await MediaTaxonomySync.ResolveStudioAsync(ctx, now, "Prestige", default);
        ctx.MediaItems.AddRange(
            new MediaItem
            {
                LibraryId = 1,
                Type = MediaLibraryType.Movie,
                Title = "A",
                StudioId = studioId,
                Status = MediaItemStatus.Matched,
                DirectoryPath = "/f/a",
                CreatedAt = now,
                UpdatedAt = now,
            },
            new MediaItem
            {
                LibraryId = 1,
                Type = MediaLibraryType.Movie,
                Title = "B",
                StudioId = studioId,
                Status = MediaItemStatus.Matched,
                DirectoryPath = "/f/b",
                CreatedAt = now,
                UpdatedAt = now,
            },
            new MediaItem
            {
                LibraryId = 1,
                Type = MediaLibraryType.Movie,
                Title = "C",
                Status = MediaItemStatus.Matched,
                DirectoryPath = "/f/c",
                CreatedAt = now,
                UpdatedAt = now,
            });
        await ctx.SaveChangesAsync();

        var catalog = new MediaCatalogService(ctx, new FakeLibraryService());
        var resp = await catalog.ListStudiosAsync(null, 1, 30, AdminUser);
        await Assert.That(resp.Code).IsEqualTo(200);
        var rows = resp.Data!;
        await Assert.That(rows.Total).IsEqualTo(1);
        await Assert.That(rows.Content[0].Name).IsEqualTo("Prestige");
        await Assert.That(rows.Content[0].ItemCount).IsEqualTo(2);

        var items = await catalog.ListStudioItemsAsync(studioId, 1, 30, AdminUser);
        await Assert.That(items.Data!.Total).IsEqualTo(2);

        var missing = await catalog.ListStudioItemsAsync(999, 1, 30, AdminUser);
        await Assert.That(missing.Code).IsEqualTo(404);
    }

    /// <summary>
    /// 单条片商/系列：详情页靠它取标题，所以「有名字 + 可见条目数」两件事必须一起给。
    /// 「行存在但名下没有条目」返回 200 + 0，与「行不存在」返回 404 要分得清 ——
    /// 前者是合法的空维度（用户可能刚删掉最后一条片子），后者是地址错了。
    /// </summary>
    [Test]
    public async Task Catalog_GetTaxonomy_Returns_Name_With_Visible_Count()
    {
        await using var ctx = BuildContext();
        var now = DateTimeOffset.UtcNow;
        var studioId = await MediaTaxonomySync.ResolveStudioAsync(ctx, now, "Prestige", default);
        var emptyStudioId = await MediaTaxonomySync.ResolveStudioAsync(ctx, now, "Empty Studio", default);
        var seriesId = await MediaTaxonomySync.ResolveSeriesAsync(ctx, now, "Collectors", default);
        ctx.MediaItems.AddRange(
            new MediaItem
            {
                LibraryId = 1,
                Type = MediaLibraryType.Movie,
                Title = "A",
                StudioId = studioId,
                SeriesId = seriesId,
                Status = MediaItemStatus.Matched,
                DirectoryPath = "/f/a",
                CreatedAt = now,
                UpdatedAt = now,
            },
            new MediaItem
            {
                LibraryId = 1,
                Type = MediaLibraryType.Movie,
                Title = "B",
                StudioId = studioId,
                SeriesId = seriesId,
                Status = MediaItemStatus.Matched,
                DirectoryPath = "/f/b",
                CreatedAt = now,
                UpdatedAt = now,
            });
        await ctx.SaveChangesAsync();

        var catalog = new MediaCatalogService(ctx, new FakeLibraryService());

        var studio = await catalog.GetStudioAsync(studioId, AdminUser);
        await Assert.That(studio.Code).IsEqualTo(200);
        await Assert.That(studio.Data!.Id).IsEqualTo(studioId);
        await Assert.That(studio.Data.Name).IsEqualTo("Prestige");
        await Assert.That(studio.Data.ItemCount).IsEqualTo(2);

        var series = await catalog.GetSeriesAsync(seriesId, AdminUser);
        await Assert.That(series.Code).IsEqualTo(200);
        await Assert.That(series.Data!.Name).IsEqualTo("Collectors");
        await Assert.That(series.Data.ItemCount).IsEqualTo(2);

        var empty = await catalog.GetStudioAsync(emptyStudioId, AdminUser);
        await Assert.That(empty.Code).IsEqualTo(200);
        await Assert.That(empty.Data!.Name).IsEqualTo("Empty Studio");
        await Assert.That(empty.Data.ItemCount).IsEqualTo(0);

        var missingStudio = await catalog.GetStudioAsync(999, AdminUser);
        await Assert.That(missingStudio.Code).IsEqualTo(404);
        var missingSeries = await catalog.GetSeriesAsync(999, AdminUser);
        await Assert.That(missingSeries.Code).IsEqualTo(404);
    }

    private static readonly User AdminUser = new() { Id = 1, Username = "admin" };

    private static OpenListDbContext BuildContext()
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var opts = new DbContextOptionsBuilder<OpenListDbContext>()
            .UseSqlite(conn)
            .Options;
        var ctx = new OpenListDbContext(opts, new DatabaseConfig());
        ctx.Database.EnsureCreated();
        return ctx;
    }

    // ------------------------------------------------------------------
    // 测试替身
    // ------------------------------------------------------------------

    /// <summary>ISettingService 假件：按字典返回（缺失的键返回 404），满足 code provider 的设置读取。</summary>
    private sealed class FakeSettings(Dictionary<string, string> values) : ISettingService
    {
        public Task<Resp<List<SettingItem>>> ListAsync(CancellationToken ct = default)
            => Task.FromResult(Resp<List<SettingItem>>.Ok([.. values.Select(kv => new SettingItem { Key = kv.Key, Value = kv.Value })]));

        public Task<Resp<SettingItem>> GetAsync(string key, CancellationToken ct = default)
            => Task.FromResult(values.TryGetValue(key, out var v)
                ? Resp<SettingItem>.Ok(new SettingItem { Key = key, Value = v })
                : Resp<SettingItem>.Fail("not found", RespCodes.NotFound));

        public Task<Resp> SaveAsync(List<SettingItem> items, CancellationToken ct = default) => Task.FromResult(Resp.Ok());
        public Task<Resp> DeleteAsync(string key, CancellationToken ct = default) => Task.FromResult(Resp.Ok());
        public Task<Resp<List<SettingItem>>> DefaultAsync(string? group = null, CancellationToken ct = default)
            => Task.FromResult(Resp<List<SettingItem>>.Ok([]));
        public Task<Resp> ResetTokenAsync(CancellationToken ct = default) => Task.FromResult(Resp.Ok());
        public Task<Resp<Dictionary<string, string>>> GetPublicAsync(CancellationToken ct = default)
            => Task.FromResult(Resp<Dictionary<string, string>>.Ok([]));
        public Task<Resp<string[]>> GetOfflineDownloadToolsAsync(CancellationToken ct = default)
            => Task.FromResult(Resp<string[]>.Ok([]));
        public Task<Resp<string[]>> GetArchiveExtensionsAsync(CancellationToken ct = default)
            => Task.FromResult(Resp<string[]>.Ok([]));
    }

    /// <summary>IHttpClientFactory 假件。</summary>
    private static class FakeHttp
    {
        /// <summary>固定返回一个响应体（每次 CreateClient 都给新的 handler，避免响应对象被复用后失效）。</summary>
        public static IHttpClientFactory RespondingWith(string json, string contentType)
        {
            var content = new StringContent(json, Encoding.UTF8, contentType);
            return new StubFactory(new StubHandler(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content }));
        }

        /// <summary>永远返回 500（用于"未配置/失败"路径，请求不会真的发出）。</summary>
        public static IHttpClientFactory Fail() => new StubFactory(new StubHandler(
            new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError)));

        private sealed class StubFactory(StubHandler handler) : IHttpClientFactory
        {
            public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
        }

        private sealed class StubHandler(HttpResponseMessage response) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(response);
        }
    }

    /// <summary>IMediaLibraryService 假件：仅满足目录聚合服务的库可见性查询（返回一个全可见的管理员库）。</summary>
    private sealed class FakeLibraryService : IMediaLibraryService
    {
        public Task<Resp<MediaLibrary>> CreateAsync(CreateMediaLibraryReq req, User user, CancellationToken ct = default)
            => Task.FromResult(Resp<MediaLibrary>.Fail("not implemented", 500));
        public Task<Resp> UpdateAsync(long id, UpdateMediaLibraryReq req, User user, CancellationToken ct = default)
            => Task.FromResult(Resp.Fail("not implemented", 500));
        public Task<Resp> DeleteAsync(long id, User user, CancellationToken ct = default)
            => Task.FromResult(Resp.Fail("not implemented", 500));
        public Task<Resp<List<MediaLibrary>>> ListAsync(User user, CancellationToken ct = default)
            => Task.FromResult(Resp<List<MediaLibrary>>.Ok([new MediaLibrary { Id = 1, Name = "lib", Path = "/f" }]));
        public Task<Resp<MediaLibrary>> GetAsync(long id, User user, CancellationToken ct = default)
            => Task.FromResult(Resp<MediaLibrary>.Fail("not implemented", 500));
        public Task<Resp<PageResp<MediaItem>>> ListItemsAsync(MediaItemQuery query, User user, CancellationToken ct = default)
            => Task.FromResult(Resp<PageResp<MediaItem>>.Fail("not implemented", 500));
        public Task<Resp<MediaItem>> GetItemAsync(long itemId, User user, CancellationToken ct = default)
            => Task.FromResult(Resp<MediaItem>.Fail("not implemented", 500));
        public Task<Resp<List<MediaFile>>> ListItemFilesAsync(long itemId, User user, CancellationToken ct = default)
            => Task.FromResult(Resp<List<MediaFile>>.Fail("not implemented", 500));
        public bool CanSeeLibrary(User user, MediaLibrary library) => true;
        public bool CanSeeItem(User user, MediaItem item) => true;
        public Task<bool> CanSeeItemAsync(User user, MediaItem item, CancellationToken ct = default) => Task.FromResult(CanSeeItem(user, item));
        public Task<Resp<MediaFile>> SetFileScrapeEnabledAsync(long itemId, long fileId, bool enabled, User user, CancellationToken ct = default)
            => Task.FromResult(Resp<MediaFile>.Fail("not implemented", 500));
    }
}
