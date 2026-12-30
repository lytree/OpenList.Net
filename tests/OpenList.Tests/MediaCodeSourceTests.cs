using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using OpenList.Media.Providers.Code;

namespace OpenList.Tests;

/// <summary>
/// 番号来源链：形态分类、详情页解析、按类别选源、交叉印证的置信度。
/// 全部走假 HTTP —— 不打真实站点，也不依赖任何公网可达性。
/// </summary>
public class MediaCodeSourceTests
{
    // ------------------------------------------------------------------
    // 形态分类（决定问哪些站）
    // ------------------------------------------------------------------

    [Test]
    public async Task Classify_Separates_Censored_Amateur_Uncensored_Fc2_Korean()
    {
        await Assert.That(CodeClassifier.Classify("MIDE-883")).IsEqualTo(CodeKind.Censored);
        await Assert.That(CodeClassifier.Classify("SSIS-001")).IsEqualTo(CodeKind.Censored);
        await Assert.That(CodeClassifier.Classify("ABP-123")).IsEqualTo(CodeKind.Censored);

        await Assert.That(CodeClassifier.Classify("SIRO-4321")).IsEqualTo(CodeKind.Amateur);
        await Assert.That(CodeClassifier.Classify("300MIUM-1239")).IsEqualTo(CodeKind.Amateur);
        await Assert.That(CodeClassifier.Classify("LUXU-688")).IsEqualTo(CodeKind.Amateur);

        await Assert.That(CodeClassifier.Classify("HEYZO-1380")).IsEqualTo(CodeKind.Uncensored);
        await Assert.That(CodeClassifier.Classify("123123-001")).IsEqualTo(CodeKind.Uncensored);

        await Assert.That(CodeClassifier.Classify("FC2-PPV-3312576")).IsEqualTo(CodeKind.Fc2);
        await Assert.That(CodeClassifier.Classify("FC2-43768")).IsEqualTo(CodeKind.Fc2);

        await Assert.That(CodeClassifier.Classify("MIB-1234")).IsEqualTo(CodeKind.Korean);
        await Assert.That(CodeClassifier.Classify("hello")).IsEqualTo(CodeKind.Unknown);
        await Assert.That(CodeClassifier.Classify(null)).IsEqualTo(CodeKind.Unknown);
    }

    [Test]
    public async Task Classify_Uses_Hints_For_Amateur_Other_And_Unsure()
    {
        // 三位数字前缀的同一个号（259XYZ-688）在文件名里：XYZ-688 是素人。
        await Assert.That(CodeClassifier.Classify("XYZ-688", ["259XYZ-688.mp4"]))
            .IsEqualTo(CodeKind.Amateur);
        // 国产体系标记：认得出形态，但没有内置来源。
        await Assert.That(CodeClassifier.Classify("TZ-105", ["/media/国产/兔子先生TZ-105.mp4"]))
            .IsEqualTo(CodeKind.Other);
        // 欧美片站写法（站名 + 演员名连写）。
        await Assert.That(CodeClassifier.Classify("GFE-180", ["wankzvr-elena-koshka-GFE-180_180x180_3dh_LR.mp4"]))
            .IsEqualTo(CodeKind.Other);
        // 证据里写得出完整番号：就是有码。
        await Assert.That(CodeClassifier.Classify("SSIS-001", ["SSIS-001 Sample Title.mp4"]))
            .IsEqualTo(CodeKind.Censored);
        // 证据里有字母段却找不到完整写法：文件名被读错了号。
        await Assert.That(CodeClassifier.Classify("UWFR-085", ["UWFr85dczsVeysGg.mp4"]))
            .IsEqualTo(CodeKind.Unsure);
        // 证据里压根没有字母段的（号来自 NFO / 条目记录）不算读错号。
        await Assert.That(CodeClassifier.Classify("SSIS-001", ["/movies/new folder/1.mp4"]))
            .IsEqualTo(CodeKind.Censored);
    }

    // ------------------------------------------------------------------
    // 详情页 → 「标签: 值」文本
    // ------------------------------------------------------------------

    [Test]
    public async Task PageText_Flattens_Two_Markup_Styles_Into_Label_Lines()
    {
        const string html = """
            <div><p><span class="header">發行日期:</span> 2021-02-19</p></div>
            <div class="panel-block"><strong>番號:</strong><span class="value">SSIS-001</span></div>
            """;
        var text = CodePage.ToText(html);

        await Assert.That(text.Split('\n', StringSplitOptions.RemoveEmptyEntries)).IsEquivalentTo(
            ["發行日期: 2021-02-19", "番號: SSIS-001"]);
        await Assert.That(CodePage.LabelValue(text, "番號")).IsEqualTo("SSIS-001");
        await Assert.That(CodePage.LabelValue(text, "不存在的标签")).IsNull();
    }

