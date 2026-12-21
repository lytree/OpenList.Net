using System.Diagnostics;
using System.Reflection;
using OpenList.Desktop.Localization;

namespace OpenList.Desktop.Services;

/// <summary>核心服务状态。</summary>
public enum CoreStatus
{
    Stopped,
    Starting,
    Running,
    Stopping,
}

/// <summary>
/// 核心状态变更通知。只带文案 key 与参数，由 UI 层按当前语言渲染，
/// 这样服务层不必关心本地化，语言切换后新通知也自动是新语言。
/// </summary>
public sealed record CoreNotice(string TitleKey, string BodyKey, object?[] BodyArgs, bool IsError);

/// <summary>
/// OpenList 核心子进程管理（对标 OpenList-Desktop 的"服务管理"功能）：
/// 启动 / 停止 / 重启 OpenList.Server 进程，采集其 stdout/stderr 到日志总线，
/// 通过 GET /ping 探活并跟踪运行时长。端口通过 OpenList__Scheme__HttpPort
/// 环境变量覆盖核心默认配置（核心端支持 OpenList__ 前缀的环境变量覆盖）。
///
/// <para><b>崩溃自愈</b>：核心若<b>非本端主动停止</b>而退出，会按指数退避自动重启，
/// 连续失败到 <see cref="MaxRestartAttempts"/> 次后放弃并通知用户（见 <see cref="Notice"/>）。</para>
/// </summary>
public sealed class OpenListCoreService : IDisposable
{
    /// <summary>连续自动重启次数上限，超过即放弃（避免无限崩溃循环）。</summary>
    public const int MaxRestartAttempts = 5;

    private readonly LogEventBus _log;
    private readonly AppSettings _settings;
    private readonly HttpClient _http;
    private Process? _process;
    private DateTimeOffset? _startedAt;
    private CoreStatus _status = CoreStatus.Stopped;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>本次退出是否由本端主动触发（用户停止 / 就绪超时放弃 / 退出程序）。</summary>
    private volatile bool _expectExit;

    /// <summary>用户显式要求保持停止（或程序正在退出），用于取消排队中的自动重启。</summary>
    private volatile bool _restartCancelled;

    private volatile bool _disposed;
    private int _restartAttempts;

    public event Action<CoreStatus>? StatusChanged;

    /// <summary>需要提示用户的状况（启动成功、意外退出、自动重启、放弃重启等）。</summary>
    public event Action<CoreNotice>? Notice;

    public CoreStatus Status
    {
        get => _status;
        private set
        {
            if (_status == value) return;
            _status = value;
            StatusChanged?.Invoke(value);
        }
    }

    public OpenListCoreService(AppSettings settings, LogEventBus log)
    {
        _settings = settings;
        _log = log;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
    }

    public string BaseUrl => $"http://127.0.0.1:{_settings.HttpPort}";

    /// <summary>核心子进程（供监控页采集 CPU/内存等）；未运行或已退出为 null。</summary>
    public Process? CurrentProcess => _process is { HasExited: false } p ? p : null;

    /// <summary>核心本次启动时间（监控运行时长用）。</summary>
    public DateTimeOffset? StartedAt => _startedAt;

    /// <summary>已连续自动重启的次数。</summary>
    public int RestartAttempts => _restartAttempts;

    public string? UptimeText
    {
        get
        {
            if (Status != CoreStatus.Running || _startedAt is null) return null;
            var t = DateTimeOffset.Now - _startedAt.Value;
            var clock = $"{t.Hours:00}:{t.Minutes:00}:{t.Seconds:00}";
            return t.Days > 0
                ? Localizer.Format("status.uptimeDays", t.Days, clock)
                : clock;
        }
    }

    /// <summary>核心 exe 是否已就绪可启动。</summary>
    public bool CanStart => Status == CoreStatus.Stopped && ResolveCorePath() is not null;

