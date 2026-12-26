using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OpenList.Desktop.Localization;

namespace OpenList.Desktop.Services;

/// <summary>一个挂载项的运行时状态。</summary>
public sealed class RcloneMount
{
    public required MountConfig Config { get; init; }
    public Process? Process { get; set; }
    public bool Running => Process is { HasExited: false };
}

/// <summary>rclone 安装结果：失败时 <see cref="Error"/> 是给日志/界面展示的原因。</summary>
public sealed record RcloneInstallResult(bool Success, string Tag, string Path, string? Error);

/// <summary>连接测试结果：<see cref="Output"/> 为 rclone 的输出或错误原因。</summary>
public sealed record RcloneTestResult(bool Success, string Output);

/// <summary>
/// Rclone 管理（对标 OpenList-Desktop 的"本地挂载"功能）：
/// <list type="bullet">
/// <item><b>安装</b>：从 GitHub Release 下载当前平台对应的 rclone 并解压到用户数据目录，也支持 PATH / 自定义路径；</item>
/// <item><b>接入</b>：把 OpenList 的 /dav WebDAV 端点配置为 rclone 远程（含密码 obscure）；</item>
/// <item><b>运行</b>：每个挂载项对应一个 <c>rclone mount</c> 子进程，启动/停止/测试均由桌面端控制。</item>
/// </list>
/// </summary>
public sealed class RcloneService : IDisposable
{
    private static readonly string ExeName = OperatingSystem.IsWindows() ? "rclone.exe" : "rclone";
    private static readonly HttpClient Http = CreateHttpClient();

    private readonly LogEventBus _log;
    private readonly AppSettings _settings;
    private readonly List<RcloneMount> _mounts = [];
    private readonly SemaphoreSlim _installGate = new(1, 1);
    private volatile bool _installing;

    /// <summary>挂载状态变化（UI 线程外触发）。</summary>
    public event Action? Changed;

    /// <summary>rclone 安装/更新完成（任意入口触发；订阅方自行切回 UI 线程）。</summary>
    public event Action? Installed;

    public RcloneService(AppSettings settings, LogEventBus log)
    {
        _settings = settings;
        _log = log;
    }

    public IReadOnlyList<RcloneMount> Mounts => _mounts;

    /// <summary>桌面端托管的 rclone 安装目录（用户数据目录下的 rclone/）。</summary>
    public static string ManagedDirectory => Path.Combine(AppSettings.DataDirectory, "rclone");

    /// <summary>桌面端托管的 rclone 可执行文件路径。</summary>
    public static string ManagedExecutablePath => Path.Combine(ManagedDirectory, ExeName);

    /// <summary>是否正在下载安装 rclone。</summary>
    public bool IsInstalling => _installing;

    public RcloneMount? Find(string name) => _mounts.FirstOrDefault(m => m.Config.Name == name);

    public bool IsRunning(string name) => Find(name)?.Running ?? false;

    /// <summary>
    /// 解析实际要启动的 rclone 可执行文件：显式自定义路径 → 桌面端托管安装 → PATH。
    /// 默认值 <c>rclone</c>（或空）表示自动探测，不会遮蔽桌面端刚安装好的版本。
    /// </summary>
    public string ResolveExecutable(string? configuredPath)
    {
        var configured = (configuredPath ?? "").Trim();
        if (configured.Length > 0 && !IsDefaultCommand(configured))
            return configured;
        if (File.Exists(ManagedExecutablePath))
            return ManagedExecutablePath;
        return FindOnPath() ?? (configured.Length > 0 ? configured : ExeName);
    }

    /// <summary>按当前设置解析 rclone 可执行文件。</summary>
    public string ResolveExecutable() => ResolveExecutable(_settings.RclonePath);

