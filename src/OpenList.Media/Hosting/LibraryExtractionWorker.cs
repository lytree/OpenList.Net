using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenList.Core.Interfaces;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Hosting;

internal sealed class LibraryExtractionWorker(IServiceScopeFactory scopes, ILogger<LibraryExtractionWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await StepAsync(stoppingToken)) continue;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception e) { log.LogWarning(e, "Media extraction interrupted"); }
            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
        }
    }

    private async Task<bool> StepAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var gate = services.GetService<IOperationMaintenanceGate>();
        using var lease = gate?.TryEnterBackgroundOperation();
        if (gate is not null && lease is null) return false;
        var db = services.GetRequiredService<OpenListDbContext>();
        var run = await db.Set<LibraryExtractionRun>().Where(r => r.State == "running").OrderBy(r => r.Id).FirstOrDefaultAsync(ct);
        if (run is null) return false;
        var profile = await db.Set<LibraryProfile>().FirstOrDefaultAsync(p => p.LibraryId == run.LibraryId, ct);
        run.Version++;
        if (profile is null || profile.Revision != run.Revision)
        {
            run.State = "stale";
            await db.SaveChangesAsync(ct);
            return true;
        }
        var next = await db.MediaItems.Where(i => i.LibraryId == run.LibraryId && i.Id > run.Cursor && i.Id <= run.LastId)
            .OrderBy(i => i.Id).FirstOrDefaultAsync(ct);
        if (next is null)
        {
            run.State = "completed";
            await db.SaveChangesAsync(ct);
            return true;
        }
        var file = await db.MediaFiles.Where(f => f.ItemId == next.Id).OrderBy(f => f.Path).FirstOrDefaultAsync(ct);
        if (file is not null)
        {
            var fs = services.GetRequiredService<IFileSystemService>();
            var result = await LibraryExtraction.ExtractAsync(db, fs, next, file, LibraryExtraction.Fields(profile),
                profile.Revision, true, profile.Offline, ct, services.GetService<OpenList.Infrastructure.Transcode.VideoTranscodeService>(), run.Incremental);
            foreach (var error in result.Where(v => v.Error is not null))
            {
                db.Add(new ExtractionIssue { RunId = run.Id, ItemId = next.Id, Key = error.Key,
                    Source = error.Source ?? "", Original = error.Before, Candidate = error.After, Message = error.Error! });
                if (error.Error is "no-match" or "review") continue;
                run.Errors++;
                run.Error = $"{next.Id} / {error.Key} / {error.Error}";
            }
            foreach (var entry in db.ChangeTracker.Entries<LibraryFieldValue>().Where(e => e.State is EntityState.Modified or EntityState.Added).ToList())
            {
                db.Add(new LibraryFieldChange
                {
                    RunId = run.Id, ItemId = next.Id, Key = entry.Entity.Key,
                    Before = entry.State == EntityState.Added ? null : JsonSerializer.Serialize((LibraryFieldValue)entry.OriginalValues.ToObject()),
                    After = JsonSerializer.Serialize(entry.Entity)
                });
            }
        }
        run.Cursor = next.Id;
        run.Processed++;
        await db.SaveChangesAsync(ct);
        return true;
    }
}
