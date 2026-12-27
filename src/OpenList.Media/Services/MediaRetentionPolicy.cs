using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;
using OpenList.Media.Domain.Abstractions;

namespace OpenList.Media.Services;

/// <summary>
/// 媒体保留判定器（开发手册 §3.3）。
/// <para>
/// 扫描收尾、清理列表、清理提交与后续待确认流程共用同一份判定：先看文件可用性，
/// 再看个人数据与人工维护证据，最后用资料链路来源区分「待确认」与「可清理」。
/// 判定本身是纯函数；<see cref="EvaluateAsync"/> 负责把数据库事实批量读成
/// <see cref="MediaRetentionFacts"/>，避免各入口各写一套查询口径。
/// </para>
/// </summary>
public static class MediaRetentionPolicy
{
    private static readonly string[] ProtectedActions = ["view_reason", "relink"];
    private static readonly string[] ReviewActions = ["keep", "remove", "relink"];

    /// <summary>按事实顺序输出判定：可用 → 来源不可读 → 个人/人工保护 → 来源不明待确认 → 可清理。</summary>
    public static MediaRetentionVerdict Evaluate(MediaRetentionFacts facts)
    {
        // 1. 仍有文件可读：条目正常可用，不存在清理动作。
        if (facts.AnyFileAvailable)
            return new MediaRetentionVerdict(MediaRetentionDisposition.Available, [MediaRetentionReasons.FileAvailable], []);

        // 2. 来源不可读：不能确认「缺失」，保守进入待确认/暂停，不得清理。
        if (facts.AnyFileUnknown)
            return new MediaRetentionVerdict(
                MediaRetentionDisposition.Review, [MediaRetentionReasons.AvailabilityUnknown], ["retry"]);

        // 3-4. 个人数据或人工维护证据：任何清理都不得移除。
        var reasons = facts.PersonalReasons
            .Concat(facts.ManualReasons)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(reason => reason, StringComparer.Ordinal)
            .ToList();
        if (reasons.Count > 0)
            return new MediaRetentionVerdict(MediaRetentionDisposition.Protected, reasons, ProtectedActions);

        // 5-6. 无保护证据：只有能证明为纯自动来源的资料才可列为可清理；其余默认保留待确认。
        return facts.Provenance switch
        {
            MediaProvenance.Automatic => new MediaRetentionVerdict(MediaRetentionDisposition.Eligible, [], ["remove"]),
            MediaProvenance.Manual => new MediaRetentionVerdict(
                MediaRetentionDisposition.Protected, [MediaRetentionReasons.ManualMetadata], ProtectedActions),
            _ => new MediaRetentionVerdict(
                MediaRetentionDisposition.Review, [MediaRetentionReasons.ProvenanceUnknown], ReviewActions),
        };
    }

