using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Hosting;
using OpenList.Plugin.Scraper;
using OpenList.Plugin.Storage;

namespace OpenList.Tests;

/// <summary>
/// 插件 SDK 与宿主契约测试：清单校验、SemVer 兼容范围、包安全预检、
/// 独立加载上下文、能力注册与调用、安装 / 升级 / 关闭 / 回退 / 卸载、实例配置脱敏。
/// </summary>
public class PluginHostTests
{
    // ---------- 测试夹具 ----------

    private sealed class TempWorkspace : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "OpenListPluginTest_" + Guid.NewGuid().ToString("N"));
        public string DataDir => Path.Combine(Root, "data");
        public string PreinstalledDir => Path.Combine(Root, "preinstalled");
        public TempWorkspace()
        {
            Directory.CreateDirectory(DataDir);
            Directory.CreateDirectory(PreinstalledDir);
        }

        public PluginHostOptions Options(Action<PluginHostOptions>? configure = null)
        {
            var options = new PluginHostOptions
            {
                DataDirectory = DataDir,
                PreinstalledDirectory = PreinstalledDir,
            };
            configure?.Invoke(options);
            return options;
        }

        public PluginHost NewHost(Action<PluginHostOptions>? configure = null)
        {
            var options = Options(configure);
            return new PluginHost(options, new PluginStateStore(options), new PluginSettingsStore(options));
        }

        /// <summary>把测试输出目录里已编译的示例插件复制为预装布局。</summary>
        public void InstallPreinstalledSample(string id, string folder, string assemblyName, string? manifestOverride = null)
        {
            var sourceDir = Path.GetDirectoryName(typeof(PluginHostTests).Assembly.Location)!;
            var assemblyPath = Path.Combine(sourceDir, assemblyName);
            if (!File.Exists(assemblyPath))
            {
                // 示例插件 dll 位于测试输出目录；若不在则从示例工程 bin 目录查找。
                var candidate = Path.Combine(sourceDir, "..", "..", "..", "..", "..", "plugins", "official", folder,
                    "bin", "Debug", "net10.0", assemblyName);
                if (File.Exists(candidate)) assemblyPath = Path.GetFullPath(candidate);
            }
            var target = Path.Combine(PreinstalledDir, "official", folder);
            Directory.CreateDirectory(target);
            File.Copy(assemblyPath, Path.Combine(target, assemblyName), overwrite: true);
            var manifestSource = Path.Combine(sourceDir, "plugin.json");
            var manifest = manifestOverride ?? (File.Exists(manifestSource) && folder == "readonly-storage"
                ? File.ReadAllText(manifestSource)
                : null);
            if (manifest is null)
            {
                manifest = BuildStorageManifest(id, "1.0.0", "readonly-sample", assemblyName,
                    "OpenList.Plugin.Official.ReadOnlyStorage.ReadOnlyStoragePlugin");
            }
            File.WriteAllText(Path.Combine(target, "plugin.json"), manifest);
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); } catch { }
        }
    }

    private const string ReadOnlyAssembly = "OpenList.Plugin.Official.ReadOnlyStorage.dll";
    private const string ReadOnlyEntryType = "OpenList.Plugin.Official.ReadOnlyStorage.ReadOnlyStoragePlugin";
    private const string ScraperAssembly = "OpenList.Plugin.Official.OfflineScraper.dll";
    private const string ScraperEntryType = "OpenList.Plugin.Official.OfflineScraper.OfflineScraperPlugin";

    private static string BuildStorageManifest(
        string id, string version, string providerId, string assembly = ReadOnlyAssembly, string entryType = ReadOnlyEntryType,
        string sdkRange = ">=1.0.0 <2.0.0", string[]? legacyAliases = null, string settingsJson = "[]")
    {
        var aliases = legacyAliases is null ? "[]" : JsonSerializer.Serialize(legacyAliases);
        return $$"""
        {
          "id": "{{id}}",
          "version": "{{version}}",
          "displayName": { "zh-CN": "测试插件 {{id}}", "en-US": "Test plugin {{id}}" },
          "sdkRange": "{{sdkRange}}",
          "targetFramework": "net10.0",
          "runtimeIds": ["any"],
          "entryAssembly": "{{assembly}}",
          "entryType": "{{entryType}}",
          "capabilities": [
            { "type": "storage", "providerId": "{{providerId}}", "contractVersion": "1.0", "configSchemaVersion": 1 }
          ],
          "legacyAliases": {{aliases}},
          "settings": {{settingsJson}}
        }
        """;
    }

    private static string BuildScraperManifest(
        string id, string version, string providerId, string assembly = ScraperAssembly, string entryType = ScraperEntryType,
        string sdkRange = ">=1.0.0 <2.0.0")
    {
        return $$"""
        {
          "id": "{{id}}",
          "version": "{{version}}",
          "displayName": { "zh-CN": "测试刮削器", "en-US": "Test scraper" },
          "sdkRange": "{{sdkRange}}",
          "targetFramework": "net10.0",
          "runtimeIds": ["any"],
          "entryAssembly": "{{assembly}}",
          "entryType": "{{entryType}}",
          "capabilities": [
            { "type": "scraper", "providerId": "{{providerId}}", "contractVersion": "1.0", "configSchemaVersion": 1 }
          ]
        }
        """;
    }

    private static byte[] SampleAssembly(string assemblyName)
    {
        var dir = Path.GetDirectoryName(typeof(PluginHostTests).Assembly.Location)!;
        var path = Path.Combine(dir, assemblyName);
        if (!File.Exists(path))
        {
            var folder = assemblyName.Contains("ReadOnly") ? "readonly-storage" : "offline-scraper";
            path = Path.GetFullPath(Path.Combine(dir, "..", "..", "..", "..", "..", "plugins", "official", folder,
                "bin", "Debug", "net10.0", assemblyName));
        }
        return File.ReadAllBytes(path);
    }

    private static byte[] BuildZip(params (string Name, byte[] Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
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

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static byte[] BuildPluginZip(string manifestJson, string assemblyName, byte[]? assemblyBytes = null)
        => BuildZip(("plugin.json", Utf8(manifestJson)), (assemblyName, assemblyBytes ?? SampleAssembly(assemblyName)));

    private static async Task<PluginInstallPreview> PreviewZipAsync(PluginInstaller installer, byte[] zip)
    {
        await using var stream = new MemoryStream(zip);
        return await installer.CreateInstallPreviewAsync(stream, zip.Length);
    }

    private static PluginInstaller NewInstaller(PluginHost host, out PluginStateStore state, out PluginReceiptStore receipts)
    {
        state = new PluginStateStore(host.Options);
        receipts = new PluginReceiptStore(host.Options);
        return new PluginInstaller(host, state, receipts);
    }

    private static JsonElement Json(string value) => JsonSerializer.SerializeToElement(value);
    private static JsonElement JsonNumber(double value) => JsonSerializer.SerializeToElement(value);
    private static Dictionary<string, JsonElement> Dict(params (string Key, JsonElement Value)[] items)
        => items.ToDictionary(i => i.Key, i => i.Value, StringComparer.OrdinalIgnoreCase);

    // ---------- SemVer / 兼容范围 ----------

    [Test]
    public async Task SemVer_Parses_Compares_And_Checks_Ranges()
    {
        await Assert.That(PluginSemVer.TryParse("1.2.3", out var v)).IsTrue();
        await Assert.That(v.ToString()).IsEqualTo("1.2.3");
        await Assert.That(PluginSemVer.TryParse("1.2", out _)).IsFalse();
        await Assert.That(PluginSemVer.Parse("1.0.0").CompareTo(PluginSemVer.Parse("1.0.0"))).IsEqualTo(0);
        await Assert.That(PluginSemVer.Parse("1.0.1").CompareTo(PluginSemVer.Parse("1.0.0"))).IsGreaterThan(0);
        await Assert.That(PluginSemVer.Parse("1.0.0-beta.1").CompareTo(PluginSemVer.Parse("1.0.0"))).IsLessThan(0);

        var host = PluginSemVer.Parse("1.4.2");
        await Assert.That(PluginSdkRange.Parse(">=1.0.0 <2.0.0").IsSatisfiedBy(host)).IsTrue();
        await Assert.That(PluginSdkRange.Parse(">=2.0.0").IsSatisfiedBy(host)).IsFalse();
        await Assert.That(PluginSdkRange.Parse("^1.2.0").IsSatisfiedBy(host)).IsTrue();
        await Assert.That(PluginSdkRange.Parse("^2.0.0").IsSatisfiedBy(host)).IsFalse();
        await Assert.That(PluginSdkRange.Parse("~1.4.0").IsSatisfiedBy(host)).IsTrue();
        await Assert.That(PluginSdkRange.Parse("1.x").IsSatisfiedBy(host)).IsTrue();
        await Assert.That(PluginSdkRange.Parse("1.4.x").IsSatisfiedBy(host)).IsTrue();
        await Assert.That(PluginSdkRange.Parse("2.x").IsSatisfiedBy(host)).IsFalse();
        await Assert.That(PluginSdkRange.Parse("<1.0.0 || >=1.4.0").IsSatisfiedBy(host)).IsTrue();
        await Assert.That(PluginSdkRange.TryParse("not-a-range", out _)).IsFalse();
    }

    // ---------- 清单校验 ----------

    [Test]
    public async Task Manifest_Validation_Rejects_Risky_And_Unsupported_Declarations()
    {
        var options = new PluginHostOptions { ReservedProviderIds = ["Local", "tmdb", "code"] };

        // 第三方占用保留提供方名。
        var manifest = JsonSerializer.Deserialize<PluginManifest>(
            BuildStorageManifest("third.party", "1.0.0", "Local"), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var issues = PluginManifestValidator.ValidateCompatibility(manifest, options);
        await Assert.That(issues.Any(i => i.Code == "compat.reserved" && i.IsError)).IsTrue();

        // 第三方声明 legacyAliases。
        manifest = JsonSerializer.Deserialize<PluginManifest>(
            BuildStorageManifest("third.party", "1.0.0", "custom-provider", legacyAliases: ["Local"]),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        issues = PluginManifestValidator.ValidateCompatibility(manifest, options);
        await Assert.That(issues.Any(i => i.Code == "compat.alias")).IsTrue();

        // 官方预装迁移别名允许，但别名必须在保留清单内。
        issues = PluginManifestValidator.ValidateCompatibility(manifest, options, preinstalled: true);
        await Assert.That(issues.Any(i => i.Code == "compat.alias")).IsFalse();
        manifest.LegacyAliases = ["unknown-driver"];
        issues = PluginManifestValidator.ValidateCompatibility(manifest, options, preinstalled: true);
        await Assert.That(issues.Any(i => i.Code == "compat.alias")).IsTrue();

        // 保留但未发布的能力、SDK 不兼容、目标框架不匹配。
        var bad = new PluginManifest
        {
            Id = "Third.Party",
            Version = "x.y",
            DisplayName = new() { ["zh-CN"] = "x" },
            SdkRange = ">=2.0.0",
            TargetFramework = "net8.0",
            EntryAssembly = "../evil.dll",
            EntryType = "X.Y, Some.Assembly",
            Capabilities = [new PluginCapabilityManifest { Type = "unsupported-future", ProviderId = "x", ContractVersion = "1.0", ConfigSchemaVersion = 0 }],
            Settings = [new PluginSettingField { Key = "bad key", Kind = PluginSettingKind.Select }],
        };
        var structural = PluginManifestValidator.ValidateStructure(bad);
        await Assert.That(structural.Any(i => i.Code == "manifest.id")).IsTrue();
        await Assert.That(structural.Any(i => i.Code == "manifest.version")).IsTrue();
        await Assert.That(structural.Any(i => i.Code == "manifest.entryAssembly")).IsTrue();
        await Assert.That(structural.Any(i => i.Code == "manifest.entryType")).IsTrue();
        await Assert.That(structural.Any(i => i.Code == "capability.unknown")).IsTrue();
        await Assert.That(structural.Any(i => i.Code == "capability.configSchemaVersion")).IsTrue();
        await Assert.That(structural.Any(i => i.Code == "settings.select")).IsTrue();

        var compat = PluginManifestValidator.ValidateCompatibility(bad, options);
        await Assert.That(compat.Any(i => i.Code == "compat.sdk")).IsTrue();
    }

    // ---------- 包预检 ----------

    [Test]
    public async Task Package_Inspection_Rejects_Path_Traversal_Duplicates_Missing_Files_And_Limits()
    {
        using var ws = new TempWorkspace();
        var options = ws.Options();
        var validManifest = BuildStorageManifest("test.package", "1.0.0", "test-provider");
        var validZip = Path.Combine(ws.Root, "valid.zip");
        await File.WriteAllBytesAsync(validZip, BuildZip(("plugin.json", Utf8(validManifest)), ("OpenList.Plugin.Official.ReadOnlyStorage.dll", SampleAssembly(ReadOnlyAssembly))));

        var inspection = await PluginPackageInspector.InspectAsync(validZip, options);
        await Assert.That(inspection.Valid).IsTrue();
        await Assert.That(inspection.Manifest!.Id).IsEqualTo("test.package");
        await Assert.That(inspection.Sha256.Length).IsEqualTo(64);
        await Assert.That(inspection.ExpandedBytes).IsGreaterThan(0);

        // 路径越界。
        var traversal = Path.Combine(ws.Root, "traversal.zip");
        await File.WriteAllBytesAsync(traversal, BuildZip(
            ("plugin.json", Utf8(validManifest)),
            ("OpenList.Plugin.Official.ReadOnlyStorage.dll", SampleAssembly(ReadOnlyAssembly)),
            ("../evil.txt", [1, 2, 3])));
        inspection = await PluginPackageInspector.InspectAsync(traversal, options);
        await Assert.That(inspection.Valid).IsFalse();
        await Assert.That(inspection.Issues.Any(i => i.Code == "package.path")).IsTrue();

        // 重复路径（大小写不敏感）。
        var duplicate = Path.Combine(ws.Root, "dup.zip");
        await File.WriteAllBytesAsync(duplicate, BuildZip(
            ("plugin.json", Utf8(validManifest)),
            ("OpenList.Plugin.Official.ReadOnlyStorage.dll", SampleAssembly(ReadOnlyAssembly)),
            ("openlist.plugin.official.readonlystorage.dll", [1])));
        inspection = await PluginPackageInspector.InspectAsync(duplicate, options);
        await Assert.That(inspection.Issues.Any(i => i.Code == "package.duplicatePath")).IsTrue();

        // 缺少入口程序集。
        var missingEntry = Path.Combine(ws.Root, "missing-entry.zip");
        await File.WriteAllBytesAsync(missingEntry, BuildZip(("plugin.json", Utf8(validManifest))));
        inspection = await PluginPackageInspector.InspectAsync(missingEntry, options);
        await Assert.That(inspection.Issues.Any(i => i.Code == "package.missingEntryAssembly")).IsTrue();

        // 缺少 plugin.json。
        var missingManifest = Path.Combine(ws.Root, "missing-manifest.zip");
        await File.WriteAllBytesAsync(missingManifest, BuildZip(("a.txt", [1])));
        inspection = await PluginPackageInspector.InspectAsync(missingManifest, options);
        await Assert.That(inspection.Issues.Any(i => i.Code == "package.missingManifest")).IsTrue();

        // 符号链接条目。
        var symlink = Path.Combine(ws.Root, "symlink.zip");
        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                void Add(string name, byte[] data)
                {
                    var e = zip.CreateEntry(name);
                    using var s = e.Open();
                    s.Write(data);
                }
                Add("plugin.json", Utf8(validManifest));
                Add("OpenList.Plugin.Official.ReadOnlyStorage.dll", SampleAssembly(ReadOnlyAssembly));
                var link = zip.CreateEntry("link.dll");
                link.ExternalAttributes = unchecked((int)(0xA1FFu << 16));
            }
            await File.WriteAllBytesAsync(symlink, ms.ToArray());
        }
        inspection = await PluginPackageInspector.InspectAsync(symlink, options);
        await Assert.That(inspection.Issues.Any(i => i.Code == "package.symlink")).IsTrue();

        // 包大小 / 条目数 / 展开体积上限。
        var limited = ws.Options(o =>
        {
            o.MaxPackageBytes = 10;
        });
        inspection = await PluginPackageInspector.InspectAsync(validZip, limited);
        await Assert.That(inspection.Issues.Any(i => i.Code == "package.tooLarge")).IsTrue();

        var limitedEntries = ws.Options(o =>
        {
            o.MaxPackageEntries = 1;
        });
        inspection = await PluginPackageInspector.InspectAsync(validZip, limitedEntries);
        await Assert.That(inspection.Issues.Any(i => i.Code == "package.tooManyEntries")).IsTrue();

        var limitedExpanded = ws.Options(o =>
        {
            o.MaxExpandedBytes = 128;
        });
        inspection = await PluginPackageInspector.InspectAsync(validZip, limitedExpanded);
        await Assert.That(inspection.Issues.Any(i => i.Code == "package.expandedTooLarge")).IsTrue();
    }

    // ---------- 宿主加载与调用 ----------

    [Test]
    public async Task Host_Loads_Preinstalled_Plugins_And_Invokes_Storage_And_Scraper_Contracts()
    {
        using var ws = new TempWorkspace();
        ws.InstallPreinstalledSample("official.readonly-storage", "readonly-storage", ReadOnlyAssembly);
        // 离线刮削器的 plugin.json 在示例输出目录中被复制为 plugin.json；这里显式写入正确清单。
        var scraperDir = Path.Combine(ws.PreinstalledDir, "official", "offline-scraper");
        Directory.CreateDirectory(scraperDir);
        File.Copy(Path.Combine(Path.GetDirectoryName(typeof(PluginHostTests).Assembly.Location)!, ScraperAssembly),
            Path.Combine(scraperDir, ScraperAssembly), overwrite: true);
        File.WriteAllText(Path.Combine(scraperDir, "plugin.json"), BuildScraperManifest("official.offline-scraper", "1.0.0", "offline-sample"));

        await using var host = ws.NewHost();
        await host.LoadAsync();

        var descriptors = host.Describe();
        await Assert.That(descriptors.Count).IsEqualTo(2);
        var storageDesc = descriptors.Single(d => d.Id == "official.readonly-storage");
        await Assert.That(storageDesc.Status).IsEqualTo(PluginRuntimeStatus.Loaded);
        await Assert.That(storageDesc.Source).IsEqualTo("preinstalled");
        await Assert.That(storageDesc.ActiveVersion).IsEqualTo("1.0.0");
        await Assert.That(storageDesc.Capabilities.Single().Implemented).IsTrue();
        await Assert.That(descriptors.Single(d => d.Id == "official.offline-scraper").Status).IsEqualTo(PluginRuntimeStatus.Loaded);

        // 云盘契约调用：列目录 / 元数据 / 范围读取 / 明确不存在。
        await Assert.That(host.StorageProviders.ContainsKey("readonly-sample")).IsTrue();
        var provider = host.StorageProviders["readonly-sample"];
        await Assert.That(provider.PluginVersion).IsEqualTo("1.0.0");
        await using (var session = await provider.OpenMountAsync("default", "/"))
        {
            var listed = await session.ListAsync(new StorageListRequest { ParentPath = "/" }, default);
            await Assert.That(listed.Complete).IsTrue();
            await Assert.That(listed.Entries.Any(e => e.Name == "README.txt" && !e.IsDirectory)).IsTrue();
            await Assert.That(listed.Entries.Any(e => e.Name == "movies" && e.IsDirectory)).IsTrue();

            var stat = await session.StatAsync("/README.txt", default);
            await Assert.That(stat.Size).IsGreaterThan(0);
            await Assert.That(stat.StableId).IsNotNull();

            await using (var full = await session.OpenReadAsync("/README.txt", null, null, default))
            using (var reader = new StreamReader(full))
            {
                var text = await reader.ReadToEndAsync();
                await Assert.That(text.Contains("read-only storage sample", StringComparison.OrdinalIgnoreCase)).IsTrue();
            }
            await using (var slice = await session.OpenReadAsync("/README.txt", 2, 6, default))
            using (var reader = new StreamReader(slice))
            {
                await Assert.That(await reader.ReadToEndAsync()).IsEqualTo("enList");
            }

            var threw = false;
            try { await session.StatAsync("/missing.txt", default); }
            catch (PluginException ex) { threw = ex.Kind == PluginErrorKind.NotFound && !ex.Retryable; }
            await Assert.That(threw).IsTrue();

            // 只读插件未实现写入 / 移动可选能力。
            await Assert.That(session is IStorageWriteSession).IsFalse();
            await Assert.That(session is IStorageMoveSession).IsFalse();
        }

        // 刮削契约调用：搜索 / 详情 / 图片流。
        await Assert.That(host.ScraperProviders.ContainsKey("offline-sample")).IsTrue();
        var scraper = host.ScraperProviders["offline-sample"];
        var ctx = scraper.CreateContext("default");
        var search = await scraper.Plugin.SearchAsync(new ScraperSearchRequest { Context = ctx, Title = "OpenList Plugin Sample", Year = 2027 }, default);
        await Assert.That(search.Candidates.Count).IsEqualTo(1);
        await Assert.That(search.Candidates[0].Source).IsEqualTo("offline-sample");
        await Assert.That(search.Candidates[0].SourceId).IsEqualTo("sample-1");
        await Assert.That(search.Candidates[0].Confidence).IsEqualTo(1.0);

        var details = await scraper.Plugin.GetDetailsAsync(new ScraperDetailsRequest { Context = ctx, Source = "offline-sample", SourceId = "sample-1" }, default);
        await Assert.That(details.Fields["title"].Text).IsEqualTo("OpenList Plugin Sample");
        await Assert.That(details.Fields["year"].Integer).IsEqualTo(2027);
        await Assert.That(details.Genres!.Count).IsEqualTo(2);
        await Assert.That(details.People!.Count).IsEqualTo(2);
        await Assert.That(details.Artworks!.Any(a => a.Id == "poster")).IsTrue();

        await using (var artwork = await scraper.Plugin.OpenArtworkAsync(new ScraperArtworkRequest { Context = ctx, Source = "offline-sample", SourceId = "sample-1", ArtworkId = "poster" }, default))
        {
            await Assert.That(artwork.ContentType).IsEqualTo("image/svg+xml");
            using var ms = new MemoryStream();
            await artwork.Content.CopyToAsync(ms);
            await Assert.That(ms.Length).IsGreaterThan(0);
        }

        var artMissing = false;
        try
        {
            await scraper.Plugin.OpenArtworkAsync(new ScraperArtworkRequest { Context = ctx, Source = "offline-sample", SourceId = "sample-1", ArtworkId = "nope" }, default);
        }
        catch (PluginException ex) { artMissing = ex.Kind == PluginErrorKind.NotFound; }
        await Assert.That(artMissing).IsTrue();
    }

    [Test]
    public async Task Host_Isolates_Incompatible_Duplicate_And_Broken_Plugins()
    {
        using var ws = new TempWorkspace();
        var sampleDll = SampleAssembly(ReadOnlyAssembly);
        var entryName = ReadOnlyAssembly;

        void WritePackage(string folder, string manifestJson, byte[]? dll = null, string? assemblyFile = null)
        {
            var dir = Path.Combine(ws.PreinstalledDir, "official", folder);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "plugin.json"), manifestJson);
            if (dll is not null) File.WriteAllBytes(Path.Combine(dir, assemblyFile ?? entryName), dll);
        }

        WritePackage("a", BuildStorageManifest("test.alpha", "1.0.0", "dup-provider"), sampleDll);
        WritePackage("b", BuildStorageManifest("test.beta", "1.0.0", "dup-provider"), sampleDll);
        WritePackage("c", BuildStorageManifest("test.gamma", "1.0.0", "gamma-provider", sdkRange: ">=2.0.0"), sampleDll);
        WritePackage("d", BuildStorageManifest("test.delta", "1.0.0", "delta-provider", assembly: "Missing.dll"));
        WritePackage("e", BuildStorageManifest("test.epsilon", "1.0.0", "epsilon-provider", assembly: "Broken.dll"), [1, 2, 3, 4], "Broken.dll");
        WritePackage("f", BuildStorageManifest("test.zeta", "1.0.0", "zeta-provider"));
        // 未声明能力但实现 IStoragePlugin（入口类型不匹配声明）另见下方 G。
        WritePackage("g", BuildScraperManifest("test.eta", "1.0.0", "eta-provider", assembly: ReadOnlyAssembly, entryType: ReadOnlyEntryType), sampleDll); // 声明 scraper 但入口未实现

        await using var host = ws.NewHost();
        await host.LoadAsync();
        var map = host.Describe().ToDictionary(d => d.Id);

        await Assert.That(map["test.alpha"].Status).IsEqualTo(PluginRuntimeStatus.Loaded);
        await Assert.That(map["test.beta"].Status).IsEqualTo(PluginRuntimeStatus.DuplicateProvider);
        await Assert.That(map["test.beta"].ErrorMessage!).Contains("dup-provider");
        await Assert.That(map["test.gamma"].Status).IsEqualTo(PluginRuntimeStatus.Incompatible);
        await Assert.That(map["test.delta"].Status).IsEqualTo(PluginRuntimeStatus.LoadError);
        await Assert.That(map["test.delta"].ErrorCode).IsEqualTo("missingEntryAssembly");
        await Assert.That(map["test.epsilon"].Status).IsEqualTo(PluginRuntimeStatus.MissingDependency);
        await Assert.That(map["test.zeta"].Status).IsEqualTo(PluginRuntimeStatus.LoadError);
        await Assert.That(map["test.eta"].Status).IsEqualTo(PluginRuntimeStatus.LoadError);
        await Assert.That(map["test.eta"].ErrorCode).IsEqualTo("capability.notImplemented");

        // 失败的插件不注册提供方，正常插件仍可用。
        await Assert.That(host.StorageProviders.ContainsKey("dup-provider")).IsTrue();
        await Assert.That(host.StorageProviders["dup-provider"].PluginId).IsEqualTo("test.alpha");
        await Assert.That(host.StorageProviders.ContainsKey("gamma-provider")).IsFalse();
        await Assert.That(host.StorageProviders.ContainsKey("delta-provider")).IsFalse();
        await Assert.That(host.ScraperProviders.ContainsKey("eta-provider")).IsFalse();
    }

    [Test]
    public async Task Host_Skips_External_Plugins_When_Configured_But_Keeps_Config_And_State()
    {
        using var ws = new TempWorkspace();
        // 先安装一个外部插件。
        await using (var host = ws.NewHost())
        {
            var installer = NewInstaller(host, out _, out _);
            var zip = BuildPluginZip(BuildStorageManifest("external.sample", "1.0.0", "external-sample"), ReadOnlyAssembly);
            var preview = await PreviewZipAsync(installer, zip);
            await Assert.That(preview.Valid).IsTrue();
            await installer.ConfirmInstallAsync(preview.PreviewId, "req-skip-1");
        }
        // 正常启动可加载。
        await using (var host = ws.NewHost())
        {
            await host.LoadAsync();
            await Assert.That(host.Describe().Single(d => d.Id == "external.sample").Status).IsEqualTo(PluginRuntimeStatus.Loaded);
        }
        // 恢复入口：跳过全部外部插件。
        await using (var host = ws.NewHost(o => o.SkipExternal = true))
        {
            await host.LoadAsync();
            var descriptor = host.Describe().Single(d => d.Id == "external.sample");
            await Assert.That(descriptor.Status).IsEqualTo(PluginRuntimeStatus.Skipped);
            await Assert.That(descriptor.ErrorCode).IsEqualTo("skipped.external");
            await Assert.That(host.StorageProviders.Count).IsEqualTo(0);
            await Assert.That(File.Exists(Path.Combine(ws.DataDir, "packages", "external.sample", "1.0.0", "plugin.json"))).IsTrue();
        }
    }

    // ---------- 安装 / 升级 / 回退 / 停用 / 卸载 ----------

    [Test]
    public async Task Installer_Supports_Install_Upgrade_Rollback_Disable_Enable_Uninstall_And_Replay()
    {
        using var ws = new TempWorkspace();
        await using (var host = ws.NewHost())
        {
            await host.LoadAsync();
            var installer = NewInstaller(host, out var state, out _);
            var v1Zip = BuildPluginZip(BuildStorageManifest("external.sample", "1.0.0", "external-sample"), ReadOnlyAssembly);

            // 预检：列出能力、信任提示与待重启。
            var preview = await PreviewZipAsync(installer, v1Zip);
            await Assert.That(preview.Valid).IsTrue();
            await Assert.That(preview.RequiresRestart).IsTrue();
            await Assert.That(preview.Capabilities.Single().Type).IsEqualTo("storage");
            await Assert.That(preview.Issues.Any(i => i.Code == "install.requiresRestart")).IsTrue();
            await Assert.That(preview.TrustNotice).Contains("服务进程内运行");

            // 确认安装；相同 requestId 重放返回第一次结果。
            var confirmed = await installer.ConfirmInstallAsync(preview.PreviewId, "req-install-1");
            await Assert.That(confirmed.PluginId).IsEqualTo("external.sample");
            await Assert.That(confirmed.Version).IsEqualTo("1.0.0");
            await Assert.That(confirmed.RequiresRestart).IsTrue();
            var replay = await installer.ConfirmInstallAsync(preview.PreviewId, "req-install-1");
            await Assert.That(replay.Version).IsEqualTo("1.0.0");
            await Assert.That(state.Load().Plugins["external.sample"].PendingVersion).IsEqualTo("1.0.0");

            // 相同 requestId 提交不同内容 → 冲突。
            var otherZip = BuildPluginZip(BuildStorageManifest("external.sample", "1.0.0", "external-sample"), ReadOnlyAssembly);
            var otherPreview = await PreviewZipAsync(installer, otherZip);
            // 同版本已安装，预览应给出冲突；即便绕过，requestId 不同内容也冲突。
            await Assert.That(otherPreview.Valid).IsFalse();
            await Assert.That(otherPreview.Issues.Any(i => i.Code == "conflict.versionExists")).IsTrue();
            var replayConflict = false;
            try { await installer.ConfirmInstallAsync(otherPreview.PreviewId, "req-install-1"); }
            catch (PluginHostException ex) { replayConflict = ex.Code == PluginHostErrorCode.Conflict; }
            await Assert.That(replayConflict).IsTrue();

            // 确认后、重启前：宿主描述显示待生效版本。
            var pending = host.Describe().Single(d => d.Id == "external.sample");
            await Assert.That(pending.Status).IsEqualTo(PluginRuntimeStatus.PendingRestart);
            await Assert.That(pending.RequiresRestart).IsTrue();
            await Assert.That(pending.PendingVersion).IsEqualTo("1.0.0");
        }

        // 重启：加载新安装的外部插件。
        await using (var host = ws.NewHost())
        {
            await host.LoadAsync();
            var descriptor = host.Describe().Single(d => d.Id == "external.sample");
            await Assert.That(descriptor.Status).IsEqualTo(PluginRuntimeStatus.Loaded);
            await Assert.That(descriptor.ActiveVersion).IsEqualTo("1.0.0");
            await Assert.That(descriptor.PendingVersion).IsNull();
            await Assert.That(descriptor.RequiresRestart).IsFalse();
            await Assert.That(host.StorageProviders.ContainsKey("external-sample")).IsTrue();
        }

        // 升级到 1.0.1。
        await using (var host = ws.NewHost())
        {
            await host.LoadAsync();
            var installer = NewInstaller(host, out var state, out _);
            var v2Zip = BuildPluginZip(BuildStorageManifest("external.sample", "1.0.1", "external-sample"), ReadOnlyAssembly);
            var preview = await PreviewZipAsync(installer, v2Zip);
            await Assert.That(preview.Valid).IsTrue();
            await Assert.That(preview.IsUpgrade).IsTrue();
            await Assert.That(preview.UpgradeFromVersion).IsEqualTo("1.0.0");
            var confirmed = await installer.ConfirmInstallAsync(preview.PreviewId, "req-install-2");
            await Assert.That(confirmed.PreviousVersion).IsEqualTo("1.0.0");
            await Assert.That(state.Load().Plugins["external.sample"].PreviousVersion).IsEqualTo("1.0.0");
            // 已加载版本与待生效版本并列。
            var desc = host.Describe().Single(d => d.Id == "external.sample");
            await Assert.That(desc.ActiveVersion).IsEqualTo("1.0.0");
            await Assert.That(desc.PendingVersion).IsEqualTo("1.0.1");
            await Assert.That(desc.RequiresRestart).IsTrue();
        }

        await using (var host = ws.NewHost())
        {
            await host.LoadAsync();
            var desc = host.Describe().Single(d => d.Id == "external.sample");
            await Assert.That(desc.ActiveVersion).IsEqualTo("1.0.1");
            await Assert.That(desc.PreviousVersion).IsEqualTo("1.0.0");

            // 回退到 1.0.0：先预览影响，再凭预览确认。
            var installer = NewInstaller(host, out _, out _);
            var rollbackPreview = installer.PreviewAction("external.sample", "rollback");
            await Assert.That(rollbackPreview.Action).IsEqualTo("rollback");
            await Assert.That(rollbackPreview.ToVersion).IsEqualTo("1.0.0");
            await Assert.That(rollbackPreview.FromVersion).IsEqualTo("1.0.1");
            await Assert.That(rollbackPreview.RequiresRestart).IsTrue();
            var rollback = installer.ConfirmAction(rollbackPreview.PreviewId, "req-rollback-1");
            await Assert.That(rollback.TargetVersion).IsEqualTo("1.0.0");
            // 重放同一 requestId 返回第一次结果。
            var replay = installer.ConfirmAction(rollbackPreview.PreviewId, "req-rollback-1");
            await Assert.That(replay.TargetVersion).IsEqualTo("1.0.0");

            // 预览过期 / 已消费的二次确认：无回执的不同 requestId 被拒绝。
            var reused = false;
            try { installer.ConfirmAction(rollbackPreview.PreviewId, "req-rollback-2"); }
            catch (PluginHostException ex) { reused = ex.Code == PluginHostErrorCode.NotFound; }
            await Assert.That(reused).IsTrue();
        }

        await using (var host = ws.NewHost())
        {
            await host.LoadAsync();
            await Assert.That(host.Describe().Single(d => d.Id == "external.sample").ActiveVersion).IsEqualTo("1.0.0");

            var installer = NewInstaller(host, out var state, out _);
            // 停用（保留配置与状态）。
            var settings = host.SettingsStore;
            await settings.SaveAsync("external.sample", "default", new PluginManifest
            {
                Id = "external.sample",
                Settings = [new PluginSettingField { Key = "note", Kind = PluginSettingKind.String }],
            }, new Dictionary<string, JsonElement> { ["note"] = Json("keep-me") }, 0);
            var rejectedUninstall = false;
            try { installer.PreviewAction("external.sample", "uninstall"); }
            catch (PluginHostException ex) { rejectedUninstall = ex.Code == PluginHostErrorCode.Conflict; }
            await Assert.That(rejectedUninstall).IsTrue();
            var disablePreview = installer.PreviewAction("external.sample", "disable");
            await Assert.That(disablePreview.Affects.Any(a => a.Contains("保留"))).IsTrue();
            installer.ConfirmAction(disablePreview.PreviewId, "req-disable-1");
            await Assert.That(state.Load().Plugins["external.sample"].Enabled).IsFalse();
            await Assert.That(settings.GetRawValues("external.sample", "default")["note"]).IsEqualTo("keep-me");
        }

        // 重启后停用：不加载、不注册，配置保留。
        await using (var host = ws.NewHost())
        {
            await host.LoadAsync();
            var desc = host.Describe().Single(d => d.Id == "external.sample");
            await Assert.That(desc.Status).IsEqualTo(PluginRuntimeStatus.Disabled);
            await Assert.That(desc.Enabled).IsFalse();
            await Assert.That(host.StorageProviders.Count).IsEqualTo(0);
            await Assert.That(host.SettingsStore.GetRawValues("external.sample", "default")["note"]).IsEqualTo("keep-me");

            // 重新启用，然后卸载。
            var installer = NewInstaller(host, out var state, out _);
            var enablePreview = installer.PreviewAction("external.sample", "enable", "1.0.1");
            installer.ConfirmAction(enablePreview.PreviewId, "req-enable-1");
            await Assert.That(state.Load().Plugins["external.sample"].Enabled).IsTrue();
            await Assert.That(state.Load().Plugins["external.sample"].DesiredVersion).IsEqualTo("1.0.1");

            var uninstallPreview = installer.PreviewAction("external.sample", "uninstall");
            var uninstalled = installer.ConfirmAction(uninstallPreview.PreviewId, "req-uninstall-1");
            await Assert.That(uninstalled.Action).IsEqualTo("uninstall");
            await Assert.That(state.Load().Plugins.ContainsKey("external.sample")).IsFalse();
            // 已加载程序集仍被占用时包目录进入待删除队列，下次启动清理；未占用则当场删除。
            var packageDir = Path.Combine(ws.DataDir, "packages", "external.sample");
            var pendingFile = Path.Combine(ws.DataDir, "pending-deletions.txt");
            await Assert.That(!Directory.Exists(packageDir) || new PluginStateStore(ws.Options()).Load().PendingRemovals.Contains(Path.GetFileName(packageDir))).IsTrue();
            // 卸载默认保留配置。
            await Assert.That(host.SettingsStore.GetRawValues("external.sample", "default")["note"]).IsEqualTo("keep-me");
        }

        await using (var host = ws.NewHost())
        {
            await host.LoadAsync();
            await Assert.That(host.Describe().Count).IsEqualTo(0);
            await Assert.That(host.StorageProviders.Count).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Installer_Precheck_Flags_Conflicts_Aliases_Reserved_Names_And_Unknown_Actions()
    {
        using var ws = new TempWorkspace();
        ws.InstallPreinstalledSample("official.readonly-storage", "readonly-storage", ReadOnlyAssembly);
        await using var host = ws.NewHost();
        await host.LoadAsync();
        var installer = NewInstaller(host, out _, out _);

        // 第三方声明旧别名被拒绝。
        var aliasPreview = await PreviewZipAsync(installer,
            BuildPluginZip(BuildStorageManifest("third.alias", "1.0.0", "third-alias", legacyAliases: ["Local"]), ReadOnlyAssembly));
        await Assert.That(aliasPreview.Valid).IsFalse();
        await Assert.That(aliasPreview.Issues.Any(i => i.Code == "compat.alias")).IsTrue();

        // 占用现有驱动名（保留清单）被拒绝。
        var reservedPreview = await PreviewZipAsync(installer,
            BuildPluginZip(BuildStorageManifest("third.reserved", "1.0.0", "tmdb"), ReadOnlyAssembly));
        await Assert.That(reservedPreview.Valid).IsFalse();
        await Assert.That(reservedPreview.Issues.Any(i => i.Code == "compat.reserved")).IsTrue();

        // 外部包占用预装包 ID 被拒绝。
        var shadowPreview = await PreviewZipAsync(installer,
            BuildPluginZip(BuildStorageManifest("official.readonly-storage", "1.0.9", "shadow-provider"), ReadOnlyAssembly));
        await Assert.That(shadowPreview.Valid).IsFalse();
        await Assert.That(shadowPreview.Issues.Any(i => i.Code == "conflict.pluginId")).IsTrue();

        // 与预装插件提供方 ID 重复。
        var duplicatePreview = await PreviewZipAsync(installer,
            BuildPluginZip(BuildStorageManifest("third.duplicate", "1.0.0", "readonly-sample"), ReadOnlyAssembly));
        await Assert.That(duplicatePreview.Valid).IsFalse();
        await Assert.That(duplicatePreview.Issues.Any(i => i.Code == "conflict.provider")).IsTrue();

        // 未知操作 / 不存在的插件 / 预览不存在。
        var badAction = false;
        try { installer.PreviewAction("official.readonly-storage", "explode"); }
        catch (PluginHostException ex) { badAction = ex.Code == PluginHostErrorCode.InvalidRequest; }
        await Assert.That(badAction).IsTrue();

        var missingPlugin = false;
        try { installer.PreviewAction("no.such.plugin", "disable"); }
        catch (PluginHostException ex) { missingPlugin = ex.Code == PluginHostErrorCode.NotFound; }
        await Assert.That(missingPlugin).IsTrue();

        var missingPreview = false;
        try { installer.ConfirmAction("nope", "req-x"); }
        catch (PluginHostException ex) { missingPreview = ex.Code == PluginHostErrorCode.NotFound; }
        await Assert.That(missingPreview).IsTrue();

        // 预装插件不能卸载。
        var preinstalledUninstall = false;
        try { installer.PreviewAction("official.readonly-storage", "uninstall"); }
        catch (PluginHostException ex) { preinstalledUninstall = ex.Code == PluginHostErrorCode.Conflict; }
        await Assert.That(preinstalledUninstall).IsTrue();
    }


    [Test]
    public async Task Plugin_Package_Rejects_Pathlike_Versions_Device_Names_And_Malformed_Manifest()
    {
        using var ws = new TempWorkspace();
        await using var host = ws.NewHost(o => o.OfficialPluginIds.Add("official.claimed"));
        await host.LoadAsync();
        var installer = NewInstaller(host, out var state, out _);

        foreach (var version in new[] { "1.0.0+../../escape", "1.0.0-../bad", "1.0.0-01", "01.0.0", "1.0.0+", "1.0.0-abc..x", "1.0.0 " })
        {
            await Assert.That(PluginSemVer.TryParse(version, out _)).IsFalse();
            var preview = await PreviewZipAsync(installer, BuildPluginZip(
                BuildStorageManifest("external.bad", version, "sample"), ReadOnlyAssembly));
            await Assert.That(preview.Valid).IsFalse();
            await Assert.That(preview.Issues.Any(i => i.Code == "manifest.version")).IsTrue();
        }
        await Assert.That(PluginSemVer.TryParse("1.0.0-beta.2+build.01", out _)).IsTrue();
        await Assert.That(PluginSemVer.Parse("1.0.0-999999999999").CompareTo(PluginSemVer.Parse("1.0.0-1000000000000"))).IsLessThan(0);

        var manifest = BuildStorageManifest("external.good", "1.0.0", "sample");
        foreach (var entries in new (string Name, byte[] Content)[][]
        {
            [("NUL.txt", [1])],
            [("nested/COM1.dll", [1])],
            [("folder", [1]), ("FOLDER/child.txt", [1])],
            [("folder/child.txt", [1]), ("folder", [1])],
            [("folder/", []), ("FOLDER", [1])],
        })
        {
            var zip = BuildZip(new (string, byte[])[]
                { ("plugin.json", Utf8(manifest)), (ReadOnlyAssembly, SampleAssembly(ReadOnlyAssembly)) }.Concat(entries).ToArray());
            var preview = await PreviewZipAsync(installer, zip);
            await Assert.That(preview.Valid).IsFalse();
            await Assert.That(preview.Issues.Any(i => i.Code is "package.path" or "package.duplicatePath")).IsTrue();
        }

        var corrupted = JsonSerializer.Deserialize<PluginManifest>(manifest,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        corrupted.DisplayName = null!;
        corrupted.Capabilities = [null!];
        corrupted.Settings = [null!];
        var malformed = await PreviewZipAsync(installer, BuildPluginZip(
            JsonSerializer.Serialize(corrupted, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), ReadOnlyAssembly));
        await Assert.That(malformed.Valid).IsFalse();
        await Assert.That(malformed.Issues.Any(i => i.Code == "capability.invalid")).IsTrue();

        var fakeOfficial = await PreviewZipAsync(installer, BuildPluginZip(
            BuildStorageManifest("official.claimed", "1.0.0", "tmdb", legacyAliases: ["tmdb"]), ReadOnlyAssembly));
        await Assert.That(fakeOfficial.Valid).IsFalse();
        await Assert.That(fakeOfficial.Official).IsFalse();
        await Assert.That(fakeOfficial.Issues.Any(i => i.Code == "compat.officialId")).IsTrue();
        await Assert.That(fakeOfficial.Issues.Any(i => i.Code == "compat.reserved")).IsTrue();
        await Assert.That(fakeOfficial.Issues.Any(i => i.Code == "compat.alias")).IsTrue();
        await Assert.That(state.Load().Plugins.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Plugin_Install_And_Actions_Bind_Session_Reviewed_State_And_Exact_Receipt()
    {
        using var ws = new TempWorkspace();
        await using var host = ws.NewHost();
        await host.LoadAsync();
        var installer = NewInstaller(host, out var state, out _);
        var zip = BuildPluginZip(BuildStorageManifest("external.session", "1.0.0", "session-sample"), ReadOnlyAssembly);

        async Task<PluginInstallPreview> MakePreview(string actor)
        {
            await using var stream = new MemoryStream(zip);
            return await installer.CreateInstallPreviewAsync(stream, zip.Length, actor: actor);
        }
        async Task ExpectError(Func<Task> action, PluginHostErrorCode expected)
        {
            PluginHostErrorCode? found = null;
            try { await action(); }
            catch (PluginHostException ex) { found = ex.Code; }
            await Assert.That(found).IsEqualTo(expected);
        }
        var preview = await MakePreview("session-a");
        var stale = await MakePreview("session-a");
        await ExpectError(() => installer.ConfirmInstallAsync("../outside", "path-id", actor: "session-a"), PluginHostErrorCode.NotFound);
        await ExpectError(() => installer.ConfirmInstallAsync(preview.PreviewId, "cross-session", actor: "session-b"), PluginHostErrorCode.NotFound);
        await ExpectError(() => installer.ConfirmInstallAsync(preview.PreviewId, null, actor: "session-a"), PluginHostErrorCode.InvalidRequest);
        await Assert.That(state.Load().Plugins.Count).IsEqualTo(0);

        var outcomes = await Task.WhenAll(
            installer.ConfirmInstallAsync(preview.PreviewId, "same-request", actor: "session-a"),
            installer.ConfirmInstallAsync(preview.PreviewId, "same-request", actor: "session-a"));
        await Assert.That(outcomes.All(r => r.PluginId == "external.session" && r.Version == "1.0.0")).IsTrue();
        await Assert.That(state.Load().Plugins.Count).IsEqualTo(1);
        await ExpectError(() => installer.ConfirmInstallAsync(stale.PreviewId, "stale-install", actor: "session-a"), PluginHostErrorCode.Conflict);
        await ExpectError(() => installer.ConfirmInstallAsync(preview.PreviewId, "same-request", actor: "session-b"), PluginHostErrorCode.Conflict);

        var disable = installer.PreviewAction("external.session", "disable", actor: "session-a");
        var staleDisable = installer.PreviewAction("external.session", "disable", actor: "session-a");
        Task Confirm(string id, string request, string plugin, string action, string actor) =>
            Task.Run(() => installer.ConfirmAction(id, request, plugin, action, actor));
        await ExpectError(() => Confirm(disable.PreviewId, "wrong-owner", "external.session", "disable", "session-b"), PluginHostErrorCode.NotFound);
        await ExpectError(() => Confirm(disable.PreviewId, "wrong-action", "external.session", "uninstall", "session-a"), PluginHostErrorCode.Conflict);
        await ExpectError(() => Confirm(disable.PreviewId, "wrong-plugin", "external.other", "disable", "session-a"), PluginHostErrorCode.NotFound);
        await Assert.That(state.Load().Plugins["external.session"].Enabled).IsTrue();
        await Confirm(disable.PreviewId, "disable-owned", "external.session", "disable", "session-a");
        await ExpectError(() => Confirm(disable.PreviewId, "disable-owned", "external.other", "disable", "session-a"), PluginHostErrorCode.NotFound);
        await ExpectError(() => Confirm(disable.PreviewId, "disable-owned", "external.session", "uninstall", "session-a"), PluginHostErrorCode.Conflict);
        await ExpectError(() => Confirm(staleDisable.PreviewId, "stale-disable", "external.session", "disable", "session-a"), PluginHostErrorCode.Conflict);
        await Assert.That(state.Load().Plugins["external.session"].Enabled).IsFalse();
        var replay = installer.ConfirmAction(disable.PreviewId, "disable-owned", "external.session", "disable", "session-a");
        await Assert.That(replay.Action).IsEqualTo("disable");
    }

    [Test]
    public async Task Plugin_Rejects_Mismatched_Installed_Identity_And_Corrupt_Ledgers_Without_Overwriting()
    {
        using var ws = new TempWorkspace();
        ws.InstallPreinstalledSample("official.readonly-storage", "readonly-storage", ReadOnlyAssembly);
        await using (var host = ws.NewHost())
        {
            await host.LoadAsync();
            var installer = NewInstaller(host, out _, out _);
            var zip = BuildPluginZip(BuildStorageManifest("external.identity", "1.0.0", "identity-sample"), ReadOnlyAssembly);
            var preview = await PreviewZipAsync(installer, zip);
            await installer.ConfirmInstallAsync(preview.PreviewId, "identity-install");
            var disable = installer.PreviewAction("official.readonly-storage", "disable");
            installer.ConfirmAction(disable.PreviewId, "official-disable");
        }
        var package = Path.Combine(ws.DataDir, "packages", "external.identity", "1.0.0");
        await File.WriteAllTextAsync(Path.Combine(package, "plugin.json"),
            BuildStorageManifest("external.identity", "1.0.9", "identity-sample"));
        await using (var host = ws.NewHost())
        {
            await host.LoadAsync();
            await Assert.That(host.StorageProviders.Count).IsEqualTo(0);
            await Assert.That(host.Diagnostics.Any(d => d.Code == "manifest.identityMismatch")).IsTrue();
            await Assert.That(host.Describe().Single(d => d.Id == "external.identity").Status).IsEqualTo(PluginRuntimeStatus.LoadError);
        }

        var sentinel = Path.Combine(ws.DataDir, "packages", "external.identity", "retain.txt");
        await File.WriteAllTextAsync(sentinel, "retain this synthetic file");
        PluginPendingDeletions.Enqueue(ws.DataDir, Path.GetDirectoryName(sentinel)!);
        var ledger = Path.Combine(ws.DataDir, "plugins-state.json");
        await File.WriteAllTextAsync(ledger, "{ broken");
        var original = await File.ReadAllBytesAsync(ledger);
        await using (var host = ws.NewHost())
        {
            await host.LoadAsync();
            await Assert.That(host.StorageProviders.Count).IsEqualTo(0);
            await Assert.That(host.Diagnostics.Any(d => d.Code == "state.unavailable")).IsTrue();
            await Assert.That(File.Exists(sentinel)).IsTrue();
            await Assert.That((await File.ReadAllBytesAsync(ledger)).SequenceEqual(original)).IsTrue();
        }

        var options = ws.Options();
        var settingDir = Path.Combine(ws.DataDir, "settings", "external.identity");
        Directory.CreateDirectory(settingDir);
        var settingFile = Path.Combine(settingDir, "default.json");
        await File.WriteAllTextAsync(settingFile, "{broken");
        var settingBytes = await File.ReadAllBytesAsync(settingFile);
        var settings = new PluginSettingsStore(options);
        var rejected = false;
        try
        {
            await settings.SaveAsync("external.identity", "default",
                new PluginManifest { Id = "external.identity", Settings = [new PluginSettingField { Key = "note" }] },
                Dict(("note", Json("overwrite"))), 0);
        }
        catch (PluginHostException ex) { rejected = ex.Code == PluginHostErrorCode.Unavailable; }
        await Assert.That(rejected).IsTrue();
        await Assert.That((await File.ReadAllBytesAsync(settingFile)).SequenceEqual(settingBytes)).IsTrue();
    }

    // ---------- 实例配置 ----------

    [Test]
    public async Task Settings_Store_Validates_Masks_Secrets_And_Detects_Revision_Conflict()
    {
        using var ws = new TempWorkspace();
        var options = ws.Options();
        var store = new PluginSettingsStore(options);
        var manifest = new PluginManifest
        {
            Id = "settings.sample",
            Version = "1.0.0",
            Settings =
            [
                new PluginSettingField { Key = "apiToken", Kind = PluginSettingKind.Secret, Required = true, Sensitive = true, Label = new() { ["zh-CN"] = "令牌" } },
                new PluginSettingField { Key = "timeout", Kind = PluginSettingKind.Number, Required = true, Min = 1, Max = 60 },
                new PluginSettingField { Key = "mode", Kind = PluginSettingKind.Select, Required = true, RestartRequired = false,
                    Options = [new PluginSettingOption { Value = "local" }, new PluginSettingOption { Value = "cloud" }] },
                new PluginSettingField { Key = "endpoint", Kind = PluginSettingKind.String, MaxLength = 32 },
            ],
        };

        async Task AssertInvalid(Dictionary<string, JsonElement> values, long expected = 0, string? contains = null)
        {
            string? message = null;
            try { await store.SaveAsync("settings.sample", "default", manifest, values, expected); }
            catch (PluginHostException ex) { message = ex.Message; }
            await Assert.That(message).IsNotNull();
            if (contains is not null) await Assert.That(message!).Contains(contains);
        }

        // 必填缺失 / 数字越界 / 非法选项 / 未知字段。
        await AssertInvalid(Dict(("timeout", JsonNumber(10)), ("mode", Json("local"))), contains: "apiToken");
        await AssertInvalid(Dict(("apiToken", Json("t")), ("timeout", JsonNumber(99)), ("mode", Json("local"))), contains: "timeout");
        await AssertInvalid(Dict(("apiToken", Json("t")), ("timeout", JsonNumber(10)), ("mode", Json("weird"))), contains: "mode");
        await AssertInvalid(Dict(("apiToken", Json("t")), ("timeout", JsonNumber(10)), ("mode", Json("local")), ("extra", Json("x"))), contains: "extra");
        await AssertInvalid(Dict(("apiToken", Json("t")), ("timeout", Json("abc")), ("mode", Json("local"))), contains: "timeout");

        var saved = await store.SaveAsync("settings.sample", "default", manifest,
            Dict(("apiToken", Json("secret-value")), ("timeout", JsonNumber(30)), ("mode", Json("local")), ("endpoint", Json("https://example.invalid"))), 0);
        await Assert.That(saved.RequiresRestart).IsTrue();
        await Assert.That(saved.Form.Revision).IsEqualTo(1);
        var tokenField = saved.Form.Fields.Single(f => f.Key == "apiToken");
        await Assert.That(tokenField.Value).IsNull();
        await Assert.That(tokenField.HasValue).IsTrue();
        await Assert.That(saved.Form.Fields.Single(f => f.Key == "timeout").Value).IsEqualTo("30");
        await Assert.That(store.GetRawValues("settings.sample", "default")["apiToken"]).IsEqualTo("secret-value");

        // 敏感字段空值 / 未提交表示未改动；非重启字段变更不要求重启。
        var second = await store.SaveAsync("settings.sample", "default", manifest,
            Dict(("apiToken", Json("")), ("timeout", JsonNumber(30)), ("mode", Json("cloud")), ("endpoint", Json("https://example.invalid"))), 1);
        await Assert.That(second.RequiresRestart).IsFalse();
        await Assert.That(second.Form.Revision).IsEqualTo(2);
        await Assert.That(store.GetRawValues("settings.sample", "default")["apiToken"]).IsEqualTo("secret-value");
        await Assert.That(second.Form.Fields.Single(f => f.Key == "mode").Value).IsEqualTo("cloud");

        // 过期修订号冲突。
        var conflict = false;
        try
        {
            await store.SaveAsync("settings.sample", "default", manifest,
                Dict(("apiToken", Json("x")), ("timeout", JsonNumber(30)), ("mode", Json("cloud"))), 1);
        }
        catch (PluginHostException ex) { conflict = ex.Code == PluginHostErrorCode.Conflict; }
        await Assert.That(conflict).IsTrue();

        // 实例之间互不影响；实例 ID 非法被拒绝。
        var other = await store.ReadAsync("settings.sample", "mount-2");
        await Assert.That(other.Revision).IsEqualTo(0);
        await Assert.That(other.Values.Count).IsEqualTo(0);
        var invalidInstance = false;
        try { await store.ReadAsync("settings.sample", "../escape"); }
        catch (PluginHostException ex) { invalidInstance = ex.Code == PluginHostErrorCode.InvalidRequest; }
        await Assert.That(invalidInstance).IsTrue();
    }


    private sealed class GuardFixtureWriteMove : IStorageWriteSession, IStorageMoveSession
    {
        public int Writes, Moves;
        public string? StableStorageId => "synthetic-only";
        public Task<StorageListResult> ListAsync(StorageListRequest request, CancellationToken ct) => Task.FromResult(new StorageListResult());
        public Task<StorageObjectInfo> StatAsync(string path, CancellationToken ct) => Task.FromResult(new StorageObjectInfo { Path = path });
        public Task<Stream> OpenReadAsync(string path, long? offset, long? length, CancellationToken ct) => Task.FromResult<Stream>(new MemoryStream([1]));
        public Task<StorageWriteResult> WriteAsync(StorageWriteRequest request, CancellationToken ct)
        { Writes++; return Task.FromResult(new StorageWriteResult { Outcome = StorageWriteOutcome.Created }); }
        public Task<StorageMoveResult> MoveAsync(StorageMoveRequest request, CancellationToken ct)
        { Moves++; return Task.FromResult(new StorageMoveResult { Moved = true }); }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Test]
    public async Task Loaded_Provider_And_Retained_Sessions_Hot_Disable_Without_Revival_Or_Forced_Abort()
    {
        using var ws = new TempWorkspace();
        ws.InstallPreinstalledSample("official.readonly-storage", "readonly-storage", ReadOnlyAssembly);
        ws.InstallPreinstalledSample("official.offline-scraper", "offline-scraper", ScraperAssembly,
            BuildScraperManifest("official.offline-scraper", "1.0.0", "offline-sample"));
        const string storageId = "official.readonly-storage", scraperId = "official.offline-scraper";
        await using var host = ws.NewHost();
        await host.LoadAsync();
        var installer = NewInstaller(host, out _, out _);
        var storage = host.StorageProviders["readonly-sample"];
        var scraper = host.ScraperProviders["offline-sample"];
        var initial = host.Find(storageId)!;
        var fixture = new GuardFixtureWriteMove();
        await using var writeMove = await host.DispatchWithLifetimeAsync(initial, admission =>
            GuardedStorageSession.WrapAsync(host, initial, fixture, admission), default);
        await Assert.That(writeMove is IStorageWriteSession && writeMove is IStorageMoveSession).IsTrue();
        await ((IStorageWriteSession)writeMove).WriteAsync(new StorageWriteRequest { Path="/synthetic" }, default);
        await ((IStorageMoveSession)writeMove).MoveAsync(new StorageMoveRequest { SourcePath="/synthetic", DestinationPath="/synthetic-2" }, default);
        await Assert.That(initial.DispatchAvailable).IsTrue();
        await Assert.That(initial.Capabilities.Single().DispatchAvailable).IsTrue();
        await using var session = await storage.OpenMountAsync("default", "/");
        await using var stream = await session.OpenReadAsync("/README.txt", null, null, default);
        var ctx = scraper.CreateContext();
        await Assert.That(ctx.Settings is System.Collections.ObjectModel.ReadOnlyDictionary<string, string?>).IsTrue();
        async Task Denied(Func<Task> perform)
        {
            var rejected = false;
            try { await perform(); }
            catch (PluginException ex) { rejected = ex.Kind == PluginErrorKind.TemporarilyUnavailable && !ex.Retryable; }
            await Assert.That(rejected).IsTrue();
        }
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inflight = host.DispatchAsync(initial, async () =>
        {
            entered.SetResult();
            await release.Task;
            return 1;
        }, default);
        await entered.Task;
        try
        {
            var disabled = installer.PreviewAction(storageId, "disable");
            installer.ConfirmAction(disabled.PreviewId, "hot-disable-storage");
            var current = host.Find(storageId)!;
            await Assert.That(current.DispatchQuiesced).IsTrue();
            await Assert.That(current.DispatchAvailable).IsFalse();
            await Assert.That(current.Capabilities.Single().Implemented).IsTrue();
            await Assert.That(current.Capabilities.Single().DispatchAvailable).IsFalse();
            await Assert.That(current.ActiveDispatchCount).IsEqualTo(1);
            await Assert.That(host.TryGetStorageProvider("readonly-sample", out _)).IsFalse();
            await Denied(() => storage.OpenMountAsync("default", "/"));
            await Denied(() => session.StatAsync("/README.txt", default));
            await Denied(() => session.ListAsync(new StorageListRequest { ParentPath = "/" }, default));
            await Denied(() => session.OpenReadAsync("/README.txt", null, null, default));
            await Denied(() => ((IStorageWriteSession)writeMove).WriteAsync(new StorageWriteRequest { Path="/synthetic" }, default));
            await Denied(() => ((IStorageMoveSession)writeMove).MoveAsync(new StorageMoveRequest { SourcePath="/synthetic", DestinationPath="/synthetic-2" }, default));
            await Assert.That(fixture.Writes).IsEqualTo(1);
            await Assert.That(fixture.Moves).IsEqualTo(1);
            // Previously granted read stream is allowed to drain without invoking a fresh plugin call.
            using var reader = new StreamReader(stream, leaveOpen: true);
            await Assert.That((await reader.ReadToEndAsync()).Contains("read-only storage sample", StringComparison.OrdinalIgnoreCase)).IsTrue();
            await Assert.That(session is IStorageWriteSession).IsFalse();
            await Assert.That(session is IStorageMoveSession).IsFalse();
            var enable = installer.PreviewAction(storageId, "enable");
            installer.ConfirmAction(enable.PreviewId, "hot-enable-storage");
            await Assert.That(host.Find(storageId)!.Status).IsEqualTo(PluginRuntimeStatus.PendingRestart);
            await Denied(() => storage.OpenMountAsync("default", "/"));
            await Assert.That(host.TryGetStorageProvider("readonly-sample", out _)).IsFalse();
            // The unrelated scraper remains available until its own admin-confirmed disable.
            await Assert.That(host.TryGetScraperProvider("offline-sample", out _)).IsTrue();
            await scraper.Plugin.SearchAsync(new ScraperSearchRequest { Context = ctx, Title = "OpenList Plugin Sample", Year = 2027 }, default);
            var disableScraper = installer.PreviewAction(scraperId, "disable");
            installer.ConfirmAction(disableScraper.PreviewId, "hot-disable-scraper");
            await Denied(() => scraper.Plugin.SearchAsync(new ScraperSearchRequest { Context = ctx, Title = "OpenList Plugin Sample" }, default));
            await Denied(() => scraper.Plugin.GetDetailsAsync(new ScraperDetailsRequest { Context = ctx, Source = "offline-sample", SourceId = "sample-1" }, default));
            await Denied(() => scraper.Plugin.OpenArtworkAsync(new ScraperArtworkRequest { Context=ctx, Source="offline-sample", SourceId="sample-1", ArtworkId="poster" }, default));
            await Assert.That(host.TryGetScraperProvider("offline-sample", out _)).IsFalse();
        }
        finally { release.TrySetResult(); }
        await Assert.That(await inflight).IsEqualTo(1);
        var finished = host.Find(storageId)!;
        await Assert.That(finished.ActiveDispatchCount).IsEqualTo(0);
        await Assert.That(finished.CompletedDispatchCount).IsEqualTo(6);
        await Assert.That(finished.FailedDispatchCount).IsEqualTo(0);
        await using var restarted = ws.NewHost();
        await restarted.LoadAsync();
        await Assert.That(restarted.Find(storageId)!.DispatchAvailable).IsTrue();
        await Assert.That(restarted.TryGetStorageProvider("readonly-sample", out var newStorage)).IsTrue();
        await using var newSession = await newStorage.OpenMountAsync("default", "/");
        await Assert.That((await newSession.StatAsync("/README.txt", default)).Size).IsGreaterThan(0);
        await Assert.That(restarted.TryGetScraperProvider("offline-sample", out _)).IsFalse();
        // A corrupted state cannot silently revive currently loaded dispatch.
        File.WriteAllText(Path.Combine(ws.DataDir, "plugins-state.json"), "{ invalid");
        await Denied(() => newSession.StatAsync("/README.txt", default));
    }
    [Test]
    public async Task Actual_Loaded_Storage_And_Artwork_Must_Close_Before_Cooperative_Drain()
    {
        using var ws = new TempWorkspace();
        ws.InstallPreinstalledSample("official.readonly-storage", "readonly-storage", ReadOnlyAssembly);
        ws.InstallPreinstalledSample("official.offline-scraper", "offline-scraper", ScraperAssembly,
            BuildScraperManifest("official.offline-scraper", "1.0.0", "offline-sample"));
        await using var host = ws.NewHost();
        await host.LoadAsync();
        var storage = host.StorageProviders["readonly-sample"];
        var scraper = host.ScraperProviders["offline-sample"];
        var context = scraper.CreateContext();
        await using var session = await storage.OpenMountAsync("default", "/");
        await using var stream = await session.OpenReadAsync("/README.txt", null, null, default);
        await using var artwork = await scraper.Plugin.OpenArtworkAsync(new ScraperArtworkRequest
        {
            Context = context, Source = "offline-sample", SourceId = "sample-1", ArtworkId = "poster"
        }, default);
        await Assert.That(host.DispatchActivity.ActiveCalls).IsEqualTo(0L);
        await Assert.That(host.DispatchActivity.HeldResources).IsEqualTo(3L);
        await Assert.That(host.Find("official.readonly-storage")!.HeldDispatchResourceCount).IsEqualTo(2L);
        await Assert.That(host.Find("official.offline-scraper")!.HeldDispatchResourceCount).IsEqualTo(1L);
        var draining = host.TryBeginDispatchDrainAsync(TimeSpan.FromSeconds(5));
        await Assert.That(host.DispatchActivity.AdmissionClosed).IsTrue();
        await Assert.That(draining.IsCompleted).IsFalse();
        await Assert.ThrowsAsync<PluginException>(() => session.StatAsync("/README.txt", default));
        await Assert.ThrowsAsync<PluginException>(() => storage.OpenMountAsync("default", "/"));
        await Assert.That(await host.TryBeginDispatchDrainAsync(TimeSpan.Zero)).IsNull();
        // Already returned streams may drain while admission is closed.
        using (var reader = new StreamReader(stream, leaveOpen: true))
            await Assert.That((await reader.ReadToEndAsync()).Length).IsGreaterThan(0);
        await session.DisposeAsync();
        await artwork.DisposeAsync();
        await Assert.That(host.DispatchActivity.HeldResources).IsEqualTo(1L);
        await Assert.That(draining.IsCompleted).IsFalse();
        await stream.DisposeAsync();
        using var barrier = await draining;
        await Assert.That(barrier).IsNotNull();
        await Assert.That(barrier!.CanSealBackup || barrier.IsGlobalFreeze).IsFalse();
        await Assert.That(host.DispatchActivity.HeldResources).IsEqualTo(0L);
        await Assert.That(host.DispatchActivity.AdmissionClosed).IsTrue();
        await Assert.That(host.Find("official.readonly-storage")!.DispatchAvailable).IsFalse();
        await Assert.ThrowsAsync<PluginException>(() => storage.OpenMountAsync("default", "/"));
        barrier.Dispose();
        await Assert.That(host.DispatchActivity.AdmissionClosed).IsFalse();
        await using var again = await storage.OpenMountAsync("default", "/");
        await Assert.That((await again.StatAsync("/README.txt", default)).Size).IsGreaterThan(0L);
    }

    private sealed class PendingIoStream : MemoryStream
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Disposals;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
            buffer.Span[0] = 42;
            return 1;
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) Interlocked.Increment(ref Disposals);
            base.Dispose(disposing);
        }
    }

    [Test]
    public async Task Returned_Resource_From_Admitted_Call_And_Pending_Io_Do_Not_Create_Drain_Gap()
    {
        using var ws = new TempWorkspace();
        ws.InstallPreinstalledSample("official.readonly-storage", "readonly-storage", ReadOnlyAssembly);
        await using var host = ws.NewHost();
        await host.LoadAsync();
        var descriptor = host.Find("official.readonly-storage")!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inner = new PendingIoStream();
        var opening = host.DispatchWithLifetimeAsync(descriptor, async admission =>
        {
            entered.SetResult();
            await release.Task;
            return admission.RetainStream(inner);
        }, default);
        await entered.Task;
        var drain = host.TryBeginDispatchDrainAsync(TimeSpan.FromSeconds(5));
        await Assert.That(host.DispatchActivity.ActiveCalls).IsEqualTo(1L);
        await Assert.That(drain.IsCompleted).IsFalse();
        release.SetResult();
        await using var stream = await opening;
        await Assert.That(host.DispatchActivity.ActiveCalls).IsEqualTo(0L);
        await Assert.That(host.DispatchActivity.HeldResources).IsEqualTo(1L);
        await Assert.That(drain.IsCompleted).IsFalse();
        var read = stream.ReadAsync(new Memory<byte>(new byte[1])).AsTask();
        await inner.Entered.Task;
        // Underlying close can succeed before the pending IO actually returns.
        await stream.DisposeAsync();
        await stream.DisposeAsync();
        await Assert.That(inner.Disposals).IsEqualTo(1);
        await Assert.That(host.DispatchActivity.HeldResources).IsEqualTo(1L);
        await Assert.That(drain.IsCompleted).IsFalse();
        inner.Release.SetResult();
        await Assert.That(await read).IsEqualTo(1);
        using var barrier = await drain;
        await Assert.That(barrier).IsNotNull();
        await Assert.That(host.DispatchActivity.HeldResources).IsEqualTo(0L);
    }

    private sealed class DelayedCloseStream : MemoryStream
    {
        public readonly TaskCompletionSource Closing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Starts;
        public override async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Starts);
            Closing.TrySetResult();
            await Release.Task;
            base.Dispose(true);
        }
    }

    [Test]
    public async Task Async_Close_Timeout_And_Cancellation_Stay_Conservative()
    {
        using var ws = new TempWorkspace();
        ws.InstallPreinstalledSample("official.readonly-storage", "readonly-storage", ReadOnlyAssembly);
        await using var host = ws.NewHost();
        await host.LoadAsync();
        var descriptor = host.Find("official.readonly-storage")!;
        var inner = new DelayedCloseStream();
        await using var stream = await host.DispatchWithLifetimeAsync(descriptor,
            scope => Task.FromResult(scope.RetainStream(inner)), default);
        await Assert.That(await host.TryBeginDispatchDrainAsync(TimeSpan.Zero)).IsNull();
        await Assert.That(host.DispatchActivity.AdmissionClosed).IsFalse();

        using var cts = new CancellationTokenSource();
        var canceled = host.TryBeginDispatchDrainAsync(TimeSpan.FromSeconds(5), cts.Token);
        await Assert.That(host.DispatchActivity.AdmissionClosed).IsTrue();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => { await canceled; });
        await Assert.That(host.DispatchActivity.AdmissionClosed).IsFalse();

        var closing = stream.DisposeAsync().AsTask();
        await inner.Closing.Task;
        var pending = host.TryBeginDispatchDrainAsync(TimeSpan.FromSeconds(5));
        await Assert.That(pending.IsCompleted).IsFalse();
        await stream.DisposeAsync();
        await Assert.That(inner.Starts).IsEqualTo(1);
        await Assert.That(host.DispatchActivity.HeldResources).IsEqualTo(1L);
        inner.Release.SetResult();
        await closing;
        using var barrier = await pending;
        await Assert.That(barrier).IsNotNull();
        await Assert.That(host.DispatchActivity.HeldResources).IsEqualTo(0L);
    }

    private sealed class FailedCloseStream : MemoryStream
    {
        public int Starts;
        public override ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Starts);
            return ValueTask.FromException(new IOException("synthetic uncertain disposal"));
        }
    }

    [Test]
    public async Task Failed_Resource_Disposal_Never_Obtains_Drain_Permission()
    {
        using var ws = new TempWorkspace();
        ws.InstallPreinstalledSample("official.readonly-storage", "readonly-storage", ReadOnlyAssembly);
        await using var host = ws.NewHost();
        await host.LoadAsync();
        var descriptor = host.Find("official.readonly-storage")!;
        var inner = new FailedCloseStream();
        await using var stream = await host.DispatchWithLifetimeAsync(descriptor,
            scope => Task.FromResult(scope.RetainStream(inner)), default);
        var draining = host.TryBeginDispatchDrainAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<IOException>(async () => await stream.DisposeAsync());
        await Assert.That(await draining).IsNull();
        await Assert.That(host.DispatchActivity.DisposalUncertain).IsTrue();
        await Assert.That(host.DispatchActivity.HeldResources).IsEqualTo(1L);
        await stream.DisposeAsync();
        await Assert.That(inner.Starts).IsEqualTo(1);
        await Assert.That(await host.TryBeginDispatchDrainAsync(TimeSpan.FromSeconds(1))).IsNull();
    }

    private sealed class DelayedCloseSession(bool fail) : IStorageMountSession
    {
        public readonly TaskCompletionSource Closing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Starts;
        public string? StableStorageId => "synthetic";
        public Task<StorageListResult> ListAsync(StorageListRequest request, CancellationToken ct) =>
            Task.FromResult(new StorageListResult());
        public Task<StorageObjectInfo> StatAsync(string path, CancellationToken ct) =>
            Task.FromResult(new StorageObjectInfo { Path = path });
        public Task<Stream> OpenReadAsync(string path, long? offset, long? length, CancellationToken ct) =>
            Task.FromResult<Stream>(new MemoryStream([1]));
        public async ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Starts);
            Closing.TrySetResult();
            await Release.Task;
            if (fail) throw new IOException("synthetic uncertain session disposal");
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Session_Async_Disposal_Is_Held_Until_Real_Result(bool fail)
    {
        using var ws = new TempWorkspace();
        ws.InstallPreinstalledSample("official.readonly-storage", "readonly-storage", ReadOnlyAssembly);
        await using var host = ws.NewHost();
        await host.LoadAsync();
        var descriptor = host.Find("official.readonly-storage")!;
        var inner = new DelayedCloseSession(fail);
        await using var session = await host.DispatchWithLifetimeAsync(descriptor,
            scope => GuardedStorageSession.WrapAsync(host, descriptor, inner, scope), default);
        var draining = host.TryBeginDispatchDrainAsync(TimeSpan.FromSeconds(5));
        var closing = session.DisposeAsync().AsTask();
        await inner.Closing.Task;
        await session.DisposeAsync();
        await Assert.That(inner.Starts).IsEqualTo(1);
        await Assert.That(host.DispatchActivity.HeldResources).IsEqualTo(1L);
        await Assert.That(draining.IsCompleted).IsFalse();
        inner.Release.SetResult();
        if (fail)
        {
            await Assert.ThrowsAsync<IOException>(() => closing);
            await Assert.That(await draining).IsNull();
            await Assert.That(host.DispatchActivity.DisposalUncertain).IsTrue();
            await Assert.That(host.DispatchActivity.HeldResources).IsEqualTo(1L);
        }
        else
        {
            await closing;
            using var barrier = await draining;
            await Assert.That(barrier).IsNotNull();
            await Assert.That(host.DispatchActivity.HeldResources).IsEqualTo(0L);
        }
    }

}
