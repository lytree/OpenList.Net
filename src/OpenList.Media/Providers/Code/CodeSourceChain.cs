using System.Text;
using Microsoft.Extensions.Logging;

namespace OpenList.Media.Providers.Code;

/// <summary>来源链的最终结果：合并后的字段 + 可信度 + 实际回答过的站。</summary>
/// <param name="Merged">按链序合并后的字段。</param>
/// <param name="Confidence">交叉印证算出的置信度（0-1），交给 <c>MediaItem.MatchConfidence</c>。</param>
/// <param name="Sources">实际给出内容的来源标识。</param>
public sealed record CodeLookupOutcome(CodeSourceResult Merged, double Confidence, IReadOnlyList<string> Sources);

/// <summary>
/// 番号来源链：按作品类别挑出「该问哪几家、按什么顺序问」，分档查询、按档停手，
/// 最后按「几家说的一致」给一个置信度。
/// <para>
/// 规则对齐 Peach <c>metadata_routes</c> / <c>metadata_policy</c> 的几条硬约束：
/// </para>
/// <list type="number">
/// <item>韩国 MIB 与认不出的番号一家都不问（日本目录站会答回别的作品）；</item>
/// <item><b>分档</b>：官方/发行方来源逐个成档，补齐必填标量（标题、演员、片商、发行日；FC2 不要求片商）
/// 就短路，不再问后面的档；社区综合索引合为一档，<b>整档一起问</b>（最多 3 家），因为免复核要两家一致、
/// 封面互证要两个图源，逐家短路就永远只有一家；只缺标签且下一档仍是官方档时多问一家；</item>
/// <item><b>兜底降权</b>：JavBus 的取值在有别家可用时不当证据（Peach <c>FALLBACK_SOURCES</c>），
/// 既不在字段合并里抢先，也不参与置信度交叉印证；</item>
/// <item><b>失败语义</b>：「站上没有」（返回 null）记 7 天 MISS；「取不到」（异常）记站点冷却、
/// 不记 MISS —— 取不到不等于没有；</item>
/// <item>只有一家来源给出资料时不当作已确认 —— 置信度压到复核阈值以下，进候选队列由人工过一眼。</item>
/// </list>
/// </summary>
public sealed class CodeSourceChain
{
    /// <summary>单家来源的时间上限：站方卡住时不能拖着整条链。</summary>
    private static readonly TimeSpan PerSourceBudget = TimeSpan.FromSeconds(12);

    /// <summary>整条链的时间上限（社区档整档最多 3 家串行，需要比单家预算宽裕）。</summary>
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(40);

    /// <summary>社区综合索引一档最多问几家（Peach <c>LIST_FIELD_DEPTH</c>）。</summary>
    private const int CommunityDepth = 3;

    /// <summary>
    /// 每种作品类型的问法（顺序即优先级），与 Peach <c>ROUTES</c> 的现行子集一致：
    /// 有码：r18.dev 官方 JSON 先行，索引站补缺；素人：索引站先行（r18 的素人覆盖不如有码全）；
    /// 无码：1pondo 官方作品 JSON 先行（一本道 / カリビアンコム 日期式番号由 MovieID 校验防串片），
    /// 索引站兜底；FC2：JavDB 先行，缺字段再问发行方商品页；韩国 MIB 与认不出的番号不问。
    /// </summary>
    private static readonly Dictionary<CodeKind, string[]> Routes = new()
    {
        [CodeKind.Censored] = ["r18", "javbus", "javdb"],
        [CodeKind.Amateur] = ["javbus", "javdb", "r18"],
        [CodeKind.Uncensored] = ["1pondo", "javbus", "javdb", "avsox"],
        [CodeKind.Fc2] = ["javdb", "fc2"],
        [CodeKind.Korean] = [],
        [CodeKind.Other] = [],
        // 读错号的番号（形状像有码、本机证据对不上）：只问综合索引一档，不碰官方源。
        [CodeKind.Unsure] = ["javbus", "javdb"],
        [CodeKind.Unknown] = [],
    };

    private readonly IReadOnlyList<ICodeSource> _sources;
    private readonly ICodeSourceOptions _options;
    private readonly ILogger<CodeSourceChain> _logger;
    private readonly CodeMissMemory _miss;