    /// <summary>编译期由 OpenList.Desktop.csproj 注入的 Server 输出程序集路径。</summary>
    private const string ServerPathMetadataKey = "OpenListServerPath";

    /// <summary>编译期注入的运维 CLI（openlist）输出程序集路径，用于执行数据库迁移等命令。</summary>
    private const string CliPathMetadataKey = "OpenListCliPath";

    /// <summary>环境变量覆盖核心路径，便于把桌面端指向任意构建产物调试。</summary>
    private const string ServerPathEnvVar = "OPENLIST_SERVER_PATH";

    /// <summary>
    /// 解析核心可执行文件路径，优先级：
    /// <list type="number">
    /// <item>设置里显式指定的 <see cref="AppSettings.CoreExePath"/></item>
    /// <item><c>OPENLIST_SERVER_PATH</c> 环境变量（调试/自定义覆盖）</item>
    /// <item>发布形态随桌面端一起分发的那一份（桌面 exe 同级 / bundle 根的 <c>server/</c> 子目录）</item>
    /// <item>编译期注入的 Server 输出路径 —— 开发态首选，无需再猜 TFM 目录</item>
    /// <item>扫描 Server 项目的 bin 目录兜底</item>
    /// </list>
    /// 分发包优先于编译期注入是关键：否则在开发机上运行发布产物时，会优先拉起
    /// 注入的 Debug 目录核心，而不是 bundle 内与之配套的那一份。
    /// </summary>
    public string? ResolveCorePath()
    {
        var configured = _settings.CoreExePath;
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            return configured;

        var fromEnv = Environment.GetEnvironmentVariable(ServerPathEnvVar);
        if (!string.IsNullOrWhiteSpace(fromEnv) && File.Exists(fromEnv))
            return fromEnv;

        // 发布形态：桌面 exe 同级 → bundle 根的 server/ 子目录
        var baseDir = AppContext.BaseDirectory;
        string[] bundled =
        [
            Path.Combine(baseDir, "OpenList.Server.exe"),
            Path.Combine(baseDir, "OpenList.Server"),
            Path.Combine(baseDir, "server", "OpenList.Server.exe"),
            Path.Combine(baseDir, "server", "OpenList.Server"),
        ];
        foreach (var c in bundled)
        {
            var full = Path.GetFullPath(c);
            if (File.Exists(full)) return full;
        }

        // 开发态：编译期注入的 Server 输出路径，转成同目录的 apphost
        var injected = ToLaunchablePath(CompileTimeServerPath());
        if (injected is not null) return injected;

        return ProbeProjectOutput("OpenList.Server", "OpenList.Server");
    }

    /// <summary>
    /// 解析运维 CLI（openlist）可执行文件路径，供数据库迁移等操作使用。
    /// 发布形态在桌面 exe 同级（bundle 根）或 cli/ 子目录；开发态取编译期注入的 Cli 输出。
    /// </summary>
    public string? ResolveCliPath()
    {
        var baseDir = AppContext.BaseDirectory;
        string[] bundled =
        [
            Path.Combine(baseDir, "openlist.exe"),
            Path.Combine(baseDir, "openlist"),
            Path.Combine(baseDir, "cli", "openlist.exe"),
            Path.Combine(baseDir, "cli", "openlist"),
        ];
        foreach (var c in bundled)
        {
            var full = Path.GetFullPath(c);
            if (File.Exists(full)) return full;
        }

        var injected = ToLaunchablePath(CompileTimeCliPath());
        if (injected is not null) return injected;

        return ProbeProjectOutput("OpenList.Cli", "openlist");
    }

