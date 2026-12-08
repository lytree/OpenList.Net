using System.Collections.Concurrent;

namespace OpenList.Media.Services;

/// <summary>
/// 整库刮削的运行态协调器（单例）。
///
/// 职责必须跨请求存活，因此**不能**放在 <see cref="MediaMetadataService"/> 里
/// —— 那是 Scoped 的，实例字段每次请求都是新的，守卫形同虚设：
/// <list type="number">
/// <item>并发守卫：同一库同一时刻只允许一个批量刮削。批量任务每条之间 sleep 250ms，
/// 2000 条要跑 8 分钟；没有守卫时双击会让两个后台任务同时搜同一批条目，
/// 白白消耗 provider 配额，还容易撞限流。</item>
/// <item>进度换算：条目状态本身就是进度事实（Pending 随刮削单调减少），
/// 不需要在后台任务里额外累加计数，按「起始待刮削数 − 当前待刮削数」算即可。</item>
/// </list>
///
/// 结束的一轮**保留不删**，只把 <see cref="MediaScrapeRun.Running"/> 置 false：
/// 连续失败熔断时如果连同记录一起扔掉，管理台只会看到「pending 没变、也没在跑」，
/// 完全看不出是被熔断中止了。<see cref="MediaScrapeRun.Error"/> 与
/// <see cref="MediaScrapeRun.Failed"/> 就是给这个场景留的。
///
/// 刻意不落库：进程重启后状态归零是正确的（任务也随进程一起没了）。
/// </summary>
public sealed class MediaScrapeCoordinator
{
    /// <summary>单轮批量刮削最多处理的条目数。与 <c>ScrapeLibraryAsync</c> 的取数上限一致。</summary>
    public const int MaxBatch = 2000;

    /// <summary>连续失败多少条就中止本轮（见 <see cref="MediaScrapeRun.ShouldAbort"/>）。</summary>
    public const int AbortAfterConsecutiveFailures = 5;

    /// <summary>
    /// 选中批次最多保留多少条运行记录。
    /// <para>
    /// 选中批次按一次性 key 登记（不像整库刮削那样按键复用），记录只用于「提交之后前端看进度」；
    /// 全部留在字典里会随每次点击缓慢泄漏，因此在登记新批次时顺手淘汰已结束的旧记录。
    /// </para>
    /// </summary>
    public const int MaxSelectionRuns = 32;

    private readonly ConcurrentDictionary<long, MediaScrapeRun> _runs = new();

    /// <summary>手动选中条目的批次运行态（键是一次性 run key）。</summary>
    private readonly ConcurrentDictionary<string, MediaScrapeRun> _selectionRuns = new();

    /// <summary>选中批次的登记顺序，用于淘汰最老的已结束记录。</summary>
    private readonly ConcurrentQueue<string> _selectionOrder = new();

    /// <summary>
    /// 尝试为指定库登记一轮批量刮削。已有一轮在跑时返回 <c>false</c>。
    ///
    /// 用 CAS 循环而不是「先查后写」：后者两个并发请求会同时通过检查。
    /// 这里也不能直接 <c>TryAdd</c> —— 结束的一轮会留在字典里，<c>TryAdd</c> 会永远失败。
    /// </summary>
    /// <param name="libraryId">媒体库 id。</param>
    /// <param name="startPending">本轮开始时的待刮削条目数（可大于批量上限）。</param>
    /// <returns>登记成功返回 <c>true</c>。</returns>
    public bool TryBegin(long libraryId, int startPending)
    {
        var fresh = new MediaScrapeRun(startPending, Math.Min(startPending, MaxBatch));
        while (true)
        {
            if (!_runs.TryGetValue(libraryId, out var existing))
            {
                if (_runs.TryAdd(libraryId, fresh)) return true;
                continue;
            }
            if (existing.Running) return false;
            // 上一轮已结束：换成新一轮。TryUpdate 带值比较，别的线程抢先换掉了就重来。
            if (_runs.TryUpdate(libraryId, fresh, existing)) return true;
        }
    }

    /// <summary>
    /// 结束一轮刮削（务必放在 <c>finally</c> 里，否则这一库会永远停在「正在刮削」）。
    /// 记录本身保留，让最后一轮的失败原因还能被读到。
    /// </summary>
    /// <param name="libraryId">媒体库 id。</param>
    public void End(long libraryId)
    {
        if (_runs.TryGetValue(libraryId, out var run)) run.Finish();
    }

