using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenList.Desktop.Localization;
using OpenList.Desktop.Services;

namespace OpenList.Desktop.ViewModels;

/// <summary>数据库类型下拉项；DisplayName 存文案 key，切换语言后可重新解析。</summary>
public sealed record DatabaseTypeOption(string Value, string DisplayNameKey)
{
    public override string ToString() => Localizer.Get(DisplayNameKey);
}

/// <summary>设置页：核心路径/端口/数据目录、自启、rclone 路径、界面语言。</summary>
public partial class SettingsViewModel : ViewModelBase
{
    private readonly AppSettings _settings;
    private readonly OpenListCoreService _core;
    private readonly LogEventBus _log;
    private readonly OpenListApiClient _api;
    [ObservableProperty] private string _mpvTarget = "";

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task PlayMpvAsync(CancellationToken ct)
    {
        try
        {
            if (OpenListApiClient.IsProtectedMpvCode(MpvTarget.Trim()))
            {
                var protectedCode = MpvTarget.Trim();
                MpvTarget = "";
                await _api.RedeemProtectedMpvAsync(protectedCode, ct);
                StatusText = Localizer.Get("set.mpvSaved");
                return;
            }
            if (Guid.TryParseExact(MpvTarget.Trim(), "N", out var code))
            {
                MpvTarget = "";
                await _api.RedeemMpvAsync(code, ct);
                StatusText = Localizer.Get("set.mpvSaved");
                return;
            }
            var parts = MpvTarget.Split('/');
            if (parts.Length != 2) throw new FormatException();
            await _api.PlayWithMpvAsync(long.Parse(parts[0]), long.Parse(parts[1]), ct);
            StatusText = Localizer.Get("set.mpvSaved");
        }
        catch (OperationCanceledException) { }
        catch (ApiException ex) { StatusText = ex.Message; }
        catch (Exception) { StatusText = Localizer.Get("set.mpvFailed"); }
    }
    private readonly DatabaseMigrationService _migration;
    private readonly RcloneService _rclone;

    /// <summary>避免失败回滚 / 初始化时给 LaunchOnSystemStartup 赋值反过来再次触发应用逻辑。</summary>
    private bool _syncingAutostart;

    [ObservableProperty] private string _coreExePath = "";
    [ObservableProperty] private string _dataDir = "";
    [ObservableProperty] private int _httpPort = 5244;

    // --- 数据库（SQLite / PostgreSQL 切换与迁移） ---
    [ObservableProperty] private DatabaseTypeOption? _selectedDatabaseType;
    [ObservableProperty] private bool _isPostgresSelected;
    [ObservableProperty] private string _pgHost = "localhost";
    [ObservableProperty] private int _pgPort = 5432;
    [ObservableProperty] private string _pgUser = "postgres";
    [ObservableProperty] private string _pgPassword = "";
    [ObservableProperty] private string _pgName = "openlist";
    [ObservableProperty] private string _dbStatusText = "";
    [ObservableProperty] private bool _isMigratingDatabase;
    /// <summary>出站代理地址（传核心 --proxy）。空 = 直连。</summary>
    [ObservableProperty] private string _proxyUrl = "";
    /// <summary>代理直连名单（传核心 --proxy-bypass）。</summary>
    [ObservableProperty] private string _proxyBypass = "";
    [ObservableProperty] private int _heartbeatIntervalSeconds = AppSettings.MinHeartbeatSeconds;
    [ObservableProperty] private bool _autoStartCore = true;
    [ObservableProperty] private bool _autoRestartCore = true;
    [ObservableProperty] private bool _startMinimized;
    [ObservableProperty] private bool _closeToTray = true;
    [ObservableProperty] private bool _launchOnSystemStartup;
    [ObservableProperty] private bool _autoLogin = true;
    [ObservableProperty] private string _rclonePath = "rclone";
    [ObservableProperty] private bool _rcloneBusy;
    [ObservableProperty] private string _rcloneInstallStatus = "";
    private string _rcloneVersion = "";
    private string _rcloneResolvedPath = "";
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string _settingsPathText;
    [ObservableProperty] private LanguageOption? _selectedLanguage;

