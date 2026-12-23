using System.Globalization;
using Microsoft.Extensions.Logging;
using OpenList.Infrastructure.Thumbnails;

namespace OpenList.Infrastructure.Transcode;

/// <summary>
/// 一个连续编码会话：<b>一次</b> ffmpeg 进程连续编出 <c>[FirstIndex, LastIndex]</c> 这一段分片。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么不再「每片一个进程」</b>：每片都要重新打开容器、<c>-ss</c> 定位、预滚解码器，
/// 6 秒内容往往得花几百毫秒在启动上；连播时这段开销正好落在「上一片播完、下一片还没到」的间隙里。
/// 改成一次进程连续输出后，启动开销每 60 秒（一个窗口）才付一次，
/// 顺序播放时播放器要的下一片几乎总是已经躺在缓存里。
/// </para>
/// <para>
/// <b>为什么是窗口而不是「一直编到片尾」</b>：连续编到片尾会在几秒内把整部片子编码完，
/// 用户可能十秒后就退出了 —— 那是白烧的 CPU 和白占的盘。窗口取「预编码 60 秒」：
/// 播放跟得上就复用同一个进程，跟不上（或跳走）就换一个窗口，代价只有一次重启。
/// </para>
/// <para>
/// <b>产物为什么先落 staging</b>：ffmpeg 的 segment muxer 边写边产出，文件存在不等于写完。
/// 每个会话有自己的 staging 目录，muxer 每关闭一个分片就把它写进 <c>list.csv</c>；
/// 只有「出现在列表里」的分片才会被搬进缓存目录（同盘 <c>File.Move</c> 是改名，几乎零成本）。
/// 会话被取消（拖动到别的窗口 / 无人观看 / 服务停止）时 staging 整个删掉，
/// 写了一半的文件永远不会污染缓存 —— 这就是「隔离旧任务结果」。
/// </para>
/// </remarks>
internal sealed class TranscodeSession
{
    /// <summary>轮询间隔：够快（拖动后 100 毫秒级出片），又不会把目录扫成热点。</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(120);

    /// <summary>staging 里由 segment muxer 产出的文件名。</summary>
    private const string SegmentPattern = "seg-*.ts";

    private readonly VideoTranscodeService _owner;
    private readonly VideoTranscodePlan _plan;
    private readonly string _finalDirectory;
    private readonly string _stagingDirectory;
    private readonly string _listFile;
    private readonly CancellationTokenSource _cts;
    private readonly object _lock = new();

    private Task? _pipeline;
    private TaskCompletionSource _progress = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _idle;
    private FfmpegProcessHandle? _process;
    private int _producedThrough;
    private int _consumers;
    private string? _stopReason;
    private bool _finished;
    private bool _closed;

    /// <summary>创建一个窗口会话（进程在第一次 <see cref="Enter"/> 时才真正启动）。</summary>
    /// <param name="owner">承载它的服务（提供并发槽、进程执行器、配置与日志）。</param>
    /// <param name="plan">转码参数。</param>
    /// <param name="firstIndex">窗口的第一片（固定网格对齐过）。</param>
    /// <param name="window">窗口最多几片。</param>
    /// <param name="count">整部片子的分片总数。</param>
    /// <param name="finalDirectory">分片最终落地的缓存目录。</param>
    public TranscodeSession(
        VideoTranscodeService owner,
        VideoTranscodePlan plan,
        int firstIndex,
        int window,
        int count,
        string finalDirectory)
    {
        _owner = owner;
        _plan = plan;

        Window = Math.Max(1, window);
        FirstIndex = Math.Max(0, firstIndex);
        LastIndex = TranscodeWindow.Last(FirstIndex, Window, count);

        _finalDirectory = finalDirectory;
        Key = plan.CacheKey + "#" + FirstIndex.ToString(CultureInfo.InvariantCulture);
        // staging 目录名带随机后缀：同一窗口的新旧会话即使短暂重叠，也不会抢同一批文件。
        _stagingDirectory = Path.Combine(owner.StagingRoot, plan.CacheKey + "-" + Guid.NewGuid().ToString("N")[..8]);
        _listFile = Path.Combine(_stagingDirectory, "list.csv");
        _producedThrough = FirstIndex - 1;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(owner.StopToken);
    }

    /// <summary>会话在服务里的键（缓存键 + 窗口起点）。</summary>
    public string Key { get; }

    /// <summary>窗口第一片。</summary>
    public int FirstIndex { get; }