    /// <summary>取 rclone 版本首行；不可用时返回 null。</summary>
    public async Task<string?> GetVersionAsync(string? executable = null, CancellationToken ct = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            var psi = new ProcessStartInfo(executable ?? ResolveExecutable(), "version")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p is null) return null;
            var first = await p.StandardOutput.ReadLineAsync(timeout.Token);
            await p.WaitForExitAsync(timeout.Token);
            if (p.ExitCode != 0 || string.IsNullOrWhiteSpace(first)) return null;
            return first.Trim();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 从 GitHub Release 下载并安装 rclone。
    /// </summary>
    /// <param name="tag">要安装的版本 tag（如 <c>v1.71.2</c>）；为空则安装最新版。</param>
    /// <param name="progress">进度文案（已本地化），可在 UI 线程回调。</param>
    public async Task<RcloneInstallResult> InstallAsync(
        string? tag = null, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var requestedTag = tag?.Trim() ?? "";
        bool acquired;
        try
        {
            acquired = await _installGate.WaitAsync(0, ct);
        }
        catch (OperationCanceledException)
        {
            return new RcloneInstallResult(false, requestedTag, ManagedExecutablePath, Localizer.Get("rcl.installCancelled"));
        }
        if (!acquired)
            return new RcloneInstallResult(false, requestedTag, ManagedExecutablePath, Localizer.Get("rcl.installing"));

        _installing = true;
        Changed?.Invoke();

        RcloneInstallResult Fail(string message, string tagValue)
        {
            _log.Error(LogSources.Rclone, Localizer.Format("rcl.installFailed", message));
            return new RcloneInstallResult(false, tagValue, ManagedExecutablePath, message);
        }

        var actualTag = requestedTag;
        var tmpZip = Path.Combine(Path.GetTempPath(), $"openlist-rclone-{Guid.NewGuid():N}.zip");
        var tmpExe = ManagedExecutablePath + ".tmp";
        try
        {
            progress?.Report(requestedTag.Length == 0
                ? Localizer.Get("rcl.installQueryLatest")
                : Localizer.Format("rcl.installQuery", requestedTag));

            var releaseUrl = requestedTag.Length == 0
                ? "https://api.github.com/repos/rclone/rclone/releases/latest"
                : $"https://api.github.com/repos/rclone/rclone/releases/tags/{Uri.EscapeDataString(requestedTag)}";
            using var releaseTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            releaseTimeout.CancelAfter(TimeSpan.FromSeconds(20));
            using var releaseResp = await Http.GetAsync(releaseUrl, releaseTimeout.Token);
            if (!releaseResp.IsSuccessStatusCode)
                return Fail(Localizer.Format("rcl.installReleaseFailed", (int)releaseResp.StatusCode), actualTag);

            var release = JsonNode.Parse(await releaseResp.Content.ReadAsStringAsync(releaseTimeout.Token));
            actualTag = release?["tag_name"]?.GetValue<string>() ?? requestedTag;
            var suffix = GetAssetSuffix();
            string? downloadUrl = null;
            if (release?["assets"] is JsonArray assets)
            {
                foreach (var asset in assets)
                {
                    var name = asset?["name"]?.GetValue<string>() ?? "";
                    if (!name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
                    downloadUrl = asset?["browser_download_url"]?.GetValue<string>();
                    break;
                }
            }
            if (string.IsNullOrEmpty(downloadUrl))
                return Fail(Localizer.Format("rcl.installAssetMissing", suffix), actualTag);

            Directory.CreateDirectory(ManagedDirectory);
            progress?.Report(Localizer.Format("rcl.installDownloading", actualTag, 0));
            using var downloadTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            downloadTimeout.CancelAfter(TimeSpan.FromMinutes(10));
            using (var resp = await Http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, downloadTimeout.Token))
            {
                resp.EnsureSuccessStatusCode();
                var total = resp.Content.Headers.ContentLength ?? -1;
                await using var src = await resp.Content.ReadAsStreamAsync(downloadTimeout.Token);
                await using var dst = File.Create(tmpZip);
                var buffer = new byte[81920];
                long read = 0;
                int n;
                while ((n = await src.ReadAsync(buffer, downloadTimeout.Token)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, n), downloadTimeout.Token);
                    read += n;
                    if (total > 0)
                        progress?.Report(Localizer.Format("rcl.installDownloading", actualTag, read * 100 / total));
                }
            }

            progress?.Report(Localizer.Format("rcl.installExtracting", actualTag));
            ExtractExecutable(tmpZip, tmpExe);
            // Windows 上正在运行的 rclone.exe 会被锁住，覆盖前先卸掉运行中的挂载。
            if (_mounts.Any(m => m.Running))
            {
                _log.Info(LogSources.Rclone, Localizer.Get("rcl.installStoppedMounts"));
                await StopAllAsync();
            }
            File.Move(tmpExe, ManagedExecutablePath, overwrite: true);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(ManagedExecutablePath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            // 安装完成后显式指向托管路径：即便之前设置里写着失效的自定义路径，也能立刻用上新装的版本。
            _settings.RclonePath = ManagedExecutablePath;
            _settings.Save();

            var version = await GetVersionAsync(ManagedExecutablePath, ct);
            _log.Info(LogSources.Rclone,
                Localizer.Format("rcl.installed", version ?? actualTag, ManagedExecutablePath));
            Installed?.Invoke();
            return new RcloneInstallResult(true, actualTag, ManagedExecutablePath, null);
        }
        catch (OperationCanceledException)
        {
            return Fail(Localizer.Get(ct.IsCancellationRequested ? "rcl.installCancelled" : "rcl.installTimeout"), actualTag);
        }
        catch (Exception ex)
        {
            return Fail(ex.Message, actualTag);
        }
        finally
        {
            TryDelete(tmpZip);
            TryDelete(tmpExe);
            _installing = false;
            _installGate.Release();
            Changed?.Invoke();
        }
    }

