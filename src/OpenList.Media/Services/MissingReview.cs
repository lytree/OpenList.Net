using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;
using OpenList.Vfs;

namespace OpenList.Media.Services;

internal record MissingTarget(string TargetType, long TargetId, long Revision);
internal record MissingRequest(long LibraryId, string Action, MissingTarget[] Targets,
    string? PreviewId = null, string? RequestId = null);

public sealed partial class MediaCleanupService
{
    private record Row(string TargetType, long TargetId, long Revision, long ItemId, string Path,
        string? LastVerifiedRunId, string Disposition, IReadOnlyList<string> Reasons, string[] AllowedActions, int FileCount)
    {
        public MissingTarget Target => new(TargetType, TargetId, Revision);
    }
    private record Preview(long User, long Library, string Action, Row[] Rows, MountScopeSnapshot Scope,
        string? RootBinding);
    private record Outcome(long TargetId, string Status, string? Reason = null);
    private static readonly MemoryCache Previews = new(new MemoryCacheOptions { SizeLimit = 256 });
    private static readonly SemaphoreSlim Decisions = new(1);

    private async Task<List<Row>> RowsAsync(long library, long[]? selected, CancellationToken ct)
    {
        var q = DirectoryWork.Query(_db.MediaItems.AsNoTracking()).Where(i => i.LibraryId == library &&
            _db.MediaFiles.Any(f => f.ItemId == i.Id && f.Availability == MediaAvailability.Missing));
        if (selected != null) q = q.Where(i => selected.Contains(i.Id));
        var items = await q.OrderBy(i => i.Id).ToListAsync(ct);
        var result = new List<Row>();
        if (items.Count == 0) return result;
        var roots = await MediaActiveRootResolver.CaptureAsync(_db, ct);
        var latest = await _db.MediaScanLogs.AsNoTracking().Where(l => l.LibraryId == library)
            .OrderByDescending(l => l.Id).FirstOrDefaultAsync(ct);
        var binding = await MediaRootOperationBinding.CaptureAsync(_db, _mount, library, false, [], ct);
        var rootVerified = binding?.HasScanProof(latest) == true;
        foreach (var batch in items.Chunk(250))
        {
            var ids = batch.Select(i => i.Id).ToArray();
            var files = (await _db.MediaFiles.AsNoTracking().Where(f => ids.Contains(f.ItemId))
                .OrderBy(f => f.Id).ToListAsync(ct)).ToLookup(f => f.ItemId);
            var perFile = new Dictionary<long, MediaRetentionVerdict>();
            var verdicts = await MediaRetentionPolicy.EvaluateAsync(_db, batch, _ => false, ct: ct, fileVerdicts: perFile);
            foreach (var item in batch)
            {
                var work = DirectoryWork.Require(item);
                var all = files[item.Id].ToArray();
                var whole = all.All(f => f.Availability == MediaAvailability.Missing);
                foreach (var f in all.Where(f => f.Availability == MediaAvailability.Missing))
                {
                    var verdict = whole ? verdicts[item.Id] : perFile[f.Id];
                    var affected = whole ? all : [f];
                    var owned = (!whole || roots.OwnsForMutation(library, work.Path)) &&
                        affected.All(x => roots.OwnsForMutation(library, x.Path));
                    var verified = rootVerified && latest != null &&
                        affected.All(x => x.LastVerifiedRunId == latest.RunId);
                    result.Add(new Row(whole ? "item" : "file", whole ? item.Id : f.Id,
                        whole ? all.Sum(x => x.Revision) : f.Revision, item.Id, whole ? work.Path : f.Path,
                        f.LastVerifiedRunId, !owned ? "review" : verdict.Disposition.ToString().ToLowerInvariant(),
                        !owned ? [.. verdict.Reasons, "root_conflict"]
                            : !rootVerified ? [.. verdict.Reasons, "root_proof_missing"] : verdict.Reasons,
                        !owned || !verified || verdict.Disposition == MediaRetentionDisposition.Protected ? [] : ["keep", "remove"],
                        whole ? all.Length : 1));
                    if (whole) break;
                }
            }
        }
        return result;
    }

