using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OpenList.Core.Configuration;
using OpenList.Core.Models;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;

namespace OpenList.Infrastructure.Data;

/// <summary>
/// 数据库初始化器：负责执行数据库迁移（或回退到 EnsureCreated），
/// 并在首次运行时填充管理员用户与默认设置。对应 Go 参考实现 <c>internal/db/init.go</c>。
/// </summary>
public static class DbInitializer
{
    /// <summary>
    /// 初始化数据库结构并写入种子数据。顺序为：先尝试 EF Core 迁移（有挂起迁移时执行
    /// <see cref="DatabaseFacade.MigrateAsync"/>），迁移失败（无迁移程序集或旧版 EnsureCreated
    /// 库表冲突）则回退到 EnsureCreated + 追加式补列，最后写入管理员账号与默认设置。
    /// </summary>
    /// <param name="db">EF Core 数据库上下文。</param>
    /// <param name="config">应用配置，用于读取数据库类型与管理员初始账号等。</param>
    /// <param name="devMode">开发模式（对应 Go 的 <c>--dev</c>）：用 "admin" 作为内置
    /// 管理员初始密码，免去本地每次都走安装向导。非开发模式且未配置
    /// <see cref="AppConfiguration.AdminPassword"/> 时不创建管理员。</param>
    /// <param name="ct">取消令牌（可选）。</param>
    /// <param name="logger">日志器（可选）。初始密码等启动凭据写到这里，
    /// 由调用方注入已配置好的 Serilog，从而落进日志文件；为 null 时退化为
    /// <see cref="Console"/> 输出（测试与库调用场景）。</param>
    /// <exception cref="Exception">任意数据库操作失败时抛出（由调用方决定是否放行）。</exception>
    public static async Task InitializeAsync(
        OpenListDbContext db, AppConfiguration config, bool devMode = false, CancellationToken ct = default,
        ILogger? logger = null)
    {
        var isPostgres = IsPostgres(config.Database.Type);

        // SQLite stores its database in a local file — make sure the parent
        // directory exists. PostgreSQL is a remote server; no file to create.
        if (!isPostgres)
        {
            var dir = Path.GetDirectoryName(config.Database.DBFile);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
        }

        // Prefer EF Core migrations (one assembly per provider — see
        // OpenListDbContextFactory + Program.cs MigrationsAssembly()).
        // Fresh DB: MigrateAsync creates the schema + __EFMigrationsHistory.
        // Already-migrated DB: GetPendingMigrations is empty, nothing to do.
        // Legacy DB (tables exist, no applied migrations — typically EnsureCreated
        //   from a pre-migration build): GetPendingMigrations returns all migrations,
        //   MigrateAsync throws because the tables already exist — the catch falls
        //   through to LegacySchemaAdopter, which puts that DB onto the migration
        //   track so that *subsequent* migrations apply normally (docs §44).
        var migrated = false;
        try
        {
            var pending = await db.Database.GetPendingMigrationsAsync(ct);
            if (pending.Any())
                await db.Database.MigrateAsync(ct);
            migrated = true;
        }
        catch (Exception ex)
        {
            // No migration assembly registered, or a pre-migration EnsureCreated
            // database whose tables collide with the Init migration. Either way
            // fall back to the legacy EnsureCreated + additive ALTER TABLE path.
            //
            // 但这条 catch 曾经是空的，于是「迁移为什么没跑」在运行时完全不可见：
            // 所有库（含全新库）都静默走 EnsureCreated，新增的表永远不会被迁移
            // 建出来。现在把原因吐出来 —— 回退本身是合法策略，静默不是。
            // 只记消息不记堆栈：旧库走到这里属于预期路径，每台旧库启动都刷一段
            // Migrator 的调用栈只会盖住真正的信息。
            logger?.LogWarning(
                "EF Core 迁移未执行（{Error}），改走 EnsureCreated / 旧库接管（provider={Provider}）。",
                $"{ex.GetType().Name}: {ex.Message}", isPostgres ? "postgres" : "sqlite");
            migrated = false;
        }

        if (!migrated)
        {
            // 没有迁移历史表的既有库（Go 时代遗留库、C# 早期 EnsureCreated 建的库）：
            // 把它接管到迁移轨道上，之后新增迁移就能正常增量应用，不必再为每张新表手写 DDL。
            // 接管失败不要紧 —— 下面的 EnsureCreated + MigrateSchemaAsync 仍是原路径。
            try
            {
                migrated = await LegacySchemaAdopter.TryAdoptAsync(db, isPostgres, logger, ct);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "旧库接管失败，退回 EnsureCreated + 追加式补列。");
                migrated = false;
            }
        }

        if (!migrated)
        {
            // Legacy path: create schema directly from the model (no-op if the
            // database already exists).
            await db.Database.EnsureCreatedAsync(ct);
        }

        // 追加式补列对两条路径都要跑：迁移文件是某一时刻的模型快照，模型后来新增的
        // 列未必有对应迁移（例如 Meta 的 4 个 WebDAV 兼容列），缺列时 EF 的
        // SELECT / INSERT 会直接报 "no such column" 或 "NOT NULL constraint failed"。
        // 函数内部逐个做「列/表是否存在」判断，幂等，可安全重复执行。
        await MigrateSchemaAsync(db, isPostgres, ct);