    /// <summary>窗口最后一片（不超过片尾）。</summary>
    public int LastIndex { get; }

    /// <summary>窗口容量（片数）。</summary>
    public int Window { get; }

    /// <summary>分片最终落地的缓存目录。</summary>
    public string FinalDirectory => _finalDirectory;

    /// <summary>本会话的 staging 目录（写一半的产物在这里）。</summary>
    public string StagingDirectory => _stagingDirectory;

    /// <summary>源文件的宿主机真实路径（按文件释放会话时比对）。</summary>
    public string SourcePath => _plan.SourcePath;

    /// <summary>该分片是否落在本窗口内。</summary>
    public bool Covers(int index) => index >= FirstIndex && index <= LastIndex;

    /// <summary>编码流水线是否已经结束（成功、失败、被取消都算结束）。</summary>
    public bool IsFinished
    {
        get
        {
            lock (_lock) return _finished;
        }
    }

    /// <summary>已经搬进缓存目录的最大下标。</summary>
    private int ProducedThrough
    {
        get
        {
            lock (_lock) return _producedThrough;
        }
    }

    private readonly HashSet<string> _players = new(StringComparer.Ordinal);
    private bool _released;

    public bool ReleasePlayer(string player)
    {
        lock (_lock)
        {
            if (!_players.Remove(player) || _players.Count != 0) return false;
            _released = true;
            return true;
        }
    }

    /// <summary>
    /// 有人要看这个分片：消费者 +1，取消上一位离开时定的宽限计时，第一次访问时启动流水线。
    /// </summary>
    public bool Enter(string player = "")
    {
        lock (_lock)
        {
            if (_released) return false;
            _players.Add(player);
            Interlocked.Increment(ref _consumers);
            _idle?.Cancel();
            _idle?.Dispose();
            _idle = null;
            // 惰性启动：ConcurrentDictionary.GetOrAdd 的落选实例永远不会被 Enter，也就不会白占一个并发槽。
            _pipeline ??= Task.Run(RunAsync);
            return true;
        }
    }

