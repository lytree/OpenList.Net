using System.CommandLine;
using System.CommandLine.Invocation;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using OpenList.Core.Configuration;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;

namespace OpenList.Cli;

/// <summary>
/// 运维 CLI，镜像 Go 版 <c>openlist</c> 的 <c>cmd/</c> 目录：<c>admin</c> / <c>storage</c> /
/// <c>cancel2fa</c>，另有排障用的 <c>doctor</c> / <c>diagnostics</c> / <c>version</c>。
/// 参数解析交给 System.CommandLine，带子命令时执行运维操作，
/// 裸跑时启动 Web Server（与 Go 的行为一致）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么改密必须能脱离 Web 层。</b>内置管理员被刻意设为不可删除 / 不可改名 / 不可降权，
/// 它的密码就是唯一的恢复入口。若改密只能走需要服务在线 + 有效 token 的 API，那么
/// 「端口被占」「存储驱动导致启动崩溃」「token 丢失」时就彻底失管。本 CLI 直连数据库。
/// </para>
/// <para>
/// <b>为什么不复用 StorageService。</b>它依赖 <c>MountService</c>，构造时就会加载并挂载
/// 全部存储驱动 —— 运维只想改个密码，却因为某个驱动（比如需要网络可达的 S3）挂载失败而
/// 命令直接失败。这里只操作数据库行，不碰文件系统。
/// </para>
/// </remarks>
public static class Program
{
    /// <summary>进程退出码：成功。</summary>
    public const int ExitOk = 0;
    /// <summary>进程退出码：用法错误或操作失败。</summary>
    public const int ExitFail = 1;

    /// <summary>密码最小长度（与 Web 安装向导一致，对齐 Go 的 &gt;= 4）。</summary>
    private const int MinPasswordLength = 4;

    public static async Task<int> Main(string[] args)
    {
        var root = BuildRootCommand();

        // 裸跑（无子命令）时启动 Web Server —— System.CommandLine 对「无子命令且无 action」
        // 只会打印帮助，因此先自行判断，再交回解析器。
        if (args.Length == 0)
            return await StartServerAsync(null, null);

        return await root.Parse(args).InvokeAsync();
    }

    // ---------------- 命令树 ----------------

    private static RootCommand BuildRootCommand()
    {
        // 启动参数（不带子命令时生效）：目前只有出站代理。放在 root 上而不是子命令里，
        // 是因为它们描述「怎么起服务」，与 admin/storage 这些运维动作无关。
        var proxy = new Option<string?>("--proxy")
        {
            Description = "媒体出站代理（刮削 / 封面 / 字幕 / 找资源），如 http://127.0.0.1:7890、" +
                          "socks5://127.0.0.1:1080；none / direct 表示直连（默认）",
        };
        var proxyBypass = new Option<string?>("--proxy-bypass")
        {
            Description = "代理直连名单，逗号分隔；支持 *.example.com 这类子域通配",
        };

        var root = new RootCommand("OpenList 运维命令行工具。裸跑则启动 Web 服务。")
        {
            Subcommands =
            {
                BuildAdminCommand(),
                BuildStorageCommand(),
                BuildCancel2FaCommand(),
                BuildDbCommand(),
                BuildDoctorCommand(),
                BuildDiagnosticsCommand(),
                BuildVersionCommand(),
            },
        };
        root.Options.Add(proxy);
        root.Options.Add(proxyBypass);
        // 没有任何子命令时（只给了 --proxy 等启动参数，或带了 --help）落到这里：
        // 与裸跑同义 —— 拉起核心，并把代理参数原样传下去。
        root.SetAction((ctx, _) =>
            StartServerAsync(ctx.GetValue(proxy), ctx.GetValue(proxyBypass)));
        return root;
    }

    // ---------------- admin ----------------

