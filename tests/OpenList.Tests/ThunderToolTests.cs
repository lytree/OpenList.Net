using System.Net;
using System.Text;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.OfflineDownload;

namespace OpenList.Tests;

/// <summary>
/// 迅雷云离线下载适配器的测试：全部走桩 HTTP，不访问真实迅雷账号。
/// 覆盖提交参数、任务状态映射、产物取回（单文件/多文件目录）、
/// 以及错误码 9（刷新验证码）与 4121（刷新 token 并回写）两条重试路径。
/// </summary>
public class ThunderToolTests
{
    private const string TokenJson =
        """{"token_type":"Bearer","access_token":"a1","refresh_token":"r1","expires_in":3600,"user_id":"u1"}""";
    private const string CaptchaJson = """{"captcha_token":"c1","expires_in":300,"url":""}""";

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _respond;

        public StubHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond) => _respond = respond;

        public List<(string Uri, string Method, string Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            lock (Calls) Calls.Add((request.RequestUri!.ToString(), request.Method.Method, body));
            return _respond(request, body);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    /// <summary>桩：token 与验证码接口固定成功，其余交给 <paramref name="special"/>。</summary>
    private static StubHandler Handler(Func<HttpRequestMessage, string, HttpResponseMessage?> special)
        => new((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/v1/auth/token") return Json(TokenJson);
            if (path == "/v1/shield/captcha/init") return Json(CaptchaJson);
            return special(req, body) ?? Json("{}", HttpStatusCode.NotFound);
        });

    private static ThunderTool Tool(StubHandler handler, string token = "r0",
        Func<string, Task>? persist = null, Func<Task<string>>? latest = null)
        => new(new HttpClient(handler), token, "", "", latest, persist);

    private sealed class InlineProgress<T> : IProgress<T>
    {
        public List<T> Values { get; } = [];
        public void Report(T value) => Values.Add(value);
    }

    [Test]
    public async Task ProbeAndCancel_DoNotSubmitOrDeleteCloudFiles()
    {
        var handler = Handler((req, _) => req.RequestUri!.AbsolutePath == "/drive/v1/tasks"
            ? Json("""{"tasks":[]}""") : null);
        var tool = Tool(handler);
        await Assert.That(await tool.ProbeAsync(default)).IsEqualTo(true);
        await Assert.That((await tool.CancelAsync("task1")).Code).IsEqualTo(200);
        var calls = handler.Calls.Where(c => c.Uri.Contains("/drive/v1/")).ToArray();
        await Assert.That(calls.Length).IsEqualTo(2);
        await Assert.That(calls[0].Method).IsEqualTo("GET");
        await Assert.That(calls[1].Method).IsEqualTo("DELETE");
        await Assert.That(calls[1].Uri.Contains("delete_files=false")).IsTrue();
        await Assert.That(OfflineDownloadCatalog.Accepts("thunder", "thunder://QUF0ZXN0Wlo=")).IsTrue();
    }

    [Test]
    public async Task Enabled_TracksRefreshToken()
    {
        await Assert.That(Tool(Handler((_, _) => null), token: "").Enabled).IsFalse();
        await Assert.That(Tool(Handler((_, _) => null), token: "r0").Enabled).IsTrue();
    }

    [Test]
    public async Task AddDownload_UsesUrlUploadPayload_AndReturnsTaskId()
    {
        StubHandler? handler = null;
        handler = Handler((req, body) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/drive/v1/files")
                return Json("""{"task":{"id":"t1"}}""");
            return null;
        });

        var resp = await Tool(handler).AddDownloadAsync("magnet:?xt=urn:btih:abc", "/tmp/work");
        await Assert.That(resp.Code).IsEqualTo(200);
        await Assert.That(resp.Data).IsEqualTo("t1");

        var call = handler.Calls.Single(c => c.Method == "POST" && c.Uri.EndsWith("/drive/v1/files"));
        await Assert.That(call.Body).Contains("\"upload_type\":\"UPLOAD_TYPE_URL\"");
        await Assert.That(call.Body).Contains("\"url\":{\"url\":\"magnet:?xt=urn:btih:abc\"}");
        await Assert.That(call.Body).Contains("\"kind\":\"drive#file\"");
    }

    [Test]
    public async Task GetStatus_MapsCompletePhaseAndBytes()
    {
        var handler = Handler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/drive/v1/tasks")
                return Json("""
                    {"next_page_token":"","tasks":[
                      {"id":"t1","file_id":"f1","phase":"PHASE_TYPE_COMPLETE","progress":100,"file_size":"2048","message":""}
                    ]}
                    """);
            return null;
        });

        var st = await Tool(handler).GetStatusAsync("t1");
        await Assert.That(st.Code).IsEqualTo(200);
        await Assert.That(st.Data!.State).IsEqualTo("complete");
        await Assert.That(st.Data.Total).IsEqualTo(2048L);
        await Assert.That(st.Data.Downloaded).IsEqualTo(2048L);
    }

    [Test]
    public async Task GetStatus_ErrorPhase_SurfacesMessage()
    {
        var handler = Handler((req, _) => req.RequestUri!.AbsolutePath == "/drive/v1/tasks"
            ? Json("""{"tasks":[{"id":"t1","phase":"PHASE_TYPE_ERROR","progress":0,"file_size":"0","message":"boom"}]}""")
            : null);

        var st = await Tool(handler).GetStatusAsync("t1");
        await Assert.That(st.Data!.State).IsEqualTo("error");
        await Assert.That(st.Data.Error).IsEqualTo("boom");
    }

    [Test]
    public async Task GetStatus_MissingTask_IsUnknown()
    {
        var handler = Handler((req, _) => req.RequestUri!.AbsolutePath == "/drive/v1/tasks"
            ? Json("""{"tasks":[]}""")
            : null);

        var st = await Tool(handler).GetStatusAsync("missing");
        await Assert.That(st.Data!.State).IsEqualTo("unknown");
    }

    [Test]
    public async Task Fetch_DownloadsSingleFileIntoWorkDir()
    {
        var handler = Handler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/drive/v1/tasks")
                return Json("""
                    {"tasks":[{"id":"t1","file_id":"f1","file_name":"movie.mkv","phase":"PHASE_TYPE_COMPLETE","progress":100,"file_size":"5"}]}
                    """);
            if (path == "/drive/v1/files/f1")
                return Json("""
                    {"kind":"drive#file","id":"f1","name":"movie.mkv","size":"5","web_content_link":"https://dl.local/x"}
                    """);
            if (req.RequestUri.Host == "dl.local")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Encoding.UTF8.GetBytes("hello")),
                };
            return null;
        });

        var workDir = Path.Combine(Path.GetTempPath(), "openlist-thunder-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var progress = new InlineProgress<TaskProgress>();
            var files = await Tool(handler).FetchAsync("t1", workDir, progress);

            await Assert.That(files.Count).IsEqualTo(1);
            await Assert.That(files[0]).IsEqualTo(Path.Combine(workDir, "movie.mkv"));
            await Assert.That(await File.ReadAllTextAsync(files[0])).IsEqualTo("hello");
            await Assert.That(progress.Values.Count).IsGreaterThan(0);
        }
        finally
        {
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, true); } catch { }
        }
    }

    [Test]
    public async Task Fetch_Folder_RecursesAndKeepsFolderName()
    {
        var retry = false;
        var handler = Handler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var query = req.RequestUri.Query;
            if (path == "/drive/v1/tasks")
                return Json("""
                    {"tasks":[{"id":"t1","file_id":"root","phase":"PHASE_TYPE_COMPLETE","progress":100,"file_size":"10"}]}
                    """);
            if (path == "/drive/v1/files/root")
                return Json("""{"kind":"drive#folder","id":"root","name":"Torrent"}""");
            if (path == "/drive/v1/files" && query.Contains("parent_id=root"))
                return Json("""
                    {"files":[
                      {"kind":"drive#file","id":"a","name":"a.bin","size":"2","web_content_link":"https://dl.local/a"},
                      {"kind":"drive#folder","id":"sub","name":"sub"}
                    ]}
                    """);
            if (path == "/drive/v1/files" && query.Contains("parent_id=sub"))
                return Json("""
                    {"files":[{"kind":"drive#file","id":"b","name":"b.bin","size":"3","web_content_link":"https://dl.local/b"}]}
                    """);
            if (req.RequestUri.Host == "dl.local")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Encoding.UTF8.GetBytes(path == "/a" ? "aa" : retry ? "bbb" : "b")),
                };
            return null;
        });

        var workDir = Path.Combine(Path.GetTempPath(), "openlist-thunder-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var truncated = false;
            try { await Tool(handler).FetchAsync("t1", workDir, new InlineProgress<TaskProgress>()); }
            catch (ThunderApiException e) when (e.Message.Contains("size mismatch")) { truncated = true; }
            await Assert.That(truncated).IsTrue();
            await Assert.That(File.Exists(Path.Combine(workDir, "Torrent", "sub", "b.bin"))).IsFalse();
            retry = true;
            var files = await Tool(handler).FetchAsync("t1", workDir, new InlineProgress<TaskProgress>());
            await Assert.That(handler.Calls.Count(c => c.Uri == "https://dl.local/a")).IsEqualTo(1);
            await Assert.That(files.Count).IsEqualTo(2);
            await Assert.That(files[0]).IsEqualTo(Path.Combine(workDir, "Torrent", "a.bin"));
            await Assert.That(files[1]).IsEqualTo(Path.Combine(workDir, "Torrent", "sub", "b.bin"));
        }
        finally
        {
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, true); } catch { }
        }
    }

    [Test]
    public async Task DriveApi_Error9_RefreshesCaptchaAndRetries()
    {
        var taskCalls = 0;
        var handler = new StubHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/v1/auth/token") return Json(TokenJson);
            if (path == "/v1/shield/captcha/init") return Json(CaptchaJson);
            if (path == "/drive/v1/tasks")
            {
                taskCalls++;
                return taskCalls == 1
                    ? Json("""{"error_code":9,"error":"captcha_required"}""")
                    : Json("""{"tasks":[]}""");
            }
            return Json("{}", HttpStatusCode.NotFound);
        });

        var resp = await Tool(handler).GetStatusAsync("t1");
        await Assert.That(resp.Code).IsEqualTo(200);
        await Assert.That(taskCalls).IsEqualTo(2);
        await Assert.That(handler.Calls.Count(c => c.Uri.Contains("/shield/captcha/init"))).IsEqualTo(2);
    }

    [Test]
    public async Task DriveApi_Error4121_RefreshesTokenAndPersistsRotation()
    {
        var taskCalls = 0;
        var authCalls = 0;
        var persisted = new List<string>();
        var handler = new StubHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/v1/auth/token")
            {
                authCalls++;
                // 第二次续期轮换 refresh_token。
                return Json(authCalls == 1
                    ? TokenJson
                    : """{"token_type":"Bearer","access_token":"a2","refresh_token":"r2","expires_in":3600,"user_id":"u1"}""");
            }
            if (path == "/v1/shield/captcha/init") return Json(CaptchaJson);
            if (path == "/drive/v1/tasks")
            {
                taskCalls++;
                return taskCalls == 1
                    ? Json("""{"error_code":4121,"error":"invalid_access_token"}""")
                    : Json("""{"tasks":[]}""");
            }
            return Json("{}", HttpStatusCode.NotFound);
        });

        var resp = await Tool(handler, "r1", persist: v => { persisted.Add(v); return Task.CompletedTask; })
            .GetStatusAsync("t1");

        await Assert.That(resp.Code).IsEqualTo(200);
        await Assert.That(taskCalls).IsEqualTo(2);
        await Assert.That(persisted).Contains("r2");
    }
}