    /// <summary>创建来源链。</summary>
    /// <param name="sources">全部已注册的来源实现。</param>
    /// <param name="options">设置读取口。</param>
    /// <param name="logger">日志。</param>
    /// <param name="miss">失败记忆（单例）；省略时新建一个仅本次链实例有效的。</param>
    public CodeSourceChain(
        IEnumerable<ICodeSource> sources, ICodeSourceOptions options, ILogger<CodeSourceChain> logger,
        CodeMissMemory? miss = null)
    {
        _sources = [.. sources];
        _options = options;
        _logger = logger;
        _miss = miss ?? new CodeMissMemory();
    }

    /// <summary>查一部片（无本机线索：只按番号形状分类）。</summary>
    public Task<CodeLookupOutcome?> LookupAsync(string code, CancellationToken ct = default)
        => LookupAsync(code, null, ct);

    /// <summary>
    /// 查一部片。<paramref name="hints"/> 是本机证据（文件名、路径、条目标题），
    /// 交给分类器区分素人 / 国产欧美 / 读错号，并决定无码链上要不要问一本道官方 JSON。
    /// 全部来源都没命中时返回 null（调用方据此判定「站上没有」）。
    /// </summary>
    public async Task<CodeLookupOutcome?> LookupAsync(
        string code, IReadOnlyList<string>? hints, CancellationToken ct = default)
    {
        var normalized = CodeClassifier.Normalize(code);
        if (normalized.Length == 0) return null;

        var kind = CodeClassifier.Classify(normalized, hints);
        var ordered = await OrderAsync(kind, hints, ct);
        if (ordered.Count == 0) return null;

        var stages = BuildStages(ordered);
        var collected = new List<CodeSourceResult>();
        using var total = CancellationTokenSource.CreateLinkedTokenSource(ct);
        total.CancelAfter(TotalBudget);

        var lookup = new CodeLookup(normalized, kind);
        for (var index = 0; index < stages.Count; index++)
        {
            if (total.IsCancellationRequested) break;
            var stage = stages[index];
            var stageResults = new List<CodeSourceResult>();

            foreach (var source in stage.Members)
            {
                if (total.IsCancellationRequested) break;
                // 冷却中的站点直接跳过 —— 它没给出「没有」的答复，不能算证据。
                if (_miss.IsCoolingDown(source.Name)) continue;
                // 站方明确说过没有，7 天内不再问同一家同一番号。
                if (_miss.IsMissed(source.Name, normalized)) continue;

                try
                {
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(total.Token);
                    budget.CancelAfter(PerSourceBudget);
                    var result = await source.LookupAsync(lookup, budget.Token);
                    if (result is null || result.IsEmpty)
                    {
                        // 站方答复了「没有」：记 7 天 MISS。
                        _miss.RecordMiss(source.Name, normalized);
                        continue;
                    }

                    _miss.ClearMiss(source.Name, normalized);
                    _miss.ClearCooldown(source.Name);
                    stageResults.Add(result);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // 单家超时是「取不到」：只记站点短冷却，不记 MISS。
                    _miss.RecordUnavailable(source.Name, null);
                    _logger.LogDebug("番号来源 {Source} 超时，跳过（{Code}）", source.Name, normalized);
                }
                catch (CodeSourceUnavailableException ex)
                {
                    _miss.RecordUnavailable(source.Name, ex.Status);
                    _logger.LogDebug("番号来源 {Source} 取不到（{Code}）：{Message}", source.Name, normalized, ex.Message);
                }
                catch (Exception ex)
                {
                    // 单家失败不影响整条链 —— 这也是「没取到 ≠ 站上没有」的来源。
                    _miss.RecordUnavailable(source.Name, null);
                    _logger.LogDebug(ex, "番号来源 {Source} 查询失败（{Code}）", source.Name, normalized);
                }
            }

            collected.AddRange(stageResults);
            if (stageResults.Count == 0) continue;

            var merged = Merge(collected, out _);
            var nextTier = index + 1 < stages.Count ? stages[index + 1].Tier : (CodeSourceTier?)null;
            if (Settles(merged, kind, nextTier)) break;
        }

        if (collected.Count == 0) return null;

        var outcome = Merge(collected, out var confidence);
        return new CodeLookupOutcome(outcome, confidence, [.. collected.Select(c => c.Source)]);
    }

    /// <summary>
    /// 当前会参与查询的来源标识（管理端展示与设置项校验用）。
    /// 只看「已启用且可用」的内置源与自定义 API，不再绑定某一个类别 ——
    /// 1pondo / fc2 只在对应番号形态才会被问到，但启用它们同样代表番号 provider 可用。
    /// </summary>
    public async Task<IReadOnlyList<string>> ActiveSourceNamesAsync(CancellationToken ct = default)
    {
        var enabled = await EnabledAsync(ct);
        var names = new List<string>();
        foreach (var source in _sources)
        {
            var on = source.Name == CustomApiCodeSource.SourceName || enabled.Contains(source.Name);
            if (on && await source.IsAvailableAsync(ct)) names.Add(source.Name);
        }
        return names;
    }

