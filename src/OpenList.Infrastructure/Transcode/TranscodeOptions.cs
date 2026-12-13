using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenList.Core.Configuration;
using OpenList.Core.Interfaces;

namespace OpenList.Infrastructure.Transcode;

/// <summary>
/// 按需转码服务的只读配置快照（由设置项映射而来）。
///
/// <para>
/// 口径与 <see cref="Thumbnails.ThumbnailOptions"/> 一致：快照 + 后台定时刷新，
/// 不按请求读库 —— 每个分片请求都要判定一次并发与缓存上限，逐次查库会把转码拖慢。
/// </para>
/// </summary>
public sealed record TranscodeOptions
{
    /// <summary>分片缓存目录（绝对路径）。必须放本地盘，网络盘会让每片写缓存变成远端写。</summary>
    public string CacheFolder { get; init; } = string.Empty;

    /// <summary>缓存容量上限（字节）；超限按 LRU（最后访问时间）淘汰。</summary>
    public long CacheMaxBytes { get; init; } = 10L * 1024 * 1024 * 1024;

    /// <summary>缓存有效期：超过这么久没被访问的分片目录直接删掉。</summary>
    public TimeSpan CacheTtl { get; init; } = TimeSpan.FromHours(6);

    /// <summary>全局并发上限；0 表示按 CPU 核数自动取值。</summary>
    public int Concurrency { get; init; }

    /// <summary>无消费者宽限：编码任务的所有请求都放弃后，再等这么久才杀进程。
    /// 用户来回拖动时「刚离开又回来」很常见，立刻杀会白丢一次编码。</summary>
    public TimeSpan IdleGrace { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 预编码窗口：一个连续编码会话最多往后编多少秒（分片数 = 窗口秒数 / 6）。
    /// <para>
    /// 太小会退化成「每片一个进程」（启动开销全摊在播放间隙里），太大会在用户暂停/退出后
    /// 白烧 CPU 和白占缓存。60 秒是「播放器缓冲得住、又不至于编太多」的折中。
    /// </para>
    /// </summary>
    public int LookaheadSeconds { get; init; } = 60;

    /// <summary>
    /// ffmpeg 可执行文件路径；空表示按环境变量 / PATH 查找。
    /// 与缩略图共用同一个值：同一台机器上没必要装两份 ffmpeg。
    /// </summary>
    public string? FfmpegPath { get; init; }

    /// <summary>解析后的全局并发上限（默认 CPU 核数的一半，至少 1）。</summary>
    public int EffectiveConcurrency
        => Concurrency > 0 ? Concurrency : Math.Max(1, Environment.ProcessorCount / 2);

    /// <summary>
    /// 把设置项字典映射成快照。缺键、格式错误的项一律退回默认值，不抛异常 ——
    /// 一个拼错的设置项不该让播放直接 500。
    /// </summary>
    /// <param name="settings">设置键值对。</param>
    /// <param name="dataDir">数据目录（缓存目录留空时的落点）。</param>
    public static TranscodeOptions FromSettings(IReadOnlyDictionary<string, string> settings, string dataDir)
    {
        var cacheFolder = Get(settings, "transcode_cache_folder");
        if (string.IsNullOrWhiteSpace(cacheFolder))
            cacheFolder = Path.Combine(dataDir, "transcode");
        else if (!Path.IsPathRooted(cacheFolder))
            cacheFolder = Path.GetFullPath(Path.Combine(dataDir, cacheFolder));

        return new TranscodeOptions
        {
            CacheFolder = cacheFolder,
            CacheMaxBytes = Math.Max(256, GetInt(settings, "transcode_cache_max_mb", 10240)) * 1024L * 1024L,
            CacheTtl = TimeSpan.FromHours(Math.Clamp(GetInt(settings, "transcode_cache_ttl_hours", 6), 1, 720)),
            Concurrency = Math.Max(0, GetInt(settings, "transcode_concurrency", 0)),
            IdleGrace = TimeSpan.FromSeconds(Math.Clamp(GetInt(settings, "transcode_idle_grace_seconds", 60), 0, 600)),
            LookaheadSeconds = Math.Clamp(GetInt(settings, "transcode_lookahead_seconds", 60), 6, 600),
            // 转码自己的路径优先，留空时复用缩略图那份 —— 一台机器只需要一个 ffmpeg。
            FfmpegPath = PickPath(Get(settings, "transcode_ffmpeg_path"), Get(settings, "thumb_ffmpeg_path")),
        };
    }

    private static string? PickPath(string primary, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(primary)) return primary.Trim();
        return string.IsNullOrWhiteSpace(fallback) ? null : fallback.Trim();
    }