    private static string? CompileTimeCliPath()
    {
        var value = typeof(OpenListCoreService).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == CliPathMetadataKey)?.Value;
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    /// <summary>读编译期注入的 Server 程序集路径；未注入（如旧构建产物）时返回 null。</summary>
    private static string? CompileTimeServerPath()
    {
        var value = typeof(OpenListCoreService).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == ServerPathMetadataKey)?.Value;
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    /// <summary>
    /// 把程序集路径（.../OpenList.Server.dll）转成可直接启动的形式：优先同目录的
    /// apphost（Windows 下 <c>.exe</c>、类 Unix 下裸文件名）；若构建时关掉了 apphost
    /// 则退回托管 <c>.dll</c>，由 <see cref="StartAsync"/> 用 <c>dotnet</c> 启动。
    /// 目录与文件都不存在时返回 null。
    /// </summary>
    private static string? ToLaunchablePath(string? assemblyPath)
    {
        if (string.IsNullOrWhiteSpace(assemblyPath)) return null;

        string full;
        try { full = Path.GetFullPath(assemblyPath); }
        catch { return null; }

        var dir = Path.GetDirectoryName(full);
        if (dir is null || !Directory.Exists(dir)) return null;

        var name = Path.GetFileNameWithoutExtension(full);
        foreach (var apphost in new[] { Path.Combine(dir, name + ".exe"), Path.Combine(dir, name) })
            if (File.Exists(apphost)) return apphost;

        return File.Exists(full) ? full : null;
    }

