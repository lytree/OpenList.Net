using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using OpenList.Media.Endpoints;
using OpenList.Media.Hosting;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Providers;
using OpenList.Media.Providers.Code;
using OpenList.Media.Services;

namespace OpenList.Media;

/// <summary>
/// 媒体域模块入口：一处完成该领域全部 DI 注册与路由挂载。
/// <para>
/// 宿主（<c>OpenList.Server/Program.cs</c>）只调用
/// <see cref="AddMediaModule"/> 与 <see cref="MapMediaModule"/> 两行，
/// 不感知任何具体服务类型；媒体域因此可以整块移除或替换而不牵动宿主。
/// </para>
/// <para>
/// 依赖方向固定为 <c>Media → Media.Domain + Infrastructure + Core</c>，
/// Infrastructure 仅依赖 <c>Media.Domain</c>（EF 映射），不反向引用本程序集。
/// </para>
/// </summary>
public static class MediaModule
{
    /// <summary>
    /// 注册媒体域服务。
    /// <para>
    /// 生命周期约定：除 <see cref="IMediaScanService"/> 外的服务都按请求作用域注册
    /// （它们直接使用 scoped 的 <c>OpenListDbContext</c>）；扫描服务是单例，
    /// 由它自己在后台任务里 <c>CreateScope</c>，避免长任务拖住请求作用域的上下文。
    /// </para>
    /// </summary>
    /// <param name="proxy">
    /// 媒体域出站代理（命令行 <c>--proxy</c> / <c>OpenList__Proxy</c>）。为 null 时保持
    /// 框架默认 handler，系统代理与 <c>HTTPS_PROXY</c> 等环境变量照旧生效。
    /// </param>
    public static IServiceCollection AddMediaModule(this IServiceCollection services, MediaProxy? proxy = null)
    {
        proxy ??= MediaProxy.Disabled;

        // 刮削与字幕走独立的命名 HttpClient，便于统一配置超时/代理。
        // 代理只在这四个客户端上生效：存储驱动的出网是另一套（每个存储自己的下载代理字段），
        // 不能因为「刮削要走梯子」就把整个网盘流量也塞进代理。
        services.AddHttpClient("tmdb").UseMediaProxy(proxy);
        services.AddHttpClient("opensubtitles").UseMediaProxy(proxy);
        // 番号来源链共用这一个客户端：超时压到 20s（单家还有 12s 预算，双重兜底），
        // UA 由每个请求自己带 —— 番号站对默认 UA 很敏感，不在客户端层面钉死。
        services.AddHttpClient("code", client => client.Timeout = TimeSpan.FromSeconds(20))
            .UseMediaProxy(proxy);
        // 弹幕在线拉取：只在用户手动点击时出网，超时压到 15s。
        // Referer 必须钉死成 b 站主页，否则 comment.bilibili.com 直接 403。
        services.AddHttpClient("bilibili", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(15);
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0 Safari/537.36");
            client.DefaultRequestHeaders.Referrer = new Uri("https://www.bilibili.com/");
        }).UseMediaProxy(proxy);
        // 「找资源」按关键词并发请求多个索引站；超时压短，避免弹层等一个挂掉的站点。
        services.AddHttpClient("resource_search", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(12);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("OpenList.Net/1.0");
        }).UseMediaProxy(proxy);
        // RSS 订阅抓取：关闭自动重定向（由 RssFeedFetcher 逐跳校验目的地址），超时 20s。
        services.AddHttpClient("rss", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(25);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("OpenList.Net/1.0 (RSS)");
        }).ConfigurePrimaryHttpMessageHandler(() =>
        {
            var handler = (SocketsHttpHandler)proxy.CreatePrimaryHandler();
            handler.AllowAutoRedirect = false;
            handler.ConnectTimeout = TimeSpan.FromSeconds(8);
            return handler;
        });

        services.AddSingleton(new OpenList.Media.Endpoints.ContentPublicationRuntime(false));
        services.AddSingleton(new OpenList.Media.Endpoints.ResourceGraphRuntime(false));
        services.AddSingleton(new OpenList.Media.Endpoints.StandaloneWorkRuntime(false));
        services.AddSingleton(new OpenList.Media.Endpoints.StandaloneMetadataRuntime(false));
        services.AddSingleton(new StandalonePosterRuntime());
        services.AddSingleton(new StandalonePosterReadApprovalRuntime());
        services.AddSingleton(new StandalonePosterReadConfirmRuntime());
        services.AddSingleton(new StandalonePosterReadHost());
        services.AddSingleton<StandalonePosterReadApprovalStore>();
        services.AddSingleton<OpenList.Media.Endpoints.StandaloneWorkPlanStore>();
        services.AddSingleton<OpenList.Media.Endpoints.StandaloneManualPlanStore>();
        services.AddSingleton(new OpenList.Media.Endpoints.PluginLandingRuntime(false));
        services.AddScoped<OpenList.Media.Services.ResourceIntakeBackgroundDiscovery>();
        services.AddSingleton(new MediaGraphConsumerRuntime(false));
        services.AddHttpContextAccessor();
        services.AddSingleton(new OpenList.Media.Endpoints.AdditionalRootMetadataRuntime(false));
        services.AddSingleton(new OpenList.Media.Endpoints.AdditionalRootScrapeRuntime(false,null));
        services.AddSingleton(new OpenList.Media.Endpoints.AdditionalRootIntakeRuntime(false,null));
        services.AddSingleton(new OpenList.Media.Endpoints.AdditionalRootLandingRuntime(false));
        services.AddSingleton(new OpenList.Media.Endpoints.AdditionalRootRenameRuntime(false));
        services.AddSingleton(new OpenList.Media.Endpoints.AdditionalRootRenameExecutionRuntime(false));
        services.AddSingleton(new OpenList.Media.Endpoints.AdditionalRootRenameResolutionRuntime(false));
        services.AddSingleton(new OpenList.Media.Endpoints.AdditionalRootNativeAttemptRuntime(false,null));
        services.AddSingleton(new OpenList.Media.Endpoints.AdditionalRootRejectedReconciliationRuntime(false));
        services.AddSingleton(new OpenList.Media.Endpoints.AdditionalRootSuccessfulReconciliationRuntime(false));
        services.AddSingleton<OpenList.Media.Endpoints.ContentPlaybackGrantStore>();
        services.AddSingleton(new OpenList.Media.Endpoints.ProtectedJellyfinClientRuntime(false));
        services.AddSingleton<OpenList.Media.Endpoints.ProtectedJellyfinDeviceGrantStore>();
        services.AddScoped<IMediaLibraryService, MediaLibraryService>();
        services.AddScoped<IMediaCatalogService, MediaCatalogService>();
        services.AddScoped<IMediaMetadataService, MediaMetadataService>();
        services.AddSingleton(new PrimaryMetadataRuntime(false));
        services.AddScoped<PrimaryMetadataService>();
        services.AddScoped<IPrimaryMetadataProviderResolver, OfficialPrimaryMetadataProviderResolver>();
        services.AddScoped<PrimaryMetadataSyncService>();
        services.AddScoped<IPrimaryMetadataConditionalWriter, ClosedPrimaryMetadataWriter>();
        // 创作者身份治理：别名与合并（旧 id 沿合并链解析到目标）。
        services.AddScoped<IMediaPersonService, MediaPersonService>();
        services.AddScoped<IUserMediaStateService, UserMediaStateService>();
        // 文件级状态：按文件续播（多集/分段/多版本），与条目级状态各记各的。
        services.AddScoped<IUserMediaFileStateService, UserMediaFileStateService>();
        services.AddScoped<IWatchSessionService, WatchSessionService>();
        services.AddScoped<IMediaPlaylistService, MediaPlaylistService>();
        // 两个元数据 provider：单例解析（GetRequiredService<IMetadataProvider>）回到 TMDB；
        // MediaMetadataService 注入 IEnumerable<IMetadataProvider> 拿到全部两个，按 Name 解析。
        services.AddScoped<TmdbMetadataProvider>();
        // 番号域：provider 只做「番号 → 元数据」的壳，真正的查询由来源链按番号形态分发。
        // 新增一个站 = 新增一个 ICodeSource 实现（链的注册是一行），顺序在 CodeSourceChain.Routes。
        services.AddScoped<ICodeSourceOptions, SettingCodeSourceOptions>();
        // 失败记忆必须跨请求存活（单例）：同一进程内的批量刮削共用一个 MISS/冷却账本。
        services.AddSingleton<CodeMissMemory>();
        services.AddScoped<ICodeSource, R18DevSource>();
        services.AddScoped<ICodeSource, OnePondoSource>();
        services.AddScoped<ICodeSource, Fc2Source>();
        services.AddScoped<ICodeSource, JavBusSource>();
        services.AddScoped<ICodeSource, JavDbSource>();
        services.AddScoped<ICodeSource, AvsoxSource>();
        services.AddScoped<ICodeSource, CustomApiCodeSource>();
        services.AddScoped<CodeSourceChain>();
        services.AddScoped<CodeMetadataProvider>();
        services.AddScoped<IMetadataProvider>(sp => sp.GetRequiredService<TmdbMetadataProvider>());
        services.AddScoped<IMetadataProvider>(sp => sp.GetRequiredService<CodeMetadataProvider>());
        services.AddScoped<ISubtitleProvider, OpenSubtitlesProvider>();
        services.AddScoped<ISubtitleService, SubtitleService>();
        // 弹幕：本地文件读取 + 手动在线拉取（与字幕分开，见 IDanmakuService 的注释）。
        services.AddScoped<IDanmakuService, DanmakuService>();

        // 关注 → 新作品更新流：provider 是 TMDB combined_credits，换 RSS 连接器时只换这一行。
        services.AddScoped<IPersonFeedProvider, TmdbPersonFeedProvider>();
        services.AddScoped<IMediaFollowService, MediaFollowService>();
        // 想看（库外作品清单）与「想看 → 下载」：下载那层只依赖离线下载底座，不认识具体工具。
        services.AddScoped<IMediaWantService, MediaWantService>();
        services.AddScoped<EpisodeDownloadService>();
        services.AddScoped<IMediaDownloadService, MediaDownloadService>();
        services.AddSingleton<OpenList.Infrastructure.TaskRecovery.IOfflineMediaTargetGuard, MediaDownloadTargetGuard>();
        // RSS 订阅入库（0.9.4）：安全抓取、候选去重、自动下载 / 整理 / 扫描核对。
        services.AddSingleton<IRssHostResolver, SystemRssHostResolver>();
        services.AddScoped<IRssFeedFetcher, RssFeedFetcher>();
        services.AddScoped<IMediaRssService, MediaRssService>();
        // 找资源：只要配置了索引站就能用，返回结果只用于填充下载 URL，不落库。
        services.AddScoped<IResourceSearchService, ResourceSearchService>();
        // 数据清理：孤儿行 / 重复文件 / 单条删除 / 回收站。文件操作走 IFileSystemService + 内部系统身份。
        services.AddScoped<MediaCleanupService>();
        services.AddScoped<IMediaCleanupService>(sp => sp.GetRequiredService<MediaCleanupService>());
        // 批量整理：模板预览、分组确认、执行与撤销（按批次 / 分组 / 明细持久化）。
        services.AddScoped<IMediaOrganizeService, MediaOrganizeService>();
        // 用户自定义标签：建 / 删 / 合并 / 条目标签，读取按可见条目统计。
        services.AddScoped<IMediaTagService, MediaTagService>();
        // 元数据复核：低置信度条目 + 人工修正（修正字段记为 manual 所有权）。
        services.AddScoped<IMediaReviewService, MediaReviewService>();
        // 时间轴预览精灵图：生成态需要跨请求缓存与单飞，注册为单例（内部按需开作用域读设置）。
        services.AddSingleton<MediaSpriteService>();
        // Jellyfin 实验兼容层（0.9.3）：令牌、诊断日志与显示偏好均为进程内单例；管理服务按请求。
        services.AddSingleton<JellyfinCompatState>();
        services.AddSingleton<JellyfinSessionStore>();
        services.AddSingleton<JellyfinRequestLog>();
        services.AddSingleton<JellyfinPreferenceStore>();
        services.AddScoped<JellyfinCompatService>();

        // 扫描执行器是 transient：无可释放资源，只借用调用方传入的 DbContext。
        services.AddTransient<MediaLibraryScanner>();
        services.AddSingleton<IMediaScanService, MediaScanService>();
        // 整库刮削的运行态必须单例：IMediaMetadataService 是 Scoped，
        // 把守卫放它身上等于每次请求一个新锁，双击并发照进不误。
        services.AddSingleton<MediaScrapeCoordinator>();

        // 定时增量扫描：间隔取自设置项 media_auto_scan_interval_hours，0 表示关闭（默认）。
        services.AddHostedService<MediaOperationRecovery>();
        services.AddHostedService<MediaOrganizeRecovery>();
        services.AddHostedService<LibraryExtractionWorker>();
        services.AddHostedService<MediaAutoScanHostedService>();
        services.AddHostedService<ResourceAdmissionEventCaptureWorker>();
        services.AddHostedService<PrimaryMetadataWorker>();
        // 关注更新检查：间隔取自 media_follow_check_interval_hours，0 表示关闭（默认）。
        services.AddHostedService<MediaFollowCheckHostedService>();
        // 下载状态轮询：把下载器任务状态映射回 x_media_downloads，并在完成后触发扫描。
        services.AddHostedService<MediaDownloadWatchHostedService>();
        // RSS 订阅：到期检查 + 候选推进（下载 / 稳定 / 整理 / 扫描核对）。
        services.AddHostedService<MediaRssHostedService>();
        // 观看会话留存清理：天数取自 media_watch_retention_days，0 表示永久保留。
        services.AddHostedService<WatchSessionRetentionHostedService>();
        services.AddHostedService<MediaTrashRetentionHostedService>();

        return services;
    }

    /// <summary>
    /// 给命名客户端挂上媒体域的出站代理。
    /// <para>
    /// 未配置代理时<b>不替换</b> primary handler —— 保持框架默认，系统代理与
    /// <c>HTTPS_PROXY</c> 环境变量的既有行为不变；配置了才换成带 <see cref="System.Net.WebProxy"/> 的那一个。
    /// </para>
    /// </summary>
    private static IHttpClientBuilder UseMediaProxy(this IHttpClientBuilder builder, MediaProxy proxy)
        => proxy.Enabled
            ? builder.ConfigurePrimaryHttpMessageHandler(() => proxy.CreatePrimaryHandler())
            : builder;

    /// <summary>挂载 <c>/api/media</c> 路由组（全部需要登录，权限在端点内按用户校验）。</summary>
    public static IEndpointRouteBuilder MapMediaModule(this IEndpointRouteBuilder app)
    {
        var mapped = MediaEndpoints.MapMediaApi(app);
        JellyfinAdminEndpoints.MapJellyfinAdminApi(app);
        return mapped;
    }
}