    /// <summary>
    /// 消费者离开：最后一个走掉时按宽限期取消。
    /// <para>
    /// 拖动进度条时「刚离开又回来」很常见，立刻杀会白丢一次编码；但也不能无限跑着，
    /// 宽限到点就把进程杀掉 —— 已经搬进缓存的分片不受影响。
    /// </para>
    /// </summary>
    public void Leave()
    {
        if (Interlocked.Decrement(ref _consumers) > 0) return;

        var grace = _owner.Options.IdleGrace;
        CancellationTokenSource? timer = null;
        lock (_lock)
        {
            if (_finished || _closed) return;
            if (grace <= TimeSpan.Zero)
            {
                // 需要在锁外取消，见 Stop 的注释。
            }
            else
            {
                _idle?.Dispose();
                _idle = timer = new CancellationTokenSource();
            }
        }

        if (grace <= TimeSpan.Zero)
        {
            Stop("idle");
            return;
        }

        var token = timer!.Token;
        _ = Task.Delay(grace, token).ContinueWith(
            t => { if (!t.IsCanceled) Stop("idle"); },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>取消这个会话（宽限到点 / 被新窗口取代 / 服务停止）。幂等。</summary>
    /// <param name="reason">取消原因，用于把失败分类回给调用方。</param>
    public void Stop(string reason)
    {
        FfmpegProcessHandle? process;
        CancellationTokenSource? idle;
        lock (_lock)
        {
            if (_finished || _closed) return;
            _stopReason ??= reason;
            idle = _idle;
            _idle = null;
            process = _process;
        }

        // 一定不能在锁内 Cancel：取消会同步触发进程句柄的注册回调（强杀进程），
        // 而流水线随时可能在等这把锁。
        idle?.Cancel();
        idle?.Dispose();
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已结束并释放
        }
        process?.Kill();
    }

    /// <summary>取消并等流水线收尾（换窗口时用：旧会话必须先彻底停下，再让新会话写同名文件）。</summary>
    /// <param name="reason">取消原因。</param>
    public async Task StopAsync(string reason)
    {
        Stop(reason);

        var pipeline = _pipeline;
        if (pipeline is null)
        {
            // 从没启动过：直接释放，省掉一个悬空的 CTS。
            Close();
            return;
        }

        try
        {
            await pipeline.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 超时或异常都不阻塞调用方：进程已经杀掉，staging 由流水线自己清。
        }
    }

    /// <summary>
    /// 等第 <paramref name="index"/> 片写完并读出来。
    /// <para>
    /// 命中「已经搬进缓存」的片立即返回；还在编就挂起等下一次进度通知；
    /// 会话先结束了（被取消 / 进程提前退出）则返回带原因的失败，由服务决定是否换个会话重试。
    /// </para>
    /// </summary>
    public async Task<VideoSegmentResult> WaitAsync(int index, CancellationToken ct)
    {
        while (true)
        {
            Task? signal = null;
            var ready = false;
            string? reason = null;
            lock (_lock)
            {
                ready = index <= _producedThrough;
                if (ready)
                {
                    // 已经搬好了，下面直接读
                }
                else if (_finished)
                {
                    reason = _stopReason;
                }
                else
                {
                    signal = _progress.Task;
                }
            }

            if (reason is not null) return Failed(reason);
            if (ready) break;

            try
            {
                await signal!.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return new VideoSegmentResult(false, "canceled", null);
            }
        }

        try
        {
            var data = await File.ReadAllBytesAsync(SegmentPath(index), ct).ConfigureAwait(false);
            return data.Length == 0
                ? new VideoSegmentResult(false, "encode-failed", null)
                : new VideoSegmentResult(true, null, data);
        }
        catch (OperationCanceledException)
        {
            return new VideoSegmentResult(false, "canceled", null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 刚搬过去就被缓存清理删掉（极少见，且只在换窗口的空窗期）：让调用方重试一次。
            return new VideoSegmentResult(false, "evicted", null);
        }
    }

    // ---- 编码流水线 ----

    private async Task RunAsync()
    {
        var ct = _cts.Token;
        try
        {
            // 会话级超时：卡死的 ffmpeg 不能一直占着并发槽。
            _cts.CancelAfter(SessionTimeout());

            if (ct.IsCancellationRequested)
            {
                Finish(StopReasonOr("canceled"));
                return;
            }

            if (!await _owner.TryAcquireSlotAsync(ct).ConfigureAwait(false))
            {
                Finish(ct.IsCancellationRequested ? StopReasonOr("canceled") : "busy");
                return;
            }

            try
            {
                await EncodeAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _owner.ReleaseSlot();
            }
        }
        catch (OperationCanceledException)
        {
            Finish(StopReasonOr("canceled"));
        }
        catch (Exception ex)
        {
            _owner.Log.LogWarning(ex,
                "transcode: session crashed key={Key} first={First} last={Last}",
                _plan.CacheKey, FirstIndex, LastIndex);
            Finish("encode-failed");
        }
        finally
        {
            _owner.Forget(this);
            CleanupStaging();
            Close();
        }
    }

    private async Task EncodeAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(_finalDirectory);
        Directory.CreateDirectory(_stagingDirectory);

        var arguments = VideoTranscodeService.BuildSessionArguments(_plan, FirstIndex, LastIndex, _stagingDirectory);
        using var process = _owner.Runner.Start(_plan.FfmpegExecutable, arguments, SessionTimeout(), ct);
        if (!process.Started)
        {
            _owner.Log.LogWarning(
                "transcode: session start failed key={Key} first={First} detail={Detail}",
                _plan.CacheKey, FirstIndex, process.StartError);
            Finish("encode-failed");
            return;
        }

        _process = process;
        try
        {
            while (true)
            {
                if (process.ExitTask.IsCompleted)
                {
                    var code = process.ExitTask.IsCompletedSuccessfully ? process.ExitTask.Result : -1;
                    // 正常退出说明所有分片都关闭了，剩下的文件可以整批搬；异常退出只搬列表里确认写好的。
                    MoveReady(flushAll: code == 0);
                    if (code != 0)
                    {
                        if (!ct.IsCancellationRequested) _owner.FallbackToSoftware(_plan);
                        _owner.Log.LogWarning(
                            "transcode: session exit={Exit} key={Key} first={First} detail={Detail}",
                            code, _plan.CacheKey, FirstIndex, Shorten(process.StandardError));
                    }
                    Finish(code == 0
                        ? (ProducedThrough >= LastIndex ? "completed" : "encode-failed")
                        : (process.TimedOut || ct.IsCancellationRequested ? StopReasonOr("timeout") : "encode-failed"));
                    return;
                }

                MoveReady(flushAll: false);
                try
                {
                    await Task.Delay(PollInterval, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            _process = null;
        }

        // 取消路径：进程正在被杀。等它真的退出再收尾，否则删 staging 时它还在写。
        await process.ExitTask.ConfigureAwait(false);
        MoveReady(flushAll: false);
        Finish(StopReasonOr("canceled"));
    }

    /// <summary>
    /// 把「写完的分片」从 staging 搬进缓存目录。
    /// </summary>
    /// <param name="flushAll">
    /// true 表示进程已正常退出，staging 里的 <c>seg-*.ts</c> 全部是完整文件，可以整批搬；
    /// false 时只搬 <c>list.csv</c> 里确认过的（异常退出 / 正在写时不能信「文件存在」）。
    /// </param>
    private void MoveReady(bool flushAll)
    {
        if (!Directory.Exists(_stagingDirectory)) return;

        IEnumerable<string> names;
        if (flushAll)
        {
            names = Directory.EnumerateFiles(_stagingDirectory, SegmentPattern)
                .Select(file => Path.GetFileName(file) ?? string.Empty);
        }
        else
        {
            names = SegmentList.Parse(ReadList()).Select(index => $"seg-{index}.ts");
        }

        foreach (var name in names)
        {
            if (string.IsNullOrEmpty(name)) continue;
            if (!TryParseIndex(name, out var index)) continue;
            if (index < FirstIndex || index > LastIndex) continue;
            if (index <= ProducedThrough) continue;

            var source = Path.Combine(_stagingDirectory, name);
            var target = SegmentPath(index);
            try
            {
                if (!File.Exists(source)) continue;
                File.Move(source, target, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 还开着 / 刚被别的会话搬走：下一轮再看。
                continue;
            }

            MarkProduced(index);
        }
    }

    private string? ReadList()
    {
        try
        {
            using var stream = new FileStream(
                _listFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 还没生成 / 正在被重写：这一轮先当作没有新分片。
            return null;
        }
    }

    private static bool TryParseIndex(string name, out int index)
    {
        index = -1;
        if (!name.StartsWith("seg-", StringComparison.OrdinalIgnoreCase)) return false;
        if (!name.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)) return false;
        var digits = name[4..^3];
        return int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out index);
    }

    private string SegmentPath(int index) => Path.Combine(_finalDirectory, $"seg-{index}.ts");

    private void MarkProduced(int index)
    {
        lock (_lock)
        {
            if (index <= _producedThrough) return;
            _producedThrough = index;
            SignalLocked();
        }
    }

    private void Finish(string reason)
    {
        lock (_lock)
        {
            if (_finished) return;
            _stopReason ??= reason;
            _finished = true;
            SignalLocked();
        }
    }

    /// <summary>换一个进度信号，叫醒所有等待者（它们会重新检查进度或结束状态）。</summary>
    private void SignalLocked()
    {
        var previous = _progress;
        _progress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        previous.TrySetResult();
    }

    private string StopReasonOr(string fallback)
    {
        lock (_lock) return _stopReason ?? fallback;
    }

    private static VideoSegmentResult Failed(string? reason) => reason switch
    {
        "busy" => new VideoSegmentResult(false, "busy", null),
        "timeout" => new VideoSegmentResult(false, "timeout", null),
        "encode-failed" => new VideoSegmentResult(false, "encode-failed", null),
        _ => new VideoSegmentResult(false, "canceled", null),
    };

    private TimeSpan SessionTimeout()
        => TimeSpan.FromSeconds(Math.Min(900, Math.Max(120, Window * HlsLayout.DefaultSegmentSeconds * 10)));

    private void CleanupStaging()
    {
        try
        {
            if (Directory.Exists(_stagingDirectory)) Directory.Delete(_stagingDirectory, recursive: true);
        }
        catch (Exception ex)
        {
            _owner.Log.LogDebug(ex, "transcode: staging cleanup failed dir={Dir}", _stagingDirectory);
        }
    }

    private void Close()
    {
        lock (_lock)
        {
            if (_closed) return;
            _closed = true;
            _idle?.Dispose();
            _idle = null;
            // 万一还有等待者挂在旧的进度信号上，这里叫醒它们去看 _finished。
            _progress.TrySetResult();
            try
            {
                _cts.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // 已经释放过
            }
        }
    }

    private static string Shorten(string text)
        => string.IsNullOrEmpty(text) ? string.Empty
            : text.Length <= 400 ? text.Trim()
            : text[^400..].Trim();
}
