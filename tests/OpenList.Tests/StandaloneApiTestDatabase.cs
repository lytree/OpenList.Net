using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Data.Sqlite;
using OpenList.Core.Configuration;
using OpenList.Infrastructure.Backup;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OpenList.Infrastructure.Data;

namespace OpenList.Tests;

/// <summary>
/// Opt-in database proof for the dedicated standalone API contracts. The
/// launcher, not this helper, creates a fresh synthetic database/role for each
/// exact test in a separate process. Never connects to arbitrary PG settings.
/// </summary>
internal sealed class StandaloneApiTestDatabase : IDisposable
{
    private const string OptIn = "OPENLIST_STANDALONE_API_QA_POSTGRES";
    private const string Prefix = "OpenList__Database__";
    private const string SyntheticPrefix = "standalone_qa_";
    private readonly NpgsqlConnectionStringBuilder? _expected;
    private readonly string? _originalType;
    private readonly bool _restoreType;

    public bool IsPostgres => _expected != null;

    private StandaloneApiTestDatabase(NpgsqlConnectionStringBuilder? expected, string? originalType = null, bool restoreType = false)
    {
        _expected = expected;
        _originalType = originalType;
        _restoreType = restoreType;
    }

    private static InvalidOperationException Invalid() =>
        new("Standalone API QA requires a unique, empty, independently provisioned loopback PostgreSQL fixture.");