        // Seed on BOTH paths — previously the MigrateAsync path skipped
        // SeedDefaultSettingsAsync, leaving fresh databases without defaults.
        await SeedAdminAsync(db, config, devMode, ct, logger);
        await SeedDefaultSettingsAsync(db, ct);
        await AdoptLdapConfigAsync(db, config, ct);
    }

    /// <summary>
    /// 针对由 <see cref="DatabaseFacade.EnsureCreatedAsync"/> 创建的数据库执行轻量级的追加式
    /// 结构迁移：为初始表补充后续引入的列（ALTER TABLE ADD COLUMN 非破坏性、通过“列存在性”检查
    /// 实现幂等），并确保新增的表存在。同时支持 SQLite 与 PostgreSQL。
    /// </summary>
    /// <param name="db">EF Core 数据库上下文。</param>
    /// <param name="isPostgres">是否使用 PostgreSQL（否则按 SQLite 处理）。</param>
    /// <param name="ct">取消令牌。</param>
    internal static async Task MigrateSchemaAsync(OpenListDbContext db, bool isPostgres, CancellationToken ct)
    {
        // Columns to add: (table, column, sqlite declaration, postgres declaration).
        // Only additive changes are safe with ALTER TABLE ADD COLUMN.
        // SsoID 在旧库里是 INTEGER NOT NULL（当年从 bool 演进而来），模型现在是 string?。
        // SQLite 的亲和性只影响存储类，不影响 NOT NULL 约束 —— 写 null 照样报
        // SQLite Error 19。列类型无法用 ALTER 修改，因此改由写入侧兜底：
        // User.SsoID 默认空串、所有赋值点都不再写入 null（见 User.SsoID 与 UserService）。
        var additions = new (string Table, string Column, string SqliteDecl, string PgDecl)[]
        {
            ("x_users", "AllowLdap", "INTEGER NOT NULL DEFAULT 0", "BOOLEAN NOT NULL DEFAULT FALSE"),
            ("x_storages", "Status", "TEXT NOT NULL DEFAULT 'work'", "TEXT NOT NULL DEFAULT 'work'"),
            // Storage: extended fields mirroring Go model.Storage / frontend Storage type.
            ("x_storages", "OrderBy", "TEXT NULL", "TEXT NULL"),
            ("x_storages", "OrderDirection", "TEXT NULL", "TEXT NULL"),
            ("x_storages", "ExtractFolder", "TEXT NULL", "TEXT NULL"),
            ("x_storages", "WebProxy", "INTEGER NOT NULL DEFAULT 0", "BOOLEAN NOT NULL DEFAULT FALSE"),
            ("x_storages", "WebdavPolicy", "TEXT NULL", "TEXT NULL"),
            ("x_storages", "EnableSign", "INTEGER NOT NULL DEFAULT 0", "BOOLEAN NOT NULL DEFAULT FALSE"),
            ("x_storages", "Modified", "TEXT NOT NULL DEFAULT '0001-01-01T00:00:00+00:00'", "TIMESTAMPTZ NOT NULL DEFAULT '0001-01-01T00:00:00+00:00'"),
            // SshKey: last-used timestamp for the frontend's last_used_time column.
            ("x_sshkeys", "LastUsedTime", "TEXT NOT NULL DEFAULT '0001-01-01T00:00:00+00:00'", "TIMESTAMPTZ NOT NULL DEFAULT '0001-01-01T00:00:00+00:00'"),
            // Meta: extended fields mirroring the frontend Meta type.
            ("x_metas", "HideSub", "INTEGER NOT NULL DEFAULT 0", "INTEGER NOT NULL DEFAULT 0"),
            ("x_metas", "RSub", "INTEGER NOT NULL DEFAULT 0", "INTEGER NOT NULL DEFAULT 0"),
            ("x_metas", "HeaderSub", "INTEGER NOT NULL DEFAULT 0", "INTEGER NOT NULL DEFAULT 0"),
            // Meta: OpenList Go 时期的按路径 WebDAV 策略列。C# 实现暂未提供该功能，
            // 但旧库把这些列建成 NOT NULL 且无默认值，模型不映射就会让 INSERT 直接
            // 撞 "NOT NULL constraint failed"。补列（带默认 0）后映射进模型即可写库。
            ("x_metas", "WebdavPolicy", "INTEGER NOT NULL DEFAULT 0", "INTEGER NOT NULL DEFAULT 0"),
            ("x_metas", "WebdavRead", "INTEGER NOT NULL DEFAULT 0", "INTEGER NOT NULL DEFAULT 0"),
            ("x_metas", "WebdavWrite", "INTEGER NOT NULL DEFAULT 0", "INTEGER NOT NULL DEFAULT 0"),
            ("x_metas", "WebdavManagement", "INTEGER NOT NULL DEFAULT 0", "INTEGER NOT NULL DEFAULT 0"),
            // 媒体条目：单源社区刮削结果存为候选等待人工确认（不落库、不写盘）。
            ("x_media_items", "CandidateJson", "TEXT NULL", "TEXT NULL"),
            // Legacy EnsureCreated fallback: nullable bindings do not grant any
            // additional-source access to preexisting catalog rows.
            ("x_media_root_pilots", "CanonicalGeneration", "TEXT NULL", "character varying(32) NULL"),
            ("x_media_watch_sessions", "SourceRootGeneration", "TEXT NULL", "character varying(32) NULL"),
            ("x_media_items", "SourceRootDraftId", "INTEGER NULL", "bigint NULL"),
            ("x_media_items", "SourceRootIdentity", "TEXT NULL", "character varying(32) NULL"),
            ("x_media_items", "SourceRootVersion", "INTEGER NULL", "bigint NULL"),
            ("x_media_items", "SourceRootGeneration", "TEXT NULL", "character varying(32) NULL"),
            ("x_media_files", "SourceRootDraftId", "INTEGER NULL", "bigint NULL"),
            ("x_media_files", "SourceRootIdentity", "TEXT NULL", "character varying(32) NULL"),
            ("x_media_files", "SourceRootVersion", "INTEGER NULL", "bigint NULL"),
            ("x_media_files", "SourceRootGeneration", "TEXT NULL", "character varying(32) NULL"),
        };

        foreach (var (table, column, sqliteDecl, pgDecl) in additions)
        {
            if (isPostgres)
            {
                // PostgreSQL 标识符加引号：EF 建列用的是带引号的混合大小写（"WebdavPolicy"），
                // 不加引号会被折成小写，EF 查询时找不到列。
                if (await ColumnExistsAsync(db, table, column, true, ct))
                    continue;
                var lower = column.ToLowerInvariant();
                if (await ColumnExistsAsync(db, table, lower, true, ct))
                {
                    // 旧版本补列时没加引号留下了小写列：原地改名，避免出现重复列。
                    try
                    {
                        await db.Database.ExecuteSqlRawAsync(
                            $"ALTER TABLE \"{table}\" RENAME COLUMN \"{lower}\" TO \"{column}\";", ct);
                    }
                    catch { /* 已存在或改名失败：忽略 */ }
                    continue;
                }
                try
                {
                    await db.Database.ExecuteSqlRawAsync(
                        $"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {pgDecl};", ct);
                }
                catch
                {
                    // Column may already exist (race) or table missing — ignore.
                }
                continue;
            }

            if (await ColumnExistsAsync(db, table, column, isPostgres, ct))
                continue;
            try
            {
                await db.Database.ExecuteSqlRawAsync(
                    $"ALTER TABLE {table} ADD COLUMN {column} {sqliteDecl};", ct);
            }
            catch
            {
                // Column may already exist (race) or table missing — ignore.
            }
        }

        // Legacy schemas may have skipped the provider binding migration indexes.
        if (await ColumnExistsAsync(db, "x_media_items", "SourceRootDraftId", isPostgres, ct))
            await db.Database.ExecuteSqlRawAsync("""CREATE INDEX IF NOT EXISTS "IX_x_media_items_SourceRootDraftId" ON "x_media_items" ("SourceRootDraftId");""", ct);
        if (await ColumnExistsAsync(db, "x_media_files", "SourceRootDraftId", isPostgres, ct))
            await db.Database.ExecuteSqlRawAsync("""CREATE INDEX IF NOT EXISTS "IX_x_media_files_SourceRootDraftId" ON "x_media_files" ("SourceRootDraftId");""", ct);

        // Compatibility fallback for older EnsureCreated databases that missed the root migration.
        await PrimaryRootIdentitySchema.EnsureAsync(db, isPostgres, adoptingLegacy: false, ct);
        await ContentDraftSchema.EnsureAsync(db, isPostgres, ct);
        // Unlike generic best-effort legacy columns, a missing or malformed work
        // origin after migration/adoption must not be silently stamped or used.
        await MediaWorkOriginSchema.EnsureStandaloneShapeAsync(db,isPostgres,adoptingLegacy:!(await db.Database.GetAppliedMigrationsAsync(ct)).Any(),ct);

        // 已删除功能的列（2026-11-16 移除多用户语义）。全新库由迁移 RemoveMultiUserColumns 删列，
        // 但两类旧库不会走那条迁移：① `EnsureCreated` 直建的库；② 被 `LegacySchemaAdopter`
        // 一次性盖上「全部迁移已应用」的库。它们仍留着这些列，而 `x_users.Role` / `Permission`
        // 是 **NOT NULL 且无默认值** —— 模型不再映射它们，INSERT 就会撞
        // "NOT NULL constraint failed: x_users.Role"。这里幂等地补删一遍。
        var obsoleteColumns = new (string Table, string Column)[]
        {
            ("x_users", "Role"),
            ("x_users", "Permission"),
            ("x_users", "BasePath"),
            ("x_users", "IsBuiltIn"),
            ("x_tasks", "CreatorRole"),
            ("x_metas", "ReadUsersJson"),
            ("x_metas", "ReadUsersSub"),
            ("x_metas", "WriteUsersJson"),
            ("x_metas", "WriteUsersSub"),
            ("x_metas", "Write"),
            ("x_metas", "WSub"),
        };

        foreach (var (table, column) in obsoleteColumns)
        {
            if (!await ColumnExistsAsync(db, table, column, isPostgres, ct))
                continue;
            try
            {
                // 标识符加引号：Postgres 侧 EF 建列时就是带引号的 "Role"，不加引号会折成小写找不到列。
                await db.Database.ExecuteSqlRawAsync(
                    $"ALTER TABLE \"{table}\" DROP COLUMN \"{column}\";", ct);
            }
            catch
            {
                // SQLite < 3.35 或被索引/视图引用时删不掉 —— 留着也不影响：模型不映射它即可。
            }
        }

        // 媒体域的表由「迁移 + 旧库接管」负责（AddMediaSchema / … / AddMediaWatchSessions，
        // 以及 LegacySchemaAdopter 按模型补建）。**新表不要再往这里加 DDL**：
        // 手写 DDL 与模型会持续漂移（历史上就漏过 x_user_media_states 的 WatchLater/Flagged
        // 三列），§44 之后旧库能被接管，迁移就能真正跑起来。
        // 下面两张表是接管机制出现之前的历史遗留（Go 时代就有、且当年就靠这段 DDL 补），
        // 留着是为了接管万一失败时仍有兜底；它们幂等，正常路径上是空操作。

        // Ensure whole tables introduced after the initial EnsureCreated run exist.
        // EnsureCreatedAsync only creates tables on a fresh database; for databases
        // created earlier we CREATE TABLE IF NOT EXISTS.
        if (isPostgres)
        {
            await EnsureTableAsync(db, "x_search_index", isPostgres, """
                CREATE TABLE IF NOT EXISTS x_search_index (
                    "Id" BIGSERIAL PRIMARY KEY,
                    "Parent" TEXT NOT NULL DEFAULT '',
                    "Name" TEXT NOT NULL DEFAULT '',
                    "IsDir" BOOLEAN NOT NULL DEFAULT FALSE,
                    "Size" BIGINT NOT NULL DEFAULT 0,
                    "Path" TEXT NOT NULL DEFAULT '',
                    "Type" INTEGER NOT NULL DEFAULT 0
                );
                CREATE INDEX IF NOT EXISTS "IX_x_search_index_Name" ON x_search_index ("Name");
                CREATE INDEX IF NOT EXISTS "IX_x_search_index_Parent" ON x_search_index ("Parent");
                CREATE UNIQUE INDEX IF NOT EXISTS "IX_x_search_index_Path" ON x_search_index ("Path");
                """, ct);

            await EnsureTableAsync(db, "x_authn_credentials", isPostgres, """
                CREATE TABLE IF NOT EXISTS x_authn_credentials (
                    "Id" BIGSERIAL PRIMARY KEY,
                    "UserId" BIGINT NOT NULL,
                    "CredentialId" TEXT NOT NULL,
                    "UserHandle" TEXT NOT NULL,
                    "PublicKey" TEXT NOT NULL,
                    "SignCount" BIGINT NOT NULL DEFAULT 0,
                    "Aaguid" TEXT NOT NULL DEFAULT '',
                    "Transports" TEXT NOT NULL DEFAULT '',
                    "Discoverable" BOOLEAN NOT NULL DEFAULT FALSE,
                    "CreatedAt" TIMESTAMPTZ NOT NULL DEFAULT '0001-01-01T00:00:00+00:00'
                );
                CREATE INDEX IF NOT EXISTS "IX_x_authn_credentials_UserId" ON x_authn_credentials ("UserId");
                CREATE UNIQUE INDEX IF NOT EXISTS "IX_x_authn_credentials_UserId_CredentialId" ON x_authn_credentials ("UserId", "CredentialId");
                """, ct);
        }
        else
        {
            await EnsureTableAsync(db, "x_search_index", isPostgres, """
                CREATE TABLE IF NOT EXISTS x_search_index (
                    Id INTEGER NOT NULL CONSTRAINT PK_x_search_index PRIMARY KEY AUTOINCREMENT,
                    Parent TEXT NOT NULL DEFAULT '',
                    Name TEXT NOT NULL DEFAULT '',
                    IsDir INTEGER NOT NULL DEFAULT 0,
                    Size INTEGER NOT NULL DEFAULT 0,
                    Path TEXT NOT NULL DEFAULT '',
                    Type INTEGER NOT NULL DEFAULT 0
                );
                CREATE INDEX IF NOT EXISTS ix_x_search_index_Name ON x_search_index (Name);
                CREATE INDEX IF NOT EXISTS ix_x_search_index_Parent ON x_search_index (Parent);
                CREATE UNIQUE INDEX IF NOT EXISTS ix_x_search_index_Path ON x_search_index (Path);
                """, ct);

            await EnsureTableAsync(db, "x_authn_credentials", isPostgres, """
                CREATE TABLE IF NOT EXISTS x_authn_credentials (
                    Id INTEGER NOT NULL CONSTRAINT PK_x_authn_credentials PRIMARY KEY AUTOINCREMENT,
                    UserId INTEGER NOT NULL,
                    CredentialId TEXT NOT NULL,
                    UserHandle TEXT NOT NULL,
                    PublicKey TEXT NOT NULL,
                    SignCount INTEGER NOT NULL DEFAULT 0,
                    Aaguid TEXT NOT NULL DEFAULT '',
                    Transports TEXT NOT NULL DEFAULT '',
                    Discoverable INTEGER NOT NULL DEFAULT 0,
                    CreatedAt TEXT NOT NULL DEFAULT '0001-01-01T00:00:00+00:00'
                );
                CREATE INDEX IF NOT EXISTS ix_x_authn_credentials_UserId ON x_authn_credentials (UserId);
                CREATE UNIQUE INDEX IF NOT EXISTS ix_x_authn_credentials_UserId_CredentialId ON x_authn_credentials (UserId, CredentialId);
                """, ct);
        }
    }

    /// <summary>
    /// 确保指定表存在：表不存在时执行给定的建表 DDL（含索引）。
    /// </summary>
    /// <param name="db">EF Core 数据库上下文。</param>
    /// <param name="table">表名。</param>
    /// <param name="isPostgres">是否使用 PostgreSQL（用于选择存在性查询）。</param>
    /// <param name="ddl">建表 SQL 语句。</param>
    /// <param name="ct">取消令牌。</param>
    private static async Task EnsureTableAsync(
        OpenListDbContext db, string table, bool isPostgres, string ddl, CancellationToken ct)
    {
        if (await TableExistsAsync(db, table, isPostgres, ct)) return;
        try { await db.Database.ExecuteSqlRawAsync(ddl, ct); }
        catch { /* race or already exists — ignore */ }
    }

    /// <summary>
    /// 判断指定表是否存在。SQLite 查询 sqlite_master，PostgreSQL 查询 information_schema.tables。
    /// （<see cref="LegacySchemaAdopter"/> 判断「哪张表缺席」时也用这一份，避免两套口径漂移。）
    /// </summary>
    internal static async Task<bool> TableExistsAsync(
        OpenListDbContext db, string table, bool isPostgres, CancellationToken ct)
    {
        var conn = db.Database.GetDbConnection();
        await using var cmd = conn.CreateCommand();
        // SQLite: query sqlite_master; PostgreSQL: query information_schema.
        cmd.CommandText = isPostgres
            ? "SELECT 1 FROM information_schema.tables WHERE table_schema = current_schema() AND table_name = @t LIMIT 1;"
            : "SELECT name FROM sqlite_master WHERE type='table' AND name=@t;";
        var p = cmd.CreateParameter();
        p.ParameterName = "@t";
        p.Value = table;
        cmd.Parameters.Add(p);
        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
        try
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            return await reader.ReadAsync(ct);
        }
        finally { if (conn.State == System.Data.ConnectionState.Open) await conn.CloseAsync(); }
    }

    /// <summary>
    /// 判断指定列是否已存在。PostgreSQL 查询 information_schema.columns；SQLite 使用
    /// PRAGMA table_info 读取列名。
    /// </summary>
    internal static async Task<bool> ColumnExistsAsync(
        OpenListDbContext db, string table, string column, bool isPostgres, CancellationToken ct)
    {
        var conn = db.Database.GetDbConnection();
        await using var cmd = conn.CreateCommand();
        if (isPostgres)
        {
            // PostgreSQL: query information_schema.columns.
            cmd.CommandText = "SELECT 1 FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = @t AND column_name = @c LIMIT 1;";
            var pt = cmd.CreateParameter();
            pt.ParameterName = "@t";
            pt.Value = table;
            cmd.Parameters.Add(pt);
            var pc = cmd.CreateParameter();
            pc.ParameterName = "@c";
            pc.Value = column;
            cmd.Parameters.Add(pc);
        }
        else
        {
            // SQLite: PRAGMA table_info — column name is at ordinal 1.
            cmd.CommandText = $"PRAGMA table_info({table});";
        }

        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
        try
        {
            if (isPostgres)
            {
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                return await reader.ReadAsync(ct);
            }
            else
            {
                var rows = new List<string>();
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                    rows.Add(reader.GetString(1));
                return rows.Contains(column, StringComparer.OrdinalIgnoreCase);
            }
        }
        finally { if (conn.State == System.Data.ConnectionState.Open) await conn.CloseAsync(); }
    }

    /// <summary>
    /// 判断配置中的数据库类型是否为 PostgreSQL（同时识别 <c>postgres</c> 与 <c>postgresql</c>）。
    /// </summary>
    private static bool IsPostgres(string type)
        => type.Equals("postgres", StringComparison.OrdinalIgnoreCase) ||
           type.Equals("postgresql", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 创建内置账号，语义对齐 Go 版 <c>internal/bootstrap/data/user.go</c> 的
    /// <c>initAdmin</c>（本项目为单用户产品，不再创建 guest 账号）。
    /// </summary>
    /// <remarks>
    /// <b>管理员：仅在「没有账号」且「能拿到初始密码」时才创建。</b>拿不到密码就不建 ——
    /// 对齐 Go 的 <c>initAdmin</c>：它在既无 <c>--dev</c> 又无 <c>OPENLIST_ADMIN_PASSWORD</c>
    /// 时直接 <c>return</c>，把建号交给 Web 安装向导
    /// <c>POST /api/public/init/setup</c>。这样部署后不会留下人人可猜的默认凭据。
    /// 用户装完向导后本方法即变成 no-op（账号已存在），后续凭据改动只以数据库为准。
    /// </remarks>
    /// <param name="db">EF Core 数据库上下文。</param>
    /// <param name="config">应用配置，<see cref="AppConfiguration.AdminPassword"/> 为空时不建管理员。</param>
    /// <param name="devMode">开发模式（对应 Go 的 <c>--dev</c>）：用 "admin" 作为初始密码，
    /// 免去本地每次都要走一遍安装向导。</param>
    /// <param name="ct">取消令牌。</param>
    /// <param name="logger">日志器（可选）；为 null 时凭据只打到控制台。</param>
    private static async Task SeedAdminAsync(
        OpenListDbContext db, AppConfiguration config, bool devMode, CancellationToken ct, ILogger? logger = null)
    {
        if (!await db.Users.AnyAsync(ct))
        {
            // 与 Go 一致：无初始密码 ⇒ 不自动建号，等 Web 安装向导。
            // devMode 优先，其次是配置里显式提供的密码（appsettings.json 或
            // OpenList__AdminPassword 环境变量）。
            var password = devMode
                ? "admin"
                : (string.IsNullOrWhiteSpace(config.AdminPassword) ? null : config.AdminPassword);

            if (password is null)
            {
                WriteCredential(logger, LogLevel.Warning,
                    "No admin account created: no initial password configured. " +
                    "Open the web UI to finish setup (POST /api/public/init/setup), " +
                    "or set AdminPassword (env: OpenList__AdminPassword) before the first start.");
            }
            else
            {
                var username = string.IsNullOrWhiteSpace(config.AdminUsername) ? "admin" : config.AdminUsername;
                var now = DateTimeOffset.UtcNow;
                db.Users.Add(new User
                {
                    Username = username,
                    PasswordHash = UserService.HashPassword(password),
                    Disabled = false,
                    CreatedAt = now,
                    UpdatedAt = now,
                });

                // 初始密码是这套凭据的唯一一次明文出现（库里只存哈希），必须让用户拿得到：
                // 走日志器，桌面端 GUI 场景下 stdout 不可见，只有日志文件/日志页能读到。
                WriteCredential(logger, LogLevel.Information,
                    $"Successfully created the built-in admin user \"{username}\" with the initial password: {password}");
            }
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// 输出启动凭据类消息。注入了 <see cref="ILogger"/> 就走日志（因而落进日志文件与
    /// 桌面端日志页），否则退回控制台 —— 库/测试直接调用时没有日志基础设施。
    /// </summary>
    /// <param name="logger">调用方注入的日志器，可为 null。</param>
    /// <param name="level">日志级别。</param>
    /// <param name="message">消息文本。</param>
    private static void WriteCredential(ILogger? logger, LogLevel level, string message)
    {
        if (logger is null)
        {
            Console.WriteLine(message);
            return;
        }
        logger.Log(level, "{CredentialMessage}", message);
    }

    /// <summary>
    /// 已废弃的设置键：启动时从老库里删除，避免设置页继续渲染无效开关。
    /// <list type="bullet">
    /// <item><c>share_stream_max_concurrency</c>、<c>share_icon</c>、<c>share_summary_content</c>、
    /// <c>share_preview*</c>、<c>share_archive_preview</c> — 公开分享系统已移除。</item>
    /// <item><c>sso_auto_register</c>、<c>sso_default_dir</c>、<c>sso_default_permission</c> — SSO 不再自动注册。</item>
    /// <item><c>ldap_default_dir</c>、<c>ldap_default_permission</c> — LDAP 不再自动开通账号。</item>
    /// </list>
    /// </summary>
    private static readonly string[] RemovedSettingKeys =
    [
        "share_stream_max_concurrency",
        "share_icon",
        "share_summary_content",
        "share_preview",
        "share_archive_preview",
        "share_preview_archives_by_default",
        "share_preview_download_by_default",
        "sso_auto_register",
        "sso_default_dir",
        "sso_default_permission",
        "ldap_default_dir",
        "ldap_default_permission",
    ];

    /// <summary>
    /// 按分组组织的默认设置表：既用于首次装填，也用于 <c>POST /admin/setting/default?group=</c>
    /// 恢复某分组为默认值。Group 取值为前端 Group 枚举（int）：
    /// 0=SINGLE, 1=SITE, 2=STYLE, 3=PREVIEW, 4=GLOBAL, 5=ARIA2, 6=INDEX,
    /// 7=SSO, 8=LDAP, 9=S3, 10=FTP, 11=TRAFFIC。参见前端 src/types/setting.ts。
    /// </summary>
    public static readonly (string Key, string Value, SettingValueType Type, SettingFlag Flag, int Group, string? Options)[] DefaultSettings =
    {
        // --- Group 0: SINGLE (token + offline-download tool temp dirs, shown on /settings/other) ---
        ("token", "", SettingValueType.String, SettingFlag.Private, 0, null),
        ("webauthn_login_enabled", "false", SettingValueType.Bool, SettingFlag.Public, 0, null),
        // 本机临时目录：离线下载工具（aria2 / qBittorrent / Transmission / SimpleHttp）先下到这里，
        // 再由 transfer 阶段经 VFS 上传进目标存储。留空则用系统临时目录。
        // 独立可配是因为大文件任务会吃掉可观的磁盘，运维通常希望它落在专门的大盘上。
        ("offline_download_temp_dir", "", SettingValueType.String, SettingFlag.Private, 0, null),
        ("115_temp_dir", "", SettingValueType.String, SettingFlag.Private, 0, null),
        ("115_open_temp_dir", "", SettingValueType.String, SettingFlag.Private, 0, null),
        ("123_pan_temp_dir", "", SettingValueType.String, SettingFlag.Private, 0, null),
        ("123_open_temp_dir", "", SettingValueType.String, SettingFlag.Private, 0, null),
        ("123_open_callback_url", "", SettingValueType.String, SettingFlag.Private, 0, null),
        ("pikpak_temp_dir", "", SettingValueType.String, SettingFlag.Private, 0, null),
        ("thunder_temp_dir", "", SettingValueType.String, SettingFlag.Private, 0, null),
        ("thunder_browser_temp_dir", "", SettingValueType.String, SettingFlag.Private, 0, null),
        ("thunderx_temp_dir", "", SettingValueType.String, SettingFlag.Private, 0, null),

        // --- Group 1: SITE ---
        ("site_title", "OpenList", SettingValueType.String, SettingFlag.Public, 1, null),
        ("announcement", "", SettingValueType.Text, SettingFlag.Public, 1, null),
        ("allow_indexed", "false", SettingValueType.Bool, SettingFlag.Public, 1, null),
        ("allow_mounted", "false", SettingValueType.Bool, SettingFlag.Public, 1, null),
        ("robots_txt", "", SettingValueType.Text, SettingFlag.Public, 1, null),

        // --- Group 2: STYLE ---
        ("logo", "", SettingValueType.String, SettingFlag.Public, 2, null),
        ("main_color", "#9d8ec7", SettingValueType.String, SettingFlag.Public, 2, null),
        ("home_icon", "", SettingValueType.String, SettingFlag.Public, 2, null),
        // share_icon / share_summary_content 已删：公开分享页移除后没有消费方。
        ("home_container", "10", SettingValueType.Number, SettingFlag.Public, 2, null),
        ("settings_layout", "responsive", SettingValueType.Select, SettingFlag.Public, 2, "responsive,columns"),
        ("customize_head", "", SettingValueType.Text, SettingFlag.Public, 2, null),
        ("customize_body", "", SettingValueType.Text, SettingFlag.Public, 2, null),
        ("filter_readme_scripts", "false", SettingValueType.Bool, SettingFlag.Public, 2, null),
        ("show_disk_usage_in_plain_text", "false", SettingValueType.Bool, SettingFlag.Public, 2, null),
        ("hide_storage_details", "false", SettingValueType.Bool, SettingFlag.Public, 2, null),
        ("hide_storage_details_in_manage_page", "false", SettingValueType.Bool, SettingFlag.Public, 2, null),
        ("favicon", "", SettingValueType.String, SettingFlag.Public, 2, null),

        // --- Group 3: PREVIEW ---
        ("external_previews", "{}", SettingValueType.Text, SettingFlag.Public, 3, null),
        ("iframe_previews", "{}", SettingValueType.Text, SettingFlag.Public, 3, null),
        ("audio_types", "mp3,flac,m4a,wav,ogg,opus", SettingValueType.String, SettingFlag.Public, 3, null),
        ("video_types", "mp4,mkv,avi,mov,flv,wmv,webm", SettingValueType.String, SettingFlag.Public, 3, null),
        ("image_types", "jpg,jpeg,png,gif,webp,bmp,svg,ico", SettingValueType.String, SettingFlag.Public, 3, null),
        ("text_types", "txt,md,log,json,xml,yaml,yml,ini,conf,csv", SettingValueType.String, SettingFlag.Public, 3, null),
        ("audio_autoplay", "false", SettingValueType.Bool, SettingFlag.Public, 3, null),
        ("video_autoplay", "false", SettingValueType.Bool, SettingFlag.Public, 3, null),
        ("audio_cover", "", SettingValueType.String, SettingFlag.Public, 3, null),
        ("ocr_api", "", SettingValueType.String, SettingFlag.Public, 3, null),
        ("readme_autorender", "true", SettingValueType.Bool, SettingFlag.Public, 3, null),
        // 这三个「默认值」必须保持接线前的行为：设置是**暴露开关**，不是顺手改默认体验。
        // 曾经写成 package_download=false / preview_archives_by_default=false / pagination_type=all，
        // 结果升级后打包入口消失、归档不再自动预览、列表不再分页 —— A–H 回归立刻红了 6 条。
        ("package_download", "true", SettingValueType.Bool, SettingFlag.Public, 3, null),
        // share_preview* / share_archive_preview 已删：公开分享页移除后无人读取。
        ("preview_archives_by_default", "true", SettingValueType.Bool, SettingFlag.Public, 3, null),
        ("preview_download_by_default", "false", SettingValueType.Bool, SettingFlag.Public, 3, null),
        ("non_efs_zip_encoding", "", SettingValueType.String, SettingFlag.Public, 3, null),

        // --- Group 4: GLOBAL ---
        ("hide_files", "", SettingValueType.Text, SettingFlag.Public, 4, null),
        ("pagination_type", "pagination", SettingValueType.Select, SettingFlag.Public, 4, "all,pagination"),
        ("default_page_size", "30", SettingValueType.Number, SettingFlag.Public, 4, null),
        ("ignore_paths", "", SettingValueType.Text, SettingFlag.Public, 4, null),
        ("ignore_direct_link_params", "", SettingValueType.String, SettingFlag.Public, 4, null),
        ("forward_direct_link_params", "false", SettingValueType.Bool, SettingFlag.Public, 4, null),
        ("ignore_system_files", "false", SettingValueType.Bool, SettingFlag.Public, 4, null),
        ("filename_char_mapping", "", SettingValueType.Text, SettingFlag.Public, 4, null),
        ("privacy_regs", "", SettingValueType.Text, SettingFlag.Public, 4, null),
        ("handle_hook_after_writing", "false", SettingValueType.Bool, SettingFlag.Private, 4, null),
        ("handle_hook_rate_limit", "0", SettingValueType.Number, SettingFlag.Private, 4, null),
        ("sign_all", "false", SettingValueType.Bool, SettingFlag.Public, 4, null),
        ("link_expiration", "0", SettingValueType.Number, SettingFlag.Public, 4, null),
        ("proxy_ignore_headers", "", SettingValueType.String, SettingFlag.Private, 4, null),

        // --- Group 5: ARIA2 (offline download tools; shown on /settings/other) ---
        ("aria2_uri", "", SettingValueType.String, SettingFlag.Private, 5, null),
        ("aria2_secret", "", SettingValueType.String, SettingFlag.Private, 5, null),
        ("qbittorrent_url", "", SettingValueType.String, SettingFlag.Private, 5, null),
        ("qbittorrent_seedtime", "", SettingValueType.String, SettingFlag.Private, 5, null),
        ("transmission_uri", "", SettingValueType.String, SettingFlag.Private, 5, null),
        ("transmission_seedtime", "", SettingValueType.String, SettingFlag.Private, 5, null),
        // 迅雷云离线下载（最小实现，仅 refresh_token 登录）。thunder_temp_dir 是旧驱动占位，
        // 本工具不用它：产物先取回 offline_download_temp_dir，再走 transfer 上传。
        ("thunder_refresh_token", "", SettingValueType.String, SettingFlag.Private, 5, null),
        ("thunder_device_id", "", SettingValueType.String, SettingFlag.Private, 5, null),
        ("thunder_offline_parent_id", "", SettingValueType.String, SettingFlag.Private, 5, null),

        // --- Group 6: INDEX ---
        ("search_index", "none", SettingValueType.Select, SettingFlag.Public, 6, "none,database,bleve"),
        ("auto_update_index", "false", SettingValueType.Bool, SettingFlag.Public, 6, null),
        ("max_index_depth", "20", SettingValueType.Number, SettingFlag.Public, 6, null),
        ("index_progress", "", SettingValueType.String, SettingFlag.Private, 6, null),

        // --- Group 7: SSO ---
        ("sso_login_enabled", "false", SettingValueType.Bool, SettingFlag.Public, 7, null),
        ("sso_login_platform", "Casdoor", SettingValueType.Select, SettingFlag.Public, 7, "Casdoor,Gitlab,Google,Microsoft,Discord,Twitter,Github"),
        ("sso_compatibility_mode", "false", SettingValueType.Bool, SettingFlag.Public, 7, null),
        ("sso_postmessage_origin", "", SettingValueType.String, SettingFlag.Public, 7, null),
        // sso_auto_register / sso_default_dir / sso_default_permission 已删：单用户产品禁止
        // SSO 自动注册（未绑定的外部身份一律拒绝），这三个键不再有任何消费方。
        ("sso_client_id", "", SettingValueType.String, SettingFlag.Private, 7, null),
        ("sso_client_secret", "", SettingValueType.String, SettingFlag.Private, 7, null),
        ("sso_endpoint_name", "", SettingValueType.String, SettingFlag.Private, 7, null),
        ("sso_organization_name", "", SettingValueType.String, SettingFlag.Private, 7, null),
        ("sso_application_name", "", SettingValueType.String, SettingFlag.Private, 7, null),
        ("sso_jwt_public_key", "", SettingValueType.Text, SettingFlag.Private, 7, null),
        ("sso_extra_scopes", "", SettingValueType.String, SettingFlag.Private, 7, null),
        ("sso_oidc_username_key", "", SettingValueType.String, SettingFlag.Private, 7, null),

        // --- Group 8: LDAP ---
        ("ldap_login_enabled", "false", SettingValueType.Bool, SettingFlag.Public, 8, null),
        ("ldap_login_tips", "", SettingValueType.String, SettingFlag.Public, 8, null),
        ("ldap_server", "", SettingValueType.String, SettingFlag.Private, 8, null),
        ("ldap_manager_dn", "", SettingValueType.String, SettingFlag.Private, 8, null),
        ("ldap_manager_password", "", SettingValueType.String, SettingFlag.Private, 8, null),
        ("ldap_user_search_base", "", SettingValueType.String, SettingFlag.Private, 8, null),
        ("ldap_user_search_filter", "", SettingValueType.String, SettingFlag.Private, 8, null),
        // ldap_default_dir / ldap_default_permission 已删：LDAP 不再自动开通本地账号。
        ("ldap_skip_tls_verify", "false", SettingValueType.Bool, SettingFlag.Private, 8, null),

        // Group 9（S3）整组删除（2026-11-01）：S3 网关按「存储挂载→桶」映射 + 用户认证工作，
        // 这三个键从来没有被消费过 —— 装饰性设置比没有设置更糟（见 settings-gap-audit.md G9）。

        // --- Group 10: FTP ---
        // 这些键由 FtpServerSettingsSource 在 FTP 启动时读取（FubarDev 默认实现没有这些配置入口）。
        // ftp_pasv_port_map 已删：FubarDev 只支持端口段，不支持内外端口映射，键名与语义不符，
        // 改为 ftp_pasv_port_range（"50000" 或 "50000-50100"，空 = 系统自动分配）。
        // sftp_disable_password_login 已删：SFTP 在本构建是占位 stub（无 SSH 服务端库），无行为可改。
        ("ftp_public_host", "", SettingValueType.String, SettingFlag.Private, 10, null),
        ("ftp_pasv_port_range", "", SettingValueType.String, SettingFlag.Private, 10, null),
        ("ftp_mandatory_tls", "false", SettingValueType.Bool, SettingFlag.Private, 10, null),
        ("ftp_implicit_tls", "false", SettingValueType.Bool, SettingFlag.Private, 10, null),
        ("ftp_tls_public_cert_path", "", SettingValueType.String, SettingFlag.Private, 10, null),
        ("ftp_tls_private_key_path", "", SettingValueType.String, SettingFlag.Private, 10, null),

        // --- Group 11: TRAFFIC ---
        // 速率单位为 KiB/s；<= 0 表示不限速（对齐 Go 的 streamFilterNegative：-1 为无限）。
        ("max_client_download_speed", "-1", SettingValueType.Number, SettingFlag.Public, 11, null),
        ("max_client_upload_speed", "-1", SettingValueType.Number, SettingFlag.Public, 11, null),
        ("max_server_download_speed", "-1", SettingValueType.Number, SettingFlag.Private, 11, null),
        ("max_server_upload_speed", "-1", SettingValueType.Number, SettingFlag.Private, 11, null),
        // share_stream_max_concurrency 已删：公开分享系统移除后无人消费。
        // Multipart 分片上传：multipart_chunk_size 单位为 MB；move_task_threads_num 对齐 Go 的 move_task_threads_num。
        ("multipart_enabled", "true", SettingValueType.Bool, SettingFlag.Public, 11, null),
        ("multipart_chunk_size", "10", SettingValueType.Number, SettingFlag.Public, 11, null),
        // 任务并发上限：同类任务同时运行的数量（复制/移动是「一个文件一个任务」，
        // 因此也等于同时在处理的文件数）。0 表示不限。由 TaskConcurrencyProvider 每 20s 读取，
        // 超出上限的任务停在 pending，界面上显示为「等待中」而不是排队失败。
        ("copy_task_threads_num", "5", SettingValueType.Number, SettingFlag.Private, 11, null),
        ("upload_task_threads_num", "5", SettingValueType.Number, SettingFlag.Private, 11, null),
        ("download_task_threads_num", "5", SettingValueType.Number, SettingFlag.Private, 11, null),
        ("move_task_threads_num", "5", SettingValueType.Number, SettingFlag.Private, 11, null),
        ("decompress_download_task_threads_num", "5", SettingValueType.Number, SettingFlag.Private, 11, null),
        ("decompress_upload_task_threads_num", "5", SettingValueType.Number, SettingFlag.Private, 11, null),
        ("offline_download_task_threads_num", "5", SettingValueType.Number, SettingFlag.Private, 11, null),
        ("offline_download_transfer_task_threads_num", "5", SettingValueType.Number, SettingFlag.Private, 11, null),

        // --- Group 12: MEDIA（媒体库 / 刮削 / 字幕） ---
        // TMDB 与 OpenSubtitles 的 API Key 属于私有配置，只对管理员可见。
        ("media_tmdb_api_key", "", SettingValueType.String, SettingFlag.Private, 12, null),
        ("media_default_provider", "tmdb", SettingValueType.String, SettingFlag.Private, 12, "tmdb"),
        // 番号域刮削源的 JSON API 模板（含 {code} 占位符）。CodeMetadataProvider 只认这个键：
        // 之前漏注册导致设置页看不到它，番号 provider 永远处于「未配置」——
        // 老库升级时由 SeedDefaultSettingsAsync 补行，不需要手工插库。
        // Text 而不是 String：模板里有查询串与占位符，单行输入框编辑体验太差。
        ("media_code_api_url", "", SettingValueType.Text, SettingFlag.Private, 12, null),
        // 番号来源链启用的内置来源（逗号分隔，按番号形态再挑顺序）；none = 全关，只用上面的自定义 API。
        // 默认 r18.dev + 两家索引站 + 1pondo/fc2 官方页：r18 免配置、字段最全，索引站负责补缺与交叉印证。
        ("media_code_sources", "r18,javbus,javdb,1pondo,fc2", SettingValueType.String, SettingFlag.Private, 12, "r18,javbus,javdb,1pondo,fc2,avsox,none"),
        // 各来源的站点地址：换域名 / 走镜像时改这里，不用发版。
        ("media_code_r18_base_url", "https://r18.dev", SettingValueType.String, SettingFlag.Private, 12, null),
        ("media_code_1pondo_base_url", "https://www.1pondo.tv", SettingValueType.String, SettingFlag.Private, 12, null),
        ("media_code_fc2_base_url", "https://adult.contents.fc2.com", SettingValueType.String, SettingFlag.Private, 12, null),
        ("media_code_javbus_base_url", "https://www.javbus.com", SettingValueType.String, SettingFlag.Private, 12, null),
        ("media_code_javdb_base_url", "https://javdb.com", SettingValueType.String, SettingFlag.Private, 12, null),
        ("media_code_avsox_base_url", "https://avsox.click", SettingValueType.String, SettingFlag.Private, 12, null),
        // Cookie：JavBus 要先过年龄确认、JavDB 遇登录墙时用。Text 而不是 String —— Cookie 很长。
        ("media_code_javbus_cookie", "", SettingValueType.Text, SettingFlag.Private, 12, null),
        ("media_code_javdb_cookie", "", SettingValueType.Text, SettingFlag.Private, 12, null),
        ("media_metadata_language", "zh-CN", SettingValueType.String, SettingFlag.Public, 12, "zh-CN,zh-TW,en-US,ja-JP"),
        ("media_opensubtitles_api_key", "", SettingValueType.String, SettingFlag.Private, 12, null),
        ("media_subtitle_language", "zh-cn", SettingValueType.String, SettingFlag.Public, 12, "zh-cn,zh-tw,en"),
        // 自动增量扫描间隔（小时）；0 表示关闭，仅手动触发。
        ("media_auto_scan_interval_hours", "0", SettingValueType.Number, SettingFlag.Private, 12, null),
        // 观看会话留存天数（x_media_watch_sessions）；0 表示永久保留。
        // 默认 3650 与 TasteWindow.MaxDays 对齐 —— 口味页 ?days= 可查到的会话默认一条都不会被清掉。
        ("media_watch_retention_days", "3650", SettingValueType.Number, SettingFlag.Private, 12, null),
        // 外部播放器（JSON 数组 [{id,name,scheme,platforms}]；空 = 前端用内置预设）。
        // Public：游客也能播公开媒体，播放器菜单位置要一致。
        ("media_external_players", "", SettingValueType.String, SettingFlag.Public, 12, null),
        // 「找资源」站点列表（JSON 数组 [{name,url,format}]；空 = 不显示找资源入口）。
        ("media_resource_search_sites", "", SettingValueType.String, SettingFlag.Private, 12, null),
        // 关注更新检查间隔（小时）；0 = 关闭自动检查，只能在页面上手动点「检查更新」。
        ("media_follow_check_interval_hours", "0", SettingValueType.Number, SettingFlag.Private, 12, null),
        // 库回收站（MediaLibrary.TrashDirectory）里文件的留存天数，到期由后台任务清空。
        ("media_trash_retention_days", "7", SettingValueType.Number, SettingFlag.Private, 12, null),

        // --- Group 13: ACCESS（媒体与首页各自的访客开关） ---
        // 两个门面分开管：媒体是公开门面（默认放行游客），首页是文件浏览（默认要求登录）。
        // 判定在 IGuestAccessService 里做，前端路由守卫读同一组公开设置，两边口径必须一致。
        // Flag 必须是 Public —— 游客要在还没登录时就知道自己能不能进，靠 /api/public/settings 下发。
        ("media_guest_access", "true", SettingValueType.Bool, SettingFlag.Public, 13, null),
        ("home_guest_access", "false", SettingValueType.Bool, SettingFlag.Public, 13, null),

        // --- Group 14: THUMB（缩略图服务 /p?type=thumb） ---
        // 默认关闭：升级后不能凭空多出解码负载与远端流量；关着时 Obj.Thumb 恒空，
        // 前端行为与升级前完全一致（退回图标/原图），打开即生效。
        ("thumb_enable", "false", SettingValueType.Bool, SettingFlag.Public, 14, null),
        // 列表卡片请求的边长（正方形，cover 裁剪）。改前端卡片尺寸时只改这里。
        ("thumb_max_size", "320", SettingValueType.Number, SettingFlag.Public, 14, null),
        ("thumb_quality", "80", SettingValueType.Number, SettingFlag.Public, 14, null),
        // 允许生成的扩展名白名单。刻意不含 svg（存储型 XSS 载体）；pdf 在列表里也安全
        // （只栅格化首页，不产生远端流量），因此包含在内。
        ("thumb_types", "jpg,jpeg,png,webp,bmp,gif,avif,tif,tiff,ico,mp3,flac,m4a,ogg,opus,wav,mp4,mkv,mov,webm,avi,pdf", SettingValueType.String, SettingFlag.Public, 14, null),
        // 视频抽帧位置：秒（"15"）或百分比（"10%"）。百分比需要 ffprobe 取时长，缺失时退化为 10 秒。
        ("thumb_video_position", "10%", SettingValueType.String, SettingFlag.Public, 14, null),
        ("thumb_video_enable", "true", SettingValueType.Bool, SettingFlag.Public, 14, null),
        // 缓存目录留空 = {dataDir}/thumbnails；必须放本地盘（网络盘会让首屏写缓存极慢）。
        ("thumb_cache_folder", "", SettingValueType.String, SettingFlag.Private, 14, null),
        ("thumb_cache_max_mb", "2048", SettingValueType.Number, SettingFlag.Private, 14, null),
        // 图片/音频需要整读进临时文件，这里同时是内存与临时盘的护栏。
        ("thumb_max_source_mb", "64", SettingValueType.Number, SettingFlag.Private, 14, null),
        // 全局并发上限；0 = max(2, CPU 核数)。等不到许可的请求直接 503，不排队。
        ("thumb_concurrency", "0", SettingValueType.Number, SettingFlag.Private, 14, null),
        // ffmpeg 路径。留空时依次找环境变量 OPENLIST_FFMPEG、系统 PATH。
        ("thumb_ffmpeg_path", "", SettingValueType.String, SettingFlag.Private, 14, null),

        // --- Group 15: TRANSCODE（按需转码 /p?type=hls） ---
        // 分片缓存目录留空 = {dataDir}/transcode；必须放本地盘（每片都要写一次）。
        ("transcode_cache_folder", "", SettingValueType.String, SettingFlag.Private, 15, null),
        // 上限 10 GB（方案里的建议初值）；超出按 LRU 淘汰，正在编码的目录不参与。
        ("transcode_cache_max_mb", "10240", SettingValueType.Number, SettingFlag.Private, 15, null),
        // 有效期 6 小时：长时间没人看的片子不该一直占着盘。
        ("transcode_cache_ttl_hours", "6", SettingValueType.Number, SettingFlag.Private, 15, null),
        // 同时编码的分片数；0 = max(1, CPU 核数/2)。等不到许可的请求 60 秒后回 503（busy）。
        ("transcode_concurrency", "0", SettingValueType.Number, SettingFlag.Private, 15, null),
        // 最后一个消费者放弃后，编码任务再保留多久才被杀（秒）—— 拖动时反复离开/回来很常见。
        ("transcode_idle_grace_seconds", "60", SettingValueType.Number, SettingFlag.Private, 15, null),
        // 一个连续编码会话往后编多少秒（分片数 = 秒数 / 6）。太小退化成每片一个进程，太大白烧 CPU。
        ("transcode_lookahead_seconds", "60", SettingValueType.Number, SettingFlag.Private, 15, null),
        // 留空则复用 thumb_ffmpeg_path / OPENLIST_FFMPEG / PATH。
        ("transcode_ffmpeg_path", "", SettingValueType.String, SettingFlag.Private, 15, null),
    };

    /// <summary>
    /// 装填前端所需的默认公开设置。SolidJS 前端通过 <c>GET /api/public/settings</c> 读取这些值，
    /// 并会调用类似 <c>.split('\n')</c> 的方法，因此每个键都必须存在（至少为空字符串），
    /// 否则会触发 <c>Cannot read properties of undefined</c> 错误。
    /// </summary>
    private static async Task SeedDefaultSettingsAsync(OpenListDbContext db, CancellationToken ct)
    {
        // 迁移旧版 group="ui" 到前端使用的数字分组，并纠正类型不匹配（如 announcement 由 String→Text）。
        var defaultsByKey = DefaultSettings.ToDictionary(d => d.Key, StringComparer.Ordinal);
        var allSettings = await db.Settings.ToListAsync(ct);
        foreach (var s in allSettings)
        {
            if (defaultsByKey.TryGetValue(s.Key, out var def))
            {
                if (s.Group != def.Group) s.Group = def.Group;
                if (s.Type != def.Type) s.Type = def.Type;
            }
        }

        var existingSet = new HashSet<string>(allSettings.Select(s => s.Key), StringComparer.Ordinal);

        // 清理已废弃的键（老库升级路径）；新库由 DefaultSettings 决定，不会出现这些键。
        var obsolete = allSettings.Where(s => RemovedSettingKeys.Contains(s.Key, StringComparer.Ordinal)).ToList();
        if (obsolete.Count > 0) db.Settings.RemoveRange(obsolete);

        foreach (var (key, value, type, flag, group, options) in DefaultSettings)
        {
            if (existingSet.Contains(key))
                continue;
            db.Settings.Add(new SettingItem
            {
                Key = key,
                Value = value,
                Type = type,
                Flag = flag,
                Group = group,
                Options = options,
            });
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// 把 appsettings 里已配置的 LDAP 一次性导入设置表（仅当 <c>ldap_server</c> 为空时）。
    /// <para>
    /// 背景：LDAP 认证改为「设置表优先、appsettings 兜底」后，<c>ldap_login_enabled</c>
    /// 成了真正的总开关。只写 appsettings 的老部署如果不做这一步，登录页（读设置表）会显示
    /// 未启用、认证也会被判定为关闭。导入后设置页展示的就是真实服务器地址，两边口径一致。
    /// 幂等：<c>ldap_server</c> 一旦有值（管理员在设置页填过）就不再覆盖。
    /// </para>
    /// </summary>
    private static async Task AdoptLdapConfigAsync(OpenListDbContext db, AppConfiguration config, CancellationToken ct)
    {
        var ldap = config.Ldap;
        if (ldap is null || string.IsNullOrWhiteSpace(ldap.Url)) return;

        var keys = new[]
        {
            "ldap_server", "ldap_login_enabled", "ldap_user_search_base",
            "ldap_user_search_filter", "ldap_skip_tls_verify",
        };
        var rows = await db.Settings.Where(s => keys.Contains(s.Key)).ToListAsync(ct);
        var byKey = rows.ToDictionary(s => s.Key, StringComparer.Ordinal);

        // 管理员已经在设置页配过服务器：以设置表为准，不再回灌配置。
        if (byKey.TryGetValue("ldap_server", out var server) && !string.IsNullOrWhiteSpace(server.Value)) return;
        // 开关已被显式打开过（说明管理员动过设置页）：即使地址被清空也不回灌，
        // 否则「清掉服务器地址来关闭 LDAP」会在下次启动被 appsettings 悄悄恢复。
        if (byKey.TryGetValue("ldap_login_enabled", out var enabled) && enabled.Value == "true") return;

        if (server is not null) server.Value = ldap.Url!.Trim();
        if (enabled is not null) enabled.Value = "true";
        if (byKey.TryGetValue("ldap_user_search_base", out var baseDn) && !string.IsNullOrWhiteSpace(ldap.UserBase))
            baseDn.Value = ldap.UserBase.Trim();
        if (byKey.TryGetValue("ldap_user_search_filter", out var filter) && !string.IsNullOrWhiteSpace(ldap.UserFilter))
            filter.Value = ldap.UserFilter.Trim();
        if (byKey.TryGetValue("ldap_skip_tls_verify", out var skip))
            skip.Value = ldap.SkipVerify ? "true" : "false";

        await db.SaveChangesAsync(ct);
    }
}
