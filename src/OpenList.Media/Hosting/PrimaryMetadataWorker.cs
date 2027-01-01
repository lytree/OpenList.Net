using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Services;

namespace OpenList.Media.Hosting;

// Separate opt-in from the interactive gate: background outbound provider calls and sync
// only when an isolated, explicitly configured host supplies both switches.
internal sealed class PrimaryMetadataWorker(IServiceScopeFactory scopes, PrimaryMetadataRuntime runtime,
    TimeProvider clock, ILogger<PrimaryMetadataWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RefreshCooldown = TimeSpan.FromHours(12);
    private long candidateCursor;
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!runtime.IsolatedEnabled || !runtime.AutoRunEnabled) return;
        using var timer = new PeriodicTimer(Interval,clock);
        while(await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await TickAsync(stoppingToken); }
            catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){return;}
            catch(Exception ex){logger.LogWarning("Primary metadata isolated tick failed: {Type}",ex.GetType().Name);}
        }
    }

    internal async Task TickAsync(CancellationToken ct)
    {
        if(!runtime.IsolatedEnabled || !runtime.AutoRunEnabled)return;
        long[] items;
        Guid[] sync;
        using(var scope=scopes.CreateScope())
        {
            var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
            var now=clock.GetUtcNow();
            // Cap and rotate by persistent operation history; SQLite DateTimeOffset sorting is avoided.
            // Exclude standalone identities before consuming the rotating page or
            // its ten refresh slots. Preserve the previous directory-origin
            // candidate population, including hidden/history-only directory rows;
            // RefreshOneAsync must still enforce the existing ordinary authority.
            var candidates=await (from owner in db.Set<MediaWorkOwnership>().AsNoTracking()
                join item in DirectoryWork.Query(db.MediaItems.IgnoreQueryFilters().AsNoTracking()) on owner.ItemId equals item.Id
                join policy in db.Set<PrimaryMetadataPolicy>().AsNoTracking() on owner.PrimaryLibraryId equals (long?)policy.LibraryId
                where !owner.Archived && policy.Mode!="manual" && owner.ItemId>candidateCursor
                select new {owner.ItemId,policy.Mode}).OrderBy(x=>x.ItemId).Take(200).ToArrayAsync(ct);
            var chosen=new List<long>();
            foreach(var candidate in candidates)
            {
                candidateCursor=candidate.ItemId;
                if(candidate.Mode=="confirm_first" && !await db.Set<WorkMetadataRevision>().AnyAsync(x=>x.ItemId==candidate.ItemId,ct))continue;
                var recent=await db.Set<WorkMetadataOperation>().AsNoTracking().Where(x=>x.ItemId==candidate.ItemId)
                    .Select(x=>x.CreatedAt).ToArrayAsync(ct);
                if(recent.Length==0 || now-recent.Max()>=RefreshCooldown)chosen.Add(candidate.ItemId);
                if(chosen.Count>=10)break;
            }
            if(candidates.Length==0 || (candidates.Length<200 && candidateCursor==candidates.Last().ItemId))candidateCursor=0;
            items=chosen.ToArray();
            var waiting=await db.Set<WorkMetadataSyncReceipt>().AsNoTracking().Where(x=>x.State=="pending" || x.State=="offline" ||
                x.State=="rate_limited" || x.State=="unknown").Where(x=>x.Revision<16 && x.Attempts<8).OrderBy(x=>x.Revision).ThenBy(x=>x.MetadataRevision).ThenBy(x=>x.Id).Take(200).ToArrayAsync(ct);
            sync=waiting.Where(x=>x.Attempts<8 && now-x.UpdatedAt>=TimeSpan.FromMinutes(Math.Max(1,Math.Pow(2,Math.Min(x.Revision-1,6))))).Take(20).Select(x=>x.Id).ToArray();
        }
        foreach(var id in items)
        {
            ct.ThrowIfCancellationRequested();
            try {await RefreshOneAsync(id,ct);}
            catch(Exception ex) when(ex is not OperationCanceledException){logger.LogWarning("Primary isolated refresh failed: {Type}",ex.GetType().Name);}
        }
        foreach(var id in sync)
        {
            ct.ThrowIfCancellationRequested();
            using var scope=scopes.CreateScope();
            try{await scope.ServiceProvider.GetRequiredService<PrimaryMetadataSyncService>().ResolveAsync(id,new("retry"),ct);}
            catch(Exception ex) when(ex is not OperationCanceledException){logger.LogWarning("Primary isolated sync failed: {Type}",ex.GetType().Name);}
        }
    }

    private async Task RefreshOneAsync(long id,CancellationToken ct)
    {
        using var scope=scopes.CreateScope();
        var db=scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        var primary=scope.ServiceProvider.GetRequiredService<PrimaryMetadataService>();
        var ctx=await primary.CaptureAsync(id,ct);if(ctx==null||ctx.Policy.Mode=="manual")return;
        var stamp=ctx.Stamp;
        WorkMetadataOperation claim;
        using(var lease=MediaLibraryLease.TryAcquire(db,stamp.LibraryId))
        {
            if(lease==null)return;
            await using var tx=await db.Database.BeginTransactionAsync(ct);
            if(await db.Set<MediaWorkOwnership>().Where(x=>x.ItemId==id&&x.PrimaryLibraryId==stamp.LibraryId&&
                x.Revision==stamp.OwnershipRevision&&!x.Archived).ExecuteUpdateAsync(x=>x.SetProperty(y=>y.Revision,y=>y.Revision),ct)!=1)return;
            var recent=await db.Set<WorkMetadataOperation>().AsNoTracking().Where(x=>x.ItemId==id).Select(x=>x.CreatedAt).ToArrayAsync(ct);
            if(recent.Length>0&&clock.GetUtcNow()-recent.Max()<RefreshCooldown)return;
            if((await primary.CaptureAsync(id,ct))?.Stamp!=stamp)return;
            claim=new(){Id=Guid.NewGuid(),ActorId=0,ItemId=id,LibraryId=stamp.LibraryId,OwnershipRevision=stamp.OwnershipRevision,
                PolicyRevision=stamp.PolicyRevision,ItemRevision=stamp.ItemRevision,State="refresh_claimed",CreatedAt=clock.GetUtcNow()};
            db.Add(claim);await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);
        }
        db.ChangeTracker.Clear();
        var state="refresh_completed";string? error=null;
        try {
            var result=await primary.RefreshAsync(id,0,"system-isolated-primary-worker",ct);
            if(result is PrimaryPreviewResult)state="refresh_review_required";
        }
        catch(Exception ex) when(ex is not OperationCanceledException){state="refresh_failed";error=ex.GetType().Name;}
        // Durable claim is never replayed as an authorized write. Pending preview actor 0 remains inaccessible
        // to a real administrator; administrator may request a new preview under their own session.
        db.ChangeTracker.Clear();
        var record=await db.Set<WorkMetadataOperation>().SingleAsync(x=>x.Id==claim.Id,ct);
        if(record.State=="refresh_claimed"){record.State=state;record.Error=error;record.Revision++;await db.SaveChangesAsync(ct);}
    }
}
