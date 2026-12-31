using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenList.Media.Endpoints;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;

namespace OpenList.Tests;

/// <summary>
/// WebApplicationFactory for integration tests of S3/WebDAV endpoints.
/// Uses a temp SQLite database and a temp directory mounted at /test via LocalDriver.
/// The default admin user (admin/admin) is seeded by DbInitializer.
/// </summary>
public sealed class TestWebAppFactory : WebApplicationFactory<Program>
{
    private readonly bool _contentRuntime;
    public TestWebAppFactory() { }
    private readonly Action<IServiceCollection>? _testServices;
    internal TestWebAppFactory(bool contentRuntime,Action<IServiceCollection>? testServices=null)
    { _contentRuntime=contentRuntime;_testServices=testServices; }
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "OpenListTest_" + Guid.NewGuid().ToString("N"));
    private readonly string _dbFile = Path.Combine(Path.GetTempPath(), "OpenListTest_" + Guid.NewGuid().ToString("N") + ".db");
    private bool _preserveFixture;

    private TestWebAppFactory(TestWebAppFactory previous)
    {
        _contentRuntime=previous._contentRuntime;_testServices=previous._testServices;
        _tempDir=previous._tempDir;_dbFile=previous._dbFile;
    }

    // Test-only: stop the previous host, keep its exact isolated DB and storage
    // fixture, and construct a new Kestrel host with fresh service instances.
    internal async Task<TestWebAppFactory> RestartFixtureAsync()
    {
        var next=new TestWebAppFactory(this);
        _preserveFixture=true;
        try{await DisposeAsync();return next;}
        catch{await next.DisposeAsync();throw;}
    }

    /// <summary>Basic auth header value for the seeded admin user (admin:admin).</summary>
    public static readonly string BasicAuth = "Basic " + Convert.ToBase64String("admin:admin"u8.ToArray());

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Use environment variables so Program.cs reads them via builder.Configuration
        // (ConfigureAppConfiguration runs too late — appConfig is captured first).
        Environment.SetEnvironmentVariable("OpenList__Database__DBFile", _dbFile);
        Environment.SetEnvironmentVariable("OpenList__FTP__Enable", "false");
        Environment.SetEnvironmentVariable("OpenList__SFTP__Enable", "false");

        if(_contentRuntime)
            builder.ConfigureTestServices(s=>s.Replace(ServiceDescriptor.Singleton(new ContentPublicationRuntime(true))));
        if(_testServices!=null)builder.ConfigureTestServices(_testServices);
        builder.UseEnvironment("Development");
        builder.UseDefaultServiceProvider(o =>
        {
            o.ValidateScopes = false;
            o.ValidateOnBuild = false;
        });
    }

    /// <summary>Seed a Local storage at /test and mount it. Call after CreateClient.</summary>
    public async Task SeedStorageAsync()
    {
        Directory.CreateDirectory(_tempDir);
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var mount = scope.ServiceProvider.GetRequiredService<MountService>();

        var storage = new Storage
        {
            MountPath = "/test",
            Driver = "Local",
            Addition = $"{{\"root_folder_path\":\"{_tempDir.Replace("\\", "\\\\")}\"}}",
            Order = 0,
            Disabled = false,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        db.Storages.Add(storage);
        await db.SaveChangesAsync();
        await mount.LoadAsync(storage);
    }

    /// <summary>
    /// 直接在数据库里种一个账号。单用户产品已移除 <c>/api/admin/user/create</c>，
    /// 需要额外账号的用例改由这里造数据。
    /// </summary>
    public async Task SeedUserAsync(string username, string password)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        if (await db.Users.AnyAsync(u => u.Username == username)) return;

        var now = DateTimeOffset.UtcNow;
        db.Users.Add(new User
        {
            Username = username,
            PasswordHash = UserService.HashPassword(password),
            Disabled = false,
            CreatedAt = now,
            UpdatedAt = now,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>把挂载内的相对路径解析成本机路径（断言「文件真的落到磁盘」时用）。</summary>
    public string ResolvePath(string relativePath)
        => Path.Combine(_tempDir, relativePath.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>Write a file into the mounted temp directory.</summary>
    public async Task WriteFileAsync(string relativePath, byte[] content)
    {
        var fullPath = Path.Combine(_tempDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await File.WriteAllBytesAsync(fullPath, content);
    }

    /// <summary>
    /// 直接改写一条设置（模拟管理端保存设置），并让签名策略 / 访客访问策略缓存立即失效。
    /// </summary>
    public async Task SetSettingAsync(string key, string value)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var item = await db.Settings.FindAsync(key);
        if (item is null)
        {
            db.Settings.Add(new SettingItem
            {
                Key = key,
                Value = value,
                Type = SettingValueType.String,
                Flag = SettingFlag.Private,
                Group = 4,
            });
        }
        else
        {
            item.Value = value;
        }
        await db.SaveChangesAsync();
        InvalidateSignCache();
        InvalidateGuestAccessCache();
    }

    /// <summary>切换某个存储的「签名访问」（enable_sign），并让签名策略缓存立即失效。</summary>
    public async Task SetStorageEnableSignAsync(string mountPath, bool enableSign)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var storage = await db.Storages.FirstAsync(s => s.MountPath == mountPath);
        storage.EnableSign = enableSign;
        await db.SaveChangesAsync();
        InvalidateSignCache();
    }

    /// <summary>
    /// 直接写入一条路径元数据（密码目录 / 隐藏），并让签名策略缓存立即失效。
    /// </summary>
    public async Task SeedMetaAsync(Meta meta)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        db.Metas.Add(meta);
        await db.SaveChangesAsync();
        InvalidateSignCache();
    }

    /// <summary>丢弃签名策略的内存缓存（设置/存储改动后立即生效）。</summary>
    public void InvalidateSignCache()
    {
        if (Services.GetRequiredService<OpenList.Core.Interfaces.ISignService>() is SignService signs)
            signs.InvalidateCache();
    }

    /// <summary>丢弃访客访问策略（媒体 / 首页开关）的内存缓存。</summary>
    public void InvalidateGuestAccessCache()
    {
        Services.GetRequiredService<OpenList.Core.Interfaces.IGuestAccessService>().InvalidateCache();
    }

    /// <summary>
    /// Build a valid ZIP archive containing a single textual entry. The LocalDriver now
    /// implements the archive interfaces (SharpCompress), so archive endpoints expect a
    /// real archive rather than a bare magic-header stub.
    /// </summary>
    public static byte[] CreateZipBytes(string entryName = "hello.txt", string content = "hello")
    {
        using var ms = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            var entry = zip.CreateEntry(entryName);
            using var entryStream = entry.Open();
            using var writer = new StreamWriter(entryStream);
            writer.Write(content);
        }
        return ms.ToArray();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Environment.SetEnvironmentVariable("OpenList__Database__DBFile", null);
            Environment.SetEnvironmentVariable("OpenList__FTP__Enable", null);
            Environment.SetEnvironmentVariable("OpenList__SFTP__Enable", null);
            if(!_preserveFixture)
            {
                try { if (File.Exists(_dbFile)) File.Delete(_dbFile); } catch { }
                try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
            }
        }
        base.Dispose(disposing);
    }
}
