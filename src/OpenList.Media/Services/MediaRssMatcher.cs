using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using OpenList.Infrastructure.Data;
using OpenList.Media.Domain;

namespace OpenList.Media.Services;

/// <summary>从标题 / 文件名解析出的媒体身份（标题键 + 季集 + 版本）。</summary>
internal sealed record RssMediaIdentity(string TitleKey, string DisplayTitle, int? Season, int? Episode, string Version)
{
    public string MediaKey => $"{TitleKey}|{(Season is int s ? s.ToString() : "")}|{(Episode is int e ? e.ToString() : "")}|{Version}";

    public bool SameEpisode(RssMediaIdentity other)
        => TitleKey == other.TitleKey && Season == other.Season && Episode == other.Episode;
}

/// <summary>库内已有媒体条目（按文件展开），用于跨源 / 库内库存核对。</summary>
internal sealed record RssLibraryEntry(
    long ItemId,
    long LibraryId,
    string FileTitleKey,
    string ItemTitleKey,
    int? Season,
    int? Episode,
    string Version);

internal enum RssLibraryMatchKind
{
    None,
    Ingested,
    NewVersion,
    Ambiguous,
}

internal sealed record RssLibraryMatch(RssLibraryMatchKind Kind, long? ItemId, string? Detail);

internal sealed record RssInFlightMatch(bool Duplicate, bool Ambiguous, long? CandidateId, string? Detail);

/// <summary>
/// RSS 条目与库内 / 在途任务的媒体匹配规则（纯函数 + 只读查询，不做任何写入）。
/// <para>
/// 口径：标题规范化后比对、有季集信息时要求季集一致；版本（分辨率档位）相同视为已在库 / 在途重复，
/// 版本不同允许作为「同片不同版本」继续；任一侧版本或季集信息缺失导致无法确定时返回「等待确认」。
/// </para>
/// </summary>
internal static class MediaRssMatcher
{
    private static readonly Regex BracketContent = new(@"\[[^\]]*\]|\([^)]*\)|【[^】]*】|\{[^}]*\}", RegexOptions.Compiled);
    private static readonly Regex CutMarker = new(
        @"(?i)(?:^|[^a-z0-9])(?:(?:s\d{1,2}[ ._-]?e\d{1,3})|(?:\d{1,2}x\d{1,3})|(?:(?:19|20)\d{2})(?![0-9])|(?:2160p|1080p|1080i|720p|576p|480p|4k|8k|uhd|web[ ._-]?dl|webrip|bluray|blu[ ._-]?ray|brrip|bdrip|hdtv|hdrip|dvdrip|remux|x264|x265|h264|h265|hevc|avc|aac|ac3|dts|truehd|atmos|proper|repack|extended|unrated|imax))(?=$|[^a-z0-9])",
        RegexOptions.Compiled);
    private static readonly Regex Separators = new(@"[._\-]+", RegexOptions.Compiled);
    private static readonly Regex MultiSpace = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex UriScheme = new(@"^[a-z][a-z0-9+.\-]*://", RegexOptions.Compiled);

