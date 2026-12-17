using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Hosting;

internal sealed class MediaOperationRecovery(IServiceScopeFactory scopes, ILogger<MediaOperationRecovery> log) : BackgroundService
{
    internal static readonly string Owner = Guid.NewGuid().ToString("N");

    internal static async Task<long> BeginAsync(OpenListDbContext db, long library, string kind, CancellationToken ct)
    {
        var job = new MediaOperation { Kind = kind, LibraryId = library, Owner = Owner };
        db.Add(job);
        await db.SaveChangesAsync(ct);
        return job.Id;
    }

    internal static async Task FinishAsync(IServiceScopeFactory scopes, long id, string state, string? error)
    {
        await using var scope = scopes.CreateAsyncScope();
        try
        {
            var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var job = await db.Set<MediaOperation>().FindAsync(id);
            if (job?.State != "running") return;
            job.State = state;
            job.Error = error;
            job.Updated = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException) { /* A pause or cancel won the race. */ }
        catch (Exception ex) { scope.ServiceProvider.GetService<ILogger<MediaOperationRecovery>>()?.LogWarning(ex, "Cannot finish media job {Id}", id); }
    }

    internal static async Task<Resp> RestartAsync(MediaOperation job, OpenListDbContext db, IServiceProvider sp, CancellationToken ct)
    {
        var actor = User.System("media-recovery");
        var result = job.Kind == "scan"
            ? await sp.GetRequiredService<IMediaScanService>().StartAsync(job.LibraryId, actor, ct)
            : await sp.GetRequiredService<IMediaMetadataService>().ScrapeLibraryAsync(job.LibraryId, actor, ct);
        job.State = result.Code == 200 ? "restarted" : "failed";
        job.Error = result.Code == 200 ? null : result.Message;
        job.Updated = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return result;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var sp = scope.ServiceProvider;
                var gate = sp.GetService<IOperationMaintenanceGate>();
                using var lease = gate?.TryEnterBackgroundOperation();
                if (gate is not null && lease is null) continue;
                var db = sp.GetRequiredService<OpenListDbContext>();
                var jobs = await db.Set<MediaOperation>().Where(j => j.State == "running" && j.Owner != Owner)
                    .OrderByDescending(j => j.Id).ToListAsync(ct);
                foreach (var job in jobs)
                {
                    if (job.Kind is "scan" or "scrape")
                    {
                        if (await db.Set<MediaOperation>().AnyAsync(j => j.LibraryId == job.LibraryId && j.Kind == job.Kind && j.Id > job.Id, ct))
                            job.State = "superseded";
                        else await RestartAsync(job, db, sp, ct);
                    }
                    else
                    {
                        // Never replay a filesystem move after a crash without a fresh check.
                        job.State = "interrupted";
                    }
                    await db.SaveChangesAsync(ct);
                }
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogWarning(ex, "Media recovery deferred"); }
        }
    }
}
