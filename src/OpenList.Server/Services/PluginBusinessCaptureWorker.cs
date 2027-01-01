namespace OpenList.Server.Services;

/// <summary>Durable completion-event observer and default-closed reviewed retry loop; proposed actions never execute.</summary>
public sealed class PluginBusinessCaptureWorker(PluginBusinessDispatchService service,IConfiguration config,
    ILogger<PluginBusinessCaptureWorker> logger):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var offset=0;var retryOffset=0;
        while(!stoppingToken.IsCancellationRequested)
        {
            try{offset=await service.CapturePageAsync(offset,stoppingToken);}
            catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){return;}
            catch(Exception){offset=0;logger.LogWarning("Plugin business event observation unavailable; existing evidence retained.");}
            try{retryOffset=await service.RetryPageAsync(retryOffset,stoppingToken);}
            catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){return;}
            catch(Exception){retryOffset=0;logger.LogWarning("Reviewed plugin retry unavailable; existing evidence retained.");}
            var delay=Math.Clamp(config.GetValue<int?>("OpenList:Plugins:Consumers:EventCapture:PollSeconds")??60,5,300);
            try{await Task.Delay(TimeSpan.FromSeconds(delay),stoppingToken);}
            catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){return;}
        }
    }
}