    public async Task<bool> StartAsync(MountConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(cfg.Name))
        {
            _log.Error(LogSources.Rclone, Localizer.Get("rcl.nameRequired"));
            return false;
        }
        if (string.IsNullOrWhiteSpace(cfg.WebDavUrl))
        {
            _log.Error(LogSources.Rclone, Localizer.Format("rcl.urlRequired", cfg.Name));
            return false;
        }
        if (string.IsNullOrWhiteSpace(cfg.MountPoint))
        {
            _log.Error(LogSources.Rclone, Localizer.Format("rcl.mountPointRequired", cfg.Name));
            return false;
        }
        if (Find(cfg.Name)?.Running == true)
        {
            _log.Info(LogSources.Rclone, Localizer.Format("rcl.alreadyRunning", cfg.Name));
            return true;
        }

        var exe = ResolveExecutable();
        if (!await CheckRcloneAsync(exe)) return false;

        // 非盘符挂载点先确保目录存在
        if (!IsWindowsDrive(cfg.MountPoint))
        {
            try { Directory.CreateDirectory(cfg.MountPoint); }
            catch (Exception ex)
            {
                _log.Error(LogSources.Rclone, Localizer.Format("rcl.mkdirFailed", cfg.Name, ex.Message));
                return false;
            }
        }

