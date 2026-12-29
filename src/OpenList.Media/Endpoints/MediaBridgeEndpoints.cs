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

internal static class MediaBridgeEndpoints
{
    internal record Selection(string[] Paths, long? FileId = null, bool FilesOnly = false);
    internal record Confirmation(string PreviewId, string RequestId, string[] Paths);
    private record Candidate(string Path, long Size, long Stamp, string? Reason);
    private record Plan(long Owner, long LibraryId, string Root, long? FileId, long? Revision,
        string? Original, Candidate[] Rows, MountScopeSnapshot Scope);
    private static readonly MemoryCache Plans = new(new MemoryCacheOptions { SizeLimit = 128 });

    internal record DisplayChange(long LibraryId, long ItemId, string Path, long Revision, bool Hidden, string RequestId);

    private static async Task<Resp<object>> SetDisplayAsync(long fileId, DisplayChange input,
        ClaimsPrincipal principal, OpenListDbContext db, IOperationMaintenanceGate gate, CancellationToken ct)
    {
        if (!principal.IsAdmin()) return Resp<object>.Fail("permission denied", 403);
        if (input.RequestId is not { Length: > 0 and <= 100 } || string.IsNullOrEmpty(input.Path))
            return Resp<object>.Fail("invalid request", 400);
        using var maintenance = gate.TryEnterBackgroundOperation();
        if (maintenance == null) return Resp<object>.Fail("maintenance", 409);
        using var lease = MediaLibraryLease.TryAcquire(db, input.LibraryId);
        if (lease == null) return Resp<object>.Fail("library busy", 409);

        var owner = principal.ToUser().Id;
        var encoded = JsonSerializer.Serialize(new { fileId, input });
        var saved = await db.Set<MediaDecision>().AsNoTracking()
            .SingleOrDefaultAsync(d => d.UserId == owner && d.RequestId == input.RequestId, ct);
        if (saved != null) return saved.Input == encoded
            ? Resp<object>.Ok(JsonSerializer.Deserialize<JsonElement>(saved.Result))
            : Resp<object>.Fail("request conflict", 409);

        var file = await db.MediaFiles.SingleOrDefaultAsync(f => f.Id == fileId && f.ItemId == input.ItemId &&
            f.Path == input.Path && db.MediaItems.Any(i => i.Id == f.ItemId && i.LibraryId == input.LibraryId), ct);
        if (file == null || file.Revision != input.Revision) return Resp<object>.Fail("selection changed", 409);
        var row = await db.MediaSuppressions.SingleOrDefaultAsync(s => s.FileId == fileId, ct);
        if (row != null && (row.ItemId != file.ItemId || row.LibraryId != input.LibraryId))
            return Resp<object>.Fail("association changed", 409);
        if (input.Hidden && row == null)
            db.MediaSuppressions.Add(new() { FileId = fileId, ItemId = file.ItemId, LibraryId = input.LibraryId });
        if (!input.Hidden && row != null) db.MediaSuppressions.Remove(row);
        if (input.Hidden != (row != null)) file.Revision++;
        var result = new { fileId, input.Hidden };
        db.Add(new MediaDecision { UserId = owner, RequestId = input.RequestId, Input = encoded,
            Result = JsonSerializer.Serialize(result) });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return Resp<object>.Fail("selection changed", 409); }
        return Resp<object>.Ok(result);
    }

    internal static void MapMediaBridge(this RouteGroupBuilder g)
    {
        g.MapPost("/files/{fileId:long}/display", SetDisplayAsync);
        g.MapPost("/files/links", async (Selection input, OpenListDbContext db, CancellationToken ct) =>
        {
            if (input.Paths is not { Length: > 0 and <= 500 }) return Resp<object>.Fail("invalid selection", 400);
            var links = await (from f in db.MediaFiles.AsNoTracking()
                join i in db.MediaItems on f.ItemId equals i.Id
                where input.Paths.Contains(f.Path)
                select new { f.Path, f.ItemId, fileId = f.Id, i.Title, i.LibraryId, f.Revision,
                    hidden = db.MediaSuppressions.Any(s => s.FileId == f.Id && s.ItemId == i.Id && s.LibraryId == i.LibraryId),
                    missing = f.Availability == MediaAvailability.Missing })
                .ToListAsync(ct);
            return Resp<object>.Ok(links);
        });
        g.MapGet("/files/{fileId:long}/relink/candidates", RelinkCandidatesAsync);
        g.MapPost("/libraries/{id:long}/selection/preview", PreviewAsync);
        g.MapPost("/libraries/{id:long}/selection/confirm", ConfirmAsync);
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
        g.MapPost("/items/{id:long}/suggested-tag", ApplySuggestionAsync);
        g.MapGet("/libraries/{id:long}/issues", IssuesAsync);
    }

    private static Task<List<ConfiguredMount>> Mounts(OpenListDbContext db, CancellationToken ct) =>
        db.Storages.AsNoTracking().Where(s => !s.Disabled).Select(s => new ConfiguredMount(s.Id, s.MountPath)).ToListAsync(ct);

    // 目录和显式文件允许重叠。只沿本次选择向下枚举，不穿过嵌套库边界。
    private static async Task<(string[] Paths, Candidate[] Skipped)> ExpandAsync(MediaLibrary lib, string[] input,
        OpenListDbContext db, MountService mount, CancellationToken ct)
    {
        var other = await db.MediaLibraries.AsNoTracking().Where(l => l.Id != lib.Id).Select(l => l.Path).ToListAsync(ct);
        var root = lib.Path.TrimEnd('/');
        var nested = other.Where(s => s.StartsWith(root + "/", StringComparison.Ordinal)).ToArray();
        var pending = new Queue<string>(input.Select(p => p == "/" ? p : p.TrimEnd('/')));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var videos = new List<string>();
        var skipped = new List<Candidate>();
        while (pending.TryDequeue(out var path))
        {
            ct.ThrowIfCancellationRequested();
            if (!seen.Add(path)) continue;
            if (seen.Count > 20000 || videos.Count + skipped.Count >= 2000)
                throw new InvalidDataException("selection_too_large");
            if ((path != root && !path.StartsWith(root + "/", StringComparison.Ordinal)) ||
                path.Contains('\\') || path.Contains("//") || path.Split('/').Any(part => part is "." or "..") ||
                nested.Any(p => path == p || path.StartsWith(p.TrimEnd('/') + "/", StringComparison.Ordinal)))
            {
                skipped.Add(new(path, 0, 0, "outside_or_filtered"));
                continue;
            }
            try
            {
                var p = new UPath(path);
                if (mount.Root.DirectoryExists(p))
                {
                    foreach (var child in mount.Root.EnumeratePaths(p))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (pending.Count + seen.Count >= 20000) throw new InvalidDataException("selection_too_large");
                        pending.Enqueue(child.ToString());
                    }
                }
                else if (MediaNaming.IsVideoFile(path)) videos.Add(path);
                else if (input.Contains(path)) skipped.Add(new(path, 0, 0, "outside_or_filtered"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                skipped.Add(new(path, 0, 0, "unreadable"));
            }
        }
        return (videos.ToArray(), skipped.ToArray());
    }

    private static async Task<Resp<object>> RelinkCandidatesAsync(long fileId, OpenListDbContext db, MountService mount, CancellationToken ct)
    {
        var source = await (from f in db.MediaFiles.AsNoTracking()
                            join item in db.MediaItems on f.ItemId equals item.Id
                            join library in db.MediaLibraries on item.LibraryId equals library.Id
                            where f.Id == fileId && f.Availability == MediaAvailability.Missing
                            select new { f.Path, f.Size, library }).SingleOrDefaultAsync(ct);
        if (source == null) return Resp<object>.Fail("missing record changed", 409);
        var scope = mount.CaptureScope(source.library.Path, await Mounts(db, ct));
        if (scope.State != MountScopeStates.Ok) return Resp<object>.Fail("source unavailable", 409);
        try
        {
            var scan = await ExpandAsync(source.library, [source.library.Path], db, mount, ct);
            var old = await db.MediaFiles.AsNoTracking().SingleAsync(f => f.Id == fileId, ct);
            var checkedFiles = await InspectAsync(source.library, scan.Paths, old, db, mount, ct);
            var choices = checkedFiles.Where(c => c.Reason == null)
                .OrderByDescending(c => c.Path == source.Path)
                .ThenByDescending(c => Path.GetFileName(c.Path) == Path.GetFileName(source.Path))
                .ThenBy(c => c.Path, StringComparer.Ordinal).Take(30);
            return Resp<object>.Ok(new { original = source.Path, size = source.Size, choices, incomplete = scan.Skipped.Length > 0 });
        }
        catch (InvalidDataException) { return Resp<object>.Fail("selection_too_large", 400); }
    }

    private static async Task<Candidate[]> InspectAsync(MediaLibrary lib, string[] paths, MediaFile? old,
        OpenListDbContext db, MountService mount, CancellationToken ct)
    {
        var roots = await db.MediaLibraries.AsNoTracking().Select(l => new { l.Id, l.Path }).ToListAsync(ct);
        var filter = MediaLibraryFilter.Create(lib.IncludeRegexes, lib.ExcludeRegexes, lib.Path);
        var occupied = new HashSet<string>(StringComparer.Ordinal);
        foreach (var batch in paths.Chunk(400))
            occupied.UnionWith(await db.MediaFiles.AsNoTracking().Where(f => batch.Contains(f.Path)).Select(f => f.Path).ToListAsync(ct));
        var rows = new List<Candidate>();
        foreach (var path in paths.Distinct(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var root = roots.Where(r => path.StartsWith(r.Path.TrimEnd('/') + "/", StringComparison.Ordinal))
                .OrderByDescending(r => r.Path.Length).FirstOrDefault();
            if (root?.Id != lib.Id || path.Contains('\\') || !path.StartsWith('/') || path.Contains("//") ||
                path.Split('/').Any(p => p is "." or "..") || !MediaNaming.IsVideoFile(path) || !filter.IsIncluded(path))
            { rows.Add(new(path, 0, 0, "outside_or_filtered")); continue; }
            if (occupied.Contains(path) && path != old?.Path)
            { rows.Add(new(path, 0, 0, "occupied")); continue; }
            try
            {
                var p = new UPath(path);
                if (!mount.Root.FileExists(p)) { rows.Add(new(path, 0, 0, "not_found")); continue; }
                var size = mount.Root.GetFileLength(p);
                if (size <= 0) { rows.Add(new(path, size, 0, "empty_file")); continue; }
                rows.Add(new(path, size, mount.Root.GetLastWriteTime(p).Ticks, old != null && old.Size != size ? "size_changed" : null));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            { rows.Add(new(path, 0, 0, "unreadable")); }
        }
        return rows.ToArray();
    }

    private static async Task<Resp<object>> PreviewAsync(long id, Selection input, OpenListDbContext db,
        MountService mount, ClaimsPrincipal principal, CancellationToken ct)
    {
        if (input.Paths is not { Length: > 0 and <= 100 } || input.Paths.Any(string.IsNullOrWhiteSpace) ||
            input.FileId != null && input.Paths.Length != 1) return Resp<object>.Fail("invalid selection", 400);
        var lib = await db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(l => l.Id == id, ct);
        if (lib == null) return Resp<object>.Fail("library not found", 404);
        MediaFile? old = null;
        if (input.FileId != null)
        {
            old = await db.MediaFiles.AsNoTracking().SingleOrDefaultAsync(f => f.Id == input.FileId &&
                f.Availability == MediaAvailability.Missing && db.MediaItems.Any(i => i.Id == f.ItemId && i.LibraryId == id), ct);
            if (old == null) return Resp<object>.Fail("missing record changed", 409);
        }
        var scope = mount.CaptureScope(lib.Path, await Mounts(db, ct));
        if (scope.State != MountScopeStates.Ok) return Resp<object>.Fail("source unavailable", 409);
        Candidate[] rows;
        if (old == null && !input.FilesOnly)
        {
            try
            {
                var expansion = await ExpandAsync(lib, input.Paths, db, mount, ct);
                var inspected = await InspectAsync(lib, expansion.Paths, null, db, mount, ct);
                rows = [.. inspected, .. expansion.Skipped];
            }
            catch (InvalidDataException) { return Resp<object>.Fail("selection_too_large", 400); }
        }
        else rows = await InspectAsync(lib, input.Paths, old, db, mount, ct);
        var previewId = Guid.NewGuid().ToString("N");
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
        Plans.Set(previewId, new Plan(principal.ToUser().Id, id, lib.Path, old?.Id, old?.Revision, old?.Path, rows, scope),
            new MemoryCacheEntryOptions { Size = 1, AbsoluteExpiration = expiresAt });
        return Resp<object>.Ok(new { previewId, expiresAt, original = old?.Path, rows });
    }

    private static async Task<Resp<object>> ConfirmAsync(long id, Confirmation input, OpenListDbContext db,
        IFileSystemService fs, MountService mount, ClaimsPrincipal principal, IOperationMaintenanceGate gate, CancellationToken ct)
    {
        var owner = principal.ToUser().Id;
        using var maintenance = gate.TryEnterBackgroundOperation();
        if (maintenance == null) return Resp<object>.Fail("maintenance", 409);
        using var lease = MediaLibraryLease.TryAcquire(db, id);
        if (lease == null) return Resp<object>.Fail("library busy", 409);
        if (input.Paths is not { Length: > 0 and <= 2000 } || input.RequestId is not { Length: > 0 and <= 100 } ||
            string.IsNullOrEmpty(input.PreviewId)) return Resp<object>.Fail("invalid request", 400);
        var encoded = JsonSerializer.Serialize(new { id, input });
        var saved = await db.Set<MediaDecision>().AsNoTracking().SingleOrDefaultAsync(d => d.UserId == owner && d.RequestId == input.RequestId, ct);
        if (saved != null) return saved.Input == encoded ? Resp<object>.Ok(JsonSerializer.Deserialize<JsonElement>(saved.Result)) :
            Resp<object>.Fail("request conflict", 409);
        if (!Plans.TryGetValue<Plan>(input.PreviewId, out var plan) || plan == null || plan.Owner != owner || plan.LibraryId != id ||
            input.Paths.Distinct(StringComparer.Ordinal).Count() != input.Paths.Length || input.Paths.Any(p => !plan.Rows.Any(r => r.Path == p && r.Reason == null)))
            return Resp<object>.Fail("selection changed", 409);
        var lib = await db.MediaLibraries.AsNoTracking().SingleAsync(l => l.Id == id, ct);
        var old = plan.FileId == null ? null : await db.MediaFiles.SingleOrDefaultAsync(f => f.Id == plan.FileId, ct);
        if (lib.Path != plan.Root || plan.FileId != null && (old == null || old.Path != plan.Original ||
            old.Availability != MediaAvailability.Missing || old.Revision != plan.Revision))
            return Resp<object>.Fail("source changed", 409);
        var current = await InspectAsync(lib, input.Paths, old, db, mount, ct);
        var accepted = current.Where(r => r.Reason == null && plan.Rows.Contains(r)).ToArray();
        if (mount.ValidateScope(plan.Scope, await Mounts(db, ct)).State != MountScopeStates.Ok)
            return Resp<object>.Fail("mount changed", 409);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        if (old != null && accepted.Length == 1)
        {
            var item = await db.MediaItems.SingleAsync(i => i.Id == old.ItemId && i.LibraryId == id, ct);
            var series = new SeriesFolders(lib.Path, lib.SeriesFoldersJson);
            var dir = series.Resolve(accepted[0].Path);
            if (dir != item.DirectoryPath)
            {
                if (await db.MediaFiles.AnyAsync(f => f.ItemId == item.Id && f.Id != old.Id, ct)
                    || await db.MediaItems.IgnoreQueryFilters().AnyAsync(i => i.LibraryId == id && i.DirectoryPath == dir, ct))
                    return Resp<object>.Fail("directory conflict", 409);
                item.DirectoryPath = dir;
                series.ApplyType(item);
            }
            old.Path = accepted[0].Path;
            old.Availability = MediaAvailability.Available;
            old.MissingSince = null;
            old.Disposition = MediaRetentionDisposition.Available;
            old.RetentionReasons = old.LastVerifiedRunId = null;
            old.Revision++;
            db.Add(new MediaMaintenanceEvidence { ItemId = old.ItemId, Kind = "manual_relink" });
        }
        else if (accepted.Length > 0)
        {
            var session = await MediaScanSession.CreateAsync(db, fs, id, lib.Path, lib.Type, ct);
            await session.FlushAsync(accepted.Select(r => new MediaFileCandidate(r.Path, r.Size,
                new DateTimeOffset(r.Stamp, TimeSpan.Zero))).ToList(), DateTimeOffset.UtcNow, ct);
        }
        var result = new { applied = accepted.Select(r => r.Path).ToArray(), skipped = current.Except(accepted).Select(r => r.Path).ToArray() };
        db.Add(new MediaDecision { UserId = owner, RequestId = input.RequestId, Input = encoded, Result = JsonSerializer.Serialize(result) });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        Plans.Remove(input.PreviewId);
        return Resp<object>.Ok(result);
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

    private static async Task<Resp<object>> IssuesAsync(long id, OpenListDbContext db, CancellationToken ct, int? page)
    {
        if (page is < 1 or > 1000000) return Resp<object>.Fail("invalid page", 400);
        var offset = ((page ?? 1) - 1) * 100;
        var issues = new List<object>();
        var episodes = await db.Set<EpisodeDownload>().AsNoTracking().Where(j => j.LibraryId == id &&
            (j.Stage == "review_task" || j.Stage.EndsWith("_failed"))).OrderByDescending(j => j.Id).Skip(offset).Take(100).ToListAsync(ct);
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
