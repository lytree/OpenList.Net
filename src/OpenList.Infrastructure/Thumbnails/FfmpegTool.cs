using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace OpenList.Infrastructure.Thumbnails;

/// <summary>一次 ffmpeg 调用的结果。</summary>
/// <param name="ExitCode">进程退出码；超时被杀或启动失败时为 -1。</param>
/// <param name="StandardOutput">stdout 的尾部（最多 4KB）。ffmpeg 把 <c>-version</c> / <c>-encoders</c> 输出到 stdout。</param>
/// <param name="StandardError">stderr 全文的尾部（最多 4KB），失败时用于定位原因。</param>
/// <param name="TimedOut">是否因为超过超时被强杀。</param>
/// <param name="Started">进程是否成功启动（false 表示找不到可执行文件 / 无执行权限）。</param>
public sealed record FfmpegRunResult(int ExitCode, string StandardOutput, string StandardError, bool TimedOut, bool Started)
{
    /// <summary>是否成功（正常退出且没超时）。</summary>
    public bool Success => Started && !TimedOut && ExitCode == 0;
}

/// <summary>
/// ffmpeg 子进程执行器：拼参数、抓 stderr、超时强杀、登记在跑的进程。
/// <para>
/// 设计对齐 Jellyfin 的进程治理（见 <c>docs/thumbnail-service-plan.md</c> §6.5 的修订记录）：
/// </para>
/// <list type="bullets">
/// <item>用 <see cref="ProcessStartInfo.ArgumentList"/> 逐个传参，<b>绝不</b>拼字符串 ——
/// <c>-vf scale=320:320:force_original_aspect_ratio=increase,crop=...</c> 里的空白与冒号
/// 会被子进程按空格拆开，FFmpeg 报「Unable to choose an output format」且退出码 -22，
/// 全程零日志（Jellyfin #18322 踩过的坑）。</item>
/// <item>stderr 一直读到进程结束，失败时把尾部记进日志 —— 压掉 stderr（<c>-v quiet</c>）
/// 是「缩略图不生成但查不出原因」的头号来源。</item>
/// <item>超时一律 <c>Kill(entireProcessTree: true)</c>：畸形文件会让 FFmpeg 无限 seek。</item>
/// <item>所有在跑的进程登记在案，进程退出时统一清理，避免容器重启留下孤儿。</item>
/// </list>
/// </summary>
public sealed class FfmpegProcessRunner : IDisposable
{
    /// <summary>stderr 只保留尾部：正常情况几行为空，失败时关键信息都在最后。</summary>
    private const int MaxStderrChars = 4096;

    private readonly ILogger<FfmpegProcessRunner> _log;
    private readonly ConcurrentDictionary<int, Process> _running = new();

    /// <summary>创建执行器。</summary>
    public FfmpegProcessRunner(ILogger<FfmpegProcessRunner> log) => _log = log;

