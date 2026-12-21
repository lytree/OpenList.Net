using System.Data.Common;
using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;
using OpenList.Core.Configuration;

namespace OpenList.Infrastructure.Data;

/// <summary>单张表的迁移结果。</summary>
public sealed class DatabaseMigrationTableResult
{
    public string Table { get; init; } = string.Empty;
    public long Rows { get; init; }
}

/// <summary>跨数据库迁移结果。</summary>
public sealed class DatabaseMigrationResult
{
    public List<DatabaseMigrationTableResult> Tables { get; } = [];
    public List<string> SkippedSourceTables { get; } = [];
    public long TotalRows => Tables.Sum(t => t.Rows);
}

/// <summary>
/// 跨数据库（SQLite ↔ PostgreSQL）逻辑迁移：按 EF 模型建目标库结构，再逐表复制数据。
/// <para>
/// 不复用完整备份格式：备份只支持同 provider 恢复，而这里要在两个 provider 之间搬运，
/// 需要按目标列类型转换值（SQLite 的 0/1 布尔、文本时间与 PostgreSQL 的 boolean / timestamptz）
/// 并在 PostgreSQL 侧重置自增序列。
/// </para>
/// </summary>
public static class DatabaseMigrator
{
    /// <summary>
    /// 确保 PostgreSQL 目标数据库存在（不存在时用同一凭据连到 <c>postgres</c> 维护库创建）。
    /// 桌面端切换数据库时用户只填库名，不该要求先手工建库。
    /// </summary>
    public static async Task EnsurePostgresDatabaseExistsAsync(DatabaseConfig target, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(target.Host))
            throw new InvalidOperationException("PostgreSQL host is required.");
        if (string.IsNullOrWhiteSpace(target.User))
            throw new InvalidOperationException("PostgreSQL user is required.");
        if (string.IsNullOrWhiteSpace(target.Name))
            throw new InvalidOperationException("PostgreSQL database name is required.");

        var adminBuilder = new NpgsqlConnectionStringBuilder
        {
            Host = target.Host,
            Port = target.Port <= 0 ? 5432 : target.Port,
            Username = target.User,
            Password = target.Password,
            Database = "postgres",
            Timeout = 10,
            CommandTimeout = 30,
        };
        await using var connection = new NpgsqlConnection(adminBuilder.ConnectionString);
        await connection.OpenAsync(ct);

        await using (var check = connection.CreateCommand())
        {
            check.CommandText = "SELECT 1 FROM pg_database WHERE datname = @name";
            var p = check.CreateParameter();
            p.ParameterName = "@name";
            p.Value = target.Name;
            check.Parameters.Add(p);
            if (await check.ExecuteScalarAsync(ct) is not null) return;
        }