    /// <summary>一档查询：同一档的来源共享停手判定，档位决定停法。</summary>
    private sealed record Stage(CodeSourceTier Tier, IReadOnlyList<ICodeSource> Members);

    /// <summary>
    /// 把有序来源摊成档：官方档逐个成档（补齐必填标量就短路）；社区/兜底来源合成一档
    /// （整档一起问，最多 <see cref="CommunityDepth"/> 家）；自定义 API 恒为单独一档且排最前。
    /// </summary>
    private static List<Stage> BuildStages(IReadOnlyList<ICodeSource> ordered)
    {
        var stages = new List<Stage>();
        var community = new List<ICodeSource>();

        void FlushCommunity()
        {
            if (community.Count == 0) return;
            stages.Add(new Stage(CodeSourceTier.Community, community.Take(CommunityDepth).ToList()));
            community.Clear();
        }

        foreach (var source in ordered)
        {
            if (source.Name == CustomApiCodeSource.SourceName)
            {
                FlushCommunity();
                stages.Add(new Stage(CodeSourceTier.Official, [source]));
                continue;
            }
            if (source.Tier == CodeSourceTier.Official)
            {
                FlushCommunity();
                stages.Add(new Stage(CodeSourceTier.Official, [source]));
                continue;
            }
            // 社区与兜底来源合为一档：不逐家短路，整档一起问。
            if (community.Count >= CommunityDepth)
            {
                FlushCommunity();
            }
            community.Add(source);
        }
        FlushCommunity();
        return stages;
    }

    /// <summary>
    /// 这一档给的字段够不够停手（Peach <c>settles</c>）：
    /// 必填标量（标题、演员、片商、发行日；FC2 不要求片商）齐了才停；没齐就继续问下一档。
    /// 缺标签且下一档仍是官方档时再问一家换标签（片商官网常无类别）；下一档是社区档就照样停。
    /// </summary>
    private static bool Settles(CodeSourceResult merged, CodeKind kind, CodeSourceTier? nextTier)
    {
        var complete = !string.IsNullOrWhiteSpace(merged.Title)
            && merged.Actresses.Count > 0
            && !string.IsNullOrWhiteSpace(merged.ReleaseDate)
            && (!CodeKindPolicy.RequiresStudio(kind) || !string.IsNullOrWhiteSpace(merged.Studio));
        if (!complete) return false;
        if (merged.Genres.Count == 0 && nextTier == CodeSourceTier.Official) return false;
        return true;
    }

    /// <summary>按类别排出本次要问的来源：自定义 API 恒排最前，其余按路由表顺序过滤启用/可用/认可。</summary>
    private async Task<List<ICodeSource>> OrderAsync(CodeKind kind, IReadOnlyList<string>? hints, CancellationToken ct)
    {
        var enabled = await EnabledAsync(ct);
        var ordered = new List<ICodeSource>();

        foreach (var source in _sources)
        {
            if (source.Name == CustomApiCodeSource.SourceName)
            {
                if (source.Accepts(kind) && await source.IsAvailableAsync(ct)) ordered.Add(source);
            }
        }

        if (!Routes.TryGetValue(kind, out var route)) return ordered;
        foreach (var name in route)
        {
            var source = _sources.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
            if (source is null || !source.Accepts(kind)) continue;
            if (!enabled.Contains(name)) continue;
            if (ordered.Contains(source)) continue;
            // 日期式无码番号两家共用：只有本机证据指着一本道时才问 1pondo 官方 JSON，
            // 问不着就落到综合索引，避免每个无码番号都先白问一次。
            if (name == OnePondoSource.SourceName && !OnePondoSource.NamesThisStudio(hints)) continue;
            if (!await source.IsAvailableAsync(ct)) continue;
            ordered.Add(source);
        }
        return ordered;
    }

    /// <summary>读启用的内置来源；设置项缺失按默认值，显式写 <c>none</c> 表示全部关掉。</summary>
    private async Task<HashSet<string>> EnabledAsync(CancellationToken ct)
    {
        var raw = await _options.GetAsync(CodeSourceKeys.Enabled, ct) ?? CodeSourceKeys.DefaultEnabled;
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in raw.Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            set.Add(item);
        if (set.Contains("none")) set.Clear();
        return set;
    }

