using System.Collections.Concurrent;

namespace OpenList.Media.Providers.Code;

/// <summary>
/// 番号来源的失败记忆（单例、进程内）：对齐 Peach <c>library_processing._MissCache</c> 与来源冷却。
/// <para>
/// 两类记忆分开记，语义完全不同：
/// </para>
/// <list type="number">
/// <item><b>MISS</b>：站方明确答复「没有这个番号」（HTTP 404/410 或页面解析不到），按 <c>来源 + 番号</c>
/// 记 <see cref="CodeSourceKeys.MissTtl"/>（7 天），期内同一家不再为同一番号发请求 —— 否则每轮整库刮削
/// 都会把几百个冷门番号重新问一遍，答案永远一样。</item>
/// <item><b>冷却</b>：站点「取不到」（401/403/429、网络失败、超时、5xx），按 <c>来源</c> 记一段冷却。
/// 冷却中的站点在来源链里直接跳过，**不记 MISS、也不算「没有」** —— 冷却结束后照常重问。</item>
/// </list>
/// <para>
/// 刻意不落盘：进程重启后记忆归零，最多多问一轮，不会造成错误结论；落盘会引入多实例/多进程下的
/// 陈旧记忆问题（Peach 落盘是因为它的 CLI 与 Web 是分开的长生命周期进程）。
/// </para>
/// </summary>
public sealed class CodeMissMemory
{
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, DateTimeOffset>> _misses =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _cooldowns =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>创建失败记忆；<paramref name="time"/> 省略时用系统时钟。</summary>
    public CodeMissMemory(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    private DateTimeOffset Now => _time.GetUtcNow();

    /// <summary>这一家是否明确答复过「没有这个番号」（未过期）。</summary>
    public bool IsMissed(string source, string code)
    {
        if (!_misses.TryGetValue(source, out var codes)) return false;
        if (!codes.TryGetValue(code, out var at)) return false;
        if (Now - at < CodeSourceKeys.MissTtl) return true;
        codes.TryRemove(code, out _);
        return false;
    }

    /// <summary>这一家是否处于「取不到」冷却期。</summary>
    public bool IsCoolingDown(string source)
        => _cooldowns.TryGetValue(source, out var until) && Now < until;

    /// <summary>记一条「站上没有」。</summary>
    public void RecordMiss(string source, string code)
        => _misses.GetOrAdd(source, _ => new ConcurrentDictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase))[code] = Now;

    /// <summary>这一家给了结果，清掉该番号的 MISS 记录。</summary>
    public void ClearMiss(string source, string code)
    {
        if (_misses.TryGetValue(source, out var codes)) codes.TryRemove(code, out _);
    }

    /// <summary>
    /// 记一次「取不到」：401/403/429 这类挡门/限流冷却久一些，
    /// 网络失败、超时与 5xx 用短冷却，避免同一轮每条都卡在同一家坏站上。
    /// </summary>
    public void RecordUnavailable(string source, int? status)
    {
        var duration = status is 401 or 403 or 429
            ? CodeSourceKeys.BlockedCooldown
            : CodeSourceKeys.TransientCooldown;
        _cooldowns[source] = Now + duration;
    }

    /// <summary>站点恢复，清掉冷却。</summary>
    public void ClearCooldown(string source) => _cooldowns.TryRemove(source, out _);
}