    /// <summary>默认实例（未读到设置前的兜底：默认缓存目录 + 默认上限）。</summary>
    public static TranscodeOptions Default(string dataDir)
        => new() { CacheFolder = Path.Combine(dataDir, "transcode") };

    private static string Get(IReadOnlyDictionary<string, string> settings, string key)
        => settings.TryGetValue(key, out var value) ? value : string.Empty;

    private static int GetInt(IReadOnlyDictionary<string, string> settings, string key, int defaultValue)
        => settings.TryGetValue(key, out var value) && int.TryParse(value, out var parsed) ? parsed : defaultValue;
}

/// <summary>
/// 设置项 → <see cref="TranscodeOptions"/> 快照的持有者（单例，后台每 20 秒刷新一次）。
/// </summary>
public sealed class TranscodeOptionsProvider : IDisposable
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(20);

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<TranscodeOptionsProvider> _log;
    private readonly string _dataDir;
    private readonly CancellationTokenSource _stop = new();
    private volatile TranscodeOptions _current;

    /// <summary>创建提供者并启动刷新循环。</summary>
    /// <param name="scopes">作用域工厂（读取 scoped 的 <see cref="ISettingService"/>）。</param>
    /// <param name="appConfig">应用配置（用于确定数据目录）。</param>
    /// <param name="log">日志器。</param>
    public TranscodeOptionsProvider(
        IServiceScopeFactory scopes,
        AppConfiguration appConfig,
        ILogger<TranscodeOptionsProvider> log)
    {
        _scopes = scopes;
        _log = log;
        _dataDir = ResolveDataDir(appConfig);
        _current = TranscodeOptions.Default(_dataDir);
        _ = Task.Run(RefreshLoopAsync);
    }

    /// <summary>当前快照（永不为 null）。</summary>
    public TranscodeOptions Current => _current;

    /// <summary>立即重读一次设置（启动流程与测试用）。</summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var settings = scope.ServiceProvider.GetService<ISettingService>();
            if (settings is null) return;
            var resp = await settings.ListAsync(ct).ConfigureAwait(false);
            if (resp.Code != 200 || resp.Data is null) return;
            var dict = resp.Data.ToDictionary(s => s.Key, s => s.Value ?? string.Empty, StringComparer.Ordinal);
            _current = TranscodeOptions.FromSettings(dict, _dataDir);
        }
        catch (Exception ex)
        {
            // 设置读不出来时保留上一份快照：转码不生效可以接受，播放接口不能因此报错。
            _log.LogDebug(ex, "transcode: refresh options failed");
        }
    }

    private async Task RefreshLoopAsync()
    {
        await RefreshAsync(_stop.Token).ConfigureAwait(false);
        using var timer = new PeriodicTimer(RefreshInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
                await RefreshAsync(_stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 进程退出
        }
    }

    /// <summary>dataDir 的解析与 Program.cs 一致：数据库文件所在目录。</summary>
    private static string ResolveDataDir(AppConfiguration appConfig)
    {
        var dbFile = appConfig.Database?.DBFile;
        if (string.IsNullOrWhiteSpace(dbFile)) return AppContext.BaseDirectory;
        return Path.GetDirectoryName(Path.GetFullPath(dbFile)) ?? AppContext.BaseDirectory;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }
}