    /// <summary>这一家是不是兜底来源（JavBus）：有别家可用时它的取值不当证据。</summary>
    private bool IsFallback(string source) => TierOf(source) == CodeSourceTier.Fallback;

    /// <summary>按来源标识查档位；未注册的来源按社区档处理（保守：不当作官方证据）。</summary>
    private CodeSourceTier TierOf(string source)
    {
        var match = _sources.FirstOrDefault(s => string.Equals(s.Name, source, StringComparison.OrdinalIgnoreCase));
        return match?.Tier ?? CodeSourceTier.Community;
    }

    /// <summary>
    /// 按链序合并：先到的字段优先，缺的由后面的来源补，类别/演员取并集。
    /// 兜底来源（JavBus）排到最后：同一字段上有别家可用时，它的值不当证据。
    /// </summary>
    private CodeSourceResult Merge(List<CodeSourceResult> collected, out double confidence)
    {
        var ordered = collected.Where(c => !IsFallback(c.Source)).ToList();
        ordered.AddRange(collected.Where(c => IsFallback(c.Source)));

        var first = ordered[0];
        var merged = new CodeSourceResult
        {
            Source = first.Source,
            Title = First(c => c.Title),
            OriginalTitle = First(c => c.OriginalTitle),
            Overview = First(c => c.Overview),
            Studio = First(c => c.Studio) ?? First(c => c.Publisher),
            Publisher = First(c => c.Publisher),
            Series = First(c => c.Series),
            PosterUrl = First(c => c.PosterUrl),
            BackdropUrl = First(c => c.BackdropUrl),
            ReleaseDate = First(c => c.ReleaseDate),
            Year = ordered.Select(c => c.Year).FirstOrDefault(y => y is not null),
            Rating = ordered.Select(c => c.Rating).FirstOrDefault(r => r is not null),
        };
        foreach (var genre in ordered.SelectMany(c => c.Genres)) AddUnique(merged.Genres, genre, 24);
        foreach (var name in ordered.SelectMany(c => c.Actresses)) AddUnique(merged.Actresses, name, 30);
        foreach (var (name, character) in ordered.SelectMany(c => c.Characters))
        {
            if (string.IsNullOrWhiteSpace(character)) continue;
            if (!merged.Characters.ContainsKey(name)) merged.Characters[name] = character;
        }

        confidence = ComputeConfidence(ordered);
        return merged;

        string? First(Func<CodeSourceResult, string?> pick)
        {
            foreach (var item in ordered)
            {
                var value = pick(item);
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
            return null;
        }
    }

    /// <summary>
    /// 置信度：两家互不相干的站给出同一个标题才算「确认」；
    /// 只有一家给（且它是官方来源或用户自建 API）算次可信；
    /// 只有社区索引站给、或几家说法不一，一律压到复核线以下；
    /// 兜底来源（JavBus）单独作答不算证据。
    /// </summary>
    private double ComputeConfidence(List<CodeSourceResult> evidence)
    {
        // 兜底来源（JavBus）不算证据：只有它作答时按「无有效来源」压到复核线以下。
        var titled = evidence
            .Where(c => !IsFallback(c.Source) && !string.IsNullOrWhiteSpace(c.Title))
            .Select(c => new { c.Source, Key = TitleKey(c.Title!) })
            .ToList();

        if (titled.Count >= 2)
        {
            var groups = titled.GroupBy(t => t.Key, StringComparer.Ordinal).ToList();
            if (groups.Any(g => g.Select(x => x.Source).Distinct(StringComparer.OrdinalIgnoreCase).Count() >= 2))
                return 0.95;
            return 0.5;
        }

        var only = titled.FirstOrDefault();
        if (only is null) return 0.5;
        return TierOf(only.Source) == CodeSourceTier.Official ? 0.85 : 0.65;
    }

    /// <summary>标题比对键：去掉非字母数字（半角/全角标点、空格都不参与比较）。</summary>
    private static string TitleKey(string title)
    {
        var sb = new StringBuilder(title.Length);
        foreach (var ch in title.ToLowerInvariant())
            if (char.IsLetterOrDigit(ch)) sb.Append(ch);
        return sb.ToString();
    }

    private static void AddUnique(List<string> list, string value, int cap)
    {
        if (list.Count >= cap) return;
        var text = value.Trim();
        if (text.Length == 0) return;
        if (list.Contains(text, StringComparer.OrdinalIgnoreCase)) return;
        list.Add(text);
    }
}
