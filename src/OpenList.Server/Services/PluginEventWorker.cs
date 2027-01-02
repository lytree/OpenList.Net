using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Hosting;

namespace OpenList.Server.Services;

internal sealed class PluginEventWorker(IServiceScopeFactory scopes, PluginHost host, ILogger<PluginEventWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                using var permit = scope.ServiceProvider.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
                if (permit == null) continue;
                var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
                await DispatchAsync(db, ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Plugin delivery deferred ({Kind})", e.GetType().Name);
            }
        }
    }

    internal async Task DispatchAsync(OpenListDbContext db, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var jobs = await db.Set<MediaDispatch>().Where(x => x.State == "pending" && x.Consumer != "scrape" &&
            x.DueUnix <= now.ToUnixTimeSeconds()).OrderBy(x => x.DueUnix).Take(32).ToArrayAsync(ct);
        foreach (var job in jobs)
        {
            job.Attempts++;
            job.DueUnix = now.AddMinutes(Math.Min(60, 1 << job.Attempts)).ToUnixTimeSeconds();
            job.Revision++;
            await db.SaveChangesAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                var next = await DeliverAsync(job, now, timeout.Token);
                db.AddRange(next);
                job.State = "done";
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                if (job.Attempts >= 5) job.State = "failed";
                logger.LogWarning("Plugin delivery {Id} attempt {Attempt} failed ({Kind})", job.Id, job.Attempts, e.GetType().Name);
            }
            job.Revision++;
            await db.SaveChangesAsync(ct);
        }
    }

    private async Task<List<MediaDispatch>> DeliverAsync(MediaDispatch job, DateTimeOffset now, CancellationToken ct)
    {
        var next = new List<MediaDispatch>();
        if (job.Consumer == "events")
        {
            var message = new PluginEvent(job.Id, job.Kind, now, job.Payload, 1);
            foreach (var id in host.Providers<IEventHandlerPlugin>())
                next.Add(new MediaDispatch { Id = job.Id, Consumer = "handler:" + id, Kind = job.Kind,
                    Payload = JsonSerializer.Serialize(message) });
        }
        else if (job.Consumer.StartsWith("handler:", StringComparison.Ordinal))
        {
            var message = JsonSerializer.Deserialize<PluginEvent>(job.Payload)!;
            var actions = await host.InvokeAsync<IEventHandlerPlugin, IReadOnlyList<PluginAction>>(job.Consumer[8..],
                (p, ctx) => p.Subscriptions.Contains(job.Kind) ? p.HandleAsync(ctx, message) :
                    Task.FromResult<IReadOnlyList<PluginAction>>([]), ct);
            // Only terminal notifications may be requested. Handlers cannot recursively publish or confirm a resource.
            var channels = host.Providers<INotificationPlugin>().ToHashSet(StringComparer.Ordinal);
            foreach (var action in actions.Take(16).DistinctBy(a => a.TargetProvider))
            {
                if (action.Kind != "notify" || !channels.Contains(action.TargetProvider) ||
                    action.Title.Length > 256 || action.Body.Length > 4096) continue;
                var delivery = new NotificationMessage($"{job.Id:N}/{job.Consumer}/{action.TargetProvider}", action.Title, action.Body);
                next.Add(new MediaDispatch { Id = job.Id, Kind = "notify",
                    Consumer = $"channel:{action.TargetProvider}/{job.Consumer}", Payload = JsonSerializer.Serialize(delivery) });
            }
        }
        else if (job.Consumer.StartsWith("channel:", StringComparison.Ordinal))
        {
            var message = JsonSerializer.Deserialize<NotificationMessage>(job.Payload)!;
            var receipt = await host.InvokeAsync<INotificationPlugin, DeliveryReceipt>(job.Consumer[8..].Split('/')[0],
                async (plugin, ctx) => await plugin.ValidateChannelAsync(ctx)
                    ? await plugin.SendAsync(ctx, message) : throw new InvalidOperationException("channel unavailable"), ct);
            if (!receipt.Delivered) throw new InvalidOperationException("delivery deferred");
        }
        return next;
    }
}