        var args = new List<string>
        {
            "mount",
            RemoteSpec(cfg),
            Quote(cfg.MountPoint),
            "--vfs-cache-mode", "full",
        };
        args.AddRange(await BuildWebDavFlagsAsync(exe, cfg));

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = string.Join(' ', args),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        try
        {
            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            var mount = Find(cfg.Name);
            if (mount is null)
            {
                mount = new RcloneMount { Config = cfg };
                _mounts.Add(mount);
            }
            mount.Process = proc;

            // rclone 的输出统一挂 rclone 标签（远程名已在消息前缀里），
            // 这样日志页按来源筛选时不会漏掉具体挂载项的行。
            proc.OutputDataReceived += (_, e) =>
            {
                if (e.Data is not null) _log.Info(LogSources.Rclone, $"[{cfg.Name}] {e.Data}");
            };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null) _log.Error(LogSources.Rclone, $"[{cfg.Name}] {e.Data}");
            };
            proc.Exited += (_, _) =>
            {
                _log.Info(LogSources.Rclone, Localizer.Format("rcl.exited", cfg.Name));
                Changed?.Invoke();
            };

            if (!proc.Start())
            {
                _log.Error(LogSources.Rclone, Localizer.Format("rcl.startFailed", cfg.Name));
                Changed?.Invoke();
                return false;
            }
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            // 给一点时间让进程起稳：300ms 内没退出即视为挂起成功
            await Task.Delay(300);
            if (proc.HasExited)
            {
                _log.Error(LogSources.Rclone,
                    Localizer.Format("rcl.exitedImmediately", cfg.Name, proc.ExitCode));
                Changed?.Invoke();
                return false;
            }
            _log.Info(LogSources.Rclone, Localizer.Format("rcl.mounted", cfg.Name, cfg.MountPoint));
            Changed?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            _log.Error(LogSources.Rclone, Localizer.Format("rcl.mountFailed", cfg.Name, ex.Message));
            Changed?.Invoke();
            return false;
        }
    }

    /// <summary>用 <c>rclone lsd</c> 测试 WebDAV 远程是否可访问（不真正挂载）。</summary>
    public async Task<RcloneTestResult> TestAsync(MountConfig cfg, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cfg.WebDavUrl))
            return new RcloneTestResult(false, Localizer.Get("rcl.testUrlRequired"));

        var exe = ResolveExecutable();
        try
        {
            var args = new List<string> { "lsd", RemoteSpec(cfg) };
            args.AddRange(await BuildWebDavFlagsAsync(exe, cfg));
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = string.Join(' ', args),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var proc = new Process { StartInfo = psi };
            if (!proc.Start())
                return new RcloneTestResult(false, Localizer.Get("rcl.startFailed"));

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                await proc.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* 已退出 */ }
                var timeoutMsg = Localizer.Get("rcl.testTimeout");
                _log.Error(LogSources.Rclone, Localizer.Format("rcl.testError", cfg.Name, timeoutMsg));
                return new RcloneTestResult(false, timeoutMsg);
            }

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            if (proc.ExitCode == 0)
            {
                var okMsg = string.IsNullOrWhiteSpace(stdout) ? Localizer.Get("rcl.testOk") : stdout.Trim();
                _log.Info(LogSources.Rclone, Localizer.Format("rcl.testSucceeded", cfg.Name));
                return new RcloneTestResult(true, okMsg);
            }

            var detail = string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim();
            if (string.IsNullOrWhiteSpace(detail))
                detail = Localizer.Format("rcl.testExitCode", proc.ExitCode);
            _log.Warn(LogSources.Rclone, Localizer.Format("rcl.testError", cfg.Name, detail));
            return new RcloneTestResult(false, detail);
        }
        catch (Exception ex)
        {
            _log.Error(LogSources.Rclone, Localizer.Format("rcl.testError", cfg.Name, ex.Message));
            return new RcloneTestResult(false, ex.Message);
        }
    }

    public async Task<bool> StopAsync(string name)
    {
        var mount = Find(name);
        if (mount is null || !mount.Running) return false;
        var proc = mount.Process!;
        try
        {
            proc.Kill(entireProcessTree: true);
            await proc.WaitForExitAsync();
            _log.Info(LogSources.Rclone, Localizer.Format("rcl.unmounted", name));
            return true;
        }
        catch (Exception ex)
        {
            _log.Error(LogSources.Rclone, Localizer.Format("rcl.unmountFailed", name, ex.Message));
            return false;
        }
        finally
        {
            Changed?.Invoke();
        }
    }

    /// <summary>核心就绪后挂起所有 AutoMount 项。</summary>
    public async void AutoMountAll()
    {
        foreach (var cfg in _settings.Mounts.Where(m => m.AutoMount))
        {
            if (!IsRunning(cfg.Name))
                await StartAsync(cfg);
        }
    }

    public async Task StopAllAsync()
    {
        foreach (var m in _mounts.Where(m => m.Running).ToList())
            await StopAsync(m.Config.Name);
    }

    private async Task<bool> CheckRcloneAsync(string exe)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var p = Process.Start(new ProcessStartInfo(exe, "version")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            })!;
            var ver = await p.StandardOutput.ReadLineAsync(timeout.Token);
            await p.WaitForExitAsync(timeout.Token);
            if (p.ExitCode != 0)
                throw new InvalidOperationException($"exit code {p.ExitCode}");
            _log.Info(LogSources.Rclone, $"rclone: {ver?.Trim()}");
            return true;
        }
        catch (Exception ex)
        {
            _log.Error(LogSources.Rclone,
                Localizer.Format("rcl.notRunnable", exe, ex.Message));
            return false;
        }
    }

    /// <summary>拼 WebDAV 远程地址（<c>:webdav,url=...</c>）。</summary>
    private static string RemoteSpec(MountConfig cfg) =>
        $":webdav,url={cfg.WebDavUrl.TrimEnd('/')}:";

    /// <summary>挂载与连接测试共用的 WebDAV 旗标（vendor、凭据、用户额外旗标）。</summary>
    private async Task<List<string>> BuildWebDavFlagsAsync(string exe, MountConfig cfg)
    {
        var flags = new List<string> { "--webdav-vendor", "other" };
        if (!string.IsNullOrEmpty(cfg.Username))
            flags.AddRange(["--webdav-user", Quote(cfg.Username)]);
        if (!string.IsNullOrEmpty(cfg.Password))
        {
            var obscured = await ObscureAsync(exe, cfg.Password);
            if (obscured is not null) flags.AddRange(["--webdav-pass", Quote(obscured)]);
        }
        if (!string.IsNullOrWhiteSpace(cfg.ExtraFlags))
            flags.Add(cfg.ExtraFlags.Trim());
        return flags;
    }

    /// <summary>调用 `rclone obscure` 混淆密码。</summary>
    private async Task<string?> ObscureAsync(string exe, string plain)
    {
        try
        {
            var psi = new ProcessStartInfo(exe, "obscure " + Quote(plain))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi)!;
            var outp = await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync();
            var val = outp.Trim();
            if (p.ExitCode == 0 && val.Length > 0) return val;
            _log.Error(LogSources.Rclone, Localizer.Get("rcl.obscureFailed"));
            return null;
        }
        catch (Exception ex)
        {
            _log.Error(LogSources.Rclone, Localizer.Format("rcl.obscureError", ex.Message));
            return null;
        }
    }

    /// <summary>按当前平台和架构选 release 资产后缀（rclone 的 zip 命名固定）。</summary>
    private static string GetAssetSuffix()
    {
        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X64 => "amd64",
            Architecture.X86 => "386",
            Architecture.Arm => "arm",
            _ => "amd64",
        };
        if (OperatingSystem.IsWindows()) return $"windows-{arch}.zip";
        if (OperatingSystem.IsMacOS()) return $"osx-{arch}.zip";
        if (OperatingSystem.IsLinux()) return $"linux-{arch}.zip";
        throw new PlatformNotSupportedException(Localizer.Get("rcl.platformUnsupported"));
    }

    /// <summary>从 rclone 压缩包里取出可执行文件（zip 内目录名随版本变化，只按文件名找）。</summary>
    private static void ExtractExecutable(string zipPath, string destination)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var entry = zip.Entries.FirstOrDefault(e =>
                        string.Equals(Path.GetFileName(e.FullName), ExeName, StringComparison.OrdinalIgnoreCase))
                    ?? zip.Entries.FirstOrDefault(e =>
                        string.Equals(Path.GetFileName(e.FullName), "rclone", StringComparison.OrdinalIgnoreCase));
        if (entry is null)
            throw new InvalidOperationException(Localizer.Get("rcl.installNoExecutable"));
        entry.ExtractToFile(destination, overwrite: true);
    }

    private static HttpClient CreateHttpClient()
    {
        var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("OpenList-Desktop-Net");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* 临时文件清理失败不影响结果 */ }
    }

    private static bool IsDefaultCommand(string path) =>
        !path.Contains(Path.DirectorySeparatorChar) && !path.Contains(Path.AltDirectorySeparatorChar)
        && (path.Equals("rclone", StringComparison.OrdinalIgnoreCase)
            || path.Equals(ExeName, StringComparison.OrdinalIgnoreCase));

    private static string? FindOnPath()
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var rawDir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var dir = rawDir.Trim().Trim('"');
                if (dir.Length == 0) continue;
                var candidate = Path.Combine(dir, ExeName);
                if (File.Exists(candidate)) return candidate;
            }
            catch
            {
                // PATH 里的非法路径忽略，继续找下一个
            }
        }
        return null;
    }

    private static bool IsWindowsDrive(string mp) =>
        Regex.IsMatch(mp.Trim(), @"^[A-Za-z]:(\\.*)?$") || mp.Trim() == "*";

    private static string Quote(string s) =>
        s.Contains(' ') ? "\"" + s.Replace("\"", "\\\"") + "\"" : s;

    public void Dispose() => StopAllAsync().GetAwaiter().GetResult();
}
