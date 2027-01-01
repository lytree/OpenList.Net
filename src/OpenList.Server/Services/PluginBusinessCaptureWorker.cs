namespace OpenList.Server.Services;

/// <summary>Opt-in durable completion event observer. No dispatch or proposed actions run here.</summary>
public sealed class PluginBusinessCaptureWorker(PluginBusinessDispatchService service,IConfiguration config,
    ILogger<PluginBusinessCaptureWorker> logger):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var offset=0;
        while(!stoppingToken.IsCancellationRequested)
        {
            try{offset=await service.CapturePageAsync(offset,stoppingToken);}
            catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){return;}
            catch(Exception){offset=0;logger.LogWarning("Plugin business event observation unavailable; existing evidence retained.");}
            var delay=Math.Clamp(config.GetValue<int?>("OpenList:Plugins:Consumers:EventCapture:PollSeconds")??60,5,300);
            try{await Task.Delay(TimeSpan.FromSeconds(delay),stoppingToken);}
            catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){return;}
        }
    }
}