    private static Command BuildAdminCommand()
    {
        var cmd = new Command("admin", "查看管理员信息 / 设置管理员密码");

        var info = new Command("info", "显示管理员账号名、是否内置与禁用状态");
        info.SetAction(async (_, ct) => await PrintAdminInfoAsync(ct));

        var setPwd = new Command("set", "设置管理员密码");
        var password = new Argument<string>("password") { Description = "新的明文密码" };
        setPwd.Arguments.Add(password);
        setPwd.SetAction(async (ctx, ct) =>
            await SetPasswordAsync(ctx.GetValue(password), ct));

        var random = new Command("random", "生成 12 位随机密码并应用（避开易混淆字符）");
        random.SetAction(async (_, ct) => await SetPasswordAsync(GeneratePassword(), ct));

        cmd.Subcommands.Add(info);
        cmd.Subcommands.Add(setPwd);
        cmd.Subcommands.Add(random);
        cmd.SetAction((_, _) => Task.FromResult(ExitFail)); // 缺子命令 → 打印用法
        return cmd;
    }

    /// <summary>
    /// 设置内置管理员密码。直接定位「内置且是管理员」的行并重写哈希 —— 走服务层需要把整个
    /// UserService 的依赖（配置 + TimeProvider）拉进来，而这里只需要 DbContext。
    /// </summary>
    private static async Task<int> SetPasswordAsync(string? password, CancellationToken ct)
    {
        if (password is null || password.Length < MinPasswordLength)
        {
            Console.Error.WriteLine($"password must be at least {MinPasswordLength} characters");
            return ExitFail;
        }

        // 走 OpenDbAsync：它会先确保 schema 与内置 admin 存在，全新机器上第一条命令也能用。
        var (db, _) = await OpenDbAsync();
        await using var _ = db;

        // 单用户产品：库里至多一个账号，直接取 Id 最小的那条。
        var admin = await db.Users.OrderBy(u => u.Id).FirstOrDefaultAsync(ct);
        if (admin is null)
        {
            Console.Error.WriteLine(
                "No admin account exists yet. Finish setup in the web UI " +
                "(POST /api/public/init/setup), or set OpenList__AdminPassword before the " +
                "first start and run this command again.");
            return ExitFail;
        }

        admin.PasswordHash = UserService.HashPassword(password);
        // 改密即解锁：忘记密码时管理员很可能已被禁用。
        admin.Disabled = false;
        admin.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);