    /// <summary>
    /// 批量读取事实并评估一组条目。
    /// </summary>
    /// <param name="db">EF 上下文（只读查询）。</param>
    /// <param name="items">待评估条目（实体或 AsNoTracking 查询结果均可）。</param>
    /// <param name="fileExists">文件在来源中是否存在；<c>true</c> 表示可读/存在。</param>
    /// <param name="sourceReadable">
    /// 条目所属来源当前是否可读（库根可访问）；返回 false 表示无法判断文件是否存在，
    /// 按 <see cref="MediaRetentionReasons.AvailabilityUnknown"/> 保守处理，不得得出缺失结论。
    /// </param>
    /// <param name="ct">取消令牌。</param>
    /// <param name="fileVerdicts">扫描时按文件独立归集分集保护依据。</param>
    public static async Task<IReadOnlyDictionary<long, MediaRetentionVerdict>> EvaluateAsync(
        OpenListDbContext db, IReadOnlyList<MediaItem> items, Func<string, bool> fileExists,
        Func<MediaItem, bool>? sourceReadable = null, CancellationToken ct = default,
        IDictionary<long, MediaRetentionVerdict>? fileVerdicts = null)
    {
        var result = new Dictionary<long, MediaRetentionVerdict>();
        if (items.Count == 0) return result;

        var ids = items.Select(i => i.Id).ToList();

        var files = await db.MediaFiles.AsNoTracking()
            .Where(f => ids.Contains(f.ItemId))
            .Select(f => new { f.Id, f.ItemId, f.Path, f.Availability, f.LastVerifiedRunId })
            .ToListAsync(ct);
        var latest = new Dictionary<long, string?>();
        if (fileVerdicts is null)
        {
            var libraries = items.Select(i => i.LibraryId).Distinct().ToList();
            latest = await db.MediaScanLogs.AsNoTracking().Where(l => libraries.Contains(l.LibraryId))
                .GroupBy(l => l.LibraryId).Select(g => g.OrderByDescending(l => l.Id).First())
                .ToDictionaryAsync(l => l.LibraryId, l => l.Coverage == "complete" && l.Scope == "full" ? l.RunId : null, ct);
        }
        var filesByItem = files.GroupBy(f => f.ItemId)
            .ToDictionary(g => g.Key, g => g.Select(f => f.Path).ToList());
        var byItem = files.ToLookup(f => f.ItemId);
        var perFile = new Dictionary<long, HashSet<string>>();
        var fileIds = files.Select(f => f.Id).ToList();
        var fileItem = files.ToDictionary(f => f.Id, f => f.ItemId);

        var personal = new Dictionary<long, HashSet<string>>();
        var manual = new Dictionary<long, HashSet<string>>();
        void Add(Dictionary<long, HashSet<string>> map, long itemId, string reason)
        {
            if (!map.TryGetValue(itemId, out var set)) map[itemId] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(reason);
        }

        // ---------- 条目级个人数据 ----------
        foreach (var state in await db.UserMediaStates.AsNoTracking()
                     .Where(s => ids.Contains(s.ItemId)).ToListAsync(ct))
        {
            if (state.Favorite) Add(personal, state.ItemId, MediaRetentionReasons.Favorite);
            if (state.Watched) Add(personal, state.ItemId, MediaRetentionReasons.Watched);
            if (state.WatchLater) Add(personal, state.ItemId, MediaRetentionReasons.WatchLater);
            if (state.Flagged) Add(personal, state.ItemId, MediaRetentionReasons.Flagged);
            if (!string.IsNullOrWhiteSpace(state.FlagNote)) Add(personal, state.ItemId, MediaRetentionReasons.FlagNote);
            if (state.UserRating is not null) Add(personal, state.ItemId, MediaRetentionReasons.UserRating);
            if (state.ProgressSeconds > 0) Add(personal, state.ItemId, MediaRetentionReasons.Progress);
            // 空状态行（例如取消收藏后留下的全 false/0 行）不单独触发保留。
            if (state.LastPlayedAt is not null || state.PlayCount > 0 || state.PlaySeconds > 0
                || state.SeekCount > 0 || state.MaxReached > 0 || state.LeaveRatio is not null
                || state.DurationSeconds is not null)
                Add(personal, state.ItemId, MediaRetentionReasons.PlayHistory);
        }

        foreach (var itemId in await db.MediaWatchSessions.AsNoTracking()
                     .Where(s => ids.Contains(s.ItemId)).Select(s => s.ItemId).Distinct().ToListAsync(ct))
            Add(personal, itemId, MediaRetentionReasons.PlayHistory);

        foreach (var itemId in await db.MediaPlaylistItems.AsNoTracking()
                     .Where(p => ids.Contains(p.ItemId)).Select(p => p.ItemId).Distinct().ToListAsync(ct))
            Add(personal, itemId, MediaRetentionReasons.Playlist);

        // ---------- 文件级个人数据 ----------
        foreach (var state in await db.UserMediaFileStates.AsNoTracking()
                     .Where(s => ids.Contains(s.ItemId)).ToListAsync(ct))
        {
            if (state.PositionSeconds > 0) Add(perFile, state.FileId, MediaRetentionReasons.FileProgress);
            if (state.Watched) Add(perFile, state.FileId, MediaRetentionReasons.FileWatched);
            if (!string.IsNullOrWhiteSpace(state.AudioTrack) || !string.IsNullOrWhiteSpace(state.SubtitleTrack))
                Add(perFile, state.FileId, MediaRetentionReasons.TrackPreference);
        }

        if (fileIds.Count > 0)
        {
            foreach (var marks in await db.Set<PlaybackMarks>().AsNoTracking()
                         .Where(m => fileIds.Contains(m.FileId)).ToListAsync(ct))
            {
                if (!fileItem.TryGetValue(marks.FileId, out var itemId)) continue;
                var raw = marks.Marks?.Trim();
                if (!string.IsNullOrEmpty(raw) && raw != "[]")
                    Add(perFile, marks.FileId, MediaRetentionReasons.Bookmarks);
                if (marks.Intro > 0 || marks.Outro > 0)
                    Add(perFile, marks.FileId, MediaRetentionReasons.IntroOutro);
            }
        }

        // ---------- 人工维护证据 ----------
        foreach (var itemId in await db.MediaItemTags.AsNoTracking()
                     .Where(t => ids.Contains(t.ItemId)).Select(t => t.ItemId).Distinct().ToListAsync(ct))
            Add(manual, itemId, MediaRetentionReasons.ManualTags);

        foreach (var row in await db.Set<LibraryFieldValue>().AsNoTracking()
                     .Where(v => ids.Contains(v.ItemId))
                     .Select(v => new { v.ItemId, v.Source, v.Locked }).ToListAsync(ct))
        {
            var source = row.Source?.Trim();
            if (string.Equals(source, "manual", StringComparison.OrdinalIgnoreCase)
                || string.Equals(source, "import", StringComparison.OrdinalIgnoreCase))
                Add(manual, row.ItemId, MediaRetentionReasons.ManualFields);
            if (row.Locked) Add(manual, row.ItemId, MediaRetentionReasons.LockedFields);
        }

        foreach (var evidence in await db.Set<MediaMaintenanceEvidence>().AsNoTracking()
                     .Where(e => ids.Contains(e.ItemId)).Select(e => new { e.ItemId, e.Kind, e.FieldKey }).Distinct().ToListAsync(ct))
        {
            if (evidence.Kind == "keep_file" && long.TryParse(evidence.FieldKey, out var fileId))
                Add(perFile, fileId, "keep");
            else Add(manual, evidence.ItemId, evidence.Kind);
        }

        foreach (var item in items)
        {
            if (item.Status == MediaItemStatus.Ignored)
                Add(manual, item.Id, MediaRetentionReasons.ManualStatus);
            if (item.FieldOwners.Values.Any(owner =>
                    string.Equals(owner, MediaFieldOwners.Manual, StringComparison.OrdinalIgnoreCase)))
                Add(manual, item.Id, MediaRetentionReasons.ManualMetadata);

            var paths = filesByItem.TryGetValue(item.Id, out var list) ? list : [];
            var readable = sourceReadable?.Invoke(item) ?? true;
            var anyAvailable = readable && paths.Any(fileExists);
            var personalReasons = personal.TryGetValue(item.Id, out var p) ? p.ToList() : [];
            var manualReasons = manual.TryGetValue(item.Id, out var m) ? m.ToList() : [];
            var provenance = manualReasons.Count > 0 ||
                string.Equals(item.MetadataProvider?.Trim(), "manual", StringComparison.OrdinalIgnoreCase)
                ? MediaProvenance.Manual : item.Provenance;

            var aggregate = new List<string>(personalReasons);
            foreach (var file in byItem[item.Id])
            {
                var reasons = perFile.GetValueOrDefault(file.Id) ?? [];
                aggregate.AddRange(reasons);
                if (fileVerdicts is not null)
                    fileVerdicts[file.Id] = Evaluate(new MediaRetentionFacts(
                        readable && fileExists(file.Path), !readable, [.. personalReasons, .. reasons], manualReasons, provenance));
            }
            // 旧接口不能把实时探测失败当作完整扫描证明。
            if (fileVerdicts is null && (!byItem.Contains(item.Id) ||
                !latest.TryGetValue(item.LibraryId, out var run) || run is null ||
                byItem[item.Id].Any(f => f.Availability != MediaAvailability.Missing || f.LastVerifiedRunId != run)))
                readable = false;

            result[item.Id] = Evaluate(new MediaRetentionFacts(
                AnyFileAvailable: anyAvailable,
                AnyFileUnknown: !readable,
                PersonalReasons: aggregate,
                ManualReasons: manualReasons,
                Provenance: provenance));
        }

        return result;
    }

}
