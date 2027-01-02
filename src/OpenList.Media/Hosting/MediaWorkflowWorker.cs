using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenList.Core.Drivers;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Endpoints;
using OpenList.Media.Services;

namespace OpenList.Media.Hosting;

internal sealed class MediaWorkflowWorker(IServiceScopeFactory scopes, ILogger<MediaWorkflowWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var sp = scope.ServiceProvider;
                using var permit = sp.GetRequiredService<IOperationMaintenanceGate>().TryEnterBackgroundOperation();
                if (permit == null) continue;
                var db = sp.GetRequiredService<OpenListDbContext>();
                using var roots = MediaRootOwnershipLease.TryRead(db);
                if (roots == null) continue;
                await ScrapeAsync(db, sp, ct);
                db.ChangeTracker.Clear();
                await SyncAsync(db, sp.GetRequiredService<MountService>(), ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Media workflow deferred ({Kind})", e.GetType().Name);
            }
        }
    }

    private static async Task ScrapeAsync(OpenListDbContext db, IServiceProvider sp, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var jobs = await db.Set<MediaDispatch>().Where(x => x.Consumer == "scrape" && x.State == "pending" &&
            x.DueUnix <= now).OrderBy(x => x.DueUnix).Take(8).ToListAsync(ct);
        foreach (var job in jobs)
        {
            var ids = job.Payload.Split(':').Select(long.Parse).ToArray();
            using var lease = MediaLibraryLease.TryAcquire(db, ids[1]);
            if (lease == null) continue;
            var policy = await db.Set<MediaWorkflowPolicy>().FindAsync([ids[1]], ct);
            var owner = await db.Set<MediaWorkOwnership>().FindAsync([ids[0]], ct);
            if (policy == null || policy.Mode == "manual" || policy.Revision != ids[2] ||
                owner?.PrimaryLibraryId != ids[1] || owner.Archived ||
                !await db.MediaItems.AnyAsync(i => i.Id == ids[0] && i.Status == MediaItemStatus.Pending, ct))
                job.State = "obsolete";
            else
            {
                job.Attempts++;
                job.Revision++;
                job.DueUnix = now + 60 * job.Attempts;
                job.State = job.Attempts < 5 ? "pending" : "failed";
                await db.SaveChangesAsync(ct);
                var result = await sp.GetRequiredService<IMediaMetadataService>().ScrapeItemAsync(
                    ids[0], User.System("workflow"), policy.Provider, ct: ct);
                if (result.Code == 200) job.State = "done";
            }
            job.Revision++;
            await db.SaveChangesAsync(ct);
        }
    }

    private static async Task SyncAsync(OpenListDbContext db, MountService mounts, CancellationToken ct)
    {
        var pending = await (from s in db.Set<MediaSyncRecord>()
            join o in db.Set<MediaWorkOwnership>() on s.ItemId equals o.ItemId
            join policy in db.Set<MediaWorkflowPolicy>() on o.PrimaryLibraryId equals policy.LibraryId
            join file in db.MediaFiles on s.FileId equals file.Id
            join link in db.Set<MediaFileResourceLink>() on s.FileId equals link.FileId
            join r in db.Set<ResourceCatalogEntry>() on link.ResourceId equals r.Id
            where !o.Archived && policy.AutoSync && (s.Status == "pending" || s.Status == "offline") &&
                file.ItemId == s.ItemId && file.SourceRootDraftId == null && link.ItemId == s.ItemId
            orderby s.Revision, s.FileId
            select new { Record = s, Policy = policy, File = file, Resource = r }).Take(16).ToListAsync(ct);
        foreach (var row in pending)
        {
            using var lease = MediaLibraryLease.TryAcquire(db, row.Policy.LibraryId);
            if (lease == null) continue;
            var s = row.Record;
            var path = row.File.Path;
            var asset = await db.Set<MediaWorkAsset>().AsNoTracking().SingleOrDefaultAsync(
                a => a.ItemId == s.ItemId && a.Kind == s.Kind, ct);
            if (asset == null || asset.Content.Length == 0) continue;
            try
            {
                s.Status = "offline";
                if (row.Resource.CurrentPath == path && mounts.UploadIdentity(path) == row.Resource.StorageIdentity &&
                    row.File.Availability == MediaAvailability.Available &&
                    mounts.FindDriverForPath(path) is IFileSystemLocalPath local &&
                    local.TryGetLocalPath(mounts.ToDriverRelativePath(path), out var source) &&
                    new FileInfo(source).Length == row.File.Size && !await MediaRootReservations.OverlapsAsync(db, path, ct, mounts))
                {
                    var ext = asset.Content[0] == 137 ? ".png" : ".jpg";
                    var suffix = s.Kind switch { "nfo" => ".nfo", "poster" => "-poster" + ext, "backdrop" => "-fanart" + ext, _ => null };
                    if (suffix == null) continue;
                    var target = Path.Combine(Path.GetDirectoryName(source)!, Path.GetFileNameWithoutExtension(source) + suffix);
                    var targetId = MediaWorkflow.Hash(row.Resource.StorageIdentity + ":" + target);
                    s.Status = await WriteProtectedAsync(target, asset.Content, s.TargetDigest == targetId ? s.WrittenDigest : null, ct);
                    if (s.Status == "synced") { s.WrittenDigest = asset.Digest; s.TargetDigest = targetId; }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { s.Status = "offline"; }
            s.Revision++;
            await db.SaveChangesAsync(ct);
        }
    }

    internal static async Task<string> WriteProtectedAsync(string target, byte[] bytes, string? previous, CancellationToken ct)
    {
        for (var dir = new DirectoryInfo(Path.GetDirectoryName(target)!); dir != null; dir = dir.Parent)
            if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return "conflict";
        var exists = File.Exists(target);
        if (exists && (previous == null || File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint))) return "conflict";
        await using var stream = new FileStream(target, exists ? FileMode.Open : FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.Asynchronous);
        if (exists)
        {
            if (stream.Length > 16777216 || NativeSourceVersionReader.Capture(stream.SafeFileHandle) == null ||
                Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)) != previous) return "conflict";
            stream.Position = 0;
        }
        await stream.WriteAsync(bytes, CancellationToken.None);
        stream.SetLength(bytes.Length);
        stream.Flush(true);
        return "synced";
    }
}
