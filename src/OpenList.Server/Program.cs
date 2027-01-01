using System.Security.Claims;
using System.Text.Json;
using FubarDev.FtpServer;
using FubarDev.FtpServer.AccountManagement;
using FubarDev.FtpServer.FileSystem;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OpenList.Core.Configuration;
using OpenList.Core.Drivers;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Infrastructure.Tasks;
using OpenList.Infrastructure.TaskRecovery;
using OpenList.Infrastructure.Thumbnails;
using OpenList.Infrastructure.Transcode;
using OpenList.Media;
using OpenList.Plugin.Hosting;
using OpenList.Server.Endpoints;
using OpenList.Server.Hosting;
using OpenList.Server.Middleware;
using OpenList.Server.Services;
using Scalar.AspNetCore;
using Serilog;

if (args is ["--media-script-worker"])
{
    await OpenList.Media.Services.MediaSourceRunner.WorkerAsync();
    return;
}

// =====================================================================
// OpenList.Server 程序入口（ASP.NET Core Minimal Hosting）
// ---------------------------------------------------------------------
// 这是一个"基于项目"的 ASP.NET Core 应用，使用顶层语句(Program.cs)完成：
//   1. 配置加载（OpenList__ 前缀的环境变量覆盖 appsettings.json）；
//   2. 依赖注入注册（数据库 EF Core / MountService / 各业务服务 /
//      JWT 鉴权 / CORS / FTP·SFTP 宿主服务 / Swagger·Scalar / Serilog）；
//   3. 中间件管道搭建（异常处理 → 请求日志 → 静态文件 → CORS → 认证/授权
//      → 限流 → 各 API 路由 → SPA 回退）；
//   4. 数据库初始化、种子管理员与加载全部存储后启动服务。
// 路由均以 Extension 方式写在 Endpoints/ 目录的各个静态类中（见 MapXxxApi）。
// =====================================================================
// Bootstrap logger — captures startup failures before the host is built.
// WebApplicationFactory<Program> 在测试进程里会多次调用顶层语句，先冻结 Log.Logger 后再次 CreateBootstrapLogger 会抛。
// 此时不能复用已冻结的 ReloadableLogger：UseSerilog 构建宿主时会再次 Freeze 并抛 "logger is already frozen"。
// 改为换一个普通 Logger，UseSerilog 会自建宿主 logger，不再冻结静态实例。
try { Log.Logger = new LoggerConfiguration().WriteTo.Console().CreateBootstrapLogger(); }
catch (InvalidOperationException) { Log.Logger = new LoggerConfiguration().WriteTo.Console().CreateLogger(); }
try
{

    var builder = WebApplication.CreateBuilder(args);

    // 发布包把可编辑配置收在 config/ 下（桌面包的根目录只留三个 exe），而 ASP.NET Core 的
    // 默认加载只看 ContentRoot —— 这里补一条可选路径，让 config/appsettings.json 也能生效。
    // 顺序上它在默认 appsettings.json 之后，所以同名的键以 config/ 为准；两种布局都支持的
    // 意思是：源码运行 / Docker（appsettings.json 就在 ContentRoot）与发行包（config/）都能用。
    var configDirSettings = Path.Combine(AppContext.BaseDirectory, "config", "appsettings.json");
    if (File.Exists(configDirSettings))
        builder.Configuration.AddJsonFile(configDirSettings, optional: true, reloadOnChange: false);

    // Add environment variables with OpenList__ prefix (overrides appsettings.json)
    builder.Configuration.AddEnvironmentVariables("OpenList__");

    // Bind configuration (OpenList__ prefix env vars override)
    builder.Services.Configure<AppConfiguration>(builder.Configuration);
    var appConfig = builder.Configuration.Get<AppConfiguration>() ?? new AppConfiguration();

    // Phase 16: fail fast on invalid critical config (mirrors Go bootstrap checks).
    appConfig.Validate();

    // 媒体域出站代理：命令行 --proxy / OpenList__Proxy / appsettings.json 的 Proxy。
    // 配错就启动失败 —— 悄悄直连然后「刮不到东西」比启动报错更难查。
    MediaProxy mediaProxy;
    try
    {
        mediaProxy = MediaProxy.Parse(appConfig.Proxy, appConfig.ProxyBypass);
    }
    catch (FormatException ex)
    {
        throw new InvalidOperationException(
            $"Invalid proxy configuration: {ex.Message} " +
            "Set it via --proxy, OpenList__Proxy, or the Proxy field in appsettings.json.", ex);
    }

    Log.Information("Outbound proxy for media requests: {Proxy}", mediaProxy.Describe());

    // Phase 16: Serilog — console sink always on; file sink (with Go-style
    // rotation settings MaxSize/MaxBackups/MaxAge) when Log.Enable. ILogger<T>
    // used across the app (incl. RequestLogMiddleware) flows to both sinks.
    builder.Host.UseSerilog((_, _, lc) =>
    {
        // 框架噪音（EF 的 SQL 逐语句日志等）压到 Warning，应用自身日志不受影响
        lc.MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning);
        lc.MinimumLevel.Override("System", Serilog.Events.LogEventLevel.Warning);
        lc.WriteTo.Console();
        if (appConfig.Log.Enable && !string.IsNullOrWhiteSpace(appConfig.Log.Name))
        {
            var logPath = Path.GetFullPath(appConfig.Log.Name);
            var logDir = Path.GetDirectoryName(logPath);
            if (!string.IsNullOrEmpty(logDir)) Directory.CreateDirectory(logDir);
            lc.WriteTo.File(logPath,
                rollingInterval: RollingInterval.Day,
                fileSizeLimitBytes: appConfig.Log.MaxSize * 1024L * 1024L,
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: appConfig.Log.MaxBackups,
                retainedFileTimeLimit: TimeSpan.FromDays(appConfig.Log.MaxAge));
        }
    });

    // JSON: camelCase, case-insensitive
    builder.Services.Configure<JsonOptions>(o =>
    {
        o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        o.SerializerOptions.PropertyNameCaseInsensitive = true;
    });

    // Time provider (testable)
    builder.Services.AddSingleton(TimeProvider.System);

    // Database
    builder.Services.AddSingleton(appConfig);
    builder.Services.AddSingleton(appConfig.Database);
    builder.Services.AddDbContext<OpenListDbContext>(opts =>
    {
        if (appConfig.Database.Type.Equals("postgres", StringComparison.OrdinalIgnoreCase) ||
            appConfig.Database.Type.Equals("postgresql", StringComparison.OrdinalIgnoreCase))
        {
            // Npgsql: build connection string from DatabaseConfig fields.
            var connStr = new Npgsql.NpgsqlConnectionStringBuilder
            {
                Host = appConfig.Database.Host,
                Port = appConfig.Database.Port,
                Username = appConfig.Database.User,
                Password = appConfig.Database.Password,
                Database = appConfig.Database.Name,
            }.ToString();
            // Each provider has its own migration assembly (EF Core 10 dropped
            // MigrationsNamespace; separate assemblies are the official multi-
            // provider approach). Column types differ: BOOLEAN vs INTEGER,
            // TIMESTAMPTZ vs TEXT, BIGSERIAL vs INTEGER AUTOINCREMENT.
            opts.UseNpgsql(connStr, npgsql => npgsql
                .MigrationsAssembly("OpenList.Migrations.Postgres"));
        }
        else
        {
            opts.UseSqlite($"Data Source={appConfig.Database.DBFile}", sqlite => sqlite
                .MigrationsAssembly("OpenList.Migrations.Sqlite"));
        }
    });

    // Core services
    // DbContext-consuming services are Scoped to match the EF Core DbContext lifetime.
    // IStorageAdditionSink lets storage drivers persist runtime config changes (notably refreshed
    // OAuth tokens) back to x_storages. It's a singleton like MountService and creates its own
    // DI scope per write to reach the scoped DbContext. Registered BEFORE MountService so the
    // optional constructor parameter resolves.
    builder.Services.AddSingleton<IStorageAdditionSink, StorageAdditionSink>();
    builder.Services.AddSingleton<MountService>();
    builder.Services.AddSingleton<StorageCapacityService>();
    builder.Services.AddScoped<IUserService, UserService>();
    // ILdapAuthenticator is a singleton because it only depends on AppConfiguration.
    // JwtService picks it up optionally — empty Url means Enabled=false and /login/ldap returns 501.
    builder.Services.AddSingleton<ILdapAuthenticator, LdapAuthenticator>();
    // UserTokenCutoffRegistry is a process-wide singleton: it records "tokens issued before
    // this moment for user X are stale". JwtService writes into it when a user's token-relevant
    // fields (BasePath/Permission/Role) change, and the JwtBearer OnTokenValidated hook reads from
    // it. Must be a singleton so both sides share the same instance.
    builder.Services.AddSingleton<UserTokenCutoffRegistry>();
    var tokenEpochFile = Path.Combine(
        Path.GetDirectoryName(Path.GetFullPath(appConfig.Database.DBFile)) ?? AppContext.BaseDirectory,
        "auth_epoch");
    builder.Services.AddSingleton(new GlobalTokenEpoch(tokenEpochFile));
    // RevokedTokenRegistry（登出吊销）同样必须是单例：JwtService 是 Scoped，若吊销集合挂在它身上，
    // 登出请求一结束集合就丢了，后续请求仍然放行该 token（详见 RevokedTokenRegistry）。
    builder.Services.AddSingleton<RevokedTokenRegistry>();
    builder.Services.AddScoped<IAuthService, JwtService>();
    // ISsoService depends on IUserService + IAuthService (both scoped) so it's scoped too.
    // It reads SSO config from the settings table at request time — admins can toggle
    // sso_login_enabled / sso_client_id etc. from the frontend without a restart.
    builder.Services.AddHttpClient("sso");
    builder.Services.AddScoped<ISsoService, SsoService>();
    builder.Services.AddScoped<IStorageService, StorageService>();
    builder.Services.AddScoped<ISettingService, SettingService>();
    builder.Services.AddScoped<IMetaService, MetaService>();
    // 统一授权服务（scoped）：WebDAV / S3 / FTP 之外的非 /api/fs 入口都经它做读写门禁，
    // 避免各协议自己写一份判定而与 /api/fs 漂移。
    builder.Services.AddScoped<OpenList.Infrastructure.Services.FileAccessService>();
    builder.Services.AddScoped<ISshKeyService, SshKeyService>();
    // IHttpContextAccessor lets WebAuthnService read the browser origin (scheme + host)
    // to build the FIDO2 Relying Party config per request.
    builder.Services.AddHttpContextAccessor();
    // IWebAuthnService depends on OpenListDbContext + IAuthService + ISettingService
    // (all scoped) + IHttpContextAccessor (singleton) so it's scoped too.
    builder.Services.AddScoped<IWebAuthnService, WebAuthnService>();
    builder.Services.AddSingleton<IScanService, ScanService>();
    builder.Services.AddSingleton<ISearchService, SearchService>();
    // 任务并发上限（copy_task_threads_num 等 8 个键）：与缩略图同一套 20s 快照。
    // TaskService 是单例：运行态只在内存，状态快照落 x_tasks（持久化失败不影响任务本身），
    // 重启后由 RestoreAsync 读回历史任务并把未完成的标记为失败。必须先于 ITaskService 注册（构造注入）。
    builder.Services.AddSingleton<ITaskConcurrencyProvider, TaskConcurrencyProvider>();
    builder.Services.AddSingleton<TaskService>();
    builder.Services.AddSingleton<ITaskService>(sp => sp.GetRequiredService<TaskService>());
    builder.Services.AddSingleton<OpenList.Infrastructure.Backup.BackupMaintenanceGate>();
    builder.Services.AddSingleton<OpenList.Infrastructure.Backup.BackupScheduleCoordinator>();
    builder.Services.AddScoped<OpenList.Infrastructure.Backup.BackupScheduleService>();
    builder.Services.AddHostedService<OpenList.Server.Hosting.BackupScheduleHostedService>();
    builder.Services.AddSingleton<OpenList.Core.Interfaces.IOperationMaintenanceGate>(
        sp => sp.GetRequiredService<OpenList.Infrastructure.Backup.BackupMaintenanceGate>());
    builder.Services.AddScoped<OpenList.Infrastructure.Backup.FullBackupService>(sp =>
        new OpenList.Infrastructure.Backup.FullBackupService(
            sp.GetRequiredService<OpenListDbContext>(),
            sp.GetRequiredService<DatabaseConfig>(),
            sp.GetRequiredService<OpenList.Infrastructure.Backup.BackupMaintenanceGate>(),
            logger: sp.GetRequiredService<ILogger<OpenList.Infrastructure.Backup.FullBackupService>>(),
            tasks: sp.GetRequiredService<TaskService>()));
    // SignService must be singleton (matches MountService lifetime) so FileSystemService
    // can resolve it. Uses the same JWT secret for HMAC signing.
    builder.Services.AddSingleton<ISignService, SignService>();
    // 访客访问策略（媒体 / 首页各自的开与关）：必须单例 —— 匿名请求逐个都要判定，
    // 做成 scoped 等于每个请求查一次设置表。内部带 3 秒缓存，保存设置后主动失效。
    builder.Services.AddSingleton<IGuestAccessService, GuestAccessService>();
    // 站点基地址解析：把 raw_url 生成成绝对地址，供浏览器之外的程序
    // （PotPlayer / IINA / 下载器）直接使用；它们不会用页面 origin 补全相对路径。
    builder.Services.AddSingleton<IPublicUrlResolver, PublicUrlResolver>();
    // ---------------------------------------------------------------------
    // 缩略图服务（/p?type=thumb）。
    // - ThumbnailOptionsProvider：设置项 → 内存快照（20s 后台刷新），列表映射里只读快照，不查库；
    // - ThumbnailService：类型判定 → 缓存查询 → ffmpeg 子进程生成 → 落盘；
    // - FfmpegProcessRunner：所有 ffmpeg 进程登记在案，Dispose 时统一 Kill（不留孤儿）；
    // - ThumbnailUrlBuilder：给 Obj.thumb 拼 URL，注入进 FileSystemService。
    // 生成全部交给外部 ffmpeg，进程内不链接 native（详见 docs/thumbnail-service-plan.md）。
    // ---------------------------------------------------------------------
    builder.Services.AddSingleton<ThumbnailCache>();
    builder.Services.AddSingleton<FfmpegProcessRunner>();
    builder.Services.AddSingleton<FfmpegTool>();
    builder.Services.AddSingleton<ThumbnailService>();
    builder.Services.AddSingleton<ThumbnailOptionsProvider>();
    // 视频按需转码（/p?type=hls）：把本地视频切成 HLS 分片，供播放器的「自定义清晰度」使用。
    // 只对声明了 IVideoTranscodeSwitch 且实现 IFileSystemLocalPath 的驱动（本地盘）生效，
    // 每挂载的开关在存储配置里（transcode）。
    // - TranscodeOptionsProvider：设置项 → 内存快照（20s 后台刷新）：缓存目录/上限/TTL/并发/宽限期；
    // - VideoTranscodeService：分片编码 + 缓存 LRU/TTL 治理 + 任务生命周期（无消费者宽限回收）。
    builder.Services.AddSingleton<TranscodeOptionsProvider>();
    if (Environment.GetEnvironmentVariable("OPENLIST_REMOTE_TRANSCODE") == "1")
    {
        builder.Services.AddSingleton<RemoteVideoInput>();
        builder.Services.AddSingleton<IRemoteVideoInput>(sp => sp.GetRequiredService<RemoteVideoInput>());
        builder.Services.AddHostedService(sp => sp.GetRequiredService<RemoteVideoInput>());
    }
    builder.Services.AddSingleton<VideoTranscodeService>();
    // 统一播放服务（M2 / §4.2）：媒体探测 + 播放决策 + 无损转封装 / 仅音频转码流式输出。
    builder.Services.AddSingleton<PlaybackService>();
    builder.Services.AddSingleton<Mp4RepairService>();
    // 缓存维护：按容量 LRU 淘汰 + 删除 30 天未访问的磁盘缓存（每天一轮）。
    builder.Services.AddHostedService<ThumbnailCacheMaintenanceHostedService>();
    // 列表过滤（hide_files / ignore_system_files）同样用 20s 快照，避免 fs/list 逐请求查库。
    builder.Services.AddSingleton<ListFilterOptionsProvider>();
    builder.Services.AddSingleton<IThumbnailUrlBuilder>(sp => new ThumbnailUrlBuilder(
        sp.GetRequiredService<ThumbnailOptionsProvider>(),
        sp.GetService<IPublicUrlResolver>(),
        sp.GetService<ISignService>()));
    // Offline-download tool adapters (aria2 / qBittorrent / Transmission) talk to external
    // daemons over HTTP — register a named HttpClient per tool so timeouts/policies can be
    // tuned independently. IHttpClientFactory is the standard ASP.NET Core pattern.
    builder.Services.AddHttpClient("offline_download_aria2");
    builder.Services.AddHttpClient("offline_download_qbit");
    builder.Services.AddHttpClient("offline_download_transmission");
    // SimpleHttp 是服务端自带的直连下载器：它把响应流直接交给 VFS 上传（边下边传），
    // 大文件可能远超默认 100s 超时，因此单独配一个无整体超时的客户端
    // （真正的时长由任务的取消令牌控制）。
    builder.Services.AddHttpClient("offline_download_simple_http")
        .ConfigureHttpClient(c => c.Timeout = Timeout.InfiniteTimeSpan);
    // Provide a lazy IFileSystemService factory for OfflineDownloadService. This breaks
    // the construction-time cycle between IFileSystemService (resolves IOfflineDownloadService
    // in its singleton factory below) and IOfflineDownloadService (depends on IFileSystemService).
    // The Func only captures sp, so building OfflineDownloadService never resolves IFileSystemService.
    builder.Services.AddSingleton<Func<IFileSystemService>>(sp => () => sp.GetRequiredService<IFileSystemService>());
    // Rebuilds offline-download tools from current settings/HTTP clients; stateless singleton.
    builder.Services.AddSingleton<IOfflineDownloadToolFactory, OfflineDownloadToolFactory>();
    // Restart reconciliation handlers (E3): each one reads persisted task state and returns
    // a recovery outcome; the service applies it.  They only depend on singletons.
    builder.Services.AddSingleton<ITaskRecoveryHandler, CopyRecoveryHandler>();
    builder.Services.AddSingleton<ITaskRecoveryHandler, MoveRecoveryHandler>();
    builder.Services.AddSingleton<ITaskRecoveryHandler, DownloadRecoveryHandler>();
    builder.Services.AddSingleton<ITaskRecoveryHandler, TransferRecoveryHandler>();
    builder.Services.AddSingleton<TaskRecoveryOptions>();
    // IOfflineDownloadService is a singleton because it only depends on singletons
    // (ITaskService, IHttpClientFactory, MountService) + IServiceScopeFactory for the scoped
    // ISettingService lookups,
    // plus the lazy Func<IFileSystemService>. Resolving it never triggers IFileSystemService construction.
    builder.Services.AddSingleton<OfflineDownloadService>();
    builder.Services.AddSingleton<IOfflineDownloadService>(sp => sp.GetRequiredService<OfflineDownloadService>());
    builder.Services.AddSingleton<IOfflineDownloadRecoverySupport>(sp =>
        sp.GetRequiredService<OfflineDownloadService>());
    // ITorrentService is a singleton — torrent parsing is stateless and only needs the
    // mount registry to resolve the destination storage for rapid_upload. Adding new
    // drivers (e.g. Cloud189PC) would plug into its capability check here.
    builder.Services.AddSingleton<ITorrentService, TorrentService>();
    // ObjsUpdateHooks is a singleton publish/subscribe registry that decouples
    // IFileSystemService (publisher) from ISearchService (subscriber) so incremental
    // search-index updates don't create a construction-time dependency cycle.
    builder.Services.AddSingleton<IObjsUpdateHooks, ObjsUpdateHooks>();
    // Rate limiters — singleton manager holding the 4 byte-token-bucket limiters
    // (client/server × download/upload), refreshed from the settings table.
    builder.Services.AddSingleton<RateLimitManager>();
    // ---------------------------------------------------------------------
    // 媒体域（独立模块 OpenList.Media）：DI 与路由都由模块自身提供，宿主只调用两行。
    // 注册细节、生命周期约定与依赖方向见 src/OpenList.Media/MediaModule.cs。
    // ---------------------------------------------------------------------
    builder.Services.AddMediaModule(mediaProxy);
    // ---------------------------------------------------------------------
    // 插件宿主（OpenList.Plugin.Hosting）：首期发布云盘与刮削 SDK 契约。
    // 独立安装包、启停记录与实例配置保存在数据库同目录的 plugins/ 下，避免随程序升级丢失；
    // 预装插件从程序目录的 plugins/ 读取。启动时先于存储加载完成注册。
    // ---------------------------------------------------------------------
    builder.Services.AddSingleton(sp =>
    {
        var dbDir = Path.GetDirectoryName(Path.GetFullPath(appConfig.Database.DBFile)) ?? AppContext.BaseDirectory;
        var dataDirectory = string.IsNullOrWhiteSpace(appConfig.Plugins.DataDirectory)
            ? Path.Combine(dbDir, "plugins")
            : Path.GetFullPath(appConfig.Plugins.DataDirectory);
        var preinstalledDirectory = string.IsNullOrWhiteSpace(appConfig.Plugins.PreinstalledDirectory)
            ? Path.Combine(AppContext.BaseDirectory, "plugins")
            : Path.GetFullPath(appConfig.Plugins.PreinstalledDirectory);
        var options = new PluginHostOptions
        {
            DataDirectory = dataDirectory,
            PreinstalledDirectory = preinstalledDirectory,
            SkipExternal = appConfig.Plugins.SkipExternal,
            MaxPackageBytes = appConfig.Plugins.MaxPackageBytes,
        };
        try
        {
            // 现有驱动名保留给官方迁移，第三方插件不能占用同名来源。
            foreach (var name in sp.GetRequiredService<MountService>().DriverTypes.Keys)
                options.ReservedProviderIds.Add(name);
        }
        catch
        {
            // 驱动枚举失败不应阻塞启动；保留默认保留名（tmdb/code）。
        }
        var bridges = OfficialStorageSdkCatalog.Manifests()
            .Concat(OpenList.Media.Providers.OfficialScraperSdkCatalog.Manifests()).ToArray();
        foreach (var bridge in bridges)
        {
            options.OfficialPluginIds.Add(bridge.Id);
            foreach (var alias in bridge.LegacyAliases ?? []) options.ReservedProviderIds.Add(alias);
        }
        options.TrustedBuiltInManifests = bridges;
        return options;
    });
    builder.Services.AddSingleton<PluginStateStore>();
    builder.Services.AddSingleton<PluginSettingsStore>();
    builder.Services.AddSingleton<PluginReceiptStore>();
    builder.Services.AddSingleton<PluginHost>();
    builder.Services.AddSingleton<PluginInstaller>();
    builder.Services.AddScoped<OfficialSdkBridgeBindings>();
    builder.Services.AddScoped<OpenList.Media.Services.IPrimaryMetadataConditionalWriter, OfficialPrimaryMetadataWriter>();
    builder.Services.AddPluginBusinessConsumers();
    // FileSystemService is a singleton; the 4-arg constructor wires in ISignService,
    // IOfflineDownloadService (both singletons) and the IObjsUpdateHooks registry so
    // AddOfflineDownloadAsync and incremental index publishing can delegate.
    // IServiceScopeFactory is used to resolve the scoped IMetaService per request
    // (for nearest-meta lookup in /fs/list and /fs/get); ITaskService enables the
    // task-based batch move/copy matching Go's FsMove/FsCopy semantics.
    builder.Services.AddSingleton<IFileSystemService>(sp =>
        // 可选依赖在 FileSystemService 的构造签名里本就是可空（未注册即传 null）；
        // 这里的 ! 只为让 ActivatorUtilities 的 params object[] 接受 null 元素。
        ActivatorUtilities.CreateInstance<FileSystemService>(sp,
            sp.GetRequiredService<MountService>(),
            sp.GetService<ISignService>()!,
            sp.GetService<IOfflineDownloadService>()!,
            sp.GetService<IObjsUpdateHooks>()!,
            sp.GetService<IServiceScopeFactory>()!,
            sp.GetService<ITaskService>()!,
            sp.GetService<IPublicUrlResolver>()!,
            sp.GetService<IThumbnailUrlBuilder>()!,
            sp.GetService<ListFilterOptionsProvider>()!));
    // Multipart (chunked) upload sessions — singleton; depends only on IFileSystemService.
    builder.Services.AddSingleton<IMultipartUploadService>(sp => new MultipartUploadService(
        sp.GetRequiredService<IFileSystemService>(), scopes: sp.GetRequiredService<IServiceScopeFactory>(),
        root: Path.Combine(Path.GetDirectoryName(Path.GetFullPath(appConfig.Database.DBFile))!, "multipart"),
        mounts: sp.GetRequiredService<MountService>(),
        maxBytes: builder.Configuration.GetValue<long>("Multipart:MaxStagingBytes", 64L << 30)));
    // S3 gateway multipart-upload sessions — singleton; parts staged on disk, TTL-reaped
    // (mirrors Go server/s3/multipart.go). TTL comes from S3.MultipartTTL.
    builder.Services.AddSingleton(sp =>
    {
        var store = ActivatorUtilities.CreateInstance<S3MultipartStore>(sp);
        store.Ttl = S3MultipartStore.ParseTtl(appConfig.S3.MultipartTTL);
        return store;
    });
    // MCP server (Streamable HTTP) — singleton; depends on IFileSystemService + AppConfiguration.
    builder.Services.AddSingleton<IMcpServerService, McpServerService>();
    // WebDAV in-memory lock store — singleton so LOCK/UNLOCK state persists across
    // requests in the same process (mirrors Go's webdav.NewMemLS()).
    builder.Services.AddSingleton<IWebDavLockStore, InMemoryWebDavLockStore>();

    // JWT auth — frontend sends token WITHOUT "Bearer " prefix.
    // Auto-generate a stable secret once and persist it next to the database file so
    // tokens survive server restarts. If JwtSecret is set explicitly in config, that takes precedence.
    if (string.IsNullOrWhiteSpace(appConfig.JwtSecret))
    {
        var dataDir = Path.GetDirectoryName(Path.GetFullPath(appConfig.Database.DBFile)) ?? AppContext.BaseDirectory;
        var secretFile = Path.Combine(dataDir, "jwt_secret");
        if (File.Exists(secretFile))
            appConfig.JwtSecret = File.ReadAllText(secretFile).Trim();
        if (string.IsNullOrWhiteSpace(appConfig.JwtSecret))
        {
            appConfig.JwtSecret = (Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"))[..32];
            Directory.CreateDirectory(dataDir);
            File.WriteAllText(secretFile, appConfig.JwtSecret);
        }
    }
    var jwtSecret = appConfig.JwtSecret;
    // OnMessageReceived 把原始 token 存进 HttpContext.Items，供 OnTokenValidated 查登出吊销表。
    const string RawTokenItemKey = "openlist.raw-token";
    builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(options =>
        {
            options.TokenValidationParameters = JwtService.BuildValidationParameters(jwtSecret);
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = ctx =>
                {
                    // Accept raw token (no "Bearer " prefix) from Authorization header.
                    var token = ctx.Request.Headers.Authorization.ToString();
                    if (!string.IsNullOrEmpty(token))
                    {
                        ctx.Token = token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                            ? token[7..]
                            : token;
                    }
                    else if (!string.IsNullOrEmpty(ctx.Request.Query["access_token"]))
                    {
                        // Fallback: ?access_token=... — only used by contexts that cannot send
                        // headers, e.g. <img src> (media poster grid) and EventSource/websocket.
                        // Header takes precedence, so normal clients are unaffected.
                        ctx.Token = ctx.Request.Query["access_token"].ToString();
                    }
                    // OnTokenValidated needs the raw string to consult the logout revocation list;
                    // JwtBearerContext does not expose it there.
                    if (!string.IsNullOrEmpty(ctx.Token)) ctx.HttpContext.Items[RawTokenItemKey] = ctx.Token;
                    return Task.CompletedTask;
                },
                OnTokenValidated = ctx =>
                {
                    // 账号被禁用（或权限相关字段变更）后，旧 token 必须停止工作；截止点登记表
                    // 记录变更时刻，这里拒绝早于它签发的 token，强制重新登录。
                    var tokenEpoch = ctx.HttpContext.RequestServices.GetRequiredService<GlobalTokenEpoch>();
                    if (tokenEpoch.IsStale(ctx.SecurityToken.ValidFrom))
                        ctx.Fail("token revoked by global authentication epoch");

                    var cutoffs = ctx.HttpContext.RequestServices.GetRequiredService<UserTokenCutoffRegistry>();
                    var idClaim = ctx.Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                    if (long.TryParse(idClaim, out var userId) && cutoffs.IsStale(userId, ctx.SecurityToken.ValidFrom))
                        ctx.Fail("token revoked");

                    // 登出吊销：吊销集合是进程级单例，跨请求生效。
                    var revoked = ctx.HttpContext.RequestServices.GetRequiredService<RevokedTokenRegistry>();
                    if (ctx.HttpContext.Items[RawTokenItemKey] is string rawToken && revoked.IsRevoked(rawToken))
                        ctx.Fail("token revoked");
                    return Task.CompletedTask;
                },
            };
        });
    // 单用户产品：库里只有一个管理员账号，因此「admin」策略 = 「已登录」。
    // 保留策略名是为了让 40+ 处 RequireAuthorization("admin") / MapGroup 不必逐一改名。
    builder.Services.AddAuthorizationBuilder()
        .AddPolicy("admin", p => p.RequireAuthenticatedUser());

    // CORS
    builder.Services.AddCors(o => o.AddDefaultPolicy(p => p
        .AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()
        .WithExposedHeaders("Content-Range", "Accept-Ranges", "Content-Length")));

    // Kestrel: 10 GB body limit for WebDAV uploads
    builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 10L * 1024 * 1024 * 1024);

    // Phase 12: FTP/SFTP hosted servers (disabled by default via FTP:Enable / SFTP:Enable)
    builder.Services.AddSingleton<FtpServerSettingsSource>();
    builder.Services.AddFtpServer(s => s
        .Services
        .AddScoped<FubarDev.FtpServer.AccountManagement.IMembershipProvider, OpenListFtpMembershipProvider>()
        .AddSingleton<FubarDev.FtpServer.FileSystem.IFileSystemClassFactory, MountFtpFileSystemFactory>()
        // 覆盖默认的 SimplePasvAddressResolver（它没有任何配置入口）：ftp_public_host + ftp_pasv_port_range。
        .AddSingleton<FubarDev.FtpServer.IPasvAddressResolver, SettingsPasvAddressResolver>()
        // 关闭数据通道 TLS 时的异常会带走控制连接（见 TolerantSslStreamWrapperFactory 注释）。
        .AddSingleton<FubarDev.FtpServer.Authentication.ISslStreamWrapperFactory, TolerantSslStreamWrapperFactory>()
        // 显式 FTPS（AUTH TLS）的证书来源；隐式 FTPS 的控制流适配器与连接配置器。
        .AddSingleton<IConfigureOptions<FubarDev.FtpServer.AuthTlsOptions>, SettingsAuthTlsOptionsConfigurator>()
        .AddSingleton<FubarDev.FtpServer.IFtpControlStreamAdapter, SettingsImplicitTlsStreamAdapter>()
        .AddSingleton<FubarDev.FtpServer.IFtpConnectionConfigurator, SettingsImplicitTlsConnectionConfigurator>());
    builder.Services.Configure<FubarDev.FtpServer.FtpServerOptions>(opts =>
    {
        var (addr, port) = FtpListenParser.Parse(appConfig.FTP.Listen);
        opts.ServerAddress = addr;
        opts.Port = port;
    });
    builder.Services.AddHostedService<FtpHostedService>();
    builder.Services.AddHostedService<SftpHostedService>();

    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen();

    var app = builder.Build();

    // 初始化阶段（建库/种子数据）发生在管道搭建之前，此时 DI 已可用但还没经过中间件，
    // 单独取一个 ILogger 供 DbInitializer 记录凭据类消息。
    var startupLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("OpenList.Startup");

    // Phase 16: global error handling (outermost — swallows exceptions into a
    // Resp JSON, mirrors gin.Recovery) then request access log (mirrors
    // FilteredLogger). Both wrap static files + API + SPA fallback.
    app.UseMiddleware<ErrorHandlingMiddleware>();
    app.UseMiddleware<RequestLogMiddleware>(appConfig.Log.Filter);

    // Serve static files BEFORE routing so that asset requests (e.g. /assets/*.js)
    // are handled here and never reach the SPA fallback catch-all ({*path}).
    var distFullPath = Path.GetFullPath(appConfig.DistDir);
    if (Directory.Exists(distFullPath))
    {
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new PhysicalFileProvider(distFullPath),
            RequestPath = "",
            // 静态文件默认**不带任何 Cache-Control**，浏览器会按 Last-Modified 做启发式缓存：
            // 前端重建后 index.html 仍是旧的，于是继续引用旧 hash 的 chunk —— 表现为「代码明明
            // 改了、页面上还是旧版，甚至少了一个入口」。这里按文件性质分两档：
            //   /assets/*   文件名带内容 hash，内容变则名字变 → 长缓存 + immutable；
            //   其余        index.html、favicon、public 下的原样资源 → 每次回源校验。
            // SPA fallback（下面的 MapFallback）本来就给 index.html 设了 no-store，两处口径一致。
            OnPrepareResponse = ctx =>
            {
                var path = ctx.Context.Request.Path.Value ?? "";
                var headers = ctx.Context.Response.Headers;
                if (path.StartsWith("/assets/", StringComparison.OrdinalIgnoreCase))
                {
                    headers.CacheControl = "public, max-age=31536000, immutable";
                }
                else
                {
                    headers.CacheControl = "no-cache, no-store, must-revalidate";
                    headers.Pragma = "no-cache";
                    headers.Expires = "0";
                }
            }
        });
    }

    app.UseRouting();
    // Endpoint CORS metadata must be visible to the middleware (including explicit opt-outs).
    app.UseCors();
    app.UseAuthentication();
    app.UseAuthorization();

    // Phase 16 middleware: MaxAllowed concurrent-request gate (mirrors Go's
    // middlewares.MaxAllowed, wired when MaxConnections > 0), then download/upload
    // rate-limit stream wrapping (mirrors middlewares.Download/UploadRateLimiter).
    if (appConfig.MaxConnections > 0)
        app.UseMiddleware<MaxAllowedMiddleware>(appConfig.MaxConnections);
    app.UseMiddleware<RateLimitMiddleware>(RateLimitDirection.Download);
    app.UseMiddleware<RateLimitMiddleware>(RateLimitDirection.Upload);

    if (app.Environment.IsDevelopment())
    {
        app.UseSwagger();
        app.UseSwaggerUI();
        // Phase 16: Scalar API reference at /scalar — points at Swashbuckle's
        // swagger.json so it reuses the existing OpenAPI document.
        app.MapScalarApiReference(options =>
        {
            options.WithTitle("OpenList API");
            options.WithDefaultHttpClient(ScalarTarget.CSharp, ScalarClient.HttpClient);
            options.WithOpenApiRoutePattern("/swagger/v1/swagger.json");
        });
    }

    // Health check
    app.MapHealthEndpoints();

    // Phase 2: Auth + Me
    app.MapAuthApi();
    app.MapAuthnApi();
    app.MapMeApi();
    // Phase 3: Admin (storage + driver + user management)
    app.MapAdminApi();
    // 插件管理：运行版本 / 待生效版本、安装预检与确认、启停 / 回退 / 卸载、脱敏配置表单。
    app.MapPluginApi();
    app.MapBackupApi();
    // Phase 4: Filesystem operations
    app.MapFsApi();
    // Phase 6: Task management
    app.MapTaskApi();
    // Phase 10: S3-compatible gateway
    app.MapS3Api();
    // Phase 11: WebDAV server
    app.MapWebDavApi();
    // Public settings + archive extensions
    app.MapPublicApi();
    // Signed download/proxy endpoints (/d/, /p/) — public, HMAC-verified
    app.MapSignApi();
    // Plist (iOS IPA manifest) — public
    app.MapMiscApi();
    // 媒体域端点（媒体库 / 扫描 / 刮削 / 个人状态 / 口味 / 字幕 — 由 OpenList.Media 模块挂载）
    app.MapMediaModule();
    // Multipart (chunked) upload — auth'd
    app.MapMultipartApi();
    // Torrent endpoints (parse / upload_parse / rapid_upload / generate) — auth'd
    app.MapTorrentApi();
    // MCP (Model Context Protocol) server — admin, gated by MCP.Enable
    app.MapMcpApi();
    // Debug endpoints (/debug/*) — Development only (mirrors Go flags.Debug || flags.Dev)
    if (app.Environment.IsDevelopment())
    {
        app.MapDebugApi();
    }
    // SPA fallback — matches ALL unmatched paths (including those with file extensions),
    // mirroring Go's NoRoute catch-all. The default MapFallback uses {*path:nonfile}
    // which excludes paths with extensions (e.g. /somefile.txt) and returns 404.
    app.MapFallback("{*path}", async (HttpContext ctx, ISettingService settings) =>
    {
        // An unknown/retired media API must never be served as the SPA's HTML shell.
        if (ctx.Request.Path.StartsWithSegments("/jellyfin"))
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (ctx.Request.Path.StartsWithSegments("/api/media"))
        {
            await Results.Json(Resp.Fail("media endpoint not found", RespCodes.NotFound),
                statusCode: StatusCodes.Status404NotFound).ExecuteAsync(ctx);
            return;
        }
        var distDir = appConfig.DistDir;
        var indexPath = Path.Combine(distDir, "index.html");
        if (!File.Exists(indexPath))
        {
            ctx.Response.StatusCode = 404;
            return;
        }

        ctx.Response.ContentType = "text/html";
        // Prevent caching of index.html so users always get the latest app shell
        ctx.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
        ctx.Response.Headers.Pragma = "no-cache";
        ctx.Response.Headers.Expires = "0";

        // 站点设置里的自定义 head/body 片段（`customize_head` / `customize_body`）。
        // 语义与 Go 版一致：原样插入，管理员自己负责内容合法 —— 所以这里不做转义。
        // 全部为空时走 SendFileAsync，避免把整页 HTML 读进内存再写一遍。
        string head = "";
        string body = "";
        try
        {
            var pub = await settings.GetPublicAsync();
            head = pub.Data?.TryGetValue("customize_head", out var h) == true ? h ?? "" : "";
            body = pub.Data?.TryGetValue("customize_body", out var b) == true ? b ?? "" : "";
        }
        catch
        {
            // 设置表读不出来不该让首页 500 —— 退化成不带自定义片段的原始外壳。
        }

        if (head.Length == 0 && body.Length == 0)
        {
            await ctx.Response.SendFileAsync(indexPath);
            return;
        }

        var html = await File.ReadAllTextAsync(indexPath, ctx.RequestAborted);
        html = SpaHtmlInjector.Apply(html, head, body);
        await ctx.Response.WriteAsync(html, ctx.RequestAborted);
    });

    // Initialize database + seed admin user + load storages
    using (var scope = app.Services.CreateScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        // Development ⇒ 用 "admin" 作为内置管理员初始密码（对齐 Go 的 --dev），
        // 免去本地每次都走一遍 Web 安装向导。生产环境未配置 AdminPassword 时不建管理员，
        // 改由 /api/public/init/setup 在用户首次访问时创建。
        // 注入 logger 是为了让初始密码落到日志文件：桌面端把核心当日志子进程拉起（GUI 无控制台），
        // 只 Console.WriteLine 的话用户根本看不到自己第一次的登录密码。
        await DbInitializer.InitializeAsync(
            db, appConfig, app.Environment.IsDevelopment(), logger: startupLogger);

        // 先按启用清单加载插件并注册能力，再加载存储挂载与后台任务。
        await scope.ServiceProvider.GetRequiredService<PluginHost>().LoadAsync();

        // Load all enabled storages into the mount filesystem FIRST: restart reconciliation
        // (RestoreAsync) resolves destination storages and queries download tools in the background.
        var storageSvc = scope.ServiceProvider.GetRequiredService<IStorageService>();
        await storageSvc.LoadAllAsync();

        // Restore persisted task records (x_tasks) and reconcile tasks interrupted by the
        // previous shutdown. Reconciliation runs in the background and updates the records.
        await scope.ServiceProvider.GetRequiredService<ITaskService>().RestoreAsync();

        // Restore persisted search-index progress (Go bootstrap.InitIndex): re-enables
        // incremental updates after restart and recovers a stale "running" state.
        var searchSvc = scope.ServiceProvider.GetRequiredService<ISearchService>();
        await searchSvc.InitIndexAsync();

        // Recover staged uploads before accepting requests.
        if (scope.ServiceProvider.GetRequiredService<IMultipartUploadService>() is MultipartUploadService mp)
            mp.StartGc();

        // Start S3 multipart-upload GC (Go s3Backend.startReaper): sweep orphaned part dirs
        // from a previous run and begin periodic TTL reaping of abandoned uploads.
        scope.ServiceProvider.GetRequiredService<S3MultipartStore>().StartGc();
    }

    app.Run();

}
catch (Exception ex)
{
    Log.Fatal(ex, "OpenList server terminated unexpectedly");
    throw;
}
finally
{
    await Log.CloseAndFlushAsync();
}

/// <summary>
/// 程序入口 Program 类（partial，仅用于类型公开以支持集成测试中的
/// WebApplicationFactory<Program> 引用）。
/// </summary>
public partial class Program { }
