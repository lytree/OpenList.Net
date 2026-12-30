using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Media.Services;
using OpenList.Vfs;

namespace OpenList.Media.Endpoints;

internal static partial class MediaBridgeEndpoints
{
    internal static void MapGovernanceRoutes(RouteGroupBuilder g)
    {
        g.MapPost("/items/{id:long}/suggested-tag", ApplySuggestionAsync);
        g.MapGet("/libraries/{id:long}/issues", IssuesAsync);
    }

    internal record Suggestion(string Name, long? UndoEvidenceId, bool ConfirmedLabel = false);

    private static async Task<Resp<object>> ApplySuggestionAsync(long id, Suggestion input, ClaimsPrincipal principal,
        OpenListDbContext db, IMediaTagService tags, CancellationToken ct)
    {
        var user = principal.ToUser();
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var item = await db.MediaItems.AsNoTracking().SingleOrDefaultAsync(i => i.Id == id, ct);
        if (item == null) return Resp<object>.Fail("item not found", 404);
        var names = (await tags.ListItemTagsAsync(id, user, ct)).Data ?? [];
        var updated = names.Select(t => t.Name).ToList();
        if (input.UndoEvidenceId is long evidenceId)
        {
            var tag = names.SingleOrDefault(t => t.Name == input.Name);
            var evidence = await db.Set<MediaMaintenanceEvidence>().Where(x => x.ItemId == id &&
                (x.Kind == "manual_tags" || x.Kind == "genre_suggestion" || x.Kind == "undo_suggestion"))
                .OrderByDescending(x => x.Id).FirstOrDefaultAsync(ct);
            if (tag == null || evidence?.Id != evidenceId || evidence.Kind != "genre_suggestion" ||
                evidence.FieldKey != tag.Id.ToString()) return Resp<object>.Fail("tags changed", 409);
            updated.Remove(input.Name);
        }
        else
        {
            var genres = item.Genres;
            if ((!(input.ConfirmedLabel && user.IsAdmin()) && !genres.Contains(input.Name)) || updated.Contains(input.Name, StringComparer.OrdinalIgnoreCase))
                return Resp<object>.Fail("suggestion changed", 409);
            updated.Add(input.Name);
        }
        var result = await tags.SetItemTagsAsync(id, updated, user, ct);
        if (result.Code != 200) return Resp<object>.Fail(result.Message, result.Code);
        var source = new MediaMaintenanceEvidence { ItemId = id,
            Kind = input.UndoEvidenceId == null ? "genre_suggestion" : "undo_suggestion",
            FieldKey = result.Data?.FirstOrDefault(t => t.Name == input.Name)?.Id.ToString() };
        db.Add(source);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Resp<object>.Ok(new { tags = result.Data, evidenceId = source.Id });
    }

    private static async Task<Resp<object>> IssuesAsync(long id, OpenListDbContext db, CancellationToken ct, int? page)
    {
        if (page is < 1 or > 1000000) return Resp<object>.Fail("invalid page", 400);
        var offset = ((page ?? 1) - 1) * 100;
        var issues = new List<object>();
        var episodes = await db.Set<EpisodeDownload>().AsNoTracking().Where(j => j.LibraryId == id &&
            (j.Stage == "review_task" || j.Stage == "root_conflict" || j.Stage.EndsWith("_failed"))).OrderByDescending(j => j.Id).Skip(offset).Take(100).ToListAsync(ct);
        foreach (var j in episodes)
            issues.Add(new { kind = "episode", j.Id, j.ItemId, reason = j.Stage, taskId = j.TransferId ?? j.TaskId,
                path = $"{j.TargetPath} · S{j.Season:D2}E{j.Episode:D2}" });
        var log = await db.MediaScanLogs.AsNoTracking().Where(l => l.LibraryId == id)
            .OrderByDescending(l => l.Id).FirstOrDefaultAsync(ct);
        if (offset == 0 && log?.FailureCode != null)
            issues.Add(new { kind = "scan", id = log.Id, reason = log.FailureCode, path = log.FailurePath });
        var failed = await db.MediaRssCandidates.AsNoTracking().Where(c => c.LibraryId == id &&
            (c.State == "failed" || c.State == "scan_failed" || c.State == "conflict"))
            .OrderByDescending(c => c.Id).Skip(offset).Take(100).ToListAsync(ct);
        foreach (var c in failed) issues.Add(new { kind = "rss", id = c.Id, reason = c.Reason ?? c.State, path = c.Title });
        var jobs = await db.Set<MediaOperation>().AsNoTracking().Where(o => o.LibraryId == id &&
            o.Kind != "scan" && (o.State == "failed" || o.State == "interrupted")).OrderByDescending(o => o.Id).Skip(offset).Take(100).ToListAsync(ct);
        foreach (var job in jobs) issues.Add(new { kind = "operation", id = job.Id, reason = job.Kind, path = job.Source });
        var items = await db.MediaItems.AsNoTracking().Where(i => i.LibraryId == id &&
            (i.Status == MediaItemStatus.Unmatched || i.Status == MediaItemStatus.Pending))
            .OrderBy(i => i.Id).Skip(offset).Take(100).ToListAsync(ct);
        foreach (var item in items)
            issues.Add(new { kind = "scrape", id = item.Id, reason = item.ScrapeIssue ?? (item.Status == MediaItemStatus.Unmatched ? "unmatched" : "pending"),
                path = item.DirectoryPath });
        return Resp<object>.Ok(issues);
    }
}
