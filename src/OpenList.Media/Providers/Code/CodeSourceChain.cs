using System.Text;
using Microsoft.Extensions.Logging;

namespace OpenList.Media.Providers.Code;

/// <summary>来源链的最终结果：合并后的字段 + 可信度 + 实际回答过的站。</summary>
/// <param name="Merged">按链序合并后的字段。</param>
/// <param name="Confidence">交叉印证算出的置信度（0-1），交给 <c>MediaItem.MatchConfidence</c>。</param>
/// <param name="Sources">实际给出内容的来源标识。</param>
public sealed record CodeLookupOutcome(CodeSourceResult Merged, double Confidence, IReadOnlyList<string> Sources);

/// <summary>
/// 番号来源链：按作品类别挑出「该问哪几家、按什么顺序问」，逐家问、缺什么补什么，
/// 最后按「几家说的一致」给一个置信度。
/// <para>
/// 规则对齐 Peach <c>SOURCES.md</c> 的两条硬约束：
/// ① 韩国 MIB 一家都不问（日本目录站会答回同一天发行的另一部片）；
/// ② 只有一家来源给出资料时不当作已确认 —— 置信度压到复核阈值以下，由人工过一眼。
/// </para>
/// </summary>
public sealed class CodeSourceChain(
    IEnumerable<ICodeSource> sources, ICodeSourceOptions options, ILogger<CodeSourceChain> logger)
{
    /// <summary>单家来源的时间上限：站方卡住时不能拖着整条链。</summary>
    private static readonly TimeSpan PerSourceBudget = TimeSpan.FromSeconds(12);

    /// <summary>整条链的时间上限。</summary>
    private static readonly TimeSpan TotalBudget = TimeSpan.FromSeconds(25);

    /// <summary>
    /// 每种作品类型的问法（顺序即优先级）。
    /// 有码：官方 JSON 先行，索引站补缺；素人：索引站先行（r18 的素人覆盖不如有码全）；
    /// 无码：AVSOX 是专站；FC2：JavDB 一家就够；韩国 MIB：不问。
    /// </summary>
    private static readonly Dictionary<CodeKind, string[]> Routes = new()
    {
        [CodeKind.Censored] = ["r18", "javbus", "javdb"],
        [CodeKind.Amateur] = ["javbus", "javdb", "r18"],
        [CodeKind.Uncensored] = ["javbus", "javdb", "avsox", "r18"],
        [CodeKind.Fc2] = ["javdb"],
        [CodeKind.Korean] = [],
        [CodeKind.Other] = ["r18", "javbus", "javdb"],
    };

    /// <summary>查一部片。全部来源都没命中时返回 null（调用方据此判定「站上没有」）。</summary>
    public async Task<CodeLookupOutcome?> LookupAsync(string code, CancellationToken ct = default)
    {
        var normalized = CodeClassifier.Normalize(code);
        if (normalized.Length == 0) return null;

        var kind = CodeClassifier.Classify(normalized);
        var ordered = await OrderAsync(kind, ct);
        if (ordered.Count == 0) return null;

        var collected = new List<CodeSourceResult>();
        using var total = CancellationTokenSource.CreateLinkedTokenSource(ct);
        total.CancelAfter(TotalBudget);

        var lookup = new CodeLookup(normalized, kind);
        foreach (var source in ordered)
        {
            if (total.IsCancellationRequested) break;
            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(total.Token);
                budget.CancelAfter(PerSourceBudget);
                var result = await source.LookupAsync(lookup, budget.Token);
                if (result is null || result.IsEmpty) continue;

                collected.Add(result);
                // 「还缺的都给全了」就停：Peach 的停法是标题 + 封面 + 年份 + 演员齐了不再往下问。
                if (IsComplete(collected)) break;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                logger.LogDebug("番号来源 {Source} 超时，跳过（{Code}）", source.Name, normalized);
            }
            catch (Exception ex)
            {
                // 单家失败不影响整条链 —— 这也是「没取到 ≠ 站上没有」的来源。
                logger.LogDebug(ex, "番号来源 {Source} 查询失败（{Code}）", source.Name, normalized);
            }
        }

        if (collected.Count == 0) return null;

        var merged = Merge(collected, out var confidence);
        return new CodeLookupOutcome(merged, confidence, [.. collected.Select(c => c.Source)]);
    }

    /// <summary>当前会参与查询的来源标识（管理端展示与设置项校验用）。</summary>
    public async Task<IReadOnlyList<string>> ActiveSourceNamesAsync(CancellationToken ct = default)
        => [.. (await OrderAsync(CodeKind.Censored, ct)).Select(s => s.Name)];

    /// <summary>按类别排出本次要问的来源：启用的内置源 ∩ 该类别认可，自定义 API 恒排最前。</summary>
    private async Task<List<ICodeSource>> OrderAsync(CodeKind kind, CancellationToken ct)
    {
        var enabled = await EnabledAsync(ct);
        var ordered = new List<ICodeSource>();

        foreach (var source in sources)
        {
            if (source.Name == CustomApiCodeSource.SourceName)
            {
                if (source.Accepts(kind) && await source.IsAvailableAsync(ct)) ordered.Add(source);
            }
        }

        if (!Routes.TryGetValue(kind, out var route)) return ordered;
        foreach (var name in route)
        {
            var source = sources.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
            if (source is null || !source.Accepts(kind)) continue;
            if (!enabled.Contains(name)) continue;
            if (ordered.Contains(source)) continue;
            if (!await source.IsAvailableAsync(ct)) continue;
            ordered.Add(source);
        }
        return ordered;
    }

    /// <summary>读启用的内置来源；设置项缺失按默认值，显式写 <c>none</c> 表示全部关掉。</summary>
    private async Task<HashSet<string>> EnabledAsync(CancellationToken ct)
    {
        var raw = await options.GetAsync(CodeSourceKeys.Enabled, ct) ?? CodeSourceKeys.DefaultEnabled;
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in raw.Split([',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            set.Add(item);
        if (set.Contains("none")) set.Clear();
        return set;
    }

    /// <summary>够不够用：标题、封面、年份、演员四项齐了就不再问下一家。</summary>
    private static bool IsComplete(List<CodeSourceResult> collected)
    {
        var merged = Merge(collected, out _);
        return !string.IsNullOrWhiteSpace(merged.Title)
            && !string.IsNullOrWhiteSpace(merged.PosterUrl)
            && merged.Year is not null
            && merged.Actresses.Count > 0;
    }

    /// <summary>按链序合并：先到的字段优先，缺的由后面的来源补，类别/演员取并集。</summary>
    private static CodeSourceResult Merge(List<CodeSourceResult> collected, out double confidence)
    {
        var first = collected[0];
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
            Year = collected.Select(c => c.Year).FirstOrDefault(y => y is not null),
            Rating = collected.Select(c => c.Rating).FirstOrDefault(r => r is not null),
        };
        foreach (var genre in collected.SelectMany(c => c.Genres)) AddUnique(merged.Genres, genre, 24);
        foreach (var name in collected.SelectMany(c => c.Actresses)) AddUnique(merged.Actresses, name, 30);
        foreach (var (name, character) in collected.SelectMany(c => c.Characters))
        {
            if (string.IsNullOrWhiteSpace(character)) continue;
            if (!merged.Characters.ContainsKey(name)) merged.Characters[name] = character;
        }

        confidence = ComputeConfidence(collected);
        return merged;

        string? First(Func<CodeSourceResult, string?> pick)
        {
            foreach (var item in collected)
            {
                var value = pick(item);
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
            return null;
        }
    }

    /// <summary>
    /// 置信度：两家互不相干的站给出同一个标题才算「确认」；
    /// 只有一家给（且它是官方 JSON 或用户自建 API）算次可信；
    /// 只有社区索引站给、或几家说法不一，一律压到复核线以下。
    /// </summary>
    private static double ComputeConfidence(List<CodeSourceResult> collected)
    {
        var titled = collected
            .Where(c => !string.IsNullOrWhiteSpace(c.Title))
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
        return only.Source is R18DevSource.SourceName or CustomApiCodeSource.SourceName ? 0.85 : 0.65;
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
