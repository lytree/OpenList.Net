using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using OpenList.Core.Configuration;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;

namespace OpenList.Cli;

/// <summary>单条诊断结论的严重程度。</summary>
internal enum CheckStatus
{
    Ok,
    Warn,
    Fail,
}

/// <summary>一条可打印 / 可序列化的诊断结论。</summary>
internal sealed record CheckResult(string Name, CheckStatus Status, string Detail);

/// <summary>
/// <c>openlist doctor</c> / <c>openlist diagnostics</c> 的共享采集结果。
/// 采集只读：不建库、不迁移、不写设置，避免排障命令本身改变现场。
/// </summary>
internal sealed class DiagnosticsReport
{
    public AppConfiguration Config { get; init; } = new();
    public string ConfigPath { get; init; } = "";
    public bool ConfigFound { get; init; }
    public string? ServerDir { get; init; }
    public string? ServerPath { get; init; }
    public string? ServerVersion { get; init; }
    public string? ServerCommit { get; init; }
    public string DatabaseDisplay { get; init; } = "";
    public bool DatabaseAccessible { get; init; }
    public long DatabaseSizeBytes { get; init; }
    public List<string> AppliedMigrations { get; init; } = [];
    public List<string> PendingMigrations { get; init; } = [];
    public string? AdminUsername { get; init; }
    public bool AdminDisabled { get; init; }
    public List<Storage> Storages { get; init; } = [];
    public string? LogPath { get; init; }
    public List<CheckResult> Checks { get; init; } = [];
}

/// <summary>CLI 与服务端的版本信息解析（与 Server 的 <c>BuildInfo</c> 同一套规则）。</summary>
internal static class CliVersion
{
    public static (string Version, string Commit) Current { get; } =
        Parse(Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    /// <summary>从服务端可执行文件 / 程序集读取版本。取不到时返回 0.0.0。</summary>
    public static (string Version, string Commit) FromFile(string path)
    {
        try
        {
            return Parse(FileVersionInfo.GetVersionInfo(path).ProductVersion);
        }
        catch
        {
            return ("0.0.0", "");
        }
    }

    /// <summary>第一个 <c>+</c> 左边是 semver，右边是构建提交。</summary>
    public static (string Version, string Commit) Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ("0.0.0", "");
        var text = raw.Trim();
        var plus = text.IndexOf('+');
        if (plus < 0) return (text, "");
        var version = text[..plus].Trim();
        var commit = text[(plus + 1)..].Trim();
        return (version.Length == 0 ? "0.0.0" : version, commit);
    }

    /// <summary>显示的短提交（前 8 位）。</summary>
    public static string Short(string commit) =>
        commit.Length <= 8 ? commit : commit[..8];
}

/// <summary>
/// 敏感字段脱敏：诊断包与 <c>storage info</c> 共用。
/// 只按字段名判断，不猜测值的形态 —— 覆盖 password / secret / token / cookie / jwt / key 一类。
/// </summary>
internal static class SecretMask
{
    private static readonly string[] Fragments =
    [
        "password", "secret", "token", "cookie", "jwt",
        "accesskey", "access_key", "privatekey", "private_key", "apikey", "api_key",
    ];

    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
    };

    public static bool IsSensitive(string key) =>
        Fragments.Any(f => key.Contains(f, StringComparison.OrdinalIgnoreCase));

    /// <summary>把 JSON 中的敏感字段值替换为 <c>***</c>；解析失败时返回 <c>{}</c>。</summary>
    public static string MaskJson(string json)
    {
        try
        {
            var node = JsonNode.Parse(json);
            MaskNode(node);
            return node?.ToJsonString(Indented) ?? "{}";
        }
        catch
        {
            return "{}";
        }
    }

    private static void MaskNode(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToList())
                {
                    if (IsSensitive(key))
                    {
                        obj[key] = "***";
                        continue;
                    }
                    if (obj[key] is JsonObject or JsonArray)
                        MaskNode(obj[key]);
                }
                break;
            case JsonArray arr:
                foreach (var item in arr)
                    MaskNode(item);
                break;
        }
    }
}

/// <summary>doctor / diagnostics 的实现。</summary>
internal static class Diagnostics
{
    private static readonly JsonSerializerOptions ReportJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>单条日志最多带 2 MB，整包日志最多 5 MB。</summary>
    private const long PerLogLimit = 2 * 1024 * 1024;
    private const long LogBudget = 5 * 1024 * 1024;