    private static string? Env(string name) => Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Process);

    private static bool IsSyntheticName(string name) =>
        name.StartsWith(SyntheticPrefix, StringComparison.Ordinal) &&
        name.Length == SyntheticPrefix.Length + 32 &&
        name[SyntheticPrefix.Length..].All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static async Task<StandaloneApiTestDatabase> BeforeHostAsync()
    {
        var raw = Env(OptIn);
        var type = Env(Prefix + "Type");
        if (raw == null)
        {
            // Preserve the established SQLite test path, but explicitly pin it
            // before Program captures configuration. Never fall through into
            // a user-configured PostgreSQL database without the fixture proof.
            if (!string.IsNullOrWhiteSpace(type) && !string.Equals(type, "sqlite", StringComparison.OrdinalIgnoreCase))
                throw Invalid();
            if (string.Equals(type, "sqlite", StringComparison.OrdinalIgnoreCase))
                return new(null);
            Environment.SetEnvironmentVariable(Prefix + "Type", "sqlite", EnvironmentVariableTarget.Process);
            return new(null, type, restoreType: true);
        }

        NpgsqlConnectionStringBuilder expected;
        try { expected = new NpgsqlConnectionStringBuilder(raw); }
        catch (ArgumentException) { throw Invalid(); }
        var allowedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Host", "Port", "Database", "Username", "Password" };
        if (string.IsNullOrWhiteSpace(raw) || expected.Keys.Cast<string>().Any(k => !allowedKeys.Contains(k)) ||
            expected.Host != "127.0.0.1" || expected.Port is < 49152 or > 65535 ||
            !IsSyntheticName(expected.Database ?? "") || expected.Database != expected.Username ||
            string.IsNullOrWhiteSpace(expected.Password) ||
            type != "postgres" ||
            Env(Prefix + "Host") != expected.Host ||
            Env(Prefix + "Port") != expected.Port.ToString(CultureInfo.InvariantCulture) ||
            Env(Prefix + "Name") != expected.Database ||
            Env(Prefix + "User") != expected.Username ||
            Env(Prefix + "Password") != expected.Password)
            throw Invalid();

        // The isolated launcher provisions the role and database, one exact
        // test per process. Probe only that declared endpoint; reject a reused
        // database or a role with broad authority rather than repairing it.
        var probe = new NpgsqlConnectionStringBuilder(expected.ConnectionString)
            { Pooling = false, Timeout = 5, CommandTimeout = 5 };
        await using var connection = new NpgsqlConnection(probe.ConnectionString);
        await connection.OpenAsync();
        await AssertIdentityAsync(connection, expected, requireEmpty: true);
        return new(expected);
    }

    public async Task VerifyHostAsync(TestWebAppFactory factory, HttpClient client)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OpenListDbContext>();
        if (_expected == null)
        {
            if (!db.Database.IsSqlite()) throw Invalid();
            return;
        }

        // These are genuine Kestrel calls. Fail if the actual host or actual
        // provider differs from the isolated fixture declared before startup.
        if (client.BaseAddress is not { Scheme: "http", Host: "127.0.0.1", Port: >= 49152 and <= 65535 } ||
            !db.Database.IsNpgsql() || db.Database.GetDbConnection() is not NpgsqlConnection connection)
            throw Invalid();
        var actual = new NpgsqlConnectionStringBuilder(connection.ConnectionString);
        if (actual.Host != _expected.Host || actual.Port != _expected.Port ||
            actual.Database != _expected.Database || actual.Username != _expected.Username)
            throw Invalid();

        await db.Database.OpenConnectionAsync();
        try
        {
            await AssertIdentityAsync(connection, _expected, requireEmpty: false);
            if ((await db.Database.GetPendingMigrationsAsync()).Any())
                throw Invalid();
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    // A2.1b test-only failure interceptor against exactly the independently
    // verified synthetic factory DB. No alternate connection or role input.
    internal async Task<OpenListDbContext> CreateSiblingWithInterceptorAsync(OpenListDbContext original,
        IInterceptor interceptor, BackupMaintenanceGate gate)
    {
        var builder = new DbContextOptionsBuilder<OpenListDbContext>();
        if (_expected == null)
        {
            if (!original.Database.IsSqlite()) throw Invalid();
            var connection = new SqliteConnectionStringBuilder(original.Database.GetConnectionString()!);
            var file = Path.GetFullPath(connection.DataSource);
            var tmp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
            if (!file.StartsWith(tmp, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
                !Path.GetFileName(file).StartsWith("OpenListTest_", StringComparison.Ordinal) || !File.Exists(file))
                throw Invalid();
            return new(builder.UseSqlite(connection.ConnectionString).AddInterceptors(interceptor).Options,
                new DatabaseConfig { Type = "sqlite" }, gate);
        }
        if (!original.Database.IsNpgsql() || original.Database.GetDbConnection() is not NpgsqlConnection existing)
            throw Invalid();
        var actual = new NpgsqlConnectionStringBuilder(existing.ConnectionString);
        if (actual.Host != _expected.Host || actual.Port != _expected.Port || actual.Database != _expected.Database ||
            actual.Username != _expected.Username || !string.IsNullOrEmpty(actual.SearchPath) && actual.SearchPath != "public")
            throw Invalid();
        // Use only the exact preflight-owned connection, not arbitrary host or
        // user configuration and never a different database. Prove identity
        // again on this sibling context before any fault-injection operation.
        var result = new OpenListDbContext(builder.UseNpgsql(_expected.ConnectionString).AddInterceptors(interceptor).Options,
            new DatabaseConfig { Type = "postgres" }, gate);
        try
        {
            if (result.Database.GetDbConnection() is not NpgsqlConnection connection) throw Invalid();
            await result.Database.OpenConnectionAsync();
            try { await AssertIdentityAsync(connection, _expected, requireEmpty: false); }
            finally { await result.Database.CloseConnectionAsync(); }
            return result;
        }
        catch { await result.DisposeAsync(); throw; }
    }

    private static async Task AssertIdentityAsync(NpgsqlConnection connection, NpgsqlConnectionStringBuilder expected, bool requireEmpty)
    {
        // Do not query business data or use superuser-only operations. An
        // empty database in an independently provisioned cluster, owned by a
        // unique unprivileged role with no memberships, is the only accepted
        // starting point. Never create or drop databases from the test host.
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT current_database(), current_user, host(inet_server_addr()), inet_server_port(), current_schema(),
                   current_user = session_user,
                   pg_get_userbyid(d.datdba) = current_user,
                   r.rolcanlogin AND NOT (r.rolsuper OR r.rolcreatedb OR r.rolcreaterole OR r.rolreplication OR r.rolbypassrls)
                     AND NOT EXISTS (SELECT 1 FROM pg_auth_members m WHERE m.member=r.oid),
                   NOT EXISTS (SELECT 1 FROM pg_namespace n WHERE n.nspname NOT IN ('public','pg_catalog','information_schema')
                     AND LEFT(n.nspname,3) <> 'pg_'),
                   NOT EXISTS (SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace WHERE n.nspname='public')
                     AND NOT EXISTS (SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace WHERE n.nspname='public')
                     AND NOT EXISTS (SELECT 1 FROM pg_type t JOIN pg_namespace n ON n.oid=t.typnamespace WHERE n.nspname='public'),
                   EXISTS (SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                     WHERE n.nspname='public' AND c.relname='x_media_items' AND c.relkind='r')
                     AND EXISTS (SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
                     WHERE n.nspname='public' AND c.relname='__EFMigrationsHistory' AND c.relkind='r')
            FROM pg_database d JOIN pg_roles r ON r.rolname=current_user
            WHERE d.datname=current_database();
            """;
        await using var row = await cmd.ExecuteReaderAsync();
        if (!await row.ReadAsync() ||
            row.GetString(0) != expected.Database || row.GetString(1) != expected.Username ||
            row.IsDBNull(2) || row.GetString(2) != "127.0.0.1" || row.GetInt32(3) != expected.Port ||
            row.IsDBNull(4) || row.GetString(4) != "public" ||
            !row.GetBoolean(5) || !row.GetBoolean(6) || !row.GetBoolean(7) || !row.GetBoolean(8) ||
            (requireEmpty ? !row.GetBoolean(9) : !row.GetBoolean(10)))
            throw Invalid();
    }

    public void Dispose()
    {
        if (_restoreType)
            Environment.SetEnvironmentVariable(Prefix + "Type", _originalType, EnvironmentVariableTarget.Process);
    }
}