    /// <summary>
    /// 运行一次 ffmpeg。
    /// </summary>
    /// <param name="exe">可执行文件（绝对路径或 PATH 中的名字）。</param>
    /// <param name="arguments">参数列表（不含可执行文件本身）。</param>
    /// <param name="timeout">超时；到点强杀整棵进程树。</param>
    /// <param name="ct">取消令牌；取消同样强杀。</param>
    /// <param name="maxOutputChars">stdout 最多保留多少字符（默认 4KB；ffprobe JSON 需要调大）。</param>
    public async Task<FfmpegRunResult> RunAsync(
        string exe,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct,
        int maxOutputChars = MaxStderrChars)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in arguments) psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start()) return new FfmpegRunResult(-1, string.Empty, "failed to start process", false, false);
        }
        catch (Exception ex)
        {
            // 最常见：ffmpeg 不在 PATH / 路径写错 / 没有执行权限。
            return new FfmpegRunResult(-1, string.Empty, ex.Message, false, false);
        }

        _running[process.Id] = process;
        try
        {
            // stdout 必须被读掉，否则管道缓冲区写满会让子进程阻塞（经典死锁）。
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                KillTree(process);
                var partial = await SafeAwait(stderrTask).ConfigureAwait(false);
                return new FfmpegRunResult(-1, string.Empty, Tail(partial), !ct.IsCancellationRequested, true);
            }

            var stdout = await SafeAwait(stdoutTask).ConfigureAwait(false);
            var stderr = await SafeAwait(stderrTask).ConfigureAwait(false);
            return new FfmpegRunResult(process.ExitCode, Tail(stdout, maxOutputChars), Tail(stderr), false, true);
        }
        finally
        {
            _running.TryRemove(process.Id, out _);
        }
    }

    /// <summary>
    /// 运行一次 ffmpeg，把 <b>stdout 原样流式写入</b> <paramref name="output"/>（用于无损转封装 / 仅音频转码的边编边播）。
    /// <para>
    /// 与 <see cref="RunToFileAsync"/> 的区别是输出直接进 HTTP 响应流；客户端断开（<paramref name="ct"/> 取消）或超时会
    /// 立即强杀进程树。stderr 仍按文本收集尾部，便于失败归因。
    /// </para>
    /// </summary>
    /// <param name="exe">可执行文件。</param>
    /// <param name="arguments">参数列表（不含可执行文件本身）。</param>
    /// <param name="output">stdout 的消费目标（通常是 HTTP 响应体）。</param>
    /// <param name="timeout">超时；到点强杀整棵进程树。</param>
    /// <param name="ct">取消令牌；取消同样强杀。</param>
    public async Task<FfmpegRunResult> StreamAsync(
        string exe,
        IReadOnlyList<string> arguments,
        Stream output,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in arguments) psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start()) return new FfmpegRunResult(-1, string.Empty, "failed to start process", false, false);
        }
        catch (Exception ex)
        {
            return new FfmpegRunResult(-1, string.Empty, ex.Message, false, false);
        }

        _running[process.Id] = process;
        try
        {
            var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            try
            {
                await process.StandardOutput.BaseStream
                    .CopyToAsync(output, 81920, timeoutCts.Token)
                    .ConfigureAwait(false);
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (Exception) when (ct.IsCancellationRequested || timeoutCts.IsCancellationRequested)
            {
                KillTree(process);
                return new FfmpegRunResult(-1, string.Empty, Tail(await SafeAwait(stderrTask).ConfigureAwait(false)),
                    !ct.IsCancellationRequested, true);
            }
            catch (IOException)
            {
                // 客户端提前断开 / 管道被关：杀掉进程即可，不当作转码失败。
                KillTree(process);
                return new FfmpegRunResult(-1, string.Empty, string.Empty, false, true);
            }

            var stderr = await SafeAwait(stderrTask).ConfigureAwait(false);
            var code = process.HasExited ? process.ExitCode : -1;
            return new FfmpegRunResult(code, string.Empty, Tail(stderr), false, true);
        }
        finally
        {
            _running.TryRemove(process.Id, out _);
        }
    }

    /// <summary>
    /// 运行一次 ffmpeg，把 <b>stdout 原样写入</b> <paramref name="outputFile"/>。
    /// <para>
    /// 转码产物是二进制（mpegts 分片），不能走 <see cref="RunAsync"/> 的文本读取 ——
    /// 那条路径会按 UTF-8 解码并截断到 4KB。stderr 仍按文本收集，失败时用于归因。
    /// </para>
    /// </summary>
    /// <param name="exe">可执行文件。</param>
    /// <param name="arguments">参数列表（不含可执行文件本身）。</param>
    /// <param name="outputFile">stdout 的落盘位置（已存在的文件会被覆盖）。</param>
    /// <param name="timeout">超时；到点强杀整棵进程树。</param>
    /// <param name="ct">取消令牌；取消同样强杀。</param>
    public async Task<FfmpegRunResult> RunToFileAsync(
        string exe,
        IReadOnlyList<string> arguments,
        string outputFile,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in arguments) psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start()) return new FfmpegRunResult(-1, string.Empty, "failed to start process", false, false);
        }
        catch (Exception ex)
        {
            return new FfmpegRunResult(-1, string.Empty, ex.Message, false, false);
        }

        _running[process.Id] = process;
        try
        {
            await using var file = new FileStream(
                outputFile, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            var copyTask = process.StandardOutput.BaseStream.CopyToAsync(file, ct);
            var stderrTask = process.StandardError.ReadToEndAsync(ct);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                KillTree(process);
                var partial = await SafeAwait(stderrTask).ConfigureAwait(false);
                return new FfmpegRunResult(-1, string.Empty, Tail(partial), !ct.IsCancellationRequested, true);
            }

            await SafeAwait(copyTask).ConfigureAwait(false);
            var stderr = await SafeAwait(stderrTask).ConfigureAwait(false);
            return new FfmpegRunResult(process.ExitCode, string.Empty, Tail(stderr), false, true);
        }
        finally
        {
            _running.TryRemove(process.Id, out _);
        }
    }

    /// <summary>
    /// 启动一个<b>长跑</b>的 ffmpeg 并立刻返回句柄：调用方可以边等边取产物，也可以随时 <see cref="FfmpegProcessHandle.Kill"/>。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="RunAsync"/> / <see cref="RunToFileAsync"/> 的差别只在「不等进程结束就返回」。
    /// 分片会话必须这样跑：一次进程连续编出多个分片，产物要一片一片取走，
    /// 而进程本身只有在窗口编完、没人再看、或服务停止时才结束。
    /// 超时与外部取消都由句柄自己执行（强杀整棵进程树），进程同样登记在案，服务停止时统一清掉。
    /// </remarks>
    /// <param name="exe">可执行文件（绝对路径或 PATH 中的名字）。</param>
    /// <param name="arguments">参数列表（不含可执行文件本身）。</param>
    /// <param name="timeout">超时；到点强杀整棵进程树。</param>
    /// <param name="ct">取消令牌；取消同样强杀。</param>
    public FfmpegProcessHandle Start(
        string exe,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = false,
            // segment muxer 自己写文件，stdout 没有内容；不挂管道就不会有「没人读→写满→子进程阻塞」的风险。
            RedirectStandardOutput = false,
            RedirectStandardError = true,
        };
        foreach (var arg in arguments) psi.ArgumentList.Add(arg);

        var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
            {
                process.Dispose();
                return FfmpegProcessHandle.NotStarted("failed to start process");
            }
        }
        catch (Exception ex)
        {
            process.Dispose();
            return FfmpegProcessHandle.NotStarted(ex.Message);
        }

        _running[process.Id] = process;
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        var handle = new FfmpegProcessHandle(this, process, stderr, timeout, ct);
        handle.Watch();
        return handle;
    }

    /// <summary>进程退出后从登记表里摘掉。</summary>
    internal void Untrack(int pid) => _running.TryRemove(pid, out _);

    internal async Task<bool> PipeAsync(string exe, IEnumerable<string> args, Stream destination, CancellationToken ct)
    {
        var start = new ProcessStartInfo(exe) { CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start);
        if (process is null) return false;
        _running[process.Id] = process;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromHours(6));
        using var registration = timeout.Token.Register(() => KillTree(process));
        try
        {
            var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            await process.StandardOutput.BaseStream.CopyToAsync(destination, timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            await drain;
            return process.ExitCode == 0;
        }
        finally
        {
            if (!process.HasExited) KillTree(process);
            _running.TryRemove(process.Id, out _);
        }
    }

    /// <summary>Decode an already authorized bounded byte snapshot via stdin.
    /// Callers pin the demuxer and protocol whitelist; no file or URL is supplied.</summary>
    public async Task<byte[]?> RunBoundedPipeAsync(string exe,IReadOnlyList<string> args,byte[] input,int maxOutputBytes,
        TimeSpan timeout,CancellationToken ct)
    {
        using var source=new MemoryStream(input,writable:false);
        return await RunBoundedPipeAsync(exe,args,source,input.LongLength,maxOutputBytes,timeout,ct);
    }

    // Caller supplies an independently verified, private seekable snapshot.
    // Never passes a source filename to ffmpeg; input and output budgets are independent.
    public async Task<byte[]?> RunBoundedPipeAsync(string exe,IReadOnlyList<string> args,Stream input,long maxInputBytes,
        int maxOutputBytes,TimeSpan timeout,CancellationToken ct)
    {
        if(!input.CanRead||!input.CanSeek||maxInputBytes<=0||maxOutputBytes<=0||ct.IsCancellationRequested)return null;
        long expected;
        try{expected=input.Length-input.Position;}catch{return null;}
        if(expected<=0||expected>maxInputBytes)return null;
        var start=new ProcessStartInfo(exe){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,
            RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(var arg in args)start.ArgumentList.Add(arg);
        using var process=new Process{StartInfo=start};
        try{if(!process.Start())return null;}
        catch{return null;}
        _running[process.Id]=process;
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        using var registration=deadline.Token.Register(()=>KillTree(process));
        try
        {
            async Task WriteInput()
            {
                try
                {
                    var buffer=System.Buffers.ArrayPool<byte>.Shared.Rent(128*1024);
                    try
                    {
                        long remaining=expected;
                        while(remaining>0)
                        {
                            int n=await input.ReadAsync(buffer.AsMemory(0,(int)Math.Min(remaining,128*1024)),deadline.Token);
                            if(n<=0)throw new IOException("pipe input ended early");
                            await process.StandardInput.BaseStream.WriteAsync(buffer.AsMemory(0,n),deadline.Token);
                            remaining-=n;
                        }
                        if(await input.ReadAsync(buffer.AsMemory(0,1),deadline.Token)!=0)
                            throw new IOException("pipe input changed or exceeds budget");
                        process.StandardInput.Close();
                    }
                    finally{System.Buffers.ArrayPool<byte>.Shared.Return(buffer,clearArray:true);}
                }
                catch{KillTree(process);throw;}
            }
            async Task<byte[]> ReadOutput()
            {
                try
                {
                    using var ms=new MemoryStream();
                    byte[] buffer=new byte[32*1024];
                    int n;
                    while((n=await process.StandardOutput.BaseStream.ReadAsync(buffer,deadline.Token))!=0)
                    {
                        if(ms.Length+n>maxOutputBytes)throw new IOException("pipe output exceeds budget");
                        ms.Write(buffer,0,n);
                    }
                    return ms.ToArray();
                }
                catch{KillTree(process);throw;}
            }
            var write=WriteInput();var read=ReadOutput();
            var drain=process.StandardError.BaseStream.CopyToAsync(Stream.Null,deadline.Token);
            var wait=process.WaitForExitAsync(deadline.Token);
            await Task.WhenAll(write,read,drain,wait);
            return !deadline.IsCancellationRequested&&process.ExitCode==0?await read:null;
        }
        catch(Exception ex) when(ex is not OutOfMemoryException){return null;}
        finally
        {
            KillTree(process);
            _running.TryRemove(process.Id,out _);
        }
    }

    internal static void KillTree(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch
        {
            // 竞态：判活的瞬间进程自己退了，或已经没有权限 —— 都不需要处理。
        }
    }

    private static async Task<string> SafeAwait(Task<string> task)
    {
        try { return await task.ConfigureAwait(false); }
        catch { return string.Empty; }
    }

    private static async Task SafeAwait(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch { /* 进程被杀时读端会同步断开，忽略即可 */ }
    }

    internal static string Tail(string text) => Tail(text, MaxStderrChars);

    internal static string Tail(string text, int maxChars)
        => string.IsNullOrEmpty(text) ? string.Empty
            : text.Length <= maxChars ? text
            : text[^maxChars..];

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var pair in _running)
        {
            _log.LogDebug("thumbnail: killing leftover ffmpeg pid={Pid}", pair.Key);
            KillTree(pair.Value);
        }
        _running.Clear();
    }
}

