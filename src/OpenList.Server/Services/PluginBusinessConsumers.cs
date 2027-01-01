using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenList.Core.Interfaces;

namespace OpenList.Server.Services;

public static class PluginBusinessConsumers
{
    public static IServiceCollection AddPluginBusinessConsumers(this IServiceCollection services)
    {
        services.TryAddSingleton<PluginDownloadTaskService>();
        services.TryAddSingleton<PluginBusinessDispatchService>();
        services.AddHostedService<PluginBusinessCaptureWorker>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ITaskRecoveryHandler,PluginDownloadRecoveryHandler>());
        return services;
    }
}