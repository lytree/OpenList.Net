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
    internal static void MapEpisodeRoutes(RouteGroupBuilder g)
    {
        g.MapGet("/items/{id:long}/gaps", (long id, int? season, int? page, int? perPage, OpenListDbContext db, CancellationToken ct) =>
            GapsAsync(id, db, ct, season, page ?? 1, perPage ?? 200));
        g.MapGet("/episode-downloads/{id:long}", (long id, ClaimsPrincipal principal, EpisodeDownloadService jobs,
            CancellationToken ct) => jobs.GetAsync(id, principal.ToUser(), ct));
        g.MapGet("/items/{id:long}/episode-resources", (long id, int season, int episode, string q,
            ClaimsPrincipal principal, EpisodeDownloadService jobs, CancellationToken ct) =>
            jobs.SearchAsync(id, season, episode, q, principal.ToUser(), ct));
        g.MapPost("/items/{id:long}/episode-downloads", (long id, EpisodeDownloadService.Submit input,
            ClaimsPrincipal principal, EpisodeDownloadService jobs, CancellationToken ct) =>
            jobs.SubmitAsync(id, input, principal.ToUser(), ct));
        g.MapGet("/items/{id:long}/episode-downloads", (long id, ClaimsPrincipal principal, EpisodeDownloadService jobs,
            CancellationToken ct) => jobs.ListAsync(id, principal.ToUser(), ct));
        g.MapPost("/episode-downloads/{id:long}/retry", (long id, EpisodeDownloadService.Retry input,
            ClaimsPrincipal principal, EpisodeDownloadService jobs, CancellationToken ct) =>
            jobs.RetryAsync(id, input, principal.ToUser(), ct));
        g.MapPost("/items/{id:long}/gaps", FillAsync);
    }

    internal record Gap(int Season, int Episode, string State, long? CandidateId, string? Title, long? JobId = null, string? TaskId = null, string? Reason = null);
    internal static readonly SemaphoreSlim FillGate = new(1);
    private static async Task<Resp<object>> FillAsync(long id, Gap input, OpenListDbContext db,
        ClaimsPrincipal principal, IMediaRssService rss, IOperationMaintenanceGate maintenance, CancellationToken ct)
    {
        using var lease = maintenance.TryEnterBackgroundOperation();
        if (lease == null) return Resp<object>.Fail("maintenance", 409);
        await FillGate.WaitAsync(ct);
        try
        {
            var preview = await GapsAsync(id, db, ct, input.Season, onlyEpisode: input.Episode);
            if (input.CandidateId is not long candidate || input.State is not ("download" or "retry") ||
                preview.Data is not List<Gap> gaps || !gaps.Contains(input))
                return Resp<object>.Fail("candidate changed", 409);
            var result = input.State == "retry"
                ? await rss.RetryCandidateAsync(candidate, principal.ToUser(), ct)
                : await rss.DownloadCandidateAsync(candidate, principal.ToUser(), ct);
            return result.Code == 200 ? Resp<object>.Ok(new { candidate }) : Resp<object>.Fail(result.Message, result.Code);
        }
        finally { FillGate.Release(); }
    }

    internal static async Task<Resp<object>> GapsAsync(long id, OpenListDbContext db, CancellationToken ct,
        int? requestedSeason = null, int page = 1, int perPage = 200, int? onlyEpisode = null)
    {
        if (page < 1 || perPage is < 1 or > 200 || requestedSeason < 0 || onlyEpisode is < 1 or > 10000)
            return Resp<object>.Fail("invalid episode range", 400);
        long skip = (page - 1L) * perPage;
        var item = await db.MediaItems.AsNoTracking().SingleOrDefaultAsync(i => i.Id == id, ct);
        if (item == null) return Resp<object>.Fail("item not found", 404);
        var files = await db.MediaFiles.AsNoTracking().Where(f => f.ItemId == id).ToListAsync(ct);
        foreach (var file in files)
        {
            if (item.TypeBeforeGrouping.HasValue) SeriesFolders.Identify(file, item.DirectoryPath);
            else
            {
                var parsed = MediaRssMatcher.Parse(Path.GetFileName(file.Path), null);
                file.Season = parsed?.Season;
                file.Episode = parsed?.Episode;
            }
        }
        var known = files.Where(f => f is { Season: not null, Episode: > 0 }).ToList();
        var key = MediaRssMatcher.Parse(item.Title, null)?.TitleKey;
        var candidates = await db.MediaRssCandidates.AsNoTracking()
            .Where(c => c.TitleKey == key && key != null && c.Season != null && c.Episode != null &&
                (c.LibraryId == item.LibraryId || c.LibraryId == null &&
                    db.MediaRssSubscriptions.Any(s => s.Id == c.SubscriptionId && s.LibraryId == item.LibraryId)))
            .OrderByDescending(c => c.Id).ToListAsync(ct);
        var jobs = await db.Set<EpisodeDownload>().AsNoTracking().Where(j => j.ItemId == id && j.Stage != "completed")
            .ToDictionaryAsync(j => (j.Season, j.Episode), ct);
        var gaps = new List<Gap>();
        foreach (var season in known.GroupBy(x => x.Season!.Value).Where(s => requestedSeason == null || s.Key == requestedSeason).OrderBy(s => s.Key))
        {
            var episodes = season.ToLookup(x => x.Episode!.Value);
            var last = Math.Min(10000, season.Max(x => x.Episode!.Value));
            for (int ep = onlyEpisode ?? 1; ep <= (onlyEpisode.HasValue ? Math.Min(last, onlyEpisode.Value) : last) && gaps.Count < perPage; ep++)
            {
                if (episodes[ep].Any(x => x.Availability != MediaAvailability.Missing)) continue;
                if (skip > 0) { skip--; continue; }
                if (jobs.TryGetValue((season.Key, ep), out var job))
                {
                    gaps.Add(new(season.Key, ep, "in_flight", null, null, job.Id, job.TransferId ?? job.TaskId, job.Stage));
                    continue;
                }
                var matches = candidates.Where(c => c.Season == season.Key && c.Episode == ep).ToArray();
                var active = matches.FirstOrDefault(c => MediaRssCandidateStates.InFlightStates.Contains(c.State));
                var choice = matches.FirstOrDefault(c => c.State is "pending" or "awaiting_confirmation" or "failed" or "scan_failed");
                var state = episodes.Contains(ep) ? "missing" : active != null ? "in_flight" :
                    choice == null ? "no_source" : choice.State is "failed" or "scan_failed" ? "retry" : "download";
                gaps.Add(new(season.Key, ep, state, (active ?? choice)?.Id, (active ?? choice)?.Title));
            }
        }
        return Resp<object>.Ok(gaps);
    }

}