/// <summary>
/// 一个已启动、尚未结束的 ffmpeg 进程（<see cref="FfmpegProcessRunner.Start"/> 的返回值）。
/// <para>
/// 生命周期刻意不做「等它结束」：连续编码会话要一边跑一边把写完的分片取走，
/// 所以调用方只在 <see cref="ExitTask"/> 上等，超时与取消由句柄自己强杀整棵进程树。
/// </para>
/// </summary>
public sealed class FfmpegProcessHandle : IDisposable
{
    private readonly FfmpegProcessRunner? _runner;
    private readonly Process? _process;
    private readonly Task<string>? _stderr;
    private readonly TimeSpan _timeout;
    private readonly CancellationToken _external;
    private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string? _startError;
    private int _timedOut;

    private FfmpegProcessHandle(string startError) => _startError = startError;

    internal FfmpegProcessHandle(
        FfmpegProcessRunner runner,
        Process process,
        Task<string> stderr,
        TimeSpan timeout,
        CancellationToken external)
    {
        _runner = runner;
        _process = process;
        _stderr = stderr;
        _timeout = timeout;
        _external = external;
    }

    /// <summary>进程是否成功启动（false 表示找不到可执行文件 / 无执行权限 / 启动即失败）。</summary>
    public bool Started => _process is not null;