    internal async Task<Resp<object>> MissingAsync(long library, string? disposition, int page, int perPage, CancellationToken ct)
    {
        if (library <= 0 || page is < 1 or > 1000000 || perPage is < 1 or > 100) return Resp<object>.Fail("invalid range", 400);
        var rows = await RowsAsync(library, null, ct);
        if (!string.IsNullOrEmpty(disposition)) rows.RemoveAll(r => r.Disposition != disposition);
        return Resp<object>.Ok(new { total = rows.Count, content = rows.Skip((page - 1) * perPage).Take(perPage) });
    }

    private async Task<List<ConfiguredMount>> MountsAsync(CancellationToken ct)
    {
        var rows = await _db.Storages.AsNoTracking().Where(s => !s.Disabled)
            .Select(s => new { s.Id, s.MountPath, s.Driver, s.Addition }).ToListAsync(ct);
        return rows.Select(s => new ConfiguredMount(s.Id, s.MountPath,
            OpenList.Infrastructure.Services.MountService.ConfiguredIdentity(s.Id, s.MountPath, s.Driver, s.Addition))).ToList();
    }

    internal async Task<Resp<object>> PreviewAsync(MissingRequest req, long user, CancellationToken ct)
    {
        if (user <= 0 || req.Action is not ("keep" or "remove") || req.Targets is not { Length: > 0 and <= 100 })
            return Resp<object>.Fail("invalid selection", 400);
        var lib = await _db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(l => l.Id == req.LibraryId, ct);
        if (lib == null) return Resp<object>.Fail("library not found", 404);
        var scope = _mount.CaptureScope(lib.Path, await MountsAsync(ct));
        var binding = await MediaRootOperationBinding.CaptureAsync(_db, _mount, req.LibraryId, false, [], ct);
        var rows = (await RowsAsync(req.LibraryId, null, ct)).Where(r => req.Targets.Contains(r.Target)).ToArray();
        if (rows.Length != req.Targets.Length || rows.Select(r => r.Disposition).Distinct().Count() != 1)
            return Resp<object>.Fail("selection changed", 409);
        var previewId = Guid.NewGuid().ToString("N");
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(5);
        Previews.Set(previewId, new Preview(user, req.LibraryId, req.Action, rows, scope, binding?.Encode()),
            new MemoryCacheEntryOptions { Size = 1, AbsoluteExpiration = expiresAt });
        return Resp<object>.Ok(new { previewId, expiresAt, rows, executable = rows.Count(r => r.AllowedActions.Contains(req.Action)) });
    }

