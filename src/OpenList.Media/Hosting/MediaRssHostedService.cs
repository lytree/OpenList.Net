using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenList.Core.Interfaces;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Hosting;

/// <summary>
/// RSS 订阅宿主：每 30 秒推进已提交候选（下载状态 / 文件稳定 / 自动整理 / 扫描核对），
/// 并检查到期的启用订阅。暂停订阅不再产生新候选与新下载，已启动任务仍在任务中心管理。
/// <para>
/// 恢复维护期间（数据库整库恢复）暂停本轮，避免在恢复过程中发起移动或扫描。
/// </para>
/// </summary>
public sealed class MediaRssHostedService : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);

    /// <summary>启动后等待：让数据库迁移、任务恢复与扫描恢复先完成。</summary>
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(30);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOperationMaintenanceGate? _maintenance;
    private readonly ILogger<MediaRssHostedService> _logger;

    /// <summary>创建 RSS 订阅宿主。</summary>
    public MediaRssHostedService(
        IServiceScopeFactory scopeFactory,
        ILogger<MediaRssHostedService> logger,
        IOperationMaintenanceGate? maintenance = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _maintenance = maintenance;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var lease = _maintenance?.TryEnterBackgroundOperation();
                if (_maintenance is not null && lease is null)
                {
                    await Task.Delay(Tick, stoppingToken);
                    continue;
                }
                using var scope = _scopeFactory.CreateScope();
                var rss = scope.ServiceProvider.GetRequiredService<IMediaRssService>();
                var advanced = await rss.ReconcileAsync(stoppingToken);
                var checkedSubs = await rss.CheckDueAsync(stoppingToken);
                if (advanced > 0 || checkedSubs > 0)
                    _logger.LogInformation("rss reconcile advanced {Advanced} candidate(s), checked {Checked} subscription(s)", advanced, checkedSubs);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "rss hosted tick failed");
            }

            try
            {
                await Task.Delay(Tick, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