    /// <summary>启动失败的原因（仅在 <see cref="Started"/> 为 false 时有值）。</summary>
    public string StartError => _startError ?? "failed to start process";

    /// <summary>进程退出（或被强杀）时完成，值是退出码；被杀时为 -1。</summary>
    public Task<int> ExitTask => _exit.Task;

    /// <summary>是否因为超过 <c>timeout</c> 被强杀（外部取消不算超时）。</summary>
    public bool TimedOut => Volatile.Read(ref _timedOut) != 0;

    /// <summary>stderr 的尾部（最多 4KB）；进程还在跑时为空。</summary>
    public string StandardError
        => _stderr is { IsCompletedSuccessfully: true } ? FfmpegProcessRunner.Tail(_stderr.Result) : string.Empty;

    /// <summary>强杀整棵进程树；幂等，进程已退出时静默忽略。</summary>
    public void Kill()
    {
        if (_process is null) return;
        try
        {
            if (!_process.HasExited) FfmpegProcessRunner.KillTree(_process);
        }
        catch (Exception)
        {
            // 判活的瞬间进程自己退了 / 句柄已释放：都不需要处理。
        }
    }

    internal static FfmpegProcessHandle NotStarted(string error)
    {
        var handle = new FfmpegProcessHandle(error);
        handle._exit.TrySetResult(-1);
        return handle;
    }