        var quoted = QuoteIdent(target.Name);
        await using var create = connection.CreateCommand();
        create.CommandText = $"CREATE DATABASE {quoted}";
        await create.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// 把 <paramref name="source"/> 中的全部业务表复制到 <paramref name="target"/>。
    /// 目标库必须已具备（或将被应用迁移建立）与当前模型一致的 schema。
    /// </summary>
    /// <param name="source">源上下文（SQLite 或 PostgreSQL）。</param>
    /// <param name="target">目标上下文（SQLite 或 PostgreSQL）。</param>
    /// <param name="overwrite">目标表非空时是否先清空。</param>
    /// <param name="progress">进度输出回调。</param>
    public static async Task<DatabaseMigrationResult> MigrateAsync(
        OpenListDbContext source,
        OpenListDbContext target,
        bool overwrite = false,
        Action<string>? progress = null,
        CancellationToken ct = default)
    {
        var targetIsNpgsql = target.Database.IsNpgsql();
        var sourceIsNpgsql = source.Database.IsNpgsql();

        // 1. 目标 schema：应用目标 provider 的 EF 迁移（全新库 = 建表，已有库 = 增量）。
        var pending = (await target.Database.GetPendingMigrationsAsync(ct)).ToList();
        if (pending.Count > 0)
        {
            progress?.Invoke($"应用目标数据库迁移（{pending.Count} 个）...");
            await target.Database.MigrateAsync(ct);
        }
        // 模型里有、但只靠 DbInitializer 追加式补列存在的列（例如 x_metas.Webdav*）：
        // 服务器启动时会补，迁移目标库也要补齐，否则复制数据时 INSERT 会撞缺列。
        await DbInitializer.MigrateSchemaAsync(target, targetIsNpgsql, ct);

        var entities = BuildTableOrder(target);
        var result = new DatabaseMigrationResult();

        var sourceConn = source.Database.GetDbConnection();
        var targetConn = target.Database.GetDbConnection();
        var sourceWasClosed = sourceConn.State != System.Data.ConnectionState.Open;
        var targetWasClosed = targetConn.State != System.Data.ConnectionState.Open;
        if (sourceWasClosed) await sourceConn.OpenAsync(ct);
        if (targetWasClosed) await targetConn.OpenAsync(ct);
        try
        {
            // 2. 目标非空检查 / 清空。
            var nonEmpty = new List<string>();
            foreach (var entity in entities)
            {
                var table = TableName(entity);
                if (await HasAnyRowAsync(targetConn, targetIsNpgsql, table, null, ct))
                    nonEmpty.Add(table);
            }
            if (nonEmpty.Count > 0)
            {
                if (!overwrite)
                    throw new InvalidOperationException(
                        "Target database is not empty. Existing tables with rows: " + string.Join(", ", nonEmpty) +
                        ". Clear them first or pass --overwrite.");
                progress?.Invoke("清空目标数据库现有数据...");
                await ClearTargetAsync(targetConn, targetIsNpgsql, entities, ct);
            }

            // 3. 逐表复制（单事务，失败整体回滚）。
            await using var tx = await target.Database.BeginTransactionAsync(ct);
            var targetTx = tx.GetDbTransaction();

            foreach (var entity in entities)
            {
                ct.ThrowIfCancellationRequested();
                var table = TableName(entity);
                var sourceColumns = await GetTableColumnsAsync(sourceConn, sourceIsNpgsql, table, null, ct);
                if (sourceColumns.Count == 0)
                {
                    // 源库没有这张表（旧版本 schema 尚未建该表）：跳过。
                    result.SkippedSourceTables.Add(table);
                    continue;
                }

                var columns = new List<(IProperty Property, string Column, string ColumnType)>();
                foreach (var property in entity.GetProperties())
                {
                    var column = property.GetColumnName();
                    if (string.IsNullOrEmpty(column)) continue;
                    if (!sourceColumns.Contains(column)) continue;
                    columns.Add((property, column, property.GetColumnType()));
                }
                if (columns.Count == 0)
                {
                    result.SkippedSourceTables.Add(table);
                    continue;
                }

                var rows = await CopyTableAsync(
                    sourceConn, targetConn, targetTx, targetIsNpgsql,
                    table, columns, ct);
                result.Tables.Add(new DatabaseMigrationTableResult { Table = table, Rows = rows });
                if (rows > 0)
                    progress?.Invoke($"复制 {table}: {rows} 行");
            }

            // 4. PostgreSQL 自增序列对齐到 MAX(id)，否则迁移后第一条新记录会撞主键。
            if (targetIsNpgsql)
                await ResetPostgresSequencesAsync(targetConn, targetTx, entities, ct);

            await tx.CommitAsync(ct);
        }
        finally
        {
            if (sourceWasClosed) await sourceConn.CloseAsync();
            if (targetWasClosed) await targetConn.CloseAsync();
        }

        return result;
    }

    // ---------------- 内部实现 ----------------

    private static string TableName(IEntityType entity) => entity.GetTableName()!;