    /// <summary>
    /// 请求中止正在跑的一轮刮削。
    /// <para>
    /// 批量刮削每条之间固定 sleep 250ms，2000 条要跑 8 分钟；此前后台任务全程用
    /// <c>CancellationToken.None</c>，一旦开始就只能等它自己跑完。现在把它换成
    /// <see cref="MediaScrapeRun.Token"/>，这里 <see cref="MediaScrapeRun.Cancel"/> 后
    /// 最迟 250ms 内就会退出。
    /// </para>
    /// </summary>
    /// <param name="libraryId">媒体库 id。</param>
    /// <returns>确实有一轮在跑并已发出取消请求时返回 <c>true</c>。</returns>
    public bool Cancel(long libraryId)
    {
        if (!_runs.TryGetValue(libraryId, out var run) || !run.Running) return false;
        run.Cancel();
        return true;
    }

    /// <summary>取运行态（含上一轮已结束的记录）；该库从未刮过返回 <c>null</c>。</summary>
    /// <param name="libraryId">媒体库 id。</param>
    public MediaScrapeRun? Get(long libraryId) => _runs.TryGetValue(libraryId, out var run) ? run : null;

    /// <summary>
    /// 为一次「手动选中若干条目」刮削登记运行态。
    /// <para>
    /// 与整库刮削的差别在键：整库用库 id（同一库天然互斥），选中批次用一次性 run key ——
    /// 用户可以在同一个库里反复选不同的子集，互不影响。进度也不用「待刮削数差值」推算
    /// （选中的条目本来就不是 Pending），而是逐条 <see cref="MediaScrapeRun.RecordDone"/>。
    /// </para>
    /// </summary>
    /// <param name="runKey">一次性批次键（调用方生成）。</param>
    /// <param name="total">本批条目数。</param>
    /// <returns>登记成功返回 <c>true</c>；键已被占用返回 <c>false</c>。</returns>
    public bool TryBeginSelection(string runKey, int total)
    {
        TrimFinishedSelections();
        var fresh = new MediaScrapeRun(total, total);
        if (!_selectionRuns.TryAdd(runKey, fresh)) return false;
        _selectionOrder.Enqueue(runKey);
        return true;
    }

    /// <summary>结束一次选中批次（务必放在 <c>finally</c> 里）；记录保留供前端读末态。</summary>
    /// <param name="runKey">一次性批次键。</param>
    public void EndSelection(string runKey)
    {
        if (_selectionRuns.TryGetValue(runKey, out var run)) run.Finish();
    }

    /// <summary>取选中批次的运行态；键不存在返回 <c>null</c>。</summary>
    /// <param name="runKey">一次性批次键。</param>
    public MediaScrapeRun? GetSelection(string runKey)
        => _selectionRuns.TryGetValue(runKey, out var run) ? run : null;

    /// <summary>淘汰最老的已结束批次，保证字典不随点击次数无限增长。</summary>
    private void TrimFinishedSelections()
    {
        // 最多扫一圈队列（scan 递减保证有界）：运行中的批次放回队尾、不淘汰 ——
        // 把还在跑的一批挤掉会让前端轮询突然 404。
        var scan = _selectionOrder.Count;
        while (_selectionRuns.Count >= MaxSelectionRuns && scan-- > 0
               && _selectionOrder.TryDequeue(out var oldest))
        {
            if (_selectionRuns.TryGetValue(oldest, out var run) && run.Running)
            {
                _selectionOrder.Enqueue(oldest);
                continue;
            }
            _selectionRuns.TryRemove(oldest, out _);
        }
    }
}

/// <summary>
/// 一轮批量刮削的运行时快照。写入方是后台任务本身，读取方是状态端点，
/// 因此可变字段都走 <see cref="Interlocked"/> / <c>volatile</c>。
/// </summary>
public sealed class MediaScrapeRun
{
    private int _failed;
    private int _done;
    private int _consecutiveFailures;
    private string? _error;
    private volatile bool _running = true;
    private volatile bool _cancelled;
    private readonly CancellationTokenSource _cts = new();

    /// <summary>创建一轮运行态。</summary>
    /// <param name="startPending">开始时待刮削条目数。</param>
    /// <param name="batchSize">本轮计划处理条目数（已按上限截断）。</param>
    public MediaScrapeRun(int startPending, int batchSize)
    {
        StartPending = startPending;
        BatchSize = batchSize;
    }

