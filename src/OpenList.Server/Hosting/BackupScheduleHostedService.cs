using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenList.Infrastructure.Backup;

namespace OpenList.Server.Hosting;

/// <summary>
/// 定时备份调度宿主：启动后先整理上次中断的执行记录，再按 30 秒节拍检查到期计划。
/// 真正的执行、唯一时间窗与恢复维护暂停都在 <see cref="BackupScheduleService"/> 中完成，
/// 这里只负责按时叫醒它并记录日志。
/// </summary>
public sealed class BackupScheduleHostedService : BackgroundService
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<BackupScheduleHostedService> _logger;

    public BackupScheduleHostedService(
        IServiceScopeFactory scopeFactory,
        ILogger<BackupScheduleHostedService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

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

        try
        {
            using var scope = _scopeFactory.CreateScope();
            await scope.ServiceProvider.GetRequiredService<BackupScheduleService>().RecoverInterruptedAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Backup interrupted-run recovery failed");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<BackupScheduleService>();
                var runs = await service.RunDueAsync(stoppingToken);
                if (runs.Count > 0)
                    _logger.LogInformation("Scheduled backup runs created: {Count}", runs.Count);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Backup schedule tick failed");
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
