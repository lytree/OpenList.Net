using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Endpoints;
using OpenList.Media.Services;
using OpenList.Plugin.Hosting;

namespace OpenList.Media.Hosting;

/// <summary>Reports only an explicitly admitted, still verified resource. It never invokes a provider.</summary>
internal sealed class ResourceAdmissionEventCaptureWorker(IServiceScopeFactory scopes,IConfiguration config,TimeProvider clock,
    ILogger<ResourceAdmissionEventCaptureWorker> logger):BackgroundService
{
    private const string Prefix="OpenList:Plugins:Consumers:ResourceAdmissionCapture:";
    private long Owner()=>config.GetValue<bool>(Prefix+"Enabled")?config.GetValue<long?>(Prefix+"OwnerId")??0:0;
    internal async Task<long> CapturePageAsync(long after,CancellationToken ct)
    {
        var owner=Owner();if(owner<=0||!OperatingSystem.IsWindows())return 0;
        using var scope=scopes.CreateScope();var services=scope.ServiceProvider;
        var policy=services.GetRequiredService<ResourceGraphRuntime>();
        var acl=services.GetRequiredService<MediaGraphConsumerRuntime>();
        if(!policy.IsolatedEnabled||!acl.IsolatedEnabled||services.GetService<PluginHost>()is not {} host)return 0;
        var db=services.GetRequiredService<OpenListDbContext>();var mounts=services.GetRequiredService<MountService>();
        var gate=services.GetRequiredService<IOperationMaintenanceGate>();var revoked=services.GetRequiredService<RevokedTokenRegistry>();
        const int size=20;
        var rows=await (from candidate in db.Set<ResourceIntakeQueueEntry>().AsNoTracking()
            join receipt in db.Set<ResourceGraphReceipt>().AsNoTracking() on candidate.LastRequestId equals receipt.RequestId
            where candidate.Id>Math.Max(0,after)&&candidate.Status=="admitted"&&receipt.ActorId==owner&&
                (candidate.Origin=="manual_selection"||candidate.Origin=="scan_preview")
            orderby candidate.Id select new{candidate.Id,candidate.LibraryId}).Take(size).ToListAsync(ct);
        var runtime=new PluginWorkflowRuntime(host,clock);
        foreach(var row in rows)
        {
            ct.ThrowIfCancellationRequested();if(Owner()!=owner)return 0;
            try{await ResourceGraphManagementEndpoints.CaptureAdmittedResourceEventAsync(row.Id,row.LibraryId,owner,db,mounts,gate,revoked,runtime,
                ()=>policy.IsolatedEnabled&&acl.IsolatedEnabled&&Owner()==owner,ct);}
            catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
            catch(Exception){/* Locked, unavailable, corrupt or unverifiable receipts remain untouched. A failed observation grants nothing. */}
        }
        return rows.Count==size?rows[^1].Id:0;
    }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        long after=0;
        while(!stoppingToken.IsCancellationRequested)
        {
            try{after=await CapturePageAsync(after,stoppingToken);}
            catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){return;}
            catch{after=0;logger.LogWarning("Resource admission event observation unavailable; no provider dispatch performed.");}
            try{await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(config.GetValue<int?>(Prefix+"PollSeconds")??60,5,300)),stoppingToken);}
            catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){return;}
        }
    }
}