        // 明文只打控制台，绝不写日志文件（对齐 Go 版 initAdmin 的处理）。
        Console.WriteLine("Admin user updated:");
        Console.WriteLine($"  username: {admin.Username}");
        Console.WriteLine($"  password: {password}");
        return ExitOk;
    }

    private static async Task<int> PrintAdminInfoAsync(CancellationToken ct)
    {
        var (db, _) = await OpenDbAsync();
        await using var _ = db;

        var admin = await db.Users.AsNoTracking()
            .OrderBy(u => u.Id)
            .FirstOrDefaultAsync(ct);
        if (admin is null)
        {
            Console.Error.WriteLine(
                "No admin account exists yet. Finish setup in the web UI, " +
                "or set OpenList__AdminPassword before the first start.");
            return ExitFail;
        }

        Console.WriteLine($"Admin user's username: {admin.Username}");
        Console.WriteLine($"  disabled: {(admin.Disabled ? "yes" : "no")}");
        Console.WriteLine("The password is stored as a hash and cannot be recovered.");
        Console.WriteLine("Reset it with a random value:  openlist admin random");
        Console.WriteLine("Or set a specific one:         openlist admin set NEW_PASSWORD");
        return ExitOk;
    }

    // ---------------- storage ----------------

    private static Command BuildStorageCommand()
    {
        var cmd = new Command("storage", "列出 / 查看 / 启用 / 禁用 / 删除存储");

        var list = new Command("list", "列出所有存储");
        list.SetAction(async (_, ct) => await ListStoragesAsync(ct));

        var info = new Command("info", "查看单个存储的详情（凭据已脱敏）");
        var infoTarget = new Argument<string>("id-or-mount-path")
        {
            Description = "存储 id 或挂载路径，如 3 / /local",
        };
        info.Arguments.Add(infoTarget);
        info.SetAction(async (ctx, ct) => await ShowStorageInfoAsync(ctx.GetValue(infoTarget), ct));

        var enable = new Command("enable", "按挂载路径启用一个存储");
        var enablePath = new Argument<string>("mount-path") { Description = "挂载路径，如 /local" };
        enable.Arguments.Add(enablePath);
        enable.SetAction(async (ctx, ct) =>
            await SetStorageDisabledAsync(ctx.GetValue(enablePath), disabled: false, ct));

        var disable = new Command("disable", "按挂载路径禁用一个存储");
        var mountPath = new Argument<string>("mount-path") { Description = "挂载路径，如 /local" };
        disable.Arguments.Add(mountPath);
        disable.SetAction(async (ctx, ct) =>
            await SetStorageDisabledAsync(ctx.GetValue(mountPath), disabled: true, ct));

        var delete = new Command("delete", "按 id 删除存储（默认交互确认）");
        var id = new Argument<long>("id") { Description = "存储 id" };
        var force = new Option<bool>("--force", "-f") { Description = "跳过确认直接删除" };
        delete.Arguments.Add(id);
        delete.Options.Add(force);
        delete.SetAction(async (ctx, ct) =>
            await DeleteStorageAsync(ctx.GetValue(id), ctx.GetValue(force), ct));

        cmd.Subcommands.Add(list);
        cmd.Subcommands.Add(info);
        cmd.Subcommands.Add(enable);
        cmd.Subcommands.Add(disable);
        cmd.Subcommands.Add(delete);
        cmd.SetAction((_, _) => Task.FromResult(ExitFail));
        return cmd;
    }

    private static async Task<int> ListStoragesAsync(CancellationToken ct)
    {
        var (db, _) = await OpenDbAsync();
        await using var _ = db;

        var all = await db.Storages.AsNoTracking()
            .OrderBy(s => s.Order).ThenBy(s => s.Id)
            .ToListAsync(ct);
        if (all.Count == 0)
        {
            Console.WriteLine("No storages found.");
            return ExitOk;
        }

        Console.WriteLine($"{"ID",-6}{"MOUNT PATH",-30}{"DRIVER",-22}{"STATUS",-10}");
        foreach (var s in all)
            Console.WriteLine(
                $"{s.Id,-6}{Truncate(s.MountPath, 29),-30}{Truncate(s.Driver, 21),-22}{(s.Disabled ? "disabled" : "enabled"),-10}");
        Console.WriteLine($"Total: {all.Count}");
        return ExitOk;
    }

    private static async Task<int> SetStorageDisabledAsync(string? mountPath, bool disabled, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(mountPath))
        {
            Console.Error.WriteLine(
                $"a mount path is required: openlist storage {(disabled ? "disable" : "enable")} <mount-path>");
            return ExitFail;
        }

        var (db, _) = await OpenDbAsync();
        await using var _ = db;

        var storage = await db.Storages.FirstOrDefaultAsync(s => s.MountPath == mountPath, ct);
        if (storage is null)
        {
            Console.Error.WriteLine($"storage not found for mount path: {mountPath}");
            return ExitFail;
        }

        if (storage.Disabled == disabled)
        {
            Console.WriteLine(
                $"Storage with mount path [{mountPath}] is already {(disabled ? "disabled" : "enabled")}");
            return ExitOk;
        }

        storage.Disabled = disabled;
        storage.Modified = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        Console.WriteLine(
            $"Storage with mount path [{mountPath}] has been {(disabled ? "disabled" : "enabled")}");
        return ExitOk;
    }

    /// <summary>
    /// 查看单条存储。凭据类字段（password / token / secret …）一律脱敏 ——
    /// 这个命令的输出经常被贴进 issue，不能顺手把 Addition 原文带出去。
    /// </summary>
    private static async Task<int> ShowStorageInfoAsync(string? target, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            Console.Error.WriteLine("an id or mount path is required: openlist storage info <id|mount-path>");
            return ExitFail;
        }

        var (db, _) = await OpenDbAsync();
        await using var _ = db;

        Storage? storage = long.TryParse(target, out var id)
            ? await db.Storages.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct)
            : await db.Storages.AsNoTracking().FirstOrDefaultAsync(s => s.MountPath == target, ct);
        if (storage is null)
        {
            Console.Error.WriteLine($"storage not found: {target}");
            return ExitFail;
        }

        Console.WriteLine($"Storage {storage.Id}");
        Console.WriteLine($"  mount path: {storage.MountPath}");
        Console.WriteLine($"  driver:     {storage.Driver}");
        Console.WriteLine($"  disabled:   {(storage.Disabled ? "yes" : "no")}");
        Console.WriteLine($"  status:     {storage.Status}");
        Console.WriteLine($"  order:      {storage.Order}");
        Console.WriteLine($"  remark:     {(string.IsNullOrEmpty(storage.Remark) ? "—" : storage.Remark)}");
        Console.WriteLine($"  modified:   {storage.Modified:yyyy-MM-dd HH:mm:ss zzz}");
        Console.WriteLine("  addition (secrets masked):");
        foreach (var line in SecretMask.MaskJson(storage.Addition).Split('\n'))
            Console.WriteLine($"    {line.TrimEnd('\r')}");
        return ExitOk;
    }

    private static async Task<int> DeleteStorageAsync(long id, bool force, CancellationToken ct)
    {
        // 删除会连带丢掉该存储的凭据配置，不可撤销 —— 除非显式 --force，否则交互确认。
        if (!force)
        {
            Console.Write($"Are you sure you want to delete storage with id [{id}]? [y/N]: ");
            var confirm = Console.ReadLine();
            if (!string.Equals(confirm?.Trim(), "y", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("Delete operation cancelled.");
                return ExitOk;
            }
        }

        var (db, _) = await OpenDbAsync();
        await using var _ = db;

        var target = await db.Storages.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (target is null)
        {
            Console.Error.WriteLine($"storage not found: {id}");
            return ExitFail;
        }
        db.Storages.Remove(target);
        await db.SaveChangesAsync(ct);
        Console.WriteLine($"Storage with id [{id}] has been deleted");
        return ExitOk;
    }

    // ---------------- cancel2fa ----------------

    private static Command BuildCancel2FaCommand()
    {
        var cmd = new Command("cancel2fa", "关闭某用户的两步验证（验证器丢失时的救援）");
        var username = new Argument<string>("username") { Description = "用户名" };
        cmd.Arguments.Add(username);
        cmd.SetAction(async (ctx, ct) => await Cancel2FaAsync(ctx.GetValue(username), ct));
        return cmd;
    }

    private static async Task<int> Cancel2FaAsync(string? username, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(username))
        {
            Console.Error.WriteLine("a username is required: openlist cancel2fa <username>");
            return ExitFail;
        }

        var (db, _) = await OpenDbAsync();
        await using var _ = db;

        var user = await db.Users.FirstOrDefaultAsync(u => u.Username == username, ct);
        if (user is null)
        {
            Console.Error.WriteLine($"user not found: {username}");
            return ExitFail;
        }
        if (!user.TwoFactorEnabled)
        {
            Console.WriteLine($"User [{user.Username}] does not have two-factor authentication enabled");
            return ExitOk;
        }

        user.TwoFactorEnabled = false;
        user.TwoFactorSecret = null;
        user.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        Console.WriteLine($"Two-factor authentication has been disabled for user [{user.Username}]");
        return ExitOk;
    }

    // ---------------- db（跨数据库迁移） ----------------

    private static Command BuildDbCommand()
    {
        var cmd = new Command("db", "数据库工具：把 SQLite 数据迁移到 PostgreSQL");

        var migrate = new Command("migrate",
            "把 SQLite 数据迁移到 PostgreSQL（目标连接取配置 Database.*，可用 OpenList__Database__* 覆盖）");
        var source = new Option<string?>("--source")
        {
            Description = "SQLite 数据库文件路径（默认取配置里的 Database.DBFile）",
        };
        var overwrite = new Option<bool>("--overwrite")
        {
            Description = "目标数据库非空时先清空再迁移",
        };
        migrate.Options.Add(source);
        migrate.Options.Add(overwrite);
        migrate.SetAction(async (ctx, ct) =>
            await MigrateDatabaseAsync(ctx.GetValue(source), ctx.GetValue(overwrite), ct));

        cmd.Subcommands.Add(migrate);
        cmd.SetAction((_, _) => Task.FromResult(ExitFail)); // 缺子命令 → 打印用法
        return cmd;
    }

    /// <summary>
    /// 把 SQLite 数据完整迁移到 PostgreSQL。目标库不存在时自动创建；目标结构通过
    /// PostgreSQL 迁移程序集建立，再按 EF 模型逐表复制（含自增序列对齐）。
    /// </summary>
    private static async Task<int> MigrateDatabaseAsync(string? sourcePath, bool overwrite, CancellationToken ct)
    {
        var config = LoadConfiguration(createDirectory: false);
        var target = config.Database;
        if (string.IsNullOrWhiteSpace(target.Host) || string.IsNullOrWhiteSpace(target.User) ||
            string.IsNullOrWhiteSpace(target.Name))
        {
            Console.Error.WriteLine(
                "PostgreSQL target is not configured. Set OpenList__Database__Host/User/Password/Name " +
                "(or Database.* in appsettings.json).");
            return ExitFail;
        }
        if (target.Port is <= 0 or > 65535)
        {
            Console.Error.WriteLine($"Invalid PostgreSQL port: {target.Port}");
            return ExitFail;
        }

        var sqliteFile = string.IsNullOrWhiteSpace(sourcePath)
            ? config.Database.DBFile
            : sourcePath.Trim();
        if (!Path.IsPathRooted(sqliteFile)) sqliteFile = Path.GetFullPath(sqliteFile);
        if (!File.Exists(sqliteFile))
        {
            Console.Error.WriteLine($"SQLite source database not found: {sqliteFile}");
            return ExitFail;
        }

        var prefix = string.IsNullOrWhiteSpace(target.TablePrefix) ? "x_" : target.TablePrefix;
        var sourceDbConfig = new DatabaseConfig
        {
            Type = "sqlite",
            DBFile = sqliteFile,
            TablePrefix = prefix,
        };
        var targetDbConfig = new DatabaseConfig
        {
            Type = "postgres",
            Host = target.Host,
            Port = target.Port <= 0 ? 5432 : target.Port,
            User = target.User,
            Password = target.Password,
            Name = target.Name,
            TablePrefix = prefix,
        };

        Console.WriteLine($"Source (SQLite):      {sqliteFile}");
        Console.WriteLine($"Target (PostgreSQL):  {targetDbConfig.Host}:{targetDbConfig.Port}/{targetDbConfig.Name}");

        try
        {
            await DatabaseMigrator.EnsurePostgresDatabaseExistsAsync(targetDbConfig, ct);
            var sourceOptions = BuildDbContextOptions(sourceDbConfig);
            var targetOptions = BuildDbContextOptions(targetDbConfig);
            await using var sourceDb = new OpenListDbContext(sourceOptions, sourceDbConfig);
            await using var targetDb = new OpenListDbContext(targetOptions, targetDbConfig);

            var result = await DatabaseMigrator.MigrateAsync(
                sourceDb, targetDb, overwrite,
                progress: line => Console.WriteLine($"  {line}"), ct);

            if (result.SkippedSourceTables.Count > 0)
                Console.WriteLine($"Skipped tables missing in source: {string.Join(", ", result.SkippedSourceTables)}");
            Console.WriteLine($"Migration completed: {result.TotalRows} rows across {result.Tables.Count} tables.");
            return ExitOk;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Migration failed: {ex.Message}");
            return ExitFail;
        }
    }

    // ---------------- doctor / diagnostics / version ----------------

    private static Command BuildDoctorCommand()
    {
        var cmd = new Command("doctor", "检查配置 / 数据库 / 迁移 / 管理员 / 存储 / 服务端 / 日志 / 端口");
        cmd.SetAction(async (_, ct) => await Diagnostics.RunDoctorAsync(ct));
        return cmd;
    }

    private static Command BuildDiagnosticsCommand()
    {
        var cmd = new Command("diagnostics", "导出诊断包（报告 + 脱敏配置 + 最近日志）");
        var output = new Option<string>("--output", "-o")
        {
            Description = "输出 zip 路径（默认写到当前目录）",
        };
        cmd.Options.Add(output);
        cmd.SetAction(async (ctx, ct) =>
            await Diagnostics.RunDiagnosticsAsync(ctx.GetValue(output), ct));
        return cmd;
    }

    private static Command BuildVersionCommand()
    {
        var cmd = new Command("version", "显示 CLI 与服务端的版本信息");
        cmd.SetAction((_, _) => Task.FromResult(PrintVersion()));
        return cmd;
    }

    private static int PrintVersion()
    {
        var (version, commit) = CliVersion.Current;
        Console.WriteLine(
            $"openlist {version}{(commit.Length > 0 ? $" ({CliVersion.Short(commit)})" : "")}");
        Console.WriteLine(
            $"  runtime: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription} · " +
            $"{System.Runtime.InteropServices.RuntimeInformation.OSDescription} · " +
            $"{System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}");

        var (dir, exeName) = LocateServer();
        if (dir is null)
        {
            Console.WriteLine("  server:  not found (run from a release bundle or next to OpenList.Server)");
            return ExitOk;
        }

        var path = Path.Combine(dir, exeName);
        var (serverVersion, serverCommit) = CliVersion.FromFile(path);
        Console.WriteLine(
            $"  server:  {path} ({serverVersion}" +
            $"{(serverCommit.Length > 0 ? $" @ {CliVersion.Short(serverCommit)}" : "")})");
        return ExitOk;
    }

    // ---------------- DbContext ----------------

    /// <summary>
    /// 打开数据库连接，顺带确保 schema 与内置 admin 存在 —— CLI 也走完整的建库流程，
    /// 这样全新机器上的第一条命令就能把 admin 建出来。
    /// </summary>
    private static async Task<(OpenListDbContext Db, AppConfiguration Config)> OpenDbAsync()
    {
        var config = LoadConfiguration();
        var options = BuildDbContextOptions(config);
        var db = new OpenListDbContext(options, config.Database);
        // devMode=false：CLI 是运维入口，不该因为本地是 Development 就替用户定下密码。
        // 首次部署请走 Web 安装向导，或显式设置 OpenList__AdminPassword 后再运行 CLI。
        await DbInitializer.InitializeAsync(db, config, devMode: false);
        return (db, config);
    }

    // ---------------- 启动 Server ----------------

    /// <summary>
    /// 裸跑时启动 Web Server，对齐 Go 的 <c>openlist</c> 无子命令即起服务。
    /// </summary>
    /// <param name="proxy">出站代理地址；null/空表示不传，核心按配置与环境变量决定。</param>
    /// <param name="proxyBypass">代理直连名单；null/空表示不传。</param>
    /// <remarks>
    /// 采用<em>拉起子进程</em>而非在当前进程里调用 Server 的入口点：两个 ASP.NET Host
    /// 共处一个进程会共享静态状态（实测直接触发 <c>DefaultHttpClientFactory</c> 的
    /// <see cref="NullReferenceException"/>），且原生库的探测基准是进程目录而非程序集目录。
    /// 子进程则与桌面端 <c>OpenListCoreService</c> 托管核心的做法一致，各 concerns 互不干扰。
    /// </remarks>
    private static async Task<int> StartServerAsync(string? proxy, string? proxyBypass)
    {
        var (serverDir, exeName) = LocateServer();
        if (serverDir is null)
        {
            Console.Error.WriteLine(
                "Could not locate the OpenList server to start. " +
                "In a release bundle use run.sh / run.bat, or run app/OpenList.Server directly.");
            return ExitFail;
        }

        var exe = Path.Combine(serverDir, exeName);
        Console.WriteLine($"Starting OpenList server: {exe}");
        Console.WriteLine("Press Ctrl+C to stop.");

        var psi = new System.Diagnostics.ProcessStartInfo(exe)
        {
            // 让服务端沿用它自己目录里的 appsettings.json 与相对路径（data/ 就在那儿）。
            WorkingDirectory = serverDir,
            UseShellExecute = false,
        };
        // 启动参数直接透传给核心（核心用 ASP.NET Core 的命令行配置提供器读 --proxy）。
        // 用 ArgumentList 而不是拼 Arguments 串：代理地址里可能有特殊字符，交给运行时转义。
        if (!string.IsNullOrWhiteSpace(proxy))
        {
            psi.ArgumentList.Add("--proxy");
            psi.ArgumentList.Add(proxy.Trim());
        }
        if (!string.IsNullOrWhiteSpace(proxyBypass))
        {
            psi.ArgumentList.Add("--proxy-bypass");
            psi.ArgumentList.Add(proxyBypass.Trim());
        }
        if (psi.ArgumentList.Count > 0)
            Console.WriteLine($"Core arguments: {string.Join(' ', psi.ArgumentList)}");
        // 转发 ASPNETCORE_URLS 等，让 CLI 侧的监听配置生效。
        foreach (var key in new[] { "ASPNETCORE_URLS", "ASPNETCORE_ENVIRONMENT", "DOTNET_ENVIRONMENT" })
        {
            var val = Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrEmpty(val)) psi.Environment[key] = val;
        }

        try
        {
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null)
            {
                Console.Error.WriteLine("Failed to start the server process.");
                return ExitFail;
            }
            await proc.WaitForExitAsync();
            return proc.ExitCode;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to start the server: {ex.Message}");
            return ExitFail;
        }
    }

    /// <summary>
    /// 定位 Server 可执行文件，返回 (所在目录, 文件名)。两种布局都要探：
    /// <list type="bullet">
    /// <item>与 CLI 同级 —— 开发态，或两者一起发布到同一目录；</item>
    /// <item><c>../app/</c> —— 发布包布局（<c>cli/</c> 与 <c>app/</c> 是兄弟目录，见
    /// <c>build/build.cs</c> 的 Bundle 任务）。</item>
    /// </list>
    /// </summary>
    internal static (string? Dir, string ExeName) LocateServer()
    {
        var isWindows = OperatingSystem.IsWindows();
        var exeName = isWindows ? "OpenList.Server.exe" : "OpenList.Server";
        var dirs = new[]
        {
            AppContext.BaseDirectory,
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "app")),
        };
        foreach (var dir in dirs)
        {
            if (File.Exists(Path.Combine(dir, exeName))) return (dir, exeName);
            // framework-dependent 构建下只有 dll，由 apphost 或 dotnet 启动。
            if (File.Exists(Path.Combine(dir, "OpenList.Server.dll"))) return (dir, exeName);
        }
        return (null, exeName);
    }

    // ---------------- 配置 ----------------

    /// <summary>appsettings.json 的约定位置（与 Server 一致：进程目录）。</summary>
    internal static string SettingsFilePath => Path.Combine(AppContext.BaseDirectory, "appsettings.json");

    /// <summary>
    /// 加载应用配置。与 Server 一致：<c>appsettings.json</c> ＋ <c>OpenList__</c> 前缀环境变量，
    /// 后者覆盖前者。
    /// </summary>
    /// <param name="createDirectory">
    /// 为 true 时会补建 SQLite 库文件所在目录（运维命令的既有行为）；
    /// 诊断命令传 false —— 排障不该顺手改文件系统。
    /// </param>
    internal static AppConfiguration LoadConfiguration(bool createDirectory = true)
    {
        // 用绝对路径而非 SetBasePath：后者需要额外的 FileExtensions 包，
        // 而这里只需要读一个固定文件。
        // 与 Server 一致：发布包把可编辑配置放在 exe 同级 config/ 下，优先于默认位置。
        var settingsPath = SettingsFilePath;
        var configDirSettings = Path.Combine(AppContext.BaseDirectory, "config", "appsettings.json");
        var builder = new ConfigurationBuilder()
            .AddJsonFile(settingsPath, optional: true, reloadOnChange: false);
        if (File.Exists(configDirSettings))
            builder.AddJsonFile(configDirSettings, optional: true, reloadOnChange: false);
        builder.AddEnvironmentVariables("OpenList__");

        var config = builder.Build().Get<AppConfiguration>() ?? new AppConfiguration();

        // SQLite 的 DBFile 相对路径按当前工作目录解析（与 Go 的 --data 语义一致）。
        if (createDirectory && !Path.IsPathRooted(config.Database.DBFile))
        {
            var dir = Path.GetDirectoryName(config.Database.DBFile);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
        }

        return config;
    }

    /// <summary>
    /// 按配置构建 DbContext 选项。SQLite 与 PostgreSQL 各绑定自己的迁移程序集，
    /// 与 <c>OpenList.Server/Program.cs</c> 保持一致。
    /// </summary>
    internal static DbContextOptions<OpenListDbContext> BuildDbContextOptions(AppConfiguration config)
        => BuildDbContextOptions(config.Database);

    internal static DbContextOptions<OpenListDbContext> BuildDbContextOptions(DatabaseConfig database)
    {
        var builder = new DbContextOptionsBuilder<OpenListDbContext>();
        if (IsPostgres(database.Type))
        {
            var cs = new Npgsql.NpgsqlConnectionStringBuilder
            {
                Host = database.Host,
                Port = database.Port <= 0 ? 5432 : database.Port,
                Username = database.User,
                Password = database.Password,
                Database = database.Name,
            }.ToString();
            builder.UseNpgsql(cs, npgsql => npgsql.MigrationsAssembly("OpenList.Migrations.Postgres"));
        }
        else
        {
            builder.UseSqlite($"Data Source={database.DBFile}",
                sqlite => sqlite.MigrationsAssembly("OpenList.Migrations.Sqlite"));
        }
        return builder.Options;
    }

    internal static bool IsPostgres(string type)
        => type.Equals("postgres", StringComparison.OrdinalIgnoreCase) ||
           type.Equals("postgresql", StringComparison.OrdinalIgnoreCase);

    // ---------------- helpers ----------------

    /// <summary>
    /// 生成 12 位随机密码。字符集刻意避开易混淆字符（0/O、1/l/I），因为这串密码通常要靠
    /// 日志或剪贴板转述（Go 版是 8 位）。
    /// </summary>
    internal static string GeneratePassword()
    {
        const string alphabet = "abcdefghijkmnopqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        return RandomNumberGenerator.GetString(alphabet, 12);
    }

    private static string Truncate(string? value, int max)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return value.Length <= max ? value : value[..(max - 1)] + "…";
    }
}
