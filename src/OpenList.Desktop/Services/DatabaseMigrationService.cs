using System.Diagnostics;
using System.Text;
using OpenList.Desktop.Localization;

namespace OpenList.Desktop.Services;

/// <summary>桌面端执行数据库迁移的结果。</summary>
public sealed record DatabaseMigrationRunResult(int ExitCode, string Output, string Error)
{
    public bool Success => ExitCode == 0;

    public string ErrorSummary
    {
        get
        {
            var text = string.IsNullOrWhiteSpace(Error) ? Output : Error;
            var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return lines.Length == 0 ? $"exit code {ExitCode}" : lines[^1];
        }
    }
}

/// <summary>
/// 通过运维 CLI（<c>openlist db migrate</c>）把当前 SQLite 数据迁移到 PostgreSQL。
/// 复用 CLI 而不是在桌面进程里直接引用 EF/Npgsql：桌面端保持轻量，
/// 迁移逻辑与运维命令行共享同一套实现。
/// </summary>
public sealed class DatabaseMigrationService
{
    private readonly OpenListCoreService _core;

    public DatabaseMigrationService(OpenListCoreService core)
    {
        _core = core;
    }

    public async Task<DatabaseMigrationRunResult> MigrateSqliteToPostgresAsync(
        DesktopDatabaseSettings target,
        Action<string>? onOutput = null,
        CancellationToken ct = default)
    {
        var cli = _core.ResolveCliPath()
                  ?? throw new InvalidOperationException(Localizer.Get("set.dbMigrationMissingCli"));
        var workDir = _core.ResolveDataDir();

        var psi = new ProcessStartInfo
        {
            FileName = cli,
            WorkingDirectory = workDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (cli.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            psi.ArgumentList.Add(cli);
            psi.FileName = "dotnet";
        }
        psi.ArgumentList.Add("db");
        psi.ArgumentList.Add("migrate");

        // 与核心启动保持一致：配置来自 config/appsettings.json，Database.* 由这里覆盖。
        psi.Environment["OpenList__Database__Type"] = "postgres";
        psi.Environment["OpenList__Database__Host"] = target.Host;
        psi.Environment["OpenList__Database__Port"] = target.Port.ToString();
        psi.Environment["OpenList__Database__User"] = target.User;
        psi.Environment["OpenList__Database__Password"] = target.Password;
        psi.Environment["OpenList__Database__Name"] = target.Name;

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();

        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            stdout.AppendLine(e.Data);
            onOutput?.Invoke(e.Data);
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            stderr.AppendLine(e.Data);
            onOutput?.Invoke(e.Data);
        };

        if (!proc.Start())
            throw new InvalidOperationException("Failed to start the migration CLI process.");
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        await proc.WaitForExitAsync(ct);

        return new DatabaseMigrationRunResult(proc.ExitCode, stdout.ToString(), stderr.ToString());
    }
}
