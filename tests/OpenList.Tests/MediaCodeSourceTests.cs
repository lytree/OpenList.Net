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
        await Assert.That(CodeClassifier.Classify("hello")).IsEqualTo(CodeKind.Other);
        await Assert.That(CodeClassifier.Classify(null)).IsEqualTo(CodeKind.Other);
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
        // 只有一家社区索引站给结果：0.65 < 0.75，管理台的「人工复核」能捞出来。
        await Assert.That(outcome!.Confidence).IsEqualTo(0.65);
        await Assert.That(outcome.Confidence).IsLessThan(0.75);
    }

    [Test]
    public async Task Chain_Two_Sources_Agreeing_Raises_Confidence()
    {
        var http = new StubHttp(request => request.RequestUri!.Host switch
        {
            "r18.dev" => Html(R18Json, "application/json"),
            // 让 JavBus 也答同一部（标题一致），但 r18 缺演员，逼它继续往下问。
            "www.javbus.com" => Html(JavBusPage),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        var chain = BuildChain(http, new());

        // r18 结果里没有演员 → 不完整 → 继续问 JavBus，两家标题一致 → 0.95。
        var outcome = await chain.LookupAsync("SSIS-001");

        await Assert.That(outcome).IsNotNull();
        await Assert.That(outcome!.Sources).IsEquivalentTo(["r18", "javbus"]);
        await Assert.That(outcome.Confidence).IsEqualTo(0.95);
        await Assert.That(outcome.Merged.Actresses).IsEquivalentTo(["葵つかさ"]);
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

    private static CodeSourceChain BuildChain(StubHttp http, Dictionary<string, string> settings)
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
        return new CodeSourceChain(sources, options, NullLogger<CodeSourceChain>.Instance);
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
}