    /// <summary>本轮开始时的待刮削条目数。</summary>
    public int StartPending { get; }

    /// <summary>本轮计划处理的条目数。</summary>
    public int BatchSize { get; }

    /// <summary>是否仍在运行。</summary>
    public bool Running => _running;

    /// <summary>本轮累计失败条目数。</summary>
    public int Failed => Volatile.Read(ref _failed);

    /// <summary>
    /// 本轮已处理条目数。只对「手动选中批次」有效 ——
    /// 整库刮削的进度由「待刮削数差值」推算（<see cref="DoneOf"/>），不走这个计数。
    /// </summary>
    public int Done => Volatile.Read(ref _done);

    /// <summary>最近一次失败的错误信息，可为空。</summary>
    public string? Error => _error;

    /// <summary>本轮是否已被管理员请求中止。</summary>
    public bool Cancelled => _cancelled;

    /// <summary>
    /// 本轮的中止令牌。批量刮削内部的所有 await 都传它（此前一律传
    /// <c>CancellationToken.None</c>，导致整批无法中途停止）。
    /// </summary>
    public CancellationToken Token => _cts.Token;

    /// <summary>请求中止：把 <see cref="Error"/> 记成 <c>cancelled</c>，让管理台能区分「取消」与「失败」。</summary>
    public void Cancel()
    {
        _cancelled = true;
        _error = "cancelled";
        try { _cts.Cancel(); }
        catch (ObjectDisposedException) { /* 已结束（Finish 已释放）—— 无可取消 */ }
    }

    /// <summary>
    /// 是否应当中止：连续失败达到 <see cref="MediaScrapeCoordinator.AbortAfterConsecutiveFailures"/>。
    /// 存在的理由是「配置错」与「个别条目匹配不到」必须区分开 ——
    /// API key 失效时每条都会失败，若不熔断，整批会在 8 分钟里静默跑完且什么都不写。
    /// </summary>
    public bool ShouldAbort =>
        Volatile.Read(ref _consecutiveFailures) >= MediaScrapeCoordinator.AbortAfterConsecutiveFailures;

    /// <summary>标记本轮结束，并释放中止令牌。</summary>
    public void Finish()
    {
        _running = false;
        try { _cts.Dispose(); }
        catch (ObjectDisposedException) { /* 并发 Cancel 已释放 —— 无害 */ }
    }

    /// <summary>记录一次成功（重置连续失败计数）。</summary>
    public void RecordSuccess() => Interlocked.Exchange(ref _consecutiveFailures, 0);

    /// <summary>记录一条处理完毕（选中批次的进度来源；成功与失败都要计一次）。</summary>
    public void RecordDone() => Interlocked.Increment(ref _done);

    /// <summary>
    /// 记录一条「没匹配上」：计入失败数（用户要看到「6 条里 2 条没匹配」），
    /// 但**不推熔断** —— 冷门条目连撞几条不该把整批停掉。
    /// </summary>
    public void RecordMiss() => Interlocked.Increment(ref _failed);

    /// <summary>记录一次失败。</summary>
    /// <param name="error">错误信息，会作为最近错误透给管理台。</param>
    public void RecordFailure(string error)
    {
        Interlocked.Increment(ref _failed);
        Interlocked.Increment(ref _consecutiveFailures);
        _error = error;
    }

    /// <summary>
    /// 只留一条说明、不计入失败数与熔断（如「TMDB 未配置，无番号的条目被跳过」）。
    /// 这类情况不是站点错误，重跑就能恢复，不该把整轮推向中止。
    /// </summary>
    /// <param name="note">说明文本，会作为最近状态透给管理台。</param>
    public void RecordNote(string note) => _error = note;

    /// <summary>
    /// 本轮已处理条目数 = 起始待刮削数 − 当前待刮削数，夹在 <c>[0, BatchSize]</c>。
    /// 夹取不是防御性冗余：运行期间若有扫描插进来新增了条目，差值会变小甚至为负，
    /// 进度条不该因此倒着走或溢出。
    /// </summary>
    /// <param name="pendingNow">当前待刮削条目数。</param>
    public int DoneOf(int pendingNow) => Math.Clamp(StartPending - pendingNow, 0, BatchSize);
}