    // --- 内置管理员改密 ---
    [ObservableProperty] private string _adminPassword = "";
    [ObservableProperty] private string _adminPasswordNew = "";
    [ObservableProperty] private string _adminPasswordConfirm = "";
    [ObservableProperty] private bool _isChangingAdminPassword;

    /// <summary>上游分段选择器：0=OpenList 服务 1=Rclone 存储 2=应用程序。</summary>
    [ObservableProperty] private int _selectedTabIndex;

    public bool Tab0Visible => SelectedTabIndex == 0;
    public bool Tab1Visible => SelectedTabIndex == 1;
    public bool Tab2Visible => SelectedTabIndex == 2;

    /// <summary>rclone 检测结果文案：已安装显示版本与解析到的可执行文件路径，未安装给出安装提示。</summary>
    public string RcloneStatusText => string.IsNullOrEmpty(_rcloneVersion)
        ? Localizer.Get("set.rcloneNotInstalled")
        : Localizer.Format("set.rcloneInstalled", _rcloneVersion, _rcloneResolvedPath);

    partial void OnSelectedTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(Tab0Visible));
        OnPropertyChanged(nameof(Tab1Visible));
        OnPropertyChanged(nameof(Tab2Visible));
        if (value == 1)
        {
            // 主页也可能触发过安装：切回本页时以已保存设置为准并重新检测。
            RclonePath = _settings.RclonePath;
            _ = RefreshRcloneStatusAsync();
        }
    }

    /// <summary>语言下拉数据源。</summary>
    public IReadOnlyList<LanguageOption> Languages => Localizer.Languages;

    /// <summary>数据库类型下拉数据源。</summary>
    public IReadOnlyList<DatabaseTypeOption> DatabaseTypes { get; } =
    [
        new("sqlite", "set.dbSqlite"),
        new("postgres", "set.dbPostgres"),
    ];

    public bool AutostartOk => AutostartHelper.IsSupported;

    /// <summary>开机自启项的补充说明：支持时提示实现方式，不支持时明确告知。</summary>
    public string AutostartNote => Localizer.Get(
        AutostartHelper.IsSupported ? "set.launchOnStartupNote" : "set.notSupported");

    public SettingsViewModel(
        AppSettings settings, OpenListCoreService core, LogEventBus log, OpenListApiClient api,
        DatabaseMigrationService migration, RcloneService rclone)
    {
        _settings = settings;
        _core = core;
        _log = log;
        _api = api;
        _migration = migration;
        _rclone = rclone;
        _coreExePath = settings.CoreExePath;
        _dataDir = settings.DataDir;
        _httpPort = settings.HttpPort;
        var db = settings.Database;
        _selectedDatabaseType = DatabaseTypes.FirstOrDefault(o => o.Value == (db.IsPostgres ? "postgres" : "sqlite"))
                                ?? DatabaseTypes[0];
        _isPostgresSelected = db.IsPostgres;
        _pgHost = db.Host;
        _pgPort = db.Port;
        _pgUser = db.User;
        _pgPassword = db.Password;
        _pgName = db.Name;
        _proxyUrl = settings.ProxyUrl;
        _proxyBypass = settings.ProxyBypass;
        _heartbeatIntervalSeconds = Math.Clamp(settings.HeartbeatIntervalSeconds,
            AppSettings.MinHeartbeatSeconds, AppSettings.MaxHeartbeatSeconds);
        _autoStartCore = settings.AutoStartCore;
        _autoRestartCore = settings.AutoRestartCore;
        _startMinimized = settings.StartMinimized;
        _closeToTray = settings.CloseToTray;
        _launchOnSystemStartup = AutostartHelper.IsEnabled();
        _autoLogin = settings.AutoLogin;
        _rclonePath = settings.RclonePath;
        _settingsPathText = AppSettings.SettingsFilePath;
        _selectedLanguage = Localizer.Languages.FirstOrDefault(l => l.Code == Localizer.Instance.Language)
                            ?? Localizer.Languages[0];
        _rclone.Installed += OnRcloneInstalled;
        _ = RefreshRcloneStatusAsync();
    }

    /// <summary>其他页面（主页 / 挂载页）安装了 rclone 后，同步本页的路径与状态。</summary>
    private void OnRcloneInstalled()
    {
        void Apply()
        {
            RclonePath = _settings.RclonePath;
            _ = RefreshRcloneStatusCoreAsync(clearInstallStatus: false);
        }

        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }

    /// <summary>
    /// 开机自启切换即生效（不必再点保存）；写入注册表后立刻回读校验，失败则把开关回滚到真实状态，
    /// 避免界面显示已开启而注册表里其实什么都没写。
    /// </summary>
    partial void OnLaunchOnSystemStartupChanged(bool value)
    {
        if (_syncingAutostart || !AutostartHelper.IsSupported) return;

        if (TryApplyAutostart(value, out var error))
        {
            _settings.LaunchOnSystemStartup = value;
            _settings.Save();
            StatusText = Localizer.Get(value ? "set.autostartOn" : "set.autostartOff");
            _log.Info(LogSources.Settings,
                Localizer.Get(value ? "set.autostartOnLog" : "set.autostartOffLog"));
            return;
        }

        var actual = AutostartHelper.IsEnabled();
        _syncingAutostart = true;
        try { LaunchOnSystemStartup = actual; }
        finally { _syncingAutostart = false; }

        StatusText = Localizer.Format("set.autostartFailed", error);
        _log.Error(LogSources.Settings, StatusText);
    }

    /// <summary>把开机自启写入/移出注册表，并回读确认确实生效。</summary>
    private static bool TryApplyAutostart(bool enabled, out string error)
    {
        error = "";
        try
        {
            if (enabled && AutostartHelper.GetStartupCommand() is null)
            {
                error = Localizer.Get("set.autostartNoCommand");
                return false;
            }
            AutostartHelper.SetEnabled(enabled);
            if (AutostartHelper.IsEnabled() != enabled)
            {
                error = Localizer.Get("set.autostartNotEffective");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>语言即时生效（不必先点保存），并持久化到设置文件。</summary>
    partial void OnSelectedLanguageChanged(LanguageOption? value)
    {
        if (value is null) return;
        if (!Localizer.Instance.Apply(value.Code)) return;
        _settings.Language = Localizer.Instance.Language;
        _settings.Save();
    }

    partial void OnSelectedDatabaseTypeChanged(DatabaseTypeOption? value)
        => IsPostgresSelected = string.Equals(value?.Value, "postgres", StringComparison.OrdinalIgnoreCase);

    [RelayCommand]
    private async Task BrowseCoreAsync()
    {
        var storage = UiServices.MainWindow?.StorageProvider;
        if (storage is null) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Localizer.Get("set.pickCore"),
            AllowMultiple = false,
        });
        if (files.Count > 0)
            CoreExePath = files[0].Path.LocalPath;
    }

    [RelayCommand]
    private async Task BrowseDataDirAsync()
    {
        var storage = UiServices.MainWindow?.StorageProvider;
        if (storage is null) return;
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = Localizer.Get("set.pickDataDir"),
            AllowMultiple = false,
        });
        if (folders.Count > 0)
            DataDir = folders[0].Path.LocalPath;
    }

    [RelayCommand]
    private async Task BrowseRcloneAsync()
    {
        var storage = UiServices.MainWindow?.StorageProvider;
        if (storage is null) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Localizer.Get("set.pickRclone"),
            AllowMultiple = false,
        });
        if (files.Count > 0)
        {
            RclonePath = files[0].Path.LocalPath;
            _ = RefreshRcloneStatusAsync();
        }
    }

    [RelayCommand]
    private Task RefreshRcloneStatusAsync() => RefreshRcloneStatusCoreAsync(clearInstallStatus: true);

    private async Task RefreshRcloneStatusCoreAsync(bool clearInstallStatus)
    {
        var exe = _rclone.ResolveExecutable(RclonePath);
        var version = await _rclone.GetVersionAsync(exe);
        _rcloneVersion = version ?? "";
        _rcloneResolvedPath = exe;
        OnPropertyChanged(nameof(RcloneStatusText));
        if (clearInstallStatus) RcloneInstallStatus = "";
    }

    /// <summary>下载并安装最新版 rclone 到用户数据目录；完成后自动切换到该可执行文件。</summary>
    [RelayCommand]
    private async Task InstallRcloneAsync()
    {
        if (RcloneBusy) return;
        RcloneBusy = true;
        RcloneInstallStatus = Localizer.Get("set.rcloneInstalling");
        try
        {
            var progress = new Progress<string>(p => RcloneInstallStatus = p);
            var result = await _rclone.InstallAsync(null, progress);
            if (result.Success)
            {
                RclonePath = _settings.RclonePath;
                var version = await _rclone.GetVersionAsync(result.Path);
                _rcloneVersion = version ?? "";
                _rcloneResolvedPath = result.Path;
                OnPropertyChanged(nameof(RcloneStatusText));
                RcloneInstallStatus = Localizer.Format("set.rcloneInstallDone", result.Tag, result.Path);
                StatusText = RcloneInstallStatus;
                _log.Info(LogSources.Settings, RcloneInstallStatus);
            }
            else
            {
                RcloneInstallStatus = Localizer.Format("set.rcloneInstallFailed", result.Error ?? "");
                StatusText = RcloneInstallStatus;
                _log.Error(LogSources.Settings, RcloneInstallStatus);
            }
        }
        finally
        {
            RcloneBusy = false;
        }
    }

    [RelayCommand]
    private void Save()
    {
        // 代理地址先校验再落盘：写进 settings.json 的必须是核心能直接吃的绝对 URI，
        // 否则用户要等到「重启核心失败」才发现打错了。
        if (!TryNormalizeProxy(ProxyUrl, out var proxyUrl))
        {
            StatusText = Localizer.Get("set.proxyInvalid");
            return;
        }

        // 代理是核心的启动参数（--proxy），改了要重启核心才生效。
        var proxyChanged =
            !string.Equals(proxyUrl, _settings.ProxyUrl, StringComparison.Ordinal)
            || !string.Equals(ProxyBypass.Trim(), _settings.ProxyBypass, StringComparison.Ordinal);

        if (!TryBuildDatabaseSettings(out var database, out var dbError))
        {
            StatusText = dbError;
            DbStatusText = dbError;
            return;
        }
        var dbChanged =
            !string.Equals(database.Type, _settings.Database.Type, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(database.Host, _settings.Database.Host, StringComparison.Ordinal)
            || database.Port != _settings.Database.Port
            || !string.Equals(database.User, _settings.Database.User, StringComparison.Ordinal)
            || !string.Equals(database.Password, _settings.Database.Password, StringComparison.Ordinal)
            || !string.Equals(database.Name, _settings.Database.Name, StringComparison.Ordinal);

        _settings.CoreExePath = CoreExePath.Trim();
        _settings.DataDir = DataDir.Trim();
        _settings.HttpPort = HttpPort > 0 ? HttpPort : 5244;
        _settings.ProxyUrl = proxyUrl;
        _settings.ProxyBypass = ProxyBypass.Trim();
        _settings.Database = database;
        _settings.HeartbeatIntervalSeconds = Math.Clamp(HeartbeatIntervalSeconds,
            AppSettings.MinHeartbeatSeconds, AppSettings.MaxHeartbeatSeconds);
        _settings.AutoStartCore = AutoStartCore;
        _settings.AutoRestartCore = AutoRestartCore;
        _settings.StartMinimized = StartMinimized;
        _settings.CloseToTray = CloseToTray;
        _settings.AutoLogin = AutoLogin;
        _settings.RclonePath = string.IsNullOrWhiteSpace(RclonePath) ? "rclone" : RclonePath.Trim();
        _settings.Language = Localizer.Instance.Language;
        _settings.LaunchOnSystemStartup = LaunchOnSystemStartup;
        _settings.Save();
        _ = RefreshRcloneStatusAsync();

        // 开机自启：幂等再落一次注册表（开关切换时已即时生效，这里兜底修正旧路径 / 被拦截后重试）。
        if (AutostartHelper.IsSupported && !TryApplyAutostart(LaunchOnSystemStartup, out var autostartError))
        {
            StatusText = Localizer.Format("set.autostartFailed", autostartError);
            _log.Error(LogSources.Settings, StatusText);
            return;
        }

        StatusText = dbChanged && _core.Status == CoreStatus.Running
            ? Localizer.Get("set.dbRestartHint")
            : proxyChanged && _core.Status == CoreStatus.Running
                ? Localizer.Get("set.proxyRestartHint")
                : Localizer.Get("set.saved");
        _log.Info(LogSources.Settings, Localizer.Get("set.savedLog"));
    }

    [RelayCommand]
    private void ResetAll()
    {
        CoreExePath = _settings.CoreExePath;
        DataDir = _settings.DataDir;
        HttpPort = _settings.HttpPort;
        ProxyUrl = _settings.ProxyUrl;
        ProxyBypass = _settings.ProxyBypass;
        HeartbeatIntervalSeconds = Math.Clamp(_settings.HeartbeatIntervalSeconds,
            AppSettings.MinHeartbeatSeconds, AppSettings.MaxHeartbeatSeconds);
        AutoStartCore = _settings.AutoStartCore;
        AutoRestartCore = _settings.AutoRestartCore;
        StartMinimized = _settings.StartMinimized;
        CloseToTray = _settings.CloseToTray;
        AutoLogin = _settings.AutoLogin;
        RclonePath = _settings.RclonePath;
        _ = RefreshRcloneStatusAsync();
        var db = _settings.Database;
        SelectedDatabaseType = DatabaseTypes.FirstOrDefault(o => o.Value == (db.IsPostgres ? "postgres" : "sqlite"))
                               ?? DatabaseTypes[0];
        IsPostgresSelected = db.IsPostgres;
        PgHost = db.Host;
        PgPort = db.Port;
        PgUser = db.User;
        PgPassword = db.Password;
        PgName = db.Name;
        DbStatusText = "";
        LaunchOnSystemStartup = AutostartHelper.IsEnabled();
        SelectedLanguage = Languages.FirstOrDefault(l => l.Code == _settings.Language) ?? Languages[0];
        StatusText = Localizer.Get("set.resetDone");
    }

    /// <summary>把表单里的数据库字段整理成持久化配置；PostgreSQL 字段在选中时做基本校验。</summary>
    private bool TryBuildDatabaseSettings(out DesktopDatabaseSettings db, out string error)
    {
        error = "";
        var type = string.Equals(SelectedDatabaseType?.Value, "postgres", StringComparison.OrdinalIgnoreCase)
            ? "postgres"
            : "sqlite";
        var host = string.IsNullOrWhiteSpace(PgHost) ? "localhost" : PgHost.Trim();
        var port = PgPort is > 0 and <= 65535 ? PgPort : 5432;
        var user = string.IsNullOrWhiteSpace(PgUser) ? "postgres" : PgUser.Trim();
        var name = string.IsNullOrWhiteSpace(PgName) ? "openlist" : PgName.Trim();
        db = new DesktopDatabaseSettings
        {
            Type = type,
            Host = host,
            Port = port,
            User = user,
            Password = PgPassword ?? "",
            Name = name,
        };
        if (type == "postgres")
        {
            if (string.IsNullOrWhiteSpace(PgHost))
            {
                error = Localizer.Get("set.dbInvalidHost");
                return false;
            }
            if (PgPort is <= 0 or > 65535)
            {
                error = Localizer.Get("set.dbInvalidPort");
                return false;
            }
            if (string.IsNullOrWhiteSpace(PgUser))
            {
                error = Localizer.Get("set.dbInvalidUser");
                return false;
            }
            if (string.IsNullOrWhiteSpace(PgName))
            {
                error = Localizer.Get("set.dbInvalidName");
                return false;
            }
        }
        return true;
    }

    private void ApplyDatabaseToSettings(DesktopDatabaseSettings db)
    {
        _settings.Database = db;
        PgHost = db.Host;
        PgPort = db.Port;
        PgUser = db.User;
        PgPassword = db.Password;
        PgName = db.Name;
    }

    /// <summary>应用数据库配置并重启核心（普通切换：不搬运数据）。</summary>
    [RelayCommand]
    private async Task ApplyDatabaseAsync()
    {
        if (IsMigratingDatabase) return;
        if (!TryBuildDatabaseSettings(out var db, out var error))
        {
            DbStatusText = error;
            return;
        }
        IsMigratingDatabase = true;
        try
        {
            ApplyDatabaseToSettings(db);
            _settings.Save();
            DbStatusText = Localizer.Get("set.dbRestarting");
            await _core.RestartAsync();
            DbStatusText = _core.Status == CoreStatus.Running
                ? Localizer.Get("set.dbApplied")
                : Localizer.Get("set.dbApplyFailed");
            _log.Info(LogSources.Settings, DbStatusText);
        }
        catch (Exception ex)
        {
            DbStatusText = Localizer.Format("set.dbApplyFailedDetail", ex.Message);
            _log.Error(LogSources.Settings, DbStatusText);
        }
        finally
        {
            IsMigratingDatabase = false;
        }
    }

    /// <summary>把当前 SQLite 数据迁移到 PostgreSQL，成功后切换配置并重启核心。</summary>
    [RelayCommand]
    private async Task MigrateToPostgresAsync()
    {
        if (IsMigratingDatabase) return;
        if (!string.Equals(SelectedDatabaseType?.Value, "postgres", StringComparison.OrdinalIgnoreCase))
        {
            DbStatusText = Localizer.Get("set.dbSelectPostgres");
            return;
        }
        if (!TryBuildDatabaseSettings(out var db, out var error))
        {
            DbStatusText = error;
            return;
        }

        IsMigratingDatabase = true;
        var wasRunning = _core.Status is CoreStatus.Running or CoreStatus.Starting;
        try
        {
            DbStatusText = Localizer.Get("set.dbMigrateStopping");
            if (wasRunning) await _core.StopAsync();

            DbStatusText = Localizer.Get("set.dbMigrating");
            _log.Info(LogSources.Settings,
                Localizer.Format("set.dbMigrateStart", db.Host, db.Port, db.Name));
            var result = await _migration.MigrateSqliteToPostgresAsync(db, line =>
            {
                if (!string.IsNullOrWhiteSpace(line))
                    _log.Info(LogSources.Settings, line);
            });

            if (!result.Success)
            {
                DbStatusText = Localizer.Format("set.dbMigrateFailed", result.ErrorSummary);
                _log.Error(LogSources.Settings, DbStatusText);
                if (wasRunning) await _core.StartAsync();
                return;
            }

            ApplyDatabaseToSettings(db);
            _settings.Save();
            DbStatusText = Localizer.Get("set.dbMigrateDone");
            _log.Info(LogSources.Settings, DbStatusText);
            if (wasRunning || _settings.AutoStartCore) await _core.StartAsync();
        }
        catch (Exception ex)
        {
            DbStatusText = Localizer.Format("set.dbMigrateFailed", ex.Message);
            _log.Error(LogSources.Settings, DbStatusText);
            if (wasRunning && _core.Status == CoreStatus.Stopped) await _core.StartAsync();
        }
        finally
        {
            IsMigratingDatabase = false;
        }
    }

    [RelayCommand]
    private void ResetCorePath()
    {
        CoreExePath = "";
        Save();
        var resolved = _core.ResolveCorePath();
        StatusText = resolved is null
            ? Localizer.Get("set.coreAutoFailed")
            : Localizer.Format("set.coreAutoOk", resolved);
    }

    /// <summary>核心的 <c>SocketsHttpHandler</c> 认可的代理协议。</summary>
    private static readonly string[] ProxySchemes = ["http", "https", "socks4", "socks4a", "socks5"];

    /// <summary>
    /// 校验并规范化代理地址：空 / <c>none</c> / <c>direct</c> 表示不配置；
    /// 其余必须是带主机名的绝对 URI，且协议在 <see cref="ProxySchemes"/> 之内。
    /// 规范化结果只保留 <c>scheme://host:port</c>，与核心端 <c>MediaProxy.Parse</c> 一致。
    /// </summary>
    private static bool TryNormalizeProxy(string raw, out string normalized)
    {
        normalized = raw.Trim();
        if (normalized.Length == 0) return true;
        if (normalized.Equals("none", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("direct", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            normalized = "";
            return true;
        }

        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri)) return false;
        if (!ProxySchemes.Contains(uri.Scheme, StringComparer.OrdinalIgnoreCase)) return false;
        if (string.IsNullOrEmpty(uri.Host)) return false;

        normalized = uri.GetLeftPart(UriPartial.Authority);
        return true;
    }

    /// <summary>
    /// 内置管理员的登录名。以本机记录（<see cref="AppSettings.AdminUsername"/>）为准，
    /// 未记录时退化为 <c>admin</c> —— 首次自动建号可能用了别的名字，硬编码会让改密失败。
    /// </summary>
    private string AdminLoginName() =>
        string.IsNullOrWhiteSpace(_settings.AdminUsername) ? "admin" : _settings.AdminUsername.Trim();

    /// <summary>
    /// 修改内置管理员密码。
    ///
    /// 流程是「用当前密码登录 → 换token → 调 reset_admin_password」：服务端把内置 admin
    /// 设为不可删除 / 不可改名 / 不可降权，所以它的密码就是唯一的恢复入口；这里让用户
    /// 在桌面端直接完成「验证旧密码 + 设置新密码」，不必先去网页端登录。
    ///
    /// 登录只为换取临时 token，成功后立即恢复原有登录态，避免顶掉用户当前的会话。
    /// </summary>
    [RelayCommand]
    private async Task ChangeAdminPasswordAsync()
    {
        if (IsChangingAdminPassword) return;

        if (string.IsNullOrWhiteSpace(AdminPasswordNew))
        {
            StatusText = Localizer.Get("set.adminPwdTooShort");
            return;
        }
        if (AdminPasswordNew.Length < 4)
        {
            StatusText = Localizer.Get("set.adminPwdTooShort");
            return;
        }
        if (!string.Equals(AdminPasswordNew, AdminPasswordConfirm, StringComparison.Ordinal))
        {
            StatusText = Localizer.Get("set.adminPwdMismatch");
            return;
        }
        if (_core.Status != CoreStatus.Running)
        {
            StatusText = Localizer.Get("set.adminPwdCoreDown");
            return;
        }

        IsChangingAdminPassword = true;
        // 记住原登录态：登录只为换 token，成功后要还原。
        var previousToken = _settings.AuthToken;
        try
        {
            // 复用桌面端已保存的 token（若用户此前在网页端登录过）则无需重新验证旧密码；
            // 没有 token 时才要求输入当前密码来换一个。
            if (string.IsNullOrEmpty(previousToken))
            {
                if (string.IsNullOrWhiteSpace(AdminPassword))
                {
                    StatusText = Localizer.Get("set.adminPwdNeedLogin");
                    return;
                }
                _api.ServerUrl = _settings.ServerUrl;
                await _api.LoginAsync(AdminLoginName(), AdminPassword, null);
            }
            else
            {
                _api.SetToken(previousToken);
            }

            await _api.ResetAdminPasswordAsync(AdminPasswordNew);

            // 关键一步：把新密码写回本机凭据。主页「登录凭据」卡片与「复制密码」读的都是
            // AppSettings.AdminPassword，不回写就会继续展示/复制已经失效的旧密码 ——
            // 表现就是「桌面端改了密码，首页没同步」。Save() 会广播 AdminCredentialsChanged，
            // 主页据此立即刷新；下次自动登录也才能用上新密码。
            _settings.AdminPassword = AdminPasswordNew;
            _settings.Save();

            StatusText = Localizer.Get("set.adminPwdDone");
            _log.Info(LogSources.Settings, Localizer.Get("set.adminPwdDone"));
            // 清空输入框，避免密码留在内存/界面上。
            AdminPassword = "";
            AdminPasswordNew = "";
            AdminPasswordConfirm = "";
        }
        catch (Exception ex)
        {
            // ApiException 的 message 已是服务端返回的可读文案（如
            // "password must be at least 4 characters"），直接展示即可。
            StatusText = Localizer.Format("set.adminPwdFailed", ex.Message);
            _log.Error(LogSources.Settings, Localizer.Format("set.adminPwdFailed", ex.Message));
        }
        finally
        {
            // 无论成败都还原登录态：临时登录只用于换 token。
            _api.SetToken(previousToken);
            IsChangingAdminPassword = false;
        }
    }
}