    // ---------------- doctor ----------------

    public static async Task<int> RunDoctorAsync(CancellationToken ct)
    {
        var report = await CollectAsync(ct);

        var (version, commit) = CliVersion.Current;
        Console.WriteLine($"OpenList doctor — openlist {version}{(commit.Length > 0 ? $" ({CliVersion.Short(commit)})" : "")}");
        Console.WriteLine($"  {RuntimeInformation.FrameworkDescription} · {RuntimeInformation.OSDescription} · {RuntimeInformation.ProcessArchitecture}");
        Console.WriteLine();

        foreach (var check in report.Checks)
            Console.WriteLine($"[{Tag(check.Status)}] {check.Name}: {check.Detail}");

        var ok = report.Checks.Count(c => c.Status == CheckStatus.Ok);
        var warn = report.Checks.Count(c => c.Status == CheckStatus.Warn);
        var fail = report.Checks.Count(c => c.Status == CheckStatus.Fail);
        Console.WriteLine();
        Console.WriteLine($"Summary: {ok} ok, {warn} warning(s), {fail} failure(s)");

        return fail > 0 ? Program.ExitFail : Program.ExitOk;
    }

    private static string Tag(CheckStatus status) => status switch
    {
        CheckStatus.Ok => "ok  ",
        CheckStatus.Warn => "warn",
        _ => "fail",
    };

    // ---------------- diagnostics ----------------