    /// <summary>启动后台观察者：超时、取消、退出三个事件都在这里收敛。</summary>
    internal void Watch() => _ = WatchAsync();

    private async Task WatchAsync()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_external);
        cts.CancelAfter(_timeout);
        using var registration = cts.Token.Register(() =>
        {
            if (!_external.IsCancellationRequested) Volatile.Write(ref _timedOut, 1);
            Kill();
        });

        try
        {
            await _process!.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 进程句柄已释放 / 被杀：退出码下面统一兜底为 -1。
        }

        var code = -1;
        try
        {
            if (_process!.HasExited) code = _process.ExitCode;
        }
        catch (Exception)
        {
            // 同上
        }

        try
        {
            await _stderr!.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // stderr 读不完不影响退出码
        }

        try
        {
            _runner?.Untrack(_process!.Id);
        }
        catch (Exception)
        {
            // Id 在进程释放后不可用，忽略。
        }

        try
        {
            _process!.Dispose();
        }
        catch (Exception)
        {
            // 忽略
        }

        _exit.TrySetResult(code);
    }

    /// <summary>只需要「别留下孤儿进程」：真正的清理在 <see cref="WatchAsync"/> 里做。</summary>
    public void Dispose() => Kill();
}

/// <summary>
/// ffmpeg / ffprobe 的定位与能力探测。
/// <para>
/// 查找顺序对齐 Jellyfin <c>MediaEncoder.SetFFmpegPath()</c> 的三级回退，但把「配置」换成
/// 本项目的设置项（没有 encoding.xml）：
/// </para>
/// <list type="number">
/// <item>设置项 <c>thumb_ffmpeg_path</c>（管理员显式指定，最高优先级）；</item>
/// <item>环境变量 <c>OPENLIST_FFMPEG</c>（Docker 镜像里用 <c>ENV</c> 指定，免配界面）；</item>
/// <item>字面量 <c>ffmpeg</c>，交给系统 PATH 解析。</item>
/// </list>
/// <para>
/// ffprobe 不单独搜，直接把路径里的文件名换掉（<c>ffmpeg.exe</c> → <c>ffprobe.exe</c>）；
/// 找不到就退化为「按百分比定位时用固定秒数」。
/// </para>
/// <para>
/// 探测结果带缓存：成功缓存 10 分钟，失败缓存 1 分钟。否则每个缩略图请求都要先 fork 一个
/// <c>ffmpeg -version</c>，比生成本身还贵。
/// </para>
/// </summary>
public sealed class FfmpegTool
{
    /// <summary>环境变量名（Docker / 桌面版打包用）。</summary>
    public const string EnvironmentVariable = "OPENLIST_FFMPEG";