    /// <summary>
    /// 按外键依赖对表排序（主表在前、从表在后），保证插入时不违反 FK 约束。
    /// 没有 FK 时退化为按表名排序，保证输出稳定。
    /// </summary>
    private static List<IEntityType> BuildTableOrder(OpenListDbContext target)
    {
        var entities = target.Model.GetEntityTypes()
            .Where(e => !e.IsOwned() && e.GetTableName() is not null)
            .GroupBy(e => e.GetTableName()!)
            .Select(g => g.First())
            .OrderBy(e => e.GetTableName(), StringComparer.Ordinal)
            .ToList();

        var byTable = entities.ToDictionary(e => e.GetTableName()!, StringComparer.Ordinal);
        var indegree = entities.ToDictionary(e => e.GetTableName()!, _ => 0, StringComparer.Ordinal);
        var dependents = entities.ToDictionary(e => e.GetTableName()!, _ => new List<string>(), StringComparer.Ordinal);

        foreach (var entity in entities)
        {
            var table = entity.GetTableName()!;
            foreach (var fk in entity.GetForeignKeys())
            {
                var principal = fk.PrincipalEntityType.GetTableName();
                if (principal is null || principal == table) continue;
                if (!byTable.ContainsKey(principal)) continue;
                dependents[principal].Add(table);
                indegree[table]++;
            }
        }

        var ready = new SortedSet<string>(indegree.Where(kv => kv.Value == 0).Select(kv => kv.Key), StringComparer.Ordinal);
        var ordered = new List<IEntityType>(entities.Count);
        while (ready.Count > 0)
        {
            var table = ready.Min!;
            ready.Remove(table);
            ordered.Add(byTable[table]);
            foreach (var dep in dependents[table])
            {
                if (--indegree[dep] == 0) ready.Add(dep);
            }
        }
        // 理论上无环（模型 FK 构成 DAG）；兜底把剩余表按名字追加，避免静默丢表。
        if (ordered.Count < entities.Count)
        {
            var seen = ordered.Select(e => e.GetTableName()!).ToHashSet(StringComparer.Ordinal);
            ordered.AddRange(entities.Where(e => !seen.Contains(e.GetTableName()!)));
        }
        return ordered;
    }

    private static async Task<List<string>> GetTableColumnsAsync(
        DbConnection connection, bool isNpgsql, string table, DbTransaction? tx, CancellationToken ct)
    {
        var columns = new List<string>();
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        if (isNpgsql)
        {
            cmd.CommandText = "SELECT column_name FROM information_schema.columns " +
                              "WHERE table_schema = current_schema() AND table_name = @t ORDER BY ordinal_position";
            var p = cmd.CreateParameter();
            p.ParameterName = "@t";
            p.Value = table;
            cmd.Parameters.Add(p);
        }
        else
        {
            cmd.CommandText = $"PRAGMA table_info({QuoteIdent(table)});";
        }
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            columns.Add(reader.GetString(isNpgsql ? 0 : 1));
        return columns;
    }