    private static readonly HashSet<string> TrackingParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "utm_source", "utm_medium", "utm_campaign", "utm_term", "utm_content",
        "fbclid", "gclid", "ref", "ref_src", "mc_cid", "mc_eid", "spm",
    };

    // ------------------------------------------------------------------
    // 链接规范化与去重键
    // ------------------------------------------------------------------

    /// <summary>规范化链接：去 fragment、小写主机、去默认端口、去追踪参数、去尾斜杠；磁力链接归一 xt。</summary>
    public static string NormalizeLink(string? raw)
    {
        var text = (raw ?? string.Empty).Trim();
        if (text.Length == 0) return string.Empty;

        if (text.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
        {
            var query = text.Length > 7 ? text[7..].TrimStart('?') : string.Empty;
            foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (part.StartsWith("xt=", StringComparison.OrdinalIgnoreCase))
                    return "magnet:?" + part.ToLowerInvariant();
            }
            return "magnet:" + text[7..].ToLowerInvariant();
        }

        if (Uri.TryCreate(text, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            var builder = new StringBuilder();
            builder.Append(uri.Scheme.ToLowerInvariant()).Append("://").Append(uri.Host.ToLowerInvariant());
            if (!uri.IsDefaultPort) builder.Append(':').Append(uri.Port);
            var path = uri.AbsolutePath;
            if (path.Length > 1) path = path.TrimEnd('/');
            builder.Append(path.Length == 0 ? "/" : path);

            var kept = new List<string>();
            if (uri.Query.Length > 1)
            {
                foreach (var pair in uri.Query[1..].Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var key = pair.Split('=', 2)[0];
                    if (!TrackingParams.Contains(key)) kept.Add(pair);
                }
            }
            if (kept.Count > 0) builder.Append('?').Append(string.Join('&', kept));
            return builder.ToString();
        }

        if (UriScheme.IsMatch(text))
        {
            // 其他协议（ftp / ed2k 等）保持原样小写 scheme，便于去重键稳定。
            return text.ToLowerInvariant();
        }
        return text.TrimEnd('/');
    }

    /// <summary>计算候选去重键：优先 GUID，其次规范化链接，再退回下载地址；都没有返回 null。</summary>
    public static string? ComputeDedupeKey(string? guid, string? link, string? enclosureUrl)
    {
        var g = (guid ?? string.Empty).Trim();
        if (g.Length > 0) return Cap("guid:" + g);
        var normalized = NormalizeLink(link);
        if (normalized.Length > 0) return Cap("link:" + normalized);
        var enc = NormalizeLink(enclosureUrl);
        if (enc.Length > 0) return Cap("enc:" + enc);
        return null;
    }

    private static string Cap(string key)
        => key.Length <= 480 ? key : key[..64] + ":sha256:" + Sha256Hex(key);

    /// <summary>下载地址是否可交给离线下载（磁力或 http(s) 绝对地址）。</summary>
    public static bool IsSupportedDownloadUrl(string? raw)
    {
        var url = (raw ?? string.Empty).Trim();
        if (url.Length == 0) return false;
        if (url.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase)) return url.Length > 7;
        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
               && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    /// <summary>拆分关键词（逗号 / 分号 / 换行分隔，去空去重）。</summary>
    public static List<string> ParseKeywords(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        return raw.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>关键词过滤：返回 null 表示通过，否则返回 <c>filtered_out</c>。</summary>
    public static bool PassesKeywords(string title, string? include, string? exclude)
    {
        var includes = ParseKeywords(include);
        if (includes.Count > 0 && !includes.Any(k => title.Contains(k, StringComparison.OrdinalIgnoreCase)))
            return false;
        var excludes = ParseKeywords(exclude);
        if (excludes.Any(k => title.Contains(k, StringComparison.OrdinalIgnoreCase)))
            return false;
        return true;
    }

    // ------------------------------------------------------------------
    // 标题解析
    // ------------------------------------------------------------------

    /// <summary>从条目标题（辅以下载地址里的文件名）解析媒体身份；无法解析时返回 null。</summary>
    public static RssMediaIdentity? Parse(string? title, string? enclosureUrl)
    {
        var rawTitle = (title ?? string.Empty).Trim();
        var fileName = FileNameOf(enclosureUrl);
        var titleStem = StripKnownExtension(rawTitle);

        var (season, episode) = MediaOrganizeNaming.DetectSeasonEpisode(titleStem);
        if (season is null && episode is null && fileName is not null)
            (season, episode) = MediaOrganizeNaming.DetectSeasonEpisode(fileName);
        var version = MediaOrganizeNaming.DetectVersion(titleStem);
        if (version.Length == 0 && fileName is not null)
            version = MediaOrganizeNaming.DetectVersion(fileName);

        var source = titleStem.Length > 0 ? titleStem : (fileName ?? string.Empty);
        var cleaned = CleanTitle(source);
        if (cleaned.Length == 0 && fileName is not null) cleaned = CleanTitle(fileName);
        var titleKey = ToTitleKey(cleaned);
        if (titleKey.Length == 0)
        {
            titleKey = ToTitleKey(rawTitle);
            cleaned = cleaned.Length > 0 ? cleaned : rawTitle;
        }
        if (titleKey.Length == 0) return null;

        if (cleaned.Length > 300) cleaned = cleaned[..300];
        if (titleKey.Length > 300) titleKey = titleKey[..300];
        return new RssMediaIdentity(titleKey, cleaned, season, episode, version);
    }

    private static string CleanTitle(string stem)
    {
        var text = BracketContent.Replace(stem, " ");
        var match = CutMarker.Match(text);
        if (match.Success && match.Index > 0)
        {
            var cut = text[..match.Index];
            // 标记前面多带的分隔符已经由 CutMarker 的 (?:^|[^a-z0-9]) 吃掉一部分；
            // 但「Show.Name.S01E02」里分隔符在 match 内，所以直接截断即可。
            if (cut.Trim(' ', '.', '_', '-', '/').Length > 0) text = cut;
        }
        text = Separators.Replace(text, " ");
        text = MultiSpace.Replace(text, " ").Trim(' ', '-', '_', '/');
        return text;
    }

    private static string ToTitleKey(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch)) builder.Append(char.ToLowerInvariant(ch));
        }
        return builder.ToString();
    }

    private static string StripKnownExtension(string name)
    {
        var ext = Path.GetExtension(name);
        if (ext.Length == 0) return name;
        return MediaNaming.IsVideoFile(name) || MediaOrganizeNaming.IsSubtitleFile(name) || MediaOrganizeNaming.IsNfoFile(name)
            || ext.Equals(".torrent", StringComparison.OrdinalIgnoreCase)
            ? name[..^ext.Length]
            : name;
    }

    private static string? FileNameOf(string? url)
    {
        var raw = (url ?? string.Empty).Trim();
        if (raw.Length == 0 || raw.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase)) return null;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)) return null;
        var path = uri.AbsolutePath;
        if (string.IsNullOrEmpty(path)) return null;
        var name = path[(path.LastIndexOf('/') + 1)..];
        try { name = Uri.UnescapeDataString(name); }
        catch (UriFormatException) { }
        return name.Length == 0 ? null : name;
    }

    // ------------------------------------------------------------------
    // 库内库存匹配
    // ------------------------------------------------------------------

    /// <summary>加载库内条目 / 文件索引（按媒体库过滤；为空表示全部库）。</summary>
    public static async Task<List<RssLibraryEntry>> LoadLibraryIndexAsync(
        OpenListDbContext db, long? libraryId, CancellationToken ct)
    {
        var itemsQuery = db.MediaItems.AsNoTracking();
        if (libraryId is long lid) itemsQuery = itemsQuery.Where(i => i.LibraryId == lid);
        var items = await itemsQuery.Select(i => new { i.Id, i.LibraryId, i.Title }).ToListAsync(ct);
        if (items.Count == 0) return [];

        var itemById = items.ToDictionary(i => i.Id);
        var itemTitleKeys = new Dictionary<long, string>();
        foreach (var item in items)
        {
            var parsed = Parse(item.Title, null);
            itemTitleKeys[item.Id] = parsed?.TitleKey ?? string.Empty;
        }

        var itemIds = items.Select(i => i.Id).ToList();
        var files = await db.MediaFiles.AsNoTracking()
            .Where(f => itemIds.Contains(f.ItemId))
            .Select(f => new { f.ItemId, f.Path })
            .ToListAsync(ct);

        var result = new List<RssLibraryEntry>(files.Count);
        foreach (var file in files)
        {
            if (!itemById.TryGetValue(file.ItemId, out var item)) continue;
            var fileName = file.Path[(file.Path.LastIndexOf('/') + 1)..];
            var parsed = Parse(fileName, null);
            var fileTitleKey = parsed?.TitleKey ?? string.Empty;
            var itemTitleKey = itemTitleKeys.GetValueOrDefault(file.ItemId, string.Empty);
            if (fileTitleKey.Length == 0 && itemTitleKey.Length == 0) continue;
            result.Add(new RssLibraryEntry(
                file.ItemId,
                item.LibraryId,
                fileTitleKey,
                itemTitleKey,
                parsed?.Season,
                parsed?.Episode,
                parsed?.Version ?? string.Empty));
        }
        return result;
    }

    /// <summary>用库内索引核对候选：已入库 / 新版本 / 匹配不明确 / 未命中。</summary>
    public static RssLibraryMatch MatchLibrary(IReadOnlyList<RssLibraryEntry> entries, RssMediaIdentity candidate)
    {
        if (entries.Count == 0) return new RssLibraryMatch(RssLibraryMatchKind.None, null, null);

        var titleEntries = entries.Where(e =>
            (e.FileTitleKey.Length > 0 && e.FileTitleKey == candidate.TitleKey) ||
            (e.ItemTitleKey.Length > 0 && e.ItemTitleKey == candidate.TitleKey)).ToList();
        if (titleEntries.Count == 0) return new RssLibraryMatch(RssLibraryMatchKind.None, null, null);

        List<RssLibraryEntry> same;
        if (candidate.Season is not null || candidate.Episode is not null)
        {
            same = titleEntries
                .Where(e => e.FileTitleKey == candidate.TitleKey && e.Season == candidate.Season && e.Episode == candidate.Episode)
                .ToList();
            if (same.Count == 0) return new RssLibraryMatch(RssLibraryMatchKind.None, null, null);
        }
        else
        {
            same = titleEntries
                .Where(e => e.Season is null && e.Episode is null &&
                            (e.FileTitleKey == candidate.TitleKey || e.ItemTitleKey == candidate.TitleKey))
                .ToList();
            if (same.Count == 0)
            {
                return new RssLibraryMatch(RssLibraryMatchKind.Ambiguous, null,
                    "library has the same title as a series, candidate has no season/episode info");
            }
        }

        if (string.IsNullOrEmpty(candidate.Version))
        {
            var sameNoVersion = same.FirstOrDefault(e => string.IsNullOrEmpty(e.Version));
            if (sameNoVersion is not null)
                return new RssLibraryMatch(RssLibraryMatchKind.Ingested, sameNoVersion.ItemId, "library has same title/season/episode");
            return new RssLibraryMatch(RssLibraryMatchKind.Ambiguous, null,
                "library has the same media with a version, candidate version is unknown");
        }

        var equalVersion = same.FirstOrDefault(e => string.Equals(e.Version, candidate.Version, StringComparison.OrdinalIgnoreCase));
        if (equalVersion is not null)
            return new RssLibraryMatch(RssLibraryMatchKind.Ingested, equalVersion.ItemId,
                $"library already has version {candidate.Version}");
        return new RssLibraryMatch(RssLibraryMatchKind.NewVersion, null,
            $"library has a different version; {candidate.Version} is new");
    }

    // ------------------------------------------------------------------
    // 跨源在途候选匹配
    // ------------------------------------------------------------------

    /// <summary>跨源核对在途候选：同媒体同版本为重复；版本 / 季集信息缺失无法确定时为等待确认。</summary>
    public static RssInFlightMatch MatchInFlight(IEnumerable<MediaRssCandidate> inFlight, RssMediaIdentity candidate)
    {
        var duplicateId = (long?)null;
        foreach (var other in inFlight)
        {
            var otherKey = other.TitleKey ?? Parse(other.Title, other.EnclosureUrl)?.TitleKey;
            if (string.IsNullOrEmpty(otherKey) || otherKey != candidate.TitleKey) continue;

            var otherSeasonEq = other.Season == candidate.Season;
            var otherEpisodeEq = other.Episode == candidate.Episode;
            if (otherSeasonEq && otherEpisodeEq)
            {
                var otherVersion = (other.Version ?? string.Empty).Trim();
                var candVersion = candidate.Version;
                if (string.Equals(otherVersion, candVersion, StringComparison.OrdinalIgnoreCase) && candVersion.Length > 0)
                    return new RssInFlightMatch(true, false, other.Id, $"same media/version is in flight (candidate {other.Id})");
                if (otherVersion.Length == 0 && candVersion.Length == 0)
                    return new RssInFlightMatch(true, false, other.Id, $"same media is in flight (candidate {other.Id})");
                // 版本不同且都已知：允许作为不同版本继续；任一侧未知则无法确定。
                if (otherVersion.Length == 0 || candVersion.Length == 0)
                    return new RssInFlightMatch(false, true, other.Id,
                        $"in-flight candidate {other.Id} has a different/unknown version");
                continue;
            }
            // 季集信息缺失（候选或已有）时无法判断是否同一集：等待确认。
            if (candidate.Episode is null || other.Episode is null)
                return new RssInFlightMatch(false, true, other.Id,
                    $"in-flight candidate {other.Id} has incomplete season/episode info");
        }
        return new RssInFlightMatch(false, false, duplicateId, null);
    }

    /// <summary>暂存文件快照签名（相对路径 + 大小 + 修改时间 ticks 的 SHA-256）。</summary>
    public static string Signature(IEnumerable<(string Relative, long Size, long Stamp)> files)
    {
        var builder = new StringBuilder();
        foreach (var file in files.OrderBy(f => f.Relative, StringComparer.Ordinal))
            builder.Append(file.Relative).Append(':').Append(file.Size).Append(':').Append(file.Stamp).Append('\n');
        return Sha256Hex(builder.ToString());
    }

    private static string Sha256Hex(string text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