    /// <summary>
    /// 兜底探测：在 OpenList.Server 项目的 <c>bin/&lt;Configuration&gt;/&lt;tfm&gt;/</c> 下找核心。
    /// TFM 从目录结构读出来而不是写死，改 <c>TargetFramework</c> 后不用同步维护。
    /// 只对源码树内的开发态布局有效；发布形态下这些目录不存在，直接返回 null。
    /// </summary>
    private static string? ProbeProjectOutput(string projectDirName, string assemblyName)
    {
        // AppContext.BaseDirectory = <repo>/src/OpenList.Desktop/bin/<Config>/<tfm>/
        var baseDir = AppContext.BaseDirectory;
        var configuration = Path.GetFileName(Path.GetFullPath(Path.Combine(baseDir, "..")));
        var srcDir = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", ".."));
        var projectBin = Path.Combine(srcDir, projectDirName, "bin");
        if (!Directory.Exists(projectBin)) return null;

        // 当前构建配置优先，其次其余配置（Debug / Release）
        var configs = new List<string>();
        if (!string.IsNullOrWhiteSpace(configuration)) configs.Add(configuration);
        configs.AddRange(Directory.EnumerateDirectories(projectBin)
            .Select(Path.GetFileName)
            .Where(n => !string.IsNullOrWhiteSpace(n) && !configs.Contains(n, StringComparer.OrdinalIgnoreCase))
            .Select(n => n!));

        foreach (var config in configs)
        {
            var configRoot = Path.Combine(projectBin, config);
            if (!Directory.Exists(configRoot)) continue;

            foreach (var tfmDir in Directory.EnumerateDirectories(configRoot))
            {
                foreach (var probe in new[]
                         {
                             Path.Combine(tfmDir, assemblyName + ".exe"),
                             Path.Combine(tfmDir, assemblyName),
                         })
                {
                    if (File.Exists(probe)) return probe;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// 解析核心子进程的工作目录。这里之所以叫"数据目录"，是因为核心把工作目录当作
    /// content root：<c>appsettings.json</c> 从它下面读，<c>DBFile</c>/<c>TempDir</c> 这类
    /// 相对路径也相对它解析，所以数据实际落在 <c>&lt;工作目录&gt;/data/</c>。
    /// <para>
    /// 开发态下对齐到核心 exe 所在的构建输出目录，而不是桌面端自己的输出目录；好处是
    /// 核心能读到随构建产物一起发布的 <c>appsettings.json</c>，行为与"直接运行这个 exe"
    /// 完全一致，数据落在 <c>bin/&lt;Config&gt;/&lt;tfm&gt;/data/</c> 里并随 <c>dotnet clean</c>
    /// 一起清理，不会往源码树里写残留。
    /// </para>
    /// <para>
    /// 仅当实际要启动的核心确实来自源码树的构建输出时才对齐。发布形态一律沿用
    /// 桌面 exe 同级的 <c>data/</c>，避免已发布用户的数据被动搬家。
    /// </para>
    /// </summary>
    public string ResolveDataDir()
    {
        if (!string.IsNullOrWhiteSpace(_settings.DataDir))
        {
            Directory.CreateDirectory(_settings.DataDir);
            return _settings.DataDir;
        }

        var dir = DevAlignedWorkDir() ?? Path.Combine(AppContext.BaseDirectory, "data");
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// 开发态工作目录对齐：只有「编译期注入了 Server 输出路径」且「实际解析出的核心就位于
    /// 该输出目录」时，才返回核心 exe 所在目录；其余情况返回 null，交由
    /// <see cref="ResolveDataDir"/> 走发布形态的默认布局。
    /// </summary>
    private string? DevAlignedWorkDir()
    {
        var injectedDir = Path.GetDirectoryName(ToLaunchablePath(CompileTimeServerPath()));
        if (injectedDir is null) return null;

        var resolved = ResolveCorePath();
        if (string.IsNullOrWhiteSpace(resolved)) return null;

        string? resolvedDir;
        try { resolvedDir = Path.GetDirectoryName(Path.GetFullPath(resolved)); }
        catch { return null; }
        if (resolvedDir is null) return null;

        // 用 CoreExePath / OPENLIST_SERVER_PATH 指到别处时不对齐 —— 那种情况下
        // 数据跟着哪个副本走是用户的选择，不该由桌面端替他决定。
        if (!string.Equals(resolvedDir, injectedDir, StringComparison.OrdinalIgnoreCase))
            return null;

        return injectedDir;
    }

    public async Task StartAsync()
    {
        if (Status != CoreStatus.Stopped) return;
        await _gate.WaitAsync();
        try
        {
            if (Status != CoreStatus.Stopped) return;

            var exe = ResolveCorePath();
            if (exe is null)
            {
                _log.Error(LogSources.Core, Localizer.Get("dash.coreExeMissing"));
                Raise(LogSources.Core, "notify.startFailedTitle", "dash.coreExeMissing", [], isError: true);
                return;
            }

            Status = CoreStatus.Starting;
            _expectExit = false;
            _restartCancelled = false;
            _log.Info(LogSources.Core, Localizer.Format("dash.coreStarting", exe));

            var workDir = ResolveDataDir();
            _log.Info(LogSources.Core, Localizer.Format("dash.coreWorkDir", workDir));

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = workDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            // 若解析到的是托管 dll（构建时关掉了 apphost），改用 `dotnet <dll>` 启动
            if (exe.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                psi.ArgumentList.Add(exe);
                psi.FileName = "dotnet";
            }
            // 出站代理从设置页来，作为核心的启动参数（核心读 --proxy / --proxy-bypass）。
            // 用 ArgumentList 交给运行时转义：代理地址里可能带特殊字符。
            if (!string.IsNullOrWhiteSpace(_settings.ProxyUrl))
            {
                psi.ArgumentList.Add("--proxy");
                psi.ArgumentList.Add(_settings.ProxyUrl.Trim());
            }
            if (!string.IsNullOrWhiteSpace(_settings.ProxyBypass))
            {
                psi.ArgumentList.Add("--proxy-bypass");
                psi.ArgumentList.Add(_settings.ProxyBypass.Trim());
            }
            // 核心读取 OpenList__ 前缀环境变量覆盖 appsettings；
            // 但 Kestrel 实际监听地址由 ASPNETCORE_URLS 决定，必须一并注入
            psi.Environment["OpenList__Scheme__HttpPort"] = _settings.HttpPort.ToString();
            psi.Environment["ASPNETCORE_URLS"] = $"http://0.0.0.0:{_settings.HttpPort}";

            // 数据库后端：SQLite / PostgreSQL 切换由桌面端设置决定，
            // 用环境变量覆盖 config/appsettings.json 里的 Database.*。
            var db = _settings.Database;
            psi.Environment["OpenList__Database__Type"] = db.IsPostgres ? "postgres" : "sqlite";
            if (db.IsPostgres)
            {
                psi.Environment["OpenList__Database__Host"] = db.Host;
                psi.Environment["OpenList__Database__Port"] = db.Port.ToString();
                psi.Environment["OpenList__Database__User"] = db.User;
                psi.Environment["OpenList__Database__Password"] = db.Password;
                psi.Environment["OpenList__Database__Name"] = db.Name;
            }
            else
            {
                // 切回 SQLite 时清掉可能残留的 PostgreSQL 覆盖项，避免半套配置互相干扰。
                psi.Environment.Remove("OpenList__Database__Host");
                psi.Environment.Remove("OpenList__Database__Port");
                psi.Environment.Remove("OpenList__Database__User");
                psi.Environment.Remove("OpenList__Database__Password");
                psi.Environment.Remove("OpenList__Database__Name");
            }

            // 发布形态：把前端产物的绝对路径注入给核心，覆盖 appsettings.json 里的相对
            // DistDir（核心的工作目录是 data 目录，相对路径会解析错）。
            // 产物现在直接在 frontend/ 根（没有 dist/ 这一层），但 beta.5 及更早的包是
            // frontend/dist/，所以两种都要认；判断标准是「里面有没有 index.html」，
            // 不能只看目录存在 —— 旧包里的 frontend/ 存在但没有 index.html。
            var exeDir = Path.GetDirectoryName(exe)!;
            var distDir = new[]
                {
                    Path.Combine(exeDir, "frontend"),                  // 扁平布局（当前）
                    Path.Combine(exeDir, "frontend", "dist"),          // 扁平布局（旧包）
                    Path.GetFullPath(Path.Combine(exeDir, "..", "frontend")),
                    Path.GetFullPath(Path.Combine(exeDir, "..", "frontend", "dist")),
                }
                .FirstOrDefault(dir => Directory.Exists(dir) && File.Exists(Path.Combine(dir, "index.html")));
            if (distDir is not null)
                psi.Environment["OpenList__DistDir"] = distDir;

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (_, e) => { if (e.Data is not null) _log.Info(LogSources.Core, e.Data); };
            proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) _log.Error(LogSources.Core, e.Data); };
            proc.Exited += (_, _) => OnProcessExited(proc);

            if (!proc.Start())
            {
                Status = CoreStatus.Stopped;
                _log.Error(LogSources.Core, Localizer.Get("dash.coreStartProcessFailed"));
                Raise(LogSources.Core, "notify.startFailedTitle", "dash.coreStartProcessFailed", [], isError: true);
                return;
            }
            _process = proc;
            _startedAt = DateTimeOffset.Now;
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            // 轮询 /ping 直到就绪（最长 60 秒，覆盖数据库迁移 + 存储加载）
            var deadline = DateTimeOffset.Now.AddSeconds(60);
            while (DateTimeOffset.Now < deadline)
            {
                if (proc.HasExited)
                {
                    // 正常路径下退出事件已处理过（含自动重启排队）；这里兜住事件尚未投递的窗口。
                    // OnProcessExited 靠 ReferenceEquals(_process, proc) 保证幂等。
                    OnProcessExited(proc);
                    return;
                }
                if (await PingOnceAsync())
                {
                    Status = CoreStatus.Running;
                    _restartAttempts = 0;   // 成功就绪即清零退避计数
                    _log.Info(LogSources.Core, Localizer.Format("dash.coreReady", BaseUrl));
                    Raise(LogSources.Core, "notify.coreStartedTitle", "notify.coreStartedBody", [BaseUrl], isError: false);
                    return;
                }
                await Task.Delay(500);
            }

            // 探活超时：进程还活着但服务不可用。必须主动结束它，
            // 否则会留下一个占着端口的孤儿进程，且 _process 与 Status 状态不一致。
            _log.Error(LogSources.Core, Localizer.Get("dash.coreReadyTimeout"));
            _expectExit = true;
            Status = CoreStatus.Stopped;
            TryKill(proc);
        }
        catch (Exception ex)
        {
            Status = CoreStatus.Stopped;
            _log.Error(LogSources.Core, Localizer.Format("dash.coreStartFailed", ex.Message));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync()
    {
        // 用户显式要求保持停止：作废排队中的自动重启
        _restartCancelled = true;
        _restartAttempts = 0;

        if (_process is null || _process.HasExited)
        {
            Status = CoreStatus.Stopped;
            return;
        }
        await _gate.WaitAsync();
        try
        {
            if (_process is null || _process.HasExited) { Status = CoreStatus.Stopped; return; }
            Status = CoreStatus.Stopping;
            _log.Info(LogSources.Core, Localizer.Get("dash.coreStopping"));
            _expectExit = true;
            TryKill(_process);
            await _process.WaitForExitAsync();
        }
        catch (Exception ex)
        {
            _log.Error(LogSources.Core, Localizer.Format("dash.coreStopFailed", ex.Message));
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RestartAsync()
    {
        await StopAsync();
        await Task.Delay(300);
        await StartAsync();
    }

    private void OnProcessExited(Process proc)
    {
        var exitCode = -1;
        try { exitCode = proc.ExitCode; } catch { /* 退出码可能不可读 */ }

        // 幂等：退出事件与 StartAsync 的兜底调用可能都会进来，只有第一次生效
        if (!ReferenceEquals(_process, proc)) return;

        var expected = _expectExit;
        _expectExit = false;
        _process = null;
        _startedAt = null;
        Status = CoreStatus.Stopped;

        _log.Info(LogSources.Core, Localizer.Format("dash.coreExited", exitCode));

        if (expected)
        {
            if (!_disposed)
                Raise(LogSources.Core, "notify.coreStoppedTitle", "notify.coreStoppedBody", [], isError: false);
            return;
        }

        // ---- 非预期退出：进入自愈流程 ----
        Raise(LogSources.Core, "notify.coreExitedTitle", "notify.coreExitedBody", [exitCode], isError: true);

        if (!_settings.AutoRestartCore || _disposed || _restartCancelled)
            return;

        var attempt = ++_restartAttempts;
        if (attempt > MaxRestartAttempts)
        {
            Raise(LogSources.Core, "notify.gaveUpTitle", "notify.gaveUpBody", [MaxRestartAttempts], isError: true);
            return;
        }

        // 指数退避 1s → 2s → 4s → 8s → 16s（上限 30s）
        var delaySeconds = (int)Math.Min(30, Math.Pow(2, attempt - 1));
        Raise(LogSources.Core, "notify.restartingTitle", "notify.restartingBody", [attempt, delaySeconds], isError: true);
        _ = RestartAfterDelayAsync(TimeSpan.FromSeconds(delaySeconds));
    }

    private async Task RestartAfterDelayAsync(TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay);
            if (_disposed || _restartCancelled) return;
            await StartAsync();
        }
        catch (Exception ex)
        {
            _log.Error(LogSources.Core, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private void Raise(string source, string titleKey, string bodyKey, object?[] args, bool isError)
    {
        try { Notice?.Invoke(new CoreNotice(titleKey, bodyKey, args, isError)); }
        catch { /* 订阅方异常不影响核心管理 */ }

        if (isError)
            _log.Warn(source, Localizer.Format(bodyKey, args));
    }

    private static void TryKill(Process p)
    {
        try { p.Kill(entireProcessTree: true); }
        catch (Exception)
        {
            // 兜底：Windows 下用 taskkill 强杀进程树
            ForceKillByPid(p.Id);
        }
    }

    /// <summary>用 taskkill 强杀指定进程树（Windows 专用，失败即放弃）。</summary>
    private static void ForceKillByPid(int pid)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            using var k = Process.Start(new ProcessStartInfo("taskkill", $"/PID {pid} /T /F")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            k?.WaitForExit(5000);
        }
        catch { /* 已尽力 */ }
    }

    /// <summary>探活并返回延迟（毫秒）；不可达返回 -1。</summary>
    public async Task<long> PingLatencyAsync()
    {
        var sw = Stopwatch.StartNew();
        if (await PingOnceAsync()) return sw.ElapsedMilliseconds;
        return -1;
    }

    private async Task<bool> PingOnceAsync()
    {
        try
        {
            using var resp = await _http.GetAsync($"{BaseUrl}/ping");
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 退出程序时的同步收尾（<see cref="IDisposable.Dispose"/>）。
    ///
    /// <para>
    /// 这里<b>只发信号不等结果</b>：<see cref="IDisposable.Dispose"/> 是同步接口，
    /// 而进程终止需要时间，调用方（Avalonia 的 ShutdownRequested）没有等待它的余地。
    /// 真正会等待进程退出的路径是 <see cref="ShutdownAsync"/>，由 App 在
    /// ShutdownRequested 里先 await 它、再 Dispose。
    /// </para>
    ///
    /// <para>
    /// <b>_gate 不在这里释放</b>：它可能正被一个尚未返回的 <see cref="StartAsync"/> /
    /// <see cref="StopAsync"/> 持有（那些方法在 finally 里 Release），提前 Dispose 会让
    /// 它们的 Release 抛 ObjectDisposedException。SemaphoreSlim 在未用到 AvailableWaitHandle
    /// 时不持有非托管资源，交给 GC 即可。
    /// </para>
    /// </summary>
    public void Dispose()
    {
        // 桌面端退出时带走核心子进程，避免孤儿进程；并阻止任何排队中的自动重启
        _disposed = true;
        _restartCancelled = true;
        _expectExit = true;
        if (_process is { HasExited: false } p) TryKill(p);
        _http.Dispose();
    }

    /// <summary>
    /// 桌面端退出时的完整收尾：停掉核心子进程并<b>等待它真正退出</b>，避免留下孤儿进程。
    ///
    /// <para>
    /// 与 <see cref="Dispose"/> 的区别是这里会等：<see cref="Process.Kill"/> 只是发出终止请求，
    /// 进程真正消失还要一小段时间，程序在这段时间内退出就会留下占着端口的孤儿。
    /// </para>
    ///
    /// <para>
    /// 幂等：重复调用（含与 <see cref="Dispose"/> 先后各调一次）不会重复发信号；
    /// 已排队/进行中的自动重启一律作废。
    /// </para>
    /// </summary>
    /// <param name="timeout">等待退出的上限；超时则用 taskkill 强杀（默认 5 秒）。</param>
    public async Task ShutdownAsync(TimeSpan? timeout = null)
    {
        _disposed = true;
        _restartCancelled = true;
        _expectExit = true;

        var proc = _process;
        if (proc is null || proc.HasExited) return;

        _log.Info(LogSources.Core, Localizer.Get("dash.coreStopping"));
        TryKill(proc);

        // 等它真的消失；超时就上 taskkill（Kill 对已死但未回收的进程可能无效）。
        var budget = timeout ?? TimeSpan.FromSeconds(5);
        try
        {
            await proc.WaitForExitAsync(new CancellationTokenSource(budget).Token);
        }
        catch (OperationCanceledException)
        {
            ForceKillByPid(proc.Id);
            try { await proc.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(3)).Token); }
            catch { /* 已尽力，交给 Dispose 兜底 */ }
        }
        catch { /* 已尽力 */ }
    }
}
