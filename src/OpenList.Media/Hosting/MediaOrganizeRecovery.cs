using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Hosting;

/// <summary>
/// 启动时对账上次中断的批量整理批次：只有能确认目标身份的移动才补记路径并记为完成，
/// 其余转人工核对；不会自动重放移动。宿主在启动本宿主服务前已加载存储，因此执行一次即可。
/// </summary>
internal sealed class MediaOrganizeRecovery(IServiceScopeFactory scopes, ILogger<MediaOrganizeRecovery> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var organize = scope.ServiceProvider.GetRequiredService<IMediaOrganizeService>();
                await organize.RecoverAsync(stoppingToken);
                return;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning(ex, "Media organize recovery deferred");
                try { await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }
    }
}
