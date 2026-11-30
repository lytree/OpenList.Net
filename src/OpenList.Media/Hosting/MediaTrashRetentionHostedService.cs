using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenList.Core.Interfaces;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Hosting;

/// <summary>
/// 回收站留存清理：按设置项 <c>media_trash_retention_days</c>（默认 7 天）滚动删除
/// 各库 <c>TrashDirectory</c> 里过旧的删除文件。
///
/// <para>
/// 「清空回收站」是用户的显式动作；这个任务补的是另一半语义 —— 用户删了文件但一直不回来清，
/// 回收站会无限增长。删除口径用文件的 <c>LastWriteTime</c>（移入回收站时驱动通常不改时间，
/// 因此等于原文件的修改时间），天数为 0 表示永久保留。
/// </para>
/// <para>
/// 每天一轮、启动后等 10 分钟：留存以天为单位，没必要高频；启动期把它排在自动扫描之后。
/// </para>
/// </summary>
public sealed class MediaTrashRetentionHostedService : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromDays(1);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(10);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<MediaTrashRetentionHostedService> _logger;

    /// <summary>创建回收站留存清理后台服务。</summary>
    public MediaTrashRetentionHostedService(
        IServiceScopeFactory scopeFactory,
        ILogger<MediaTrashRetentionHostedService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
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
                await PurgeAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "trash retention tick failed");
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

    /// <summary>按设置的天数清理一轮。0 或非法值表示永久保留。</summary>
    private async Task PurgeAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<ISettingService>();
        var cleanup = scope.ServiceProvider.GetRequiredService<IMediaCleanupService>();

        var resp = await settings.GetAsync("media_trash_retention_days", ct);
        var days = int.TryParse(resp.Code == 200 ? resp.Data?.Value : null, out var d) ? d : 0;
        if (days <= 0) return;

        var removed = await cleanup.PurgeTrashAsync(days, ct);
        if (removed > 0)
            _logger.LogInformation(
                "purged {Count} files from media trash older than {Days} days", removed, days);
    }
}