    private static async Task<bool> HasAnyRowAsync(
        DbConnection connection, bool isNpgsql, string table, DbTransaction? tx, CancellationToken ct)
    {
        // 表可能还不存在（例如旧源库没有新表）：对源库查询时吞掉缺表异常。
        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"SELECT 1 FROM {QuoteIdent(table)} LIMIT 1";
            var value = await cmd.ExecuteScalarAsync(ct);
            return value is not null;
        }
        catch (DbException)
        {
            return false;
        }
    }

    private static async Task ClearTargetAsync(
        DbConnection connection, bool isNpgsql, List<IEntityType> entities, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        if (isNpgsql)
        {
            var tables = entities.Select(e => QuoteIdent(TableName(e)));
            cmd.CommandText = $"TRUNCATE TABLE {string.Join(", ", tables)} RESTART IDENTITY CASCADE";
            await cmd.ExecuteNonQueryAsync(ct);
            return;
        }
        // SQLite：按依赖逆序逐表删除，并临时关闭外键检查。
        await using (var off = connection.CreateCommand())
        {
            off.CommandText = "PRAGMA foreign_keys = OFF";
            await off.ExecuteNonQueryAsync(ct);
        }
        for (var i = entities.Count - 1; i >= 0; i--)
        {
            cmd.CommandText = $"DELETE FROM {QuoteIdent(TableName(entities[i]))}";
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await using (var on = connection.CreateCommand())
        {
            on.CommandText = "PRAGMA foreign_keys = ON";
            await on.ExecuteNonQueryAsync(ct);
        }
    }

    private static async Task<long> CopyTableAsync(
        DbConnection sourceConn,
        DbConnection targetConn,
        DbTransaction targetTx,
        bool targetIsNpgsql,
        string table,
        List<(IProperty Property, string Column, string ColumnType)> columns,
        CancellationToken ct)
    {
        var selectSql = $"SELECT {string.Join(", ", columns.Select(c => QuoteIdent(c.Column)))} FROM {QuoteIdent(table)}";
        var insertSql = $"INSERT INTO {QuoteIdent(table)} ({string.Join(", ", columns.Select(c => QuoteIdent(c.Column)))}) " +
                        $"VALUES ({string.Join(", ", columns.Select((_, i) => "@p" + i))})";

        await using var select = sourceConn.CreateCommand();
        select.CommandText = selectSql;
        select.CommandTimeout = 600;

        await using var insert = targetConn.CreateCommand();
        insert.Transaction = targetTx;
        insert.CommandText = insertSql;
        insert.CommandTimeout = 600;

        var parameters = new DbParameter[columns.Count];
        for (var i = 0; i < columns.Count; i++)
        {
            var p = insert.CreateParameter();
            p.ParameterName = "@p" + i;
            if (targetIsNpgsql && p is NpgsqlParameter np)
            {
                var npgsqlType = MapNpgsqlType(columns[i].ColumnType, columns[i].Property.ClrType);
                if (npgsqlType is not null) np.NpgsqlDbType = npgsqlType.Value;
            }
            insert.Parameters.Add(p);
            parameters[i] = p;
        }
        insert.Prepare();

        long rows = 0;
        await using var reader = await select.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            for (var i = 0; i < columns.Count; i++)
            {
                var raw = await reader.IsDBNullAsync(i, ct) ? null : reader.GetValue(i);
                parameters[i].Value = ConvertValue(raw, columns[i].Property.ClrType, columns[i].ColumnType)
                                      ?? DBNull.Value;
            }
            await insert.ExecuteNonQueryAsync(ct);
            rows++;
        }
        return rows;
    }

    private static async Task ResetPostgresSequencesAsync(
        DbConnection connection, DbTransaction tx, List<IEntityType> entities, CancellationToken ct)
    {
        foreach (var entity in entities)
        {
            var key = entity.FindPrimaryKey();
            if (key is null || key.Properties.Count != 1) continue;
            var prop = key.Properties[0];
            var clr = Nullable.GetUnderlyingType(prop.ClrType) ?? prop.ClrType;
            if (clr != typeof(long) && clr != typeof(int)) continue;
            if (prop.ValueGenerated == ValueGenerated.Never) continue;

            var table = TableName(entity);
            var column = prop.GetColumnName();
            if (string.IsNullOrEmpty(column)) continue;

            // pg_get_serial_sequence 的第一参是带引号的表名，第二参是列名（保持大小写）。
            var tableLiteral = ("\"" + table + "\"").Replace("'", "''");
            var columnLiteral = column.Replace("'", "''");
            var quotedColumn = QuoteIdent(column);
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                $"SELECT setval(pg_get_serial_sequence('{tableLiteral}', '{columnLiteral}'), " +
                $"COALESCE((SELECT MAX({quotedColumn}) FROM {QuoteIdent(table)}), 1), " +
                $"(SELECT COUNT(*) > 0 FROM {QuoteIdent(table)}))";
            try
            {
                await cmd.ExecuteScalarAsync(ct);
            }
            catch (PostgresException ex) when (ex.SqlState == "55000" || ex.Message.Contains("does not exist", StringComparison.OrdinalIgnoreCase))
            {
                // 该列不是 identity/serial（例如手工指定的非自增主键），无需重置。
            }
        }
    }

    private static NpgsqlDbType? MapNpgsqlType(string columnType, Type clrType)
    {
        var t = columnType.ToLowerInvariant();
        if (t.StartsWith("character varying", StringComparison.Ordinal)) return NpgsqlDbType.Varchar;
        if (t == "text") return NpgsqlDbType.Text;
        if (t == "bigint") return NpgsqlDbType.Bigint;
        if (t == "integer") return NpgsqlDbType.Integer;
        if (t == "smallint") return NpgsqlDbType.Smallint;
        if (t == "boolean") return NpgsqlDbType.Boolean;
        if (t == "double precision") return NpgsqlDbType.Double;
        if (t == "real") return NpgsqlDbType.Real;
        if (t == "numeric") return NpgsqlDbType.Numeric;
        if (t.StartsWith("timestamp with time zone", StringComparison.Ordinal)) return NpgsqlDbType.TimestampTz;
        if (t.StartsWith("timestamp", StringComparison.Ordinal)) return NpgsqlDbType.Timestamp;
        if (t == "date") return NpgsqlDbType.Date;
        if (t == "bytea") return NpgsqlDbType.Bytea;
        if (t == "uuid") return NpgsqlDbType.Uuid;

        var type = Nullable.GetUnderlyingType(clrType) ?? clrType;
        if (type.IsEnum || type == typeof(int) || type == typeof(uint)) return NpgsqlDbType.Integer;
        if (type == typeof(long)) return NpgsqlDbType.Bigint;
        if (type == typeof(bool)) return NpgsqlDbType.Boolean;
        if (type == typeof(double)) return NpgsqlDbType.Double;
        if (type == typeof(float)) return NpgsqlDbType.Real;
        if (type == typeof(DateTimeOffset)) return NpgsqlDbType.TimestampTz;
        if (type == typeof(DateTime)) return NpgsqlDbType.Timestamp;
        if (type == typeof(byte[])) return NpgsqlDbType.Bytea;
        if (type == typeof(Guid)) return NpgsqlDbType.Uuid;
        if (type == typeof(string)) return NpgsqlDbType.Text;
        return null;
    }

    /// <summary>
    /// 把源 provider 读出的值转换成目标列 CLR 类型。SQLite 的布尔是 0/1、时间是文本、
    /// PostgreSQL 的 bool 是 bool，两个方向都要能过。
    /// </summary>
    private static object? ConvertValue(object? value, Type targetClrType, string targetColumnType)
    {
        if (value is null || value is DBNull) return null;
        var type = Nullable.GetUnderlyingType(targetClrType) ?? targetClrType;

        if (type == typeof(string))
            return value as string ?? Convert.ToString(value, CultureInfo.InvariantCulture);

        if (type == typeof(bool))
        {
            if (value is bool b) return b;
            if (value is string s)
                return s is "1" or "t" or "T" or "true" or "True" or "TRUE";
            return Convert.ToInt64(value, CultureInfo.InvariantCulture) != 0;
        }

        if (type.IsEnum)
            return Convert.ToInt32(Convert.ToInt64(value, CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

        if (type == typeof(int))
            return Convert.ToInt32(value, CultureInfo.InvariantCulture);
        if (type == typeof(long))
            return Convert.ToInt64(value, CultureInfo.InvariantCulture);
        if (type == typeof(uint))
            return Convert.ToInt64(value, CultureInfo.InvariantCulture);
        if (type == typeof(short))
            return Convert.ToInt16(value, CultureInfo.InvariantCulture);
        if (type == typeof(byte))
            return Convert.ToByte(value, CultureInfo.InvariantCulture);
        if (type == typeof(double))
            return Convert.ToDouble(value, CultureInfo.InvariantCulture);
        if (type == typeof(float))
            return Convert.ToSingle(value, CultureInfo.InvariantCulture);
        if (type == typeof(decimal))
            return Convert.ToDecimal(value, CultureInfo.InvariantCulture);

        if (type == typeof(DateTimeOffset))
        {
            if (value is DateTimeOffset dto) return dto.ToUniversalTime();
            if (value is DateTime dt)
                return new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc));
            var text = Convert.ToString(value, CultureInfo.InvariantCulture)!;
            if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
                return parsed;
            if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal,
                    out var dt2))
                return new DateTimeOffset(DateTime.SpecifyKind(dt2, DateTimeKind.Utc));
            throw new FormatException($"Cannot convert '{text}' to DateTimeOffset for column type {targetColumnType}.");
        }

        if (type == typeof(DateTime))
        {
            if (value is DateTime dt) return DateTime.SpecifyKind(dt, DateTimeKind.Utc);
            if (value is DateTimeOffset dto) return dto.UtcDateTime;
            var text = Convert.ToString(value, CultureInfo.InvariantCulture)!;
            if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal,
                    out var parsed))
                return DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
            throw new FormatException($"Cannot convert '{text}' to DateTime for column type {targetColumnType}.");
        }

        if (type == typeof(byte[]))
            return value is byte[] bytes ? bytes : Encoding.UTF8.GetBytes(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "");

        if (type == typeof(Guid))
            return value is Guid g ? g : Guid.Parse(Convert.ToString(value, CultureInfo.InvariantCulture)!);

        return value;
    }

    private static string QuoteIdent(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";
}