    [Test]
    public async Task PageText_Year_And_Leading_Number()
    {
        await Assert.That(CodePage.YearOf("2021-02-19")).IsEqualTo(2021);
        await Assert.That(CodePage.YearOf("2021年2月19日")).IsEqualTo(2021);
        await Assert.That(CodePage.YearOf("20")).IsNull();
        await Assert.That(CodePage.LeadingNumber("4.35分, 由123人評分")).IsEqualTo(4.35);
    }

    // ------------------------------------------------------------------
    // 各来源的解析
    // ------------------------------------------------------------------

    [Test]
    public async Task R18_Maps_Official_Json()
    {
        const string json = """
            {
              "actresses": [{"name": "Tsukasa Aoi"}, {"name": "Sayaka Otoshiro"}],
              "categories": [{"name": "Drama"}, {"name": "Minimal Mosaic"}],
              "images": {"jacket_image": {"large": "https://pics.dmm.co.jp/digital/video/ssis00001/ssis00001pl.jpg"}},
              "label": {"name": "S1 NO.1 STYLE"},
              "maker": {"name": "S1 NO.1 STYLE"},
              "release_date": "2021-02-19",
              "runtime_minutes": 147,
              "series": {"name": "Collectors"},
              "title": "Sample Title"
            }
            """;
        var http = new StubHttp(_ => Html(json, "application/json"));
        var source = new R18DevSource(http, new DictOptions(new()));

        var result = await source.LookupAsync(new CodeLookup("SSIS-001", CodeKind.Censored));

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Title).IsEqualTo("Sample Title");
        await Assert.That(result.Studio).IsEqualTo("S1 NO.1 STYLE");
        await Assert.That(result.Series).IsEqualTo("Collectors");
        await Assert.That(result.Year).IsEqualTo(2021);
        await Assert.That(result.PosterUrl).IsEqualTo("https://pics.dmm.co.jp/digital/video/ssis00001/ssis00001pl.jpg");
        await Assert.That(result.Actresses).IsEquivalentTo(["Tsukasa Aoi", "Sayaka Otoshiro"]);
        await Assert.That(result.Genres).IsEquivalentTo(["Drama", "Minimal Mosaic"]);
    }

    [Test]
    public async Task JavBus_Parses_Detail_Page()
    {
        var http = new StubHttp(_ => Html(JavBusPage));
        var source = new JavBusSource(http, new DictOptions(new()));

        var result = await source.LookupAsync(new CodeLookup("SSIS-001", CodeKind.Censored));

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Title).IsEqualTo("Sample Title");
        await Assert.That(result.Studio).IsEqualTo("S1 NO.1 STYLE");
        await Assert.That(result.Series).IsEqualTo("Collectors");
        await Assert.That(result.Year).IsEqualTo(2021);
        await Assert.That(result.PosterUrl).IsEqualTo("https://www.javbus.com/pics/cover/ssis001_b.jpg");
        await Assert.That(result.Genres).IsEquivalentTo(["巨乳", "單體作品"]);
        await Assert.That(result.Actresses).IsEquivalentTo(["葵つかさ"]);
        // 请求地址必须是 {base}/{code}，否则年龄确认页会顶掉详情页。
        await Assert.That(http.Requests.Single()).IsEqualTo("https://www.javbus.com/SSIS-001");
    }

    [Test]
    public async Task Absolute_Keeps_Root_Relative_Url_On_Site_Origin()
    {
        // 站点根相对地址在 Unix 上会被 Uri 当成绝对 file 路径，绝不能放行成 file:///pics/..。
        await Assert.That(CodeHttp.Absolute("/pics/cover/ssis001_b.jpg", "https://www.javbus.com"))
            .IsEqualTo("https://www.javbus.com/pics/cover/ssis001_b.jpg");
        await Assert.That(CodeHttp.Absolute("pics/cover/a.jpg", "https://www.javbus.com"))
            .IsEqualTo("https://www.javbus.com/pics/cover/a.jpg");
        await Assert.That(CodeHttp.Absolute("//cdn.example.com/a.jpg", "https://www.javbus.com"))
            .IsEqualTo("https://cdn.example.com/a.jpg");
        await Assert.That(CodeHttp.Absolute("https://pics.dmm.co.jp/a.jpg", "https://www.javbus.com"))
            .IsEqualTo("https://pics.dmm.co.jp/a.jpg");
    }

    [Test]
    public async Task JavBus_Uses_Configured_Base_Url_And_Cookie()
    {
        var http = new StubHttp(_ => Html(JavBusPage));
        var source = new JavBusSource(http, new DictOptions(new()
        {
            [CodeSourceKeys.BaseUrl("javbus")] = "https://mirror.example.com",
            [CodeSourceKeys.Cookie("javbus")] = "existmag=mag; age=verified",
        }));

        await source.LookupAsync(new CodeLookup("SSIS-001", CodeKind.Censored));

        await Assert.That(http.Requests.Single()).IsEqualTo("https://mirror.example.com/SSIS-001");
        await Assert.That(http.LastCookie).Contains("existmag=mag");
    }

    [Test]
    public async Task JavDb_Searches_Then_Loads_Detail()
    {
        var http = new StubHttp(request => request.RequestUri!.AbsolutePath switch
        {
            "/search" => Html(JavDbSearchPage),
            "/v/AbC123" => Html(JavDbDetailPage),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var source = new JavDbSource(http, new DictOptions(new()));

        var result = await source.LookupAsync(new CodeLookup("SSIS-001", CodeKind.Censored));

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Title).IsEqualTo("Sample Title");
        await Assert.That(result.Studio).IsEqualTo("S1 NO.1 STYLE");
        await Assert.That(result.Year).IsEqualTo(2021);
        await Assert.That(result.Rating).IsEqualTo(4.35);
        await Assert.That(result.Genres).IsEquivalentTo(["巨乳", "單體作品"]);
        await Assert.That(result.Actresses).IsEquivalentTo(["葵つかさ"]);
        await Assert.That(http.Requests).Count().IsEqualTo(2);
    }

    [Test]
    public async Task JavDb_Ignores_Search_Hits_For_Other_Codes()
    {
        // 搜索结果里先冒出同系列的另一部：番号对不上就不能进详情。
        var http = new StubHttp(_ => Html("""
            <a href="/v/Other1" class="box" title="SSIS-999 Unrelated">SSIS-999 Unrelated</a>
            """));
        var source = new JavDbSource(http, new DictOptions(new()));

        var result = await source.LookupAsync(new CodeLookup("SSIS-001", CodeKind.Censored));

        await Assert.That(result).IsNull();
        await Assert.That(http.Requests).Count().IsEqualTo(1);
    }

    [Test]
    public async Task JavDb_Falls_Back_To_Search_Card_When_Detail_Requires_Login()
    {
        // FC2 详情页对未登录访客 302 到 /login，搜索页却能用：
        // 卡片上的标题/封面/日期/评分必须带出来，而不是当成「站上没有」。
        var http = new StubHttp(request => request.RequestUri!.AbsolutePath switch
        {
            "/search" => Html(JavDbFc2SearchPage),
            "/v/Fc2Card" => Html(JavDbLoginWallPage),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var source = new JavDbSource(http, new DictOptions(new()));

        var result = await source.LookupAsync(new CodeLookup("FC2-PPV-5003435", CodeKind.Fc2));

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Title).IsEqualTo("Sample Fc2 Title");
        await Assert.That(result.PosterUrl).IsEqualTo("https://c0.jdbstatic.com/covers/ab/abcd.jpg");
        await Assert.That(result.ReleaseDate).IsEqualTo("2019-05-24");
        await Assert.That(result.Year).IsEqualTo(2019);
        await Assert.That(result.Rating).IsEqualTo(4.1);
        // 只发搜索 + 详情两个请求：卡片兜底不是「再查一次」。
        await Assert.That(http.Requests).Count().IsEqualTo(2);
    }

    [Test]
    public async Task JavDb_Matches_Fc2_Card_That_Omits_Ppv_Segment()
    {
        var http = new StubHttp(request => request.RequestUri!.AbsolutePath switch
        {
            "/search" => Html(JavDbFc2SearchPage),
            "/v/Fc2Card" => Html(JavDbLoginWallPage),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var source = new JavDbSource(http, new DictOptions(new()));

        // 站上把 FC2-PPV-5003435 写成 FC2-5003435，数字段一致就算同一部。
        var result = await source.LookupAsync(new CodeLookup("FC2-5003435", CodeKind.Fc2));

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Title).IsEqualTo("Sample Fc2 Title");
    }

    [Test]
    public async Task JavDb_Rejects_Fc2_Card_With_Different_Digits()
    {
        // 数字段不同 = 另一部片：FC2-453062 不能当成 FC2-PPV-4530624。
        var http = new StubHttp(request => request.RequestUri!.AbsolutePath switch
        {
            "/search" => Html(JavDbFc2SearchPage),
            "/v/Fc2Card" => Html(JavDbLoginWallPage),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var source = new JavDbSource(http, new DictOptions(new()));

        var result = await source.LookupAsync(new CodeLookup("FC2-PPV-4530624", CodeKind.Fc2));

        await Assert.That(result).IsNull();
        await Assert.That(http.Requests).Count().IsEqualTo(1);
    }

    // ------------------------------------------------------------------
    // 来源链：顺序、停法、置信度
    // ------------------------------------------------------------------

    [Test]
    public async Task Chain_Asks_R18_First_And_Stops_When_Complete()
    {
        var http = new StubHttp(request => request.RequestUri!.Host switch
        {
            "r18.dev" => Html(R18CompleteJson, "application/json"),
            "www.javbus.com" => Html(JavBusPage),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var chain = BuildChain(http, new());

        var outcome = await chain.LookupAsync("SSIS-001");

        await Assert.That(outcome).IsNotNull();
        await Assert.That(outcome!.Sources).IsEquivalentTo(["r18"]);
        // r18 已经给全了四项，索引站一个请求都不该发。
        await Assert.That(http.Requests).Count().IsEqualTo(1);
        // 官方 JSON 单源 → 次可信（0.85，高于复核阈值 0.75）。
        await Assert.That(outcome.Confidence).IsEqualTo(0.85);
    }

    [Test]
    public async Task Chain_Community_Only_Source_Lands_In_Review()
    {
        // 只有一家社区索引站（JavDB）给结果：0.65 < 0.75，进复核/候选队列。
        var http = new StubHttp(request => request.RequestUri!.AbsolutePath switch
        {
            "/search" => Html(JavDbSearchPage),
            "/v/AbC123" => Html(JavDbDetailPage),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var chain = BuildChain(http, new()
        {
            [CodeSourceKeys.Enabled] = "javdb",
        });

        var outcome = await chain.LookupAsync("SSIS-001");

        await Assert.That(outcome).IsNotNull();
        await Assert.That(outcome!.Confidence).IsEqualTo(0.65);
        await Assert.That(outcome.Confidence).IsLessThan(0.75);
    }

    [Test]
    public async Task Chain_JavBus_Is_Fallback_And_Not_Evidence()
    {
        // JavBus 是兜底来源：只有它作答时置信度压到复核线以下，不能算「确认」。
        var http = new StubHttp(request => request.RequestUri!.Host switch
        {
            "www.javbus.com" => Html(JavBusPage),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var chain = BuildChain(http, new()
        {
            [CodeSourceKeys.Enabled] = "javbus",
        });

        var outcome = await chain.LookupAsync("SSIS-001");

        await Assert.That(outcome).IsNotNull();
        await Assert.That(outcome!.Confidence).IsEqualTo(0.5);
        await Assert.That(outcome.Confidence).IsLessThan(0.75);
    }

    [Test]
    public async Task Chain_Community_Stage_Asks_Whole_Stage()
    {
        // 素人链：社区档 [javbus, javdb] 整档一起问，即使 JavBus 已经给全也不逐家短路。
        var http = new StubHttp(request => request.RequestUri!.Host switch
        {
            "www.javbus.com" => Html(JavBusPage),
            "javdb.com" => request.RequestUri.AbsolutePath.StartsWith("/search", StringComparison.Ordinal)
                ? Html(JavDbSearchPage.Replace("SSIS-001", "SIRO-4321", StringComparison.Ordinal))
                : Html(JavDbDetailPage.Replace("SSIS-001", "SIRO-4321", StringComparison.Ordinal)),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var chain = BuildChain(http, new()
        {
            [CodeSourceKeys.Enabled] = "javbus,javdb",
        });

        var outcome = await chain.LookupAsync("SIRO-4321");

        await Assert.That(outcome).IsNotNull();
        await Assert.That(outcome!.Sources).IsEquivalentTo(["javbus", "javdb"]);
        // JavBus 是兜底来源不算证据：只有社区站 JavDB 一家作答 → 0.65（落到候选/复核）。
        await Assert.That(outcome.Confidence).IsEqualTo(0.65);
        await Assert.That(http.Requests.Any(r => r.Contains("javbus.com", StringComparison.Ordinal))).IsTrue();
        await Assert.That(http.Requests.Any(r => r.Contains("javdb.com", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task Chain_Two_Sources_Agreeing_Raises_Confidence()
    {
        var http = new StubHttp(request => request.RequestUri!.Host switch
        {
            "r18.dev" => Html(R18Json, "application/json"),
            // r18 缺演员，逼它继续往下问社区档（javbus + javdb 整档都问）。
            "www.javbus.com" => Html(JavBusPage),
            "javdb.com" => request.RequestUri.AbsolutePath.StartsWith("/search", StringComparison.Ordinal)
                ? Html(JavDbSearchPage)
                : Html(JavDbDetailPage),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var chain = BuildChain(http, new());

        // r18 结果里没有演员 → 必填标量不齐 → 社区档整档问完；两家标题一致 → 0.95。
        var outcome = await chain.LookupAsync("SSIS-001");

        await Assert.That(outcome).IsNotNull();
        await Assert.That(outcome!.Sources.Contains("javdb")).IsTrue();
        await Assert.That(outcome.Confidence).IsEqualTo(0.95);
        await Assert.That(outcome.Merged.Actresses).IsEquivalentTo(["葵つかさ"]);
    }

    [Test]
    public async Task Chain_Official_Incomplete_Continues_To_Community_Stage()
    {
        // 官方档缺发行日 → 必填标量不齐 → 继续问社区档。
        const string r18NoDate = """
            {
              "actresses": [{"name": "葵つかさ"}],
              "categories": [{"name": "Drama"}],
              "images": {"jacket_image": {"large": "https://pics.dmm.co.jp/ssis00001pl.jpg"}},
              "label": {"name": "S1 NO.1 STYLE"},
              "maker": {"name": "S1 NO.1 STYLE"},
              "series": {"name": "Collectors"},
              "title": "Sample Title"
            }
            """;
        var http = new StubHttp(request => request.RequestUri!.Host switch
        {
            "r18.dev" => Html(r18NoDate, "application/json"),
            "www.javbus.com" => Html(JavBusPage),
            "javdb.com" => request.RequestUri.AbsolutePath.StartsWith("/search", StringComparison.Ordinal)
                ? Html(JavDbSearchPage)
                : Html(JavDbDetailPage),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var chain = BuildChain(http, new());

        var outcome = await chain.LookupAsync("SSIS-001");

        await Assert.That(outcome).IsNotNull();
        await Assert.That(outcome!.Sources.Contains("javbus")).IsTrue();
        await Assert.That(outcome.Merged.ReleaseDate).IsNotNull();
    }

    [Test]
    public async Task Chain_Miss_Is_Remembered_Per_Source_And_Code()
    {
        // 站方明确答复「没有」：记 7 天 MISS，同一家同一番号不再重问。
        var http = new StubHttp(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var miss = new CodeMissMemory();
        var chain = BuildChain(http, new() { [CodeSourceKeys.Enabled] = "javbus" }, miss);

        var first = await chain.LookupAsync("SSIS-001");
        var second = await chain.LookupAsync("SSIS-001");

        await Assert.That(first).IsNull();
        await Assert.That(second).IsNull();
        await Assert.That(http.Requests.Count).IsEqualTo(1);
        await Assert.That(miss.IsMissed("javbus", "SSIS-001")).IsTrue();
    }

    [Test]
    public async Task Chain_Unavailable_Records_Cooldown_Not_Miss()
    {
        // 403 是「取不到」：只让站点冷却，不记 7 天 MISS；冷却结束后照常重问。
        var time = new MutableTime(new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero));
        var http = new StubHttp(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        var miss = new CodeMissMemory(time);
        var chain = BuildChain(http, new() { [CodeSourceKeys.Enabled] = "javbus" }, miss);

        var first = await chain.LookupAsync("SSIS-001");
        await Assert.That(first).IsNull();
        await Assert.That(http.Requests.Count).IsEqualTo(1);
        await Assert.That(miss.IsMissed("javbus", "SSIS-001")).IsFalse();
        await Assert.That(miss.IsCoolingDown("javbus")).IsTrue();

        // 冷却期内跳过，不发请求。
        await chain.LookupAsync("SSIS-001");
        await Assert.That(http.Requests.Count).IsEqualTo(1);

        // 冷却结束后重问（没有记成 7 天 MISS）。
        time.Advance(CodeSourceKeys.BlockedCooldown + TimeSpan.FromMinutes(1));
        await chain.LookupAsync("SSIS-001");
        await Assert.That(http.Requests.Count).IsEqualTo(2);
    }

    // ------------------------------------------------------------------
    // 新增专源：1pondo（无码官方 JSON）、FC2（官方商品页 JSON-LD）
    // ------------------------------------------------------------------

    [Test]
    public async Task OnePondo_Maps_Official_Json_And_Verifies_MovieId()
    {
        const string json = """
            {
              "MovieID": "112312_478",
              "Title": "Sample OnePondo Title",
              "Desc": "Description text",
              "Release": "2015-09-24",
              "Series": "Sample Series",
              "Duration": 3720,
              "ActressesJa": ["女優甲", "女優乙"],
              "ActressesEn": ["Actress A", "Actress B"],
              "UCNAME": ["巨乳", "單體作品"],
              "ThumbUltra": "https://sample.1pondo.tv/112312_478/str.jpg"
            }
            """;
        var http = new StubHttp(_ => Html(json, "application/json"));
        var source = new OnePondoSource(http, new DictOptions(new()));

        var result = await source.LookupAsync(new CodeLookup("112312-478", CodeKind.Uncensored));

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Title).IsEqualTo("Sample OnePondo Title");
        await Assert.That(result.Overview).IsEqualTo("Description text");
        await Assert.That(result.Studio).IsEqualTo("一本道");
        await Assert.That(result.Series).IsEqualTo("Sample Series");
        await Assert.That(result.ReleaseDate).IsEqualTo("2015-09-24");
        await Assert.That(result.Year).IsEqualTo(2015);
        await Assert.That(result.PosterUrl).IsEqualTo("https://sample.1pondo.tv/112312_478/str.jpg");
        await Assert.That(result.Actresses).IsEquivalentTo(["女優甲", "女優乙"]);
        await Assert.That(result.Genres).IsEquivalentTo(["巨乳", "單體作品"]);
        await Assert.That(http.Requests.Single())
            .IsEqualTo("https://www.1pondo.tv/dyn/phpauto/movie_details/movie_id/112312_478.json");

        // 另一家同形日期番号问到这里：返回的 MovieID 对不上 → 不能把别的片当命中。
        var mismatch = await source.LookupAsync(new CodeLookup("040221-001", CodeKind.Uncensored));
        await Assert.That(mismatch).IsNull();
    }

    [Test]
    public async Task Fc2_Maps_Product_JsonLd()
    {
        var http = new StubHttp(_ => Html(Fc2ArticlePage));
        var source = new Fc2Source(http, new DictOptions(new()));

        var result = await source.LookupAsync(new CodeLookup("FC2-PPV-3312576", CodeKind.Fc2));

        await Assert.That(result).IsNotNull();
        await Assert.That(result!.Title).IsEqualTo("Sample FC2 Title");
        await Assert.That(result.Studio).IsEqualTo("FC2-PPV");
        await Assert.That(result.Publisher).IsEqualTo("Sample Seller");
        await Assert.That(result.ReleaseDate).IsEqualTo("2021-02-19");
        await Assert.That(result.Year).IsEqualTo(2021);
        // 缩略图包装地址还原成存储原件。
        await Assert.That(result.PosterUrl).IsEqualTo("https://storage92000.contents.fc2.com/file/a.jpg");
        await Assert.That(result.Genres).IsEquivalentTo(["素人", "ハメ撮り"]);
        await Assert.That(http.Requests.Single())
            .IsEqualTo("https://adult.contents.fc2.com/article/3312576/");
    }

    [Test]
    public async Task Fc2_Ignores_Segmented_Code_And_Mismatched_Sku()
    {
        var http = new StubHttp(_ => Html(Fc2ArticlePage));
        var source = new Fc2Source(http, new DictOptions(new()));

        // 带分段后缀（FC2-PPV-3312576-1）认不出商品号，一处都不问。
        await Assert.That(await source.LookupAsync(new CodeLookup("FC2-PPV-3312576-1", CodeKind.Fc2))).IsNull();
        await Assert.That(http.Requests.Count).IsEqualTo(0);

        // 商品号复用给别的投稿：sku 对不上 → 不能当命中。
        var other = new Fc2Source(new StubHttp(_ => Html(Fc2ArticlePage)), new DictOptions(new()));
        await Assert.That(await other.LookupAsync(new CodeLookup("FC2-PPV-9999999", CodeKind.Fc2))).IsNull();
    }

    [Test]
    public async Task Chain_Korean_Mib_Asks_Nobody()
    {
        var http = new StubHttp(_ => Html(JavBusPage));
        var chain = BuildChain(http, new());

        var outcome = await chain.LookupAsync("MIB-1234");

        await Assert.That(outcome).IsNull();
        await Assert.That(http.Requests).Count().IsEqualTo(0);
    }

    [Test]
    public async Task Chain_Other_And_Unknown_Ask_Nobody()
    {
        // 国产体系（TZ-105 带「国产」标记）与认不出的番号：一家都不问。
        var http = new StubHttp(_ => Html(JavBusPage));
        var chain = BuildChain(http, new());

        await Assert.That(await chain.LookupAsync("TZ-105", ["/media/国产/兔子先生TZ-105.mp4"])).IsNull();
        await Assert.That(await chain.LookupAsync("hello")).IsNull();
        await Assert.That(http.Requests).Count().IsEqualTo(0);
    }

    [Test]
    public async Task Chain_Unsure_Asks_Community_Only()
    {
        // 读错号的番号（UWFr85dczsVeysGg.mp4 读成 UWFR-085）：只问综合索引一档，不碰官方源。
        var http = new StubHttp(request => request.RequestUri!.Host switch
        {
            "r18.dev" => Html(R18CompleteJson, "application/json"),
            "www.javbus.com" => Html(JavBusPage),
            "javdb.com" => request.RequestUri.AbsolutePath.StartsWith("/search", StringComparison.Ordinal)
                ? Html(JavDbSearchPage.Replace("SSIS-001", "UWFR-085", StringComparison.Ordinal))
                : Html(JavDbDetailPage.Replace("SSIS-001", "UWFR-085", StringComparison.Ordinal)),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var chain = BuildChain(http, new());

        var outcome = await chain.LookupAsync("UWFR-085", ["UWFr85dczsVeysGg.mp4"]);

        await Assert.That(outcome).IsNotNull();
        await Assert.That(http.Requests.All(r => !r.Contains("r18.dev", StringComparison.Ordinal))).IsTrue();
        await Assert.That(http.Requests.Any(r => r.Contains("javbus.com", StringComparison.Ordinal))).IsTrue();
        await Assert.That(http.Requests.Any(r => r.Contains("javdb.com", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task Chain_Uncensored_Asks_OnePondo_Only_With_Studio_Hint()
    {
        const string json = """
            {
              "MovieID": "112312_478",
              "Title": "Sample OnePondo Title",
              "Release": "2015-09-24",
              "ActressesJa": ["女優甲"],
              "UCNAME": ["巨乳"],
              "ThumbUltra": "https://sample.1pondo.tv/112312_478/str.jpg"
            }
            """;
        var http = new StubHttp(request => request.RequestUri!.Host switch
        {
            "www.1pondo.tv" => Html(json, "application/json"),
            "www.javbus.com" => Html(JavBusPage),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var chain = BuildChain(http, new());

        // 没有一本道线索：不问官方 JSON，直接落到综合索引。
        await chain.LookupAsync("112312-478");
        await Assert.That(http.Requests.Any(r => r.Contains("1pondo.tv", StringComparison.Ordinal))).IsFalse();

        // 路径写着「一本道」：官方 JSON 补齐必填标量后短路，索引站一个都不问。
        var before = http.Requests.Count;
        var outcome = await chain.LookupAsync("112312-478", ["/media/一本道/112312_478.mp4"]);
        await Assert.That(outcome).IsNotNull();
        await Assert.That(outcome!.Sources).IsEquivalentTo(["1pondo"]);
        await Assert.That(outcome.Confidence).IsEqualTo(0.85);
        await Assert.That(http.Requests.Skip(before).All(r => r.Contains("1pondo.tv", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task Chain_Fc2_Only_Asks_JavDb()
    {
        var http = new StubHttp(request => request.RequestUri!.Host switch
        {
            "javdb.com" => request.RequestUri.AbsolutePath.StartsWith("/search", StringComparison.Ordinal)
                ? Html(Fc2SearchPage)
                : Html(JavDbDetailPage),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var chain = BuildChain(http, new());

        var outcome = await chain.LookupAsync("FC2-PPV-3312576");

        await Assert.That(outcome).IsNotNull();
        await Assert.That(outcome!.Sources).IsEquivalentTo(["javdb"]);
        await Assert.That(http.Requests.All(r => r.Contains("javdb.com", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task Chain_Disabled_Returns_Nothing()
    {
        var http = new StubHttp(_ => Html(JavBusPage));
        var chain = BuildChain(http, new()
        {
            [CodeSourceKeys.Enabled] = "none",
        });

        await Assert.That(await chain.LookupAsync("SSIS-001")).IsNull();
        await Assert.That(http.Requests).Count().IsEqualTo(0);
    }

    // ------------------------------------------------------------------
    // 夹具与假件
    // ------------------------------------------------------------------

    private static CodeSourceChain BuildChain(
        StubHttp http, Dictionary<string, string> settings, CodeMissMemory? miss = null)
    {
        var options = new DictOptions(settings);
        ICodeSource[] sources =
        [
            new CustomApiCodeSource(http, options),
            new R18DevSource(http, options),
            new OnePondoSource(http, options),
            new Fc2Source(http, options),
            new JavBusSource(http, options),
            new JavDbSource(http, options),
            new AvsoxSource(http, options),
        ];
        return new CodeSourceChain(sources, options, NullLogger<CodeSourceChain>.Instance,
            miss ?? new CodeMissMemory());
    }

    private static HttpResponseMessage Html(string body, string contentType = "text/html")
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, contentType) };

    private const string R18Json = """
        {
          "actresses": [],
          "categories": [{"name": "Drama"}],
          "images": {"jacket_image": {"large": "https://pics.dmm.co.jp/ssis00001pl.jpg"}},
          "label": {"name": "S1 NO.1 STYLE"},
          "maker": {"name": "S1 NO.1 STYLE"},
          "release_date": "2021-02-19",
          "series": {"name": "Collectors"},
          "title": "Sample Title"
        }
        """;

    private const string JavBusPage = """
        <html><head>
        <meta property="og:title" content="SSIS-001 Sample Title - JavBus">
        <meta property="og:image" content="/pics/cover/ssis001_b.jpg">
        </head><body>
        <h3>SSIS-001 Sample Title</h3>
        <a class="bigImage" href="/SSIS-001"><img src="/pics/cover/ssis001.jpg"></a>
        <div class="col-md-3 info">
          <p><span class="header">識別碼:</span> <span style="color:#CC0000;">SSIS-001</span></p>
          <p><span class="header">發行日期:</span> 2021-02-19</p>
          <p><span class="header">長度:</span> 147分鐘</p>
          <p><span class="header">製作商:</span> <a href="/studio/1">S1 NO.1 STYLE</a></p>
          <p><span class="header">發行商:</span> <a href="/label/2">S1</a></p>
          <p><span class="header">系列:</span> <a href="/series/3">Collectors</a></p>
        </div>
        <div class="genre">
          <label><a href="/genre/1">巨乳</a></label>
          <label><a href="/genre/2">單體作品</a></label>
        </div>
        <div id="avatar-waterfall">
          <a class="avatar-box" href="/star/1"><div class="photo-frame"><img src="/pics/a.jpg"></div><span>葵つかさ</span></a>
        </div>
        </body></html>
        """;

    /// <summary>FC2 商品页：Product 在 JSON-LD 里，卖家/标签/販売日在正文 DOM。</summary>
    private const string Fc2ArticlePage = """
        <html><head>
        <script type="application/ld+json">
        {
          "@type": "Product",
          "sku": "3312576",
          "name": "Sample FC2 Title",
          "description": "FC2 description",
          "image": {"url": "https://contents-thumbnail2.fc2.com/w276/storage92000.contents.fc2.com/file/a.jpg"}
        }
        </script>
        </head><body>
        <p class="items_article_info">販売日: 2021/02/19 00:00</p>
        <div class="items_article_headerInfo">
          <a href="/users/abc">Sample Seller</a>
        </div>
        <div class="items_article_TagArea">
          <a href="/tag/1">素人</a>
          <a href="/tag/2">ハメ撮り</a>
        </div>
        </body></html>
        """;

    private const string Fc2SearchPage = """
        <a href="/v/Fc2Abc" class="box" title="FC2-PPV-3312576">FC2-PPV-3312576</a>
        """;

    /// <summary>真实搜素结果卡片的形状（JavDB 把 FC2-PPV-5003435 写成 FC2-5003435）。</summary>
    private const string JavDbFc2SearchPage = """
        <div class="movie-list h cols-4 vcols-8">
        <div class="item">
        <a href="/v/Fc2Card" class="box" title="Sample Fc2 Title">
        <div class="cover ">
        <img loading="lazy" src="https://c0.jdbstatic.com/covers/ab/abcd.jpg" />
        </div>
        <div class="video-title"><strong>FC2-5003435</strong> Sample Fc2 Title</div>
        <div class="score">
        <span class="value"><span class="score-stars"><i class="icon-star"></i><i class="icon-star"></i><i class="icon-star"></i><i class="icon-star"></i><i class="icon-star gray"></i></span>
        &nbsp;
        4.1分, 由12人評價</span>
        </div>
        <div class="meta">
        2019-05-24
        </div>
        <div class="tags has-addons">
        <span class="tag is-success">含磁鏈</span>
        </div>
        </a>
        </div>
        </div>
        """;

    /// <summary>登录页：与普通页面共用 auth 弹层，但 page-value 是 true（详情页被 302 到这里）。</summary>
    private const string JavDbLoginWallPage = """
        <html><body>
        <div class="auth-panel" data-auth-page-value="true" data-auth-view-value="signin"></div>
        </body></html>
        """;

    private const string JavDbSearchPage = """
        <div class="movie-list">
          <a href="/v/AbC123" class="box" title="SSIS-001 Sample Title">SSIS-001 Sample Title</a>
        </div>
        """;

    private const string R18CompleteJson = """
        {
          "actresses": [{"name": "葵つかさ"}],
          "categories": [{"name": "Drama"}],
          "images": {"jacket_image": {"large": "https://pics.dmm.co.jp/ssis00001pl.jpg"}},
          "label": {"name": "S1 NO.1 STYLE"},
          "maker": {"name": "S1 NO.1 STYLE"},
          "release_date": "2021-02-19",
          "series": {"name": "Collectors"},
          "title": "Sample Title"
        }
        """;

    private const string JavDbDetailPage = """
        <html><head>
        <meta property="og:image" content="https://c0.jdbstatic.com/covers/ss/ssis001.jpg">
        </head><body>
        <h2 class="title is-4"><strong>SSIS-001 Sample Title</strong></h2>
        <nav class="panel movie-panel-info">
          <div class="panel-block"><strong>番號:</strong><span class="value">SSIS-001</span></div>
          <div class="panel-block"><strong>日期:</strong><span class="value">2021-02-19</span></div>
          <div class="panel-block"><strong>片商:</strong><span class="value"><a href="/studios/1">S1 NO.1 STYLE</a></span></div>
          <div class="panel-block"><strong>發行商:</strong><span class="value"><a href="/labels/2">S1</a></span></div>
          <div class="panel-block"><strong>系列:</strong><span class="value"><a href="/series/3">Collectors</a></span></div>
          <div class="panel-block"><strong>類別:</strong><span class="value"><a href="/tags?c1=1">巨乳</a><a href="/tags?c1=2">單體作品</a></span></div>
          <div class="panel-block"><strong>演員:</strong><span class="value"><a href="/actors/abc">葵つかさ</a></span></div>
          <div class="panel-block"><strong>評分:</strong><span class="value">4.35分, 由123人評分</span></div>
        </nav>
        </body></html>
        """;

    /// <summary>按请求分发的假 HttpClientFactory，顺便把请求地址与 Cookie 记下来给断言用。</summary>
    private sealed class StubHttp(Func<HttpRequestMessage, HttpResponseMessage> responder) : IHttpClientFactory
    {
        public List<string> Requests { get; } = [];
        public string? LastCookie { get; private set; }

        public HttpClient CreateClient(string name) => new(new Handler(this, responder), disposeHandler: false);

        private sealed class Handler(StubHttp owner, Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                owner.Requests.Add(request.RequestUri!.ToString());
                if (request.Headers.TryGetValues("Cookie", out var cookies)) owner.LastCookie = string.Join("; ", cookies);
                return Task.FromResult(responder(request));
            }
        }
    }

    private sealed class DictOptions(Dictionary<string, string> values) : ICodeSourceOptions
    {
        public Task<string?> GetAsync(string key, CancellationToken ct = default)
            => Task.FromResult(values.TryGetValue(key, out var value) ? value : null);
    }

    /// <summary>可手动前进的时钟（冷却/MISS 过期测试用）。</summary>
    private sealed class MutableTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