    public static async Task<int> RunDiagnosticsAsync(string? output, CancellationToken ct)
    {
        var report = await CollectAsync(ct);
        var path = ResolveOutputPath(output);

        try
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            WriteText(zip, "report.json", JsonSerializer.Serialize(BuildReportObject(report), ReportJson));

            if (report.ConfigFound)
            {
                try
                {
                    WriteText(zip, "config.sanitized.json",
                        SecretMask.MaskJson(File.ReadAllText(report.ConfigPath)));
                }
                catch (Exception ex)
                {
                    WriteText(zip, "config.sanitized.json",
                        JsonSerializer.Serialize(new { error = ex.Message }, ReportJson));
                }
            }

            WriteLogs(zip, report);

            Console.WriteLine($"Diagnostics written to {path}");
            return Program.ExitOk;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to write diagnostics: {ex.Message}");
            return Program.ExitFail;
        }
    }

    private static string ResolveOutputPath(string? output)
    {
        var name = $"openlist-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip";
        if (string.IsNullOrWhiteSpace(output))
            return Path.Combine(Environment.CurrentDirectory, name);

        // 传的是已有目录（或以分隔符结尾）时，按时间戳命名放进去。
        if (Directory.Exists(output) || output.EndsWith(Path.DirectorySeparatorChar) ||
            output.EndsWith(Path.AltDirectorySeparatorChar))
            return Path.Combine(output, name);

        return output;
    }

    private static void WriteText(ZipArchive zip, string entryName, string text)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open());
        writer.Write(text);
    }

    private static void WriteLogs(ZipArchive zip, DiagnosticsReport report)
    {
        if (report.LogPath is null) return;
        var dir = Path.GetDirectoryName(report.LogPath);
        if (dir is null || !Directory.Exists(dir)) return;

        // 只带服务端日志目录里的 *.log（含滚动文件），从新到旧，总量有上限。
        var files = Directory.EnumerateFiles(dir, "*.log")
            .Select(f => new FileInfo(f))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Take(5);

        long budget = LogBudget;
        foreach (var file in files)
        {
            if (budget <= 0) break;
            var take = (int)Math.Min(Math.Min(file.Length, PerLogLimit), budget);
            if (take <= 0) continue;

            var entry = zip.CreateEntry($"logs/{file.Name}", CompressionLevel.Optimal);
            using var dst = entry.Open();
            using var src = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (src.Length > take) src.Seek(src.Length - take, SeekOrigin.Begin);
            src.CopyTo(dst);
            budget -= take;
        }
    }

    private static object BuildReportObject(DiagnosticsReport r)
    {
        var (cliVersion, cliCommit) = CliVersion.Current;
        return new
        {
            generatedAt = DateTimeOffset.Now,
            cli = new
            {
                version = cliVersion,
                commit = cliCommit,
                framework = RuntimeInformation.FrameworkDescription,
                os = RuntimeInformation.OSDescription,
                architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            },
            server = new
            {
                path = r.ServerPath,
                version = r.ServerVersion,
                commit = r.ServerCommit,
            },
            config = new
            {
                path = r.ConfigPath,
                found = r.ConfigFound,
                databaseType = r.Config.Database.Type,
                database = r.DatabaseDisplay,
                httpPort = r.Config.Scheme.HttpPort,
                distDir = r.Config.DistDir,
                logEnabled = r.Config.Log.Enable,
                logPath = r.LogPath,
            },
            database = new
            {
                accessible = r.DatabaseAccessible,
                sizeBytes = r.DatabaseSizeBytes,
                appliedMigrations = r.AppliedMigrations,
                pendingMigrations = r.PendingMigrations,
                admin = r.AdminUsername is null
                    ? null
                    : new { username = r.AdminUsername, disabled = r.AdminDisabled },
                storages = r.Storages.Select(s => new
                {
                    id = s.Id,
                    mountPath = s.MountPath,
                    driver = s.Driver,
                    disabled = s.Disabled,
                    status = s.Status,
                }),
            },
            checks = r.Checks.Select(c => new
            {
                name = c.Name,
                status = c.Status.ToString().ToLowerInvariant(),
                detail = c.Detail,
            }),
        };
    }

    // ---------------- 采集 ----------------

    private static async Task<DiagnosticsReport> CollectAsync(CancellationToken ct)
    {
        // doctor/diagnostics 不建目录、不建库：LoadConfiguration(createDirectory: false)。
        var config = Program.LoadConfiguration(createDirectory: false);
        var configPath = Program.SettingsFilePath;
        var configFound = File.Exists(configPath);
        if (!configFound)
        {
            var configDirPath = Path.Combine(AppContext.BaseDirectory, "config", "appsettings.json");
            if (File.Exists(configDirPath))
            {
                configPath = configDirPath;
                configFound = true;
            }
        }
        var checks = new List<CheckResult>();

        checks.Add(configFound
            ? new CheckResult("Config", CheckStatus.Ok, configPath)
            : new CheckResult("Config", CheckStatus.Warn,
                $"{configPath} not found — falling back to defaults and OpenList__ environment variables"));

        var (serverDir, exeName) = Program.LocateServer();
        string? serverPath = null;
        string? serverVersion = null;
        string? serverCommit = null;
        if (serverDir is null)
        {
            checks.Add(new CheckResult("Server", CheckStatus.Warn,
                "OpenList.Server not found next to the CLI or in ../app (release bundle layout)"));
        }
        else
        {
            serverPath = Path.Combine(serverDir, exeName);
            var (v, c) = CliVersion.FromFile(serverPath);
            serverVersion = v;
            serverCommit = c;
            checks.Add(new CheckResult("Server", CheckStatus.Ok,
                $"{serverPath} ({v}{(c.Length > 0 ? $" @ {CliVersion.Short(c)}" : "")})"));
        }

        var isPostgres = Program.IsPostgres(config.Database.Type);
        var databaseDisplay = isPostgres
            ? $"{config.Database.Host}:{config.Database.Port}/{config.Database.Name}"
            : Path.GetFullPath(config.Database.DBFile);

        var dbAccessible = false;
        long dbSize = 0;
        var applied = new List<string>();
        var pending = new List<string>();
        string? adminUsername = null;
        var adminDisabled = false;
        var storages = new List<Storage>();

        var databaseExists = isPostgres || File.Exists(databaseDisplay);
        if (!isPostgres)
        {
            if (!databaseExists)
            {
                checks.Add(new CheckResult("Database", CheckStatus.Warn,
                    $"{databaseDisplay} does not exist yet — finish setup in the web UI or start the server"));
            }
            else
            {
                dbSize = new FileInfo(databaseDisplay).Length;
                checks.Add(new CheckResult("Database", CheckStatus.Ok,
                    $"sqlite {databaseDisplay} ({FormatBytes(dbSize)})"));
            }
        }
        else
        {
            checks.Add(new CheckResult("Database", CheckStatus.Ok, $"postgres {databaseDisplay}"));
        }

        if (databaseExists)
        {
            try
            {
                await using var db = new OpenListDbContext(
                    Program.BuildDbContextOptions(config), config.Database);

                try
                {
                    applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToList();
                    pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToList();
                    dbAccessible = true;

                    checks.Add(applied.Count > 0
                        ? new CheckResult("Migrations", CheckStatus.Ok, $"{applied.Count} applied")
                        : new CheckResult("Migrations", CheckStatus.Warn,
                            "no applied migrations recorded (legacy EnsureCreated database?)"));

                    if (pending.Count > 0)
                        checks.Add(new CheckResult("Migrations", CheckStatus.Warn,
                            $"{pending.Count} pending — start the server to apply them"));
                }
                catch (Exception ex)
                {
                    checks.Add(new CheckResult("Migrations", CheckStatus.Warn,
                        $"could not read migration history: {ex.Message}"));
                }

                var admin = await db.Users.AsNoTracking().OrderBy(u => u.Id).FirstOrDefaultAsync(ct);
                if (admin is null)
                {
                    checks.Add(new CheckResult("Admin", CheckStatus.Warn,
                        "no admin account yet — open the web UI to run the setup wizard"));
                }
                else
                {
                    adminUsername = admin.Username;
                    adminDisabled = admin.Disabled;
                    checks.Add(admin.Disabled
                        ? new CheckResult("Admin", CheckStatus.Warn, $"{admin.Username} is disabled")
                        : new CheckResult("Admin", CheckStatus.Ok, admin.Username));
                }

                storages = await db.Storages.AsNoTracking()
                    .OrderBy(s => s.Order).ThenBy(s => s.Id).ToListAsync(ct);
                var disabled = storages.Count(s => s.Disabled);
                checks.Add(storages.Count == 0
                    ? new CheckResult("Storages", CheckStatus.Warn, "no storages configured")
                    : disabled > 0
                        ? new CheckResult("Storages", CheckStatus.Warn,
                            $"{storages.Count} total, {disabled} disabled")
                        : new CheckResult("Storages", CheckStatus.Ok, $"{storages.Count} enabled"));
            }
            catch (Exception ex)
            {
                checks.Add(new CheckResult("Database", CheckStatus.Fail,
                    $"could not open the database: {ex.Message}"));
            }
        }

        // 日志路径按服务端工作目录解析（发布包里是 app/，开发态是 CLI 的 bin 目录）。
        string? logPath = null;
        var logBase = serverDir ?? AppContext.BaseDirectory;
        if (config.Log.Enable)
        {
            logPath = Path.GetFullPath(config.Log.Name, logBase);
            checks.Add(File.Exists(logPath)
                ? new CheckResult("Logs", CheckStatus.Ok, $"{logPath} ({FormatBytes(new FileInfo(logPath).Length)})")
                : new CheckResult("Logs", CheckStatus.Warn, $"{logPath} does not exist yet"));
        }
        else
        {
            checks.Add(new CheckResult("Logs", CheckStatus.Ok, "file logging is disabled"));
        }

        var port = config.Scheme.HttpPort;
        if (port > 0)
        {
            try
            {
                using var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                listener.Stop();
                checks.Add(new CheckResult("HTTP port", CheckStatus.Ok, $"{port} is free"));
            }
            catch (SocketException)
            {
                checks.Add(new CheckResult("HTTP port", CheckStatus.Ok,
                    $"{port} is in use — the server may already be running"));
            }
        }

        return new DiagnosticsReport
        {
            Config = config,
            ConfigPath = configPath,
            ConfigFound = configFound,
            ServerDir = serverDir,
            ServerPath = serverPath,
            ServerVersion = serverVersion,
            ServerCommit = serverCommit,
            DatabaseDisplay = databaseDisplay,
            DatabaseAccessible = dbAccessible,
            DatabaseSizeBytes = dbSize,
            AppliedMigrations = applied,
            PendingMigrations = pending,
            AdminUsername = adminUsername,
            AdminDisabled = adminDisabled,
            Storages = storages,
            LogPath = logPath,
            Checks = checks,
        };
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024 * 1024 * 1024 => $"{bytes / (1024.0 * 1024 * 1024):0.0} GB",
        >= 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.0} MB",
        >= 1024 => $"{bytes / 1024.0:0.0} KB",
        _ => $"{bytes} B",
    };
}