    internal async Task<Resp<object>> ConfirmAsync(MissingRequest req, long user, IOperationMaintenanceGate gate, CancellationToken ct)
    {
        if (user <= 0 || req.RequestId is not { Length: > 0 and <= 100 } || req.PreviewId == null ||
            req.Targets is not { Length: > 0 and <= 100 } || req.Targets.Distinct().Count() != req.Targets.Length)
            return Resp<object>.Fail("invalid request", 400);
        using var lease = gate.TryEnterBackgroundOperation();
        if (lease == null) return Resp<object>.Fail("maintenance", 409);
        using var rootLease = MediaRootOwnershipLease.TryRead(_db);
        if (rootLease == null) return Resp<object>.Fail("library roots busy", 409);
        using var libraryLease = MediaLibraryLease.TryAcquire(_db, req.LibraryId);
        if (libraryLease == null) return Resp<object>.Fail("library busy", 409);
        await Decisions.WaitAsync(ct);
        try
        {
            var input = JsonSerializer.Serialize(req);
            var saved = await _db.Set<MediaDecision>().AsNoTracking().SingleOrDefaultAsync(x =>
                x.UserId == user && x.RequestId == req.RequestId, ct);
            if (saved != null) return saved.Input == input ? Resp<object>.Ok(JsonSerializer.Deserialize<JsonElement>(saved.Result))
                : Resp<object>.Fail("request conflict", 409);
            if (!Previews.TryGetValue<Preview>(req.PreviewId, out var preview) || preview == null ||
                preview.User != user || preview.Library != req.LibraryId || preview.Action != req.Action ||
                req.Targets.Any(t => !preview.Rows.Any(r => r.Target == t)))
                return Resp<object>.Fail("preview expired or changed", 409);

            var selected = preview.Rows.Where(r => req.Targets.Contains(r.Target)).ToArray();
            var ids = selected.Select(r => r.ItemId).Distinct().ToArray();
            await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var lib = await _db.MediaLibraries.AsNoTracking().SingleOrDefaultAsync(l => l.Id == req.LibraryId, ct);
            if (lib == null) return Resp<object>.Fail("library changed", 409);
            // Materialize the raw origin check separately; do not propagate IgnoreQueryFilters to MediaFiles.
            var directoryIds = await DirectoryWork.Query(_db.MediaItems.IgnoreQueryFilters())
                .Where(i => ids.Contains(i.Id)).Select(i => i.Id).ToArrayAsync(ct);
            var files = await _db.MediaFiles.AsNoTracking().Where(f => directoryIds.Contains(f.ItemId)).ToListAsync(ct);
            var roots = await MediaActiveRootResolver.CaptureAsync(_db, ct);
            var restored = new HashSet<long>();
            foreach (var f in files.Where(f => f.Availability == MediaAvailability.Missing &&
                roots.OwnsForMutation(req.LibraryId, f.Path)))
                if (FileExists(f.Path)) restored.Add(f.Id);
            var bound = await MediaRootOperationBinding.MatchesAsync(_db, _mount, req.LibraryId,
                preview.RootBinding, false, [], ct);
            var readable = SourceRootExists(lib.Path) && preview.Scope.State == MountScopeStates.Ok &&
                _mount.ValidateScope(preview.Scope, await MountsAsync(ct)).State == MountScopeStates.Ok;
            var current = await RowsAsync(req.LibraryId, ids, ct);
            var outcomes = new List<Outcome>();
            foreach (var row in selected)
            {
                var fresh = current.FirstOrDefault(r => r.Target == row.Target);
                var affected = files.Where(f => f.ItemId == row.ItemId && (row.TargetType == "item" || f.Id == row.TargetId)).ToArray();
                string? reason = !bound || fresh?.Reasons.Contains("root_conflict") == true ||
                    affected.Any(f => !roots.OwnsForMutation(req.LibraryId, f.Path)) ? "root_conflict"
                    : !readable ? "source_unavailable" : affected.Any(f => restored.Contains(f.Id)) ? "restored"
                    : fresh == null || fresh.Path != row.Path || fresh.LastVerifiedRunId != row.LastVerifiedRunId ? "changed"
                    : !fresh.AllowedActions.Contains(req.Action) || row.Disposition != fresh.Disposition ? "protected_or_stale" : null;
                if (reason == null && !await MediaRootOperationBinding.MatchesAsync(_db, _mount, req.LibraryId,
                    preview.RootBinding, false, affected.Select(f => f.Path).ToArray(), ct))
                    reason = "root_conflict";
                if (reason == null && affected.Any(f => FileExists(f.Path))) reason = "restored";
                if (reason != null) { outcomes.Add(new(row.TargetId, "skipped", reason)); continue; }
                await tx.CreateSavepointAsync("missing_row", ct);
                try
                {
                    if (req.Action == "keep")
                        _db.Add(new MediaMaintenanceEvidence { ItemId = row.ItemId, Kind = row.TargetType == "item" ? "keep" : "keep_file",
                            FieldKey = row.TargetType == "file" ? row.TargetId.ToString() : null });
                    else if (row.TargetType == "item")
                        await DeleteItemRowsAsync([await DirectoryWork.Query(_db.MediaItems).SingleAsync(i => i.Id == row.ItemId, ct)], ct);
                    else
                    {
                        _db.UserMediaFileStates.RemoveRange(await _db.UserMediaFileStates.Where(s => s.FileId == row.TargetId).ToListAsync(ct));
                        _db.MediaFiles.Remove(affected.Single());
                    }
                    await _db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException)
                {
                    await tx.RollbackToSavepointAsync("missing_row", ct);
                    _db.ChangeTracker.Clear();
                    outcomes.Add(new(row.TargetId, "skipped", "write_conflict"));
                    continue;
                }
                finally
                {
                    await tx.ReleaseSavepointAsync("missing_row", ct);
                }
                outcomes.Add(new(row.TargetId, req.Action == "keep" ? "kept" : "removed"));
            }
            var result = new { rows = outcomes, removed = outcomes.Count(o => o.Status == "removed"),
                kept = outcomes.Count(o => o.Status == "kept"), skipped = outcomes.Count(o => o.Status == "skipped") };
            _db.Add(new MediaDecision { UserId = user, RequestId = req.RequestId, Input = input,
                Result = JsonSerializer.Serialize(result, JsonSerializerOptions.Web) });
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            Previews.Remove(req.PreviewId);
            return Resp<object>.Ok(result);
        }
        finally { Decisions.Release(); }
    }
}