    private static readonly Regex VersionRegex = new(@"ffmpeg version (\S+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan SuccessTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan FailureTtl = TimeSpan.FromMinutes(1);

    private readonly FfmpegProcessRunner _runner;
    private readonly ILogger<FfmpegTool> _log;
    private readonly SemaphoreSlim _probeGate = new(1, 1);
    private ProbeResult? _cached;

    /// <summary>创建定位器。</summary>
    public FfmpegTool(FfmpegProcessRunner runner, ILogger<FfmpegTool> log)
    {
        _runner = runner;
        _log = log;
    }

    /// <summary>
    /// 解析可用的 ffmpeg；不存在或不可执行时返回 <c>null</c>。
    /// </summary>
    /// <param name="configuredPath">设置项 <c>thumb_ffmpeg_path</c> 的值（可空）。</param>
    /// <param name="ct">取消令牌。</param>
    public async Task<FfmpegInfo?> ResolveAsync(string? configuredPath, CancellationToken ct)
    {
        var candidate = PickCandidate(configuredPath);
        var cached = _cached;
        if (cached is not null && cached.Executable == candidate && cached.ExpireAt > DateTimeOffset.UtcNow)
            return cached.Info;

        await _probeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            cached = _cached;
            if (cached is not null && cached.Executable == candidate && cached.ExpireAt > DateTimeOffset.UtcNow)
                return cached.Info;

            var info = await ProbeAsync(candidate, ct).ConfigureAwait(false);
            _cached = new ProbeResult(candidate, info, DateTimeOffset.UtcNow + (info is null ? FailureTtl : SuccessTtl));
            if (info is null)
                _log.LogInformation("thumbnail: ffmpeg not available (candidate={Candidate})", candidate);
            else
                _log.LogInformation("thumbnail: ffmpeg {Version} at {Executable} (webp={Webp})",
                    info.Version, info.Executable, info.SupportsWebp);
            return info;
        }
        finally
        {
            _probeGate.Release();
        }
    }

    /// <summary>候选路径：设置项 → 环境变量 → PATH 里的 <c>ffmpeg</c>。</summary>
    private static string PickCandidate(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath)) return configuredPath.Trim();
        var fromEnv = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fromEnv)) return fromEnv.Trim();
        return OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
    }

    private async Task<FfmpegInfo?> ProbeAsync(string candidate, CancellationToken ct)
    {
        var version = await _runner.RunAsync(candidate, new[] { "-hide_banner", "-nostdin", "-version" }, ProbeTimeout, ct)
            .ConfigureAwait(false);
        if (!version.Success)
        {
            if (version.Started)
                _log.LogWarning("thumbnail: ffmpeg -version failed (exit={Exit}) {Stderr}", version.ExitCode, Shorten(version.StandardError));
            return null;
        }

        var match = VersionRegex.Match(version.StandardOutput);
        var build = match.Success ? match.Groups[1].Value : "unknown";

        // libwebp 是否可用决定 fmt=webp 能不能落，落不了就退化 jpeg（一次探测，不靠版本号猜）。
        var encoders = await _runner.RunAsync(candidate, new[] { "-hide_banner", "-nostdin", "-encoders" }, ProbeTimeout, ct)
            .ConfigureAwait(false);
        var supportsWebp = encoders.Success && encoders.StandardOutput.Contains("libwebp", StringComparison.OrdinalIgnoreCase);

        return new FfmpegInfo(candidate, SiblingProbe(candidate), build, supportsWebp);
    }

    /// <summary>ffprobe 用同一目录下的同名可执行文件；找不到就返回 null（调用方退化）。</summary>
    private static string? SiblingProbe(string ffmpeg)
    {
        try
        {
            var dir = Path.GetDirectoryName(ffmpeg);
            var name = Path.GetFileNameWithoutExtension(ffmpeg);
            var ext = Path.GetExtension(ffmpeg);
            if (name.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase))
                name = "ffprobe";
            var probe = string.IsNullOrEmpty(dir) ? name + ext : Path.Combine(dir, name + ext);
            return File.Exists(probe) || string.IsNullOrEmpty(dir) ? probe : null;
        }
        catch { return null; }
    }

    private static string Shorten(string text)
        => string.IsNullOrEmpty(text) ? string.Empty
            : text.Length <= 400 ? text.Trim()
            : text[^400..].Trim();

    private sealed record ProbeResult(string Executable, FfmpegInfo? Info, DateTimeOffset ExpireAt);
}

/// <summary>探测到的 ffmpeg 信息。</summary>
/// <param name="Executable">可执行文件路径或名字。</param>
/// <param name="ProbeExecutable">ffprobe 路径；为空表示不可用。</param>
/// <param name="Version">版本串（<c>-version</c> 输出里的第一个 token）。</param>
/// <param name="SupportsWebp">是否带 <c>libwebp</c> 编码器。</param>
public sealed record FfmpegInfo(string Executable, string? ProbeExecutable, string Version, bool SupportsWebp);
