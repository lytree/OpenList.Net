using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Infrastructure.Data;
using OpenList.Server.Services;
using Microsoft.AspNetCore.Hosting;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace OpenList.Tests;

/// <summary>
/// 插件管理 API 集成测试：/api/admin/plugins 列表、上传预检与确认安装、实例配置脱敏读写、
/// 启停操作预览 / 确认；以及仅管理员可访问、安装后待重启展示。
/// </summary>
[NotInParallel("WebIntegration")]
public class PluginApiTests
{
    private static JsonElement ToElement(byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes);
        return doc.RootElement.Clone();
    }

    private static string BuildManifest(string id, string version, string providerId)
    {
        return $$"""
        {
          "id": "{{id}}",
          "version": "{{version}}",
          "displayName": { "zh-CN": "API 测试插件", "en-US": "API test plugin" },
          "sdkRange": ">=1.0.0 <2.0.0",
          "targetFramework": "net10.0",
          "runtimeIds": ["any"],
          "entryAssembly": "OpenList.Plugin.Official.ReadOnlyStorage.dll",
          "entryType": "OpenList.Plugin.Official.ReadOnlyStorage.ReadOnlyStoragePlugin",
          "capabilities": [
            { "type": "storage", "providerId": "{{providerId}}", "contractVersion": "1.0", "configSchemaVersion": 1 }
          ],
          "settings": [
            { "key": "rootLabel", "kind": "string", "label": { "zh-CN": "根标签" } },
            { "key": "token", "kind": "secret", "sensitive": true, "label": { "zh-CN": "令牌" } }
          ]
        }
        """;
    }

    private static byte[] BuildZip(params (string Name, byte[] Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = zip.CreateEntry(name);
                using var stream = entry.Open();
                stream.Write(content);
            }
        }
        return ms.ToArray();
    }

    private static string SampleAssemblyPath()
    {
        var dir = Path.GetDirectoryName(typeof(PluginApiTests).Assembly.Location)!;
        var path = Path.Combine(dir, "OpenList.Plugin.Official.ReadOnlyStorage.dll");
        if (File.Exists(path)) return path;
        return Path.GetFullPath(Path.Combine(dir, "..", "..", "..", "..", "..", "plugins", "official", "ReadOnlyStorage",
            "bin", "Debug", "net10.0", "OpenList.Plugin.Official.ReadOnlyStorage.dll"));
    }

    private static string SampleScraperAssemblyPath()
    {
        var dir = Path.GetDirectoryName(typeof(PluginApiTests).Assembly.Location)!;
        var path = Path.Combine(dir, "OpenList.Plugin.Official.OfflineScraper.dll");
        if (File.Exists(path)) return path;
        return Path.GetFullPath(Path.Combine(dir, "..", "..", "..", "..", "..", "plugins", "official", "OfflineScraper",
            "bin", "Debug", "net10.0", "OpenList.Plugin.Official.OfflineScraper.dll"));
    }

    [Test]
    public async Task Plugin_Admin_Api_Lists_Installs_Configures_And_Toggles_Plugins()
    {
        var root = Path.Combine(Path.GetTempPath(), "OpenListPluginApiTest_" + Guid.NewGuid().ToString("N"));
        var preinstalled = Path.Combine(root, "preinstalled");
        var dataDir = Path.Combine(root, "data");
        try
        {
            // 预装官方示例插件布局。
            var roDir = Path.Combine(preinstalled, "official", "readonly-storage");
            Directory.CreateDirectory(roDir);
            File.Copy(SampleAssemblyPath(), Path.Combine(roDir, "OpenList.Plugin.Official.ReadOnlyStorage.dll"), overwrite: true);
            var roManifest = JsonSerializer.Serialize(new
            {
                id = "official.readonly-storage",
                version = "1.0.0",
                displayName = new Dictionary<string, string> { ["zh-CN"] = "只读示例存储" },
                sdkRange = ">=1.0.0 <2.0.0",
                targetFramework = "net10.0",
                runtimeIds = new[] { "any" },
                entryAssembly = "OpenList.Plugin.Official.ReadOnlyStorage.dll",
                entryType = "OpenList.Plugin.Official.ReadOnlyStorage.ReadOnlyStoragePlugin",
                capabilities = new[]
                {
                    new { type = "storage", providerId = "readonly-sample", contractVersion = "1.0", configSchemaVersion = 1 },
                },
                settings = new object[]
                {
                    new { key = "rootLabel", kind = "string", label = new Dictionary<string, string> { ["zh-CN"] = "根标签" } },
                    new { key = "token", kind = "secret", sensitive = true, label = new Dictionary<string, string> { ["zh-CN"] = "令牌" } },
                },
            });
            await File.WriteAllTextAsync(Path.Combine(roDir, "plugin.json"), roManifest);

            var scDir = Path.Combine(preinstalled, "official", "offline-scraper");
            Directory.CreateDirectory(scDir);
            File.Copy(SampleScraperAssemblyPath(), Path.Combine(scDir, "OpenList.Plugin.Official.OfflineScraper.dll"), overwrite: true);
            await File.WriteAllTextAsync(Path.Combine(scDir, "plugin.json"), JsonSerializer.Serialize(new
            {
                id = "official.offline-scraper",
                version = "1.0.0",
                displayName = new Dictionary<string, string> { ["zh-CN"] = "离线示例刮削器" },
                sdkRange = ">=1.0.0 <2.0.0",
                targetFramework = "net10.0",
                runtimeIds = new[] { "any" },
                entryAssembly = "OpenList.Plugin.Official.OfflineScraper.dll",
                entryType = "OpenList.Plugin.Official.OfflineScraper.OfflineScraperPlugin",
                capabilities = new[]
                {
                    new { type = "scraper", providerId = "offline-sample", contractVersion = "1.0", configSchemaVersion = 1 },
                },
                settings = Array.Empty<object>(),
            }));

            var previousPre = Environment.GetEnvironmentVariable("OpenList__Plugins__PreinstalledDirectory");
            var previousData = Environment.GetEnvironmentVariable("OpenList__Plugins__DataDirectory");
            var previousDist = Environment.GetEnvironmentVariable("OpenList__DistDir");
            Environment.SetEnvironmentVariable("OpenList__Plugins__PreinstalledDirectory", preinstalled);
            Environment.SetEnvironmentVariable("OpenList__Plugins__DataDirectory", dataDir);
            try
            {
                await using var factory = new TestWebAppFactory();
                var browserScript = Environment.GetEnvironmentVariable("OPENLIST_PLUGIN_DISPATCH_EDGE_SCRIPT");
                if (!string.IsNullOrWhiteSpace(browserScript))
                {
                    if (!OperatingSystem.IsWindows() || !File.Exists(browserScript)) throw new InvalidOperationException("invalid Edge script");
                    // Test host working directory can vary by runner; use the exact build adjacent to the script.
                    var dist = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(browserScript)!, ".."));
                    if (!File.Exists(Path.Combine(dist, "index.html"))) throw new InvalidOperationException("Build the isolated frontend before running Edge acceptance.");
                    Environment.SetEnvironmentVariable("OpenList__DistDir", dist);
                    factory.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
                }
                using var client = factory.CreateClient();

                // 未登录访问被拒绝。
                using (var anonymous = await client.GetAsync("/api/admin/plugins"))
                {
                    await Assert.That((int)anonymous.StatusCode).IsEqualTo(401);
                }

                // 登录管理员。
                var login = await client.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "admin" });
                var loginJson = ToElement(await login.Content.ReadAsByteArrayAsync());
                await Assert.That(loginJson.GetProperty("code").GetInt32()).IsEqualTo(200);
                client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",
                    loginJson.GetProperty("data").GetProperty("token").GetString());

                async Task<JsonElement> GetApi(string url)
                {
                    using var resp = await client.GetAsync(url);
                    resp.EnsureSuccessStatusCode();
                    return ToElement(await resp.Content.ReadAsByteArrayAsync());
                }

                async Task<JsonElement> PostApi(string url, object body)
                {
                    using var resp = await client.PostAsJsonAsync(url, body);
                    resp.EnsureSuccessStatusCode();
                    return ToElement(await resp.Content.ReadAsByteArrayAsync());
                }

                // 插件列表：两个预装示例均已加载。
                var list = await GetApi("/api/admin/plugins");
                await Assert.That(list.GetProperty("code").GetInt32()).IsEqualTo(200);
                var data = list.GetProperty("data");
                await Assert.That(data.GetProperty("trustNotice").GetString()!).Contains("服务进程内运行");
                var plugins = data.GetProperty("plugins").EnumerateArray().ToList();
                await Assert.That(plugins.Count).IsEqualTo(13);
                var bridges = plugins.Where(p => p.GetProperty("source").GetString() == "builtin").ToArray();
                await Assert.That(bridges.Length).IsEqualTo(11);
                await Assert.That(bridges.All(p => p.GetProperty("official").GetBoolean()
                    && p.GetProperty("dispatchAvailable").GetBoolean()
                    && p.GetProperty("settings").GetArrayLength() == 0)).IsTrue();
                await factory.SeedStorageAsync();
                await factory.WriteFileAsync("trusted-bridge.txt", [1, 2, 3]);
                await using (var scope = factory.Services.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                    var snapshot = await db.Storages.AsNoTracking().SingleAsync(s => s.MountPath == "/test");
                    var binder = scope.ServiceProvider.GetRequiredService<OfficialSdkBridgeBindings>();
                    await using var binding = await binder.OpenStorageAsync(snapshot, 1, "/",
                        async ct => await db.Storages.AsNoTracking().SingleOrDefaultAsync(s => s.Id == snapshot.Id, ct),
                        (path, _) => Task.FromResult(path == "/test" || path == "/test/trusted-bridge.txt"));
                    await Assert.That((await binding.StatAsync("/trusted-bridge.txt", default)).Size).IsEqualTo(3L);
                }
                var ro = plugins.Single(p => p.GetProperty("id").GetString() == "official.readonly-storage");
                await Assert.That(ro.GetProperty("status").GetString()).IsEqualTo("loaded");
                await Assert.That(ro.GetProperty("source").GetString()).IsEqualTo("preinstalled");
                await Assert.That(ro.GetProperty("activeVersion").GetString()).IsEqualTo("1.0.0");
                await Assert.That(ro.GetProperty("capabilities")[0].GetProperty("implemented").GetBoolean()).IsTrue();
                await Assert.That(ro.GetProperty("dispatchAvailable").GetBoolean()).IsTrue();
                await Assert.That(ro.GetProperty("capabilities")[0].GetProperty("dispatchAvailable").GetBoolean()).IsTrue();
                var sc = plugins.Single(p => p.GetProperty("id").GetString() == "official.offline-scraper");
                await Assert.That(sc.GetProperty("status").GetString()).IsEqualTo("loaded");

                // 上传预检（multipart）→ 确认安装 → 列表显示待重启。
                async Task<HttpResponseMessage> UploadPackage(byte[] zip)
                {
                    using var form = new MultipartFormDataContent();
                    var content = new ByteArrayContent(zip);
                    content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
                    form.Add(content, "package", "plugin.zip");
                    return await client.PostAsync("/api/admin/plugins/install/preview", form);
                }

                var moduleBytes = await File.ReadAllBytesAsync(SampleAssemblyPath());
                var packageZip = BuildZip(
                    ("plugin.json", Encoding.UTF8.GetBytes(BuildManifest("api.sample", "1.0.0", "api-sample"))),
                    ("OpenList.Plugin.Official.ReadOnlyStorage.dll", moduleBytes));
                using (var upload = await UploadPackage(packageZip))
                {
                    upload.EnsureSuccessStatusCode();
                    var json = ToElement(await upload.Content.ReadAsByteArrayAsync());
                    await Assert.That(json.GetProperty("code").GetInt32()).IsEqualTo(200);
                    var preview = json.GetProperty("data");
                    await Assert.That(preview.GetProperty("valid").GetBoolean()).IsTrue();
                    await Assert.That(preview.GetProperty("requiresRestart").GetBoolean()).IsTrue();
                    await Assert.That(preview.GetProperty("pluginId").GetString()).IsEqualTo("api.sample");
                    var previewId = preview.GetProperty("previewId").GetString();

                    // A second valid session for the same administrator cannot
                    // consume another session's approved install preview.
                    using var secondClient = factory.CreateClient();
                    using var secondLogin = await secondClient.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "admin" });
                    var secondToken = ToElement(await secondLogin.Content.ReadAsByteArrayAsync()).GetProperty("data").GetProperty("token").GetString();
                    await Assert.That(secondToken != loginJson.GetProperty("data").GetProperty("token").GetString()).IsTrue();
                    secondClient.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", secondToken);
                    using var foreignConfirm = await secondClient.PostAsJsonAsync("/api/admin/plugins/install/confirm",
                        new { previewId, requestId = "api-foreign-session" });
                    await Assert.That(ToElement(await foreignConfirm.Content.ReadAsByteArrayAsync()).GetProperty("code").GetInt32()).IsEqualTo(404);

                    var invalidId = await PostApi("/api/admin/plugins/install/confirm",
                        new { previewId = "../outside", requestId = "api-invalid-id" });
                    await Assert.That(invalidId.GetProperty("code").GetInt32()).IsEqualTo(404);
                    var missingRequest = await PostApi("/api/admin/plugins/install/confirm", new { previewId });
                    await Assert.That(missingRequest.GetProperty("code").GetInt32()).IsEqualTo(400);

                    var confirm = await PostApi("/api/admin/plugins/install/confirm",
                        new { previewId, requestId = "api-install-1" });
                    await Assert.That(confirm.GetProperty("code").GetInt32()).IsEqualTo(200);
                    var confirmed = confirm.GetProperty("data");
                    await Assert.That(confirmed.GetProperty("pluginId").GetString()).IsEqualTo("api.sample");
                    await Assert.That(confirmed.GetProperty("pendingVersion").GetString()).IsEqualTo("1.0.0");
                    await Assert.That(confirmed.GetProperty("requiresRestart").GetBoolean()).IsTrue();

                    // 相同 requestId 重放成功。
                    var replay = await PostApi("/api/admin/plugins/install/confirm",
                        new { previewId, requestId = "api-install-1" });
                    await Assert.That(replay.GetProperty("data").GetProperty("version").GetString()).IsEqualTo("1.0.0");
                }

                // 无效包预检：返回 valid=false 与问题列表，不抛 500。
                var invalidZip = BuildZip(("plugin.json", Encoding.UTF8.GetBytes(BuildManifest("api.sample", "1.0.0", "api-sample"))));
                using (var upload = await UploadPackage(invalidZip))
                {
                    upload.EnsureSuccessStatusCode();
                    var json = ToElement(await upload.Content.ReadAsByteArrayAsync());
                    var preview = json.GetProperty("data");
                    await Assert.That(preview.GetProperty("valid").GetBoolean()).IsFalse();
                    await Assert.That(preview.GetProperty("issues").EnumerateArray()
                        .Any(i => i.GetProperty("code").GetString() == "package.missingEntryAssembly")).IsTrue();
                }

                var listAfter = await GetApi("/api/admin/plugins");
                var apiPlugin = listAfter.GetProperty("data").GetProperty("plugins").EnumerateArray()
                    .Single(p => p.GetProperty("id").GetString() == "api.sample");
                await Assert.That(apiPlugin.GetProperty("status").GetString()).IsEqualTo("pendingRestart");
                await Assert.That(apiPlugin.GetProperty("requiresRestart").GetBoolean()).IsTrue();

                // 实例配置：读取脱敏表单 → 保存 → 敏感值不回显、空值不改动 → 修订号冲突。
                var form = await GetApi("/api/admin/plugins/official.readonly-storage/instances/default/settings?lang=zh-CN");
                await Assert.That(form.GetProperty("code").GetInt32()).IsEqualTo(200);
                var formData = form.GetProperty("data");
                await Assert.That(formData.GetProperty("revision").GetInt64()).IsEqualTo(0);
                await Assert.That(formData.GetProperty("fields").GetArrayLength()).IsEqualTo(2);

                var save = await PostApi("/api/admin/plugins/official.readonly-storage/instances/default/settings",
                    new { values = new Dictionary<string, object?> { ["rootLabel"] = "媒体根", ["token"] = "top-secret" }, expectedRevision = 0 });
                await Assert.That(save.GetProperty("code").GetInt32()).IsEqualTo(200);
                var saved = save.GetProperty("data");
                await Assert.That(saved.GetProperty("requiresRestart").GetBoolean()).IsTrue();
                await Assert.That(saved.GetProperty("form").GetProperty("revision").GetInt64()).IsEqualTo(1);
                var tokenField = saved.GetProperty("form").GetProperty("fields").EnumerateArray()
                    .Single(f => f.GetProperty("key").GetString() == "token");
                await Assert.That(tokenField.GetProperty("value").ValueKind).IsEqualTo(JsonValueKind.Null);
                await Assert.That(tokenField.GetProperty("hasValue").GetBoolean()).IsTrue();

                var savedForm = await GetApi("/api/admin/plugins/official.readonly-storage/instances/default/settings?lang=zh-CN");
                var fields = savedForm.GetProperty("data").GetProperty("fields").EnumerateArray().ToList();
                await Assert.That(fields.Single(f => f.GetProperty("key").GetString() == "rootLabel")
                    .GetProperty("value").GetString()).IsEqualTo("媒体根");
                await Assert.That(fields.Single(f => f.GetProperty("key").GetString() == "token")
                    .GetProperty("value").ValueKind).IsEqualTo(JsonValueKind.Null);

                var saveEmptySecret = await PostApi("/api/admin/plugins/official.readonly-storage/instances/default/settings",
                    new { values = new Dictionary<string, object?> { ["rootLabel"] = "新标签", ["token"] = "" }, expectedRevision = 1 });
                await Assert.That(saveEmptySecret.GetProperty("code").GetInt32()).IsEqualTo(200);

                var stale = await PostApi("/api/admin/plugins/official.readonly-storage/instances/default/settings",
                    new { values = new Dictionary<string, object?> { ["rootLabel"] = "x" }, expectedRevision = 1 });
                await Assert.That(stale.GetProperty("code").GetInt32()).IsEqualTo(409);

                // 停用：先返回影响预览，再凭预览确认。
                var actionPreview = await PostApi("/api/admin/plugins/official.offline-scraper/actions",
                    new { action = "disable" });
                await Assert.That(actionPreview.GetProperty("code").GetInt32()).IsEqualTo(200);
                var actionData = actionPreview.GetProperty("data");
                await Assert.That(actionData.GetProperty("action").GetString()).IsEqualTo("disable");
                await Assert.That(actionData.GetProperty("requiresRestart").GetBoolean()).IsTrue();
                var actionPreviewId = actionData.GetProperty("previewId").GetString();

                var wrongAction = await PostApi("/api/admin/plugins/official.offline-scraper/actions",
                    new { action = "uninstall", previewId = actionPreviewId, requestId = "api-wrong-action" });
                await Assert.That(wrongAction.GetProperty("code").GetInt32()).IsEqualTo(409);
                var actionConfirm = await PostApi("/api/admin/plugins/official.offline-scraper/actions",
                    new { action = "disable", previewId = actionPreviewId, requestId = "api-disable-1" });
                await Assert.That(actionConfirm.GetProperty("code").GetInt32()).IsEqualTo(200);
                await Assert.That(actionConfirm.GetProperty("data").GetProperty("action").GetString()).IsEqualTo("disable");
                var wrongReceipt = await PostApi("/api/admin/plugins/official.readonly-storage/actions",
                    new { action = "disable", previewId = actionPreviewId, requestId = "api-disable-1" });
                await Assert.That(wrongReceipt.GetProperty("code").GetInt32()).IsEqualTo(404);
                var correctReceipt = await PostApi("/api/admin/plugins/official.offline-scraper/actions",
                    new { action = "disable", previewId = actionPreviewId, requestId = "api-disable-1" });
                await Assert.That(correctReceipt.GetProperty("code").GetInt32()).IsEqualTo(200);

                var listFinal = await GetApi("/api/admin/plugins");
                var scraper = listFinal.GetProperty("data").GetProperty("plugins").EnumerateArray()
                    .Single(p => p.GetProperty("id").GetString() == "official.offline-scraper");
                await Assert.That(scraper.GetProperty("enabled").GetBoolean()).IsFalse();
                await Assert.That(scraper.GetProperty("dispatchAvailable").GetBoolean()).IsFalse();
                await Assert.That(scraper.GetProperty("dispatchQuiesced").GetBoolean()).IsTrue();
                await Assert.That(scraper.GetProperty("capabilities")[0].GetProperty("implemented").GetBoolean()).IsTrue();
                await Assert.That(scraper.GetProperty("capabilities")[0].GetProperty("dispatchAvailable").GetBoolean()).IsFalse();
                await Assert.That(scraper.GetProperty("requiresRestart").GetBoolean()).IsTrue();

                // 不存在的插件返回 404（业务码，HTTP 200）。
                var missing = await PostApi("/api/admin/plugins/no.such.plugin/actions", new { action = "disable" });
                await Assert.That(missing.GetProperty("code").GetInt32()).IsEqualTo(404);
                if (!string.IsNullOrWhiteSpace(browserScript))
                {
                    var address = client.BaseAddress!;
                    await Assert.That(address.IsLoopback && address.Port != 5244 && address.Port != 8787).IsTrue();
                    var psi = new System.Diagnostics.ProcessStartInfo("node")
                    {
                        UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                        RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(browserScript)!
                    };
                    psi.ArgumentList.Add(browserScript); psi.ArgumentList.Add(address.GetLeftPart(UriPartial.Authority));
                    var token = client.DefaultRequestHeaders.GetValues("Authorization").Single();
                    psi.Environment["OPENLIST_PLUGIN_DISPATCH_EDGE_TOKEN"] = token;
                    using var process = System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("Edge runner unavailable");
                    var stdout = process.StandardOutput.ReadToEndAsync();
                    var stderr = process.StandardError.ReadToEndAsync();
                    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                    try { await process.WaitForExitAsync(timeout.Token); }
                    catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw; }
                    var output = (await stdout).Replace(token, "[synthetic token redacted]");
                    var error = (await stderr).Replace(token, "[synthetic token redacted]");
                    Console.WriteLine(output);
                    if (process.ExitCode != 0) throw new InvalidOperationException("isolated Edge plugin dispatch failed: " + error);
                    await Assert.That(output.Contains("PASS actual re-enable requires restart; old dispatch remains blocked")).IsTrue();
                }

            }
            finally
            {
                Environment.SetEnvironmentVariable("OpenList__Plugins__PreinstalledDirectory", previousPre);
                Environment.SetEnvironmentVariable("OpenList__Plugins__DataDirectory", previousData);
                Environment.SetEnvironmentVariable("OpenList__DistDir", previousDist);
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
